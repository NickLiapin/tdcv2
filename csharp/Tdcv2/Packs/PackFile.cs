using Tdcv2.Format;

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
/// <param name="StrayLine">
/// The first header line nothing reads, or null: its key is not in <see cref="Keys"/>, or it has
/// none. An indented line is the rest of the value above it, and is never one.
/// </param>
/// <param name="Utf8">
/// False when the bytes are in another encoding: the header says where the pack belongs, and the
/// rest is lost.
/// </param>
internal sealed record PackFile(
    bool HasHeader, IReadOnlyDictionary<string, string> Header, string? StrayLine,
    IReadOnlyList<string> Values, bool Utf8)
{
    private const string Fence = "---";

    /// <summary>Every key a header may hold.</summary>
    internal static readonly string[] Keys =
    {
        "address",
        "column",
        "delimiter",
        "description",
        "file",
        "generator",
        "header",
        "inject",
        "locale",
        "weight",
        "weighted",
    };

    private static readonly IReadOnlyDictionary<string, string> NoHeader =
        new Dictionary<string, string>(StringComparer.Ordinal);

    internal string? Key(string name) => Header.TryGetValue(name, out string? value) ? value : null;

    internal static PackFile Parse(byte[] bytes)
    {
        bool utf8 = PlainText.TryDecode(bytes, out string text);
        string[] lines = PlainText.Of(text).Split('\n');
        int at = 0;
        while (at < lines.Length && lines[at].Trimmed().Length == 0)
        {
            at++;
        }

        if (at >= lines.Length || lines[at].Trimmed() != Fence)
        {
            return new PackFile(false, NoHeader, null, Body(lines, 0), utf8);
        }

        var header = new Dictionary<string, string>(StringComparer.Ordinal);
        string? stray = null;
        for (int i = at + 1; i < lines.Length; i++)
        {
            string line = lines[i].Trimmed();
            if (line == Fence)
            {
                return new PackFile(true, header, stray, Body(lines, i + 1), utf8);
            }

            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            int colon = line.IndexOf(':', StringComparison.Ordinal);
            string key = colon < 0 ? "" : line[..colon].Trimmed().ToLowerInvariant();
            if (Array.IndexOf(Keys, key) < 0 && !Whitespace.IsSpace(lines[i][0]))
            {
                stray ??= line;
            }

            if (key.Length > 0)
            {
                header[key] = line[(colon + 1)..].Trimmed();
            }
        }

        return new PackFile(true, header, stray, Array.Empty<string>(), utf8);
    }

    private static IReadOnlyList<string> Body(IReadOnlyList<string> lines, int from)
    {
        var body = new List<string>(Math.Max(0, lines.Count - from));
        for (int i = from; i < lines.Count; i++)
        {
            string line = lines[i].Trimmed();
            if (line.Length > 0)
            {
                body.Add(line);
            }
        }

        return body;
    }
}
