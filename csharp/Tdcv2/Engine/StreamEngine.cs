using System.Globalization;
using System.Text;
using Tdcv2.Date;
using Tdcv2.Distribution;
using Tdcv2.Expr;
using Tdcv2.Format;
using Tdcv2.Generators;
using Tdcv2.Model;
using Tdcv2.Packs;
using Tdcv2.Prng;
using Tdcv2.Sequence;
using Tdcv2.Stats;

namespace Tdcv2.Engine;

/// <summary>
/// The streaming engine: a row is computed from its own index, and nothing else is kept.
/// </summary>
/// <remarks>
/// <para>
/// The in-memory engine materializes every column before writing a byte, so a run costs memory
/// proportional to its size. That is the right trade for a thousand rows and impossible for a
/// billion. Here each value is a function of the row number, so memory is proportional to the width
/// of one row and a file of any length costs the same.
/// </para>
/// <para>
/// Two things make that possible, and both live in <c>Prng</c>: draws keyed by
/// <c>seed | stream | index</c> instead of taken in order, and a permutation that can be evaluated at
/// one position. The second is what keeps an exact <c>percent=</c> exact — the quota is laid out and
/// then shuffled by a bijection nobody has to materialize. The same trick carries everything that
/// divides a column into shares: <c>&lt;mix&gt;</c>, weighted packs, weighted file columns,
/// <c>repeat=</c> lengths, and the length groups of a weighted number.
/// </para>
/// <para>
/// What this engine will not do, it refuses by name rather than approximating. A weighted choice
/// inside <c>advanced_regex</c>, a percent-weighted <c>uniq</c>, a running total: each needs the
/// whole column at once, and answering from one row would produce data that looks right and is not.
/// Those configs belong to another engine, and the router sends them there.
/// </para>
/// </remarks>
public sealed partial class StreamEngine
{
    /// <summary>A column that answers per row. <c>null</c> means the row is outside a parent filter.</summary>
    public delegate string? Column(int row);

    /// <summary>What a column has to expose to be a parent: its values, and a child's rank.</summary>
    private interface IParentCapable
    {
        bool HasValue(string value);

        /// <summary>
        /// The list's values, in order — what an <c>if=</c> condition on this column is asked about
        /// to learn which value's rows a branch takes (see <see cref="IfBranchKey"/>).
        /// </summary>
        IReadOnlyList<string>? Values { get; }

        /// <summary>
        /// The row's rank within <paramref name="value"/>'s sub-population — its rank in the
        /// parent's deck — or <c>null</c> when the row is not in it.
        /// </summary>
        int? ChildRankAt(int row, string value);

        /// <summary>
        /// The rows dealt <paramref name="value"/>, numbered densely: how many there are, and a
        /// rank's place among them.
        /// </summary>
        /// <remarks>
        /// A uniq member under this parent is dealt whole-run over exactly those rows, so it needs
        /// both. A parent dealt whole-run itself ranks them 0 … size − 1 already; a windowed one
        /// skips ranks in its last, partial window, which are counted once. <c>null</c> where
        /// neither can be answered a row at a time — the in-memory engine then runs the config.
        /// </remarks>
        DenseRanks? DenseOf(string value);
    }

    /// <summary>A value's rows numbered 0 … size − 1, from the ranks the parent deals them.</summary>
    private sealed record DenseRanks(int Size, Func<int, int> At);

    /// <summary>Where a sequence's population index for a row comes from.</summary>
    /// <remarks>
    /// <para>There is deliberately no size here. A layout dealt over a domain reads the population
    /// index and nothing else — a deck has no use for the number of rows it will be asked about,
    /// and a layout that read it would move every row the moment the run grew.</para>
    /// <para><c>WholeRun</c> is set when the column takes part in a uniq: its layouts are then
    /// dealt whole-run over this many rows, and <c>PopIndexAt</c> hands out exactly
    /// 0 … WholeRun − 1 — the one place a size is a layout input. <c>Full</c> marks the plain
    /// domain over every row of the run, which is what lets a windowed parent number a value's
    /// rows densely.</para>
    /// </remarks>
    private readonly record struct Domain(
        Func<int, int?> PopIndexAt, int? WholeRun = null, bool Full = false);

    /// <summary>The whole run: every row is its own population index.</summary>
    private static readonly Domain FullDomain = new(row => row, null, true);

    /// <summary>One generator's contribution: its column, whether a child may filter on it, and its flag.</summary>
    private sealed record Built(
        Column Column, IParentCapable? Parent = null, string? FlagName = null, Column? Flag = null);

    /// <summary>Raised for a config this engine cannot answer row by row; the router picks another.</summary>
    /// <remarks>
    /// An <see cref="InvalidOperationException"/> on purpose. The router is supposed to keep such a
    /// config away from here, so reaching this point is an internal gap — but a gap must degrade to
    /// a message the caller can read, not to an unhandled exception that aborts the process with a
    /// stack dump. The command line already renders this exception type.
    /// <para>
    /// The message is carried verbatim. A prefix added here would reach the user only because of
    /// which package they installed, and would land on refusals that already word themselves fully
    /// — which is how one refusal came to read four ways across the five implementations.
    /// </para>
    /// </remarks>
    public sealed class UnsupportedHere : InvalidOperationException
    {
        internal UnsupportedHere(string message)
            : base(message)
        {
        }
    }

    /// <summary>The one refusal sentence, worded as the reference words it.</summary>
    private static UnsupportedHere Unsupported(string feature, string name) =>
        new(
            $"stream mode: {feature} (\"{name}\") is not supported yet — "
                + "use mode=\"disk\" instead (the router then picks an engine that can), or remove it.");

    /// <summary>Types whose value is built here and whose modifiers therefore apply here too.</summary>
    private static readonly HashSet<string> InlineTypes = new(StringComparer.Ordinal)
    {
        "text", "increment", "decrement", "timeseries", "pattern",
    };

    /// <summary>
    /// How many redraws <c>&lt;distinct&gt;</c> gets before it gives up.
    /// </summary>
    /// <remarks>
    /// A fuse, not a tuning knob. Without one, three fields over a pool of two values would loop for
    /// as long as the run lasts and look like a hang rather than the impossible request it is.
    /// </remarks>
    private const int DistinctFuse = 64;

    /// <summary>Beyond this many combinations a uniq index no longer fits a double exactly.</summary>
    private readonly Config _config;
    private readonly DataPacks _packs;
    private readonly long _nowMillis;
    private readonly string? _baseDir;
    private readonly string _seed;
    private readonly int _count;
    private readonly Dictionary<string, Column> _columns = new(StringComparer.Ordinal);

    /// <summary>Every pool, computed before anything streams.</summary>
    private IReadOnlyDictionary<string, PoolTable> _poolTables =
        new Dictionary<string, PoolTable>(StringComparer.Ordinal);
    private readonly List<string> _order = new();
    private readonly Dictionary<string, IParentCapable> _parents = new(StringComparer.Ordinal);

    /// <summary>
    /// A list column's elements by row — a <c>repeat=</c> column, a per-row pool's field. Only the
    /// list functions of an expression read these; everything else reads the column's text.
    /// </summary>
    private readonly Dictionary<string, Func<int, IReadOnlyList<string>>> _lists =
        new(StringComparer.Ordinal);

    /// <summary>Every per-row pool, by name, for an <c>each</c> over it.</summary>
    private readonly Dictionary<string, RowPoolAccess> _rowPools = new(StringComparer.Ordinal);
    private readonly bool _exactUniq;
    private readonly Progress? _onProgress;

    /// <summary>
    /// Asked between rows by a worker of a split run: true once an earlier block has failed or the
    /// writer has stopped, so nothing this one renders can reach the output. Null everywhere else.
    /// </summary>
    private Func<bool>? _superseded;

    /// <summary>Every <c>type="http"</c> column of the run, fetched batch by batch as rows are read.</summary>
    private readonly HttpColumn.Session _http;
    /// <summary>Arrangements worked out elsewhere, keyed by the group's label.</summary>
    private readonly IReadOnlyDictionary<string, Dictionary<int, List<string>>>? _uniqPlan;
    /// <summary>Where an arrangement worked out HERE goes, so the others need not repeat it.</summary>
    private readonly Action<string, Dictionary<int, List<string>>>? _onUniqPlan;

    private StreamEngine(
        Config config, DataPacks packs, long nowMillis, string? baseDir, bool exactUniq,
        Progress? onProgress,
        IReadOnlyDictionary<string, Dictionary<int, List<string>>>? uniqPlan = null,
        Action<string, Dictionary<int, List<string>>>? onUniqPlan = null)
    {
        _exactUniq = exactUniq;
        _onProgress = onProgress;
        _uniqPlan = uniqPlan;
        _onUniqPlan = onUniqPlan;
        _config = config;
        _packs = packs;
        _nowMillis = nowMillis;
        _baseDir = baseDir;
        _seed = config.Seed;
        _count = config.Count;
        // A column checked for repeats is read twice — once to check, once to write — and the
        // service must be asked once, so then its answers are kept on disk.
        _http = new HttpColumn.Session(
            config.Seed, baseDir ?? ".", HttpUniq.Sequences(config).Count > 0);
    }

    /// <summary>
    /// The run as addressable records, computed on demand.
    /// </summary>
    /// <remarks>
    /// Iterating this holds one row at a time, so a caller can walk a run far larger than memory and
    /// read the same values the in-memory engine would have given them.
    /// </remarks>
    public static IRowSource Rows(
        Config config, DataPacks packs, long nowMillis, string? baseDir) =>
        Rows(config, packs, nowMillis, baseDir, false);

    /// <summary>The same, reporting what it is doing as it goes.</summary>
    public static IRowSource Rows(
        Config config, DataPacks packs, long nowMillis, string? baseDir, Progress? onProgress) =>
        Rows(config, packs, nowMillis, baseDir, false, onProgress);

    /// <summary>
    /// The same, with <paramref name="exactUniq"/> deciding how a <c>uniq="true"</c> sequence is
    /// built.
    /// </summary>
    /// <remarks>
    /// False gives uniform distinct combinations, which is all this engine can promise on its own.
    /// True builds each column to its exact quota instead and verifies the result on disk — what the
    /// exact engine asks for, and the one place the two differ.
    /// </remarks>
    internal static IRowSource Rows(
        Config config, DataPacks packs, long nowMillis, string? baseDir, bool exactUniq,
        Progress? onProgress = null)
    {
        var engine = new StreamEngine(config, packs, nowMillis, baseDir, exactUniq, onProgress);
        engine.BuildColumns();
        return new StreamRows(engine);
    }

    /// <summary>
    /// Render straight to a sink, one record at a time.
    /// </summary>
    /// <remarks>
    /// Nothing accumulates: the caller can hand this a file writer and the run's memory stays flat
    /// however many records it produces.
    /// </remarks>
    public static void Render(
        Config config, DataPacks packs, long nowMillis, string? baseDir, TextWriter output)
    {
        var engine = new StreamEngine(config, packs, nowMillis, baseDir, false, null);
        engine.BuildColumns();
        engine.Write(output, 0, engine._count);
    }

    /// <summary>
    /// The same, for rows <c>[from, to)</c> alone — a piece of a run, from an engine built for it.
    /// </summary>
    /// <remarks>
    /// Every draw is keyed by seed, stream and row index, so row nine million is a function of its
    /// own number and needs to know nothing about row eight million. That pieces join into
    /// exactly the bytes one thread would have written is a property of the writer, not of luck:
    /// the opening and closing fixtures belong to the pieces holding the first and last row, and
    /// the between-blocks delimiter is keyed to the global row number. A split run builds its
    /// engines with <see cref="ForBlocks"/> instead, once per worker rather than once per piece.
    /// </remarks>
    public static void RenderRows(
        Config config,
        DataPacks packs,
        long nowMillis,
        string? baseDir,
        TextWriter output,
        int from,
        int to,
        Progress? onProgress = null,
        bool exactUniq = false,
        IReadOnlyDictionary<string, Dictionary<int, List<string>>>? uniqPlan = null,
        Func<bool>? superseded = null)
    {
        // Both extra arguments matter for a <uniq> group: such a config runs on engine 3, so a
        // worker has to be told to build it exactly, and deciding which rows the group moves
        // where is a pass over every row — a worker that repeated it would make splitting the
        // file slower than not splitting it. The coordinator works it out once and hands it down.
        var engine = new StreamEngine(
            config, packs, nowMillis, baseDir, exactUniq, onProgress, uniqPlan);
        // `superseded` is asked between rows, and a true answer stops the piece with
        // FirstFailure.SupersededByEarlierRange.
        engine._superseded = superseded;
        engine.BuildColumns();
        engine._http.Restrict(from, to);
        engine.Write(output, from, to);
    }

    /// <summary>One worker's engine in a split run: built once, then rendered block by block.</summary>
    internal sealed class BlockRenderer
    {
        private readonly StreamEngine _engine;

        internal BlockRenderer(StreamEngine engine) => _engine = engine;

        /// <summary>
        /// Rows <c>[from, to)</c> into <paramref name="output"/>, each record handed over whole; the
        /// opening fixture goes with row 0 and the closing one with the last row.
        /// </summary>
        /// <param name="superseded">
        /// Asked between rows; a true answer stops the block with
        /// <see cref="FirstFailure.SupersededByEarlierRange"/>.
        /// </param>
        internal void Render(TextWriter output, int from, int to, Func<bool>? superseded = null)
        {
            _engine._superseded = superseded;
            _engine.Write(output, from, to);
        }
    }

    /// <summary>
    /// The engine for one worker of a split run, which renders blocks <paramref name="offset"/>,
    /// <paramref name="offset"/> + <paramref name="stride"/>, … of <paramref name="plan"/>.
    /// </summary>
    /// <remarks>
    /// Built once and asked for each block in turn, rather than built again per block: the packs
    /// and the columns are the expensive half, and every block reads the same ones. Every draw is
    /// keyed by row, so a block is a function of its own row numbers wherever the worker was
    /// before it. The blocks the worker owns go to its http columns, which read ahead only into
    /// them — the batch between two of this worker's blocks belongs to another worker, and asking
    /// for it here would send it twice.
    /// </remarks>
    internal static BlockRenderer ForBlocks(
        Config config,
        DataPacks packs,
        long nowMillis,
        string? baseDir,
        bool exactUniq,
        IReadOnlyDictionary<string, Dictionary<int, List<string>>>? uniqPlan,
        ParallelWrite.BlockPlan plan,
        int stride,
        int offset)
    {
        // No progress of its own: the writer counts the rows as they reach the destination, which
        // is the figure a watcher wants, and a uniq arrangement arrives worked out.
        var engine = new StreamEngine(config, packs, nowMillis, baseDir, exactUniq, null, uniqPlan);
        engine.BuildColumns();
        engine._http.Restrict(0, engine._count, (plan.Size, stride, offset));
        return new BlockRenderer(engine);
    }

    /// <summary>Work out every env-level <c>&lt;uniq&gt;</c> arrangement and produce not one row.</summary>
    /// <remarks>
    /// Building the columns IS the analysis — that is where the collisions are found and the
    /// rearrangement decided — so this costs exactly one pass and hands each answer over as it
    /// lands.
    /// </remarks>
    public static void PlanUniq(
        Config config,
        DataPacks packs,
        long nowMillis,
        string? baseDir,
        bool exactUniq,
        Progress? onProgress,
        Action<string, Dictionary<int, List<string>>> onUniqPlan)
    {
        var engine = new StreamEngine(
            config, packs, nowMillis, baseDir, exactUniq, onProgress, null, onUniqPlan);
        engine.BuildColumns();
    }

    private sealed class StreamRows : IRowSource
    {
        private readonly StreamEngine _engine;

        internal StreamRows(StreamEngine engine)
        {
            _engine = engine;
            SequenceNames = engine._order.Where(n => !n.StartsWith('_')).ToArray();
        }

        public int Count => _engine._count;

