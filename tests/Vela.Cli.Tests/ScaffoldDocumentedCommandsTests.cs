using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Vela.Cli;
using Xunit;
using static Vela.Cli.CliExitCodes;

namespace Vela.Cli.Tests;

// The `vela add` commands the scaffold documents (the AGENTS.md command block, the README next steps) are run, in
// order, on a solution `vela init` generated: a documented sequence that fails is a bug in the scaffold. Writes to the
// console, so it runs in the serialized ConsoleRedirect collection.
[Collection("ConsoleRedirect")]
public class ScaffoldDocumentedCommandsTests
{
    [Fact]
    public void AgentsGuide_AddCommands_RunInOrder_OnTheGeneratedSolution()
    {
        RunInGeneratedSolution((solution, agents, _) =>
        {
            List<string> commands = DocumentedAddCommands(agents, inline: false);
            Assert.Contains(commands, c => c.StartsWith("vela add plugin ", StringComparison.Ordinal));
            Assert.Contains(commands, c => c.StartsWith("vela add step ", StringComparison.Ordinal));

            foreach (string command in commands.Where(c => !c.StartsWith("vela add customapi", StringComparison.Ordinal)))
            {
                Assert.True(ExitSuccess == AddCommand.Run(Args(command, solution)), $"The documented command failed: {command}");
            }

            // The class the commands build is the example's: both handlers of the example, in one AccountPlugin.
            string plugin = File.ReadAllText(Path.Combine(solution, "src", "Zava.Plugins", "Account", "Plugins", "AccountPlugin.cs"));
            Assert.Contains("private void OnCreditLimitChanging(OnCreditLimitChangingContext ctx)", plugin);
            Assert.Contains("private void OnCreditLimitChanged(OnCreditLimitChangedContext ctx)", plugin);
        });
    }

    [Fact]
    public void AgentsGuide_ModelsCommand_GeneratesEveryModelTheExamplesUse()
    {
        string agents = ScaffoldTemplates.AgentsGuide(Options("unused"));

        Match models = Regex.Match(agents, @"vela models --entities (\S+)");
        Assert.True(models.Success);
        HashSet<string> entities = new(models.Groups[1].Value.Split(','), StringComparer.Ordinal);

        // Early-bound types the examples create or bind (requests and responses are Custom API contracts, not models).
        IEnumerable<string> used = Regex.Matches(agents, @"(?:new (\w+)\s*(?:\{|\r?\n)|EntityPluginBase<(\w+)>)")
            .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value)
            .Where(t => !t.EndsWith("Request", StringComparison.Ordinal) && !t.EndsWith("Response", StringComparison.Ordinal))
            .Distinct();

