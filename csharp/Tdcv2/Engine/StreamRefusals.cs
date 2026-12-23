using Tdcv2.Generators;
using Tdcv2.Model;
using Tdcv2.Packs;

namespace Tdcv2.Engine;

/// <summary>
/// What the streaming engines cannot build a row at a time in a pack, asked before the first row.
/// </summary>
/// <remarks>
/// The router asks it to pass such a config by; the streaming builder, to refuse it. Both have to
/// ask it of every pack an address with a column in it can name: which of them the rows name is
/// known once an engine is running, and by then it is too late to refuse the config or to choose
/// another engine.
/// </remarks>
internal static class StreamRefusals
{
    /// <summary>
    /// The gen itself, or, when a column completes its address, one for every pack the address can
    /// name.
    /// </summary>
    internal static IReadOnlyList<Gen> EveryAddress(Gen gen, DataPacks? packs, string? runLocale)
    {
        if (!DynamicAddress.IsDynamicTemplate(gen))
        {
            return new[] { gen };
        }

        return packs is null
            ? Array.Empty<Gen>()
            : DynamicAddress.PacksNamed(
                    packs, DynamicAddress.Pieces(gen.Attr("value")!), gen.Attr("local") ?? runLocale)
                .Select(address => WithAddress(gen, address))
                .ToList();
    }

    /// <summary>The same gen with its address written out.</summary>
    internal static Gen WithAddress(Gen gen, string address) =>
        new(
            gen.Type,
            new Dictionary<string, string>(gen.Attrs, StringComparer.Ordinal) { ["value"] = address });

    /// <summary>
    /// A weighted choice in an advanced_regex: the gen's own, or in the pack it draws from.
    /// </summary>
    internal static bool HasWeightedChoice(Gen gen, DataPacks? packs, string? runLocale)
    {
        string value = gen.Attr("value") ?? "";
        return gen.Type == "advanced_regex"
            ? AdvancedRegexGen.HasWeightedChoice(value)
            : gen.Type == "template"
                && packs?.HasWeightedChoice(value, gen.Attr("local") ?? runLocale, runLocale) == true;
    }

    /// <summary>
    /// A pack whose body both rejects values with a <c>&lt;valid&gt;</c> of its own and has a share
    /// to keep.
    /// </summary>
    /// <remarks>
    /// The share is planned over the whole column and a rejected row is drawn again after it, and
    /// that order has no form a row at a time.
    /// </remarks>
    internal static bool RejectsAndApportions(Gen gen, DataPacks? packs, string? runLocale)
    {
        string address = gen.Type == "template" ? gen.Attr("value") ?? "" : "";
        return address.Length > 0
            && packs?.RejectsAndApportions(
                address, gen.Attr("local") ?? runLocale, runLocale) == true;
    }

    /// <summary>Refuse a template whose address can name a pack the lazy builder cannot make.</summary>
    internal static void RefuseIfAnAddressIs(
        Gen gen, string streamId, DataPacks packs, string? runLocale)
    {
        foreach (Gen one in EveryAddress(gen, packs, runLocale))
        {
            if (HasWeightedChoice(one, packs, runLocale))
            {
                throw WeightedChoice(streamId);
            }

            if (RejectsAndApportions(one, packs, runLocale))
            {
                throw Rejecting(one.Attr("value") ?? "");
            }
        }
    }

    /// <summary>
    /// Its shares are exact over a whole column; a per-row draw would send every row to the largest
    /// branch and look plausible doing it.
    /// </summary>
    internal static StreamEngine.UnsupportedHere WeightedChoice(string streamId) =>
        StreamEngine.Unsupported("advanced_regex weighted choice \"(?%{…})\"", streamId);

    /// <summary>A pack that keeps a share and rejects values.</summary>
    internal static StreamEngine.UnsupportedHere Rejecting(string address) =>
        new(
            $"pack generator \"{address}\" has a value apportioned across the whole column — either "
            + "a share its body declares or a weighted list its body draws from — which the "
            + "streaming engines cannot do row by row. Use mode=\"memory\" or omit the engine "
            + "override.");
}
