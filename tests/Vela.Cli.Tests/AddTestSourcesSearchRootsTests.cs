using System;
using System.IO;
using Vela.Cli;
using Xunit;

namespace Vela.Cli.Tests;

// #739: the scaffolded test project targets net10.0 and compiles the plugin sources (a linked Compile Include) instead
// of referencing the net48 plugin project, so `vela add test` finds the class under test through that include.
public class AddTestSourcesSearchRootsTests
{
    [Fact]
    public void A_wildcard_Compile_Include_searches_the_directory_before_the_wildcard()
    {
        RunInSolution((root, testsDir, tests) =>
        {
            File.WriteAllText(tests, ScaffoldTemplates.TestsCsproj("Acme.Plugins.Tests", "Acme.Plugins", "Acme.Shared", "1.0.0"));

            string[] roots = AddTestSources.SearchRoots(tests, testsDir);

            // The Shared project (a ProjectReference) and the plugin sources (the Compile Include). The Shared
            // Messages folder of the *.Steps.cs include is inside the Shared project, already searched: not twice.
            Assert.Equal(
                [Path.Combine(root, "src", "Acme.Shared"), Path.Combine(root, "src", "Acme.Plugins")],
                roots);
        });
    }

    [Fact]
    public void The_scaffolded_test_project_finds_the_plugin_class_it_compiles()
    {
        RunInSolution((root, testsDir, tests) =>
        {
            File.WriteAllText(tests, ScaffoldTemplates.TestsCsproj("Acme.Plugins.Tests", "Acme.Plugins", "Acme.Shared", "1.0.0"));
            File.WriteAllText(Path.Combine(root, "src", "Acme.Plugins", "Account", "AccountPlugin.cs"),
                "namespace Acme.Plugins.Account { public class AccountPlugin : Vela.EntityPluginBase<Account> { } }");

            var classes = AddTestSources.FindClasses(AddTestSources.SearchRoots(tests, testsDir));

            Assert.Contains(classes, c => c.Name == "AccountPlugin");
        });
    }

    [Fact]
    public void An_include_with_a_property_or_a_missing_directory_is_skipped()
    {
        RunInSolution((root, testsDir, tests) =>
        {
            File.WriteAllText(tests,
                "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>" +
                "<Compile Include=\"$(SomeDir)\\**\\*.cs\" />" +
                "<Compile Include=\"..\\..\\src\\Missing\\**\\*.cs\" />" +
                "<Compile Include=\"..\\..\\src\\Acme.Plugins\\Single.cs;..\\..\\src\\Acme.Shared\\**\\*.cs\" />" +
                "</ItemGroup></Project>");

            string[] roots = AddTestSources.SearchRoots(tests, testsDir);

            // A single file searches its directory; ';' separates the patterns of one include.
            Assert.Equal(
                [Path.Combine(root, "src", "Acme.Plugins"), Path.Combine(root, "src", "Acme.Shared")],
                roots);
        });
    }

    // Copilot on #820: an include with no directory is the project directory. With a Shared reference present there is
    // no solution-root fallback, so skipping it lost a plugin compiled from the test project's own folder.
    [Fact]
    public void An_include_without_a_directory_searches_the_project_directory()
    {
        RunInSolution((root, testsDir, tests) =>
        {
            File.WriteAllText(tests,
                "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>" +
                "<ProjectReference Include=\"..\\..\\src\\Acme.Shared\\Acme.Shared.csproj\" />" +
                "<Compile Include=\"LocalPlugin.cs\" />" +
                "</ItemGroup></Project>");
            File.WriteAllText(Path.Combine(testsDir, "LocalPlugin.cs"), "namespace Acme.Plugins { public class LocalPlugin : Vela.EntityPluginBase<Account> { } }");

            string[] roots = AddTestSources.SearchRoots(tests, testsDir);

            Assert.Equal([Path.Combine(root, "src", "Acme.Shared"), testsDir], roots);
            Assert.Contains(AddTestSources.FindClasses(roots), c => c.Name == "LocalPlugin");
        });
    }

    // The two properties that name the project directory are expanded, and Include need not be the first attribute.
    [Fact]
    public void Project_directory_properties_are_expanded_and_attribute_order_does_not_matter()
    {
        RunInSolution((root, testsDir, tests) =>
        {
            File.WriteAllText(tests,
                "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>" +
                "<Compile Link=\"P\\%(Filename)\" Include=\"$(MSBuildProjectDirectory)\\..\\..\\src\\Acme.Plugins\\**\\*.cs\" />" +
                "<Compile Include=\"$(MSBuildThisFileDirectory)../../src/Acme.Shared/**/*.cs\" />" +
                "</ItemGroup></Project>");

            string[] roots = AddTestSources.SearchRoots(tests, testsDir);

            Assert.Equal([Path.Combine(root, "src", "Acme.Plugins"), Path.Combine(root, "src", "Acme.Shared")], roots);
        });
    }

    private static void RunInSolution(Action<string, string, string> action)
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "vela-searchroots-" + Guid.NewGuid().ToString("N")));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "src", "Acme.Plugins", "Account"));
            Directory.CreateDirectory(Path.Combine(root, "src", "Acme.Shared", "Models", "Generated", "Messages"));
            File.WriteAllText(Path.Combine(root, "src", "Acme.Shared", "Acme.Shared.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            string testsDir = Path.Combine(root, "tests", "Acme.Plugins.Tests");
            Directory.CreateDirectory(testsDir);
            File.WriteAllText(Path.Combine(root, "Acme.slnx"), "<Solution />");
            action(root, testsDir, Path.Combine(testsDir, "Acme.Plugins.Tests.csproj"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
