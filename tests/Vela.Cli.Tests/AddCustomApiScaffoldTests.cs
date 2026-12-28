using System;
using System.Collections.Generic;
using System.IO;
using Vela.Cli;
using Xunit;
using static Vela.Cli.CliExitCodes;

namespace Vela.Cli.Tests;

// vela#778 (#765 #766 #767): `vela add customapi` generates a Custom API ready to call: the class named after the
// message (<Name>CustomApi for prefix_<Name>), a readable display name, the --description, and the --in / --out
// parameters registered and typed; `vela add test` pins those parameters.
public class AddCustomApiScaffoldTests
{
    [Theory]
    [InlineData("GetMyThings", "GetMyThings", "GetMyThingsCustomApi")]
    [InlineData("ScoreCustomApi", "Score", "ScoreCustomApi")]   // the suffix is not doubled
    [InlineData("Scorecustomapi", "Score", "ScoreCustomApi")]
    [InlineData("CustomApi", "CustomApi", "CustomApiCustomApi")] // nothing would be left of the name
    public void The_class_is_the_stem_of_the_message_plus_CustomApi(string name, string stem, string className)
    {
        Assert.Equal(stem, CustomApiScaffold.Stem(name));
        Assert.Equal(className, CustomApiScaffold.ClassName(name));
    }

    [Theory]
    [InlineData("GetMyThings", "Get my things")]
    [InlineData("ExportCRMData", "Export CRM data")]
    [InlineData("Ping", "Ping")]
    [InlineData("Sync2Erp", "Sync 2 erp")]
    [InlineData("get_items", "Get items")]
    [InlineData("ABC", "ABC")]
    public void The_display_name_splits_the_words_of_the_name(string stem, string displayName)
    {
        Assert.Equal(displayName, CustomApiScaffold.DisplayName(stem));
    }

    [Theory]
    [InlineData("ItemId:guid", false, "ItemId", "Guid", false, null)]
    [InlineData("Note:string?", false, "Note", "string", true, null)]
    [InlineData("Since:DateTime?=When to start.", false, "Since", "DateTime", true, "When to start.")]
    [InlineData("Tags:string[]", false, "Tags", "string[]", false, null)]
    [InlineData("Owner:EntityReference=Who: the owner = a user", true, "Owner", "EntityReference", false, "Who: the owner = a user")]
    [InlineData("Kind:picklist=", true, "Kind", "OptionSetValue", false, null)]
    public void A_parameter_reads_name_type_optionality_and_description(string spec, bool output, string name, string type, bool optional, string? description)
    {
        CustomApiScaffoldParameter parameter = Assert.IsType<CustomApiScaffoldParameter>(CustomApiScaffold.Parse(spec, output, out string error));

        Assert.Equal(string.Empty, error);
        Assert.Equal(new CustomApiScaffoldParameter(name, type, optional, description), parameter);
    }

    [Theory]
    [InlineData("ItemId", false, "Expected Name:type")]
    [InlineData(":guid", false, "Expected Name:type")]
    [InlineData("ItemId:", false, "Expected Name:type")]
    [InlineData("2nd:guid", false, "C# identifier")]
    [InlineData("Item Id:guid", false, "C# identifier")]
    [InlineData("Count:long", false, "Unsupported --in type 'long'")]
    [InlineData("Level:string?", true, "no optionality")]
    public void An_invalid_parameter_is_refused_with_the_reason(string spec, bool output, string reason)
    {
        Assert.Null(CustomApiScaffold.Parse(spec, output, out string error));
        Assert.Contains(reason, error);
    }

    [Theory]
    [InlineData(new[] { "Id:guid", "id:string" }, new string[0], "declared twice")]
    [InlineData(new string[0], new[] { "Results:string" }, "member of the generated request/response")]
    public void A_duplicate_or_reserved_parameter_name_is_refused(string[] inputs, string[] outputs, string reason)
    {
        Assert.False(CustomApiScaffold.TryParseAll(inputs, outputs, out _, out _, out string error));
        Assert.Contains(reason, error);
    }

