using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace Vela.Cli.Tests;

// vela#769: the text Vela writes - CLI messages, generated files, exception messages of the shipped libraries - uses
// ASCII punctuation (a hyphen or a colon, not an em or en dash; "...", not an ellipsis; straight quotes). Comments
// are free. The console glyphs of ConsoleTheme (check, cross, bullet, arrow) are symbols, not punctuation.
public sealed class AsciiPunctuationTests
{
    private static readonly char[] Forbidden = { '–', '—', '…', '‘', '’', '“', '”' };

    [Fact]
    public void Source_strings_use_ascii_punctuation()
    {
        string src = Path.Combine(RepoRoot(), "src");
        List<string> offenders = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .SelectMany(path => File.ReadLines(path).Select((line, index) => (path, line, index)))
            .Where(entry => entry.line.IndexOfAny(Forbidden) >= 0 && !IsComment(entry.line))
            .Select(entry => $"{Path.GetRelativePath(src, entry.path)}:{entry.index + 1}: {entry.line.Trim()}")
            .ToList();

        Assert.True(offenders.Count == 0, "Non-ASCII punctuation outside comments:\n" + string.Join("\n", offenders));
    }

    // A line whose forbidden character sits in a comment: a whole-line comment, or a trailing one.
    private static bool IsComment(string line)
    {
        string trimmed = line.TrimStart();
        if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith("*", StringComparison.Ordinal))
        {
            return true;
        }

        int comment = line.IndexOf("//", StringComparison.Ordinal);
        return comment >= 0 && line.IndexOfAny(Forbidden) > comment && line.IndexOf('"', comment) < 0;
    }

    private static string RepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Vela.sln")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        Assert.True(dir is not null, "Vela.sln not found above the test output.");
        return dir!;
    }
}
