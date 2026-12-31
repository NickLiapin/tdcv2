using System.Globalization;
using Tdcv2.Generators;
using Tdcv2.Model;
using Tdcv2.Sequence;

namespace Tdcv2.Engine;

/// <summary>
/// The in-memory engine's columns, with what only some of them know kept beside the text.
/// </summary>
/// <remarks>
/// <para>
/// A cell is text, because that is what a line prints. Two things a cell cannot say are kept here
/// instead of being re-parsed out of it: a list's ELEMENTS — the list functions of an expression
/// (<c>sum</c>, <c>count</c>, <c>at</c>) want those, and a per-row pool's member holding a comma
/// is one element whatever its printed text looks like — and the TABLE each row built for a
/// per-row pool, which an <c>each</c> over the pool walks.
/// </para>
/// <para>
/// A subclass of the dictionary every builder already passes around, so a scope that has the
/// columns can ask for the lists without a new parameter on every signature between them.
/// </para>
/// </remarks>
internal sealed class RunColumns : Dictionary<string, string[]>
{
    private readonly Dictionary<string, Func<int, IReadOnlyList<string>>> _lists =
        new(StringComparer.Ordinal);

    public RunColumns()
        : base(StringComparer.Ordinal)
    {
    }

    /// <summary>Every per-row pool of the run, by name.</summary>
    public Dictionary<string, RowPoolAccess> RowPools { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// What the parts of a cell were dealt, by row, for the columns that must keep it
    /// (<see cref="DealtParts"/>): each has its place here before it is built.
    /// </summary>
    public Dictionary<string, IReadOnlyList<DealtPart>?[]> Dealt { get; } =
        new(StringComparer.Ordinal);

    /// <summary>Row <paramref name="row"/>'s elements of <paramref name="name"/>, or <c>null</c> when it is not a list.</summary>
    public IReadOnlyList<string>? ListAt(string name, int row) =>
        _lists.TryGetValue(name, out Func<int, IReadOnlyList<string>>? items) ? items(row) : null;

    /// <summary><paramref name="name"/> holds its elements exactly as <paramref name="items"/> gives them.</summary>
    public void ListOf(string name, Func<int, IReadOnlyList<string>> items) => _lists[name] = items;

    /// <summary>
    /// <paramref name="name"/>, already published, can hold a list: a row's elements are its cell
    /// cut at the separator that row has (<see cref="ListItems"/>).
    /// </summary>
    /// <remarks>
    /// The column as it stands now is what is cut. A group that later replaces the column publishes
    /// its elements again.
    /// </remarks>
    public void ListOf(string name, Func<int, string?> separatorAt)
    {
        string[] column = this[name];
        _lists[name] = row =>
            ListItems.OfCell(row < column.Length ? column[row] : null, separatorAt(row));
    }

    /// <summary>
    /// The same for a column <paramref name="gen"/> alone made: a list on every row when the
    /// generator repeats, and nothing to publish when it does not.
    /// </summary>
    public void ListOf(string name, Gen? gen)
    {
        if (ListItems.SeparatorOf(gen) is { } separator)
        {
            ListOf(name, _ => separator);
        }
    }

    /// <summary>
    /// What reads the elements of <paramref name="name"/>, or <c>null</c> when it can hold no list.
    /// </summary>
    public Func<int, IReadOnlyList<string>>? ListOf(string name) => _lists.GetValueOrDefault(name);
}

/// <summary>
/// The in-memory engine's per-row pool: every row's table built in row order, and the columns the
/// row reads it by.
/// </summary>
/// <remarks>
/// <c>Lines.&lt;field&gt;</c> is the members' values joined with a comma, holding its exact
/// elements beside the text; <c>Lines._length</c> is how many members the row has; and the pool's
/// own entry keeps each row's table for an <c>each</c>. The streaming engines build the same
/// tables lazily — see <see cref="StreamEngine"/> — from the same <see cref="Table"/>.
/// </remarks>
internal static class RowPoolColumns
{
    /// <summary>
    /// The dates a pool and its rows measure from in each other: <paramref name="Read"/> names the
    /// row's columns a member reads, <paramref name="Kept"/> the fields a row reads through a
    /// reference. Worked out once for the pool, not once for each table.
    /// </summary>
    internal sealed record Dates(IReadOnlySet<string> Read, IReadOnlySet<string> Kept)
    {
        internal static Dates Of(RowPoolSpec spec, Config config) => new(
            Instants.Measured(spec.Body.Sequences),
            Instants.MeasuredFields(spec.Name, config.Sequences, Instants.Measured(config.Sequences)));
    }

    /// <summary>An empty table: a row with no members, or one never built.</summary>
    internal static PoolTable Empty(string name) =>
        new(name, 0, Array.Empty<string>(),
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal));

