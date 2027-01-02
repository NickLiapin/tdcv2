namespace Tdcv2.Format;

/// <summary>What stands between the braces of a <c>${{…}}</c>, and where the whole of it does.</summary>
internal readonly record struct WrittenReference(string Body, int Start, int End);

/// <summary>Every <c>${{…}}</c> written in a text.</summary>
internal static class References
{
    private const string Open = "${{";

    /// <summary>The references of a text, left to right.</summary>
    /// <remarks>
    /// The first closing brace after the opening ends the body, and it is a reference when a second
    /// one follows. Read by hand: the regular expression for it gives the same answer, but from
    /// every opening that nothing closes it reads on to the end of the text, so a long run of them
    /// took the square of its length.
    /// </remarks>
    internal static List<WrittenReference> In(string text)
    {
        var found = new List<WrittenReference>();
        int start = text.IndexOf(Open, StringComparison.Ordinal);
        while (start >= 0)
        {
            int close = text.IndexOf('}', start + Open.Length);
            if (close < 0)
            {
                break;
            }

            int next = close + 1;
            if (next < text.Length && text[next] == '}')
            {
                next++;
                found.Add(new WrittenReference(text[(start + Open.Length)..close], start, next));
            }

            start = text.IndexOf(Open, next, StringComparison.Ordinal);
        }

        return found;
    }
}
