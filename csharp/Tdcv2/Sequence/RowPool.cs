using System.Globalization;
using Tdcv2.Format;
using Tdcv2.Model;
using Tdcv2.Prng;

namespace Tdcv2.Sequence;

/// <summary>
/// <c>&lt;pool per="row"&gt;</c> — a pool built again for every row, with that row's own number of
/// members.
/// </summary>
/// <remarks>
/// <para>
/// An order and its lines, a patient and their visits, a customer and their addresses: a record
/// that owns a list of records, each with several fields. A run-wide pool already builds such a
/// record — a member reads another pool, computes a formula, walks a date — but builds ONE table
/// for the whole run. This builds one per row, from the same body, by the same machinery, so
/// nothing a member may hold has to be learned twice.
/// </para>
/// <para>
/// Row r's table is drawn from <c>&lt;seed&gt;#pool:&lt;Name&gt;#&lt;r+1&gt;</c> and nothing
/// else: no state is carried from the row before. That is what keeps a row seekable — row
/// 900,000,000 builds its lines without the rows before it — and so what lets the streaming
/// engines and <c>--jobs</c> produce the bytes the in-memory engine does.
/// </para>
/// </remarks>
public static class RowPool
{
    private static readonly System.Text.RegularExpressions.Regex NumberRange =
        Whitespace.Pattern(@"^\s*[0-9]+\s*\.\.\s*([0-9]+)\s*$");