        public IReadOnlyList<string> SequenceNames { get; }

        public string? Value(string column, int row) => _engine.ValueAt(column, row);

        public bool Has(string column) => _engine._columns.ContainsKey(column);

        public IReadOnlyList<string>? Items(string column, int row) => _engine.ListAt(column, row);

        public string Text()
        {
            var writer = new StringWriter();
            _engine.Write(writer, 0, _engine._count);
            return writer.ToString();
        }

        public void WriteTo(TextWriter output) => _engine.Write(output, 0, _engine._count);
    }

    // ── columns ──────────────────────────────────────────────────────────────────────────────

    private void Put(string name, Column column)
    {
        if (!_columns.ContainsKey(name))
        {
            _order.Add(name);
        }

        _columns[name] = column;
        // A column put in another's place does not carry the instants of the one it replaced.
        _instants.Remove(name);
    }

    /// <summary>
    /// A pool reference as LAZY columns.
    ///
    /// A pool is small and computed before the run starts, so it never threatens the streaming
    /// engines' bounded memory: what streams is the two thousand patients, not the thirty doctors.
    /// And because the member pick is seekable by row, row 900,000 gets its doctor without the
    /// 899,999 before it existing.
    /// </summary>
    /// <summary>Everything one reference needs to answer "which member for this row".</summary>
    private sealed record RefParams(
        string Name,
        string Pool,
        PoolTable Table,
        string Expression,
        (string Field, string Column)? Equality,
        Dictionary<string, List<int>>? Buckets);

    /// <summary>The members row <c>row</c> may draw from, or what a filter leaves.</summary>
    private List<int> PoolCandidates(RefParams p, int row)
    {
        if (p.Expression.Length == 0)
        {
            var all = new List<int>(p.Table.Count);
            for (int m = 0; m < p.Table.Count; m++)
            {
                all.Add(m);
            }

            return all;
        }

        List<int> eligible;
        string detail;
        if (p.Equality is not null && p.Buckets is not null)
        {
            string wanted = _columns.TryGetValue(p.Equality.Value.Column, out Column? driver)
                ? driver(row) ?? ""
                : "";
            eligible = p.Buckets.TryGetValue(MatchKey.Of(wanted), out List<int>? found)
                ? found
                : new List<int>();
            detail = $" ({p.Equality.Value.Column}=\"{wanted}\")";
        }
        else
        {
            eligible = new List<int>();
            var read = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int m = 0; m < p.Table.Count; m++)
            {
                if (Evaluate.AsCondition(
                    p.Expression, new StreamMemberScope(this, p.Table, m, row, read)))
                {
                    eligible.Add(m);
                }
            }

            detail = Pool.RowValuesDetail(read);
        }

        if (eligible.Count == 0)
        {
            throw new InvalidOperationException(
                Pool.NoCandidateMessage(p.Pool, p.Expression, row, detail));
        }

