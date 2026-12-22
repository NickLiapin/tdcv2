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
}