    /// <summary>The seed row <paramref name="row"/> (counted from 0) draws its table from. Part of the cross-language contract.</summary>
    public static string Seed(string seed, string name, int row) =>
        $"{seed}#pool:{name}#{(row + 1).ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// How many members row <paramref name="row"/> gets.
    /// </summary>
    /// <remarks>
    /// A range draws from the pool's own stream, keyed by the row, so the size of row 7 does not
    /// depend on how many rows were sized before it. A column is read as it stands on that row: a
    /// blank cell — <c>missing=</c>, a parent that skipped the row — is no members, and anything
    /// that is not a whole number from 0 to the limit is refused with the row named, because
    /// guessing a size would print a list nobody asked for.
    /// </remarks>
    public static int Size(RowPoolSpec spec, string seed, int row, Func<string, string?> cell)
    {
        switch (spec.Count)
        {
            case RowPoolCount.Fixed fixedCount:
                return fixedCount.N;
            case RowPoolCount.Range range:
                return range.Lo + Seekable.NextInt(
                    Pool.PoolSeed(seed, spec.Name), "pool-size", row, range.Hi - range.Lo + 1);
            case RowPoolCount.Column column:
            {
                string text = (cell(column.Name) ?? "").Trimmed();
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

    /// <summary>
    /// The fields a per-row pool publishes, in declaration order, worked out from its body rather
    /// than from a built table — a row with no members has no table to ask.
    /// </summary>
    /// <remarks>
    /// The same rule the validator declares them by: a member's own name, a compound member's
    /// <c>name.field</c>s, and for a member drawn from a run-wide pool that pool's fields under its
    /// name.
    /// </remarks>
    public static List<string> Fields(RowPoolSpec spec, IReadOnlyDictionary<string, PoolTable> pools)
    {
        var fields = new List<string>();
        foreach (SequenceSpec member in spec.Body.Sequences)
        {
            if (member.Gen is { Type: "pool" } reference)
            {
                string target = (reference.Attr("value") ?? "").Trimmed();
                if (pools.TryGetValue(target, out PoolTable? table))
                {
                    fields.AddRange(table.Fields.Select(f => $"{member.Name}.{f}"));
                }

                continue;
            }

            fields.Add(member.Name);
            IEnumerable<Field> named = (member.Fields ?? Array.Empty<Field>())
                .Concat((member.Items ?? Array.Empty<Item>())
                    .Where(i => i.Field is not null)
                    .Select(i => i.Field!));
            foreach (Field field in named)
            {
                fields.Add($"{member.Name}.{field.Name}");
            }
        }

        return fields;
    }

    /// <summary>
    /// The most members a row can get: the fixed count, the top of the range, or — sized by a
    /// column — the top of that column's number range when its generator says one, and the limit
    /// otherwise.
    /// </summary>
    /// <remarks>
    /// It spaces out <c>_item_id</c> and says how many rows a <c>&lt;distinct&gt;</c> of the pool is
    /// dealt over at once, so an overestimate costs gaps in the keys and more work a row.
    /// </remarks>
    public static int MaxMembers(RowPoolSpec spec, IReadOnlyList<SequenceSpec> sequences)
    {
        switch (spec.Count)
        {
            case RowPoolCount.Fixed fixedCount:
                return fixedCount.N;
            case RowPoolCount.Range range:
                return range.Hi;
            case RowPoolCount.Column column:
            {
                Gen? sizer = sequences.FirstOrDefault(s => s.Name == column.Name)?.Gen;
                string value = sizer?.Type == "number" ? sizer.Attr("value") ?? "" : "";
                System.Text.RegularExpressions.Match top = NumberRange.Match(value);
                if (!top.Success)
                {
                    return RowPoolCount.MaxMembers;
                }

                return long.TryParse(
                    top.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long hi)
                    ? (int)Math.Min(hi, RowPoolCount.MaxMembers)
                    : RowPoolCount.MaxMembers;
            }

            default:
                return 0;
        }
    }

}

/// <summary>What a row reads its per-row pool through: the table one row built, and the room keys leave for it.</summary>
public sealed class RowPoolAccess
{
    private readonly Func<int, PoolTable> _tableAt;
    private readonly Func<int, bool>? _renewedAt;

    /// <param name="renewedAt">
    /// Set for a pool shared by a group of rows (<see cref="GroupPool"/>): whether a row starts a
    /// new group. <c>null</c> for a table per row.
    /// </param>
    public RowPoolAccess(
        Func<int, PoolTable> tableAt,
        int maxMembers,
        IReadOnlyList<string> fields,
        IReadOnlySet<string> listFields,
        IReadOnlySet<string> measured,
        Func<int, bool>? renewedAt = null)
    {
        _tableAt = tableAt;
        _renewedAt = renewedAt;
        MaxMembers = maxMembers;
        Fields = fields;
        ListFields = listFields;
        Measured = measured;
    }

    /// <summary>
    /// A pool shared by a group of rows. Such a pool has one table for every row of the group, so
    /// a <c>&lt;gen type="pool"&gt;</c> may draw one member from it; a per-row pool's table is the
    /// row's own list, with no single member to take.
    /// </summary>
    public bool IsGroup => _renewedAt is not null;

    /// <summary>True on a row whose group differs from the row before it's, and on row 1 with a group.</summary>
    public bool RenewedAt(int row) => _renewedAt is not null && _renewedAt(row);

    /// <summary>The most members any row can have — the stride of <c>_item_id</c> in an <c>each</c> over the pool.</summary>
    public int MaxMembers { get; }

    /// <summary>The fields the row reads, <c>Lines.&lt;field&gt;</c>, known before any row is built.</summary>
    public IReadOnlyList<string> Fields { get; }

    /// <summary>The fields that can hold a list on ONE member; every field is a list over all of them.</summary>
    public IReadOnlySet<string> ListFields { get; }

    /// <summary>The fields some date offset measures from, through a reference to a group pool.</summary>
    public IReadOnlySet<string> Measured { get; }

    public PoolTable TableAt(int row) => _tableAt(row);
}

/// <summary>A row whose pool cannot be built — the one run-time refusal this construct has.</summary>
/// <remarks>
/// An <see cref="InvalidOperationException"/>, so the command line prints its message on one line
/// as it does every other refusal of a run.
/// </remarks>
public sealed class RowPoolException : InvalidOperationException
{
    public RowPoolException(string message)
        : base(message)
    {
    }
}
