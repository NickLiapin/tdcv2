using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Tdcv2.Format;

/// <summary>What counts as a space — one definition in all five, ECMAScript's.</summary>
/// <remarks>
/// <c>trim</c>, <c>title</c> and a mask's <c>w</c> all ask it, and .NET's own answer differs from
/// JavaScript's by two characters: it takes U+0085 for a space and does not take U+FEFF, the
/// byte-order mark a spreadsheet leaves at the head of a file.
/// </remarks>
public static class Whitespace
{
    public static bool IsSpace(char c) => c == '\uFEFF' || (c != '\u0085' && char.IsWhiteSpace(c));

    /// <summary><c>String.prototype.trim</c>.</summary>
    public static string Trim(string s)
    {
        int from = 0;
        int to = s.Length;
        while (from < to && IsSpace(s[from]))
        {
            from++;
        }

        while (to > from && IsSpace(s[to - 1]))
        {
            to--;
        }

        return s[from..to];
    }

    /// <summary>True for a text with nothing in it but spaces, or no text at all.</summary>
    public static bool IsBlank([NotNullWhen(false)] string? s) => s is null || Trim(s).Length == 0;

    /// <summary>
    /// A pattern in which <c>\s</c>, <c>\w</c>, <c>\d</c> and <c>\b</c> mean what they mean in
    /// JavaScript.
    /// </summary>
    internal static Regex Pattern(string source, RegexOptions options = RegexOptions.None) =>
        new(
            source.Replace("\\s", @"[\t-\r\p{Zs}\u2028\u2029\uFEFF]").Replace("\\w", "[A-Za-z0-9_]"),
            options | RegexOptions.CultureInvariant);
}
