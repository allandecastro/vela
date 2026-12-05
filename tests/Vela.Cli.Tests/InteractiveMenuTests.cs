using Vela.Cli;
using Xunit;

namespace Vela.Cli.Tests;

public class InteractiveMenuTests
{
    [Fact]
    public void ComposeModelsArgs_BySolution_UsesSolutionScopeAndInteractive()   // B8
    {
        Assert.Equal(["models", "--solution", "zava_core", "--interactive"],
            InteractiveMenu.ComposeModelsArgs(bySolution: true, "zava_core"));
    }

    [Fact]
    public void ComposeModelsArgs_ByTables_UsesEntitiesScopeAndInteractive()   // B8
    {
        Assert.Equal(["models", "--entities", "account,contact", "--interactive"],
            InteractiveMenu.ComposeModelsArgs(bySolution: false, "account,contact"));
    }

    [Fact]
    public void ComposeInitArgs_IncludesAllProjects_ByDefault()
    {
        string[] args = InteractiveMenu.ComposeInitArgs("ZavaSales", "Zava", ".", integrations: true, tests: true, console: true);

        Assert.Equal(["init", "--name", "ZavaSales", "--prefix", "Zava", "--output", "."], args);
    }

    [Fact]
    public void ComposeInitArgs_AddsSkipFlags_WhenProjectsDisabled()
    {
        string[] args = InteractiveMenu.ComposeInitArgs("X", "X", "/tmp", integrations: false, tests: false, console: false, samples: true);

        Assert.Equal(["init", "--name", "X", "--prefix", "X", "--output", "/tmp", "--samples", "--no-integrations", "--no-tests", "--no-console"], args);
    }

    [Fact]
    public void ComposeInitArgs_Minimal_OmitsTheDemoOnlyProjectFlags()
    {
        // Without samples the Integrations/ConsoleApp projects do not exist, so their flags are never emitted.
        string[] args = InteractiveMenu.ComposeInitArgs("X", "X", "/tmp", integrations: false, tests: false, console: false);

        Assert.Equal(["init", "--name", "X", "--prefix", "X", "--output", "/tmp", "--no-tests"], args);
    }

    [Theory]
    [InlineData("ZavaSales", true, true)]    // derives 'zavasales' (9 characters): invalid, so the wizard must ask
    [InlineData("ZavaSales", false, false)]  // minimal: no sample Custom API needs one
    [InlineData("Zava", true, false)]        // derives 'zava': valid
    public void NeedsPublisherPrefix_OnlyWhenSamplesDeriveAnInvalidOne(string prefix, bool samples, bool expected)   // review
    {
        Assert.Equal(expected, InteractiveMenu.NeedsPublisherPrefix(prefix, samples));
    }

    [Fact]
    public void ComposeInitArgs_WithAPublisherPrefix_ParsesForASamplesSolutionWhoseDerivedPrefixIsInvalid()   // review
    {
        // Without --publisher-prefix, `init ZavaSales --samples` is refused; the wizard passes the prompted one.
        string[] args = InteractiveMenu.ComposeInitArgs("ZavaSales", "ZavaSales", "/tmp/out", integrations: true, tests: true, console: true, samples: true, publisherPrefix: "zava");

        Assert.Equal(["init", "--name", "ZavaSales", "--prefix", "ZavaSales", "--output", "/tmp/out", "--publisher-prefix", "zava", "--samples"], args);
        Assert.True(ScaffoldOptions.TryParse(args[1..], out ScaffoldOptions options, out _));
        Assert.Equal("zava", options.PublisherPrefix);
        Assert.False(ScaffoldOptions.TryParse(InteractiveMenu.ComposeInitArgs("ZavaSales", "ZavaSales", "/tmp/out", true, true, true, samples: true)[1..], out _, out _));
    }

