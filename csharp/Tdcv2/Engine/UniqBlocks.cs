using System.Text;
using Tdcv2.Model;
using Tdcv2.Sequence;

namespace Tdcv2.Engine;

/// <summary>What a row answers to one tie with; <c>k</c> is its place among the rows of the <c>uniq</c>.</summary>
internal delegate string RowAnswer(int row, int k);

/// <summary>A run's columns, as a <c>uniq</c> asks about them. Each engine keeps them its own way.</summary>
/// <param name="IsColumn">Is there a column of this name?</param>
/// <param name="ValueAt">Its value on a row, or null where it has none.</param>
/// <param name="Holds">Does this condition of <c>missing_when=</c> hold on the row?</param>
internal sealed record RowReader(
    Func<string, bool> IsColumn, Func<string, int, string?> ValueAt, Func<string, int, bool> Holds)
{
    /// <summary>Which rows may trade: those of one key. Null when there is nothing to agree on.</summary>
    /// <remarks>
    /// Each answer is written behind its length: a drawn value may hold any separator anyone could
    /// pick, and no key can be mistaken for <see cref="ExactUniq.OutsideBlock"/>.
    /// </remarks>
    internal RowAnswer? KeyOf(RowTies ties, IReadOnlyList<RowAnswer>? own = null)
    {
        var answers = new List<RowAnswer>();
        answers.AddRange(ties.Columns.Select(
            name => (RowAnswer)((row, _) => this.ValueAt(name, row) ?? string.Empty)));
        answers.AddRange(ties.Conditions.Select(
            when => (RowAnswer)((row, _) => this.Holds(when, row) ? "true" : "false")));
        answers.AddRange(own ?? Array.Empty<RowAnswer>());
        if (answers.Count == 0)
        {
            return null;
        }

        return (row, k) =>
        {
            var key = new StringBuilder();
            foreach (RowAnswer answer in answers)
            {
                string text = answer(row, k);
                key.Append(text.Length).Append(':').Append(text);
            }

            return key.ToString();
        };
    }
}

/// <summary>What the members of a <c>&lt;uniq&gt;</c> group answer to.</summary>
/// <param name="All">Everything the rows of one block agree on.</param>
/// <param name="Each">For each member, what two rows have to agree on to trade its value.</param>
/// <param name="Read">
/// The members another member reads: the blocks are cut by their values, so they keep to them.
/// </param>
internal sealed record GroupTies(
    RowTies All, IReadOnlyList<RowTies> Each, IReadOnlySet<string> Read)
{
    internal static GroupTies Of(
        IReadOnlyList<string> members, IReadOnlyDictionary<string, SequenceSpec> byName,
        string? inject, Func<string, bool> isColumn)
    {
        var inGroup = new HashSet<string>(members, StringComparer.Ordinal);
        List<RowTies> drawn = members
            .Select(name => BoundColumns.Of(
                byName.GetValueOrDefault(name), inject, isColumn, inGroup.Contains))
            .ToList();
        RowTies asked = RowTies.Merged(drawn);
        var read = new HashSet<string>(
            asked.Columns.Concat(asked.Tested).Where(inGroup.Contains), StringComparer.Ordinal);
        // A member that belongs to its row answers to itself.
        List<RowTies> ties = drawn
            .Select((tie, m) => tie.Own
                ? tie with { Columns = RowTies.Once(tie.Columns.Append(members[m])) }
                : tie)
            .ToList();
        RowTies all = RowTies.Merged(ties);
        return new GroupTies(
            all, ties.Select((tie, m) => read.Contains(members[m]) ? all : tie).ToList(), read);
    }

    /// <summary>The ties of members that read nothing: only their blanks bind them.</summary>
    internal static GroupTies Free(int size)
    {
        static RowTies None() => RowTies.Merged(Array.Empty<RowTies>());
        return new GroupTies(
            None(), Enumerable.Range(0, size).Select(_ => None()).ToList(), new HashSet<string>());
    }

    /// <summary>The keys of this group: the one its blocks are cut by, and one for each member.</summary>
    /// <remarks>
    /// A blank is a value of the record, so a row where one member is blank repeats like any other.
    /// It is not a value to give away: <c>parent=</c>, <c>if=</c> or a <c>&lt;switch&gt;</c> left the
    /// cell empty on that row and no other, so a member trades only among the rows it fills.
    /// </remarks>
    /// <param name="filled">
    /// Whether each member has a value on a row; null for a member that has one on every row.
    /// </param>
    internal (RowAnswer? All, List<RowAnswer?> Each) Keys(
        RowReader reader, IReadOnlyList<Func<int, bool>?> filled)
    {
        List<RowAnswer[]> own = filled
            .Select(has => has is null
                ? Array.Empty<RowAnswer>()
                : new RowAnswer[] { (row, _) => has(row) ? "1" : "0" })
            .ToList();
        RowAnswer? whole = reader.KeyOf(this.All, own.SelectMany(answers => answers).ToList());
        // A member another one reads answers to all of it, the blanks of its fellows too.
        return (whole, this.Each
            .Select((tie, m) => ReferenceEquals(tie, this.All) ? whole : reader.KeyOf(tie, own[m]))
            .ToList());
    }
}

