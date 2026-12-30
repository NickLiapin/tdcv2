namespace Tdcv2.Engine;

/// <summary>One value drawn again for one row, and what is known of it beside the text.</summary>
internal readonly record struct DrawnCell(string Value, string? Separator, long? Instant);

/// <summary>
/// What goes with a cell when a <c>&lt;uniq&gt;</c> moves it to another row: the elements of its
/// list (<see cref="ListItems"/>) and the date it was printed from (<see cref="Instants"/>).
/// </summary>
/// <remarks>
/// The group is settled on the finished TEXTS, so it would leave what stands beside the text behind.
/// This says which row each cell came from, told by the texts alone.
/// </remarks>
internal static class SettledCells
{
    /// <summary>What the cell of a row became, where a group did not leave it alone.</summary>
    /// <param name="Again">The new draw; null when the cell of another row was put there.</param>
    /// <param name="From">That row.</param>
    internal readonly record struct Became(DrawnCell? Again, int From)
    {
        internal static Became? Drawn(DrawnCell? again) =>
            again is null ? null : new Became(again, -1);
    }

    /// <summary>
    /// The elements of a member of a group once some of its cells were drawn again: a row the group
    /// left alone keeps its own, and a row it drew again has those of the new draw.
    /// </summary>
    /// <param name="after">The column with the new cells in it.</param>
    internal static Func<int, IReadOnlyList<string>> ItemsOf(
        Func<int, IReadOnlyList<string>> before, Func<int, string?> after,
        Func<int, Became?> became) =>
        row => became(row) is not { } now ? before(row)
            : now.Again is { } again ? ListItems.OfCell(after(row), again.Separator)
            : before(now.From);

    /// <summary>
    /// The dates of a member of a group once some of its cells were drawn again, by the same rule.
    /// </summary>
    internal static Func<int, long?> InstantsOf(
        Func<int, long?> before, Func<int, Became?> became) =>
        row => became(row) is not { } now ? before(row)
            : now.Again is { } again ? again.Instant
            : before(now.From);

    /// <summary>The row each cell came from, for the rows whose text changed.</summary>
    /// <remarks>
    /// The group rearranges texts, so between <paramref name="rows"/> the column holds the same ones
    /// as before. A row whose text did not change kept its cell. Each other row, in the order of the
    /// file, takes the first row, not taken yet, that lost its text. Two cells can print alike and
    /// differ in what stands beside them — two times of one day — and either answer is a cell that
    /// was drawn and is printed once, on a row that shows its text.
    /// </remarks>
    internal static IReadOnlyDictionary<int, int> SourceRows(
        Func<int, string?> before, Func<int, string?> after, IReadOnlyList<int> rows)
    {
        List<int> changed = rows.Where(row => (before(row) ?? "") != (after(row) ?? "")).ToList();
        var holders = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
        foreach (int row in changed)
        {
            string text = before(row) ?? "";
            if (!holders.TryGetValue(text, out Queue<int>? held))
            {
                held = new Queue<int>();
                holders[text] = held;
            }

            held.Enqueue(row);
        }

        var from = new Dictionary<int, int>(changed.Count);
        foreach (int row in changed)
        {
            if (holders.TryGetValue(after(row) ?? "", out Queue<int>? held) && held.Count > 0)
            {
                from[row] = held.Dequeue();
            }
        }

        return from;
    }

    /// <summary>
    /// <see cref="SourceRows"/> as a question about one row, worked out when it is first asked.
    /// </summary>
    /// <remarks>
    /// A config that never reads what stands beside the text must not pay for the pairing. The answer
    /// is one object swapped in whole, so a reader on another thread sees all of it or works out the
    /// same again.
    /// </remarks>
    internal static Func<int, int> SourceOf(
        Func<int, string?> before, Func<int, string?> after, Func<IReadOnlyList<int>> movedRows)
    {
        IReadOnlyDictionary<int, int>? sources = null;
        return row =>
        {
            IReadOnlyDictionary<int, int>? from = Volatile.Read(ref sources);
            if (from is null)
            {
                from = SourceRows(before, after, movedRows());
                Volatile.Write(ref sources, from);
            }

            return from.TryGetValue(row, out int source) ? source : row;
        };
    }
}
