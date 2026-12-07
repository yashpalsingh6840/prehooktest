using System.Text.RegularExpressions;

namespace Ssis.Extract.Codegen.Tests;

/// <summary>
/// Whitespace-insensitive text assertions. A generated line longer than 160 characters is wrapped
/// across several lines (P3.8b), and two adjacent string literals may be joined with
/// <c>+</c> across a line break; neither changes the code's meaning, so these assertions compare
/// both sides with every line break, indent and "literal" + "literal" join removed. A text
/// assertion that must see the exact layout should keep using Assert directly.
/// </summary>
internal static class WrappedText
{
    private static readonly Regex JoinedLiterals = new("\"\\s*\\+\\s*\"");

    private static string Normalize(string text) =>
        new string(JoinedLiterals.Replace(text, "").Where(c => !char.IsWhiteSpace(c)).ToArray());

    public static void Contains(string expectedSubstring, string actual) =>
        Assert.Contains(Normalize(expectedSubstring), Normalize(actual));

    public static void Equal(string expected, string actual) =>
        Assert.Equal(Normalize(expected), Normalize(actual));
}
