using Vela.Cli;
using Xunit;
using static Vela.Cli.CliExitCodes;

namespace Vela.Cli.Tests;

public class ScaffoldOptionsTests
{
    [Theory]
    [InlineData("..")]     // A1: path traversal - would delete outside the target tree on --force
    [InlineData(".")]
    [InlineData("...")]
    [InlineData("-x")]
    [InlineData(".hidden")]
    public void IsValidSolutionName_RejectsTraversalAndLeadingPunctuation(string name) =>
        Assert.False(ScaffoldOptions.IsValidSolutionName(name));

    [Theory]
    [InlineData("ZavaSales")]
    [InlineData("Zava.Sales")]
    [InlineData("zava-sales_1")]
    public void IsValidSolutionName_AcceptsNormalNames(string name) =>
        Assert.True(ScaffoldOptions.IsValidSolutionName(name));

    [Theory]
    [InlineData("CON")]        // B9: Windows reserved device names are unusable as folder/file names
    [InlineData("nul")]
    [InlineData("COM1")]
    [InlineData("LPT9")]
    [InlineData("CON.txt")]    // reserved even with an extension
    public void IsValidSolutionName_RejectsWindowsReservedNames(string name) =>
        Assert.False(ScaffoldOptions.IsValidSolutionName(name));

    [Fact]
    public void TryParse_RejectsInvalidCoreVersion()   // A13
    {
        Assert.False(ScaffoldOptions.TryParse(["ZavaSales", "--prefix", "Zava", "--core-version", "abc\" /><Foo"], out _, out int exitCode));
        Assert.Equal(ExitInvalidArguments, exitCode);
    }

    [Theory]   // CLI-001: the non-interactive path must reject Windows reserved device names, not just the regex.
    [InlineData("CON")]
    [InlineData("COM1")]
    [InlineData("NUL.txt")]
    public void TryParse_RejectsWindowsReservedSolutionName(string name)
    {
        Assert.False(ScaffoldOptions.TryParse([name, "--prefix", "Zava"], out _, out int exitCode));
        Assert.Equal(ExitInvalidArguments, exitCode);
    }

    [Fact]
    public void TryParse_RejectsUnknownOption()
    {
        // A misspelled --prefix must fail fast, not be silently ignored (and then scaffold with a wrong prefix).
        Assert.False(ScaffoldOptions.TryParse(["ZavaSales", "--prefx", "Zava"], out _, out int exitCode));
        Assert.Equal(ExitInvalidArguments, exitCode);
    }

    [Theory]
    [InlineData("Vela")]
    [InlineData("vela")]
    [InlineData("VELA")]
    public void TryParse_RejectsVelaPrefix_WhichCollidesWithFrameworkPackages(string prefix)
    {
        // {prefix}.Plugins == Vela.Plugins (case-insensitive) -> a project sharing the id of the package it
        // references -> NuGet NU1108 "Cycle detected". Must be rejected up front.
        Assert.False(ScaffoldOptions.TryParse(["ZavaSales", "--prefix", prefix], out _, out int exitCode));
        Assert.Equal(ExitInvalidArguments, exitCode);
    }

    [Fact]
    public void TryParse_AcceptsKnownOptions_AndBareDoubleDash()
    {
        Assert.True(ScaffoldOptions.TryParse(["ZavaSales", "--prefix", "Zava", "--", "--force"], out _, out int exitCode));
        Assert.Equal(ExitSuccess, exitCode);
    }

    [Fact]
    public void TryParse_AppliesDefaults_WhenOnlyNameProvided()
    {
        bool ok = ScaffoldOptions.TryParse(["--name", "ZavaSales"], out ScaffoldOptions options, out int exitCode);

        Assert.True(ok);
        Assert.Equal(ExitSuccess, exitCode);
        Assert.Equal("ZavaSales", options.SolutionName);
        Assert.Equal("ZavaSales", options.Prefix);
        Assert.Equal(".", options.OutputDirectory);
        // A-53: minimal by default - no samples, no demo-only projects, but the (empty) test project.
        Assert.False(options.IncludeSamples);
        Assert.False(options.IncludeConsole);
        Assert.False(options.IncludeIntegrations);
        Assert.True(options.IncludeTests);
        Assert.Equal(ScaffoldOptions.DefaultCoreVersion, options.CoreVersion);
        Assert.False(options.CoreVersionPinned);
        Assert.Null(options.PublisherPrefix);
        Assert.False(options.Force);
    }

