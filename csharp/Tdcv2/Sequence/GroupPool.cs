using System.Globalization;
using Tdcv2.Date;
using Tdcv2.Engine;
using Tdcv2.Model;
using Tdcv2.Prng;

namespace Tdcv2.Sequence;

/// <summary>
/// Group pools — <c>&lt;pool per="Day"&gt;</c> and <c>&lt;pool renew="…"&gt;</c> — one table
/// shared by a GROUP of rows.
/// </summary>
/// <remarks>
/// <para>
/// A per-row pool builds a table for every row. A group pool builds one for every group of rows
/// and hands the same table to each row in the group: the doctors on duty on a given day, the
/// stock on the shelf until the next delivery. Everything a row does with a per-row pool —
/// <c>each</c>, <c>G.field</c> as a list, <c>G._length</c> — goes through
/// <see cref="RowPoolAccess.TableAt"/>, so a group pool is that access with a different answer to
/// "which table": the table of the row's group.
/// </para>
/// <code>
/// per="Day"     the row's Day. Rows with the same Day share a table wherever they are in the
///               run, so the table is keyed by the value itself: &lt;seed&gt;#pool:&lt;Name&gt;#=&lt;value&gt;.
///               A blank Day is no group: the row reads nothing from the pool.
/// renew="cond"  the last row at or above this one where cond holds; row 1 always starts a
///               group. Keyed by that row: &lt;seed&gt;#pool:&lt;Name&gt;#&lt;row&gt;, counted from 1 — the
///               seed a per-row pool would use for the group's first row.
/// </code>
/// <para>
/// No pass over the run comes first. The group of row r under <c>renew=</c> is found by walking
/// back from r to the row that started it. Walking forward, which every engine does, that is one
/// evaluation of the condition per row, because the previous row's answer is kept. A
/// <c>--jobs</c> worker starting in the middle of a group walks back once to find where the group
/// began. The groups are the same as a pass that stored every boundary would find, without the
/// pass and without the list.
/// </para>
/// </remarks>
internal static class GroupPool
{
    /// <summary>The seed a group's table is drawn from. Part of the cross-language contract.</summary>
    public static string Seed(string seed, string name, GroupKey key) =>
        key.Value is not null
            ? $"{seed}#pool:{name}#={key.Value}"
            : RowPool.Seed(seed, name, key.Row);

    /// <summary>
    /// How many members the group gets — the per-row rule, read on the group's first row.
    /// </summary>
    /// <remarks>
    /// A range draws once per table, from the table's own seed, so every Monday has the same
    /// number of slots. A column count is refused with <c>per=</c> (TDC318), so it is only ever
    /// read on a <c>renew=</c> group's first row, through <paramref name="firstRowCell"/>.
    /// </remarks>
    public static int Size(
        RowPoolSpec spec, GroupKey key, string tableSeed, Func<string, string?> firstRowCell)
    {
        switch (spec.Count)
        {
            case RowPoolCount.Fixed fixedCount:
                return fixedCount.N;
            case RowPoolCount.Range range:
                return range.Lo + Seekable.NextInt(tableSeed, "pool-size", 0, range.Hi - range.Lo + 1);
            case RowPoolCount.Column column:
            {
                int row = key.Value is null ? key.Row : 0;
                string text = (firstRowCell(column.Name) ?? "").Trimmed();
                if (text.Length == 0)
                {
                    return 0;
                }

                if (text.All(c => c >= '0' && c <= '9')
                    && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long n)
                    && n <= RowPoolCount.MaxMembers)
                {
                    return (int)n;
                }

                throw new RowPoolException(
                    $"pool \"{spec.Name}\" on row {row + 1}: \"{text}\" in column \"{column.Name}\" "
                    + $"is not a whole number from 0 to {RowPoolCount.MaxMembers}.");
            }

            default:
                return 0;
        }
    }
}

/// <summary>Which group a row is in: the key's value (<c>per=</c>), or the row its group started on, from 0 (<c>renew=</c>).</summary>
/// <remarks>
/// <paramref name="Date"/> is the one a member measures from under <c>per=</c>, when one does: two
/// branches of the key may print one text for two dates (<c>DD/MM/YYYY</c> and <c>MM/DD/YYYY</c>),
/// and each row measures from its own.
/// </remarks>
internal readonly record struct GroupKey(string? Value, int Row, long? Date);

/// <summary>
/// Row by row access to a group pool, shared by the engines: which group a row is in, that
/// group's table, and whether the row starts it.
/// </summary>
/// <remarks>
/// The engines differ only in how they read a cell, answer a condition and build a table, so
/// those come in as functions. The last group's table is kept, so the rows of one group build it
/// once; under <c>renew=</c> the last row's group start is kept too, so a forward walk asks the
/// condition once per row. Each is one record swapped whole, so a reader on another thread sees a
/// row beside that row's answer or misses.
/// </remarks>
internal sealed class GroupTables
{
    private readonly RowPoolSpec _spec;
    private readonly GroupLifetime _lifetime;
    private readonly string _seed;
    private readonly Func<string, int, string?> _cell;
    private readonly Func<int, bool> _holds;
    private readonly Func<int, long?>? _keyDate;
    private readonly Func<GroupKey, int, int, string, PoolTable> _build;
    private readonly PoolTable _empty;
    private Walked? _walked;
    private Cached? _cached;
    private Dated? _dated;