        return eligible;
    }

    /// <summary>Draw one of <c>candidates</c> for <c>row</c>, on the reference's own stream.</summary>
    /// <remarks>
    /// Attempt 0 is the plain stream, so a reference in no group produces exactly what it always
    /// did. A repair draw is a NEW stream named for the attempt — both names are contract.
    /// </remarks>
    private int DrawFrom(string refName, List<int> candidates, int row, int attempt)
    {
        string stream = attempt == 0
            ? Pool.RefStream(refName)
            : $"{Pool.RefStream(refName)}#ed{attempt}";
        int slot = Seekable.NextInt(_seed, stream, row, candidates.Count);
        return slot < candidates.Count ? candidates[slot] : 0;
    }

    /// <summary>Walk the group in order; a member already taken is drawn again.</summary>
    private int MemberInGroup(List<RefParams> group, string wanted, int row)
    {
        var taken = new List<int>();
        foreach (RefParams p in group)
        {
            List<int> candidates = PoolCandidates(p, row);
            int pick = DrawFrom(p.Name, candidates, row, 0);
            if (taken.Contains(pick))
            {
                var free = new List<int>();
                foreach (int m in candidates)
                {
                    if (!taken.Contains(m))
                    {
                        free.Add(m);
                    }
                }

                if (free.Count == 0)
                {
                    throw new InvalidOperationException(
                        $"<distinct> across sequences: row {row} has no member left for "
                        + $"\"{p.Name}\" — the sequences in this group have taken every "
                        + $"candidate the pool offers. A group of {group.Count} references "
                        + $"needs {group.Count} members to choose from.");
                }

                pick = DrawFrom(p.Name, free, row, 1);
            }

            if (string.Equals(p.Name, wanted, StringComparison.Ordinal))
            {
                return pick;
            }

            taken.Add(pick);
        }

        return 0;
    }

    /// <summary>The <c>&lt;distinct&gt;</c> group this reference belongs to, or null.</summary>
    private List<RefParams>? PoolGroup(SequenceSpec spec, RefParams self)
    {
        IReadOnlyList<string>? group = null;
        foreach (IReadOnlyList<string> g in _config.EnvDistinctGroups)
        {
            if (g.Contains(spec.Name))
            {
                group = g;
                break;
            }
        }

        if (group is null)
        {
            return null;
        }

        var members = new List<RefParams>();
        foreach (string name in group)
        {
            if (string.Equals(name, spec.Name, StringComparison.Ordinal))
            {
                members.Add(self);
                continue;
            }

            SequenceSpec? other = null;
            foreach (SequenceSpec s in _config.Sequences)
            {
                if (string.Equals(s.Name, name, StringComparison.Ordinal))
                {
                    other = s;
                    break;
                }
            }

            if (other?.Gen is null
                || !string.Equals(other.Gen.Type, "pool", StringComparison.Ordinal))
            {
                continue;
            }

            string otherPool = (other.Gen.Attr("value") ?? "").Trim();
            if (!_poolTables.TryGetValue(otherPool, out PoolTable? otherTable)
                || otherTable.Count < 1)
            {
                continue;
            }

            string otherExpr = (other.Gen.Attr("filter") ?? "").Trim();
            (string Field, string Column)? otherEq = otherExpr.Length == 0
                ? null
                : Pool.ParseEqualityFilter(otherExpr, otherTable, _columns.ContainsKey);
            Dictionary<string, List<int>>? otherBuckets =
                otherEq is null ? null : Pool.BucketByField(otherTable, otherEq.Value.Field);
            members.Add(new RefParams(
                name, otherPool, otherTable, otherExpr, otherEq, otherBuckets));
        }

        return members.Count < 2 ? null : members;
    }

    private void BuildPoolReference(SequenceSpec spec)
    {
        string poolName = (spec.Gen!.Attr("value") ?? "").Trim();
        if (_rowPools.TryGetValue(poolName, out RowPoolAccess? lived) && lived.IsGroup)
        {
            BuildGroupPoolReference(spec, poolName, lived);
            return;
        }

        if (!_poolTables.TryGetValue(poolName, out PoolTable? table) || table.Count < 1)
        {
            return; // unknown pool — the validator reports it
        }

        string expression = (spec.Gen.Attr("filter") ?? "").Trim();
        (string Field, string Column)? equality = expression.Length == 0
            ? null
            : Pool.ParseEqualityFilter(expression, table, _columns.ContainsKey);
        Dictionary<string, List<int>>? buckets =
            equality is null ? null : Pool.BucketByField(table, equality.Value.Field);

        var self = new RefParams(spec.Name, poolName, table, expression, equality, buckets);
        // If a config-level `<distinct>` holds this reference, remember the whole group. Built
        // from the config, because a sibling's pick is not a column.
        List<RefParams>? group = PoolGroup(spec, self);

        int MemberAt(int row) =>
            // Inside a group the answer is not this reference's alone: the ones declared before
            // it have already taken members out of this row.
            group is null
                ? DrawFrom(self.Name, PoolCandidates(self, row), row, 0)
                : MemberInGroup(group, self.Name, row);

        foreach (string field in table.Fields)
        {
            IReadOnlyList<string> column =
                table.Columns.TryGetValue(field, out IReadOnlyList<string>? c)
                    ? c
                    : Array.Empty<string>();
            Put(
                spec.Name + "." + field,
                row =>
                {
                    int m = MemberAt(row);
                    return m < column.Count ? column[m] : "";
                });
        }
    }

    /// <summary>
    /// A reference to a group pool: row <c>i</c> takes one member of ITS GROUP's table.
    /// </summary>
    /// <remarks>
    /// The pick is the ordinary one — <c>filter=</c> and all — over the table the row's group has,
    /// so a patient seen on Monday gets one of Monday's doctors. The picker is built once per table
    /// (a filter's buckets are the table's), and the last row's member is kept, because a row
    /// reads every field of the same member. A row with no group, or a group with no members,
    /// reads blank.
    /// </remarks>
    private void BuildGroupPoolReference(SequenceSpec spec, string poolName, RowPoolAccess access)
    {
        string expression = (spec.Gen!.Attr("filter") ?? "").Trim();
        RefParams? picker = null;
        PickedMember? last = null;
        PickedMember MemberAt(int row)
        {
            PickedMember? seen = Volatile.Read(ref last);
            if (seen is not null && seen.Row == row)
            {
                return seen;
            }

            PoolTable table = access.TableAt(row);
            PickedMember picked;
            if (table.Count < 1)
            {
                picked = new PickedMember(row, table, -1);
            }
            else
            {
                RefParams? current = Volatile.Read(ref picker);
                if (current is null || !ReferenceEquals(current.Table, table))
                {
                    (string Field, string Column)? equality = expression.Length == 0
                        ? null
                        : Pool.ParseEqualityFilter(expression, table, _columns.ContainsKey);
                    current = new RefParams(
                        spec.Name, poolName, table, expression, equality,
                        equality is null ? null : Pool.BucketByField(table, equality.Value.Field));
                    Volatile.Write(ref picker, current);
                }

                picked = new PickedMember(
                    row, table, DrawFrom(spec.Name, PoolCandidates(current, row), row, 0));
            }

            Volatile.Write(ref last, picked);
            return picked;
        }

        foreach (string field in access.Fields)
        {
            Put(
                spec.Name + "." + field,
                row =>
                {
                    PickedMember picked = MemberAt(row);
                    if (picked.Member < 0)
                    {
                        return null;
                    }

                    return picked.Table.Columns.TryGetValue(field, out IReadOnlyList<string>? column)
                        ? (picked.Member < column.Count ? column[picked.Member] : "")
                        : "";
                });
        }
    }

    /// <summary>The member one row took out of its group's table; -1 for none.</summary>
    private sealed record PickedMember(int Row, PoolTable Table, int Member);

    /// <summary>
    /// A candidate member's fields first, then the row's columns.
    /// </summary>
    private sealed class StreamMemberScope : Evaluate.IScope
    {
        private readonly StreamEngine engine;
        private readonly PoolTable table;
        private readonly int member;
        private readonly int row;

        /// <summary>The ROW columns the filter read — see <c>Pool.RowValuesDetail</c>.</summary>
        private readonly Dictionary<string, string> read;

        public StreamMemberScope(
            StreamEngine engine,
            PoolTable table,
            int member,
            int row,
            Dictionary<string, string> read)
        {
            this.engine = engine;
            this.table = table;
            this.member = member;
            this.row = row;
            this.read = read;
        }

        public bool Has(string name) =>
            this.Field(name) is not null || this.engine._columns.ContainsKey(name);

        public string Value(string name)
        {
            string? found = this.Field(name);
            if (found is not null)
            {
                return found;
            }

            if (!this.engine._columns.TryGetValue(name, out Column? column))
            {
                return "";
            }

            string value = column(this.row) ?? "";
            this.read[name] = value;
            return value;
        }

        private string? Field(string name)
        {
            string prefix = this.table.Name + ".";
            string key = name.StartsWith(prefix, StringComparison.Ordinal)
                ? name.Substring(prefix.Length)
                : name;
            return this.table.Columns.TryGetValue(key, out IReadOnlyList<string>? column)
                ? (this.member < column.Count ? column[this.member] : "")
                : null;
        }
    }

    /// <summary>
    /// The per-row pool, read lazily: each field resolves row <c>i</c> by building that row's
    /// table — once, thanks to the last-row cache — and nothing is held for any other row.
    /// </summary>
    /// <remarks>
    /// The table is the in-memory engine's own, built from the same seed with the same machinery,
    /// so the two cannot disagree about a member. A member measuring a date from a column of its
    /// ROW reads the instant that column answers for the row, as it reads the kept one in memory.
    /// </remarks>
    private void BuildRowPool(RowPoolSpec spec)
    {
        // Only the columns already declared: a column below can read the pool and the pool can
        // never read it back. Builtins stay out — a member has its own.
        List<string> above = _columns.Keys.Where(name => !name.StartsWith('_')).ToList();
        IReadOnlyDictionary<string, PoolTable> pools = _poolTables;
        var ctx = new MemoryEngine.Ctx(
            _config,
            _packs,
            _nowMillis,
            _baseDir,
            new Dictionary<string, MemoryEngine.RowLinkPlan>(StringComparer.Ordinal));
        // A row reads its pool's fields several times; building the table once per row rather
        // than once per read is the whole cost of the construct. One record, swapped whole, so a
        // reader on another thread sees a row's number beside that row's table or misses.
        CachedTable? cached = null;
        PoolTable TableAt(int row)
        {
            CachedTable? seen = Volatile.Read(ref cached);
            if (seen is not null && seen.Row == row)
            {
                return seen.Table;
            }

            PoolTable table = RowPoolColumns.Table(
                spec, row, _seed, above, name => ValueAt(name, row), InstantsOf, ctx, pools);
            Volatile.Write(ref cached, new CachedTable(row, table));
            return table;
        }

        Func<int, PoolTable> tableAt = TableAt;
        Func<int, bool>? renewedAt = null;
        if (spec.Lifetime is { } lifetime)
        {
            // One table for a group of rows: the same build, a different answer to "which table".
            string renew = lifetime is GroupLifetime.Renew r ? r.Expression : "";
            GroupTables group = RowPoolColumns.Group(
                spec, lifetime, _seed, above, ValueAt, row => Condition(renew, row), InstantsOf, ctx,
                pools);
            tableAt = group.TableAt;
            renewedAt = group.RenewedAt;
        }

        List<string> fields = RowPool.Fields(spec, pools);
        _rowPools[spec.Name] = new RowPoolAccess(
            tableAt, RowPool.MaxMembers(spec, _config.Sequences), fields, renewedAt);
        foreach (string field in fields)
        {
            string path = $"{spec.Name}.{field}";
            Put(path, row => string.Join(",", RowPoolColumns.Elements(tableAt(row), field)));
            _lists[path] = row => RowPoolColumns.Elements(tableAt(row), field);
        }

        Put(
            $"{spec.Name}._length",
            row => tableAt(row).Count.ToString(CultureInfo.InvariantCulture));
        if (renewedAt is not null)
        {
            Put($"{spec.Name}._renewed", row => renewedAt(row) ? "true" : "false");
        }
    }

    /// <summary>The last row a per-row pool built, kept whole.</summary>
    private sealed record CachedTable(int Row, PoolTable Table);

    private void BuildColumns()
    {
        // Pools are computed before anything streams — small, and off a derived seed, so the
        // bounded-memory promise is untouched and no other column moves.
        _poolTables = MemoryEngine.BuildPoolTables(
            new MemoryEngine.Ctx(
                _config,
                _packs,
                _nowMillis,
                _baseDir,
                new Dictionary<string, MemoryEngine.RowLinkPlan>(StringComparer.Ordinal)));

        // Columns some date offset measures from, which answer their instants row by row.
        _offsetSources = BranchDerived.OffsetSources(_config);

        Put("_count", row => (row + 1).ToString(CultureInfo.InvariantCulture));
        Put("_first", row => row == 0 ? "true" : "false");
        Put("_last", row => row == _count - 1 ? "true" : "false");
        Put("_total", row => _count.ToString(CultureInfo.InvariantCulture));

        var byName = _config.Sequences.ToDictionary(s => s.Name, StringComparer.Ordinal);

        foreach (SequenceSpec spec in _config.Sequences)
        {
            // A pool built again for every row: read lazily, one row's table at a time.
            if (spec.RowPool is not null)
            {
                BuildRowPool(spec.RowPool);
                continue;
            }

            // An http column's uniq is a check of its answers, not an arrangement — see HttpUniq.
            if (spec.Uniq && spec.Gen is not { Type: "http" })
            {
                BuildUniq(spec);
                continue;
            }

            // A reference to a <pool>. The table was computed before the run, so only the per-row
            // PICK happens here — and it is seekable, so it costs the streaming engines nothing.
            // A reference under a parent needs the parent's materialised column to know which rows
            // exist at all, so that one goes to the in-memory engine rather than being guessed at.
            // A running total is the one construct that genuinely cannot be answered from a
            // row index: row 900,000,000 IS the sum of everything before it. That is not a gap
            // in the streaming builder, it is what "running" means — so it is refused by name
            // and the router hands the config to the in-memory engine.
            if (spec.Gen is not null && spec.Gen.Type == "running")
            {
                throw new UnsupportedHere(
                    $"a running total (\"{spec.Name}\") is the accumulation of every row before "
                    + "it, so it cannot be computed one row at a time; the in-memory engine "
                    + "handles it (run without a forced streaming engine)");
            }

            // Arithmetic over the columns beside it. Unlike the two refusals around it, a
            // formula reads only its OWN row, so the streaming engine answers it lazily exactly
            // as it answers a `<compute>`.
            if (spec.Gen is not null && spec.Gen.Type == "formula")
            {
                string formulaSource = Formula.ExpressionOf(spec.Gen.Attrs);
                int? formulaDecimals = Formula.DecimalsOf(spec.Gen.Attrs);
                // `parent=` as a question about the row — see ParentFilter.
                Func<int, bool>? keep = ParentFilter(spec);
                Put(
                    spec.Name,
                    row =>
                    {
                        if (keep is not null && !keep(row))
                        {
                            return null;
                        }

                        return Formula.ValueAtRow(
                            formulaSource,
                            formulaDecimals,
                            row,
                            _columns.ContainsKey,
                            name => ValueAt(name, row),
                            null,
                            name => ListAt(name, row));
                    });
                continue;
            }

            // A statistic over the whole run is the stronger form of the same thing: it is not
            // knowable from the rows SO FAR either, because the rows after this one are part of
            // the answer. Refused by name, and the router hands the config to memory.
            if (spec.Gen is not null && spec.Gen.Type == "stat")
            {
                throw new UnsupportedHere(
                    $"a statistic (\"{spec.Name}\") is computed over every row of the run, "
                    + "including the ones after this one, so it cannot be computed one row at a "
                    + "time; the in-memory engine handles it (run without a forced streaming "
                    + "engine)");
            }

            // A date measured from another one streams for the same reason a formula does: row i
            // is measured from row i of its source and nothing else, with the draw keyed by the
            // row. See LazyDateOffset.
            if (spec.Gen is not null && DateOffset.IsOffset(spec.Gen.Type, spec.Gen.Attrs))
            {
                BuildDateOffset(spec);
                continue;
            }

            if (spec.Gen is not null && spec.Gen.Type == "pool")
            {
                if (!string.IsNullOrWhiteSpace(spec.Parent))
                {
                    throw Unsupported("a pool reference with parent=", spec.Name);
                }

                // A `<uniq>` over references keeps its promise by REARRANGING the picks, and an
                // arrangement cannot be found a row at a time — it needs the whole column.
                // `<distinct>` is settled per row and streams fine; this one goes to memory, the
                // same way a running total does.
                foreach (IReadOnlyList<string> g in _config.EnvUniqGroups)
                {
                    if (g.Contains(spec.Name))
                    {
                        throw Unsupported(
                            "a pool reference inside a config-level <uniq>", spec.Name);
                    }
                }

                BuildPoolReference(spec);
                continue;
            }

            if (spec.IsConditional)
            {
                BuildConditional(spec);
                continue;
            }

            if (spec.IsSwitch)
            {
                BuildSwitch(spec);
                continue;
            }

            if (spec.IsComputed)
            {
                // Derived from other columns and nothing else, so it resolves per row for free.
                SequenceSpec computed = spec;
                Put(
                    spec.Name,
                    row => Compute.Compute.EvaluateRow(
                        computed.Name,
                        row,
                        (TDCParser.OpenCloseElementContext)computed.Compute!,
                        Compute.Compute.FieldsOf(name => ValueAt(name, row))));
                continue;
            }

            if (spec.IsMix)
            {
                // "#switch" is what the reference keys a top-level mix by — the construct was named
                // that before it was named <mix>, and the stream id is part of the seed contract.
                Register(spec.Name, BuildMix(spec.Name + "#switch", spec.Mix!, DomainOf(spec)));
                continue;
            }

            if (spec.IsComposed)
            {
                BuildComposed(spec);
                continue;
            }

            if (spec.IsCompound)
            {
                BuildCompound(spec);
                continue;
            }

            Domain domain = DomainOf(spec);
            if (IsDynamicTemplate(spec.Gen!))
            {
                BuildDynamicTemplate(spec, domain);
                continue;
            }

            Register(spec.Name, BuildGen(spec.Name, spec.Gen!, domain));
            LazyInstants(spec, domain);
            if (Repeat.Parse(spec.Gen!.Attrs) is { } repeat)
            {
                // The list functions read a repeating column's elements rather than its text. An
                // element holding its separator is two here, as it always was in a printed list.
                string name = spec.Name;
                string separator = repeat.Separator;
                _lists[name] = row =>
                {
                    string? cell = ValueAt(name, row);
                    return string.IsNullOrEmpty(cell) ? Array.Empty<string>() : cell.Split(separator);
                };
            }
        }

        foreach (IReadOnlyList<string> group in _config.EnvDistinctGroups)
        {
            ApplyEnvDistinct(group, byName);
        }

        // Env-level <uniq> comes last, for the same reason <distinct> comes second-to-last: the
        // constraint is about a tuple, so every member has to exist before it can be looked at.
        foreach (IReadOnlyList<string> group in _config.EnvUniqGroups)
        {
            ApplyEnvUniq(group, byName);
        }

        // A row asks for one column more than once: `if="Hash == ''"` and the line both read Hash,
        // and each read drew it from scratch. Every column is a function of the row alone, so the
        // last answer is kept and a second read on the same row is free.
        foreach (string name in _columns.Keys.ToList())
        {
            _columns[name] = RememberLastRow(_columns[name]);
        }

        foreach ((string name, int window) in HttpColumn.InputWindows(_config))
        {
            if (_columns.TryGetValue(name, out Column? input))
            {
                _columns[name] = RememberRows(input, window);
            }
        }

        // A service's answers marked uniq="true" are checked first, before a row is written.
        foreach (string name in HttpUniq.Sequences(_config))
        {
            if (_columns.ContainsKey(name))
            {
                HttpUniq.Check(name, row => ValueAt(name, row), _count);
            }
        }

        // The same check the in-memory engine makes, on the same finished run: an assertion that
        // only held on one engine would be a check that depends on how the file was produced.
        Assertions.Check(_config, ValueAt, _columns.ContainsKey);
    }

    /// <summary>
    /// Env-level <c>&lt;uniq&gt;</c>: the tuple of several sequences is unique across the run.
    /// </summary>
    /// <remarks>
    /// The in-memory engine draws the whole table, finds the repeated tuples and swaps values until
    /// none is left. That is exact and it does not scale: repeats grow as the SQUARE of the row
    /// count.
    /// <para>
    /// Here the columns stay seekable — each is already a function of the row number — and only the
    /// repeats are touched. The repair streams every tuple through a sort to find them, which is
    /// bounded memory, then rearranges the few offenders in RAM. Its own refusal hands a
    /// pathologically tight config back to the in-memory engine, so nothing is lost when the space
    /// really is too small.
    /// </para>
    /// <para>
    /// <b>This changes the arrangement.</b> A repaired dataset is not the one the in-memory engine
    /// produced from the same seed. Both are correct — every tuple distinct, every column's multiset
    /// untouched, so the percentages hold — but they are different arrangements.
    /// </para>
    /// </remarks>
    private void ApplyEnvUniq(
        IReadOnlyList<string> group, IReadOnlyDictionary<string, SequenceSpec> byName)
    {
        List<string> members = group.Where(name => _columns.ContainsKey(name)).ToList();
        if (members.Count < 2)
        {
            return;
        }

        string label = string.Join(" × ", members);

        /*
         * A row where some member has no value — outside a `parent=` child's rows, or where no
         * branch fired — is not in the group at all, exactly as the in-memory engine leaves it
         * (its repair takes only the rows every member fills). Such a row is given a tuple of its
         * own, so it never repeats, and a block of its own, so it is never taken to donate a
         * value: without both, an empty child cell counted as a value and the repair moved a
         * child's value onto a row its parent never chose. Only a group with a member that can be
         * empty pays for it.
         *
         * The private tuple rides on one member that can be empty — never on a switch subject,
         * because a switch reads its subject back while the row is being asked about, and the
         * subject would then ask about the row again.
         */
        bool CanBeEmpty(string name) =>
            byName.TryGetValue(name, out SequenceSpec? member)
            && (member.Parent is not null || member.IsConditional || member.SwitchSpec is not null);
        var subjectNames = new HashSet<string>(
            members
                .Select(name => byName.TryGetValue(name, out SequenceSpec? member)
                    ? member.SwitchSpec?.On
                    : null)
                .OfType<string>(),
            StringComparer.Ordinal);
        string? carrier = members.FirstOrDefault(name => CanBeEmpty(name) && !subjectNames.Contains(name));
        // The columns as drawn, captured before the repaired ones replace them.
        List<Column> drawn = members.Where(CanBeEmpty).Select(name => _columns[name]).ToList();
        Func<int, bool>? outside = carrier is null
            ? null
            : row => drawn.Any(column => column(row) is null);
        const char Private = '\u0000';

        var resolvers = new List<ExactUniq.Resolver>(members.Count);
        foreach (string name in members)
        {
            Column column = _columns[name];
            if (name == carrier)
            {
                resolvers.Add(row => outside!(row)
                    ? Private + row.ToString(CultureInfo.InvariantCulture)
                    : column(row) ?? string.Empty);
            }
            else
            {
                resolvers.Add(row => column(row) ?? string.Empty);
            }
        }

        // The columns a switch member is keyed by. Empty for an ordinary group, and then every row
        // may trade with every other, as it always could.
        var keyed = new List<Column>();
        foreach (string name in members)
        {
            if (!byName.TryGetValue(name, out SequenceSpec? spec) || spec.SwitchSpec is null)
            {
                continue;
            }

            if (_columns.TryGetValue(spec.SwitchSpec.On, out Column? subject)
                && !keyed.Contains(subject))
            {
                keyed.Add(subject);
            }
        }

        Func<int, string>? subjectOf = null;
        if (keyed.Count > 0)
        {
            // Any injective key groups the same rows; the separator cannot appear in a value.
            subjectOf = row => string.Join(
                ExactUniq.Join, keyed.Select(column => column(row) ?? string.Empty));
        }

        Func<int, string>? blockOf = outside is null
            ? subjectOf
            : row => outside(row) ? Private.ToString() : subjectOf?.Invoke(row) ?? string.Empty;

        // Told rather than worked out, when a coordinator already did it — and told back when
        // this IS the coordinator. The label is the key on both sides.
        ExactUniq.Plan? plan = _uniqPlan is null && _onUniqPlan is null
            ? null
            : new ExactUniq.Plan(
                _uniqPlan is not null && _uniqPlan.TryGetValue(label, out Dictionary<int, List<string>>? known)
                    ? known
                    : null,
                _onUniqPlan is null ? null : moved => _onUniqPlan(label, moved));
        IReadOnlyDictionary<string, ExactUniq.Resolver> repaired = ExactUniq.Repair(
            members, resolvers, _count, $"\"{label}\"", _baseDir ?? Path.GetTempPath(), blockOf,
            _onProgress, plan);
        foreach (string name in members)
        {
            ExactUniq.Resolver resolver = repaired[name];
            if (name != carrier)
            {
                Put(name, row => resolver(row));
                continue;
            }

            // The carrier hands an outside row its own value back in place of the private tuple —
            // the only rows that hold one, since a unique tuple is never moved.
            Column original = _columns[name];
            Put(name, row =>
            {
                string value = resolver(row);
                return value.Length > 0 && value[0] == Private ? original(row) : value;
            });
        }
    }

    /// <summary>
    /// Env-level <c>&lt;distinct&gt;</c>: the named sequences differ from each other on every row.
    /// </summary>
    /// <remarks>
    /// Layered over the columns already built rather than folded into them, because the constraint is
    /// between sequences that are otherwise independent. A collision redraws on a fresh stream, in a
    /// fixed order, so every implementation repairs the same row the same way.
    /// </remarks>
    private void ApplyEnvDistinct(
        IReadOnlyList<string> group, IReadOnlyDictionary<string, SequenceSpec> byName)
    {
        var members = new List<string>();
        var genByName = new Dictionary<string, Gen>(StringComparer.Ordinal);
        foreach (string name in group)
        {
            if (!byName.TryGetValue(name, out SequenceSpec? member) || !_columns.ContainsKey(name))
            {
                continue;
            }

            if (member.IsMix)
            {
                throw Unsupported($"<distinct> member \"{name}\" is a <mix>", name);
            }

            if (member.IsSwitch)
            {
                throw Unsupported($"<distinct> member \"{name}\" is a <switch>", name);
            }

            if (member.Gen is null)
            {
                throw Unsupported($"<distinct> member \"{name}\" (must be a simple sequence)", name);
            }

            members.Add(name);
            genByName[name] = member.Gen;
        }

        if (members.Count < 2)
        {
            return;
        }

        var baseColumns = members.ToDictionary(n => n, n => _columns[n], StringComparer.Ordinal);

        var repair = new RowRepair(row =>
        {
            var values = members.ToDictionary(
                n => n, n => baseColumns[n](row), StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string name in members)
            {
                string? value = values[name];
                if (value is null)
                {
                    // An inactive row, filtered out by its parent.
                    continue;
                }

                int attempt = 0;
                while (seen.Contains(value))
                {
                    attempt++;
                    if (attempt > DistinctFuse)
                    {
                        throw new InvalidOperationException(
                            "stream mode: <distinct> across sequences: could not find a value for "
                            + $"sequence \"{name}\" different from the others after {DistinctFuse} "
                            + "attempts — its source likely has too few distinct values.");
                    }

                    value = First(
                        GenValues(
                            genByName[name],
                            Seekable.Generator(_seed, name + "#ed" + attempt, row), null, row));
                }

                values[name] = value;
                seen.Add(value);
            }

            return values;
        });

        foreach (string name in members)
        {
            string captured = name;
            Put(name, row => repair.At(row).GetValueOrDefault(captured));
        }
    }

    private void Register(string name, Built built)
    {
        Put(name, built.Column);
        if (built.Parent is not null)
        {
            _parents[name] = built.Parent;
        }

        if (built.FlagName is not null && built.Flag is not null)
        {
            Put(built.FlagName, built.Flag);
        }
    }

    /// <summary>
    /// A composed sequence: the body in declaration order, each part on a stream of its own.
    /// </summary>
    /// <remarks>
    /// Parts are numbered among the UNNAMED ones (<c>#p0</c>, <c>#p1</c>, …), so adding a literal
    /// between two gens moves nothing. A row outside the parent's filter has no value in any part,
    /// and the composed cell is absent rather than a string of bare literals.
    /// </remarks>
    private void BuildComposed(SequenceSpec spec)
    {
        Domain domain = DomainOf(spec);
        var parts = new List<object>();
        int unnamed = 0;

        // A named field that draws, read only when no unnamed part does. It answers the one
        // question the literals cannot — whether this row is inside the parent's filter — so the
        // ordinary path costs nothing.
        Column? witness = null;

        // A named field that can be a parent, for a <switch on="P.g"> or an if="P.g == 'M'".
        var fieldParents = new Dictionary<string, IParentCapable>(StringComparer.Ordinal);

        foreach (Item item in spec.Items!)
        {
            if (item.ConstantName is not null)
            {
                string constant = item.Text ?? "";
                Put(
                    spec.Name + "." + item.ConstantName,
                    row => domain.PopIndexAt(row) is null ? null : constant);
                continue;
            }

            if (item.Text is not null)
            {
                parts.Add(item.Text);
                continue;
            }

            if (item.Field is not null)
            {
                string fieldId = spec.Name + "." + item.Field.Name;
                Built built = BuildGen(fieldId, item.Field.Gen, domain);
                Column field = built.Column;
                Put(fieldId, field);
                if (built.Parent is not null)
                {
                    fieldParents[fieldId] = built.Parent;
                }

                witness ??= field;
                continue;
            }

            parts.Add(BuildGen($"{spec.Name}#p{unnamed++}", item.Gen!, domain).Column);
        }

        AdvertiseFields(spec, fieldParents);

        if (!MemoryEngine.ComposesOwnValue(spec.Items!))
        {
            return;
        }

        int drawn = unnamed;
        Column? applicable = witness;
        Put(spec.Name, row =>
        {
            var text = new StringBuilder();
            bool active = false;
            foreach (object part in parts)
            {
                if (part is string literal)
                {
                    text.Append(literal);
                    continue;
                }

                string? value = ((Column)part)(row);
                if (value is null)
                {
                    continue;
                }

                active = true;
                text.Append(value);
            }

            if (drawn > 0)
            {
                return active ? text.ToString() : null;
            }

            // Nothing unnamed draws here, so the value is the literals alone — constant, but still
            // absent on a row this sequence does not apply to. A named field draws for exactly
            // those rows and is asked instead.
            return applicable is not null && applicable(row) is null ? null : text.ToString();
        });
    }

    private void BuildCompound(SequenceSpec spec)
    {
        Domain domain = DomainOf(spec);
        var fields = new Dictionary<string, Column>(StringComparer.Ordinal);
        var fieldParents = new Dictionary<string, IParentCapable>(StringComparer.Ordinal);
        foreach (Field field in spec.Fields!)
        {
            // A field's column, and its deck as a parent under the dotted name — what a
            // <switch on="P.g"> numbers a case by. A `parent=` or an `anomaly_flag=` pointing at
            // a field is not something the reference offers.
            string fieldId = spec.Name + "." + field.Name;
            Built built = BuildGen(fieldId, field.Gen, domain);
            Put(fieldId, built.Column);
            fields[field.Name] = built.Column;
            if (built.Parent is not null)
            {
                fieldParents[fieldId] = built.Parent;
            }
        }

        ApplyDistinct(spec, fields);
        AdvertiseFields(spec, fieldParents);
    }

    /// <summary>
    /// Advertise a compound's fields as parents under their dotted names (<c>P.g</c>).
    /// </summary>
    /// <remarks>
    /// A <c>&lt;switch on="P.g"&gt;</c> or an <c>if="P.g == 'M'"</c> branch is then numbered by the
    /// field's deck — the same ranks the in-memory engine keeps for the field. A compound with
    /// <c>&lt;distinct&gt;</c> or <c>uniq="true"</c> rearranges its fields after the draw, so the
    /// deck no longer says which row holds which value, and none of its fields is advertised. The
    /// in-memory engine forgets the same decks (<c>PerRow.ForgetFieldLayouts</c>).
    /// </remarks>
    private void AdvertiseFields(SequenceSpec spec, IReadOnlyDictionary<string, IParentCapable> fields)
    {
        if (spec.DistinctGroups is not null || spec.Uniq)
        {
            return;
        }

        foreach (KeyValuePair<string, IParentCapable> field in fields)
        {
            _parents[field.Key] = field.Value;
        }
    }

    /// <summary>
    /// The rows a sequence covers.
    /// </summary>
    /// <remarks>
    /// <para>A child of <c>parent="Gender.Male"</c> exists only on the male rows, and its own draws
    /// are numbered within that subset by each row's rank in the parent's deck — a number that does
    /// not move when the run grows.</para>
    /// <para>A column that takes part in a <c>&lt;uniq&gt;</c> group is dealt whole-run over its
    /// rows, as the in-memory engine deals it: over the whole run that is every row; under
    /// <c>parent="P.v"</c> it is the rows dealt <c>v</c>, numbered densely by the parent. A parent
    /// that cannot number them a row at a time is refused rather than dealt from a deck of the
    /// wrong size, and the in-memory engine runs the config.</para>
    /// </remarks>
    private Domain DomainOf(SequenceSpec spec)
    {
        bool uniqMember = IsUniqMember(spec.Name);
        string? reference = TrimToNull(spec.Parent);
        if (reference is null)
        {
            return uniqMember ? new Domain(row => row, _count) : FullDomain;
        }

        int dot = reference.IndexOf('.');
        if (dot < 0)
        {
            throw Unsupported($"bare parent=\"{reference}\" (use parent=\"Name.Value\")", spec.Name);
        }

        string parentName = reference[..dot];
        string parentValue = reference[(dot + 1)..];

        if (!_parents.TryGetValue(parentName, out IParentCapable? parent))
        {
            throw Unsupported(
                $"parent \"{parentName}\" (the parent must be a finite-value <sequence> declared earlier)",
                spec.Name);
        }

        if (!parent.HasValue(parentValue))
        {
            throw new InvalidOperationException(
                $"sequence \"{spec.Name}\" filters on parent value \"{reference}\", which the "
                + "parent never produces.");
        }

        Func<int, int?> rankAt = row => parent.ChildRankAt(row, parentValue);
        if (!uniqMember)
        {
            return new Domain(rankAt);
        }

        DenseRanks? dense = parent.DenseOf(parentValue);
        if (dense is null)
        {
            throw Unsupported(
                $"a uniq member under parent=\"{spec.Parent}\", whose rows cannot be numbered a row at a time",
                spec.Name);
        }

        return DenseDomain(rankAt, dense);
    }

    /// <summary>A subset's rows renumbered 0 … size − 1 and dealt whole-run over them.</summary>
    private static Domain DenseDomain(Func<int, int?> rankAt, DenseRanks dense) =>
        new(
            row =>
            {
                int? r = rankAt(row);
                return r is null ? null : dense.At(r.Value);
            },
            dense.Size);

    // ── one generator ────────────────────────────────────────────────────────────────────────

    private Built BuildGen(string streamId, Gen gen, Domain domain)
    {
        IReadOnlyDictionary<string, string> attrs = gen.Attrs;
        string type = gen.Type;

        if (type == "advanced_regex"
            && AdvancedRegexGen.HasWeightedChoice(attrs.GetValueOrDefault("value", "")))
        {
            // Its shares are exact over a whole column; a per-row draw would send every row to the
            // largest branch and look plausible doing it.
            throw Unsupported("advanced_regex weighted choice \"(?%{…})\"", streamId);
        }

        // A whole column of these streams (see BuildDynamicTemplate). A field of a compound, a
        // case part or a branch is built with the rest of its record, on the in-memory path.
        if (type == "template" && attrs.GetValueOrDefault("value", "").Contains("${{"))
        {
            throw new UnsupportedHere(
                $"template value \"{attrs.GetValueOrDefault("value", "")}\" interpolates a field; "
                + "the in-memory engine resolves it per row");
        }

        // A date offset inside a `<case>` or an `if=` branch reads only its own row, like the
        // whole-column form: see BranchDateOffset.
        if (DateOffset.IsOffset(type, attrs))
        {
            return new Built(BranchDateOffset(streamId, attrs, domain));
        }

        // A formula in a branch reads only its own row: the same lazy column a whole-column
        // formula is, asked only for the rows the branch holds. An empty answer is an empty part.
        if (type == "formula")
        {
            string formulaSource = Formula.ExpressionOf(attrs);
            int? formulaDecimals = Formula.DecimalsOf(attrs);
            return new Built(
                row => Formula.ValueAtRow(
                    formulaSource,
                    formulaDecimals,
                    row,
                    _columns.ContainsKey,
                    name => ValueAt(name, row),
                    null,
                    name => ListAt(name, row)) ?? "");
        }

        // A pack generator whose value is a share of the RUN — one its body declares with
        // `percent=`, or one it inherits by drawing from a weighted list. Either way the quota is
        // computed over the count it is handed, so a body asked for one row apportions over a
        // column of one and awards it to the largest share: six rows of `hu.person.male.fullName`
        // came back as six copies of "Nagy László". Refused HERE, while the column is being
        // constructed, rather than inside the per-row resolver below — engine 3 catches this to
        // fall back to the in-memory engine, and a refusal raised when a row is READ arrives long
        // after that catch has gone.
        //
        // With `repeat=` none of this applies: each element is drawn off the row's own `#e{k}`
        // stream below, as on any other generator pack, and a one-row build of a body plans
        // nothing over the column. Taking this road with it dropped the attribute without a
        // word — one value a row, where the in-memory engine printed the list.
        Repeat.Spec? repeat = Repeat.Parse(attrs);
        Modifier? mod = ModifierFor(streamId, attrs, repeat is { } rs ? rs.Max : 1);
        if (type == "template" && repeat is null && WholeColumnPack(gen))
        {
            // …unless this engine can plan the body over the column itself, which it now can:
            // the body's own sequences are built by a nested engine over the RUN's rows, so the
            // shares are dealt as a top-level `percent=` sequence deals them and each row reads
            // the body at its population index.
            Built? planned = WholeColumnPackBody(gen, streamId, domain, mod);
            if (planned is not null)
            {
                return planned;
            }

            throw new UnsupportedHere(
                $"a pack generator (\"{streamId}\") whose value is apportioned across the whole "
                + "column cannot be resolved one row at a time — every row would take the largest "
                + "share; the in-memory engine handles it (run without a forced streaming engine)");
        }

        string? weightColumn = type == "file" ? TrimToNull(attrs.GetValueOrDefault("weight")) : null;
        if (weightColumn is not null && TrimToNull(attrs.GetValueOrDefault("row")) is not null)
        {
            throw new UnsupportedHere(
                "weight= combined with row= needs an exact quota over the whole file; the in-memory "
                + "engine handles it (run without a forced streaming engine)");
        }

        FileGen.Weighted? weightedPack = WeightedTemplatePack(gen);

        // order="sequential": row r takes element r mod N. Index-based, so it needs no draw.
        if ((type == "text" || type == "file")
            && attrs.GetValueOrDefault("order") == "sequential"
            && weightColumn is null)
        {
            // A fixed `repeat="N"` walks N values per row, element k of row r taking source index
            // r*N+k. Only a fixed one reaches here; a ranged repeat has no stride and the
            // validator refuses it.
            if (WalkedColumn(streamId, gen, repeat, domain, mod) is { } walked)
            {
                return walked;
            }

            IReadOnlyList<string> list = type == "file"
                ? FileGen.Load(attrs, _baseDir, _packs.DataRoots)
                : MemoryEngine.SplitText(attrs.GetValueOrDefault("value", ""));
            bool cycle = attrs.GetValueOrDefault("cycle") != "false";
            return InlineBuilt(mod, row =>
            {
                int? r = domain.PopIndexAt(row);
                return r is null ? null : MemoryEngine.PickSequential(list, r.Value, cycle);
            }, streamId, gen, domain);
        }

        // The same rule over a date range. The axis is arithmetic rather than a list, which is
        // what lets this stay seekable and bounded however long the range is.
        if (type == "date" && attrs.GetValueOrDefault("order") == "sequential")
        {
            DateGen.Axis axis = DateGen.DateAxis(attrs, LocaleOf(attrs), _nowMillis);
            bool walkCycle = attrs.GetValueOrDefault("cycle") != "false";
            return InlineBuilt(mod, row =>
            {
                int? r = domain.PopIndexAt(row);
                if (r is null)
                {
                    return null;
                }

                // An OPEN axis has no size and never wraps: row r is simply the r-th step.
                return axis.Size is long size
                    ? axis.At(MemoryEngine.SequentialIndex(size, r.Value, walkCycle))
                    : axis.At(r.Value);
            }, streamId, gen, domain);
        }

        if (type is "increment" or "decrement")
        {
            bool up = type == "increment";
            return InlineBuilt(mod, row =>
            {
                int? r = domain.PopIndexAt(row);
                return r is null ? null : Counter.ValueAt(attrs, r.Value, up);
            }, streamId, gen, domain);
        }

        if (type == "timeseries")
        {
            Timeseries.Spec spec = Timeseries.Parse(attrs);
            bool noisy = spec.HasNoise;
            // The value is read at the ROW, not at the population index a subset hands out: the
            // time axis is the run's, so a `<mix>` case or a `parent=` child continues the same
            // wave.
            return InlineBuilt(mod, row =>
            {
                if (domain.PopIndexAt(row) is null)
                {
                    return null;
                }

                double z = 0;
                if (noisy)
                {
                    // One row at a time and no state to keep between calls, so the window is
                    // read straight through: 64 draws when `noise_correlation` is set, one when
                    // it is not. The SUM is the in-memory engine's, term for term.
                    int here = Math.Max(0, row);
                    z = Timeseries.CorrelatedNoise(spec, here, k =>
                    {
                        if (k > here)
                        {
                            return 0;
                        }

                        double[] u = Seekable.Uniforms(_seed, streamId + ":ts", here - k, 2);
                        return Timeseries.StandardNormal(u[0], u[1]);
                    });
                }

                return Stats.Distribution.ToFixed(
                    Timeseries.ValueAt(spec, row, z), spec.Decimals);
            }, streamId, gen, domain);
        }

        if (type == "pattern")
        {
            Pattern.PatternGen drawing =
                Pattern.PatternGen.Of(attrs, _baseDir, _packs.DataRoots);
            // Stretched across the run, inside a subset too: row `row` of `_count` reads at
            // row/(_count-1).
            double denom = _count > 1 ? _count - 1 : 1;
            return InlineBuilt(mod, row =>
            {
                if (domain.PopIndexAt(row) is null)
                {
                    return null;
                }

                double u = drawing.Draws
                    ? Seekable.Uniforms(_seed, streamId + ":pat", row, 1)[0]
                    : 0;
                return drawing.ValueAt(row / denom, u);
            }, streamId, gen, domain);
        }

        // `sample="exact"` on a quantile read: the row's stratum is dealt from the column's deck,
        // which the generic per-row path has no key for. The file is read and sorted ONCE, here,
        // so a run of any length costs the sample and nothing more.
        if (type == "file" && Quantile.IsQuantile(attrs) && Quantile.IsExactSample(attrs))
        {
            var quantileSource = Quantile.Read(
                FileGen.Load(attrs, _baseDir, _packs.DataRoots),
                (attrs.GetValueOrDefault("src") ?? "").Trim());
            int quantileDecimals = Quantile.DecimalsFor(attrs, quantileSource);
            return InlineBuilt(mod, row =>
            {
                int? r = domain.PopIndexAt(row);
                // Read at the population index — inside a filter, the row's rank — which is the
                // index the in-memory engine reads the same cell at.
                return r is null
                    ? null
                    : Quantile.ExactAt(quantileSource, quantileDecimals, _seed, streamId, r.Value);
            }, streamId, gen, domain);
        }

        // A row-linked file: every field on the key must land on the same record for a given row,
        // and a different one per row. The in-memory engine plans that for the whole column; here
        // the index is re-derived from a stream keyed by the LINK, so the fields agree without one.
        if (type == "file" && weightColumn is null
            && TrimToNull(attrs.GetValueOrDefault("row")) is { } rowKey)
        {
            FileGen.RowSource source = FileGen.LoadRows(attrs, _baseDir, _packs.DataRoots);
            string linkStream = "filerowlink|" + rowKey;
            return InlineBuilt(mod, row =>
            {
                int? r = domain.PopIndexAt(row);
                if (r is null)
                {
                    return null;
                }

                int index = Seekable.NextInt(_seed, linkStream, row, source.Rows.Count);
                return FileGen.CellAt(source, index);
            }, streamId, gen, domain);
        }

        // A LISTED column — text, a weighted file column, a weighted pack, a PLAIN pack or a PLAIN
        // file list — dealt from a deck. A per-row pick left every value's count to chance, and
        // inside a <uniq> that chance decided whether the run collects. A quantile read is a
        // distribution, not a bag, and keeps its path.
        IReadOnlyList<string>? plainList =
            weightedPack is null ? PlainList(gen, weightColumn is not null) : null;
        if (type == "text" || weightColumn is not null || weightedPack is not null
            || plainList is not null)
        {
            IReadOnlyList<string> values;
            double[] weights;
            if (weightColumn is not null)
            {
                FileGen.Weighted weighted =
                    FileGen.LoadWeighted(attrs, _baseDir, _packs.DataRoots)!;
                values = weighted.Values;
                weights = weighted.Weights;
            }
            else if (weightedPack is not null)
            {
                values = weightedPack.Values;
                weights = weightedPack.Weights;
            }
            else if (plainList is not null)
            {
                values = plainList;
                weights = Deck.EqualWeights(plainList.Count);
            }
            else
            {
                values = MemoryEngine.SplitText(attrs.GetValueOrDefault("value", ""));
                weights = Deck.PercentWeights(attrs.GetValueOrDefault("percent"), values.Count);
            }

            return ListedColumn(streamId, values, weights, domain, repeat, mod, gen);
        }

        // `length="2,10-12" percent="85,15"`: the LENGTH GROUP is dealt from a deck on `#lenpct`
        // at the row's population index; the digits still come from the row's own seekable draw,
        // through the per-row builder handed a spec pinned to that one group — and stripped of the
        // modifiers, which `mod` applies once over the column (they used to be applied twice: a
        // mask printed its separator twice and missing= blanked about half the rows). The
        // in-memory engine deals it the same way.
        //
        // With `repeat=` each element is drawn on its own stream below, as for any number. Taken
        // here, the attribute rode into the one-row build of the digits, and every element of a
        // row came out of the one length group the row was dealt.
        IReadOnlyList<NumberGen.LengthChoice>? lengthChoices =
            type == "number" && repeat is null ? NumberGen.WeightedLengthChoices(attrs) : null;
        if (lengthChoices is not null)
        {
            double[] weights =
                Deck.PercentWeights(attrs.GetValueOrDefault("percent"), lengthChoices.Count);
            Deck lengthDeck = domain.WholeRun is int span
                ? Deck.ForWholeRun(span, weights, _seed, streamId + "#lenpct")
                : Deck.Of(weights, Permute.Key(_seed, streamId + "#lenpct"));
            return InlineBuilt(mod, row =>
            {
                int? r = domain.PopIndexAt(row);
                if (r is null)
                {
                    return null;
                }

                NumberGen.LengthChoice group = lengthChoices[lengthDeck.CategoryAt(r.Value)];
                var pinned = new Gen(type, NumberGen.PinLength(attrs, group));
                return First(GenValues(pinned, Seekable.Generator(_seed, streamId, row), null, row, streamId));
            }, streamId, gen, domain);
        }

        // With `repeat`, each element of the cell is an independent draw on a stream of its own, so
        // the cell is reproducible without the row ever knowing what its neighbours produced.
        if (repeat is { } r2)
        {
            var single = new Gen(type, Repeat.Without(attrs));
            Repeat.Deal deal = Repeat.DealOf(r2, _seed, streamId);
            Column column = row =>
            {
                int? p = domain.PopIndexAt(row);
                if (p is null)
                {
                    return null;
                }

                var parts = new List<string>();
                int keep = deal.At(p.Value).Keep;
                for (int k = 0; k < keep; k++)
                {
                    int at = k;

                    // A drawn generator has no pool to draw down, so `distinct` is rejection
                    // sampling on fresh sub-streams — the same ids the reference uses, so the
                    // two agree value for value.
                    string DrawAt(string suffix) =>
                        First(
                            GenValues(
                                single,
                                Seekable.Generator(_seed, streamId + "#e" + at + suffix, row),
                                null, row, streamId + "#e" + at + suffix));

                    parts.Add(
                        r2.Distinct ? Repeat.RedrawUntilFresh(parts, type, DrawAt) : DrawAt(""));
                }

                return Repeat.Join(parts, r2);
            };

            string? repeatFlag = TrimToNull(attrs.GetValueOrDefault("anomaly_flag"));
            if (repeatFlag is null || Imperfections.ParseAnomaly(attrs) is null)
            {
                return new Built(column);
            }

            // With `repeat` the flag is a LIST parallel to the values: one boolean could not say
            // which element of the batch was the one that spiked.
            return new Built(column, null, repeatFlag, row =>
            {
                int? p = domain.PopIndexAt(row);
                if (p is null)
                {
                    return null;
                }

                // Under `distinct` the surviving value may have come off `#e{k}r3` rather than
                // the first attempt, so the flag has to be resolved on the SAME sub-stream.
                // Replaying the draw is what finds out which one won; asking the first attempt
                // would flag a value that was thrown away.
                var flags = new List<string>();
                var seen = new List<string>();
                int keep = deal.At(p.Value).Keep;
                for (int k = 0; k < keep; k++)
                {
                    string suffix = "";
                    if (r2.Distinct)
                    {
                        int at = k;
                        string DrawAt(string s2) =>
                            First(
                                GenValues(
                                    single,
                                    Seekable.Generator(_seed, streamId + "#e" + at + s2, row),
                                    null, row, streamId + "#e" + at + s2));

                        (string won, string winning) =
                            Repeat.RedrawUntilFreshAt(seen, type, DrawAt);
                        seen.Add(won);
                        suffix = winning;
                    }

                    var spiked = new bool[1];
                    GenValues(
                        single, Seekable.Generator(_seed, streamId + "#e" + k + suffix, row),
                        spiked, row, streamId + "#e" + k + suffix);
                    flags.Add(spiked[0] ? "true" : "false");
                }

                return string.Join(r2.Separator, flags);
            });
        }

        // Everything else draws independently, from a generator private to the row. Those types
        // apply their own modifiers inside, so this path must not wrap them again.
        Column plain = row =>
        {
            int? r = domain.PopIndexAt(row);
            return r is null
                ? null
                : First(GenValues(gen, Seekable.Generator(_seed, streamId, row), null, row, streamId));
        };
        return new Built(plain, null, AnomalyFlagName(attrs), AnomalyFlagColumn(streamId, gen, domain));
    }

    /// <summary>The companion column named by <c>anomaly_flag=</c>, or <c>null</c> when there is none.</summary>
    private static string? AnomalyFlagName(IReadOnlyDictionary<string, string> attrs) =>
        Imperfections.ParseAnomaly(attrs) is null
            ? null
            : TrimToNull(attrs.GetValueOrDefault("anomaly_flag"));

    /// <summary>
    /// The flag that marks which rows were spiked.
    /// </summary>
    /// <remarks>
    /// It has to agree with the value on every row, so it is decided exactly the way the value's own
    /// outlier was: the seekable draw for the types built here, and a re-run of the row's own build
    /// for the types that draw independently. Deciding it any other way would give a flag that is
    /// right on average and wrong per row, which is worse than no flag at all.
    /// </remarks>
    private Column? AnomalyFlagColumn(string streamId, Gen gen, Domain domain, Column? raw = null)
    {
        Imperfections.Anomaly? anomaly = Imperfections.ParseAnomaly(gen.Attrs);
        if (anomaly is null || TrimToNull(gen.Attrs.GetValueOrDefault("anomaly_flag")) is null)
        {
            return null;
        }

        // A column whose value went through `mod` — every one that hands its raw value here, not
        // only the inline types — was spiked on the keyed `#anom` stream, so its flag is decided
        // off that same draw. Asking the one-row build instead read the generator's own stream,
        // which is not the draw that spiked the value: a pack body, a file or a length group
        // flagged rows its value never moved on, and left real spikes unflagged.
        bool inline = InlineTypes.Contains(gen.Type) || raw is not null;
        double p = anomaly.Value.Probability;
        // `missing_when=` narrows WHICH rows can be blanked, so the flag has to read the same
        // condition or it goes back to disagreeing with the value on every row the condition
        // excludes.
        Imperfections.Missing? parsed = Imperfections.ParseMissing(gen.Attrs);
        Imperfections.Missing? missing = parsed is { Probability: > 0 } ? parsed : null;
        return row =>
        {
            if (domain.PopIndexAt(row) is null)
            {
                return null;
            }

            if (inline)
            {
                // Selection is only half of it: a spike replaces a NUMBER, so a selected word is
                // left exactly as it was. `raw` is the value BEFORE the modifiers ran, because
                // once `missing=` has blanked a cell a word and a spiked number look alike.
                string before = raw?.Invoke(row) ?? "";
                // The one helper every road spikes by, so the label agrees with the spike `mod`
                // made: a host parser here read `1e3` and ` 5` as numbers, and a selected `0`
                // that printed `0` again was labelled an outlier.
                string? outlier = Seekable.Uniforms(_seed, streamId + "#anom", row, 1)[0] < p
                    ? Imperfections.SpikeOf(before, anomaly.Value.Factor)
                    : null;
                if (missing is { } m)
                {
                    // The condition reads the value the blanking pass would see — after the
                    // spike, exactly as the in-memory pass does. A cell `missing=` blanked has
                    // no spike left to label.
                    string value = outlier ?? before;
                    if (MissingEligible(m, row, value)
                        && Seekable.Uniforms(_seed, streamId + "#miss", row, 1)[0] < m.Probability)
                    {
                        return "false";
                    }
                }

                return outlier is not null ? "true" : "false";
            }

            var spiked = new bool[1];
            GenValues(gen, Seekable.Generator(_seed, streamId, row), spiked, row, streamId);
            return spiked[0] ? "true" : "false";
        };
    }

    /// <summary>
    /// An inline column, plus the <c>anomaly_flag</c> column beside it when one is declared.
    /// </summary>
    /// <remarks>
    /// The types built here never route through the per-row builder, so the flag they would
    /// otherwise inherit from it has to be attached explicitly. Leaving it off did not fail
    /// loudly: the column simply did not exist, and <c>${{IsOut}}</c> reached the output as its
    /// own literal text.
    /// </remarks>
    private Built InlineBuilt(Modifier? mod, Column raw, string streamId, Gen gen, Domain domain) =>
        new(Wrap(mod, raw), null, AnomalyFlagName(gen.Attrs),
            AnomalyFlagColumn(streamId, gen, domain, raw));

    /// <summary>
    /// One row's worth of an independently-drawn generator.
    /// </summary>
    /// <remarks>
    /// The values and the modifiers come off the same generator, in that order, because that is the
    /// order the in-memory engine takes them in. Splitting them across two streams would give a
    /// different column for the same seed, which is the one thing neither engine may do.
    /// </remarks>
    /// <param name="row">
    /// The row this value belongs to, so a distribution parameter written as an expression can
    /// read the columns beside it. Nothing else looks at it, and a generator without one costs no
    /// lookup.
    /// </param>
    private IReadOnlyList<string> GenValues(
        Gen gen, Sfc32 prng, bool[]? flagsOut, int row = 0, string? streamId = null)
    {
        MemoryEngine.Ctx ctx = OneRowCtx(row, streamId);

        Repeat.Spec? repeat = Repeat.Parse(gen.Attrs);
        if (repeat is null)
        {
            return MemoryEngine.Finish(
                MemoryEngine.Generate(gen, 1, prng, ctx, null, _ => row), gen.Attrs, prng,
                flagsOut ?? new bool[1], null,
                // One value, on THIS row — what `missing_when=` needs to read a sibling.
                ctx, _ => row);
        }

        // A repeating gen built for one row with no column of its own: the in-memory engine's own
        // one-row road, which deals its lengths under a key drawn from this generator.
        return MemoryEngine.RepeatOneRow(gen, repeat.Value, prng, ctx);
    }

    /// <summary>The context of a one-row build: row <paramref name="row"/> of the column <paramref name="streamId"/>.</summary>
    private MemoryEngine.Ctx OneRowCtx(int row, string? streamId) =>
        new MemoryEngine.Ctx(
            _config, _packs, _nowMillis, _baseDir,
            new Dictionary<string, MemoryEngine.RowLinkPlan>(StringComparer.Ordinal),
            null,
            // The streaming half of the sibling seam: a column is asked for a value at a row, and
            // the lazy registry computes exactly that row of exactly that column. A forward
            // reference cannot arrive here — TDC240 refuses a parameter naming a column declared
            // below it — so this never asks the registry to build a column that is asking for
            // this one.
            _columns.ContainsKey,
            (name, at) => ValueAt(name, at),
            // The COLUMN's name and row travel with the one-row build under their own names,
            // because the in-memory engine's one-row path has them and anything derived from
            // them has to come out the same on both engines. A pack generator is the case that
            // showed it: its body is seeded from the column's identity.
            streamId,
            row,
            // One row of the run, which is what lets a pack body's seed carry the row.
            true,
            Http: _http);

    /// <summary>A <c>&lt;gen type="template"&gt;</c> pointing at a pack that carries its own shares.</summary>
    /// <summary>The value list of a PLAIN pack or a PLAIN file — no weights, no rows, no quantile.</summary>
    private IReadOnlyList<string>? PlainList(Gen gen, bool hasWeight)
    {
        if (gen.Type == "template")
        {
            string address = gen.Attrs.GetValueOrDefault("value", "");
            string? locale = LocaleOf(gen.Attrs);
            if (address.Length == 0 || !_packs.Exists(address, locale))
            {
                return null;
            }

            DataPacks.Entry entry = _packs.Load(address, locale);
            if (entry.Generator is not null || entry.Weighted || entry.Values.Count == 0)
            {
                return null;
            }

            return entry.Values;
        }

        if (gen.Type == "file"
            && !hasWeight
            && gen.Attrs.GetValueOrDefault("order") != "sequential"
            && string.IsNullOrWhiteSpace(gen.Attrs.GetValueOrDefault("row"))
            && !Quantile.IsQuantile(gen.Attrs))
        {
            try
            {
                IReadOnlyList<string> values = FileGen.Load(gen.Attrs, _baseDir, _packs.DataRoots);
                return values.Count == 0 ? null : values;
            }
            catch (Exception)
            {
                // An unreadable file is the row's failure to report, not the plan's.
                return null;
            }
        }

        return null;
    }

    private FileGen.Weighted? WeightedTemplatePack(Gen gen)
    {
        if (gen.Type != "template")
        {
            return null;
        }

        string address = gen.Attrs.GetValueOrDefault("value", "");
        string? locale = LocaleOf(gen.Attrs);

        // A synthetic address (person.b_day and its kind) is resolved inside the generator and has
        // no pack file behind it, so asking the registry for it would throw rather than answer.
        if (address.Length == 0 || !_packs.Exists(address, locale))
        {
            return null;
        }

        DataPacks.Entry entry = _packs.Load(address, locale);
        return entry.Weighted && entry.Weights is not null
            ? new FileGen.Weighted(entry.Values, entry.Percents!, entry.Weights)
            : null;
    }

    /// <summary>A share-declaring pack body, built here over the column rather than refused.</summary>
    /// <remarks>
    /// <para>
    /// A nested engine over the body's own sequences, over the RUN's rows and under a seed salted
    /// with this column's name — the same seed the in-memory engine gives the body, so the two
    /// assemble the same rows. A cell reads the body at its POPULATION index — inside a subset its
    /// rank, the index the in-memory engine reads the body at too — and the body's <c>_total</c>
    /// and <c>_last</c> describe the run. Null for the one shape still left to memory: a body
    /// carrying its own <c>&lt;valid&gt;</c>, where rejecting a row and redrawing it is a
    /// whole-column decision with no lazy form yet.
    /// </para>
    /// <para>
    /// A body that is one <c>&lt;gen percent="…"&gt;</c> is built as a sequence named
    /// <c>value</c> whose one unnamed part composes its value (stream <c>value#p0</c>), printed
    /// through the default markers. It used to be left to the in-memory engine, which keyed the
    /// gen as the whole sequence.
    /// </para>
    /// <para>
    /// The column's own <c>missing=</c>/<c>anomaly=</c>/<c>mask=</c>/<c>case=</c> apply to the
    /// assembled value on the keyed streams, and the flag is decided off the same draws: the
    /// body used to come back with them dropped.
    /// </para>
    /// </remarks>
    private Built? WholeColumnPackBody(Gen gen, string streamId, Domain domain, Modifier? mod)
    {
        string address = gen.Attrs.GetValueOrDefault("value", "");
        DataPacks.Entry entry;
        try
        {
            entry = _packs.Load(address, LocaleOf(gen.Attrs));
        }
        catch (Exception e) when (e is ArgumentException or IOException)
        {
            return null;
        }

        string? source = entry.Generator;
        if (source is null)
        {
            return null;
        }

        IReadOnlyList<SequenceSpec> sequences;
        string output;
        string? inject;
        if (source.Contains("<sequence") || source.Contains("<data"))
        {
            Parser.ConfigBuilder.PackGenerator body = Parser.ConfigBuilder.ParsePackBody(source);
            if (body.Validate is not null)
            {
                return null;
            }

            sequences = body.Sequences;
            output = body.Output;
            inject = _config.Inject;
        }
        else
        {
            const string name = "value";
            Gen single = Parser.ConfigBuilder.ParseGenTag(source);
            sequences = new[]
            {
                new SequenceSpec(name, null, null, Items: new[] { new Item(Gen: single) }),
            };
            output = "${{" + name + "}}";
            // The default markers, whatever the outer config injects with: this output is the
            // engine's own text, never the config author's.
            inject = null;
        }

        var inner = new StreamEngine(
            _config.WithSeed(_seed + "|" + streamId).WithSequences(sequences),
            _packs,
            _nowMillis,
            _baseDir,
            false,
            null);
        inner.BuildColumns();
        return InlineBuilt(mod, row =>
        {
            int? r = domain.PopIndexAt(row);
            return r is null ? null : Interpolate.Apply(output, inject, new BodyLookup(inner, r.Value));
        }, streamId, gen, domain);
    }

    /// <summary>One row of a pack body's nested columns, as the interpolator reads them.</summary>
    private sealed class BodyLookup : Interpolate.ILookup
    {
        private readonly StreamEngine _inner;
        private readonly int _row;

        internal BodyLookup(StreamEngine inner, int row)
        {
            _inner = inner;
            _row = row;
        }

        public bool Has(string name) => _inner._columns.ContainsKey(name);

        public string Value(string name) =>
            _inner._columns.TryGetValue(name, out Column? column) ? column(_row) ?? "" : "";
    }

    private bool WholeColumnPack(Gen gen)
    {
        string address = gen.Attrs.GetValueOrDefault("value", "");

        // An interpolated address is refused above, and a synthetic one (person.b_day and its
        // kind) has no pack file to ask about at all.
        if (address.Length == 0 || address.Contains("${{"))
        {
            return false;
        }

        string? locale = LocaleOf(gen.Attrs);
        return _packs.Exists(address, locale) && _packs.NeedsWholeColumn(address, locale);
    }

    /// <summary>
    /// A LISTED column — a <c>text</c> list, a weighted or plain pack, a weighted or plain file —
    /// dealt from a deck, resolved one row at a time.
    /// </summary>
    /// <remarks>
    /// <para>Without <c>repeat</c>, a row is dealt the card at its population index and the column
    /// is published as a parent: what it deals a row is also the rank that row holds inside its
    /// value's sub-population, which is the population index a <c>parent=</c> child, a
    /// <c>&lt;switch&gt;</c> branch and a <c>&lt;mix&gt;</c> case are numbered by.</para>
    /// <para>With it, the row reads the value slots its length deal gave it (see
    /// <see cref="Repeat.DealOf"/>) — or, under <c>distinct</c>, chooses from the pool off its own
    /// stream, since a row that must not repeat itself cannot read a dealt slot. A repeating column
    /// holds a LIST, so <c>parent="Name.value"</c> has nothing coherent to match against and it is
    /// not advertised as a parent.</para>
    /// </remarks>
    private Built ListedColumn(
        string streamId, IReadOnlyList<string> values, double[] weights, Domain domain,
        Repeat.Spec? repeat, Modifier? mod, Gen gen)
    {
        // A repeating column deals its slots in windows on either engine, uniq or not.
        Deck deck = domain.WholeRun is int span && repeat is null
            ? Deck.ForWholeRun(span, weights, _seed, streamId)
            : Deck.Of(weights, Permute.Key(_seed, streamId));

        if (repeat is not { } r2)
        {
            // The value the row was dealt, or null when the row is filtered out.
            Column raw = row =>
            {
                int? r = domain.PopIndexAt(row);
                return r is null ? null : values[deck.CategoryAt(r.Value)];
            };

            // What it deals a row is also the rank that row holds inside its value's
            // sub-population, which is what a child of this column is numbered by.
            var parent = new DeckParent(
                values,
                deck,
                domain.PopIndexAt,
                domain.WholeRun is not null,
                domain.Full ? _count : null);

            // The flag is decided off the raw value and the very `#anom`/`#miss` draws `mod`
            // makes, so a cell `missing=` blanked carries no label. It used to read the spike
            // alone and said `true` beside a blanked cell.
            return new Built(
                Wrap(mod, raw), parent, AnomalyFlagName(gen.Attrs),
                AnomalyFlagColumn(streamId, gen, domain, raw));
        }

        Repeat.Deal deal = Repeat.DealOf(r2, _seed, streamId);

        // The elements a row was dealt, before any modifier touched them, or null when the row is
        // filtered out.
        List<string>? RawsAt(int row)
        {
            int? r = domain.PopIndexAt(row);
            if (r is null)
            {
                return null;
            }

            (int keep, long start) = deal.At(r.Value);

            // `distinct` cannot read a dealt slot — a row that must not repeat itself has to
            // CHOOSE. One uniform per pick off the row's own `#dist` stream, budgeted at the
            // maximum length, so the row still resolves alone and the in-memory engine lands on
            // the same values.
            if (r2.Distinct)
            {
                double[] draws = Seekable.Uniforms(_seed, streamId + "#dist", row, r2.Max);
                int at = 0;
                return Repeat.DrawDistinct(
                    values,
                    weights,
                    keep,
                    () => at < draws.Length ? draws[at++] : 1.0,
                    "the value list");
            }

            var raws = new List<string>(keep);
            for (int k = 0; k < keep; k++)
            {
                raws.Add(values[deck.CategoryAt(start + k)]);
            }

            return raws;
        }

        // A repeating column holds a LIST ("a,b,c"), so `parent="Name.value"` has nothing
        // coherent to match against — it is not advertised as a parent.
        Column column = row =>
        {
            List<string>? raws = RawsAt(row);
            if (raws is null)
            {
                return null;
            }

            var parts = new List<string>(raws.Count);
            for (int k = 0; k < raws.Count; k++)
            {
                parts.Add(mod is null ? raws[k] : NullToEmpty(mod(row, raws[k], k)));
            }

            return Repeat.Join(parts, r2);
        };

        // With repeat the flag is a LIST parallel to the values, decided per element off the
        // same draws the in-memory engine reads (see RepeatKeyed.ElementFlag): one boolean could
        // not say which element of the batch was the one that spiked, and a blanked element has
        // no spike left to label.
        Func<int, string, int, bool>? flag =
            RepeatKeyed.ElementFlag(gen.Attrs, r2, new PerRow.Stream(_seed, streamId, null));
        if (flag is null)
        {
            return new Built(column, null, null, null);
        }

        return new Built(column, null, AnomalyFlagName(gen.Attrs), row =>
        {
            List<string>? raws = RawsAt(row);
            if (raws is null)
            {
                return null;
            }

            var marks = new List<string>(raws.Count);
            for (int k = 0; k < raws.Count; k++)
            {
                marks.Add(flag(row, raws[k], k) ? "true" : "false");
            }

            return string.Join(r2.Separator, marks);
        });
    }

    /// <summary>
    /// A fixed <c>repeat="N"</c> riding <c>order="sequential"</c>, or null when this is not that
    /// column.
    /// </summary>
    /// <remarks>
    /// Each element takes the column's modifier and its own <c>anomaly_flag</c> label, as the
    /// in-memory engine's walked repeat does. The modifier used to be applied to the joined cell,
    /// so a blank emptied the whole cell and a spike never landed.
    /// </remarks>
    private Built? WalkedColumn(
        string streamId, Gen gen, Repeat.Spec? repeat, Domain domain, Modifier? mod)
    {
        Func<int, IReadOnlyList<string>>? elementsAt =
            MemoryEngine.WalkedElements(gen, repeat, _baseDir, _packs.DataRoots);
        if (elementsAt is null || repeat is not { } walk)
        {
            return null;
        }

        // The elements a row walks, before any modifier touched them, or null when the row is
        // filtered out.
        IReadOnlyList<string>? RawsAt(int row)
        {
            int? r = domain.PopIndexAt(row);
            return r is null ? null : elementsAt(r.Value);
        }

        Column column = row =>
        {
            IReadOnlyList<string>? raws = RawsAt(row);
            if (raws is null)
            {
                return null;
            }

            var parts = new List<string>(raws.Count);
            for (int k = 0; k < raws.Count; k++)
            {
                parts.Add(mod is null ? raws[k] : NullToEmpty(mod(row, raws[k], k)));
            }

            return Repeat.Join(parts, walk);
        };

        Func<int, string, int, bool>? flag =
            RepeatKeyed.ElementFlag(gen.Attrs, walk, new PerRow.Stream(_seed, streamId, null));
        if (flag is null)
        {
            return new Built(column, null, null, null);
        }

        return new Built(column, null, AnomalyFlagName(gen.Attrs), row =>
        {
            IReadOnlyList<string>? raws = RawsAt(row);
            if (raws is null)
            {
                return null;
            }

            var marks = new List<string>(raws.Count);
            for (int k = 0; k < raws.Count; k++)
            {
                marks.Add(flag(row, raws[k], k) ? "true" : "false");
            }

            // A parallel list of true/false joins with the separator alone, as every other
            // repeating column's flag does.
            return string.Join(walk.Separator, marks);
        });
    }

    /// <summary>A dealt column as a parent: a child's rank is the rank its row was dealt.</summary>
    private sealed class DeckParent : IParentCapable
    {
        private readonly IReadOnlyList<string> _values;
        private readonly Deck _deck;
        private readonly Func<int, int?> _popIndexAt;
        private readonly bool _wholeRun;
        private readonly int? _runCount;
        private readonly Dictionary<int, DenseRanks> _denseCache = new();

        /// <param name="wholeRun">The deck is dealt whole-run, so its ranks are dense already.</param>
        /// <param name="runCount">
        /// Set when the column covers every row of a run this long — what lets a windowed deck
        /// number a value's rows densely.
        /// </param>
        internal DeckParent(
            IReadOnlyList<string> values, Deck deck, Func<int, int?> popIndexAt, bool wholeRun,
            int? runCount)
        {
            _values = values;
            _deck = deck;
            _popIndexAt = popIndexAt;
            _wholeRun = wholeRun;
            _runCount = runCount;
        }

        public bool HasValue(string value) => _values.Contains(value);

        public IReadOnlyList<string> Values => _values;

        public int? ChildRankAt(int row, string value)
        {
            int? r = _popIndexAt(row);
            if (r is null)
            {
                return null;
            }

            (int v, long rank) = _deck.RankAt(r.Value);
            return _values[v] == value ? (int)rank : null;
        }

        public DenseRanks? DenseOf(string value)
        {
            int at = IndexOf(value);
            // A value listed twice is two values' worth of ranks, which never number its rows
            // densely.
            if (at < 0 || LastIndexOf(value) != at)
            {
                return null;
            }

            if (_wholeRun)
            {
                return new DenseRanks(_deck.Q[at], r => r);
            }

            if (_runCount is not int n)
            {
                return null;
            }

            lock (_denseCache)
            {
                if (!_denseCache.TryGetValue(at, out DenseRanks? dense))
                {
                    dense = WindowedDense(_deck, at, n);
                    _denseCache[at] = dense;
                }

                return dense;
            }
        }

        /// <summary>
        /// The rows of a windowed column over <c>[0, n)</c> that hold value <paramref name="v"/>,
        /// numbered densely.
        /// </summary>
        /// <remarks>
        /// Every full window holds all <c>q_v</c> of its ranks, so a rank there keeps its number;
        /// the last, partial window holds whichever of its ranks its rows were dealt, and those are
        /// counted once — at most one window's rows — and numbered after the full windows in rank
        /// order, which is the order the in-memory engine numbers the same rows in.
        /// </remarks>
        private static DenseRanks WindowedDense(Deck deck, int v, int n)
        {
            long full = n / deck.W;
            int baseCount = (int)(full * deck.Q[v]);
            var tail = new List<int>();
            for (long idx = full * deck.W; idx < n; idx++)
            {
                (int dealt, long rank) = deck.RankAt(idx);
                if (dealt == v)
                {
                    tail.Add((int)rank);
                }
            }

            tail.Sort();
            int[] sorted = tail.ToArray();
            return new DenseRanks(baseCount + sorted.Length, r =>
            {
                if (r < baseCount)
                {
                    return r;
                }

                int lo = 0;
                int hi = sorted.Length;
                while (lo < hi)
                {
                    int mid = (int)(((uint)(lo + hi)) >> 1);
                    if (sorted[mid] < r)
                    {
                        lo = mid + 1;
                    }
                    else
                    {
                        hi = mid;
                    }
                }

                return baseCount + lo;
            });
        }

        private int IndexOf(string value)
        {
            for (int i = 0; i < _values.Count; i++)
            {
                if (_values[i] == value)
                {
                    return i;
                }
            }

            return -1;
        }

        private int LastIndexOf(string value)
        {
            for (int i = _values.Count - 1; i >= 0; i--)
            {
                if (_values[i] == value)
                {
                    return i;
                }
            }

            return -1;
        }
    }

    // ── mix, switch, conditional ─────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>&lt;mix&gt;</c>: several ways to build one value, in stated proportions.
    /// </summary>
    /// <remarks>
    /// The same shape as a dealt text column — a case is dealt to the row from a deck at its
    /// population index — with one addition: each case gets a domain of its own, numbering its rows
    /// by their rank among the rows dealt that case, so a generator inside it is numbered within
    /// them. Without that, two cases drawing from the same pack would take the same values in the
    /// same order; with it, exact sub-percentages nest to any depth.
    /// </remarks>
    private Built BuildMix(string streamId, Mix mix, Domain domain)
    {
        IReadOnlyList<Case> cases = mix.Cases;
        string? flagName = TrimToNull(mix.Flag);

        if (cases.Count == 0)
        {
            Column empty = row => domain.PopIndexAt(row) is null ? null : "";
            Column flag = row => domain.PopIndexAt(row) is null ? null : "false";
            return new Built(empty, null, flagName, flagName is null ? null : flag);
        }

        double[] weights = Deck.PercentWeights(mix.Percent, cases.Count);
        // Inside a uniq the cases are dealt whole-run, and each case's rows are then numbered
        // 0 … q_c − 1 — the whole-run domain its own body deals over.
        Deck deck = domain.WholeRun is int span
            ? Deck.ForWholeRun(span, weights, _seed, streamId)
            : Deck.Of(weights, Permute.Key(_seed, streamId));

        (int V, long R)? DealtAt(int row)
        {
            int? r = domain.PopIndexAt(row);
            return r is null ? null : deck.RankAt(r.Value);
        }

        var resolvers = new List<Func<int, string>>();
        for (int c = 0; c < cases.Count; c++)
        {
            int index = c;
            var caseDomain = new Domain(
                row => DealtAt(row) is { } dealt && dealt.V == index ? (int)dealt.R : null,
                domain.WholeRun is null ? null : deck.Q[index]);
            resolvers.Add(CaseResolver(cases[c], streamId + "#c" + c, caseDomain));
        }

        Column column = row => DealtAt(row) is { } dealt ? resolvers[dealt.V](row) : null;

        if (flagName is null)
        {
            return new Built(column);
        }

        // The label reads the SAME deal the value does, so the two cannot disagree on any row —
        // that is the point of a ground-truth column.
        return new Built(column, null, flagName, row =>
            DealtAt(row) is { } dealt
                ? cases[dealt.V].Anomaly ? "true" : "false"
                : null);
    }

    /// <summary>A case body assembled from its pieces: literal text, a generator, or a nested mix.</summary>
    private Func<int, string> CaseResolver(Case caseSpec, string streamId, Domain domain)
    {
        var parts = new List<Column>();
        for (int p = 0; p < caseSpec.Parts.Count; p++)
        {
            CasePart part = caseSpec.Parts[p];
            if (part.Text is not null)
            {
                // `${{Name}}` in a case body reads the row the case is on, through the same
                // lookup the output line uses — so the two engines answer one question alike.
                string text = part.Text;
                parts.Add(row => Interpolate.Apply(text, _config.Inject, new StreamLookup(this, row)));
            }
            else if (part.Gen is not null)
            {
                parts.Add(BuildGen(streamId + "#p" + p, part.Gen, domain).Column);
            }
            else if (part.Mix is not null)
            {
                // A nested mix contributes its value only; `flag=` is a top-level idea.
                parts.Add(BuildMix(streamId + "#p" + p, part.Mix, domain).Column);
            }
            else
            {
                parts.Add(NestedSwitch(streamId + "#p" + p, part.SwitchSpec!, domain));
            }
        }

        return row =>
        {
            var result = new StringBuilder();
            foreach (Column part in parts)
            {
                result.Append(NullToEmpty(part(row)));
            }

            return result.ToString();
        };
    }

    private void BuildConditional(SequenceSpec spec)
    {
        // A branch with no subset of its own draws over every row, without the parent mask —
        // matching the reference, so a row inside the parent keeps the value it has without one.
        // `parent=` only decides, row by row below, whether any branch fires at all. Inside a uniq
        // such a branch is dealt whole-run over the run.
        bool wholeRun = IsUniqMember(spec.Name);
        Domain full = wholeRun ? new Domain(row => row, _count) : FullDomain;
        var branches = new List<Column>();
        var flagNames = new List<string?>();
        var flagColumns = new List<Column?>();
        for (int b = 0; b < spec.Branches!.Count; b++)
        {
            Domain domain = IfBranchDomain(spec, b, wholeRun, full);
            Built made = BuildGen(spec.Name + "#if" + b, spec.Branches[b].Gen, domain);
            branches.Add(made.Column);
            flagNames.Add(made.FlagName);
            flagColumns.Add(made.Flag);
        }

        // `parent=` is asked first, as the in-memory engine asks it: outside the parent's rows no
        // branch fires, so the value, the flags and the constant fields are all empty there.
        Func<int, bool>? keep = ParentFilter(spec);

        Put(spec.Name, row =>
        {
            if (keep is not null && !keep(row))
            {
                return null;
            }

            for (int b = 0; b < spec.Branches.Count; b++)
            {
                string? condition = spec.Branches[b].IfExpr;
                if (condition is null || Condition(condition, row))
                {
                    return branches[b](row);
                }
            }

            return null;
        });

        // A branch carrying anomaly_flag="NAME" mints the companion ground-truth column. It
        // answers over the SAME conditions: the row's flag comes from whichever branch produced
        // the row's value. A branch that did not declare this name answers "false" — not empty —
        // because the row IS covered and "no outlier" is the truth about it; a row no branch
        // matched gets null, masking the flag exactly like the value.
        var declared = new List<string>();
        foreach (string? name in flagNames)
        {
            string trimmed = (name ?? string.Empty).Trim();
            if (trimmed.Length != 0 && !declared.Contains(trimmed))
            {
                declared.Add(trimmed);
            }
        }

        foreach (string flagName in declared)
        {
            Put(flagName, row =>
            {
                if (keep is not null && !keep(row))
                {
                    return null;
                }

                for (int b = 0; b < spec.Branches.Count; b++)
                {
                    string? condition = spec.Branches[b].IfExpr;
                    if (condition is not null && !Condition(condition, row))
                    {
                        continue;
                    }

                    Column? flag = flagColumns[b];
                    if (flag is null || (flagNames[b] ?? string.Empty).Trim() != flagName)
                    {
                        return "false";
                    }

                    return flag(row) ?? "false";
                }

                return null;
            });
        }

        // A constant field is the same on every row of the parent's, whichever branch fired or
        // none, exactly as the in-memory engine fills it.
        foreach (ConstantField constant in spec.Constants ?? Array.Empty<ConstantField>())
        {
            string text = constant.Text;
            Put(spec.Name + "." + constant.Name, row => keep is not null && !keep(row) ? null : text);
        }
    }

    /// <summary>The rows branch <paramref name="b"/> of an <c>if=</c> sequence draws over.</summary>
    /// <remarks>
    /// A branch keyed on ONE value of a plain list takes that value's rows — the subset
    /// <c>parent="G.Male"</c> names — and draws over them, numbered by their rank in the subject's
    /// deck, as the in-memory engine numbers them. A share in any other branch needs the branch's
    /// rows counted in row order, which no engine can do a row at a time: refused, and the router
    /// sends it to memory. Every other branch draws over <paramref name="full"/>.
    /// </remarks>
    private Domain IfBranchDomain(SequenceSpec spec, int b, bool wholeRun, Domain full)
    {
        Branch branch = spec.Branches![b];
        if (BranchDerived.IsRowLocal(branch.Gen))
        {
            return full;
        }

        IfBranchKey.Key? key = !string.IsNullOrEmpty(spec.Parent)
            ? null
            : IfBranchKey.Of(
                spec.Branches,
                b,
                name => _parents.TryGetValue(name, out IParentCapable? p) ? p.Values : null,
                _columns.ContainsKey);
        if (key is not null && _parents.TryGetValue(key.On, out IParentCapable? subject))
        {
            string value = key.Value;
            Func<int, int?> rankAt = row => subject.ChildRankAt(row, value);
            if (!wholeRun)
            {
                return new Domain(rankAt);
            }

            DenseRanks? dense = subject.DenseOf(value);
            if (dense is null)
            {
                throw Unsupported(
                    $"a <uniq> member whose if= branch tests \"{key.On}\", whose rows cannot be "
                    + "numbered a row at a time",
                    spec.Name);
            }

            return DenseDomain(rankAt, dense);
        }

        if (IfBranchKey.GenCarriesPercent(branch.Gen))
        {
            string which = branch.IfExpr is null
                ? "the branch with no if="
                : $"the if= branch if=\"{branch.IfExpr}\"";
            throw Unsupported($"a percentage inside {which}", spec.Name);
        }

        return full;
    }

    /// <summary>A <c>&lt;switch&gt;</c> written inside a <c>&lt;case&gt;</c> — the nested form.</summary>
    /// <remarks>
    /// Every branch resolves over the SAME domain as the case it sits in. A branch's own rows are
    /// an intersection of two partitions — the enclosing branch's and the inner subject's — and
    /// there is no O(1) rank inside an intersection, which is what an exact share would need. So a
    /// nested branch that declares one is refused here and the router sends the config to the
    /// in-memory engine. A branch that declares none needs no rank: the row decides which branch
    /// answers, and both engines read the same row.
    /// </remarks>
    private Column NestedSwitch(string streamId, Switch sw, Domain domain)
    {
        var entries = new List<(IReadOnlyList<string> Keys, Func<int, string> Resolve)>();
        for (int e = 0; e < sw.Entries.Count; e++)
        {
            SwitchEntry entry = sw.Entries[e];
            if (CarriesPercent(entry.Value))
            {
                throw Unsupported(
                    $"a percentage inside <case is=\"{string.Join("|", entry.Keys)}\"> of a "
                    + $"nested <switch on=\"{sw.On}\">",
                    streamId);
            }

            entries.Add((entry.Keys, CaseResolver(entry.Value, $"{streamId}#sw{e}", domain)));
        }

        if (CarriesPercent(sw.Fallback))
        {
            throw Unsupported(
                $"a percentage inside <default> of a nested <switch on=\"{sw.On}\">", streamId);
        }

        Func<int, string>? fallback = sw.Fallback is null
            ? null
            : CaseResolver(sw.Fallback, $"{streamId}#swdef", domain);

        return row =>
        {
            string key = NullToEmpty(ValueAt(sw.On, row));
            foreach ((IReadOnlyList<string> keys, Func<int, string> resolve) in entries)
            {
                if (keys.Contains(key))
                {
                    return resolve(row);
                }
            }

            return fallback?.Invoke(row);
        };
    }

    /// <summary>The rows that chose one branch, numbered within themselves, or <c>null</c>.</summary>
    /// <remarks>
    /// Every branch used to get the whole run, which made a <c>&lt;mix percent="20,80"&gt;</c>
    /// inside <c>&lt;case is="Male"&gt;</c> apportion its 20% over ALL the rows; the ones that
    /// landed on female rows were then discarded. The subset was never out of reach — a branch of
    /// <c>&lt;switch on="Gender"&gt;</c> keyed <c>Male</c> wants exactly the domain
    /// <c>parent="Gender.Male"</c> already gets.
    /// <para>
    /// One key only. A multi-key entry (<c>US|CA|MX</c>) is the union of subsets, and ranks across
    /// a union do not compose from the per-value ranks — the interleaving is what decides them.
    /// Refused rather than approximated.
    /// </para>
    /// </remarks>
    private Domain? BranchDomain(string on, IReadOnlyList<string> keys, bool wholeRun, string name)
    {
        if (keys.Count != 1)
        {
            return null;
        }

        string key = keys[0];
        if (!_parents.TryGetValue(on, out IParentCapable? parent) || !parent.HasValue(key))
        {
            return null;
        }

        Func<int, int?> rankAt = row => parent.ChildRankAt(row, key);
        if (!wholeRun)
        {
            return new Domain(rankAt);
        }

        // Inside a uniq the branch is dealt whole-run over its rows, numbered densely.
        DenseRanks? dense = parent.DenseOf(key);
        if (dense is null)
        {
            throw Unsupported(
                $"a <uniq> member switched on \"{on}\", whose rows cannot be numbered a row at a time",
                name);
        }

        return DenseDomain(rankAt, dense);
    }

    /// <summary>Whether a column takes part in a config-level <c>&lt;uniq&gt;</c> group.</summary>
    private bool IsUniqMember(string name) =>
        _config.EnvUniqGroups.Any(group => group.Contains(name));

    /// <summary>Does this branch declare a share that the domain has to be right for?</summary>
    private static bool CarriesPercent(Case? body) =>
        body is not null && body.Parts.Any(part =>
            (part.Mix is not null && !string.IsNullOrWhiteSpace(part.Mix.Percent))
            || (part.Gen is not null
                && !string.IsNullOrWhiteSpace(part.Gen.Attr("percent"))));

    private void BuildSwitch(SequenceSpec spec)
    {
        Switch sw = spec.SwitchSpec!;
        bool wholeRun = IsUniqMember(spec.Name);
        Domain full = wholeRun ? new Domain(row => row, _count) : FullDomain;
        var entries = new List<Func<int, string>>();
        for (int e = 0; e < sw.Entries.Count; e++)
        {
            SwitchEntry entry = sw.Entries[e];
            Domain? domain = BranchDomain(sw.On, entry.Keys, wholeRun, spec.Name);
            if (domain is null && CarriesPercent(entry.Value))
            {
                // Cannot be resolved lazily over the right subset, and resolving it over the
                // wrong one is what this change exists to stop. Refuse, and the run falls back
                // to the in-memory engine, which can.
                throw Unsupported(
                    $"a percentage inside <case is=\"{string.Join("|", entry.Keys)}\"> of "
                    + $"<switch on=\"{sw.On}\">",
                    spec.Name);
            }

            entries.Add(CaseResolver(entry.Value, spec.Name + "#sw" + e, domain ?? full));
        }

        if (CarriesPercent(sw.Fallback))
        {
            // <default> holds the rows no entry matched — a complement, which IParentCapable
            // does not enumerate. Same refusal, same fallback.
            throw Unsupported(
                $"a percentage inside <default> of <switch on=\"{sw.On}\">", spec.Name);
        }

        Func<int, string>? fallback = sw.Fallback is null
            ? null
            : CaseResolver(sw.Fallback, spec.Name + "#swdef", full);

        Put(spec.Name, row =>
        {
            string key = NullToEmpty(ValueAt(sw.On, row));
            for (int e = 0; e < sw.Entries.Count; e++)
            {
                if (sw.Entries[e].Keys.Contains(key))
                {
                    return entries[e](row);
                }
            }

            return fallback?.Invoke(row);
        });
    }

    // ── distinct ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>&lt;distinct&gt;</c>: fields of one record that must not repeat each other.
    /// </summary>
    /// <remarks>
    /// Two independent draws from the same pool collide about as often as chance says they should,
    /// which reads as a bug in a record where a person cannot be their own manager. The repair is per
    /// row and needs nothing else: a colliding field redraws on a fresh stream until it differs, and
    /// every implementation redraws in the same order on the same streams.
    /// </remarks>
    private void ApplyDistinct(SequenceSpec spec, IReadOnlyDictionary<string, Column> fields)
    {
        if (spec.DistinctGroups is null)
        {
            return;
        }

        var groups = new List<List<string>>();
        foreach (IReadOnlyList<string> group in spec.DistinctGroups)
        {
            List<string> present = group.Where(fields.ContainsKey).ToList();
            if (present.Count >= 2)
            {
                groups.Add(present);
            }
        }

        if (groups.Count == 0)
        {
            return;
        }

        var genByField = spec.Fields!.ToDictionary(f => f.Name, f => f.Gen, StringComparer.Ordinal);

        // One row's repair, remembered: the fields of a row are asked for one after another, so a
        // single-entry memo turns N lookups into one repair rather than N.
        var repair = new RowRepair(row =>
        {
            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, Column> entry in fields)
            {
                values[entry.Key] = entry.Value(row);
            }

            foreach (List<string> group in groups)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (string fieldName in group)
                {
                    string? value = values[fieldName];
                    if (value is null)
                    {
                        // An inactive row, filtered out by its parent.
                        continue;
                    }

                    Gen? gen = genByField.GetValueOrDefault(fieldName);
                    int attempt = 0;
                    while (seen.Contains(value) && gen is not null)
                    {
                        attempt++;
                        if (attempt > DistinctFuse)
                        {
                            throw new InvalidOperationException(
                                $"stream mode: <distinct> in sequence \"{spec.Name}\": could not "
                                + $"find a value for field \"{fieldName}\" different from the "
                                + $"others after {DistinctFuse} attempts — its source likely has "
                                + "too few distinct values.");
                        }

                        string key = spec.Name + "." + fieldName + "#d" + attempt;
                        value = First(GenValues(gen, Seekable.Generator(_seed, key, row), null, row));
                    }

                    values[fieldName] = value;
                    seen.Add(value);
                }
            }

            return values;
        });

        foreach (string fieldName in groups.SelectMany(g => g).Distinct(StringComparer.Ordinal))
        {
            string captured = fieldName;
            Put(spec.Name + "." + fieldName, row => repair.At(row).GetValueOrDefault(captured));
        }
    }

    /// <summary>One row's repaired values, kept for as long as that row is the one being asked about.</summary>
    private sealed class RowRepair
    {
        private readonly Func<int, Dictionary<string, string?>> _compute;
        private int _cachedRow = -1;
        private Dictionary<string, string?> _cached = new(StringComparer.Ordinal);

        internal RowRepair(Func<int, Dictionary<string, string?>> compute) => _compute = compute;

        internal Dictionary<string, string?> At(int row)
        {
            if (row != _cachedRow)
            {
                _cached = _compute(row);
                _cachedRow = row;
            }

            return _cached;
        }
    }

    // ── uniq ─────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>uniq="true"</c>: no two records share the same combination.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The in-memory engine draws and then repairs collisions, which needs to see every row. Here the
    /// combination space is treated as a number instead: the fields are the digits of a mixed-radix
    /// counter, and the permutation turns row <c>i</c> into a distinct index in it. No two rows can
    /// collide because no two indices can, and nothing has to be remembered.
    /// </para>
    /// <para>
    /// The price is that the combinations come out uniform. Exact percentages and uniqueness at the
    /// same time need the whole column, so a percent-weighted uniq is refused here rather than
    /// quietly delivered as an even split.
    /// </para>
    /// </remarks>
    private void BuildUniq(SequenceSpec spec)
    {
        if (!_exactUniq)
        {
            // A group REARRANGES whole columns so each keeps its multiset — a promise about the
            // finished column, which no engine can keep a row at a time. This one could only
            // offer something else (a mixed-radix bijection over the combination space, uniform
            // over combinations, ignoring the values actually drawn), and one seed would then
            // mean two datasets. It says so instead. The router sends every uniq to the exact
            // engine; this is the backstop for a forced one.
            throw Unsupported("uniq (a whole-column rearrangement)", spec.Name);
        }

        if (!spec.IsCompound || spec.Fields!.Count == 0)
        {
            throw Unsupported("uniq on a simple sequence (a whole-column draw)", spec.Name);
        }

        if (TrimToNull(spec.Parent) is not null)
        {
            throw Unsupported("uniq combined with a parent", spec.Name);
        }

        BuildExactUniq(spec);
    }

    /// <summary>
    /// The exact-engine version: each column built to its declared shares, then verified distinct.
    /// </summary>
    /// <remarks>
    /// Where the streaming version trades exact percentages for uniqueness, this one keeps both — at
    /// the cost of a pass over the run to check, and a repair when the check finds collisions. See
    /// <see cref="ExactUniq"/> for why that stays affordable.
    /// </remarks>
    private void BuildExactUniq(SequenceSpec spec)
    {
        var fields = new List<ExactUniq.Field>();
        foreach (Field field in spec.Fields!)
        {
            Gen gen = field.Gen;
            if (gen.Type != "text")
            {
                throw Unsupported(
                    $"uniq field \"{field.Name}\" of type \"{gen.Type}\" (only text lists)",
                    spec.Name);
            }

            List<string> values = MemoryEngine
                .SplitText(gen.Attrs.GetValueOrDefault("value", ""))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (values.Count == 0)
            {
                throw Unsupported(
                    $"uniq field \"{field.Name}\" with an empty value list",
                    spec.Name);
            }

            fields.Add(new ExactUniq.Field(
                spec.Name + "." + field.Name,
                values,
                Deck.PercentWeights(gen.Attrs.GetValueOrDefault("percent"), values.Count)));
        }

        IReadOnlyDictionary<string, ExactUniq.Resolver> built = ExactUniq.Arrange(
            fields, _count, _seed, $"\"{spec.Name}\"", _baseDir ?? Path.GetTempPath(),
            _onProgress);
        foreach (KeyValuePair<string, ExactUniq.Resolver> entry in built)
        {
            ExactUniq.Resolver resolver = entry.Value;
            Put(entry.Key, row => resolver(row));
        }
    }

    // ── writing ──────────────────────────────────────────────────────────────────────────────

    private void Write(TextWriter output, int from, int to)
    {
        Fixtures fx = _config.Fixtures;
        IReadOnlyDictionary<string, Repeat.Spec> eachInfo = EachInfo();

        // Each record is rendered whole into `unit` and only then handed to the output, and so are
        // the opening and closing fixtures. A row can fail partway — a date pushed past year 9999,
        // a pool with no candidate — after its <before_block> or its first line was rendered, and
        // the output may be a pipe that is flushed on the way out of a failed run: what reaches it
        // must be the rows before the failing one, never the head of the failing one.
        var unit = new StringWriter(CultureInfo.InvariantCulture);
        StringBuilder text = unit.GetStringBuilder();

        if (from == 0)
        {
            Emit(unit, fx.Before, 0, eachInfo);
            output.Write(text);
            text.Clear();
        }

        // About one report per half-percent: cheap enough to leave on always.
        int reportEvery = Math.Max(1, (to - from) / 200);
        for (int row = from; row < to; row++)
        {
            if (_onProgress is not null && (row - from) % reportEvery == 0)
            {
                _onProgress("render", row - from, to - from);
            }

            // A split run reports its EARLIEST failing block, so once one before this block has
            // failed, the rest of this one is work for nobody.
            if (_superseded is not null && _superseded())
            {
                throw new FirstFailure.SupersededByEarlierRange();
            }

            // Before the row is written, not after: a row that fails its own config's claim
            // should not reach the file when the engine can still help it.
            Assertions.CheckRow(_config, ValueAt, _columns.ContainsKey, row);
            Emit(unit, fx.BeforeBlock, row, eachInfo);

            var active = new List<Line>();
            foreach (Line line in _config.Block)
            {
                // An each= line asks its if= of every element instead, with the element in scope.
                // A <group> decides its own if= as a whole.
                if (line.IfExpr is null || line.Each is not null || line.IsGroup || Condition(line.IfExpr, row))
                {
                    active.Add(line);
                }
            }

            // The OUTPUT lines, not the <line> ELEMENTS — see the note in the in-memory engine.
            // The two must agree byte for byte, so they count the same thing.
            var emitted = new List<string>();
            foreach (Line line in active)
            {
                emitted.AddRange(RenderLine(line, row, eachInfo));
            }

            for (int i = 0; i < emitted.Count; i++)
            {
                Emit(unit, fx.BeforeLine, row, eachInfo);
                unit.Write(emitted[i]);
                Emit(unit, fx.AfterLine, row, eachInfo);
                if (i < emitted.Count - 1)
                {
                    Emit(unit, fx.DelimiterLine, row, eachInfo);
                }
            }

            Emit(unit, fx.AfterBlock, row, eachInfo);
            // The delimiter after a record travels with it, as the reference's record chunk
            // carries it: a run stopped by the next row ends on the same bytes in every port.
            if (row < _count - 1)
            {
                Emit(unit, fx.DelimiterBlock, row, eachInfo);
            }

            output.Write(text);
            text.Clear();
        }

        if (to == _count)
        {
            Emit(unit, fx.After, _count - 1, eachInfo);
            output.Write(text);
            text.Clear();
        }

        // Said at the end as well as along the way: a phase a watcher sees CLOSE is a phase it
        // can tell from a stall. The sweep above reports every half-percent and so stops short.
        _onProgress?.Invoke("render", to - from, to - from);
    }

    private IReadOnlyDictionary<string, Repeat.Spec> EachInfo()
    {
        var result = new Dictionary<string, Repeat.Spec>(StringComparer.Ordinal);
        foreach (SequenceSpec spec in _config.Sequences)
        {
            if (spec.Gen is not null && Repeat.Parse(spec.Gen.Attrs) is { } repeat)
            {
                result[spec.Name] = repeat;
            }
        }

        return result;
    }

    private void Emit(
        TextWriter output, IReadOnlyList<Line> lines, int row,
        IReadOnlyDictionary<string, Repeat.Spec> eachInfo)
    {
        foreach (Line line in lines)
        {
            // Its if= is read on the row the fixture stands beside — see the in-memory engine.
            if (!line.IsGroup && line.Each is null && line.IfExpr is not null && !Condition(line.IfExpr, row))
            {
                continue;
            }

            // A fixture line is one output line, and RenderLine hands back the LINES.
            foreach (string text in RenderLine(line, row, eachInfo))
            {
                output.Write(text);
            }
        }
    }

    private IReadOnlyList<string> RenderLine(
        Line line, int row, IReadOnlyDictionary<string, Repeat.Spec> eachInfo)
    {
        // A per-row pool walks THIS row's table; a run-wide one the table every row shares.
        Each.Walked? Pool(string name) =>
            _rowPools.TryGetValue(name, out RowPoolAccess? own)
                ? Each.Walked.OfRow(own, row)
                : _poolTables.TryGetValue(name, out PoolTable? table) ? new Each.Walked(table, 0) : null;
        if (line.IsGroup)
        {
            return Each.RenderGroup(line, row, _config.Inject, eachInfo, Pool, new StreamLookup(this, row));
        }

        string? listName = TrimToNull(line.Each);
        if (listName is not null)
        {
            return Each.Render(line, listName, row, _config.Inject, eachInfo, Pool, new StreamLookup(this, row));
        }

        var text = new StringBuilder();
        foreach (DataPart part in line.Parts)
        {
            if (part.IfExpr is null || Condition(part.IfExpr, row))
            {
                text.Append(part.Text);
            }
        }

        return new[]
        {
            Interpolate.Apply(text.ToString(), _config.Inject, new StreamLookup(this, row)) + "\n",
        };
    }

    // ── row access ───────────────────────────────────────────────────────────────────────────

    /// <summary>One row's answer, kept whole so a reader never sees one row's number beside another's value.</summary>
    private sealed record LastRow(int Row, string? Value);

    private static Column RememberLastRow(Column column)
    {
        LastRow last = new(-1, null);
        return row =>
        {
            LastRow seen = Volatile.Read(ref last);
            if (seen.Row == row)
            {
                return seen.Value;
            }
            string? value = column(row);
            Volatile.Write(ref last, new LastRow(row, value));
            return value;
        };
    }

    /// <summary>
    /// The column, keeping its last <paramref name="window"/> rows — for a column an <c>http</c>
    /// sends as <c>in=</c>.
    /// </summary>
    /// <remarks>
    /// Row <c>i</c> lives in slot <c>i % window</c> until a row <c>window</c> away takes it; a
    /// batch and the ones read ahead of it are consecutive rows inside the window, so none pushes
    /// out another. Each slot holds one immutable record, so a reader on another thread sees a
    /// whole answer or misses.
    /// </remarks>
    private static Column RememberRows(Column column, int window)
    {
        var slots = new LastRow?[window];
        return row =>
        {
            int slot = row % window;
            LastRow? seen = Volatile.Read(ref slots[slot]);
            if (seen is not null && seen.Row == row)
            {
                return seen.Value;
            }

            string? value = column(row);
            Volatile.Write(ref slots[slot], new LastRow(row, value));
            return value;
        };
    }

    private string? ValueAt(string name, int row) =>
        _columns.TryGetValue(name, out Column? column) ? column(row) : null;

    private IReadOnlyList<string>? ListAt(string name, int row) =>
        _lists.TryGetValue(name, out Func<int, IReadOnlyList<string>>? items) ? items(row) : null;

    /// <summary>
    /// Is this row eligible to go missing? True when there is no <c>missing_when=</c>.
    /// </summary>
    /// <remarks>
    /// Handed to the in-memory engine's own test with this engine's lazy registry as the column
    /// reader, so the two cannot drift apart.
    /// </remarks>
    private bool MissingEligible(Imperfections.Missing missing, int row, string value) =>
        MemoryEngine.MissingRowEligible(
            missing.When, _columns.ContainsKey, ValueAt, row, value);

    private sealed class StreamLookup : Interpolate.ILookup, Evaluate.IScope
    {
        private readonly StreamEngine _engine;
        private readonly int _row;

        internal StreamLookup(StreamEngine engine, int row)
        {
            _engine = engine;
            _row = row;
        }

        public bool Has(string name) => _engine._columns.ContainsKey(name);

        public string Value(string name) => NullToEmpty(_engine.ValueAt(name, _row));

        public IReadOnlyList<string>? List(string name) => _engine.ListAt(name, _row);
    }

    private bool Condition(string expression, int row) =>
        Evaluate.AsCondition(expression, new StreamScope(this, row));

    private sealed class StreamScope : Evaluate.IScope
    {
        private readonly StreamEngine _engine;
        private readonly int _row;

        internal StreamScope(StreamEngine engine, int row)
        {
            _engine = engine;
            _row = row;
        }

        public bool Has(string name) => _engine._columns.ContainsKey(name);

        public string Value(string name) => NullToEmpty(_engine.ValueAt(name, _row));

        public IReadOnlyList<string>? List(string name) => _engine.ListAt(name, _row);
    }

    // ── modifiers ────────────────────────────────────────────────────────────────────────────

    /// <summary>The per-row passes an inline-built value still needs: outliers, blanks, formatting.</summary>
    private delegate string? Modifier(int row, string? value, int element);

    private Modifier? ModifierFor(
        string streamId, IReadOnlyDictionary<string, string> attrs, int elementDraws)
    {
        Imperfections.Anomaly? anomaly = Imperfections.ParseAnomaly(attrs);
        Imperfections.Missing? missing = Imperfections.ParseMissing(attrs);
        bool hasAnomaly = anomaly is { Probability: > 0 };
        bool hasMissing = missing is { Probability: > 0 };
        string? mask = attrs.GetValueOrDefault("mask");
        string? caseName = attrs.GetValueOrDefault("case");
        bool hasFormat = mask is not null
            || (caseName is not null && Transforms.IsCaseTransform(caseName));

        if (!hasAnomaly && !hasMissing && !hasFormat)
        {
            return null;
        }

        return (row, value, element) =>
        {
            if (value is null)
            {
                return null;
            }

            string result = value;
            // Each modifier draws on a stream of its own, so adding one never disturbs the values.
            // With `repeat` a row needs one draw per element, so the row's draws are pulled at once
            // and indexed — asking for one draw and asking for the first of many give the same
            // number.
            if (hasAnomaly
                && Seekable.Uniforms(_seed, streamId + "#anom", row, elementDraws)[element]
                    < anomaly!.Value.Probability)
            {
                result = Imperfections.SpikeOf(result, anomaly.Value.Factor) ?? result;
            }

            // The eligibility test comes BEFORE the draw and reads the SPIKED value, both
            // exactly as the in-memory pass does — see `ApplyMissing`.
            if (hasMissing
                && MissingEligible(missing!.Value, row, result)
                && Seekable.Uniforms(_seed, streamId + "#miss", row, elementDraws)[element]
                    < missing.Value.Probability)
            {
                result = missing.Value.Token;
            }

            if (mask is not null)
            {
                result = Mask.Apply(mask, result);
            }

            if (caseName is not null && Transforms.IsCaseTransform(caseName))
            {
                result = Transforms.ApplyCase(caseName, result);
            }

            return result;
        };
    }

    private static Column Wrap(Modifier? mod, Column column) =>
        mod is null ? column : row => mod(row, column(row), 0);

    // ── small helpers ────────────────────────────────────────────────────────────────────────

    private string? LocaleOf(IReadOnlyDictionary<string, string> attrs)
    {
        string? local = attrs.GetValueOrDefault("local");
        return string.IsNullOrWhiteSpace(local) ? _config.Locale : local;
    }

    private static string First(IReadOnlyList<string> values) =>
        values.Count == 0 ? "" : values[0];

    private static long LongAttr(string? raw, long fallback) =>
        string.IsNullOrWhiteSpace(raw)
            ? fallback
            : long.Parse(raw.Trim(), CultureInfo.InvariantCulture);

    private static string NullToEmpty(string? value) => value ?? "";

    private static string? TrimToNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
