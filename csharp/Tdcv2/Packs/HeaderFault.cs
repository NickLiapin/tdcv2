using Tdcv2.Errors;
using Tdcv2.Format;

namespace Tdcv2.Packs;

/// <summary>
/// What is wrong with a pack before its body is read: the encoding of the file, a line of the header
/// nothing reads, or a key this pack has no use for.
/// </summary>
/// <remarks>
/// Such a line used to pass without a word, and the pack ran as if it had not been written: a
/// misspelt <c>wieght:</c> drew a uniform list, and <c>weighted: yes</c> drew the counts with the
/// values.
/// </remarks>
internal static class HeaderFault
{
    /// <summary>What a key works on. Without one of these it does nothing.</summary>
    private static readonly (string Key, string[] On)[] WorksOn =
    {
        ("column", new[] { "file" }),
        ("weight", new[] { "file" }),
        ("header", new[] { "file" }),
        ("delimiter", new[] { "file", "weighted" }),
        ("inject", new[] { "generator" }),
    };

    private static readonly string[] IdleInAGenerator =
        { "file", "weighted", "column", "weight", "header", "delimiter" };

    /// <summary>
    /// <c>weighted:</c> as a flag, read the way <c>header:</c> is, or null when it is no flag at all.
    /// </summary>
    internal static bool? WeightedFlag(string? value) => value?.ToLowerInvariant() switch
    {
        "true" or "1" => true,
        null or "false" or "0" => false,
        _ => null,
    };

    /// <summary>The sentence for the entry, or null when the file is text and its whole header is read.</summary>
    internal static string? Of(string file, PackFile read)
    {
        if (!read.Utf8)
        {
            return $"data-pack file {PlainText.NotUtf8(file)}";
        }

        string said = $"data-pack file \"{file}\" has ";
        if (read.StrayLine is not null)
        {
            return said + Stray(read.StrayLine);
        }

        if (WeightedFlag(read.Key("weighted")) is not { } weighted)
        {
            return $"{said}\"weighted: {read.Key("weighted")}\" in its header — write true or false";
        }

        bool Has(string key) => key == "weighted" ? weighted : read.Key(key) is not null;
        string Nothing(string key, string why) =>
            $"{said}the header key \"{key}\", which does nothing {why}";

        // A generator reads its body and nothing else; a table is read from its file.
        if (Has("generator") && Array.Find(IdleInAGenerator, Has) is { } idle)
        {
            return Nothing(idle, $"beside {Shown("generator")}");
        }

        if (Has("file") && weighted)
        {
            return Nothing("weighted", $"beside {Shown("file")}");
        }

        foreach ((string key, string[] on) in WorksOn)
        {
            if (Has(key) && !on.Any(Has))
            {
                return Nothing(key, $"without {string.Join(" or ", on.Select(Shown))}");
            }
        }

        return null;
    }

    private static string Shown(string key) => key == "weighted" ? "\"weighted: true\"" : $"\"{key}:\"";

    private static string Stray(string line)
    {
        int colon = line.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0)
        {
            return $"a header line that is not \"key: value\": \"{line}\"";
        }

        string key = line[..colon].Trimmed();
        string near = Diagnostic.ClosestMatch(key.ToLowerInvariant(), PackFile.Keys);
        return $"an unknown header key \"{key}\" — " + (near.Length == 0
            ? $"a pack reads {string.Join(", ", PackFile.Keys)}; start a note with # and indent the "
                + "rest of a long value"
            : $"did you mean \"{near}\"?");
    }
}
