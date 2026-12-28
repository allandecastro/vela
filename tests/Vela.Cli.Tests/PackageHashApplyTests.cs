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
/// vela#768, Copilot review of #784: apply publishes the package whose hash it reports (a snapshot taken before the
/// run reads it), and a terminal run shows the hashes. End to end over the contract fixture package and StatefulOrgService.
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

    // The run reads a snapshot of the package taken before anything else: a rebuild landing on the same path while
    // the confirmation prompt waits is not what apply publishes, and the hash it reports is the published bytes'.
    [Fact]
    public void A_package_rebuilt_while_the_confirmation_waits_does_not_replace_the_previewed_one()
    {
        string previewed = Sha256(File.ReadAllBytes(_nupkg));
        string rebuilt = ContractFixturePackage.Build(version: "1.0.1");
        try
        {
            Assert.Equal(ExitSuccess, Run(autoApprove: false, terminal: true, readLine: () =>
            {
                File.Copy(rebuilt, _nupkg, overwrite: true);
                return "yes";
            }));

            Assert.Equal(previewed, PublishedSha256());
            Assert.Contains($"sha256 {previewed} (", _stdout.ToString());
        }
        finally
        {
            File.Delete(rebuilt);
        }
    }

    // A rebuild while the run connects (after the scan) is not paired with the scanned registrations either.
    [Fact]
    public void A_package_rebuilt_while_the_run_connects_is_not_the_one_hashed_or_published()
    {
        string scanned = Sha256(File.ReadAllBytes(_nupkg));
        string rebuilt = ContractFixturePackage.Build(version: "1.0.1");
        try
        {
            Assert.Equal(ExitSuccess, Run(autoApprove: true, terminal: true, readLine: () => null, onConnect: () => File.Copy(rebuilt, _nupkg, overwrite: true)));

            Assert.Equal(scanned, PublishedSha256());
            Assert.Contains($"{ContractFixturePackage.PackageId} 1.0.0 sha256 {scanned} ({_nupkg})", _stdout.ToString());
        }
        finally
        {
            File.Delete(rebuilt);
        }
    }

    // The run reads a snapshot, but an error still names the package the user gave.
    [Fact]
    public void An_error_about_the_package_names_the_path_given_not_the_snapshot()
    {
        string broken = Path.Combine(Path.GetTempPath(), $"vela-broken-{Guid.NewGuid():N}.nupkg");
        using (System.IO.Compression.ZipArchive zip = System.IO.Compression.ZipFile.Open(broken, System.IO.Compression.ZipArchiveMode.Create))
        {
            using StreamWriter nuspec = new(zip.CreateEntry("Broken.nuspec").Open());
            nuspec.Write("<package><metadata><id>Broken</id><version>1.0.0</version></metadata></package>");
        }

        try
        {
            PlanApplyHost host = new()
            {
                ScanLocal = PackageScanner.BuildLocalStateFromPackages,
                Connect = _ => new OrganizationConnection(_org),
            };
            Assert.NotEqual(ExitSuccess, PlanApplyCommand.Run("plan", ContractFixturePackage.Options([broken]), Web, host));

            string error = _stderr.ToString();
            Assert.Contains($"'{broken}'", error);
            Assert.DoesNotContain("vela-packages-", error);
        }
        finally
        {
            File.Delete(broken);
        }
    }

    [Fact]
    public void The_package_snapshot_is_removed_after_the_run()
    {
        string temp = Path.GetTempPath();
        int before = Directory.GetDirectories(temp, "vela-packages-*").Length;
        Assert.Equal(ExitSuccess, Run(autoApprove: true, terminal: true, readLine: () => null));
        Assert.Equal(before, Directory.GetDirectories(temp, "vela-packages-*").Length);
    }

    [Fact]
    public void A_successful_auto_approved_apply_on_a_terminal_lists_the_package_hash()
    {
        Assert.Equal(ExitSuccess, Run(autoApprove: true, terminal: true, readLine: () => throw new InvalidOperationException("no prompt")));

        string sha256 = Sha256(File.ReadAllBytes(_nupkg));
        string output = _stdout.ToString();
        Assert.Contains("Apply complete.", output);
        Assert.Contains($"packages:", output);
        Assert.Contains($"  - {ContractFixturePackage.PackageId} 1.0.0 sha256 {sha256} (", output);
    }

    private string PublishedSha256() =>
        Sha256(_org.StoredPackage(Assert.Single(_org.Rows("pluginpackage")).Id));

    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private int Run(bool autoApprove, bool terminal, Func<string?> readLine, Action? onConnect = null)
    {
        SharedOptions options = ContractFixturePackage.Options([_nupkg]) with
        {
            SecureConfigs = ["ContractErpKey=s3cret"],
            AutoApprove = autoApprove,
        };
        PlanApplyHost host = new()
        {
            ScanLocal = PackageScanner.BuildLocalStateFromPackages,
            Connect = _ =>
            {
                onConnect?.Invoke();
                return new OrganizationConnection(_org);
            },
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
