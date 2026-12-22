using Tdcv2.Model;

namespace Tdcv2.Engine;

/// <summary>
/// What <c>uniq="true"</c> asks of a sequence, decided from its declaration.
/// </summary>
/// <remarks>
/// One place, because the router, both builds and the split all have to give the same answer: a
/// config named for one engine and refused by it is how a run used to end up somewhere else in
/// silence.
/// </remarks>
internal static class UniqShape
{
    /// <summary>
    /// The named fields a <c>uniq="true"</c> rearranges so that no combination repeats: every field
    /// of a compound, with or without literals and constants beside them.
    /// </summary>
    /// <remarks>
    /// None when an unnamed <c>&lt;gen&gt;</c> is there, because the attribute then belongs to that
    /// draw. A body with a <c>&lt;data&gt;</c> in it is read as one ordered list and not as a plain
    /// compound, and the attribute used to be asked about on the plain compound alone: one constant
    /// beside the fields and the same combination came out twice, with no word said.
    /// </remarks>
    internal static IReadOnlyList<Field> Fields(SequenceSpec spec)
    {
        if (!spec.Uniq)
        {
            return Array.Empty<Field>();
        }

        if (spec.Fields is not null)
        {
            return spec.Fields;
        }

        IReadOnlyList<Item> items = spec.Items ?? Array.Empty<Item>();
        return items.Any(item => item.Gen is not null)
            ? Array.Empty<Field>()
            : MemoryEngine.FieldsOf(items);
    }

    /// <summary>
    /// Does <c>uniq="true"</c> ask this sequence for anything the row alone cannot answer?
    /// </summary>
    /// <remarks>
    /// Not on a counter, bare or with literals glued to it: every row has a number of its own. Not
    /// on an <c>http</c> column either, where the attribute checks the service's answers and draws
    /// nothing. Everything else is a draw without replacement or an arrangement, and needs the whole
    /// column.
    /// </remarks>
    internal static bool NeedsColumn(SequenceSpec spec)
    {
        if (!spec.Uniq)
        {
            return false;
        }

        Gen? part = spec.Gen ?? spec.Items?.FirstOrDefault(item => item.Gen is not null)?.Gen;
        return part?.Type != "http" && !IsCounter(part);
    }

    /// <summary>A counter hands every row a number of its own.</summary>
    internal static bool IsCounter(Gen? gen) => gen?.Type is "increment" or "decrement";
}