    /// <summary>
    /// Row <paramref name="row"/>'s table of the per-row pool.
    /// </summary>
    /// <remarks>
    /// <paramref name="cell"/> reads the row's own columns — the ones declared above the pool —
    /// and <paramref name="above"/> names them; each becomes a column of the pool holding the
    /// row's one value on every member, with the instant <paramref name="instantsOf"/> reads for it
    /// where some member measures from the column, so that member measures from the value
    /// and not from whatever format the row printed it in, and with the elements
    /// <paramref name="itemsOf"/> reads for it where it holds a list, so a member that counts the
    /// row's list counts elements and not one piece of text. A uniq= that asks for more members than
    /// a referenced pool holds is refused with the pool and the row named.
    /// </remarks>
    internal static PoolTable Table(
        RowPoolSpec spec,
        int row,
        string seed,
        IReadOnlyList<string> above,
        Dates dates,
        Func<string, string?> cell,
        Func<string, Func<int, long?>?> instantsOf,
        Func<string, int, IReadOnlyList<string>?> itemsOf,
        MemoryEngine.Ctx ctx,
        IReadOnlyDictionary<string, PoolTable> pools)
    {
        int size = RowPool.Size(spec, seed, row, cell);
        return Members(
            spec, row, size, RowPool.Seed(seed, spec.Name, row), above, dates, cell, instantsOf, itemsOf,
            ctx, pools);
    }

    /// <summary>
    /// A table of <paramref name="size"/> members drawn from <paramref name="tableSeed"/>, its
    /// members reading row <paramref name="row"/>'s columns <paramref name="above"/>.
    /// </summary>
    /// <remarks>
    /// One row's table under <c>per="row"</c>, one group's under <c>per="Day"</c> or
    /// <c>renew=</c> — the same build, with a different seed and a different row to read.
    /// </remarks>
    internal static PoolTable Members(
        RowPoolSpec spec,
        int row,
        int size,
        string tableSeed,
        IReadOnlyList<string> above,
        Dates dates,
        Func<string, string?> cell,
        Func<string, Func<int, long?>?> instantsOf,
        Func<string, int, IReadOnlyList<string>?> itemsOf,
        MemoryEngine.Ctx ctx,
        IReadOnlyDictionary<string, PoolTable> pools)
    {
        if (size < 1)
        {
            return Empty(spec.Name);
        }

        var outer = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var outerInstants = new Dictionary<string, long?[]>(StringComparer.Ordinal);
        var outerLists =
            new Dictionary<string, Func<int, IReadOnlyList<string>>>(StringComparer.Ordinal);
        foreach (string name in above)
        {
            string value = cell(name)!;
            var spread = new string[size];
            Array.Fill(spread, value);
            outer[name] = spread;
            if (dates.Read.Contains(name) && instantsOf(name) is { } instantAt)
            {
                var moments = new long?[size];
                Array.Fill(moments, instantAt(row));
                outerInstants[name] = moments;
            }

            if (itemsOf(name, row) is { } items)
            {
                outerLists[name] = _ => items;
            }
        }

        try
        {
            return MemoryEngine.BuildPoolTable(
                spec.Body, size, tableSeed, ctx, pools, dates.Kept, outer, outerInstants,
                outerLists, RowPool.MaxMembers(spec, ctx.Config.Sequences));
        }
        catch (PoolUniqException e)
        {
            throw new RowPoolException($"pool \"{spec.Name}\" on row {row + 1}: {e.Message}");
        }
    }

    /// <summary>
    /// A group pool's tables (<c>per="Day"</c>, <c>renew=</c>), for either engine.
    /// </summary>
    /// <remarks>
    /// <paramref name="rowAbove"/> is every row column declared above the pool. A per-Day pool's
    /// members see the day and nothing else of the row: the rows of the group differ in every
    /// other column, and the table is the group's, not one row's. That includes what the day DREW
    /// (<see cref="DrawnValues"/>) and the time it does not print. A renew= group's members see every
    /// column above, as it stands on the group's first row.
    /// </remarks>
    internal static GroupTables Group(
        RowPoolSpec spec,
        GroupLifetime lifetime,
        string seed,
        IReadOnlyList<string> rowAbove,
        Dates dates,
        Func<string, int, string?> cell,
        Func<int, bool> holds,
        Func<string, Func<int, long?>?> instantsOf,
        Func<string, int, IReadOnlyList<string>?> itemsOf,
        MemoryEngine.Ctx ctx,
        IReadOnlyDictionary<string, PoolTable> pools)
    {
        IReadOnlyList<string> above = rowAbove;
        Func<int, long?>? keyDate = null;
        if (lifetime is GroupLifetime.Per per)
        {
            above = rowAbove.Where(name => name == per.Column).ToList();
            keyDate = dates.Read.Contains(per.Column) ? row => instantsOf(per.Column)?.Invoke(row) : null;
        }

        return new GroupTables(
            spec,
            lifetime,
            seed,
            cell,
            holds,
            keyDate,
            (key, readRow, size, tableSeed) => Members(
                spec, readRow, size, tableSeed, above, dates, name => cell(name, readRow),
                key.Value is null ? instantsOf : _ => _ => key.Date,
                itemsOf, ctx, pools),
            Empty(spec.Name));
    }

