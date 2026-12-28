using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Vela.Cli;
using Vela.Cli.Tests.TestSupport;
using Xunit;
using static Vela.Cli.CliExitCodes;

namespace Vela.Cli.Tests;

/// <summary>
/// vela#768, Copilot review of #784: apply publishes the package whose hash it reports, and a terminal run shows the
/// hashes. End to end over the contract fixture package and StatefulOrgService.
/// </summary>
[Collection("ConsoleRedirect")]
public sealed class PackageHashApplyTests : IDisposable
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly TextWriter _originalOut = Console.Out;
    private readonly TextWriter _originalError = Console.Error;
    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderr = new();
    private readonly string _nupkg = ContractFixturePackage.Build();
    private readonly StatefulOrgService _org = NewEnvironment();

    public PackageHashApplyTests()
    {
        Console.SetOut(_stdout);
        Console.SetError(_stderr);
    }

    public void Dispose()
    {
        Console.SetOut(_originalOut);
        Console.SetError(_originalError);
        File.Delete(_nupkg);
    }

    [Fact]
    public void A_package_rebuilt_while_the_confirmation_waits_is_refused_not_published()
    {
        string rebuilt = ContractFixturePackage.Build(version: "1.0.1");
        try
        {
            int exit = Run(autoApprove: false, terminal: true, readLine: () =>
            {
                // The rebuild lands on the path the preview read, between the preview and the publish.
                File.Copy(rebuilt, _nupkg, overwrite: true);
                return "yes";
            });

            Assert.NotEqual(ExitSuccess, exit);
            Assert.Contains("changed after the preview", _stderr.ToString());
            Assert.Empty(_org.Rows("pluginpackage"));
            Assert.Empty(_org.Rows("sdkmessageprocessingstep"));
        }
        finally
        {
            File.Delete(rebuilt);
        }
    }

    [Fact]
    public void An_unchanged_package_is_published_after_the_confirmation()
    {
        Assert.Equal(ExitSuccess, Run(autoApprove: false, terminal: true, readLine: () => "yes"));
        Assert.Single(_org.Rows("pluginpackage"));
    }

    [Fact]
    public void A_successful_auto_approved_apply_on_a_terminal_lists_the_package_hash()
    {
        Assert.Equal(ExitSuccess, Run(autoApprove: true, terminal: true, readLine: () => throw new InvalidOperationException("no prompt")));

        string sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_nupkg))).ToLowerInvariant();
        string output = _stdout.ToString();
        Assert.Contains("Apply complete.", output);
        Assert.Contains($"packages:", output);
        Assert.Contains($"  - {ContractFixturePackage.PackageId} 1.0.0 sha256 {sha256} (", output);
    }

    private int Run(bool autoApprove, bool terminal, Func<string?> readLine)
    {
        SharedOptions options = ContractFixturePackage.Options([_nupkg]) with
        {
            SecureConfigs = ["ContractErpKey=s3cret"],
            AutoApprove = autoApprove,
        };
        PlanApplyHost host = new()
        {
            ScanLocal = PackageScanner.BuildLocalStateFromPackages,
            Connect = _ => new OrganizationConnection(_org),
            IsInputRedirected = () => !terminal,
            IsOutputRedirected = () => !terminal,
            ReadLine = readLine,
        };
        return PlanApplyCommand.Run("apply", options, Web, host);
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
            "ContractPluginFixture.AccountContractPlugin",
            "ContractPluginFixture.ContactContractPlugin",
            "ContractPluginFixture.ScoreAccountApi",
            "ContractPluginFixture.ExportContactsApi",
            "ContractPluginFixture.PingApi");
        org.Writes.Clear();
        return org;
    }
}