    [Fact]
    public void TryParse_Samples_EnablesTheDemosAndTheirProjects()
    {
        Assert.True(ScaffoldOptions.TryParse(["ZavaSales", "--prefix", "Zava", "--samples"], out ScaffoldOptions options, out _));

        Assert.True(options.IncludeSamples);
        Assert.True(options.IncludeConsole);
        Assert.True(options.IncludeIntegrations);
        Assert.True(options.IncludeTests);
    }

    [Fact]
    public void TryParse_Samples_StillHonorsExplicitExclusions()
    {
        Assert.True(ScaffoldOptions.TryParse(["ZavaSales", "--prefix", "Zava", "--samples", "--no-console", "--no-integrations", "--no-tests"], out ScaffoldOptions options, out _));

        Assert.True(options.IncludeSamples);
        Assert.False(options.IncludeConsole);
        Assert.False(options.IncludeIntegrations);
        Assert.False(options.IncludeTests);
    }

    [Fact]
    public void TryParse_Rejects_SamplesWithMinimal()
    {
        Assert.False(ScaffoldOptions.TryParse(["ZavaSales", "--samples", "--minimal"], out _, out int exitCode));
        Assert.Equal(ExitInvalidArguments, exitCode);
    }

    [Theory]
    [InlineData("--core-version", "0.9.1")]
    [InlineData("--core-version=0.9.1", null)]
    public void TryParse_CoreVersion_IsPinned_InBothForms(string first, string? second)   // A-50
    {
        string[] args = second is null ? ["ZavaSales", first] : ["ZavaSales", first, second];
        Assert.True(ScaffoldOptions.TryParse(args, out ScaffoldOptions options, out _));

        Assert.Equal("0.9.1", options.CoreVersion);
        Assert.True(options.CoreVersionPinned);
    }

    [Theory]
    [InlineData("--verbose")]
    [InlineData("-v")]
    public void TryParse_AcceptsVerbose(string flag)   // A-50: init used to reject --verbose as unknown
    {
        Assert.True(ScaffoldOptions.TryParse(["ZavaSales", flag], out ScaffoldOptions options, out _));
        Assert.True(options.Verbose);
    }

    [Fact]
    public void TryParse_PublisherPrefix_IsLowerCasedAndRecorded()   // A-50
    {
        Assert.True(ScaffoldOptions.TryParse(["ZavaSales", "--prefix", "Zava.Sales", "--publisher-prefix", "ZS"], out ScaffoldOptions options, out _));

        Assert.Equal("zs", options.PublisherPrefix);
        Assert.Equal("zs", options.EffectivePublisherPrefix);
    }

    [Fact]
    public void TryParse_PublisherPrefix_DefaultsToTheDerivedPrefix()
    {
        Assert.True(ScaffoldOptions.TryParse(["ZavaSales", "--prefix", "Zava"], out ScaffoldOptions options, out _));

        Assert.Null(options.PublisherPrefix);
        Assert.Equal("zava", options.EffectivePublisherPrefix);
    }

    [Theory]
    [InlineData("z")]           // too short
    [InlineData("zavasales")]   // 9 characters: too long
    [InlineData("1abc")]        // must start with a letter
    [InlineData("za_va")]       // alphanumeric only
    [InlineData("mscrmx")]      // reserved
    public void TryParse_Rejects_AnInvalidPublisherPrefix(string value)
    {
        Assert.False(ScaffoldOptions.TryParse(["ZavaSales", "--publisher-prefix", value], out _, out int exitCode));
        Assert.Equal(ExitInvalidArguments, exitCode);
    }

