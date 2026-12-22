namespace Tdcv2.Packs;

/// <summary>
/// One pack file as written: the <c>---</c> header, if it has one, and the lines under it.
/// </summary>
/// <remarks>
/// The address scan and the loader used to read the header each in its own way, and disagreed
/// about it: one lowercased the keys and skipped comments, the other did not. There is one reader
/// now, and it reads as the reference does: keys in any case, <c>#</c> comments and blank lines
/// skipped, blank lines before the first fence allowed, every body line trimmed and the blank ones
/// left out. A header that is never closed takes the whole file, and the body is then empty.
/// </remarks>
internal sealed record PackFile(
    bool HasHeader, IReadOnlyDictionary<string, string> Header, IReadOnlyList<string> Values)
{
    private const string Fence = "---";

    private static readonly IReadOnlyDictionary<string, string> NoHeader =
        new Dictionary<string, string>(StringComparer.Ordinal);

    internal string? Key(string name) => Header.TryGetValue(name, out string? value) ? value : null;

    internal static PackFile Parse(IReadOnlyList<string> lines)
    {
        int at = 0;
        while (at < lines.Count && lines[at].Trim().Length == 0)
        {
            at++;
        }

        if (at >= lines.Count || lines[at].Trim() != Fence)
        {
            return new PackFile(false, NoHeader, Body(lines, 0));
        }

        var header = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = at + 1; i < lines.Count; i++)
        {
            string line = lines[i].Trim();
            if (line == Fence)
            {
                return new PackFile(true, header, Body(lines, i + 1));
            }

            int colon = line.IndexOf(':', StringComparison.Ordinal);
            if (line.StartsWith('#') || colon < 0)
            {
                continue;
            }

            string key = line[..colon].Trim().ToLowerInvariant();
            if (key.Length > 0)
            {
                header[key] = line[(colon + 1)..].Trim();
            }
        }

        return new PackFile(true, header, Array.Empty<string>());
    }

    private static IReadOnlyList<string> Body(IReadOnlyList<string> lines, int from)
    {
        var body = new List<string>(Math.Max(0, lines.Count - from));
        for (int i = from; i < lines.Count; i++)
        {
            string line = lines[i].Trim();
            if (line.Length > 0)
            {
                body.Add(line);
            }
        }

        return body;
    }
}