    /// <summary>Build every row's table and publish what the rows below read it by.</summary>
    /// <param name="holds">A group pool's <c>renew=</c> condition on a row; unused otherwise.</param>
    internal static void Build(
        RowPoolSpec spec,
        RunColumns columns,
        int count,
        MemoryEngine.Ctx ctx,
        IReadOnlyDictionary<string, PoolTable> pools,
        IReadOnlyDictionary<string, long?[]> instants,
        Func<int, bool> holds)
    {
        string seed = ctx.Config.Seed;
        // Only the columns already built: a column below can read the pool and the pool can never
        // read it back. Builtins stay out — a member has its own, and `_count` inside the pool is
        // the member's place.
        List<string> above = columns.Keys.Where(name => !name.StartsWith('_')).ToList();
        string? Cell(string name, int row) =>
            columns.TryGetValue(name, out string[]? column) && row < column.Length ? column[row] : null;
        Func<int, long?>? InstantsOf(string name) => DateOffset.ReaderOf(instants.GetValueOrDefault(name));
        Dates dates = Dates.Of(spec, ctx.Config);
        if (spec.Lifetime is { } lifetime)
        {
            GroupTables group = Group(
                spec, lifetime, seed, above, dates, Cell, holds, InstantsOf, columns.ListAt, ctx, pools);
            // Rows of one group share their table object, so this holds one table per group run.
            var grouped = new PoolTable[count];
            var renewed = new bool[count];
            for (int row = 0; row < count; row++)
            {
                grouped[row] = group.TableAt(row);
                renewed[row] = group.RenewedAt(row);
            }

            Publish(spec, columns, ctx, pools, dates, grouped, row => row >= 0 && row < count && renewed[row]);
            columns[$"{spec.Name}._renewed"] = renewed.Select(r => r ? "true" : "false").ToArray();
            return;
        }

        var tables = new PoolTable[count];
        for (int row = 0; row < count; row++)
        {
            int at = row;
            tables[row] = Table(
                spec,
                row,
                seed,
                above,
                dates,
                name => columns.TryGetValue(name, out string[]? column) && at < column.Length
                    ? column[at]
                    : null,
                InstantsOf,
                columns.ListAt,
                ctx,
                pools);
        }

        Publish(spec, columns, ctx, pools, dates, tables, null);
    }

    /// <summary>The pool's own entry, for an <c>each</c>, and the columns the row reads it by.</summary>
    private static void Publish(
        RowPoolSpec spec,
        RunColumns columns,
        MemoryEngine.Ctx ctx,
        IReadOnlyDictionary<string, PoolTable> pools,
        Dates dates,
        PoolTable[] tables,
        Func<int, bool>? renewedAt)
    {
        PoolTable TableAt(int row) => row >= 0 && row < tables.Length ? tables[row] : Empty(spec.Name);
        List<string> fields = RowPool.Fields(spec, pools);
        columns.RowPools[spec.Name] = new RowPoolAccess(
            TableAt, RowPool.MaxMembers(spec, ctx.Config.Sequences), fields, ListFields(spec, pools),
            dates.Kept, renewedAt);
        foreach (string field in fields)
        {
            string path = $"{spec.Name}.{field}";
            columns[path] = tables.Select(t => string.Join(",", Elements(t, field))).ToArray();
            columns.ListOf(path, row => Elements(TableAt(row), field));
        }

        columns[$"{spec.Name}._length"] = tables
            .Select(t => t.Count.ToString(CultureInfo.InvariantCulture))
            .ToArray();
    }

    /// <summary>
    /// The fields of the pool that can hold a list on ONE member, by the names
    /// <see cref="RowPool.Fields"/> gives them. Every field is a list over all of the members.
    /// </summary>
    internal static HashSet<string> ListFields(
        RowPoolSpec spec, IReadOnlyDictionary<string, PoolTable> pools)
    {
        var lists = new HashSet<string>(StringComparer.Ordinal);
        foreach (SequenceSpec member in spec.Body.Sequences)
        {
            if (member.Gen is { Type: "pool" } reference)
            {
                if (pools.TryGetValue((reference.Attr("value") ?? "").Trimmed(), out PoolTable? table))
                {
                    lists.UnionWith(table.Lists.Keys.Select(field => $"{member.Name}.{field}"));
                }

                continue;
            }

            if (ListItems.SpecHoldsList(member))
            {
                lists.Add(member.Name);
            }

            lists.UnionWith(ListItems.FieldGens(member)
                .Where(field => ListItems.SeparatorOf(field.Gen) is not null)
                .Select(field => $"{member.Name}.{field.Name}"));
        }

        return lists;
    }

    /// <summary>One field's value on every member of the table, in member order.</summary>
    internal static IReadOnlyList<string> Elements(PoolTable table, string field) =>
        table.Columns.TryGetValue(field, out IReadOnlyList<string>? column)
            ? column
            : Array.Empty<string>();
}
