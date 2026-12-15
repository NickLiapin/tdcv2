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

    /// <summary>What a column has to expose to be a parent: its values, quotas, and a child's rank.</summary>
    private interface IParentCapable
    {
        bool HasValue(string value);

        int QuotaOf(string value);

        /// <summary>The child's position among the rows this parent value selected, or <c>null</c>.</summary>
        int? ChildRankAt(int row, string value);
    }

    /// <summary>The rows a sequence applies to: how many, and where a given row sits among them.</summary>
    private readonly record struct Domain(int Size, Func<int, int?> PopIndexAt);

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

        var resolvers = new List<ExactUniq.Resolver>(members.Count);
        foreach (string name in members)
        {
            Column column = _columns[name];
            resolvers.Add(row => column(row) ?? string.Empty);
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

        Func<int, string>? blockOf = null;
        if (keyed.Count > 0)
        {
            // Any injective key groups the same rows; the separator cannot appear in a value.
            blockOf = row => string.Join(
                ExactUniq.Join, keyed.Select(column => column(row) ?? string.Empty));
        }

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
            Put(name, row => resolver(row));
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
                Column field = BuildGen(fieldId, item.Field.Gen, domain).Column;
                Put(fieldId, field);
                witness ??= field;
                continue;
            }

            parts.Add(BuildGen($"{spec.Name}#p{unnamed++}", item.Gen!, domain).Column);
        }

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
        foreach (Field field in spec.Fields!)
        {
            // A field's column only: the fields of a compound are parts of one thing, and a
            // `parent=` or an `anomaly_flag=` pointing at one is not something the reference offers.
            Built built = BuildGen(spec.Name + "." + field.Name, field.Gen, domain);
            Put(spec.Name + "." + field.Name, built.Column);
            fields[field.Name] = built.Column;
        }

        ApplyDistinct(spec, fields);
    }

    /// <summary>
    /// The rows a sequence covers.
    /// </summary>
    /// <remarks>
    /// A child of <c>parent="Gender.Male"</c> exists only on the male rows, and its own draws are
    /// numbered within that subset — otherwise the values it produces would depend on how many rows
    /// the parent happened to give it, which is not knowable one row at a time.
    /// </remarks>
    private Domain DomainOf(SequenceSpec spec)
    {
        string? reference = TrimToNull(spec.Parent);
        if (reference is null)
        {
            return new Domain(_count, row => row);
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

        return new Domain(
            parent.QuotaOf(parentValue), row => parent.ChildRankAt(row, parentValue));
    }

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
        if (type == "template" && WholeColumnPack(gen))
        {
            // …unless this engine can plan the body over the column itself, which it now can:
            // the body's own sequences are built by a nested engine at the COLUMN's count, so
            // the share is apportioned over the column and each row mapped into it, exactly as
            // a top-level `percent=` sequence has always been.
            Built? planned = WholeColumnPackBody(gen, streamId);
            if (planned is not null)
            {
                return planned;
            }

            throw new UnsupportedHere(
                $"a pack generator (\"{streamId}\") whose value is apportioned across the whole "
                + "column cannot be resolved one row at a time — every row would take the largest "
                + "share; the in-memory engine handles it (run without a forced streaming engine)");
        }

        // An empty subset — a parent value with no rows of its own. Always inactive.
        if (domain.Size == 0)
        {
            return new Built(_ => null);
        }

        string? weightColumn = type == "file" ? TrimToNull(attrs.GetValueOrDefault("weight")) : null;
        if (weightColumn is not null && TrimToNull(attrs.GetValueOrDefault("row")) is not null)
        {
            throw new UnsupportedHere(
                "weight= combined with row= needs an exact quota over the whole file; the in-memory "
                + "engine handles it (run without a forced streaming engine)");
        }

        FileGen.Weighted? weightedPack = WeightedTemplatePack(gen);

        Repeat.Spec? repeat = Repeat.Parse(attrs);
        Modifier? mod = ModifierFor(streamId, attrs, repeat is { } rs ? rs.Max : 1);

        // The lengths of a repeating cell are themselves an exact quota, planned before any value
        // exists so a row's slice follows from its own position rather than from its predecessors.
        RepeatPlan? repeatPlan = repeat is { } spec2
            ? PlanRepeat(spec2, domain.Size, streamId)
            : null;
        int repeatKey = Permute.Key(_seed, streamId + "#replen");
        Func<int, int?> repeatPosAt = row =>
        {
            int? r = domain.PopIndexAt(row);
            return r is null ? null : Permute.Apply(r.Value, domain.Size, repeatKey);
        };

        // order="sequential": row r takes element r mod N. Index-based, so it needs no draw.
        if ((type == "text" || type == "file")
            && attrs.GetValueOrDefault("order") == "sequential"
            && weightColumn is null)
        {
            IReadOnlyList<string> list = type == "file"
                ? FileGen.Load(attrs, _baseDir, _packs.DataRoots)
                : MemoryEngine.SplitText(attrs.GetValueOrDefault("value", ""));
            bool cycle = attrs.GetValueOrDefault("cycle") != "false";
            // A fixed `repeat="N"` walks N values per row, element k of row r taking source index
            // r*N+k. Only a fixed one reaches here; a ranged repeat has no stride and the
            // validator refuses it.
            Repeat.Spec? walk = Repeat.Parse(attrs);
            if (walk is { } fixedWalk && fixedWalk.Min == fixedWalk.Max)
            {
                return InlineBuilt(mod, row =>
                {
                    int? r = domain.PopIndexAt(row);
                    return r is null
                        ? null
                        : Repeat.Join(
                            MemoryEngine.SequentialRow(list, r.Value, fixedWalk.Max, cycle),
                            fixedWalk);
                }, streamId, gen, domain);
            }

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

        // `sample="exact"` on a quantile read: the row's point on the sorted sample comes from a
        // scatter over the WHOLE column, so it cannot go down the generic per-row path, which is
        // handed a count of one and would give every row the median. The file is read and sorted
        // ONCE, here, so a run of any length costs the sample and nothing more.
        if (type == "file" && Quantile.IsQuantile(attrs) && Quantile.IsExactSample(attrs))
        {
            var quantileSource = Quantile.Read(
                FileGen.Load(attrs, _baseDir, _packs.DataRoots),
                (attrs.GetValueOrDefault("src") ?? "").Trim());
            int quantileDecimals = Quantile.DecimalsFor(attrs, quantileSource);
            int sweepKey = Permute.Key(_seed, streamId);
            return InlineBuilt(mod, row =>
            {
                int? r = domain.PopIndexAt(row);
                // Over the rows this column HAS, which for a filtered one is its domain rather
                // than the run — the same count the in-memory engine sweeps.
                return r is null
                    ? null
                    : Quantile.ExactAt(
                        quantileSource, quantileDecimals, domain.Size, sweepKey, r.Value);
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

        // An exact quota: text, a weighted file column, a weighted pack — and now a PLAIN pack
        // or a PLAIN file list, in equal shares, exactly as a plain text list. A per-row pick
        // left every value's count to chance, and inside a <uniq> that chance decided whether
        // the run collects. A quantile read is a distribution, not a bag, and keeps its path.
        IReadOnlyList<string>? plainList = PlainList(gen, weightColumn is not null);
        if (type == "text" || weightColumn is not null || weightedPack is not null
            || plainList is not null)
        {
            IReadOnlyList<string> values;
            double[] percents;
            if (weightColumn is not null)
            {
                FileGen.Weighted weighted =
                    FileGen.LoadWeighted(attrs, _baseDir, _packs.DataRoots)!;
                values = weighted.Values;
                percents = weighted.Percents;
            }
            else if (weightedPack is not null)
            {
                values = weightedPack.Values;
                percents = weightedPack.Percents;
            }
            else if (plainList is not null)
            {
                values = plainList;
                percents = Evenly(plainList.Count);
            }
            else
            {
                values = MemoryEngine.SplitText(attrs.GetValueOrDefault("value", ""));
                string? percentAttr = attrs.GetValueOrDefault("percent");
                percents = !string.IsNullOrEmpty(percentAttr)
                    ? PercentMask.Expand(percentAttr, values.Count)
                    : Evenly(values.Count);
            }

            return QuotaColumn(
                streamId, values, percents, domain, repeat, repeatPlan, repeatPosAt, mod, attrs);
        }

        // `length="2,10-12" percent="85,15"`: which length group a row gets is an exact quota over
        // the column, so it cannot come from the row's own draw — an apportionment over a single
        // cell always awards it to the largest share, turning 85/15 into 100/0. Plan the groups,
        // map the row into one, and let the digits still come from its own seekable draw.
        IReadOnlyList<NumberGen.LengthChoice>? lengthChoices =
            NumberGen.WeightedLengthChoices(attrs);
        if (lengthChoices is not null)
        {
            double[] percents =
                PercentMask.Expand(attrs.GetValueOrDefault("percent", ""), lengthChoices.Count);
            int[] cumHi = Cumulative(
                Hamilton.CountsPerValue(
                    domain.Size, percents, Prng.Prng.Create(_seed + "|" + streamId + "|lenpct")));
            int key = Permute.Key(_seed, streamId + "#lenpct");
            return InlineBuilt(mod, row =>
            {
                int? r = domain.PopIndexAt(row);
                if (r is null)
                {
                    return null;
                }

                NumberGen.LengthChoice group =
                    lengthChoices[RunFor(cumHi, Permute.Apply(r.Value, domain.Size, key))];
                var pinned = new Gen(type, NumberGen.PinLength(attrs, group));
                return First(GenValues(pinned, Seekable.Generator(_seed, streamId, row), null, row, streamId));
            }, streamId, gen, domain);
        }

        // With `repeat`, each element of the cell is an independent draw on a stream of its own, so
        // the cell is reproducible without the row ever knowing what its neighbours produced.
        if (repeat is { } r2)
        {
            var single = new Gen(type, Repeat.Without(attrs));
            RepeatPlan plan = repeatPlan!;
            Column column = row =>
            {
                int? p = repeatPosAt(row);
                if (p is null)
                {
                    return null;
                }

                var parts = new List<string>();
                for (int k = 0; k < plan.LengthAt(p.Value); k++)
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
                int? p = repeatPosAt(row);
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
                for (int k = 0; k < plan.LengthAt(p.Value); k++)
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

        bool inline = InlineTypes.Contains(gen.Type);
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
                bool numeric = double.TryParse(
                        before.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture,
                        out double v)
                    && !double.IsNaN(v) && !double.IsInfinity(v);
                bool spikedHere =
                    Seekable.Uniforms(_seed, streamId + "#anom", row, 1)[0] < p && numeric;
                if (missing is { } m)
                {
                    // The condition reads the value the blanking pass would see — after the
                    // spike, exactly as the in-memory pass does. A cell `missing=` blanked has
                    // no spike left to label.
                    string value = spikedHere
                        ? Imperfections.Spike(before, anomaly.Value.Factor)
                        : before;
                    if (MissingEligible(m, row, value)
                        && Seekable.Uniforms(_seed, streamId + "#miss", row, 1)[0] < m.Probability)
                    {
                        return "false";
                    }
                }

                return spikedHere ? "true" : "false";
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

        return Repeat.Build(
            repeat.Value, 1, prng,
            slots => MemoryEngine.Finish(
                MemoryEngine.Generate(gen, slots, prng, ctx, null, _ => row),
                gen.Attrs, prng, new bool[slots], null, ctx, _ => row));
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
        return entry.Weighted ? new FileGen.Weighted(entry.Values, entry.Percents!) : null;
    }

    /// <summary>
    /// A <c>&lt;gen type="template"&gt;</c> pointing at a pack GENERATOR that has to see the whole
    /// column.
    /// </summary>
    /// <remarks>
    /// A weighted LIST is not one of these: this engine lays a list's quota out by row index in
    /// <see cref="QuotaColumn"/> without ever holding the column. What it cannot do is run a pack
    /// BODY to a quota, because the body is handed a count and computes its own apportionment from
    /// it.
    /// </remarks>
    /// <summary>A share-declaring pack body, built here over the column rather than refused.</summary>
    /// <remarks>
    /// A nested engine over the body's own sequences, at this column's count and under a seed
    /// salted with this column's name — the same seed the in-memory engine gives the body, so the
    /// two assemble the same rows. Null for the one shape still left to memory: a body carrying
    /// its own <c>&lt;valid&gt;</c>, where rejecting a row and redrawing it is a whole-column
    /// decision with no lazy form yet.
    /// </remarks>
    private Built? WholeColumnPackBody(Gen gen, string streamId)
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
        if (source is null || (!source.Contains("<sequence") && !source.Contains("<data")))
        {
            return null;
        }

        Parser.ConfigBuilder.PackGenerator body = Parser.ConfigBuilder.ParsePackBody(source);
        if (body.Validate is not null)
        {
            return null;
        }

        var inner = new StreamEngine(
            _config.WithSeed(_seed + "|" + streamId).WithSequences(body.Sequences),
            _packs,
            _nowMillis,
            _baseDir,
            false,
            null);
        inner.BuildColumns();
        string output = body.Output;
        string inject = _config.Inject;
        return new Built(row => Interpolate.Apply(output, inject, new BodyLookup(inner, row)));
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
    /// A column whose values are apportioned exactly, resolved one row at a time.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The counts are computed once — the same apportionment the in-memory engine uses — and laid out
    /// as contiguous runs of slots. A row asks the permutation which slot it owns and looks up the
    /// run that contains it. No row needs to know about any other, and the totals still come out
    /// exactly as declared.
    /// </para>
    /// <para>
    /// With <c>repeat=</c> the quota is planned over ELEMENTS rather than rows, because a row holding
    /// three values consumes three of them.
    /// </para>
    /// </remarks>
    private Built QuotaColumn(
        string streamId, IReadOnlyList<string> values, double[] percents, Domain domain,
        Repeat.Spec? repeat, RepeatPlan? repeatPlan, Func<int, int?> repeatPosAt, Modifier? mod,
        IReadOnlyDictionary<string, string> attrs)
    {
        int slotCount = repeatPlan?.TotalSlots ?? domain.Size;
        int[] counts = Hamilton.CountsPerValue(
            slotCount, percents, Prng.Prng.Create(_seed + "|" + streamId + "|pct"));
        int[] cumHi = Cumulative(counts);
        int key = Permute.Key(_seed, streamId);

        // The slot a row's k-th element owns, or null when the row is filtered out.
        int? SlotAt(int row, int k)
        {
            if (repeatPlan is null)
            {
                int? r = domain.PopIndexAt(row);
                return r is null ? null : Permute.Apply(r.Value, slotCount, key);
            }

            int? p = repeatPosAt(row);
            return p is null
                ? null
                : Permute.Apply(repeatPlan.SlotStartAt(p.Value) + k, slotCount, key);
        }

        Column column;
        if (repeat is { } r2)
        {
            column = row =>
            {
                int? p = repeatPosAt(row);
                if (p is null)
                {
                    return null;
                }

                int keep = repeatPlan!.LengthAt(p.Value);
                var parts = new List<string>();

                // `distinct` cannot read a pre-laid-out slot — a row that must not repeat itself
                // has to CHOOSE. One uniform per pick off the row's own `#dist` stream, budgeted
                // at the maximum length, so the row still resolves alone and the in-memory
                // engine lands on the same values.
                if (r2.Distinct)
                {
                    double[] draws =
                        Seekable.Uniforms(_seed, streamId + "#dist", row, r2.Max);
                    int at = 0;
                    List<string> picked = Repeat.DrawDistinct(
                        values,
                        percents,
                        keep,
                        () => at < draws.Length ? draws[at++] : 1.0,
                        "the value list");
                    for (int k = 0; k < picked.Count; k++)
                    {
                        string raw = picked[k];
                        parts.Add(mod is null ? raw : NullToEmpty(mod(row, raw, k)));
                    }

                    return Repeat.Join(parts, r2);
                }

                for (int k = 0; k < keep; k++)
                {
                    int? slot = SlotAt(row, k);
                    string raw = slot is null ? "" : values[RunFor(cumHi, slot.Value)];
                    parts.Add(mod is null ? raw : NullToEmpty(mod(row, raw, k)));
                }

                return Repeat.Join(parts, r2);
            };
        }
        else
        {
            column = Wrap(mod, row =>
            {
                int? slot = SlotAt(row, 0);
                return slot is null ? null : values[RunFor(cumHi, slot.Value)];
            });
        }

        // A finite set of values with known quotas is exactly what a child can filter on — unless
        // the cell holds a LIST, in which case parent="Name.value" has nothing coherent to match.
        bool repeating = repeat is not null;
        var parent = new QuotaParent(values, counts, cumHi, repeating, SlotAt);

        // The anomaly_flag beside an exactly-apportioned column. This path used to publish no
        // flag at all, so a declared anomaly_flag="Bad" registered nothing and ${{Bad}} reached
        // the output as its own literal text — a column of ${{Bad}} in the data, from a config
        // the in-memory engine renders correctly. The value and the anomaly draw are both
        // functions of the row here, so the flag is computable one row at a time.
        string? flagName = AnomalyFlagName(attrs);
        Imperfections.Anomaly? parsed = Imperfections.ParseAnomaly(attrs);
        if (flagName is null || parsed is not { } anomaly)
        {
            return new Built(column, parent, null, null);
        }

        int elementDraws = repeat is { } rs ? Math.Max(rs.Max, 1) : 1;

        // What HAPPENED, not what was selected: anomaly multiplies a number and leaves anything
        // else alone, so a selected word is not an outlier and must not be marked.
        bool SpikedAt(int row, int k)
        {
            int? slot = SlotAt(row, k);
            if (slot is null)
            {
                return false;
            }

            string raw = values[RunFor(cumHi, slot.Value)];
            double[] draws = Seekable.Uniforms(_seed, streamId + "#anom", row, elementDraws);
            double drawn = k < draws.Length ? draws[k] : 1.0;
            return drawn < anomaly.Probability && Imperfections.IsSpikeable(raw);
        }

        string? Flag(int row)
        {
            if (repeat is not { } r3)
            {
                return SlotAt(row, 0) is null ? null : SpikedAt(row, 0) ? "true" : "false";
            }

            int? p = repeatPosAt(row);
            if (p is null)
            {
                return null;
            }

            // With repeat the flag is a LIST parallel to the values: one boolean could not say
            // which element of the batch was the one that spiked.
            var parts = new List<string>();
            for (int k = 0; k < repeatPlan!.LengthAt(p.Value); k++)
            {
                parts.Add(SpikedAt(row, k) ? "true" : "false");
            }

            return Repeat.Join(parts, r3);
        }

        return new Built(column, parent, flagName, Flag);
    }

    private sealed class QuotaParent : IParentCapable
    {
        private readonly IReadOnlyList<string> _values;
        private readonly int[] _counts;
        private readonly int[] _cumHi;
        private readonly bool _repeating;
        private readonly Func<int, int, int?> _slotAt;

        internal QuotaParent(
            IReadOnlyList<string> values, int[] counts, int[] cumHi, bool repeating,
            Func<int, int, int?> slotAt)
        {
            _values = values;
            _counts = counts;
            _cumHi = cumHi;
            _repeating = repeating;
            _slotAt = slotAt;
        }

        public bool HasValue(string value) => !_repeating && _values.Contains(value);

        public int QuotaOf(string value)
        {
            int i = IndexOf(value);
            return i < 0 ? 0 : _counts[i];
        }

        public int? ChildRankAt(int row, string value)
        {
            int? slot = _slotAt(row, 0);
            int i = IndexOf(value);
            if (slot is null || i < 0)
            {
                return null;
            }

            int lo = i == 0 ? 0 : _cumHi[i - 1];
            // Its rank inside the run is its position among the rows that share this value.
            return slot.Value >= lo && slot.Value < _cumHi[i] ? slot.Value - lo : null;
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
    }

    // ── mix, switch, conditional ─────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>&lt;mix&gt;</c>: several ways to build one value, in stated proportions.
    /// </summary>
    /// <remarks>
    /// The same shape as a weighted text column — the shares are apportioned over the run and the
    /// row's slot decides its case — with one addition: each case gets a domain of its own, so a
    /// generator inside it is numbered within the rows that chose that case. Without that, two cases
    /// drawing from the same pack would take the same values in the same order.
    /// </remarks>
    private Built BuildMix(string streamId, Mix mix, Domain domain)
    {
        IReadOnlyList<Case> cases = mix.Cases;
        string? flagName = TrimToNull(mix.Flag);

        if (domain.Size == 0 || cases.Count == 0)
        {
            Column empty = row => domain.PopIndexAt(row) is null ? null : "";
            Column flag = row => domain.PopIndexAt(row) is null ? null : "false";
            return new Built(empty, null, flagName, flagName is null ? null : flag);
        }

        double[] percents = !string.IsNullOrEmpty(mix.Percent)
            ? PercentMask.Expand(mix.Percent, cases.Count)
            : Evenly(cases.Count);
        int[] counts = Hamilton.CountsPerValue(
            domain.Size, percents, Prng.Prng.Create(_seed + "|" + streamId + "|pct"));
        int[] cumHi = Cumulative(counts);
        int key = Permute.Key(_seed, streamId);

        int? SlotAt(int row)
        {
            int? r = domain.PopIndexAt(row);
            return r is null ? null : Permute.Apply(r.Value, domain.Size, key);
        }

        var resolvers = new List<Func<int, string>>();
        for (int c = 0; c < cases.Count; c++)
        {
            int index = c;
            int lo = index == 0 ? 0 : cumHi[index - 1];
            var caseDomain = new Domain(
                counts[index],
                row =>
                {
                    int? slot = SlotAt(row);
                    return slot is not null && slot >= lo && slot < cumHi[index]
                        ? slot - lo
                        : null;
                });
            resolvers.Add(CaseResolver(cases[c], streamId + "#c" + c, caseDomain));
        }

        Column column = row =>
        {
            int? slot = SlotAt(row);
            return slot is null ? null : resolvers[RunFor(cumHi, slot.Value)](row);
        };

        if (flagName is null)
        {
            return new Built(column);
        }

        return new Built(column, null, flagName, row =>
        {
            int? slot = SlotAt(row);
            return slot is null
                ? null
                : cases[RunFor(cumHi, slot.Value)].Anomaly ? "true" : "false";
        });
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
        // Each branch draws over every row, without the parent mask — matching the reference, so
        // a row inside the parent keeps the value it has without one. `parent=` only decides,
        // row by row below, whether any branch fires at all.
        var full = new Domain(_count, row => row);
        var branches = new List<Column>();
        var flagNames = new List<string?>();
        var flagColumns = new List<Column?>();
        for (int b = 0; b < spec.Branches!.Count; b++)
        {
            Built made = BuildGen(spec.Name + "#if" + b, spec.Branches[b].Gen, full);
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
    private Domain? BranchDomain(string on, IReadOnlyList<string> keys)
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

        return new Domain(parent.QuotaOf(key), row => parent.ChildRankAt(row, key));
    }

    /// <summary>Does this branch declare a share that the domain has to be right for?</summary>
    private static bool CarriesPercent(Case? body) =>
        body is not null && body.Parts.Any(part =>
            (part.Mix is not null && !string.IsNullOrWhiteSpace(part.Mix.Percent))
            || (part.Gen is not null
                && !string.IsNullOrWhiteSpace(part.Gen.Attr("percent"))));

    private void BuildSwitch(SequenceSpec spec)
    {
        Switch sw = spec.SwitchSpec!;
        var full = new Domain(_count, row => row);
        var entries = new List<Func<int, string>>();
        for (int e = 0; e < sw.Entries.Count; e++)
        {
            SwitchEntry entry = sw.Entries[e];
            Domain? domain = BranchDomain(sw.On, entry.Keys);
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

            string? percentAttr = gen.Attrs.GetValueOrDefault("percent");
            double[] percents = !string.IsNullOrEmpty(percentAttr)
                ? PercentMask.Expand(percentAttr, values.Count)
                : Evenly(values.Count);
            fields.Add(new ExactUniq.Field(spec.Name + "." + field.Name, values, percents));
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

    // ── repeat planning ──────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Where each row's values sit in one flat run of slots.
    /// </summary>
    /// <remarks>
    /// The lengths are an exact quota decided before any value exists, so a row's slice follows from
    /// its own position rather than from a running total over the rows before it. That is what lets
    /// this engine answer row nine million without having built the first eight.
    /// </remarks>
    private sealed class RepeatPlan
    {
        private readonly Repeat.Spec _spec;
        private readonly int[] _rowCumLo;
        private readonly int[] _slotOffset;

        internal RepeatPlan(Repeat.Spec spec, int totalSlots, int[] rowCumLo, int[] slotOffset)
        {
            _spec = spec;
            TotalSlots = totalSlots;
            _rowCumLo = rowCumLo;
            _slotOffset = slotOffset;
        }

        internal int TotalSlots { get; }

        /// <summary>How many values the row at permuted position <c>p</c> keeps.</summary>
        internal int LengthAt(int p) => _spec.Min + GroupOf(p);

        /// <summary>The first slot the row at permuted position <c>p</c> owns.</summary>
        internal int SlotStartAt(int p)
        {
            int j = GroupOf(p);
            return _slotOffset[j] + ((p - _rowCumLo[j]) * (_spec.Min + j));
        }

        private int GroupOf(int p)
        {
            int lo = 0;
            int hi = _rowCumLo.Length - 1;
            while (lo < hi)
            {
                int mid = (int)(((uint)(lo + hi + 1)) >> 1);
                if (p >= _rowCumLo[mid])
                {
                    lo = mid;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            return lo;
        }
    }

    private RepeatPlan PlanRepeat(Repeat.Spec spec, int rowCount, string streamId)
    {
        int groups = spec.Max - spec.Min + 1;
        // `lengths=` when the config declared a shape for the fan-out, an even split otherwise.
        double[] percents = Repeat.LengthPercents(spec);
        int[] counts = Hamilton.CountsPerValue(
            rowCount, percents, Prng.Prng.Create(_seed + "|" + streamId + "|replen"));

        var rowCumLo = new int[groups];
        var slotOffset = new int[groups];
        int rowAcc = 0;
        int slotAcc = 0;
        for (int j = 0; j < groups; j++)
        {
            rowCumLo[j] = rowAcc;
            slotOffset[j] = slotAcc;
            int c = j < counts.Length ? counts[j] : 0;
            rowAcc += c;
            slotAcc += c * (spec.Min + j);
        }

        return new RepeatPlan(spec, slotAcc, rowCumLo, slotOffset);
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
                result = Imperfections.Spike(result, anomaly.Value.Factor);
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

    /// <summary>Which run of the cumulative bounds holds this slot — binary search, for wide columns.</summary>
    private static int RunFor(int[] cumHi, int slot)
    {
        int lo = 0;
        int hi = cumHi.Length - 1;
        while (lo < hi)
        {
            int mid = (int)(((uint)(lo + hi)) >> 1);
            if (slot < cumHi[mid])
            {
                hi = mid;
            }
            else
            {
                lo = mid + 1;
            }
        }

        return lo;
    }

    private static int[] Cumulative(int[] counts)
    {
        var result = new int[counts.Length];
        int acc = 0;
        for (int i = 0; i < counts.Length; i++)
        {
            acc += counts[i];
            result[i] = acc;
        }

        return result;
    }

    private string? LocaleOf(IReadOnlyDictionary<string, string> attrs)
    {
        string? local = attrs.GetValueOrDefault("local");
        return string.IsNullOrWhiteSpace(local) ? _config.Locale : local;
    }

    private static double[] Evenly(int n)
    {
        var result = new double[n];
        Array.Fill(result, 100.0 / n);
        return result;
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