    [Fact]
    public void A_global_custom_api_registers_reads_and_writes_its_parameters()
    {
        RunInProject((project, dir) =>
        {
            Assert.Equal(ExitSuccess, AddCommand.Run(["customapi", "GetMyThings", "--global", "--function", "--prefix", "acme",
                "--description", "Returns the open items of the caller.", "--in", "ItemId:guid=The item.", "--in", "Note:string?", "--in", "Count:int?",
                "--out", "Level:string=The level.", "--out", "Owner:entityreference", "--project", project]));

            string content = File.ReadAllText(Path.Combine(dir, "GlobalCustomApis", "GetMyThingsCustomApi.cs")).Replace("\r\n", "\n");
            Assert.Contains("public sealed class GetMyThingsCustomApi(", content);
            Assert.Contains("public const string UniqueName = \"acme_GetMyThings\";", content);
            Assert.Contains(".DisplayName(\"Get my things\")", content);
            Assert.Contains(".Description(\"Returns the open items of the caller.\")", content);
            Assert.Contains(".RequestParameter<Guid>(\"ItemId\", description: \"The item.\")", content);
            Assert.Contains(".RequestParameter<string>(\"Note\", optional: true, description: \"TODO: describe this input and when to send it.\")", content);
            Assert.Contains(".RequestParameter<int?>(\"Count\", optional: true,", content);
            Assert.Contains(".ResponseParameter<string>(\"Level\", \"The level.\")", content);
            Assert.Contains(".ResponseParameter<EntityReference>(\"Owner\", \"TODO: describe this value.\");", content);
            Assert.Contains("var itemId = ctx.GetInputParameter<Guid>(\"ItemId\");", content);
            Assert.Contains("ctx.SetOutputParameter(\"Level\", string.Empty);", content);
            Assert.Contains("// ctx.SetOutputParameter(\"Owner\", ...);", content);
            Assert.Contains("    using System;\n    using Microsoft.Xrm.Sdk;\n", content);
            Assert.DoesNotContain("Result", content); // the outputs replace the function's placeholder
        });
    }

    [Fact]
    public void A_global_custom_api_without_sdk_types_has_no_unused_using()
    {
        RunInProject((project, dir) =>
        {
            Assert.Equal(ExitSuccess, AddCommand.Run(["customapi", "Ping", "--global", "--prefix", "acme", "--in", "Note:string", "--project", project]));

            string content = File.ReadAllText(Path.Combine(dir, "GlobalCustomApis", "PingCustomApi.cs"));
            Assert.DoesNotContain("using System;", content);
            Assert.DoesNotContain("using Microsoft.Xrm.Sdk;", content);
        });
    }

    [Fact]
    public void A_bound_custom_api_types_its_parameters_on_the_request_and_response()
    {
        RunInProject((project, dir) =>
        {
            Assert.Equal(ExitSuccess, AddCommand.Run(["customapi", "ScoreCustomApi", "--entity", "Account", "--prefix", "acme", "--display-name", "Score the account",
                "--in", "Threshold:int?=Send it to override the default.", "--in", "Event:string", "--out", "Score:decimal", "--project", project]));

            string content = File.ReadAllText(Path.Combine(dir, "Account", "CustomApis", "ScoreCustomApi.cs")).Replace("\r\n", "\n");
            Assert.Contains("CustomApiBase<ScoreRequest, ScoreResponse>", content);
            Assert.Contains("public const string UniqueName = \"acme_Score\";", content);
            Assert.Contains(".DisplayName(\"Score the account\")", content);
            Assert.Contains(".Description(\"TODO: describe this Custom API.\")", content);
            Assert.Contains("                .Request(r => r\n                    .Add(x => x.Threshold, optional: true, description: \"Send it to override the default.\")\n                    .Add(x => x.Event, optional: false,", content);
            Assert.Contains("                .Response(r => r\n                    .Add(x => x.Score, optional: false, description: \"TODO: describe this value.\"));", content);
            Assert.Contains("public ScoreRequest() : base(ScoreCustomApi.UniqueName)", content);
            Assert.Contains("        /// <summary>Send it to override the default.</summary>\n        public int? Threshold\n        {\n            get => Get<int?>();", content);
            Assert.Contains("public decimal Score\n", content);
            Assert.Contains("return new ScoreResponse() { Score = 0m };", content);
        });
    }

    [Fact]
    public void An_invalid_parameter_fails_and_writes_nothing()
    {
        RunInProject((project, dir) =>
        {
            Assert.Equal(ExitInvalidArguments, AddCommand.Run(["customapi", "Ping", "--global", "--prefix", "acme", "--in", "Count:long", "--project", project]));
            Assert.False(Directory.Exists(Path.Combine(dir, "GlobalCustomApis")));
        });
    }

    [Fact]
    public void The_test_of_a_global_custom_api_pins_its_parameters()
    {
        RunInSolution((plugins, tests, testsDir) =>
        {
            Assert.Equal(ExitSuccess, AddCommand.Run(["customapi", "Lookup", "--global", "--function", "--prefix", "acme",
                "--in", "Key:string", "--in", "Count:int?", "--in", "Tags:string[]", "--out", "Found:bool", "--out", "Ref:entityreference", "--project", plugins]));

            Assert.Equal(ExitSuccess, AddCommand.Run(["test", "Lookup", "--kind", "customapi", "--project", tests]));

            string content = File.ReadAllText(Path.Combine(testsDir, "GlobalCustomApis", "LookupCustomApiTests.cs"));
            Assert.Contains("public void Declares_Its_Parameters()", content);
            Assert.Contains("Assert.Equal(new[] { \"Key: System.String\", \"Count?: System.Int32\", \"Tags: System.String[]\" }, definition.InputParameters.Select(Pin));", content);
            Assert.Contains("Assert.Equal(new[] { \"Found: System.Boolean\", \"Ref: Microsoft.Xrm.Sdk.EntityReference\" }, definition.OutputParameters.Select(Pin));", content);
            Assert.Contains("using System.Linq;", content);
            Assert.Contains("Assert.Equal(\"acme_Lookup\", definition.UniqueName);", content);
        });
    }