/// <summary>Which rows may trade with which, for the columns of one group or one record.</summary>
/// <remarks>
/// <para>
/// <see cref="Uniq.Arrange"/> deals whole columns afresh, so it needs every value to be as good on
/// one row as on another. A value that answers to something on its row (<see cref="BoundColumns"/>)
/// is not: rows may trade it only when they give the same answer. So the rows are cut into blocks
/// that agree on everything asked about, and each block is arranged on its own.
/// </para>
/// <para>
/// What still repeats — between two blocks, or in one too small to arrange — trades one column at a
/// time. A column asks less than the block does: only what it answers to itself. Beside a list that
/// is walked down the file every block is one value of the list, while a number drawn around
/// <c>M</c> may stand on any row of the same <c>M</c>, and a column nothing binds on any row at all.
/// The blocks a column may cross are its CLASS.
/// </para>
/// <para>
/// Both kinds of <c>uniq</c> come here: a config-level <c>&lt;uniq&gt;</c> group and
/// <c>uniq="true"</c> on a record of several fields.
/// </para>
/// </remarks>
/// <param name="Blocks">
/// Positions of the rows that agree on everything asked about, in order of first appearance.
/// </param>
/// <param name="Classes">
/// For each column, the class of each block: a value may go to any block of the same class.
/// </param>
internal sealed record UniqBlocks(
    IReadOnlyList<IReadOnlyList<int>> Blocks, IReadOnlyList<IReadOnlyList<int>> Classes)
{
    /// <summary>The most values × blocks a column is spread over; past it a value hardly repeats.</summary>
    private const long DealLimit = 4_000_000;

    /// <summary>
    /// Whether each column of a record belongs to its row, and is not drawn again either. Null for a
    /// group, whose members say it themselves (<see cref="GroupMembers"/>).
    /// </summary>
    internal IReadOnlyList<bool>? Kept { get; init; }

    /// <summary>The columns with their values moved.</summary>
    /// <param name="Columns">Every record in them is different when <c>Distinct</c> says so.</param>
    /// <param name="Distinct">
    /// How many different records there are, or — short of all — how many the values allow.
    /// </param>
    internal sealed record Arrangement(List<List<string>> Columns, int Distinct);

    /// <summary>
    /// Cut <paramref name="rows"/> by the key they all have to agree on, and say how far each column
    /// may go.
    /// </summary>
    /// <param name="each">
    /// One key for a column, a part of the whole one; a column without a key goes anywhere.
    /// </param>
    internal static UniqBlocks Cut(
        IReadOnlyList<int> rows, RowAnswer? key, IReadOnlyList<RowAnswer?> each)
    {
        var byKey = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var blocks = new List<List<int>>();
        for (int k = 0; k < rows.Count; k++)
        {
            string name = key?.Invoke(rows[k], k) ?? string.Empty;
            if (!byKey.TryGetValue(name, out List<int>? block))
            {
                block = new List<int>();
                byKey[name] = block;
                blocks.Add(block);
            }

            block.Add(k);
        }

        List<List<int>> classes = each
            .Select(ofColumn =>
            {
                var ids = new Dictionary<string, int>(StringComparer.Ordinal);
                return blocks.ConvertAll(block =>
                {
                    string name = ofColumn?.Invoke(rows[block[0]], block[0]) ?? string.Empty;
                    if (!ids.TryGetValue(name, out int id))
                    {
                        id = ids.Count;
                        ids[name] = id;
                    }

                    return id;
                });
            })
            .ToList();
        return new UniqBlocks(blocks, classes);
    }

    /// <summary>
    /// The blocks of a record with <c>uniq="true"</c>: by what its own fields answer to above it.
    /// </summary>
    internal static UniqBlocks OfRecord(
        IReadOnlyList<Field> fields, IReadOnlyList<int> rows, RowReader reader,
        IReadOnlyDictionary<string, List<string>> produced)
    {
        List<RowTies> ties = fields
            .Select(field => BoundColumns.OfGen(field.Gen, reader.IsColumn, _ => false))
            .ToList();
        // The record is not among the columns yet, so a field that belongs to its row is asked here.
        List<RowAnswer[]> own = fields
            .Select((field, c) =>
            {
                List<string> drawn = produced[field.Name];
                return ties[c].Own
                    ? new RowAnswer[] { (_, k) => k < drawn.Count ? drawn[k] : string.Empty }
                    : Array.Empty<RowAnswer>();
            })
            .ToList();
        UniqBlocks cut = Cut(
            rows,
            reader.KeyOf(RowTies.Merged(ties), own.SelectMany(answers => answers).ToList()),
            ties.Select((tie, c) => reader.KeyOf(tie, own[c])).ToList());
        return cut with { Kept = ties.ConvertAll(tie => tie.Own) };
    }

    /// <summary>
    /// Rearrange <paramref name="columns"/> so that no record repeats, and none is
    /// <paramref name="taken"/>, each value staying where its class lets it.
    /// </summary>
    /// <remarks>
    /// From a fair deal first. A fair share can be more than a block has a use for — beside one value
    /// of a walked list it is one of a kind — so a deal that does not come out is followed by the
    /// values where they were drawn.
    /// </remarks>
    internal Arrangement Arrange(
        IReadOnlyList<IReadOnlyList<string>> columns, ExactUniq.IMembership? taken = null)
    {
        int size = columns.Count == 0 ? 0 : columns[0].Count;
        List<List<string>?[]> dealt =
            columns.Select((column, c) => this.DealByClass(column, this.Classes[c])).ToList();
        Arrangement fair = this.ArrangeFrom(columns, dealt, taken);
        if (fair.Distinct == size || !dealt.Any(parts => parts.Any(part => part is not null)))
        {
            return fair;
        }

        Arrangement drawn = this.ArrangeFrom(columns, null, taken);
        return drawn.Distinct > fair.Distinct ? drawn : fair;
    }

    /// <summary>
    /// <see cref="Arrange"/> from one start: <paramref name="dealt"/> holds the values of a column
    /// for a block, if any.
    /// </summary>
    private Arrangement ArrangeFrom(
        IReadOnlyList<IReadOnlyList<string>> columns, IReadOnlyList<List<string>?[]>? dealt,
        ExactUniq.IMembership? taken)
    {
        int size = columns.Count == 0 ? 0 : columns[0].Count;
        List<List<IReadOnlyList<string>>> inBlock = this.Blocks
            .Select((block, b) => columns
                .Select((column, c) => (IReadOnlyList<string>)(
                    dealt?[c][b] ?? block.Select(k => column[k]).ToList()))
                .ToList())
            .ToList();

        // Every block is measured before any of them is refused, because the number the refusal
        // carries has to describe the run the user asked for: a shape that renders 23 rows was
        // refused at 24 saying "at most 11", which is what one of its two blocks holds.
        int reach = inBlock.Sum(cells => Uniq.UpperBound(CountsOf(cells)));
        List<bool> crosses =
            this.Classes.Select(ofBlock => ofBlock.Distinct().Count() < this.Blocks.Count).ToList();
        if (reach < size && (!crosses.Contains(true) || Uniq.UpperBound(CountsOf(columns)) < size))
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

        // The columns that may leave their block first: they have the most rows to choose from.
        List<int> order =
            Enumerable.Range(0, crosses.Count).OrderBy(c => crosses[c] ? 0 : 1).ToList();
        int distinct = this.TradeRepeats(records, order, taken);
        return new Arrangement(
            columns.Select((_, c) => records.Select(record => record[c]).ToList()).ToList(),
            distinct < size ? Math.Max(distinct, reach < size ? reach : 0) : distinct);
    }

    private static List<IReadOnlyList<int>> CountsOf(IEnumerable<IReadOnlyList<string>> columns) =>
        columns.Select(column => (IReadOnlyList<int>)Uniq.ValueCounts(column)).ToList();

    /// <summary>
    /// The values of one column for each block, spread fairly over the blocks of each class; null
    /// where a block keeps what was drawn on it.
    /// </summary>
    /// <remarks>
    /// One block means nothing was cut, and spreading anyway is NOT a no-op: it regroups the column by
    /// value, a different order for the arrangement to work from. Many small blocks are left as drawn
    /// too: a block of three rows has no share of two hundred values to be fair about.
    /// </remarks>
    private List<string>?[] DealByClass(IReadOnlyList<string> column, IReadOnlyList<int> classOf)
    {
        var dealt = new List<string>?[this.Blocks.Count];
        foreach (IGrouping<int, int> held in
            Enumerable.Range(0, classOf.Count).GroupBy(b => classOf[b]))
        {
            List<int> members = held.ToList();
            List<int> rows = members.SelectMany(b => this.Blocks[b]).OrderBy(k => k).ToList();
            if (members.Count < 2 || members.Count * 8L > Math.Max(rows.Count, 64))
            {
                continue;
            }

            List<string> values = rows.ConvertAll(k => column[k]);
            if ((long)Uniq.ValueCounts(values).Count * members.Count > DealLimit)
            {
                continue;
            }

            List<List<string>> parts = Deal(values, members.ConvertAll(b => this.Blocks[b].Count));
            for (int at = 0; at < members.Count; at++)
            {
                dealt[members[at]] = parts[at];
            }
        }

        return dealt;
    }

    /// <summary>A record as one text, which no two different records share.</summary>
    /// <remarks>
    /// SOH joins the cells, as in the keys of <see cref="ExactUniq"/>, and a value cannot contain it.
    /// </remarks>
    internal static string KeyOf(string[] record) => string.Join(ExactUniq.Join, record);

    private static string[] With(string[] record, int c, string value)
    {
        var changed = (string[])record.Clone();
        changed[c] = value;
        return changed;
    }

    /// <summary>The rows of one class of one column, and where the last search among them stopped.</summary>
    private sealed class Mates
    {
        internal List<int> Rows { get; } = new();

        internal int Next { get; set; }
    }

    /// <summary>
    /// Give each repeated or taken record a value from another row of the column's class, and that
    /// row its own — only when both records come out new. Says how many different records that are
    /// not taken there are in the end.
    /// </summary>
    /// <param name="order">The columns, the first to be tried first.</param>
    /// <param name="taken">Records that stand outside these rows, asked by key; none may repeat.</param>
    /// <remarks>
    /// The number of rows looked at is bounded: past it the values are spent, and the search would
    /// only confirm it.
    /// </remarks>
    private int TradeRepeats(
        string[][] records, IReadOnlyList<int> order, ExactUniq.IMembership? taken)
    {
        bool IsTaken(string key) => taken is not null && taken.Has(key);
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

        int Free() => taken is null ? held.Count : held.Keys.Count(key => !taken.Has(key));
        int size = records.Length;
        if (Free() == size)
        {
            return size;
        }

        var blockAt = new int[size];
        for (int b = 0; b < this.Blocks.Count; b++)
        {
            foreach (int k in this.Blocks[b])
            {
                blockAt[k] = b;
            }
        }

        List<Dictionary<int, Mates>> mates = this.Classes
            .Select(ofBlock =>
            {
                var byClass = new Dictionary<int, Mates>();
                for (int k = 0; k < size; k++)
                {
                    int id = ofBlock[blockAt[k]];
                    if (!byClass.TryGetValue(id, out Mates? among))
                    {
                        among = new Mates();
                        byClass[id] = among;
                    }

                    among.Rows.Add(k);
                }

                return byClass;
            })
            .ToList();

        long tries = (64L * size) + 100_000;
        bool Trade(int i, int c)
        {
            Mates among = mates[c][this.Classes[c][blockAt[i]]];
            string[] mine = records[i];
            for (int step = 0; step < among.Rows.Count && tries > 0; step++)
            {
                int at = (int)(((long)among.Next + step) % among.Rows.Count);
                int j = among.Rows[at];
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

                if (IsTaken(oneKey) || IsTaken(otherKey))
                {
                    continue;
                }

                Count(KeyOf(mine), -1);
                Count(KeyOf(theirs), -1);
                Count(oneKey, 1);
                Count(otherKey, 1);
                records[i] = one;
                records[j] = other;
                among.Next = (at + 1) % among.Rows.Count;
                return true;
            }

            return false;
        }

        for (int i = 0; i < size; i++)
        {
            string key = KeyOf(records[i]);
            if (held.GetValueOrDefault(key) < 2 && !IsTaken(key))
            {
                continue;
            }

            foreach (int c in order)
            {
                if (Trade(i, c))
                {
                    break;
                }
            }
        }

        return Free();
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
        // Walked again while anything is left: a claim takes one unit at a time, and with many blocks
        // a value can be owed several and find every block but one full. What was left over used to
        // be dropped, and the rows it belonged to came out empty.
        while (leftover.Any(units => units > 0))
        {
            foreach ((double _, int v, int b) in claims)
            {
                if (leftover[v] > 0 && room[b] > 0)
                {
                    floors[v][b]++;
                    leftover[v]--;
                    room[b]--;
                }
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
