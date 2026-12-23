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