    [Fact]
    public void TryParse_Samples_RequireAValidPublisherPrefix_WhenTheDerivedOneIsNot()
    {
        // "ZavaSales" derives "zavasales" (9 chars), not a valid publisher prefix: the sample Custom APIs would be
        // unregistrable, so --samples asks for --publisher-prefix instead of guessing...
        Assert.False(ScaffoldOptions.TryParse(["ZavaSales", "--samples"], out _, out int exitCode));
        Assert.Equal(ExitInvalidArguments, exitCode);

        // ...while the minimal scaffold, which emits no Custom API, does not need it.
        Assert.True(ScaffoldOptions.TryParse(["ZavaSales"], out _, out _));
        Assert.True(ScaffoldOptions.TryParse(["ZavaSales", "--samples", "--publisher-prefix", "zava"], out ScaffoldOptions options, out _));
        Assert.Equal("zava", options.EffectivePublisherPrefix);
    }

    [Fact]
    public void TryParse_ManagedIdentity_RequiresAValidPublisherPrefix_AndPrefixesTheIntegrationsPackageId()
    {
        // The signed Integrations package is named with the publisher prefix before signing (renaming it at apply
        // --solution time would break the signature), so an invalid derived prefix is refused here too.
        Assert.False(ScaffoldOptions.TryParse(["ZavaSales", "--managed-identity"], out _, out int exitCode));
        Assert.Equal(ExitInvalidArguments, exitCode);

        Assert.True(ScaffoldOptions.TryParse(["ZavaSales", "--prefix", "Zava", "--managed-identity", "--publisher-prefix", "zs"], out ScaffoldOptions options, out _));
        Assert.Equal("zs_Zava.Integrations", options.IntegrationsPackageId);

        Assert.True(ScaffoldOptions.TryParse(["ZavaSales", "--prefix", "Zava", "--integrations"], out ScaffoldOptions unsigned, out _));
        Assert.Equal("Zava.Integrations", unsigned.IntegrationsPackageId);
    }

    [Fact]
    public void PluginsPackageId_CarriesTheKnownPublisherPrefix_AndStaysUnprefixedWithoutOne()
    {
        // An explicit --publisher-prefix names every plugin package, minimal scaffold included.
        Assert.True(ScaffoldOptions.TryParse(["VpmiSales", "--prefix", "Vpmi", "--publisher-prefix", "vpmi", "--integrations"], out ScaffoldOptions given, out _));
        Assert.Equal("vpmi", given.KnownPublisherPrefix);
        Assert.Equal("vpmi_Vpmi.Plugins", given.PluginsPackageId);
        Assert.Equal("vpmi_Vpmi.Integrations", given.IntegrationsPackageId);

        // --samples and --managed-identity already rely on the derived prefix, so the packages take it too.
        Assert.True(ScaffoldOptions.TryParse(["ZavaSales", "--prefix", "Zava", "--samples"], out ScaffoldOptions samples, out _));
        Assert.Equal("zava_Zava.Plugins", samples.PluginsPackageId);
        Assert.Equal("zava_Zava.Integrations", samples.IntegrationsPackageId);
        Assert.True(ScaffoldOptions.TryParse(["ZavaSales", "--prefix", "Zava", "--managed-identity"], out ScaffoldOptions signed, out _));
        Assert.Equal("zava_Zava.Plugins", signed.PluginsPackageId);

        // A minimal scaffold never guesses: apply --solution adds the solution's prefix.
        Assert.True(ScaffoldOptions.TryParse(["ZavaSales", "--prefix", "Zava"], out ScaffoldOptions minimal, out _));
        Assert.Null(minimal.KnownPublisherPrefix);
        Assert.Equal("Zava.Plugins", minimal.PluginsPackageId);
    }

    [Theory]
    [InlineData("--minimal")]
    [InlineData("--no-demos")]
    public void TryParse_Minimal_IsAnAcceptedAliasOfTheDefault(string flag)
    {
        Assert.True(ScaffoldOptions.TryParse(["ZavaSales", "--prefix", "Zava", flag], out ScaffoldOptions options, out _));

        Assert.False(options.IncludeSamples);
        // The demo-only projects are off; the (empty) test project stays, as in the default.
        Assert.False(options.IncludeConsole);
        Assert.False(options.IncludeIntegrations);
        Assert.True(options.IncludeTests);
    }

