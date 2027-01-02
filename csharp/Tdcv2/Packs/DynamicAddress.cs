using Tdcv2.Format;
using Tdcv2.Model;

namespace Tdcv2.Packs;

/// <summary>
/// Which packs an address with a column in it — <c>person.${{Gender}}.firstName</c> — CAN name.
/// </summary>
/// <remarks>
/// The pack a row takes is known only when the row is. Some questions come before the first row:
/// does any of them take this parameter, and can any of them not be built a row at a time?
/// </remarks>
internal static class DynamicAddress
{
    /// <summary>A <c>&lt;gen type="template"&gt;</c> whose address a column completes.</summary>
    internal static bool IsDynamicTemplate(Gen gen) =>
        gen.Type == "template" && (gen.Attr("value") ?? "").Contains("${{");

    /// <summary>The text around the columns of the address.</summary>
    internal static string[] Pieces(string address)
    {
        var pieces = new List<string>();
        int from = 0;
        foreach (WrittenReference written in References.In(address))
        {
            pieces.Add(address[from..written.Start]);
            from = written.End;
        }

        pieces.Add(address[from..]);
        return pieces.ToArray();
    }

    /// <summary>
    /// Whether <paramref name="text"/> is the address with something, or nothing, written where
    /// each column stands.
    /// </summary>
    internal static bool Fits(string text, string[] pieces)
    {
        if (!text.StartsWith(pieces[0], StringComparison.Ordinal))
        {
            return false;
        }

        int at = pieces[0].Length;
        foreach (string piece in pieces[1..^1])
        {
            int hit = text.IndexOf(piece, at, StringComparison.Ordinal);
            if (hit < 0)
            {
                return false;
            }

            at = hit + piece.Length;
        }

        return text.Length - pieces[^1].Length >= at
            && text.EndsWith(pieces[^1], StringComparison.Ordinal);
    }

    /// <summary>
    /// Every loaded pack the address can name, as the run looks one up: whole, or behind a locale.
    /// </summary>
    /// <remarks>Sorted, because the order packs were found in is the file system's.</remarks>
    internal static List<string> PacksNamed(DataPacks packs, string[] pieces, string? locale)
    {
        string[] prefixes = DataPacks.LocaleSteps(locale).Select(step => step + ".").ToArray();
        return packs.AddressList()
            .Where(address => Fits(address, pieces)
                || prefixes.Any(prefix => address.StartsWith(prefix, StringComparison.Ordinal)
                    && Fits(address[prefix.Length..], pieces)))
            .OrderBy(address => address, StringComparer.Ordinal)
            .ToList();
    }
}
