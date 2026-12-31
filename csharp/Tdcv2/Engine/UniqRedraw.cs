using Tdcv2.Sequence;

namespace Tdcv2.Engine;

/// <summary>
/// The cells of a group or of a record, by member and by place among its rows.
/// </summary>
/// <param name="At">The text of the cell; empty for a blank.</param>
/// <param name="Free">May this cell be drawn again?</param>
/// <param name="Kept">
/// What the cell was dealt and keeps when it is drawn again: its case, a length, a word beside it.
/// </param>
/// <param name="Redraw">
/// The cell drawn again, by the attempt after the place; null when the draw left it blank.
/// </param>
internal sealed record UniqCells(
    Func<int, int, string> At,
    Func<int, int, bool> Free,
    Func<int, int, string> Kept,
    Func<int, int, int, DrawnCell?> Redraw);

/// <summary>Making records unique by drawing cells again.</summary>
/// <remarks>
/// <para>
/// A list holds shares, so a <c>uniq</c> may only move its values between rows. A number, a date or a
/// pattern holds none: any other draw is as good (<see cref="Firmness.Drawn"/>). Moved
/// like the rest, such a column made whole groups impossible: 60 rows of <c>1..40</c> beside three
/// words have 120 records to choose from, but a number that came up four times has only three words
/// to stand beside, and the run was refused.
/// </para>
/// <para>
/// So a row whose record an earlier row holds draws its free cells again, on streams of its own,
/// until the record is new. No other row changes. That leaves two kinds of rows:
/// </para>
/// <list type="bullet">
/// <item><description>
/// <b>A row with no free cell</b> trades its values with other rows (<see cref="UniqBlocks"/>).
/// </description></item>
/// <item><description>
/// <b>A row that finds nothing new in a thousand draws.</b> Then nearly every record there is has
/// been taken, and luck will not find the few that are left. The free columns are dealt evenly over
/// all the values they can have, which leaves the arrangement the most room there is.
/// </description></item>
/// </list>
/// </remarks>
internal static class UniqRedraw
{
    /// <summary>The draw a cell comes from: the place it was made for, and the attempt, 0 for the first.</summary>
    internal readonly record struct Origin(int K, int Attempt);

    /// <param name="Drawn">The attempt that gave each row a new record.</param>
    /// <param name="Left">The rows that still repeat.</param>
    /// <param name="Tight">Did a row with a free cell find no new record?</param>
    internal sealed record Redraws(Dictionary<int, int> Drawn, List<int> Left, bool Tight);

    /// <summary>
    /// Draw the free cells of each <paramref name="repeated"/> row again until its record is new.
    /// </summary>
    /// <param name="taken">
    /// The records it may not have; asked for once, and only when some cell is free: on a long run it
    /// reads every record.
    /// </param>
    internal static Redraws RedrawRepeats(
        IReadOnlyList<int> repeated, int width, UniqCells cells, Func<ExactUniq.IMembership> taken)
    {
        var drawn = new Dictionary<int, int>();
        var left = new List<int>();
        var placed = new HashSet<string>(StringComparer.Ordinal);
        ExactUniq.IMembership? records = null;
        bool Known(string key) => placed.Contains(key) || (records ??= taken()).Has(key);
        bool tight = false;
        foreach (int k in repeated)
        {
            List<int> free = tight
                ? new List<int>()
                : Enumerable.Range(0, width).Where(m => cells.Free(m, k)).ToList();
            if (free.Count == 0)
            {
                left.Add(k);
                continue;
            }

            string[] record = Enumerable.Range(0, width).Select(m => cells.At(m, k)).ToArray();
            int attempt = FirstNew(k, record, free, cells, Known);
            if (attempt == 0)
            {
                tight = true;
                left.Add(k);
                continue;
            }

            drawn[k] = attempt;
            placed.Add(UniqBlocks.KeyOf(record));
        }

        return new Redraws(drawn, left, tight);
    }

    /// <summary>
    /// The first attempt that gives the row a new record, which <paramref name="record"/> then holds;
    /// 0 when none does.
    /// </summary>
    private static int FirstNew(
        int k, string[] record, List<int> free, UniqCells cells, Func<string, bool> known)
    {
        int tried = 0;
        for (int attempt = 1;
             attempt <= DistinctRepair.Attempts && tried < DistinctRepair.Fuse;
             attempt++)
        {
            List<DrawnCell?> again = free.ConvertAll(m => cells.Redraw(m, k, attempt));
            if (again.Contains(null))
            {
                continue;
            }

            for (int f = 0; f < free.Count; f++)
            {
                record[free[f]] = again[f]!.Value.Value;
            }

            if (!known(UniqBlocks.KeyOf(record)))
            {
                return attempt;
            }

            tried++;
        }

        return 0;
    }

    /// <summary>The cell of row <paramref name="k"/> as it was drawn again; null for a cell that stayed.</summary>
    internal static DrawnCell? RedrawnCellAt(
        UniqCells cells, int m, IReadOnlyDictionary<int, int> drawn, int k) =>
        drawn.TryGetValue(k, out int attempt) && cells.Free(m, k)
            ? cells.Redraw(m, k, attempt)
            : null;

    /// <summary>What became of the records of a group.</summary>
    /// <param name="Drawn">
    /// Where the cells of a row drawn again come from, by member; null for a cell that stayed.
    /// </param>
    /// <param name="Columns">
    /// The columns after that and, when <c>Moved</c>, after their values changed rows.
    /// </param>
    /// <param name="Distinct">
    /// How many different records there are, or — short of all — how many the values allow.
    /// </param>
    internal sealed record Settled(
        Dictionary<int, Origin?[]> Drawn, List<List<string>> Columns, bool Moved, int Distinct);

