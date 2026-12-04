using System;
using System.IO;
using Vela.Cli;
using Xunit;

namespace Vela.Cli.Tests;

[Collection("ConfigDir")]
public class UpdateNotifierTests
{
    [Theory]
    [InlineData("plan", true)]
    [InlineData("update", false)] // the running process is still the old version, the new one is installed
    public void MaybeNotify_is_silent_after_an_update(string command, bool expected)
    {
        string dir = Directory.CreateTempSubdirectory("vela-notice-").FullName;
        string? configDir = Environment.GetEnvironmentVariable("VELA_CONFIG_DIR");
        string? optOut = Environment.GetEnvironmentVariable("VELA_NO_UPDATE_CHECK");
        TextWriter stderr = Console.Error;
        using StringWriter written = new();
        try
        {
            Environment.SetEnvironmentVariable("VELA_CONFIG_DIR", dir);
            Environment.SetEnvironmentVariable("VELA_NO_UPDATE_CHECK", null);
            UserConfig.SetUpdateCheckState(DateTimeOffset.UtcNow, "0.34.1"); // fresh cache: no network call
            Console.SetError(written);

            UpdateNotifier.MaybeNotify(command, "0.34.0", isJsonOutput: false);
        }
        finally
        {
            Console.SetError(stderr);
            Environment.SetEnvironmentVariable("VELA_CONFIG_DIR", configDir);
            Environment.SetEnvironmentVariable("VELA_NO_UPDATE_CHECK", optOut);
            Directory.Delete(dir, recursive: true);
        }

        Assert.Equal(expected, written.ToString().Contains("0.34.1 (you have 0.34.0)"));
    }

    [Theory]
    [InlineData("0.1.26", "0.1.27", true)]
    [InlineData("0.1.26", "1.0.0", true)]
    [InlineData("0.1.26", "0.1.26", false)]
    [InlineData("0.1.26", "0.1.25", false)]
    [InlineData("0.1.26", null, false)]
    [InlineData("0.1.26", "not-a-version", false)]
    public void ShouldNotify_only_for_a_strictly_newer_parseable_version(string current, string? latest, bool expected) =>
        Assert.Equal(expected, UpdateNotifier.ShouldNotify(Version.Parse(current), latest));

    [Fact]
    public void FormatMessage_names_both_versions_and_the_update_command()
    {
        string msg = UpdateNotifier.FormatMessage("0.1.26", "0.1.27");
        Assert.Contains("0.1.27", msg);
        Assert.Contains("0.1.26", msg);
        Assert.Contains("vela update", msg);
        Assert.Contains("dotnet tool update -g Vela.Cli", msg);
    }

    [Fact]
    public void UpdateCommand_BuildDotnetArgs_targets_the_global_tool()
    {
        Assert.Equal(["tool", "update", "--global", "Vela.Cli"], UpdateCommand.BuildDotnetArgs(null));
        Assert.Equal(["tool", "update", "--global", "Vela.Cli"], UpdateCommand.BuildDotnetArgs("  "));
        Assert.Equal(["tool", "update", "--global", "Vela.Cli", "--version", "0.6.1"], UpdateCommand.BuildDotnetArgs("0.6.1"));
    }
}
