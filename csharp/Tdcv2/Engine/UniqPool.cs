using Tdcv2.Sequence;

namespace Tdcv2.Engine;

/// <summary>
/// Arranging the repair pool of <see cref="ExactUniq"/>: the few rows taken out of a run so that no
/// two records of it are the same.
/// </summary>
/// <remarks>
/// The rows of one block may trade every value and are arranged by themselves. That is not enough
/// when the blocks are small. A line of a file linked by <c>row=</c> stands on a handful of rows, and
/// a handful of rows has no value to spare — while the column beside it, which nothing binds, may take
/// one from any row of the run. So a pool that cannot be settled block by block is settled a second
/// time, wider, by the rule of the in-memory engine: each column trades within its own class
/// (<see cref="UniqBlocks"/>).
/// </remarks>
internal static class UniqPool
{
    /// <summary>The pool's columns with their values moved, or null when they are not distinct.</summary>
    internal delegate List<List<string>>? Arranger(
        IReadOnlyList<IReadOnlyList<string>> columns, IReadOnlyList<int> rows,
        Func<int, string>? blockOf, ExactUniq.IMembership taken, ExactUniq.RepairReport report);

    /// <summary>What the run already holds, and what the repair has handed out so far.</summary>
    private sealed class TakenToo : ExactUniq.IMembership
    {
        private readonly ExactUniq.IMembership _held;
        private readonly HashSet<string> _placed;

        internal TakenToo(ExactUniq.IMembership held, HashSet<string> placed)
        {
            _held = held;
            _placed = placed;
        }

        public bool Has(string key) => _placed.Contains(key) || _held.Has(key);
    }

    /// <summary>One block at a time: values only ever move among rows that were allowed to hold them.</summary>
    internal static List<List<string>>? EachBlock(
        IReadOnlyList<IReadOnlyList<string>> columns, IReadOnlyList<int> rows,
        Func<int, string>? blockOf, ExactUniq.IMembership taken, ExactUniq.RepairReport report)
    {
        IReadOnlyList<IReadOnlyList<int>> blocks =
            Cut(rows, blockOf, Array.Empty<RowAnswer?>()).Blocks;
        List<List<string>> moved = columns.Select(column => column.ToList()).ToList();
        // What the blocks before it were given is taken too: two blocks can hold the same values, and
        // arranged without a word of each other they handed out one record twice.
        var placed = new HashSet<string>(StringComparer.Ordinal);
        var used = new TakenToo(taken, placed);
        foreach (IReadOnlyList<int> positions in blocks)
        {
            List<IReadOnlyList<string>> cells = columns
                .Select(column => (IReadOnlyList<string>)positions.Select(m => column[m]).ToList())
                .ToList();
            List<List<string>>? arranged = ArrangeAvoiding(cells, used, positions.Count, report);
            if (arranged is null)
            {
                return null;
            }

            for (int at = 0; at < positions.Count; at++)
            {
                for (int c = 0; c < arranged.Count; c++)
                {
                    moved[c][positions[at]] = arranged[c][at];
                }

                if (blocks.Count > 1)
                {
                    int index = at;
                    placed.Add(KeyOf(arranged.ConvertAll(column => column[index])));
                }
            }
        }

        return moved;
    }

    /// <summary>
    /// All blocks together, each column trading between the rows that agree on what it answers to.
    /// </summary>
    internal static Arranger AcrossBlocks(IReadOnlyList<RowAnswer?> each) =>
        (columns, rows, blockOf, taken, report) =>
        {
            UniqBlocks cut = Cut(rows, blockOf, each);
            List<List<string>> start = cut.Arrange(columns).Columns;
            if (start.Count == 0)
            {
                return null;
            }

            var blockAt = new int[rows.Count];
            for (int b = 0; b < cut.Blocks.Count; b++)
            {
                foreach (int m in cut.Blocks[b])
                {
                    blockAt[m] = b;
                }
            }

            return ArrangeAvoiding(
                columns, taken, rows.Count, report, start,
                (col, i, j) => cut.Classes[col][blockAt[i]] == cut.Classes[col][blockAt[j]]);
        };

    private static UniqBlocks Cut(
        IReadOnlyList<int> rows, Func<int, string>? blockOf, IReadOnlyList<RowAnswer?> each) =>
        UniqBlocks.Cut(rows, blockOf is null ? null : (row, _) => blockOf(row), each);