        Assert.Contains("Task", used);
        foreach (string type in used)
        {
            Assert.True(entities.Contains(type.ToLowerInvariant()), $"The AGENTS.md examples use {type}, which its vela models command does not generate.");
        }
    }

    [Fact]
    public void Readme_AddCommands_RunInOrder_OnTheGeneratedSolution()
    {
        RunInGeneratedSolution((solution, _, readme) =>
        {
            List<string> commands = DocumentedAddCommands(readme, inline: true)
                .Where(c => c.StartsWith("vela add plugin ", StringComparison.Ordinal) || c.StartsWith("vela add test ", StringComparison.Ordinal))
                .ToList();
            Assert.Equal(2, commands.Count);

            foreach (string command in commands)
            {
                Assert.True(ExitSuccess == AddCommand.Run(Args(command, solution)), $"The documented command failed: {command}");
            }

            Assert.True(File.Exists(Path.Combine(solution, "tests", "Zava.Plugins.Tests", "Account", "Plugins", "AccountPluginTests.cs")));
        });
    }

    // `vela add test` takes the same name and --entity as `vela add plugin`: PostCreate finds AccountPostCreatePlugin.
    [Fact]
    public void AddTest_TheNameGivenToAddPlugin_FindsTheCompletedClass()
    {
        RunInGeneratedSolution((solution, _, _) =>
        {
            string plugins = Path.Combine(solution, "src", "Zava.Plugins", "Zava.Plugins.csproj");
            string tests = Path.Combine(solution, "tests", "Zava.Plugins.Tests", "Zava.Plugins.Tests.csproj");
            Assert.Equal(ExitSuccess, AddCommand.Run(["plugin", "PostCreate", "--entity", "Account", "--message", "Delete", "--project", plugins]));

            Assert.Equal(ExitSuccess, AddCommand.Run(["test", "PostCreate", "--entity", "Account", "--project", tests]));

            string test = File.ReadAllText(Path.Combine(solution, "tests", "Zava.Plugins.Tests", "Account", "Plugins", "AccountPostCreatePluginTests.cs"));
            Assert.Contains("Register<AccountPostCreatePlugin>()", test);
        });
    }

    [Fact]
    public void AddTest_NoClass_NamesTheCompletedClassAndTheCommandThatWritesIt()
    {
        RunInGeneratedSolution((solution, _, _) =>
        {
            string tests = Path.Combine(solution, "tests", "Zava.Plugins.Tests", "Zava.Plugins.Tests.csproj");

            (int exit, string error) = CaptureError(() => AddCommand.Run(["test", "PostCreate", "--entity", "Account", "--project", tests]));

            Assert.Equal(ExitInvalidArguments, exit);
            Assert.Contains("No plugin class 'PostCreate' or 'AccountPostCreatePlugin'", error);
            Assert.Contains("'vela add plugin PostCreate --entity Account' (it writes the class AccountPostCreatePlugin)", error);
        });
    }

    private static (int Exit, string Error) CaptureError(Func<int> run)
    {
        TextWriter original = Console.Error;
        StringWriter captured = new();
        Console.SetError(captured);
        try
        {
            return (run(), captured.ToString());
        }
        finally
        {
            Console.SetError(original);
        }
    }

    // The commands of a fenced bash block (one per line) or of inline code spans, starting with `vela add`.
    private static List<string> DocumentedAddCommands(string markdown, bool inline)
    {
        IEnumerable<string> candidates = inline
            ? Regex.Matches(markdown, "`(vela add [^`]+)`").Select(m => m.Groups[1].Value)
            : markdown.Replace("\r\n", "\n").Split('\n').Where(l => l.StartsWith("vela add ", StringComparison.Ordinal));
        return candidates.Select(c => c.Split('#')[0].Trim()).ToList();
    }

    // The command's arguments after `vela add`, with the solution-relative src/ and tests/ paths made absolute.
    private static string[] Args(string command, string solution) =>
        command.Substring("vela add ".Length)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(a => a.StartsWith("src/", StringComparison.Ordinal) || a.StartsWith("tests/", StringComparison.Ordinal) ? Path.Combine(solution, a) : a)
            .ToArray();

    private static ScaffoldOptions Options(string outputDir) => new(
        SolutionName: "ZavaSales",
        Prefix: "Zava",
        OutputDirectory: outputDir,
        IncludeConsole: false,
        IncludeIntegrations: false,
        IncludeTests: true,
        CoreVersion: ScaffoldOptions.DefaultCoreVersion,
        Force: false,
        Interactive: false,
        IncludeSamples: false);

    private static void RunInGeneratedSolution(Action<string, string, string> action)
    {
        string temp = Path.Combine(Path.GetTempPath(), "vela-docs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            Assert.Equal(ExitSuccess, ProjectScaffolder.Generate(Options(temp)));
            string solution = Path.Combine(temp, "ZavaSales");
            action(solution, File.ReadAllText(Path.Combine(solution, "AGENTS.md")), File.ReadAllText(Path.Combine(solution, "README.md")));
        }
        finally
        {
            try
            {
                Directory.Delete(temp, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }
}