    [Fact]
    public void TryParse_Minimal_StillHonorsExplicitWebResources()
    {
        // Web resources are a separate (opt-in) project, not demo plugin content, so an explicit request wins.
        Assert.True(ScaffoldOptions.TryParse(["ZavaSales", "--prefix", "Zava", "--minimal", "--web-resources"], out ScaffoldOptions options, out _));

        Assert.False(options.IncludeSamples);
        Assert.True(options.IncludeWebResources);
    }

    [Fact]
    public void TryParse_WebResources_OffByDefault()
    {
        Assert.True(ScaffoldOptions.TryParse(["MySolution"], out ScaffoldOptions options, out _));
        Assert.False(options.IncludeWebResources);
    }

    [Fact]
    public void TryParse_WebResourcesFlag_EnablesWithDefaults()
    {
        Assert.True(ScaffoldOptions.TryParse(["MySolution", "--web-resources"], out ScaffoldOptions options, out _));

        Assert.True(options.IncludeWebResources);
        Assert.Equal(ScaffoldOptions.SuggestGlobalName("MySolution"), options.WebResourceNamespace); // "mysolution"
        Assert.Equal("dist", options.WebResourcesFolder);
    }

    [Fact]
    public void TryParse_WebResources_ReadsNamespaceAndFolder()
    {
        Assert.True(ScaffoldOptions.TryParse(
            ["MySolution", "--web-resources", "--web-resources-namespace", "adc.sales", "--web-resources-folder", "dist"],
            out ScaffoldOptions options, out _));

        Assert.Equal("adc.sales", options.WebResourceNamespace);
        Assert.Equal("dist", options.WebResourcesFolder);
    }

    [Fact]
    public void TryParse_InvalidWebResourcesNamespace_Fails()
    {
        bool ok = ScaffoldOptions.TryParse(
            ["MySolution", "--web-resources", "--web-resources-namespace", "9bad"], out _, out int exitCode);

        Assert.False(ok);
        Assert.Equal(ExitInvalidArguments, exitCode);
    }

    [Fact]
    public void TryParse_InvalidWebResourcesFolder_Fails()
    {
        bool ok = ScaffoldOptions.TryParse(
            ["MySolution", "--web-resources", "--web-resources-folder", "a/b"], out _, out int exitCode);

        Assert.False(ok);
        Assert.Equal(ExitInvalidArguments, exitCode);
    }

    [Fact]
    public void TryParse_ReadsNameFromPositional()
    {
        bool ok = ScaffoldOptions.TryParse(["ZavaSales"], out ScaffoldOptions options, out _);

        Assert.True(ok);
        Assert.Equal("ZavaSales", options.SolutionName);
    }

    [Fact]
    public void TryParse_ManagedIdentityDefaultsFalse_AndIsSetByFlagOrAlias()
    {
        Assert.True(ScaffoldOptions.TryParse(["MySolution"], out ScaffoldOptions plain, out _));
        Assert.False(plain.ManagedIdentity);

        Assert.True(ScaffoldOptions.TryParse(["MySolution", "--managed-identity", "--publisher-prefix", "my"], out ScaffoldOptions mi, out _));
        Assert.True(mi.ManagedIdentity);

        Assert.True(ScaffoldOptions.TryParse(["MySolution", "--mi", "--publisher-prefix", "my"], out ScaffoldOptions alias, out _));
        Assert.True(alias.ManagedIdentity);
    }

    [Fact]
    public void TryParse_Integrations_IncludesTheIntegrationsProject_WithoutTheSamples()
    {
        Assert.True(ScaffoldOptions.TryParse(["MySolution", "--integrations"], out ScaffoldOptions options, out _));

        Assert.True(options.IncludeIntegrations);
        Assert.False(options.IncludeSamples);
        Assert.False(options.IncludeConsole);
        Assert.False(options.ManagedIdentity);
        Assert.True(options.IncludeTests);
    }

    [Fact]
    public void TryParse_Default_HasNoIntegrationsProject()
    {
        Assert.True(ScaffoldOptions.TryParse(["MySolution"], out ScaffoldOptions options, out _));

        Assert.False(options.IncludeIntegrations);
    }

