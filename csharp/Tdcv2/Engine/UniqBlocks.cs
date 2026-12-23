using Tdcv2.Model;
using Tdcv2.Sequence;

namespace Tdcv2.Engine;

/// <summary>Which rows may trade with which, for the columns of one group or one record.</summary>
/// <param name="Blocks">
/// Positions of the rows that agree on every column asked about, in order of first appearance.
/// </param>
/// <param name="Free">Whether each column may also go to a row of another block.</param>
internal sealed record UniqBlocks(
    IReadOnlyList<IReadOnlyList<int>> Blocks, IReadOnlyList<bool> Free)
{
    /// <summary>The most values × blocks a column is spread over; past it a value hardly repeats.</summary>
    private const long DealLimit = 4_000_000;

    /// <summary>The columns with their values moved.</summary>
    /// <param name="Columns">Every record in them is different when <c>Distinct</c> says so.</param>
    /// <param name="Distinct">
    /// How many different records there are, or — short of all — how many the values allow.
    /// </param>
    internal sealed record Arrangement(List<List<string>> Columns, int Distinct);

    /// <summary>Cut <paramref name="rows"/> by the values they hold in <paramref name="subjects"/>.</summary>
    internal static List<List<int>> By(
        IReadOnlyList<int> rows, IReadOnlyList<string> subjects,
        IReadOnlyDictionary<string, string[]> columns)
    {
        if (subjects.Count == 0)
        {
            return new List<List<int>> { Enumerable.Range(0, rows.Count).ToList() };
        }

        var blocks = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var order = new List<List<int>>();
        for (int k = 0; k < rows.Count; k++)
        {
            string key = string.Join('\0', subjects.Select(name => columns[name][rows[k]]));
            if (!blocks.TryGetValue(key, out List<int>? block))
            {
                block = new List<int>();
                blocks[key] = block;
                order.Add(block);
            }

            block.Add(k);
        }

        return order;
    }

    /// <summary>The blocks of a record with <c>uniq="true"</c>: by what its fields read above it.</summary>
    internal static UniqBlocks OfRecord(
        IReadOnlyList<Field> fields, IReadOnlyList<int> rows,
        IReadOnlyDictionary<string, string[]> columns)
    {
        List<IReadOnlyList<string>> read =
            fields.Select(field => BoundColumns.ReadBy(field.Gen, columns.ContainsKey)).ToList();
        return new UniqBlocks(
            By(rows, read.SelectMany(names => names).Distinct(StringComparer.Ordinal).ToList(), columns),
            read.ConvertAll(names => names.Count == 0));
    }

    /// <summary>
    /// Rearrange <paramref name="columns"/> so that no record repeats, each value staying where its
    /// block lets it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="Uniq.Arrange"/> deals whole columns afresh, so it needs every value to be as good
    /// on one row as on another. A value that answers a column of its row
    /// (<see cref="BoundColumns"/>) is not: rows may trade it only when they agree on that column. So
    /// each block of rows that agree is arranged on its own, and what still repeats — between two
    /// blocks, or in one too small to arrange — trades a value nothing binds with any other row.
    /// </para>
    /// <para>
    /// Both kinds of <c>uniq</c> come here: a config-level <c>&lt;uniq&gt;</c> group and
    /// <c>uniq="true"</c> on a record of several fields.
    /// </para>
    /// </remarks>
    internal Arrangement Arrange(IReadOnlyList<IReadOnlyList<string>> columns)
    {
        int size = columns.Count == 0 ? 0 : columns[0].Count;
        List<List<int>> counts = columns.Select(Uniq.ValueCounts).ToList();

        // One block means nothing was cut, and spreading anyway is NOT a no-op: it regroups the
        // column by value, a different order for the arrangement to work from. Many small blocks are
        // left as drawn too: a block of three rows has no share of two hundred values to be fair about.
        bool spread = this.Blocks.Count > 1 && this.Blocks.Count * 8L <= Math.Max(size, 64);
        List<int> sizes = this.Blocks.Select(block => block.Count).ToList();
        List<List<List<string>>?> dealt = columns
            .Select((column, c) =>
                spread && this.Free[c] && (long)counts[c].Count * this.Blocks.Count <= DealLimit
                    ? Deal(column, sizes)
                    : null)
            .ToList();
        List<List<IReadOnlyList<string>>> inBlock = this.Blocks
            .Select((block, b) => columns
                .Select((column, c) => (IReadOnlyList<string>)(
                    dealt[c]?[b] ?? block.Select(k => column[k]).ToList()))
                .ToList())
            .ToList();

        // Every block is measured before any of them is refused, because the number the refusal
        // carries has to describe the run the user asked for: a shape that renders 23 rows was
        // refused at 24 saying "at most 11", which is what one of its two blocks holds.
        int reach = inBlock.Sum(cells => Uniq.UpperBound(CountsOf(cells)));
        bool canTrade = this.Blocks.Count > 1 && this.Free.Contains(true);
        if (reach < size && (!canTrade || Uniq.UpperBound(CountsOf(columns)) < size))
        {
            return new Arrangement(new List<List<string>>(), reach);
        }

        var records = new string[size][];
        for (int b = 0; b < this.Blocks.Count; b++)
        {
            IReadOnlyList<int> block = this.Blocks[b];
            IReadOnlyList<IReadOnlyList<string>> cells =
                block.Count == 1 ? inBlock[b] : Uniq.Arrange(inBlock[b]).Columns;
            for (int at = 0; at < block.Count; at++)
            {
                int index = at;
                records[block[at]] = cells.Select(column => column[index]).ToArray();
            }
        }

        int distinct = this.TradeFree(records);
        return new Arrangement(
            columns.Select((_, c) => records.Select(record => record[c]).ToList()).ToList(),
            distinct < size ? Math.Max(distinct, reach < size ? reach : 0) : distinct);
    }

    private static List<IReadOnlyList<int>> CountsOf(IEnumerable<IReadOnlyList<string>> columns) =>
        columns.Select(column => (IReadOnlyList<int>)Uniq.ValueCounts(column)).ToList();

    private static string KeyOf(string[] record) => string.Join('\0', record);

    private static string[] With(string[] record, int c, string value)
    {
        var changed = (string[])record.Clone();
        changed[c] = value;
        return changed;
    }

    /// <summary>
    /// Give each repeated record a value from another row, wherever that row stands, and that row
    /// its own — only values nothing binds, and only when both records come out new. Says how many
    /// different records there are in the end.
    /// </summary>
    /// <remarks>
    /// The number of rows looked at is bounded: past it the values are spent, and the search would
    /// only confirm it.
    /// </remarks>
    private int TradeFree(string[][] records)
    {
        var held = new Dictionary<string, int>(StringComparer.Ordinal);
        void Count(string key, int by)
        {
            int now = held.GetValueOrDefault(key) + by;
            if (now == 0)
            {
                held.Remove(key);
            }
            else
            {
                held[key] = now;
            }
        }

        foreach (string[] record in records)
        {
            Count(KeyOf(record), 1);
        }

        int size = records.Length;
        if (held.Count == size)
        {
            return size;
        }

        long tries = (64L * size) + 100_000;
        int next = 0;
        bool Trade(int i, int c)
        {
            string[] mine = records[i];
            for (int step = 0; step < size && tries > 0; step++)
            {
                int j = (int)(((long)next + step) % size);
                string[] theirs = records[j];
                tries--;
                if (theirs[c] == mine[c])
                {
                    continue;
                }

                string[] one = With(mine, c, theirs[c]);
                string[] other = With(theirs, c, mine[c]);
                string oneKey = KeyOf(one);
                string otherKey = KeyOf(other);
                if (oneKey == otherKey || held.ContainsKey(oneKey) || held.ContainsKey(otherKey))
                {
                    continue;
                }

                Count(KeyOf(mine), -1);
                Count(KeyOf(theirs), -1);
                Count(oneKey, 1);
                Count(otherKey, 1);
                records[i] = one;
                records[j] = other;
                next = (j + 1) % size;
                return true;
            }

            return false;
        }

        for (int i = 0; i < size; i++)
        {
            if (held.GetValueOrDefault(KeyOf(records[i])) < 2)
            {
                continue;
            }

            for (int c = 0; c < this.Free.Count; c++)
            {
                if (this.Free[c] && Trade(i, c))
                {
                    break;
                }
            }
        }

        return held.Count;
    }

    /// <summary>
    /// Spread one column's values across the blocks before anything is arranged inside them.
    /// </summary>
    /// <remarks>
    /// <para>A <c>text</c> list is laid out in exact shares over the WHOLE column, and then the
    /// subject of a <c>&lt;switch&gt;</c> cuts the rows into blocks — so a block gets whichever values happened
    /// to fall there, not a fair share of them. Measured on a group of four over 29 rows: the male
    /// block came out <c>[7,3,4]</c> and <c>[6,5,3]</c> where an even deal is <c>[5,5,4]</c> and
    /// <c>[5,5,4]</c>, and that is the difference between 13 achievable tuples and 14. The run was
    /// refused for want of data it had.</para>
    /// <para>Each value is split over the blocks in proportion to their sizes, largest remainder
    /// first, clamped to the room a block has left. The MULTISET is untouched — the same values in
    /// the same numbers, only distributed — so every declared percentage survives exactly.</para>
    /// <para>Internal rather than private so <c>BlockDealTest</c> can pin the rule itself. The
    /// arrangement IS the output, so it deserves a test that names the values it expects rather
    /// than only the shapes that happen to exercise it.</para>
    /// </remarks>
    internal static List<List<string>> Deal(
        IReadOnlyList<string> column, IReadOnlyList<int> sizes)
    {
        var order = new List<string>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string value in column)
        {
            if (!counts.ContainsKey(value))
            {
                order.Add(value);
            }

            counts[value] = counts.GetValueOrDefault(value) + 1;
        }

        int total = column.Count;
        var outp = new List<List<string>>();
        for (int i = 0; i < sizes.Count; i++)
        {
            outp.Add(new List<string>());
        }

        if (total == 0)
        {
            return outp;
        }

        /*
         * Two phases, both global. FLOORS first: value v owes block b floor(want·size/total),
         * and the floors of one block can never exceed its size, because the exact shares of
         * one block sum to the size itself. Then the LEFTOVER UNITS: every claim a value holds
         * on a block — its fractional remainder there — goes into one list, sorted by
         * remainder, ties by value order then block order, and the walk assigns a unit
         * wherever the value still has copies to place and the block still has room.
         *
         * Assigning per VALUE was tried twice and starved a block both times. With equal
         * blocks every remainder is a tie, and "ties to block 0" filled it before the last
         * value arrived — [1,4] where a fair split is [2,3]. A room tie-break cured the ties
         * and left the non-ties: an ODD count cuts blocks 13/12, every value's remainder
         * favours the 13, and the fifth value landed [1,4] again — the whole difference
         * between "count 25 collects" and "at most 24". The global walk cannot starve anyone:
         * it hands out exactly each block's deficit, and a filled block simply stops winning
         * claims.
         */
        int valueCount = order.Count;
        int blockCount = sizes.Count;
        int[][] floors = new int[valueCount][];
        int[] leftover = new int[valueCount];
        int[] room = new int[blockCount];
        for (int b = 0; b < blockCount; b++)
        {
            room[b] = sizes[b];
        }

        for (int v = 0; v < valueCount; v++)
        {
            int want = counts.GetValueOrDefault(order[v]);
            floors[v] = new int[blockCount];
            int placed = 0;
            for (int b = 0; b < blockCount; b++)
            {
                int f = (int)Math.Floor((double)want * sizes[b] / total);
                floors[v][b] = f;
                placed += f;
                room[b] -= f;
            }

            leftover[v] = want - placed;
        }

        var claims = new List<(double Rem, int V, int B)>(valueCount * blockCount);
        for (int v = 0; v < valueCount; v++)
        {
            int want = counts.GetValueOrDefault(order[v]);
            for (int b = 0; b < blockCount; b++)
            {
                claims.Add((((double)want * sizes[b] / total) - floors[v][b], v, b));
            }
        }

        claims.Sort((a, c) =>
        {
            int byRem = c.Rem.CompareTo(a.Rem);
            if (byRem != 0)
            {
                return byRem;
            }

            int byValue = a.V.CompareTo(c.V);
            return byValue != 0 ? byValue : a.B.CompareTo(c.B);
        });
        foreach ((double _, int v, int b) in claims)
        {
            if (leftover[v] > 0 && room[b] > 0)
            {
                floors[v][b]++;
                leftover[v]--;
                room[b]--;
            }
        }

        for (int b = 0; b < blockCount; b++)
        {
            for (int v = 0; v < valueCount; v++)
            {
                for (int k = 0; k < floors[v][b]; k++)
                {
                    outp[b].Add(order[v]);
                }
            }
        }

        return outp;
    }
}