    /// <summary>
    /// Make every record of <paramref name="columns"/> different: draw again where that is free, move
    /// values elsewhere.
    /// </summary>
    internal static Settled SettleRecords(
        IReadOnlyList<IReadOnlyList<string>> columns, UniqCells cells, Func<UniqBlocks> cut)
    {
        int size = columns.Count == 0 ? 0 : columns[0].Count;
        var held = new HashSet<string>(StringComparer.Ordinal);
        var repeated = new List<int>();
        var record = new string[columns.Count];
        for (int k = 0; k < size; k++)
        {
            for (int m = 0; m < record.Length; m++)
            {
                record[m] = columns[m][k];
            }

            if (!held.Add(UniqBlocks.KeyOf(record)))
            {
                repeated.Add(k);
            }
        }

        Redraws again = RedrawRepeats(
            repeated, columns.Count, cells, () => new ExactUniq.ExactMembership(held));
        List<List<string>> settled = columns.Select(column => column.ToList()).ToList();
        var origins = new Dictionary<int, Origin?[]>();
        foreach ((int k, int attempt) in again.Drawn)
        {
            var row = new Origin?[columns.Count];
            for (int m = 0; m < row.Length; m++)
            {
                if (RedrawnCellAt(cells, m, again.Drawn, k) is { } cell)
                {
                    settled[m][k] = cell.Value;
                    row[m] = new Origin(k, attempt);
                }
            }

            origins[k] = row;
        }

        if (again.Left.Count == 0)
        {
            return new Settled(origins, settled, false, size);
        }

        UniqBlocks blocks = cut();
        int reached = 0;
        if (!again.Tight)
        {
            UniqBlocks.Arrangement traded = blocks.Arrange(settled);
            if (traded.Distinct == size)
            {
                return new Settled(origins, traded.Columns, true, size);
            }

            reached = traded.Distinct;
        }

        List<List<string>> even = columns.Select(column => column.ToList()).ToList();
        Dictionary<int, Origin?[]> dealt = DealEvenly(even, cells, blocks);
        if (!again.Tight && dealt.Count == 0 && again.Drawn.Count == 0)
        {
            // Not one cell is free, so this is what was arranged above.
            return new Settled(origins, settled, true, reached);
        }

        UniqBlocks.Arrangement arranged = blocks.Arrange(even);
        return new Settled(
            dealt, arranged.Columns, true, Math.Max(reached, arranged.Distinct));
    }

    /// <summary>
    /// Every free column dealt evenly over the values it can have, among the cells that keep the same:
    /// a cell keeps what was drawn while its value is owed to a row, and takes a value still owed after.
    /// Says which cells took another value, and where it was drawn.
    /// </summary>
    private static Dictionary<int, Origin?[]> DealEvenly(
        List<List<string>> columns, UniqCells cells, UniqBlocks cut)
    {
        var drawn = new Dictionary<int, Origin?[]>();
        var blockAt = new int[columns.Count == 0 ? 0 : columns[0].Count];
        for (int b = 0; b < cut.Blocks.Count; b++)
        {
            foreach (int k in cut.Blocks[b])
            {
                blockAt[k] = b;
            }
        }

        for (int column = 0; column < columns.Count; column++)
        {
            int m = column;
            List<string> texts = columns[m];
            List<List<int>> shares = Enumerable.Range(0, texts.Count)
                .Where(k => cells.Free(m, k))
                .GroupBy(k => (cut.Classes[m][blockAt[k]], cells.Kept(m, k)))
                .Select(share => share.ToList())
                .ToList();
            foreach (List<int> rows in shares)
            {
                List<(string Value, Origin From)> values = ValuesOf(m, rows, cells);
                int each = rows.Count / values.Count;
                int spare = rows.Count % values.Count;
                var owed = new Dictionary<string, int>(StringComparer.Ordinal);
                for (int v = 0; v < values.Count; v++)
                {
                    owed[values[v].Value] = each + (v < spare ? 1 : 0);
                }

                var waiting = new List<int>();
                foreach (int k in rows)
                {
                    if (owed.TryGetValue(texts[k], out int due) && due > 0)
                    {
                        owed[texts[k]] = due - 1;
                    }
                    else
                    {
                        waiting.Add(k);
                    }
                }

                int at = 0;
                foreach ((string value, Origin from) in values)
                {
                    for (int n = owed[value]; n > 0; n--)
                    {
                        int k = waiting[at++];
                        if (!drawn.TryGetValue(k, out Origin?[]? row))
                        {
                            row = new Origin?[columns.Count];
                            drawn[k] = row;
                        }

                        row[m] = from;
                        texts[k] = value;
                    }
                }
            }
        }

        return drawn;
    }

    /// <summary>
    /// The values these cells can have, each with the draw it was first seen in, up to one for a row.
    /// </summary>
    /// <remarks>
    /// They are drawn until nothing new has come up for eight times as many draws as there are values.
    /// </remarks>
    private static List<(string Value, Origin From)> ValuesOf(int m, List<int> rows, UniqCells cells)
    {
        var values = new List<(string Value, Origin From)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (int k in rows)
        {
            string value = cells.At(m, k);
            if (seen.Add(value))
            {
                values.Add((value, new Origin(k, 0)));
            }
        }

        long since = 0;
        for (long n = 0; values.Count < rows.Count && since < 64 + (8L * values.Count); n++)
        {
            int k = rows[(int)(n % rows.Count)];
            int attempt = (int)(1 + (n / rows.Count));
            since++;
            if (cells.Redraw(m, k, attempt) is { } again && seen.Add(again.Value))
            {
                values.Add((again.Value, new Origin(k, attempt)));
                since = 0;
            }
        }

        return values;
    }
}
