using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Xrm.Sdk;
using Vela.Cli;
using Vela.Cli.Tests.TestSupport;
using Xunit;
using static Vela.Cli.CliExitCodes;

namespace Vela.Cli.Tests;

// A-37: plan -> apply -> plan through the real command, end to end. The local side is the scanned contract fixture (a
// real Vela.Plugins package with every step and Custom API shape), the environment is StatefulOrgService, so the
// second plan reads back exactly what apply wrote: an empty second plan proves that the written shape and the read
// shape agree field for field, rather than comparing a normalizer with itself.
public sealed class PlanApplyRoundTripTests : IDisposable
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private const string AccountPlugin = "ContractPluginFixture.AccountContractPlugin";

    private string _nupkg = ContractFixturePackage.Build();
    private readonly string _out = Path.Combine(Path.GetTempPath(), $"vela-roundtrip-{Guid.NewGuid():N}.json");
    private readonly StatefulOrgService _org = NewEnvironment();

    [Fact]
    public void Plan_apply_plan_reports_no_changes_and_a_second_apply_writes_nothing()
    {
        Assert.Equal(ExitChangesPending, Run("plan", detailedExitCode: true));
        JsonElement firstPlan = Output();
        Assert.True(firstPlan.GetProperty("hasChanges").GetBoolean());
        AssertSummary(firstPlan, added: 11, changed: 0, removed: 0);

        Assert.Equal(ExitSuccess, Run("apply"));
        JsonElement applied = Output();
        Assert.Equal("apply-execute", applied.GetProperty("mode").GetString());
        // The summary of an apply is the diff left AFTER it re-read the environment: nothing.
        AssertSummary(applied, added: 0, changed: 0, removed: 0);
        JsonElement executed = applied.GetProperty("executed");
        Assert.Equal((11, 0, 0, true), (executed.GetProperty("created").GetInt32(), executed.GetProperty("updated").GetInt32(),
            executed.GetProperty("deleted").GetInt32(), executed.GetProperty("packageRepublished").GetBoolean()));

        Assert.Equal(ExitSuccess, Run("plan", detailedExitCode: true));
        JsonElement secondPlan = Output();
        Assert.False(secondPlan.GetProperty("hasChanges").GetBoolean());
        AssertSummary(secondPlan, added: 0, changed: 0, removed: 0);
        Assert.Empty(secondPlan.GetProperty("operations").EnumerateArray());

        int writes = _org.Writes.Count;
        Assert.Equal(ExitSuccess, Run("apply"));
        Assert.Equal(writes, _org.Writes.Count);
    }

    [Fact]
    public void Apply_writes_every_declared_field_to_the_environment()
    {
        Assert.Equal(ExitSuccess, Run("apply"));

        Entity[] steps = _org.Rows("sdkmessageprocessingstep").ToArray();
        Assert.Equal(8, steps.Length);

        Entity sync = Step(steps, "account-sync");
        Assert.Equal(40, sync.GetAttributeValue<OptionSetValue>("stage").Value);
        Assert.Equal(1, sync.GetAttributeValue<OptionSetValue>("mode").Value);
        Assert.Equal("revenue", sync.GetAttributeValue<string>("filteringattributes"));
        Assert.True(sync.GetAttributeValue<bool>("asyncautodelete"));
        Assert.StartsWith("Pushes revenue changes to the ERP.", sync.GetAttributeValue<string>("description"), StringComparison.Ordinal);
        Assert.False(Step(steps, "account-normalize").GetAttributeValue<bool>("asyncautodelete"));
        Assert.Equal(new Guid("6f1c2a52-0d3b-4f5e-9a41-2b7c8d9e0f11"), sync.GetAttributeValue<EntityReference>("impersonatinguserid").Id);
        Assert.Equal("{\"endpoint\":\"https://erp.example\"}", sync.GetAttributeValue<string>("configuration"));
        Entity secure = Assert.Single(_org.Rows("sdkmessageprocessingstepsecureconfig"));
        Assert.Equal("s3cret", secure.GetAttributeValue<string>("secureconfig"));
        Assert.Equal(secure.Id, sync.GetAttributeValue<EntityReference>("sdkmessageprocessingstepsecureconfigid").Id);

        Entity normalize = Step(steps, "account-normalize");
        Assert.Equal(5, normalize.GetAttributeValue<int>("rank"));
        Assert.Equal("name,telephone1", normalize.GetAttributeValue<string>("filteringattributes"));

        Entity created = Step(steps, "dv-54e8605bbf31");
        Assert.Equal(1, created.GetAttributeValue<OptionSetValue>("statecode").Value);
        Assert.Equal(2, created.GetAttributeValue<OptionSetValue>("supporteddeployment").Value);

        // The global Associate step carries no message filter: apply clears the lookup explicitly (#445).
        Assert.Null(Step(steps, "contact-associate").GetAttributeValue<EntityReference>("sdkmessagefilterid"));
        // So does the step on the global Custom API contract_Ping, created in the same run: the API is
        // global, so vela plan registers it without the plugin's table.
        Assert.Null(Step(steps, "contact-ping").GetAttributeValue<EntityReference>("sdkmessagefilterid"));

        Entity[] images = _org.Rows("sdkmessageprocessingstepimage").ToArray();
        Assert.Equal(
            new[] { "After:1:revenue", "Before:0:name,revenue", "PostImage:1:name,telephone1", "PostImage:1:telephone1", "PreImage:0:name" },
            images.Select(i => $"{i.GetAttributeValue<string>("entityalias")}:{i.GetAttributeValue<OptionSetValue>("imagetype").Value}:{i.GetAttributeValue<string>("attributes")}")
                .OrderBy(x => x, StringComparer.Ordinal).ToArray());

        Assert.Equal(new[] { "contract_ExportContacts", "contract_Ping", "contract_ScoreAccount" },
            _org.Rows("customapi").Select(a => a.GetAttributeValue<string>("uniquename")).OrderBy(x => x, StringComparer.Ordinal).ToArray());
        Assert.Equal(12, _org.Rows("customapirequestparameter").Count);
        Assert.Equal(5, _org.Rows("customapiresponseproperty").Count);
    }

    [Fact]
    public void A_change_made_in_the_environment_is_planned_then_reconciled()
    {
        Assert.Equal(ExitSuccess, Run("apply"));

        // Someone edits the rank and the filter of a deployed step outside Vela.
        Entity drifted = Step(_org.Rows("sdkmessageprocessingstep").ToArray(), "account-normalize");
        _org.Update(new Entity("sdkmessageprocessingstep", drifted.Id) { ["rank"] = 9, ["filteringattributes"] = "name" });

        Assert.Equal(ExitChangesPending, Run("plan", detailedExitCode: true));
        AssertSummary(Output(), added: 0, changed: 1, removed: 0);

        Assert.Equal(ExitSuccess, Run("apply"));
        Entity reconciled = Step(_org.Rows("sdkmessageprocessingstep").ToArray(), "account-normalize");
        Assert.Equal(drifted.Id, reconciled.Id);
        Assert.Equal(5, reconciled.GetAttributeValue<int>("rank"));
        Assert.Equal("name,telephone1", reconciled.GetAttributeValue<string>("filteringattributes"));

        Assert.Equal(ExitSuccess, Run("plan", detailedExitCode: true));
        AssertSummary(Output(), added: 0, changed: 0, removed: 0);
    }

    [Fact]
    public void A_version_bump_is_published_once_then_the_plan_is_empty()
    {
        Assert.Equal(ExitSuccess, Run("apply"));

        // A content update leaves the stored version at 1.0.0 (verified live, #492): plan must not compare it.
        File.Delete(_nupkg);
        _nupkg = ContractFixturePackage.Build(version: "1.0.1");
        Assert.Equal(ExitChangesPending, Run("plan", detailedExitCode: true));
        Assert.Equal("update", Assert.Single(Output().GetProperty("operations").EnumerateArray()).GetProperty("action").GetString());

        Assert.Equal(ExitSuccess, Run("apply"));
        Assert.True(Output().GetProperty("executed").GetProperty("packageRepublished").GetBoolean());
        Assert.Equal("1.0.0", Assert.Single(_org.Rows("pluginpackage")).GetAttributeValue<string>("version"));

        Assert.Equal(ExitSuccess, Run("plan", detailedExitCode: true));
        Assert.Empty(Output().GetProperty("operations").EnumerateArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Removing_every_plugin_from_the_package_unregisters_the_deployed_steps_and_custom_apis(bool isolatedScan)
    {
        Assert.Equal(ExitSuccess, Run("apply"));
        Assert.Equal(8, _org.Rows("sdkmessageprocessingstep").Count);
        Assert.Equal(3, _org.Rows("customapi").Count);

        // The same package, rebuilt after every plugin class was deleted: the assembly keeps its name but holds no type.
        File.Delete(_nupkg);
        _nupkg = ContractFixturePackage.Build(version: "1.0.1", withoutPlugins: true);
        _org.DefinePackage(ContractFixturePackage.PackageId, ContractFixturePackage.AssemblyName);

        Assert.Equal(ExitChangesPending, Run("plan", detailedExitCode: true, isolatedScan));
        JsonElement plan = Output();
        AssertSummary(plan, added: 0, changed: 0, removed: 11);

        Assert.Equal(ExitSuccess, Run("apply", isolatedScan: isolatedScan));
        Assert.Empty(_org.Rows("sdkmessageprocessingstep"));
        Assert.Empty(_org.Rows("customapi"));

        Assert.Equal(ExitSuccess, Run("plan", detailedExitCode: true, isolatedScan));
        AssertSummary(Output(), added: 0, changed: 0, removed: 0);
    }

    // vela#768: plan and apply report the SHA-256 of each package they read, through the in-process and the isolated
    // scan, so the package a plan previewed can be told apart from a rebuild.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Plan_and_apply_report_the_sha256_of_the_package_they_read(bool isolatedScan)
    {
        string expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(_nupkg))).ToLowerInvariant();

        Assert.Equal(ExitChangesPending, Run("plan", detailedExitCode: true, isolatedScan));
        AssertPackage(Output(), "1.0.0", expected);

        // Apply in process: with this test's JSON options (nulls kept), the isolated scan's definitions (nulls omitted)
        // never converge, as in Removing_every_plugin_from_the_package_unregisters_the_deployed_steps_and_custom_apis.
        Assert.Equal(ExitSuccess, Run("apply"));
        AssertPackage(Output(), "1.0.0", expected);

        // A rebuild is another file: the next plan reports its own hash.
        File.Delete(_nupkg);
        _nupkg = ContractFixturePackage.Build(version: "1.0.1");
        string rebuilt = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(_nupkg))).ToLowerInvariant();
        Assert.NotEqual(expected, rebuilt);
        Assert.Equal(ExitChangesPending, Run("plan", detailedExitCode: true, isolatedScan));
        AssertPackage(Output(), "1.0.1", rebuilt);
    }

    private void AssertPackage(JsonElement output, string version, string sha256)
    {
        JsonElement package = Assert.Single(output.GetProperty("packages").EnumerateArray());
        Assert.Equal(ContractFixturePackage.PackageId, package.GetProperty("package").GetString());
        Assert.Equal(version, package.GetProperty("version").GetString());
        Assert.Equal(Path.GetFullPath(_nupkg), Path.GetFullPath(package.GetProperty("path").GetString()!));
        Assert.Equal(sha256, package.GetProperty("sha256").GetString());
    }

    private static StatefulOrgService NewEnvironment()
    {
        StatefulOrgService org = new();
        org.SeedMessage("Create", "account", "contact");
        org.SeedMessage("Update", "account", "contact");
        org.SeedMessage("Delete", "account", "contact");
        org.SeedMessage("Associate");
        org.DefinePackage(
            ContractFixturePackage.PackageId,
            ContractFixturePackage.AssemblyName,
            AccountPlugin,
            "ContractPluginFixture.ContactContractPlugin",
            "ContractPluginFixture.ScoreAccountApi",
            "ContractPluginFixture.ExportContactsApi",
            "ContractPluginFixture.PingApi");
        return org;
    }

    private int Run(string command, bool detailedExitCode = false, bool isolatedScan = false)
    {
        SharedOptions options = ContractFixturePackage.Options([_nupkg], _out, detailedExitCode) with
        {
            SecureConfigs = ["ContractErpKey=s3cret"],
        };
        PlanApplyHost host = new()
        {
            // The isolated scan runs the package scan in a child Vela.Cli process, as the shipped CLI does.
            ScanLocal = isolatedScan
                ? (o, j, t) => IsolatedPackageScan.Scan(o, j, t, (Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Vela.Cli.exe" : "Vela.Cli"), []), _ => null)
                : PackageScanner.BuildLocalStateFromPackages,
            Connect = _ => new OrganizationConnection(_org),
            IsInputRedirected = () => true,
            IsOutputRedirected = () => true,
            ReadLine = () => throw new InvalidOperationException("apply must not prompt with --auto-approve"),
        };
        if (File.Exists(_out))
        {
            File.Delete(_out);
        }

        return PlanApplyCommand.Run(command, options, Web, host);
    }

    private JsonElement Output() => JsonDocument.Parse(File.ReadAllText(_out)).RootElement.Clone();

    private static void AssertSummary(JsonElement output, int added, int changed, int removed)
    {
        JsonElement summary = output.GetProperty("summary");
        Assert.Equal(
            (added, changed, removed),
            (summary.GetProperty("added").GetInt32(), summary.GetProperty("changed").GetInt32(), summary.GetProperty("removed").GetInt32()));
    }

    private static Entity Step(IEnumerable<Entity> steps, string stepKey) =>
        Assert.Single(steps, s => s.GetAttributeValue<string>("name").EndsWith(": " + stepKey, StringComparison.Ordinal));

    public void Dispose()
    {
        File.Delete(_nupkg);
        File.Delete(_out);
    }
}
