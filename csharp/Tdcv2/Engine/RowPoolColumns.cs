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

    /// <summary>Row <paramref name="row"/>'s elements of <paramref name="name"/>, or <c>null</c> when it is not a list.</summary>
    public IReadOnlyList<string>? ListAt(string name, int row) =>
        _lists.TryGetValue(name, out Func<int, IReadOnlyList<string>>? items) ? items(row) : null;

    /// <summary><paramref name="name"/> holds its elements exactly as <paramref name="items"/> gives them.</summary>
    public void ListOf(string name, Func<int, IReadOnlyList<string>> items) => _lists[name] = items;

    /// <summary>
    /// <paramref name="name"/> is a <c>repeat=</c> column: its elements are its cell split on its
    /// separator.
    /// </summary>
    /// <remarks>
    /// A repeating column can only split its own text — an element holding its separator is two
    /// elements here, as it always was in a printed list. An empty cell is no elements, not one
    /// blank one.
    /// </remarks>
    public void ListOf(string name, string separator) =>
        _lists[name] = row =>
        {
            string? cell = TryGetValue(name, out string[]? column) && row < column.Length
                ? column[row]
                : null;
            return string.IsNullOrEmpty(cell)
                ? Array.Empty<string>()
                : cell.Split(separator);
        };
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
    /// where the column keeps them, so a member measuring from the row's date measures from the value
    /// and not from whatever format the row printed it in. A uniq= that asks for more members than
    /// a referenced pool holds is refused with the pool and the row named.
    /// </remarks>
    internal static PoolTable Table(
        RowPoolSpec spec,
        int row,
        string seed,
        IReadOnlyList<string> above,
        Func<string, string?> cell,
        Func<string, Func<int, long?>?> instantsOf,
        MemoryEngine.Ctx ctx,
        IReadOnlyDictionary<string, PoolTable> pools)
    {
        int size = RowPool.Size(spec, seed, row, cell);
        if (size < 1)
        {
            return Empty(spec.Name);
        }

        var outer = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var outerInstants = new Dictionary<string, long?[]>(StringComparer.Ordinal);
        foreach (string name in above)
        {
            string value = cell(name)!;
            var spread = new string[size];
            Array.Fill(spread, value);
            outer[name] = spread;
            if (instantsOf(name) is { } instantAt)
            {
                var moments = new long?[size];
                Array.Fill(moments, instantAt(row));
                outerInstants[name] = moments;
            }
        }

        try
        {
            return MemoryEngine.BuildPoolTable(
                spec.Body, size, RowPool.Seed(seed, spec.Name, row), ctx, pools, outer, outerInstants);
        }
        catch (PoolUniqException e)
        {
            throw new RowPoolException($"pool \"{spec.Name}\" on row {row + 1}: {e.Message}");
        }
    }

    /// <summary>Build every row's table and publish what the rows below read it by.</summary>
    internal static void Build(
        RowPoolSpec spec,
        RunColumns columns,
        int count,
        MemoryEngine.Ctx ctx,
        IReadOnlyDictionary<string, PoolTable> pools,
        IReadOnlyDictionary<string, long?[]> instants)
    {
        string seed = ctx.Config.Seed;
        // Only the columns already built: a column below can read the pool and the pool can never
        // read it back. Builtins stay out — a member has its own, and `_count` inside the pool is
        // the member's place.
        List<string> above = columns.Keys.Where(name => !name.StartsWith('_')).ToList();
        var tables = new PoolTable[count];
        for (int row = 0; row < count; row++)
        {
            int at = row;
            tables[row] = Table(
                spec,
                row,
                seed,
                above,
                name => columns.TryGetValue(name, out string[]? column) && at < column.Length
                    ? column[at]
                    : null,
                name => DateOffset.ReaderOf(instants.GetValueOrDefault(name)),
                ctx,
                pools);
        }

        PoolTable TableAt(int row) => row >= 0 && row < tables.Length ? tables[row] : Empty(spec.Name);
        List<string> fields = RowPool.Fields(spec, pools);
        columns.RowPools[spec.Name] = new RowPoolAccess(
            TableAt, RowPool.MaxMembers(spec, ctx.Config.Sequences), fields);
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

    /// <summary>One field's value on every member of the table, in member order.</summary>
    internal static IReadOnlyList<string> Elements(PoolTable table, string field) =>
        table.Columns.TryGetValue(field, out IReadOnlyList<string>? column)
            ? column
            : Array.Empty<string>();
}