    [Fact]
    public void ComposeInitArgs_RoundTripsThroughScaffoldOptions()
    {
        string[] args = InteractiveMenu.ComposeInitArgs("ZavaSales", "Zava.CRM", "/tmp/out", integrations: false, tests: false, console: true, samples: true);

        bool ok = ScaffoldOptions.TryParse(args[1..], out ScaffoldOptions options, out _);

        Assert.True(ok);
        Assert.Equal("ZavaSales", options.SolutionName);
        Assert.Equal("Zava.CRM", options.Prefix);
        Assert.Equal("/tmp/out", options.OutputDirectory);
        Assert.False(options.IncludeIntegrations);
        Assert.False(options.IncludeTests);
        Assert.True(options.IncludeConsole);
        Assert.True(options.IncludeSamples);
    }

    [Theory]
    [InlineData(true, new[] { "apply", "--interactive", "--auto-approve" })]
    [InlineData(false, new[] { "plan", "--interactive" })]
    public void ComposeApplyArgs_TogglesExecute(bool execute, string[] expected)
    {
        Assert.Equal(expected, InteractiveMenu.ComposeApplyArgs(execute));
    }

    [Fact]
    public void ComposeAddArgs_Plugin_IncludesEntityAndMessage()
    {
        string[] args = InteractiveMenu.ComposeAddArgs("plugin", "AccountValidatorPlugin", "Account", "Update", null, null, function: false, filteringAttributes: "Name,Telephone1");

        Assert.Equal(["plugin", "AccountValidatorPlugin", "--entity", "Account", "--message", "Update", "--filtering-attributes", "Name,Telephone1"], args);
    }

    [Fact]
    public void ComposeAddArgs_CustomApi_Function_Global_AddsFunctionFlagAndNoEntity()
    {
        string[] args = InteractiveMenu.ComposeAddArgs("customapi", "GetScore", null, null, null, null, function: true);

        Assert.Equal(["customapi", "GetScore", "--function"], args);
    }

    [Fact]
    public void ComposeAddArgs_CustomApi_PassesThePromptedPrefix()   // #575
    {
        string[] args = InteractiveMenu.ComposeAddArgs("customapi", "GetScore", null, null, null, null, function: true, publisherPrefix: "zava");

        Assert.Equal(["customapi", "GetScore", "--function", "--prefix", "zava"], args);
    }

    [Fact]
    public void ComposeInitArgs_PassesTheSolution_AndRoundTrips()   // #575
    {
        string[] args = InteractiveMenu.ComposeInitArgs("ZavaSales", "Zava", "/tmp/out", integrations: false, tests: true, console: false, publisherPrefix: "zava", solution: "ZavaCore");

        Assert.Equal(["init", "--name", "ZavaSales", "--prefix", "Zava", "--output", "/tmp/out", "--publisher-prefix", "zava", "--solution", "ZavaCore"], args);
        Assert.True(ScaffoldOptions.TryParse(args[1..], out ScaffoldOptions options, out _));
        Assert.Equal("ZavaCore", options.SolutionUniqueName);
    }

    [Fact]
    public void ComposeAddArgs_Test_PutsKindFirst()
    {
        string[] args = InteractiveMenu.ComposeAddArgs("test", "ExportContact", "Contact", null, null, "customapi", function: false);

        Assert.Equal(["test", "ExportContact", "--kind", "customapi", "--entity", "Contact"], args);
    }

    [Fact]
    public void ComposeAddArgs_Step_IncludesHandler()
    {
        string[] args = InteractiveMenu.ComposeAddArgs("step", "AccountRouterPlugin", "Account", "Update", "HandleUpdate", null, function: false);

        Assert.Equal(["step", "AccountRouterPlugin", "--entity", "Account", "--message", "Update", "--handler", "HandleUpdate"], args);
    }

    [Fact]
    public void ToolInfo_Version_IsPopulatedWithoutBuildMetadata()
    {
        string version = ToolInfo.Version;

        Assert.False(string.IsNullOrWhiteSpace(version));
        Assert.DoesNotContain("+", version);
    }
}