    /// <summary>
    /// Rearrange the pool's columns so its tuples are distinct and none is already taken.
    /// </summary>
    /// <remarks>
    /// Each column is permuted within itself, never added to or taken from, so the pool's totals
    /// survive the pass. What changes is which values meet each other.
    /// </remarks>
    /// <param name="start">What to start from, for rows of several blocks.</param>
    /// <param name="mayTrade">Which cells two rows of them may trade: a column and the two rows.</param>
    private static List<List<string>>? ArrangeAvoiding(
        IReadOnlyList<IReadOnlyList<string>> columns, ExactUniq.IMembership forbidden, int size,
        ExactUniq.RepairReport report, IReadOnlyList<List<string>>? start = null,
        Func<int, int, int, bool>? mayTrade = null)
    {
        int k = columns.Count;
        if (size == 0 || k == 0)
        {
            return columns.Select(c => c.ToList()).ToList();
        }

        // Said BEFORE the first deal: Uniq.Arrange below is itself seconds of work on a large
        // pool, and a watcher that only heard from the sweep loop would sit on a stale
        // "uniq-sort" throughout it. The phase NAME answers "what is it doing".
        report.Step(size);
        IReadOnlyList<List<string>> arranged = start ?? Uniq.Arrange(columns).Columns;
        var rows = new List<List<string>>(size);
        for (int i = 0; i < size; i++)
        {
            rows.Add(arranged.Select(column => column[i]).ToList());
        }

        int reportEvery = Math.Max(1, size / 200);
        for (int sweep = 0; sweep < 32; sweep++)
        {
            // Each sweep is another `size` units taken on, so the scale grows with the work
            // instead of the counter restarting inside the phase.
            if (sweep > 0)
            {
                report.Step(size);
            }

            var tally = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (List<string> row in rows)
            {
                string key = KeyOf(row);
                tally[key] = tally.GetValueOrDefault(key) + 1;
            }

            bool improved = false;
            for (int i = 0; i < size; i++)
            {
                if (i % reportEvery == 0)
                {
                    report.At(i);
                }

                List<string> ri = rows[i];
                string keyI = KeyOf(ri);
                if (!IsBad(tally, forbidden, keyI))
                {
                    continue;
                }

                bool done = false;
                for (int col = 0; col < k && !done; col++)
                {
                    for (int j = 0; j < size && !done; j++)
                    {
                        List<string> rj = rows[j];
                        if (j == i || ri[col] == rj[col] || mayTrade?.Invoke(col, i, j) == false)
                        {
                            continue;
                        }

                        var ni = new List<string>(ri);
                        var nj = new List<string>(rj);
                        ni[col] = rj[col];
                        nj[col] = ri[col];
                        string keyJ = KeyOf(rj);
                        string newI = KeyOf(ni);
                        string newJ = KeyOf(nj);

                        // Row i is known bad — that is why a partner is being looked for at all.
                        int before = 1 + (IsBad(tally, forbidden, keyJ) ? 1 : 0);
                        // A swap moves two rows, so only four tallies can change. Computing the
                        // delta beats copying the whole table inside the innermost loop, which is
                        // what makes a large pool finish rather than hang.
                        int after =
                            (IsBadAfter(tally, forbidden, newI, keyI, keyJ, newI, newJ) ? 1 : 0)
                            + (IsBadAfter(tally, forbidden, newJ, keyI, keyJ, newI, newJ) ? 1 : 0);
                        if (after < before)
                        {
                            rows[i] = ni;
                            rows[j] = nj;
                            tally[keyI] = tally.GetValueOrDefault(keyI) - 1;
                            tally[keyJ] = tally.GetValueOrDefault(keyJ) - 1;
                            tally[newI] = tally.GetValueOrDefault(newI) + 1;
                            tally[newJ] = tally.GetValueOrDefault(newJ) + 1;
                            improved = true;
                            done = true;
                        }
                    }
                }
            }

            if (!improved)
            {
                break;
            }
        }

        var finalTally = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (List<string> row in rows)
        {
            string key = KeyOf(row);
            finalTally[key] = finalTally.GetValueOrDefault(key) + 1;
        }

        if (rows.Any(row => IsBad(finalTally, forbidden, KeyOf(row))))
        {
            return null;
        }

        var result = new List<List<string>>(k);
        for (int j = 0; j < k; j++)
        {
            result.Add(rows.Select(row => row[j]).ToList());
        }

        return result;
    }

    private static bool IsBad(
        IReadOnlyDictionary<string, int> tally, ExactUniq.IMembership forbidden, string key) =>
        tally.GetValueOrDefault(key) > 1 || forbidden.Has(key);

    /// <summary>The verdict on <paramref name="key"/> as it would stand after the two rows swapped.</summary>
    private static bool IsBadAfter(
        IReadOnlyDictionary<string, int> tally, ExactUniq.IMembership forbidden, string key, string oldI,
        string oldJ, string newI, string newJ)
    {
        int after = tally.GetValueOrDefault(key)
            + (key == newI ? 1 : 0)
            + (key == newJ ? 1 : 0)
            - (key == oldI ? 1 : 0)
            - (key == oldJ ? 1 : 0);
        return after > 1 || forbidden.Has(key);
    }

    private static string KeyOf(IReadOnlyList<string> row) => string.Join(ExactUniq.Join, row);
}
