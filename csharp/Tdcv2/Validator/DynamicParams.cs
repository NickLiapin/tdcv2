using System.Text.RegularExpressions;
using Tdcv2.Packs;

namespace Tdcv2.Validation;

/// <summary>
/// The parameters of a pack address with a column in it: <c>person.${{Gender}}.firstName</c>.
/// </summary>
/// <remarks>
/// Which pack a row takes is known only when the row is, so nobody asked whether an attribute means
/// anything there: <c>decimals="2"</c> did nothing and said nothing, while on
/// <c>person.male.firstName</c> it is refused. The packs such an address CAN name are known now. An
/// attribute that none of them takes is refused in the same words. One that some take and others do
/// not is left alone: the rows that name the first kind get what the config asks for.
/// </remarks>
internal static class DynamicParams
{
    private static readonly Regex Column = new(@"\$\{\{[^}]*\}\}", RegexOptions.Compiled);

    /// <summary>Whether <paramref name="text"/> is the address with something, or nothing, written where each column stands.</summary>
    private static bool Fits(string text, string[] pieces)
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

    /// <summary>Every loaded pack the address can name, as the run looks one up: whole, or behind a locale.</summary>
    /// <remarks>Sorted, because the order packs were found in is the file system's.</remarks>
    private static List<string> PacksNamed(DataPacks packs, string[] pieces, string locale)
    {
        string[] prefixes = new[] { locale, DataPacks.BaseLocale(locale) }
            .Where(name => name is not null)
            .Select(name => name + ".")
            .ToArray();
        return packs.AddressList()
            .Where(address => Fits(address, pieces)
                || prefixes.Any(prefix => address.StartsWith(prefix, StringComparison.Ordinal)
                    && Fits(address[prefix.Length..], pieces)))
            .OrderBy(address => address, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// What the packs <paramref name="address"/> can name take between them, and the widths they
    /// all agree on.
    /// </summary>
    /// <returns>
    /// Null when there is no pack to ask, or one nobody can read: that says nothing about its
    /// parameters, and the run names the address itself.
    /// </returns>
    internal static (List<string> Declared, Dictionary<string, int> Widths)? Taken(
        DataPacks packs, string address, string locale,
        IReadOnlyDictionary<string, string[]> builtins)
    {
        string[] pieces = Column.Split(address);
        List<string> named = PacksNamed(packs, pieces, locale);
        if (named.Count == 0)
        {
            return null;
        }

        var declared = builtins.Where(b => Fits(b.Key, pieces)).SelectMany(b => b.Value).ToList();
        var seen = new Dictionary<string, int?>(StringComparer.Ordinal);
        foreach (string pack in named)
        {
            if (packs.ParameterNames(pack, locale) is not { } names)
            {
                return null;
            }

            IReadOnlyDictionary<string, int> proven = packs.ParameterWidths(pack, locale);
            foreach (string name in names)
            {
                int? width = proven.TryGetValue(name, out int known) ? known : null;
                // A width is a fact here only when every pack that takes the parameter has it.
                seen[name] = !seen.TryGetValue(name, out int? before) || before == width ? width : null;
            }

            declared.AddRange(names);
        }

        return (
            declared.Distinct(StringComparer.Ordinal).ToList(),
            seen.Where(s => s.Value is not null)
                .ToDictionary(s => s.Key, s => s.Value!.Value, StringComparer.Ordinal));
    }
}