    [Fact]
    public void The_test_of_a_bound_custom_api_pins_its_typed_parameters()
    {
        RunInSolution((plugins, tests, testsDir) =>
        {
            Assert.Equal(ExitSuccess, AddCommand.Run(["customapi", "Score", "--entity", "Account", "--prefix", "acme",
                "--in", "Threshold:int?", "--in", "Since:datetime", "--out", "Score:decimal", "--project", plugins]));

            Assert.Equal(ExitSuccess, AddCommand.Run(["test", "Score", "--kind", "customapi", "--entity", "Account", "--project", tests]));

            string content = File.ReadAllText(Path.Combine(testsDir, "Account", "CustomApis", "ScoreCustomApiTests.cs"));
            Assert.Contains("Assert.Equal(new[] { \"Threshold?: System.Int32\", \"Since: System.DateTime\" }, definition.InputParameters.Select(Pin));", content);
            Assert.Contains("Assert.Equal(new[] { \"Score: System.Decimal\" }, definition.OutputParameters.Select(Pin));", content);
        });
    }

    [Fact]
    public void The_test_of_a_custom_api_without_parameters_pins_nothing()
    {
        RunInSolution((plugins, tests, testsDir) =>
        {
            Assert.Equal(ExitSuccess, AddCommand.Run(["customapi", "Touch", "--global", "--prefix", "acme", "--project", plugins]));

            Assert.Equal(ExitSuccess, AddCommand.Run(["test", "Touch", "--kind", "customapi", "--project", tests]));

            string content = File.ReadAllText(Path.Combine(testsDir, "GlobalCustomApis", "TouchCustomApiTests.cs"));
            Assert.DoesNotContain("Declares_Its_Parameters", content);
            Assert.DoesNotContain("using System.Linq;", content);
        });
    }

    // Hand-written registrations the reader cannot type (an early-bound or unknown type, a computed name) give no pin
    // rather than a wrong one.
    [Theory]
    [InlineData(".RequestParameter<string>(\"Note\").RequestParameter<Contact>(\"Who\")")]
    [InlineData(".RequestParameter<string>(NoteName)")]
    public void A_parameter_the_reader_cannot_type_gives_no_pin(string registration)
    {
        string source = "namespace N { public sealed class Api : CustomApiBase { protected override void RegisterCustomApi() { RegisterCustomApi(\"a_b\", h)" + registration + "; } } }";
        AddTestSources.SourceClass api = new("Api", "N", ": CustomApiBase", source.Substring(source.IndexOf("class", StringComparison.Ordinal)), source, "Api.cs");

        Assert.Null(AddTestSources.CustomApiParameters(api, [api], null, null));
    }

    [Fact]
    public void Positional_and_named_optional_flags_are_both_read()
    {
        string source = "class Api : CustomApiBase { void R() { RegisterCustomApi(\"a_b\", h).RequestParameter<int>(\"A\", true).RequestParameter<int>(\"B\", optional: true, description: \"x, true\").RequestParameter<int>(\"C\", false, \"true\"); } }";
        AddTestSources.SourceClass api = new("Api", "N", ": CustomApiBase", source, source, "Api.cs");

        (List<AddTestSources.DeclaredParameter> inputs, _) = AddTestSources.CustomApiParameters(api, [api], null, null)!.Value;

        Assert.Equal(new[] { "A?: System.Int32", "B?: System.Int32", "C: System.Int32" }, inputs.ConvertAll(p => p.Pin));
    }

    private static void RunInProject(Action<string, string> action)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vela-addapi-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string project = Path.Combine(dir, "Acme.Plugins.csproj");
            File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><RootNamespace>Acme.Plugins</RootNamespace></PropertyGroup></Project>");
            action(project, dir);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void RunInSolution(Action<string, string, string> action)
    {
        string root = Path.Combine(Path.GetTempPath(), "vela-addapitest-" + Guid.NewGuid().ToString("N"));
        try
        {
            string pluginsDir = Path.Combine(root, "src", "Acme.Plugins");
            string testsDir = Path.Combine(root, "tests", "Acme.Plugins.Tests");
            Directory.CreateDirectory(pluginsDir);
            Directory.CreateDirectory(testsDir);
            File.WriteAllText(Path.Combine(root, "Acme.slnx"), "<Solution />");
            string plugins = Path.Combine(pluginsDir, "Acme.Plugins.csproj");
            File.WriteAllText(plugins, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><RootNamespace>Acme.Plugins</RootNamespace></PropertyGroup></Project>");
            string tests = Path.Combine(testsDir, "Acme.Plugins.Tests.csproj");
            File.WriteAllText(tests,
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><RootNamespace>Acme.Plugins.Tests</RootNamespace></PropertyGroup>" +
                "<ItemGroup><ProjectReference Include=\"..\\..\\src\\Acme.Plugins\\Acme.Plugins.csproj\" /></ItemGroup></Project>");
            action(plugins, tests, testsDir);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
