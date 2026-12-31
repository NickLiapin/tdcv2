using Tdcv2.Expr;

namespace Tdcv2.Sequence;

using Tdcv2.Prng;

/// <summary>
/// <c>&lt;pool&gt;</c> — a small table computed once, before the rows.
///
/// Twenty doctors for two thousand patients. The problem an ordinary sequence cannot solve: a
/// doctor is not a VALUE, he is a RECORD, and his gender, first name and last name have to agree
/// with each other.
///
/// A pool is not read directly — <c>${{Doctors.lastName}}</c> would give the dot a second meaning
/// next to <c>${{Sequence.Field}}</c>. A sequence draws from it instead, and that hands us the
/// hardest rule for free: one sequence holds one value per row, so every field read from the same
/// reference in the same row comes from the same member.
/// </summary>
public static class Pool
{
    /// <summary>Measured on the reference: ~320 bytes a member with four fields.</summary>
    public const long WarnMembers = 100_000;

    public const long MaxMembers = 1_000_000;

    /// <summary>
    /// The seed a pool's own values are drawn from. Part of the cross-language contract.
    ///
    /// Derived rather than taken off the main stream, so adding a pool to a config leaves every
    /// other column exactly where it was and an old snapshot still matches.
    /// </summary>
    public static string PoolSeed(string seed, string poolName) => $"{seed}#pool:{poolName}";

    /// <summary>The PRNG stream a reference draws its member from. Seekable by row.</summary>
    public static string RefStream(string refName) => $"pool-ref:{refName}";

    public static int PickMember(string seed, string refName, PoolTable table, int row) =>
        Seekable.NextInt(seed, RefStream(refName), row, table.Count);

    /// <summary>
    /// <c>uniq="true"</c> on a reference inside a pool: each member of THIS pool takes a different
    /// member of the referenced one — an order whose lines never repeat a product.
    /// </summary>
    /// <remarks>
    /// A partial Fisher–Yates shuffle of the referenced members, one draw per pick from the
    /// reference's own <c>#uniq</c> stream: the k-th picking row swaps position k with one of the
    /// positions still free and takes what lands there. Rows a parent filter leaves out take
    /// nothing and draw nothing. The stream name and the swap are part of the cross-language
    /// contract.
    /// </remarks>
    public static void DistinctMembers(
        string refName, string poolName, int size, bool[] mask, string seed, int[] picks)
    {
        int wanted = mask.Count(on => on);
        if (wanted > size)
        {
            throw new PoolUniqException(
                $"uniq=\"true\" on \"{refName}\" asks for {wanted} different members of "
                + $"\"{poolName}\", which has {size}.");
        }

        var order = new int[size];
        for (int m = 0; m < size; m++)
        {
            order[m] = m;
        }

        string stream = RefStream(refName) + "#uniq";
        int k = 0;
        for (int i = 0; i < mask.Length && i < picks.Length; i++)
        {
            if (!mask[i])
            {
                picks[i] = -1;
                continue;
            }

            int j = k + Seekable.NextInt(seed, stream, k, size - k);
            int taken = order[j];
            order[j] = order[k];
            order[k] = taken;
            picks[i] = taken;
            k++;
        }
    }

    /// <summary>
    /// <c>field == Column</c>, recognised only when BOTH sides are what they look like.
    ///
    /// Without the column test, <c>filter="clinic == North"</c> — where North is a bare word,
    /// which the expression language has always allowed and which is the obvious way to write
    /// "northern doctors only" — reads as a comparison against a column named North, finds
    /// nothing, and refuses the run.
    /// </summary>
    public static (string Field, string Column)? ParseEqualityFilter(
        string expression,
        PoolTable table,
        Func<string, bool> isColumn)
    {
        string[] parts = expression.Split("==");
        if (parts.Length != 2)
        {
            return null;
        }

        string left = parts[0].Trimmed();
        string right = parts[1].Trimmed();

        // A dotted name is a name too. `Doctors.clinic` is the qualified spelling TDC232 tells
        // the author to reach for when a name is both a field and a column — and it used to fall
        // off this fast path and scan every member: measured at 108 s against 0.05 s for the bare
        // spelling of the same filter, on 40,000 rows over a pool of 2,000.
        if (!Name(left) || !Name(right))
        {
            return null;
        }

        string? leftField = AsField(table, left);
        if (leftField is not null && isColumn(right))
        {
            return (leftField, right);
        }

        string? rightField = AsField(table, right);
        return rightField is not null && isColumn(left) ? (rightField, left) : null;
    }

    private static string? AsField(PoolTable table, string text)
    {
        string prefix = table.Name + ".";
        string bare = text.StartsWith(prefix, StringComparison.Ordinal)
            ? text.Substring(prefix.Length)
            : text;
        return table.Fields.Contains(bare) ? bare : null;
    }