    /// <param name="spec">The pool.</param>
    /// <param name="lifetime">How long one table lasts.</param>
    /// <param name="seed">The run's seed.</param>
    /// <param name="cell">A column's value on a row: <c>(column, row)</c>.</param>
    /// <param name="holds">The <c>renew=</c> condition on a row; never asked for row 0.</param>
    /// <param name="keyDate">
    /// The date behind the <c>per=</c> column's cell on a row, or null when no member measures from it.
    /// </param>
    /// <param name="build">
    /// The table of <c>size</c> members drawn from <c>tableSeed</c>, its members reading the row
    /// <c>readRow</c>: <c>(key, readRow, size, tableSeed)</c>.
    /// </param>
    /// <param name="empty">The table of a row with no group.</param>
    public GroupTables(
        RowPoolSpec spec,
        GroupLifetime lifetime,
        string seed,
        Func<string, int, string?> cell,
        Func<int, bool> holds,
        Func<int, long?>? keyDate,
        Func<GroupKey, int, int, string, PoolTable> build,
        PoolTable empty)
    {
        _spec = spec;
        _lifetime = lifetime;
        _seed = seed;
        _cell = cell;
        _holds = holds;
        _keyDate = keyDate;
        _build = build;
        _empty = empty;
    }

    /// <summary>The row's group table; an empty one for a row with no group.</summary>
    public PoolTable TableAt(int row)
    {
        GroupKey? found = this.KeyAt(row);
        if (found is not GroupKey key)
        {
            return _empty;
        }

        Cached? seen = Volatile.Read(ref _cached);
        if (seen is not null && seen.Key == key)
        {
            return seen.Table;
        }

        string tableSeed = GroupPool.Seed(_seed, _spec.Name, key);
        // The row the members read: the group's first row under renew=, any row of the day under
        // per= (they all hold the same day).
        int readRow = key.Value is null ? key.Row : row;
        int size = GroupPool.Size(_spec, key, tableSeed, column => _cell(column, readRow));
        PoolTable table = _build(key, readRow, size, tableSeed);
        Volatile.Write(ref _cached, new Cached(key, table));
        return table;
    }

    /// <summary>True on a row whose group differs from the row before it's, and on row 1 with a group.</summary>
    /// <remarks>
    /// Under renew= asked of the row itself, not by comparing two keys: that would walk back to
    /// the previous row's group start and spoil the forward walk the key keeps.
    /// </remarks>
    public bool RenewedAt(int row)
    {
        if (_lifetime is GroupLifetime.Renew)
        {
            return row == 0 || _holds(row);
        }

        GroupKey? before = row == 0 ? null : this.KeyAt(row - 1);
        GroupKey? key = this.KeyAt(row);
        return key is not null && key != before;
    }

    /// <summary>The row's group, or <c>null</c> for a blank key cell under <c>per=</c>.</summary>
    private GroupKey? KeyAt(int row)
    {
        if (_lifetime is GroupLifetime.Renew)
        {
            return new GroupKey(null, this.StartOf(row), null);
        }

        string? value = _cell(((GroupLifetime.Per)_lifetime).Column, row);
        return string.IsNullOrEmpty(value) ? null : new GroupKey(value, 0, this.PrintedDate(row, value));
    }

    /// <summary>
    /// The date a member measures from: the one the row's Day prints, and nothing it does not.
    /// </summary>
    /// <remarks>
    /// The rows of a day share a table because they print the same Day, and each may have drawn a
    /// time of its own that the cell does not show.
    /// </remarks>
    private long? PrintedDate(int row, string text)
    {
        if (_keyDate is null)
        {
            return null;
        }

        Dated? seen = Volatile.Read(ref _dated);
        if (seen is not null && seen.Row == row)
        {
            return seen.Date;
        }

        long? drawn = _keyDate(row);
        long? date = drawn is null or Instants.NoDate ? drawn : KeptDate.AsPrinted(drawn.Value);
        if (date is null && drawn is not null)
        {
            string column = ((GroupLifetime.Per)_lifetime).Column;
            throw new RowPoolException(
                $"pool \"{_spec.Name}\" on row {row + 1}: \"{text}\" in column \"{column}\" does not "
                + $"print a whole date, and every row that prints the same {column} shares this table. "
                + "Print the year in four digits, the month and the day: format=\"YYYY-MM-DD\".");
        }

        Volatile.Write(ref _dated, new Dated(row, date));
        return date;
    }

    /// <summary>
    /// <c>renew=</c>: the row the group of <paramref name="row"/> started on — the last row at or
    /// above it where the condition holds, row 0 always being one.
    /// </summary>
    private int StartOf(int row)
    {
        Walked? walked = Volatile.Read(ref _walked);
        if (walked is not null && walked.Row == row)
        {
            return walked.Start;
        }

        int start;
        if (walked is not null && row == walked.Row + 1)
        {
            start = this.Holds(row) ? row : walked.Start;
        }
        else
        {
            // A first row, or a worker's first row in the middle of a group: walk back to where
            // the group began.
            start = row;
            while (!this.Holds(start))
            {
                start--;
            }
        }

        Volatile.Write(ref _walked, new Walked(row, start));
        return start;
    }

    private bool Holds(int row) => row == 0 || _holds(row);

    /// <summary>The last row whose group start was found, and that start.</summary>
    private sealed record Walked(int Row, int Start);

    /// <summary>The last row's date under <c>per=</c>, which every field of the row asks about.</summary>
    private sealed record Dated(int Row, long? Date);

    /// <summary>The last group's table, kept whole.</summary>
    private sealed record Cached(GroupKey Key, PoolTable Table);
}
