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

    // ---- --expect-sha256 (vela#768) ----------------------------------------------------------------------------------

    // The package a reviewed plan listed is applied; the hash may be given in either case.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Apply_publishes_the_package_whose_hash_is_expected(bool upperCase)
    {
        string previewed = Sha256(File.ReadAllBytes(_nupkg));

        Assert.Equal(ExitSuccess, Run(autoApprove: true, terminal: false, readLine: () => null, expected: [upperCase ? previewed.ToUpperInvariant() : previewed]));

        Assert.Equal(previewed, PublishedSha256());
    }

    // A rebuild of the previewed package is refused before the run connects: nothing is published, and the error shows
    // the hash the run read next to the one expected.
    [Fact]
    public void Apply_refuses_a_rebuild_of_the_previewed_package_before_connecting()
    {
        string previewed = Sha256(File.ReadAllBytes(_nupkg));
        string rebuilt = ContractFixturePackage.Build(version: "1.0.1");
        bool connected = false;
        try
        {
            File.Copy(rebuilt, _nupkg, overwrite: true);
            string read = Sha256(File.ReadAllBytes(_nupkg));

            Assert.Equal(ExitError, Run(autoApprove: true, terminal: false, readLine: () => null, onConnect: () => connected = true, expected: [previewed]));

            Assert.False(connected);
            Assert.Empty(_org.Rows("pluginpackage"));
            string error = _stderr.ToString();
            Assert.Contains("nothing was applied", error);
            Assert.Contains($"Not expected: {ContractFixturePackage.PackageId} 1.0.1 sha256 {read} ({_nupkg})", error);
            Assert.Contains($"Expected, no package has it: sha256 {previewed}", error);
        }
        finally
        {
            File.Delete(rebuilt);
        }
    }

    // Every expected hash must be a package's: a plan that previewed two packages does not apply with one of them.
    [Fact]
    public void Apply_refuses_when_an_expected_package_is_missing()
    {
        string previewed = Sha256(File.ReadAllBytes(_nupkg));
        string other = new string('a', 64);

        bool connected = false;

        Assert.Equal(ExitError, Run(autoApprove: true, terminal: false, readLine: () => null, onConnect: () => connected = true, expected: [previewed, other]));

        Assert.False(connected);
        Assert.Empty(_org.Rows("pluginpackage"));
        string error = _stderr.ToString();
        Assert.Contains($"Expected, no package has it: sha256 {other}", error);
        Assert.DoesNotContain("Not expected:", error);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("9F2C4A1B9F2C4A1B9F2C4A1B9F2C4A1B9F2C4A1B9F2C4A1B9F2C4A1B9F2C4A1B", true)]
    [InlineData(" 9f2c4a1b9f2c4a1b9f2c4a1b9f2c4a1b9f2c4a1b9f2c4a1b9f2c4a1b9f2c4a1b ", true)]
    [InlineData("9f2c", false)]
    [InlineData("zz2c4a1b9f2c4a1b9f2c4a1b9f2c4a1b9f2c4a1b9f2c4a1b9f2c4a1b9f2c4a1b", false)]
    public void The_option_takes_a_sha256(string? value, bool valid)
    {
        string[] args = value == null ? ["--package", "x.nupkg"] : ["--package", "x.nupkg", "--expect-sha256", value];

        bool ok = CommandLineOptions.TryReadExpectedSha256(args, out string[]? expected, out int exitCode);

        Assert.Equal(valid, ok);
        Assert.Equal(valid ? ExitSuccess : ExitInvalidArguments, exitCode);
        if (value == null || !valid)
        {
            Assert.Null(expected);
        }
        else
        {
            Assert.Equal(new[] { value.Trim().ToLowerInvariant() }, expected);
        }

        if (!valid)
        {
            Assert.Contains($"--expect-sha256 must be the SHA-256 of a package (64 hexadecimal characters); got '{value}'.", _stderr.ToString());
        }
    }

    // The same hash given twice, in either case, is expected once.
    [Fact]
    public void A_hash_given_twice_is_expected_once()
    {
        string hash = new string('a', 64);

        Assert.True(CommandLineOptions.TryReadExpectedSha256(["--expect-sha256", hash, "--expect-sha256", hash.ToUpperInvariant()], out string[]? expected, out _));

        Assert.Equal(new[] { hash }, expected);
    }

    // The apply command line carries the hashes onto the run's options, in both spellings of a value option.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_apply_command_line_carries_the_expected_hashes(bool withEquals)
    {
        string hash = new string('b', 64);
        string[] option = withEquals ? [$"--expect-sha256={hash}"] : ["--expect-sha256", hash];

        Assert.True(CommandLineOptions.TryParseSharedOptions("apply",
            ["--package", _nupkg, "--solution", "ZavaSales", .. option, "--connection-string", "AuthType=OAuth;Url=https://x.crm.dynamics.com"],
            out SharedOptions options, out int exit));

        Assert.Equal(ExitSuccess, exit);
        Assert.Equal(new[] { hash }, options.ExpectedSha256);
    }

    // A caller that builds the options itself is refused the option outside apply, as the command line refuses it.
    [Theory]
    [InlineData("plan")]
    [InlineData("inspect")]
    public void Plan_and_inspect_refuse_expected_hashes(string command)
    {
        SharedOptions options = ContractFixturePackage.Options([_nupkg]) with { ExpectedSha256 = [new string('a', 64)] };

        Assert.Equal(ExitInvalidArguments, PlanApplyCommand.Run(command, options, Web, new PlanApplyHost { Connect = _ => new OrganizationConnection(_org) }));

        Assert.Contains("--expect-sha256 applies to 'vela apply' only.", _stderr.ToString());
    }

    [Theory]
    [InlineData("apply", true)]
    [InlineData("plan", false)]
    [InlineData("inspect", false)]
    public void Only_apply_takes_the_option(string command, bool accepted)
    {
        Assert.Equal(accepted, CliCommands.ValueOptions(command).Contains("--expect-sha256"));
    }

    private string PublishedSha256() =>
        Sha256(_org.StoredPackage(Assert.Single(_org.Rows("pluginpackage")).Id));

    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private int Run(bool autoApprove, bool terminal, Func<string?> readLine, Action? onConnect = null, string[]? packages = null, string[]? expected = null)
    {
        SharedOptions options = ContractFixturePackage.Options(packages ?? [_nupkg]) with
        {
            SecureConfigs = ["ContractErpKey=s3cret"],
            AutoApprove = autoApprove,
            ExpectedSha256 = expected == null ? null : CommandLineOptions.TryReadExpectedSha256([.. expected.SelectMany(hash => new[] { "--expect-sha256", hash })], out string[]? parsed, out _) ? parsed : throw new ArgumentException("invalid hash"),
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
