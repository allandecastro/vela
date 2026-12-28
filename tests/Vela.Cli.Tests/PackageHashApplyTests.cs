using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Vela.Cli;
using Vela.Cli.Tests.TestSupport;
using Xunit;
using static Vela.Cli.CliExitCodes;

namespace Vela.Cli.Tests;

/// <summary>
/// vela#768, Copilot review of #784: the hash plan and apply report is the one of the bytes they scan and publish (a
/// snapshot taken before the run reads the package), and a terminal run shows the hashes. End to end over the contract fixture package and StatefulOrgService.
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
    private string[] _scanned = [];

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

    // Copilot review of #784: two builds with the same id and version are told apart by their path (ordinal), as
    // before the snapshot, whatever order they are given in.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Of_two_builds_with_the_same_version_the_first_path_in_ordinal_order_is_deployed(bool reversed)
    {
        string root = Path.Combine(Path.GetTempPath(), $"vela-tie-{Guid.NewGuid():N}");
        string first = Path.Combine(root, "a", Path.GetFileName(_nupkg));
        string second = Path.Combine(root, "z", Path.GetFileName(_nupkg));
        Directory.CreateDirectory(Path.GetDirectoryName(first)!);
        Directory.CreateDirectory(Path.GetDirectoryName(second)!);
        File.Copy(_nupkg, first);
        File.Copy(_nupkg, second);
        using (System.IO.Compression.ZipArchive zip = System.IO.Compression.ZipFile.Open(second, System.IO.Compression.ZipArchiveMode.Update))
        {
            using StreamWriter extra = new(zip.CreateEntry("extra.txt").Open());
            extra.Write("another build");
        }

        try
        {
            Assert.Equal(ExitSuccess, Run(autoApprove: true, terminal: true, readLine: () => null, packages: reversed ? [second, first] : [first, second]));
            Assert.Equal(Sha256(File.ReadAllBytes(first)), PublishedSha256());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Copilot review of #784: the copies of a private checkout's packages are not readable by other local users.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void The_package_snapshot_is_readable_by_the_user_only()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        UnixFileMode? mode = null;
        Assert.Equal(ExitSuccess, Run(autoApprove: true, terminal: true, readLine: () => null, onConnect: () => mode = File.GetUnixFileMode(SnapshotRoot())));

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, mode);
    }

    // Copilot review of #784: a path that cannot be copied fails the run before the scan, so no input is scanned from
    // its original location (which a rebuild could replace before the publish).
    [Fact]
    public void A_package_that_cannot_be_copied_fails_the_run_before_the_scan()
    {
        string missing = Path.Combine(Path.GetTempPath(), $"vela-missing-{Guid.NewGuid():N}.nupkg");
        bool scanned = false;
        PlanApplyHost host = new()
        {
            ScanLocal = (options, json, temps) =>
            {
                scanned = true;
                return PackageScanner.BuildLocalStateFromPackages(options, json, temps);
            },
            Connect = _ => new OrganizationConnection(_org),
        };

        Assert.Equal(ExitFileNotFound, PlanApplyCommand.Run("plan", ContractFixturePackage.Options([_nupkg, missing]), Web, host));

        Assert.False(scanned);
        Assert.Contains(missing, _stderr.ToString());
    }

    [Fact]
    public void The_package_snapshot_is_removed_after_the_run()
    {
        Assert.Equal(ExitSuccess, Run(autoApprove: true, terminal: true, readLine: () => null));

        string root = SnapshotRoot();
        Assert.StartsWith("vela-packages-", Path.GetFileName(root), StringComparison.Ordinal);
        Assert.False(Directory.Exists(root));
    }

    // The snapshot root of this test's run, from the path the scan was given (root/<rank>/<file>.nupkg): no glob over
    // the shared temp folder, where other tests' runs create and delete their own snapshots in parallel.
    private string SnapshotRoot() => Path.GetDirectoryName(Path.GetDirectoryName(Assert.Single(_scanned))!)!;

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

    private int Run(bool autoApprove, bool terminal, Func<string?> readLine, Action? onConnect = null, string[]? packages = null)
    {
        SharedOptions options = ContractFixturePackage.Options(packages ?? [_nupkg]) with
        {
            SecureConfigs = ["ContractErpKey=s3cret"],
            AutoApprove = autoApprove,
        };
        PlanApplyHost host = new()
        {
            ScanLocal = (scanOptions, json, temps) =>
            {
                _scanned = scanOptions.PackagePaths;
                return PackageScanner.BuildLocalStateFromPackages(scanOptions, json, temps);
            },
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