    [Theory]
    [InlineData("--managed-identity")]
    [InlineData("--mi")]
    public void TryParse_ManagedIdentity_ImpliesIntegrations(string flag)
    {
        Assert.True(ScaffoldOptions.TryParse(["MySolution", flag, "--publisher-prefix", "my"], out ScaffoldOptions options, out _));

        Assert.True(options.ManagedIdentity);
        Assert.True(options.IncludeIntegrations);
        Assert.False(options.IncludeSamples);
    }

    [Fact]
    public void TryParse_SamplesWithIntegrations_KeepsTheSamples()
    {
        Assert.True(ScaffoldOptions.TryParse(["MySolution", "--prefix", "Zava", "--samples", "--integrations"], out ScaffoldOptions options, out _));

        Assert.True(options.IncludeSamples);
        Assert.True(options.IncludeIntegrations);
    }

    [Theory]
    [InlineData("--integrations")]
    [InlineData("--managed-identity")]
    [InlineData("--mi")]
    public void TryParse_Rejects_IntegrationsRequest_WithNoIntegrations(string flag)
    {
        Assert.False(ScaffoldOptions.TryParse(["MySolution", flag, "--no-integrations"], out _, out int exitCode));
        Assert.Equal(ExitInvalidArguments, exitCode);

        Assert.False(ScaffoldOptions.TryParse(["MySolution", "--prefix", "Zava", "--samples", flag, "--no-integrations"], out _, out exitCode));
        Assert.Equal(ExitInvalidArguments, exitCode);
    }

    [Fact]
    public void TryParse_ResolvesPositionalName_AfterForceFlag()
    {
        // Boolean flags must not swallow a positional name (regression for the
        // TryReadFirstPositional value-skipping heuristic).
        bool ok = ScaffoldOptions.TryParse(["--force", "ZavaSales"], out ScaffoldOptions options, out _);

        Assert.True(ok);
        Assert.Equal("ZavaSales", options.SolutionName);
        Assert.True(options.Force);
    }

    [Fact]
    public void TryParse_ResolvesPositionalName_AfterNoConsoleFlag()
    {
        bool ok = ScaffoldOptions.TryParse(["--no-console", "ZavaSales"], out ScaffoldOptions options, out _);

        Assert.True(ok);
        Assert.Equal("ZavaSales", options.SolutionName);
        Assert.False(options.IncludeConsole);
    }

    [Fact]
    public void TryParse_DoesNotTreatOptionValueAsPositionalName()
    {
        // `--output build` must not let "build" become the solution name.
        bool ok = ScaffoldOptions.TryParse(["--prefix", "Zava", "--output", "build", "ZavaSales"], out ScaffoldOptions options, out _);

        Assert.True(ok);
        Assert.Equal("ZavaSales", options.SolutionName);
        Assert.Equal("build", options.OutputDirectory);
    }

    [Fact]
    public void TryParse_ParsesAllOptions()
    {
        string[] args =
        [
            "--name", "ZavaSales",
            "--prefix", "Zava.CRM",
            "--output", "/tmp/out",
            "--core-version", "2.1.0",
            "--force",
        ];

        bool ok = ScaffoldOptions.TryParse(args, out ScaffoldOptions options, out _);

        Assert.True(ok);
        Assert.Equal("Zava.CRM", options.Prefix);
        Assert.Equal("/tmp/out", options.OutputDirectory);
        Assert.Equal("2.1.0", options.CoreVersion);
        Assert.True(options.Force);
    }

    [Fact]
    public void TryParse_NoConsoleAndNoIntegrations_FlipFlags()
    {
        bool ok = ScaffoldOptions.TryParse(["--name", "X", "--no-console", "--no-integrations"], out ScaffoldOptions options, out _);

        Assert.True(ok);
        Assert.False(options.IncludeConsole);
        Assert.False(options.IncludeIntegrations);
    }

    [Fact]
    public void TryParse_Fails_WhenNameMissing()
    {
        bool ok = ScaffoldOptions.TryParse([], out _, out int exitCode);

        Assert.False(ok);
        Assert.Equal(ExitInvalidArguments, exitCode);
    }

