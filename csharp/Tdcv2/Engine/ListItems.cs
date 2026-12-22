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

    /// <summary>
    /// Where the elements of a <c>&lt;uniq&gt;</c> member's row came from, once its group moved its
    /// cells: the elements move with the cell.
    /// </summary>
    /// <remarks>
    /// <paramref name="rows"/> names the rows whose cells may have changed. Between them the column
    /// holds the same texts as before, so each row takes the elements of the first row, not taken
    /// yet, that held its text. Two equal texts are two equal cells, so which of the two is taken
    /// does not matter.
    /// </remarks>
    internal static IReadOnlyDictionary<int, int> SourceRows(
        Func<int, string?> before, Func<int, string?> after, IReadOnlyList<int> rows)
    {
        var holders = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
        foreach (int row in rows)
        {
            string text = before(row) ?? "";
            if (!holders.TryGetValue(text, out Queue<int>? held))
            {
                held = new Queue<int>();
                holders[text] = held;
            }

            held.Enqueue(row);
        }

        var from = new Dictionary<int, int>(rows.Count);
        foreach (int row in rows)
        {
            if (holders.TryGetValue(after(row) ?? "", out Queue<int>? held) && held.Count > 0)
            {
                from[row] = held.Dequeue();
            }
        }

        return from;
    }

    /// <summary>
    /// The elements of a <c>&lt;uniq&gt;</c> member after its group moved its cells, or <c>null</c>
    /// for a member that holds no list.
    /// </summary>
    /// <remarks>
    /// Where each row's elements came from is worked out when the first of them is asked for: a
    /// config that never reads the list must not pay for the pairing. The answer is one object
    /// swapped in whole, so a reader on another thread sees all of it or works out the same again.
    /// </remarks>
    internal static Func<int, IReadOnlyList<string>>? Moved(
        Func<int, IReadOnlyList<string>>? items,
        Func<int, string?> before,
        Func<int, string?> after,
        Func<IReadOnlyList<int>> movedRows)
    {
        if (items is null)
        {
            return null;
        }

        IReadOnlyDictionary<int, int>? sources = null;
        return row =>
        {
            IReadOnlyDictionary<int, int>? from = Volatile.Read(ref sources);
            if (from is null)
            {
                from = SourceRows(before, after, movedRows());
                Volatile.Write(ref sources, from);
            }

            return items(from.TryGetValue(row, out int source) ? source : row);
        };
    }
}