    /// <summary>A bare name, or one qualified with a dot — <c>clinic</c>, <c>Doctors.clinic</c>.</summary>
    private static bool Name(string text) =>
        text.Length > 0 && text.Split('.').All(Plain);

    /// <summary>member value → the members holding it. Built once per reference.</summary>
    public static Dictionary<string, List<int>> BucketByField(PoolTable table, string field)
    {
        var buckets = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        IReadOnlyList<string> column = table.Columns.TryGetValue(field, out IReadOnlyList<string>? c)
            ? c
            : Array.Empty<string>();
        for (int m = 0; m < table.Count; m++)
        {
            // Keyed by MatchKey rather than by the raw text, so the bucket answers the same
            // question `==` would: a member holding "01" is found by a row producing "1",
            // exactly as the general expression path finds it.
            string key = MatchKey.Of(m < column.Count ? column[m] : "");
            if (!buckets.TryGetValue(key, out List<int>? bucket))
            {
                bucket = new List<int>();
                buckets[key] = bucket;
            }

            bucket.Add(m);
        }

        return buckets;
    }

    /// <summary>The refusal a row gets when the filter leaves it with no member at all.</summary>
    /// <summary>
    /// <c>(Clinic="North", Budget="40")</c> — what the row held, for the refusal below.
    /// </summary>
    /// <remarks>
    /// The bucketed <c>field == Column</c> path always named the value a row was looking for; the
    /// general one named nothing, so the reader could not tell a pool missing a member from a
    /// filter that is wrong. What the evaluator ASKED for is what the filter reads, so the names
    /// are recorded during the scan rather than parsed back out of the expression.
    /// </remarks>
    public static string RowValuesDetail(IReadOnlyDictionary<string, string> values)
    {
        if (values.Count == 0)
        {
            return "";
        }

        return " (" + string.Join(", ", values.Select(v => $"{v.Key}=\"{v.Value}\"")) + ")";
    }

    public static string NoCandidateMessage(
        string poolName,
        string expression,
        int row,
        string detail) =>
        $"pool \"{poolName}\": no member satisfies filter=\"{expression}\" for row {row + 1}"
        + $"{detail}. A filter narrows the members a row may draw from; when it narrows them to "
        + "none there is nothing to substitute. Add a member that matches, or widen the filter.";

    private static bool Plain(string text) =>
        text.Length > 0
        && (IsLetter(text[0]) || text[0] == '_')
        && text.All(c => IsLetter(c) || (c >= '0' && c <= '9') || c == '_');

    private static bool IsLetter(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
}

/// <summary>
/// A computed pool: <c>Count</c> members, each a set of named fields.
///
/// Column-first because that is how a member is read — a row asks for one field of one member,
/// never for a whole member at once.
/// </summary>
public sealed class PoolTable
{
    public PoolTable(
        string name,
        int count,
        IReadOnlyList<string> fields,
        IReadOnlyDictionary<string, IReadOnlyList<string>> columns,
        IReadOnlyDictionary<string, Func<int, IReadOnlyList<string>>>? lists = null,
        IReadOnlyDictionary<string, long?[]>? instants = null)
    {
        Name = name;
        Count = count;
        Fields = fields;
        Columns = columns;
        Lists = lists ?? NoLists;
        Instants = instants ?? NoInstants;
    }

    private static readonly IReadOnlyDictionary<string, Func<int, IReadOnlyList<string>>> NoLists =
        new Dictionary<string, Func<int, IReadOnlyList<string>>>(StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, long?[]> NoInstants =
        new Dictionary<string, long?[]>(StringComparer.Ordinal);

    public string Name { get; }

    public int Count { get; }

    /// <summary>Field names in declaration order.</summary>
    public IReadOnlyList<string> Fields { get; }

    /// <summary>field → one value per member.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Columns { get; }

    /// <summary>field → one member's elements, for the fields that can hold a list.</summary>
    public IReadOnlyDictionary<string, Func<int, IReadOnlyList<string>>> Lists { get; }

    /// <summary>
    /// field → the date each member's cell was printed from, for the fields a date offset measures from.
    /// </summary>
    public IReadOnlyDictionary<string, long?[]> Instants { get; }

    /// <summary>
    /// The elements of <paramref name="field"/> on one member, or <c>null</c> when it is not a list.
    /// </summary>
    public IReadOnlyList<string>? ListAt(string field, int member) =>
        Lists.TryGetValue(field, out Func<int, IReadOnlyList<string>>? items) ? items(member) : null;
}

/// <summary>More different members asked for than the referenced pool holds.</summary>
/// <remarks>
/// Its own type so a per-row pool can name the row it happened on, which the reference that
/// raises it does not know.
/// </remarks>
public sealed class PoolUniqException : InvalidOperationException
{
    public PoolUniqException(string message)
        : base(message)
    {
    }
}
