using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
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
            .SelectMany(path => Offenders(File.ReadAllText(path)).Select(o => $"{Path.GetRelativePath(src, path)}:{o}"))
            .ToList();

        Assert.True(offenders.Count == 0, "Non-ASCII punctuation in string literals:\n" + string.Join("\n", offenders));
    }

    // Copilot review of #770: the check is on string contents, found by the C# lexer, not on lines. A raw string that
    // holds a line starting with "//" is emitted text; a comment that contains quotes is still a comment.
    [Theory]
    [InlineData("string s = \"\"\"\n    // Generated models — do not edit.\n    \"\"\";", 1)]
    [InlineData("object M() { return null; // None — \"skipped\"\n}", 0)]
    [InlineData("string s = $\"Reading {x}…\";", 1)]
    [InlineData("string s = @\"a — b\";", 1)]
    [InlineData("char c = '…';", 1)]
    [InlineData("/// <summary>A — B</summary>\nclass C { }", 0)]
    [InlineData("var s = \"a — b\"u8;", 1)]
    [InlineData("var s = \"\"\"a — b\"\"\"u8;", 1)]
    [InlineData("var s = \"\"\"\n    a — b\n    \"\"\"u8;", 1)]
    public void Only_string_and_character_literals_are_checked(string source, int expected)
    {
        Assert.Equal(expected, Offenders(source).Count);
    }

    // "line: text" for each string or character literal (raw, verbatim and interpolated included) that holds a
    // forbidden character. Comments and documentation comments are trivia, so never checked.
    private static List<string> Offenders(string source) =>
        CSharpSyntaxTree.ParseText(source).GetRoot().DescendantTokens()
            .Where(token => token.IsKind(SyntaxKind.StringLiteralToken)
                || token.IsKind(SyntaxKind.CharacterLiteralToken)
                || token.IsKind(SyntaxKind.InterpolatedStringTextToken)
                || token.IsKind(SyntaxKind.SingleLineRawStringLiteralToken)
                || token.IsKind(SyntaxKind.MultiLineRawStringLiteralToken)
                || token.IsKind(SyntaxKind.Utf8StringLiteralToken)
                || token.IsKind(SyntaxKind.Utf8SingleLineRawStringLiteralToken)
                || token.IsKind(SyntaxKind.Utf8MultiLineRawStringLiteralToken))
            .Where(token => token.Text.IndexOfAny(Forbidden) >= 0)
            .Select(token => $"{token.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {token.Text.Trim()}")
            .ToList();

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
