using Tdcv2.Generators;
using Tdcv2.Model;

namespace Tdcv2.Engine;

/// <summary>
/// A list column's elements, beside its joined text.
/// </summary>
/// <remarks>
/// <para>
/// A list cell is stored as text joined with its separator, because that is what a line prints. The
/// list functions of an expression — <c>sum</c>, <c>count</c>, <c>at</c> — want the elements:
/// <c>sum(Prices)</c> over the text adds up one string, and <c>count(Prices)</c> is 1 whatever the
/// row holds. So a column that can hold a list keeps a way to read its elements, and those functions
/// use it; everything else still reads the text.
/// </para>
/// <para>
/// The rule: a value is a list when the ONE <c>&lt;gen&gt;</c> that made the whole of it repeats. A
/// value put together from several parts is a text. In a column where one branch or
/// <c>&lt;case&gt;</c> makes a list and another a single value, the single value is a list of one —
/// whatever commas it holds.
/// </para>
/// <para>
/// A per-row pool's fields carry their exact elements from the table itself (see
/// <see cref="RowPoolColumns"/>). A <c>repeat=</c> column can only split its own text — an element
/// holding its separator is two elements here, as it always was in a printed list.
/// </para>
/// <para>
/// A SEPARATOR below is what joins the list a row holds; <c>null</c> when the row holds a single
/// value.
/// </para>
/// </remarks>
internal static class ListItems
{
    /// <summary>What a generator joins its list with; <c>null</c> when it makes one value.</summary>
    internal static string? SeparatorOf(Gen? gen) =>
        gen is null ? null : Repeat.Parse(gen.Attrs)?.Separator;

    /// <summary>The elements in a cell. An empty cell, or none, is an empty list.</summary>
    internal static IReadOnlyList<string> OfCell(string? cell, string? separator) =>
        separator is not null ? Repeat.Split(cell, separator)
        : string.IsNullOrEmpty(cell) ? Array.Empty<string>()
        : new[] { cell };

    /// <summary>
    /// The generator that makes the whole of a composed sequence's own value, when there is just one.
    /// </summary>
    internal static Gen? SoleItem(IReadOnlyList<Item>? items)
    {
        Item? sole = null;
        foreach (Item item in items ?? Array.Empty<Item>())
        {
            if (item.Field is not null || item.ConstantName is not null)
            {
                continue;
            }

            if (sole is not null)
            {
                return null;
            }

            sole = item;
        }

        return sole?.Gen;
    }

    /// <summary>
    /// Is <paramref name="part"/> the whole of its case's value? A <c>&lt;data&gt;</c> with no text
    /// adds nothing to it.
    /// </summary>
    internal static bool IsSolePart(Case body, CasePart part) =>
        part.Text is null
        && body.Parts.All(other => ReferenceEquals(other, part) || other.Text is { Length: 0 });

    /// <summary>Can a row this case fills hold a list?</summary>
    internal static bool CaseHoldsList(Case body)
    {
        CasePart? part = body.Parts.FirstOrDefault(p => p.Text is null);
        if (part is null || !IsSolePart(body, part))
        {
            return false;
        }

        return part.Gen is not null
            ? SeparatorOf(part.Gen) is not null
            : part.Mix is not null ? MixHoldsList(part.Mix) : SwitchHoldsList(part.SwitchSpec!);
    }

    internal static bool MixHoldsList(Mix mix) => mix.Cases.Any(CaseHoldsList);

    internal static bool SwitchHoldsList(Switch sw) =>
        sw.Entries.Any(entry => CaseHoldsList(entry.Value))
        || (sw.Fallback is not null && CaseHoldsList(sw.Fallback));

    internal static bool BranchesHoldList(IReadOnlyList<Branch> branches) =>
        branches.Any(branch => SeparatorOf(branch.Gen) is not null);

    /// <summary>
    /// Can a row of this sequence's own value be a list? Its named fields are asked one by one.
    /// </summary>
    internal static bool SpecHoldsList(SequenceSpec spec)
    {
        if ((spec.Gen ?? SoleItem(spec.Items)) is { } gen)
        {
            return SeparatorOf(gen) is not null;
        }

        return spec.Branches is not null ? BranchesHoldList(spec.Branches)
            : spec.Mix is not null ? MixHoldsList(spec.Mix)
            : spec.SwitchSpec is not null && SwitchHoldsList(spec.SwitchSpec);
    }

    /// <summary>
    /// The named fields of a sequence with the generator of each, whichever shape its body has: all
    /// named, or named ones beside the parts of a composed value.
    /// </summary>
    internal static IReadOnlyList<Field> FieldGens(SequenceSpec spec) =>
        spec.Fields ?? MemoryEngine.FieldsOf(spec.Items ?? Array.Empty<Item>());

    /// <summary>The most elements one generator puts in a row; one that does not repeat makes one.</summary>
    private static int LongestOf(Gen gen) => Repeat.Parse(gen.Attrs)?.Max ?? 1;

    private static int LongestCase(Case body)
    {
        CasePart? part = body.Parts.FirstOrDefault(p => IsSolePart(body, p));
        return part is null ? 1
            : part.Gen is not null ? LongestOf(part.Gen)
            : part.Mix is not null ? LongestMix(part.Mix)
            : LongestSwitch(part.SwitchSpec!);
    }

    private static int LongestMix(Mix mix) => mix.Cases.Max(LongestCase);

    private static int LongestSwitch(Switch sw) =>
        sw.Entries.Select(entry => entry.Value)
            .Concat(sw.Fallback is null ? Array.Empty<Case>() : new[] { sw.Fallback })
            .Max(LongestCase);

    /// <summary>
    /// The most elements a row of this sequence's own value holds, whichever branch or case fills it.
    /// </summary>
    private static int LongestOwn(SequenceSpec spec) =>
        (spec.Gen ?? SoleItem(spec.Items)) is { } gen ? LongestOf(gen)
        : spec.Branches is not null ? spec.Branches.Max(branch => LongestOf(branch.Gen))
        : spec.Mix is not null ? LongestMix(spec.Mix)
        : LongestSwitch(spec.SwitchSpec!);

    /// <summary>
    /// Every list the rows hold, by the name they read it under, with the most elements a row of it
    /// can have: a column's own value, its named fields, and the lists of the member a reference
    /// took. In the order they are declared.
    /// </summary>
    /// <param name="specs">The columns of the rows, or of a pool's members.</param>
    /// <param name="pools">The columns of each pool's members, by the pool's name.</param>
    internal static IReadOnlyList<(string Name, int Most)> LongestLists(
        IReadOnlyList<SequenceSpec> specs,
        IReadOnlyDictionary<string, IReadOnlyList<SequenceSpec>> pools)
    {
        var lists = new List<(string Name, int Most)>();
        foreach (SequenceSpec spec in specs)
        {
            if (spec.RowPool is not null)
            {
                continue;
            }

            if (spec.Gen is { Type: "pool" } reference)
            {
                if (pools.TryGetValue(
                    (reference.Attr("value") ?? "").Trimmed(), out IReadOnlyList<SequenceSpec>? members))
                {
                    lists.AddRange(LongestLists(members, pools)
                        .Select(list => ($"{spec.Name}.{list.Name}", list.Most)));
                }

                continue;
            }

            if (SpecHoldsList(spec))
            {
                lists.Add((spec.Name, LongestOwn(spec)));
            }

            lists.AddRange(FieldGens(spec)
                .Where(field => SeparatorOf(field.Gen) is not null)
                .Select(field => ($"{spec.Name}.{field.Name}", LongestOf(field.Gen))));
        }

        return lists;
    }
}