    [Theory]
    [InlineData("9bad")]
    [InlineData("has space")]
    [InlineData(".leadingdot")]
    public void TryParse_Fails_OnInvalidPrefix(string prefix)
    {
        bool ok = ScaffoldOptions.TryParse(["--name", "Valid", "--prefix", prefix], out _, out int exitCode);

        Assert.False(ok);
        Assert.Equal(ExitInvalidArguments, exitCode);
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("bad/name")]
    public void TryParse_Fails_OnInvalidSolutionName(string name)
    {
        bool ok = ScaffoldOptions.TryParse(["--name", name], out _, out int exitCode);

        Assert.False(ok);
        Assert.Equal(ExitInvalidArguments, exitCode);
    }

    [Fact]
    public void SuggestPrefix_StripsInvalidCharacters()
    {
        Assert.Equal("ZavaSales", ScaffoldOptions.SuggestPrefix("Zava Sales"));
    }

    [Fact]
    public void SuggestPrefix_PrependsApp_WhenStartingWithDigit()
    {
        Assert.Equal("App360", ScaffoldOptions.SuggestPrefix("360"));
    }

    [Theory]
    [InlineData("My..App", "My.App")]
    [InlineData("My.App.", "My.App")]
    [InlineData(".My.App", "My.App")]
    [InlineData("Sales.2024", "Sales.App2024")]
    [InlineData("Zava.365", "Zava.App365")]
    public void SuggestPrefix_ProducesValidDottedPrefix(string name, string expected)
    {
        string prefix = ScaffoldOptions.SuggestPrefix(name);

        Assert.Equal(expected, prefix);
        Assert.True(ScaffoldOptions.IsValidPrefix(prefix));
    }

    [Fact]
    public void DefaultCoreVersion_IsTheLatestReleasedFramework()   // A-78: it had drifted to 0.28.0
    {
        // The offline fallback must be a published framework version, and the newest one: the CHANGELOG's latest
        // framework release heading. Releasing a framework version without bumping the constant fails here.
        string? dir = System.AppContext.BaseDirectory;
        string? changelog = null;
        for (int i = 0; i < 12 && dir is not null && changelog is null; i++)
        {
            string candidate = System.IO.Path.Combine(dir, "CHANGELOG.md");
            changelog = System.IO.File.Exists(candidate) ? candidate : null;
            dir = System.IO.Path.GetDirectoryName(dir);
        }

        Assert.NotNull(changelog);
        System.Text.RegularExpressions.Match latest = System.Text.RegularExpressions.Regex.Match(
            System.IO.File.ReadAllText(changelog!),
            @"^## \[(?<v>\d+\.\d+\.\d+)\] - \S+ \([^)]*Vela\.Plugins[^)]*\)",
            System.Text.RegularExpressions.RegexOptions.Multiline);

        Assert.True(latest.Success, "No framework release heading found in CHANGELOG.md.");
        Assert.Equal(ScaffoldOptions.DefaultCoreVersion, latest.Groups["v"].Value);
    }

    // #739 review: the scaffolded test projects target net10.0; a framework without a net10.0 build restores its net462
    // build through AssetTargetFallback and the tests do not compile, so `vela init` refuses such a version.
    [Theory]
    [InlineData("0.49.0", false)]
    [InlineData("0.49.9-preview", false)]
    [InlineData("0.9.1", false)]
    [InlineData(ScaffoldOptions.MinimumCoreVersionForTests, true)]
    [InlineData("0.50.1", true)]
    [InlineData("0.50", true)]      // NuGet reads it as 0.50.0 (#739 cross review)
    [InlineData("0.49", false)]
    [InlineData("0.49.0.9", false)]
    [InlineData("0.50.0.0", true)]
    [InlineData("0.50-rc.1", true)]
    [InlineData("0.0.0.1", false)]  // a revision is not the 0.0.0 local build (#824 Copilot)
    [InlineData("0.0", true)]
    [InlineData("1.0.0", true)]
    [InlineData("0.0.0-local", true)]   // a framework packed from the repository (the build smoke test)
    public void CoreVersionSupportsTests_RequiresTheNet10Build(string version, bool supported)
    {
        Assert.Equal(supported, ScaffoldOptions.CoreVersionSupportsTests(version));
    }
}
