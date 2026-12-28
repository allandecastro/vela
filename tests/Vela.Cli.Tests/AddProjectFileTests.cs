using System;
using System.IO;
using System.Text.Json;
using Xunit;
using static Vela.Cli.CliExitCodes;

namespace Vela.Cli.Tests;

// vela#774: `vela add project-file` writes PROJECT.md for an existing project, in the format `vela init` writes.
[Collection("ConsoleRedirect")]
public sealed class AddProjectFileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vela-projectfile-" + Guid.NewGuid().ToString("N"));

    public AddProjectFileTests()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "Zava.sln"), string.Empty);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string ProjectFile => Path.Combine(_root, "PROJECT.md");

    // A project that builds a plugin package references the Power Platform plugin SDK.
    private void PluginProject(string folder, string? packageId, string? assemblyName = null)
    {
        string dir = Path.Combine(_root, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, Path.GetFileName(folder) + ".csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                {(packageId is null ? string.Empty : $"<PackageId>{packageId}</PackageId>")}
                {(assemblyName is null ? string.Empty : $"<AssemblyName>{assemblyName}</AssemblyName>")}
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.PowerApps.MSBuild.Plugin" Version="1.0.0" PrivateAssets="all" />
                <PackageReference Include="Vela.Plugins" Version="0.48.0" />
              </ItemGroup>
            </Project>
            """);
    }

    private void OtherProject(string relativeFolder)
    {
        string dir = Path.Combine(_root, relativeFolder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, Path.GetFileName(relativeFolder) + ".csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="xunit" Version="2.9.2" />
              </ItemGroup>
            </Project>
            """);
    }

    [Fact]
    public void Writes_PROJECT_md_for_every_plugin_package_with_the_prefix_they_share()
    {
        PluginProject("Zava.Plugins", "zava_Zava.Plugins");
        PluginProject("Zava.Integrations", "zava_Zava.Integrations");
        OtherProject("Zava.Plugins.Tests");
        PluginProject(Path.Combine("Zava.Plugins", "bin", "Old"), "zava_Stale");

        Assert.Equal(ExitSuccess, AddCommand.Run(["project-file", "--solution", "ZavaSales", "--project", _root]));

        Assert.Equal(
            ScaffoldTemplates.ProjectMd("zava", ["zava_Zava.Plugins", "zava_Zava.Integrations"], "ZavaSales"),
            File.ReadAllText(ProjectFile));
        Assert.Contains("publisherPrefix: zava\n", File.ReadAllText(ProjectFile));
        Assert.Contains("  zava_Zava.Plugins: ZavaSales\n", File.ReadAllText(ProjectFile));
    }

    [Fact]
    public void An_explicit_prefix_wins_over_the_package_ids()
    {
        PluginProject("Zava.Plugins", "zava_Zava.Plugins");

        Assert.Equal(ExitSuccess, AddCommand.Run(["project-file", "--solution", "ZavaSales", "--prefix", "Contoso", "--project", _root]));

        Assert.Contains("publisherPrefix: contoso\n", File.ReadAllText(ProjectFile));
    }

    [Fact]
    public void Packages_without_a_shared_prefix_leave_it_empty_and_use_the_assembly_or_file_name()
    {
        PluginProject("Zava.Plugins", packageId: null, assemblyName: "Zava.Plugins.Core");
        PluginProject("Zava.Integrations", packageId: "$(AssemblyName)");

        Assert.Equal(ExitSuccess, AddCommand.Run(["project-file", "--solution", "ZavaSales", "--project", _root]));

        Assert.Equal(
            ScaffoldTemplates.ProjectMd(null, ["Zava.Integrations", "Zava.Plugins.Core"], "ZavaSales"),
            File.ReadAllText(ProjectFile));
        Assert.Contains("publisherPrefix:  # the publisher prefix", File.ReadAllText(ProjectFile));
    }

    [Fact]
    public void Starts_from_a_project_folder_and_writes_at_the_solution_root()
    {
        PluginProject("Zava.Plugins", "zava_Zava.Plugins");

        Assert.Equal(ExitSuccess, AddCommand.Run(["project-file", "--solution", "ZavaSales", "--project", Path.Combine(_root, "Zava.Plugins")]));

        Assert.True(File.Exists(ProjectFile));
        Assert.False(File.Exists(Path.Combine(_root, "Zava.Plugins", "PROJECT.md")));
    }

    [Fact]
    public void Never_overwrites_an_existing_PROJECT_md()
    {
        PluginProject("Zava.Plugins", "zava_Zava.Plugins");
        File.WriteAllText(ProjectFile, "team notes");

        Assert.Equal(ExitInvalidArguments, AddCommand.Run(["project-file", "--solution", "ZavaSales", "--project", _root]));

        Assert.Equal("team notes", File.ReadAllText(ProjectFile));
    }

    [Theory]
    [InlineData("--prefix", "zava")]                       // no --solution
    [InlineData("--solution", "1Zava")]                    // not a solution unique name
    [InlineData("--solution", "ZavaSales", "--prefix", "z")] // not a publisher prefix
    [InlineData("Extra", "--solution", "ZavaSales")]      // takes no name
    [InlineData("--solution", "ZavaSales", "--force")]    // an option of another kind
    public void Refuses_invalid_arguments_and_writes_nothing(params string[] arguments)
    {
        PluginProject("Zava.Plugins", "zava_Zava.Plugins");

        Assert.Equal(ExitInvalidArguments, AddCommand.Run(["project-file", .. arguments, "--project", _root]));

        Assert.False(File.Exists(ProjectFile));
    }

    [Fact]
    public void Refuses_a_folder_without_a_plugin_project()
    {
        OtherProject("Zava.Plugins.Tests");

        Assert.Equal(ExitInvalidArguments, AddCommand.Run(["project-file", "--solution", "ZavaSales", "--project", _root]));

        Assert.False(File.Exists(ProjectFile));
    }

    [Fact]
    public void Json_reports_the_file_it_created()
    {
        PluginProject("Zava.Plugins", "zava_Zava.Plugins");
        TextWriter original = Console.Out;
        using StringWriter capture = new StringWriter();
        Console.SetOut(capture);
        try
        {
            Assert.Equal(ExitSuccess, AddCommand.Run(["project-file", "--solution", "ZavaSales", "--project", _root, "--json"]));
        }
        finally
        {
            Console.SetOut(original);
        }

        using JsonDocument report = JsonDocument.Parse(capture.ToString());
        Assert.Equal(ProjectFile, report.RootElement.GetProperty("created")[0].GetString());
        Assert.Equal("PROJECT.md (1 package(s) deploying into ZavaSales)", report.RootElement.GetProperty("description").GetString());
    }
}
