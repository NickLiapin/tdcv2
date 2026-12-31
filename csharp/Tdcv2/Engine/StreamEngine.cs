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

    /// <summary>
    /// One generator's contribution: its column, whether a child may filter on it, its flag, what
    /// reads the elements of a row when a row of it can hold a list, what answers the date a row was
    /// printed from when a row of it can be one (<see cref="Instants"/>), what a deck chose for a row
    /// before its value was drawn: the case of a mix, the length group of a number, the length of a
    /// list, what the elements of the cell were dealt beside that (<see cref="HeldElements"/>), and
    /// what each part of a row's cell was dealt, for a mix and a switch (<see cref="DealtParts"/>).
    /// </summary>
    internal sealed record Built(
        Column Column, ParentCapable? Parent = null, string? FlagName = null, Column? Flag = null,
        Func<int, IReadOnlyList<string>>? Items = null, Func<int, long?>? Dates = null,
        Func<int, int?>? PickAt = null, Func<int, IReadOnlyList<DealtPart>?>? DealtAt = null,
        Func<int, IReadOnlyList<HeldElement>?>? HeldAt = null);

    /// <summary>The elements of a row that holds no value.</summary>
    private static readonly IReadOnlyList<string> NoElements = Array.Empty<string>();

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
    internal static UnsupportedHere Unsupported(string feature, string name) =>
        new(
            $"stream mode: {feature} (\"{name}\") is not supported yet — "
                + "use mode=\"disk\" instead (the router then picks an engine that can), or remove it.");

    /// <summary>Types whose value is built here and whose modifiers therefore apply here too.</summary>
    private static readonly HashSet<string> InlineTypes = new(StringComparer.Ordinal)
    {
        "text", "increment", "decrement", "timeseries", "pattern",
    };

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
    private readonly Dictionary<string, ParentCapable> _parents = new(StringComparer.Ordinal);

    /// <summary>
    /// A list column's elements by row — a <c>repeat=</c> column, field, branch or case, a pool's
    /// field. Only the list functions of an expression read these; everything else reads the
    /// column's text. See <see cref="ListItems"/>.
    /// </summary>
    private readonly Dictionary<string, Func<int, IReadOnlyList<string>>> _lists =
        new(StringComparer.Ordinal);

    /// <summary>
    /// What a deck chose for a row before its value was drawn, by column
    /// (<see cref="Built.PickAt"/>).
    /// </summary>
    private readonly Dictionary<string, Func<int, int?>> _picks = new(StringComparer.Ordinal);

    /// <summary>
    /// What the elements of a row's cell were dealt beside that, by column
    /// (<see cref="Built.HeldAt"/>).
    /// </summary>
    private readonly Dictionary<string, Func<int, IReadOnlyList<HeldElement>?>> _held =
        new(StringComparer.Ordinal);

    /// <summary>
    /// What each part of a row's cell was dealt, by column (<see cref="Built.DealtAt"/>).
    /// </summary>
    private readonly Dictionary<string, Func<int, IReadOnlyList<DealtPart>?>> _dealt =
        new(StringComparer.Ordinal);

    /// <summary>The decks dealt together, by stream (<see cref="DistinctShares"/>).</summary>
    private JointDecks? _joint;

    /// <summary>Every per-row pool, by name, for an <c>each</c> over it.</summary>
    private readonly Dictionary<string, RowPoolAccess> _rowPools = new(StringComparer.Ordinal);
    private readonly bool _exactUniq;
    private readonly Progress? _onProgress;

    /// <summary>
    /// Asked between rows by a worker of a split run: true once an earlier block has failed or the
    /// writer has stopped, so nothing this one renders can reach the output. Null everywhere else.
    /// </summary>
    private Func<bool>? _superseded;

    /// <summary>The columns are built to learn whether they can be, and nothing is read from them.</summary>
    private bool _buildOnly;

    /// <summary>
    /// Set when the body of a pack is built to draw a cell of it again (<see cref="PackRedraw"/>). A
    /// builder takes it when it makes a column, as it takes <see cref="_reads"/>.
    /// </summary>
    private DrawnAgain? _again;

    /// <summary>
    /// Set with it, and for the columns it leaves alone too: a weighted choice in a pattern, which
    /// the streaming engines refuse, is walked from the first row on.
    /// </summary>
    private bool _walksChoices;

    /// <summary>Every <c>type="http"</c> column of the run, fetched batch by batch as rows are read.</summary>
    private readonly HttpColumn.Session _http;
    /// <summary>Arrangements worked out elsewhere, keyed by the group's label.</summary>
    private readonly IReadOnlyDictionary<string, ExactUniq.Arrangement>? _uniqPlan;
    /// <summary>Where an arrangement worked out HERE goes, so the others need not repeat it.</summary>
    private readonly Action<string, ExactUniq.Arrangement>? _onUniqPlan;

    private StreamEngine(
        Config config, DataPacks packs, long nowMillis, string? baseDir, bool exactUniq,
        Progress? onProgress,
        IReadOnlyDictionary<string, ExactUniq.Arrangement>? uniqPlan = null,
        Action<string, ExactUniq.Arrangement>? onUniqPlan = null,
        bool readAgain = false)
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
        _run = new Reads(this);
        _reads = _run;
        // The service must be asked once, so its answers are kept when the columns are read more
        // than once: checked for repeats and then written, or taken out of one Tdc again.
        _http = new HttpColumn.Session(
            config.Seed, baseDir ?? ".", readAgain || HttpUniq.Sequences(config).Count > 0);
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
        Progress? onProgress = null, bool readAgain = false)
    {
        var engine = new StreamEngine(
            config, packs, nowMillis, baseDir, exactUniq, onProgress, readAgain: readAgain);
        engine.BuildColumns();
        return new StreamRows(engine);
    }

    /// <summary>The columns of a pack's body, built over the run.</summary>
    /// <param name="ctx">The build the pack stands in, with the config of the body.</param>
    /// <param name="again">What to draw again; null for the body as it is.</param>
    /// <param name="walksChoices">Whether a weighted choice in a pattern is walked.</param>
    internal static StreamEngine OfBody(MemoryEngine.Ctx ctx, DrawnAgain? again, bool walksChoices)
    {
        var engine = new StreamEngine(
            ctx.Config, ctx.Packs, ctx.NowMillis, ctx.BaseDir, false, null)
        {
            _again = again,
            _walksChoices = walksChoices,
        };
        engine.BuildColumns();
        return engine;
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
    internal static void RenderRows(
        Config config,
        DataPacks packs,
        long nowMillis,
        string? baseDir,
        TextWriter output,
        int from,
        int to,
        Progress? onProgress = null,
        bool exactUniq = false,
        IReadOnlyDictionary<string, ExactUniq.Arrangement>? uniqPlan = null,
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
        IReadOnlyDictionary<string, ExactUniq.Arrangement>? uniqPlan,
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
    internal static void PlanUniq(
        Config config,
        DataPacks packs,
        long nowMillis,
        string? baseDir,
        bool exactUniq,
        Progress? onProgress,
        Action<string, ExactUniq.Arrangement> onUniqPlan)
    {
        var engine = new StreamEngine(
            config, packs, nowMillis, baseDir, exactUniq, onProgress, null, onUniqPlan);
        engine.BuildColumns();
    }

    /// <summary>Build the columns and stop there: no row is read, and no service is asked.</summary>
    /// <remarks>
    /// What <c>check</c> asks of a config that names this engine. A column this engine cannot build
    /// throws <see cref="UnsupportedHere"/> here, in the words the run would have used.
    /// </remarks>
    internal static void BuildOnly(
        Config config, DataPacks packs, long nowMillis, string? baseDir) =>
        new StreamEngine(config, packs, nowMillis, baseDir, false, null) { _buildOnly = true }
            .BuildColumns();

    private sealed class StreamRows : IRowSource
    {
        private readonly StreamEngine _engine;

        internal StreamRows(StreamEngine engine)
        {
            _engine = engine;
            SequenceNames = engine._order
                .Where(n => !n.StartsWith('_') && !DrawnValues.IsDrawnName(n))
                .ToArray();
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
        // A column put in another's place does not carry the instants of the one it replaced, nor
        // its elements.
        _instants.Remove(name);
        _lists.Remove(name);
    }

    /// <summary>
    /// The same for a column that can hold a list or a date: <paramref name="items"/> reads a row's
    /// elements, <paramref name="dates"/> the date it was printed from.
    /// </summary>
    private void Put(
        string name, Column column, Func<int, IReadOnlyList<string>>? items,
        Func<int, long?>? dates = null)
    {
        Put(name, column);
        if (items is not null)
        {
            _lists[name] = items;
        }

        if (dates is not null)
        {
            _instants[name] = dates;
        }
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
        Dictionary<string, List<int>>? Buckets,
        Func<int, bool>? Keep = null);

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
            // A row this reference does not cover prints nothing, so it takes nothing: counting it
            // would let an absent column narrow a present one.
            if (p.Keep is not null && !p.Keep(row))
            {
                continue;
            }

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

            string otherPool = (other.Gen.Attr("value") ?? "").Trimmed();
            if (!_poolTables.TryGetValue(otherPool, out PoolTable? otherTable)
                || otherTable.Count < 1)
            {
                continue;
            }

            string otherExpr = (other.Gen.Attr("filter") ?? "").Trimmed();
            (string Field, string Column)? otherEq = otherExpr.Length == 0
                ? null
                : Pool.ParseEqualityFilter(otherExpr, otherTable, _columns.ContainsKey);
            Dictionary<string, List<int>>? otherBuckets =
                otherEq is null ? null : Pool.BucketByField(otherTable, otherEq.Value.Field);
            members.Add(new RefParams(
                name, otherPool, otherTable, otherExpr, otherEq, otherBuckets,
                ParentFilter(other, _run)));
        }

        return members.Count < 2 ? null : members;
    }

    private void BuildPoolReference(SequenceSpec spec)
    {
        string poolName = (spec.Gen!.Attr("value") ?? "").Trimmed();
        if (_rowPools.TryGetValue(poolName, out RowPoolAccess? lived) && lived.IsGroup)
        {
            BuildGroupPoolReference(spec, poolName, lived);
            return;
        }

        if (!_poolTables.TryGetValue(poolName, out PoolTable? table) || table.Count < 1)
        {
            return; // unknown pool — the validator reports it
        }

        string expression = (spec.Gen.Attr("filter") ?? "").Trimmed();
        (string Field, string Column)? equality = expression.Length == 0
            ? null
            : Pool.ParseEqualityFilter(expression, table, _columns.ContainsKey);
        Dictionary<string, List<int>>? buckets =
            equality is null ? null : Pool.BucketByField(table, equality.Value.Field);

        // `parent=` is asked row by row: outside the parent's rows the reference has no member and
        // prints nothing.
        Func<int, bool>? keep = ParentFilter(spec, _run);
        var self = new RefParams(spec.Name, poolName, table, expression, equality, buckets, keep);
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
                    if (keep is not null && !keep(row))
                    {
                        return null;
                    }

                    int m = MemberAt(row);
                    return m < column.Count ? column[m] : "";
                },
                // The member's own elements: the row took the whole member, lists and all.
                table.Lists.TryGetValue(field, out Func<int, IReadOnlyList<string>>? items)
                    ? row => keep is not null && !keep(row) ? NoElements : items(MemberAt(row))
                    : null,
                // And the member's own date, whatever the pool printed it as.
                table.Instants.TryGetValue(field, out long?[]? dates)
                    ? row => keep is not null && !keep(row) ? null : dates[MemberAt(row)]
                    : null);
        }
    }

    /// <summary>
    /// A reference to a group pool: row <c>i</c> takes one member of ITS GROUP's table.
    /// </summary>
    /// <remarks>
    /// The pick is the ordinary one — <c>filter=</c> and all — over the table the row's group has,
    /// so a patient seen on Monday gets one of Monday's doctors. The picker is built once per table
    /// (a filter's buckets are the table's), and the last row's member is kept, because a row
    /// reads every field of the same member. A row outside the reference's parent, a row with no
    /// group, or a group with no members, reads blank.
    /// </remarks>
    private void BuildGroupPoolReference(SequenceSpec spec, string poolName, RowPoolAccess access)
    {
        string expression = (spec.Gen!.Attr("filter") ?? "").Trimmed();
        Func<int, bool>? keep = ParentFilter(spec, _run);
        RefParams? picker = null;
        PickedMember? last = null;
        PickedMember MemberAt(int row)
        {
            PickedMember? seen = Volatile.Read(ref last);
            if (seen is not null && seen.Row == row)
            {
                return seen;
            }

            PoolTable table =
                keep is not null && !keep(row) ? RowPoolColumns.Empty(poolName) : access.TableAt(row);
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
                },
                access.ListFields.Contains(field)
                    ? row =>
                    {
                        PickedMember picked = MemberAt(row);
                        return picked.Member < 0
                            ? NoElements
                            : picked.Table.ListAt(field, picked.Member) ?? NoElements;
                    }
                    : null,
                access.Measured.Contains(field)
                    ? row =>
                    {
                        PickedMember picked = MemberAt(row);
                        return picked.Member >= 0
                            && picked.Table.Instants.TryGetValue(field, out long?[]? dates)
                                ? dates[picked.Member]
                                : null;
                    }
                    : null);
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

        /// <summary>
        /// The same two places, asked for the elements. The row's column is read as text too, so that
        /// the refusal for "nobody matched" can say what it held.
        /// </summary>
        public IReadOnlyList<string>? List(string name)
        {
            string field = this.FieldName(name);
            if (this.table.Columns.ContainsKey(field))
            {
                return this.table.ListAt(field, this.member);
            }

            IReadOnlyList<string>? items = this.engine.ListAt(name, this.row);
            if (items is not null)
            {
                this.Value(name);
            }

            return items;
        }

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

        private string FieldName(string name)
        {
            string prefix = this.table.Name + ".";
            return name.StartsWith(prefix, StringComparison.Ordinal)
                ? name.Substring(prefix.Length)
                : name;
        }

        private string? Field(string name) =>
            this.table.Columns.TryGetValue(this.FieldName(name), out IReadOnlyList<string>? column)
                ? (this.member < column.Count ? column[this.member] : "")
                : null;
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
        RowPoolColumns.Dates dates = RowPoolColumns.Dates.Of(spec, _config);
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
                spec, row, _seed, above, dates, name => ValueAt(name, row), InstantsOf, ListAt, ctx,
                pools);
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
                spec, lifetime, _seed, above, dates, ValueAt, row => Condition(renew, row), InstantsOf,
                ListAt, ctx, pools);
            tableAt = group.TableAt;
            renewedAt = group.RenewedAt;
        }

        List<string> fields = RowPool.Fields(spec, pools);
        _rowPools[spec.Name] = new RowPoolAccess(
            tableAt, RowPool.MaxMembers(spec, _config.Sequences), fields,
            RowPoolColumns.ListFields(spec, pools), dates.Kept, renewedAt);
        foreach (string field in fields)
        {
            string path = $"{spec.Name}.{field}";
            Put(
                path,
                row => string.Join(",", RowPoolColumns.Elements(tableAt(row), field)),
                row => RowPoolColumns.Elements(tableAt(row), field));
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

        Put("_count", row => (row + 1).ToString(CultureInfo.InvariantCulture));
        Put("_first", row => row == 0 ? "true" : "false");
        Put("_last", row => row == _count - 1 ? "true" : "false");
        Put("_total", row => _count.ToString(CultureInfo.InvariantCulture));

        var byName = _config.Sequences.ToDictionary(s => s.Name, StringComparer.Ordinal);

        // A column declared below a <distinct> or <uniq> group reads the values the group left
        // behind, so the deck a member was dealt from no longer says which row holds which value.
        var settler = new DrawnValues.Settler(_config, name =>
        {
            _columns.Remove(DrawnValues.Name(name));
            _parents.Remove(name);
        });

        _joint = DistinctShares.JointDecksOf(
            _config,
            _config.EnvUniqGroups.SelectMany(group => group).ToHashSet(StringComparer.Ordinal),
            gen => MemoryEngine.ListedValues(gen, OneRowCtx(_run, 0, "")),
            long.MaxValue);

        DrawnAgain? redraw = _again;
        // A sequence that decides which rows the others stand on is not drawn again with them.
        IReadOnlySet<SequenceSpec>? firm =
            redraw is null ? null : PackRedraw.RowDeciders(_config.Sequences);
        for (int index = 0; index < _config.Sequences.Count; index++)
        {
            SequenceSpec spec = _config.Sequences[index];
            _again = firm?.Contains(spec) == true ? null : redraw;
            settler.Reach(index);
            // A member of a <distinct> or <uniq> that reads another one reads it as it was drawn.
            IReadOnlyList<string>? fellows = _config.EnvDistinctGroups
                .Concat(_config.EnvUniqGroups)
                .FirstOrDefault(group => group.Contains(spec.Name));
            _reads = fellows is null ? _run : new Reads(this, fellows);

            // A pool built again for every row: read lazily, one row's table at a time.
            if (spec.RowPool is not null)
            {
                BuildRowPool(spec.RowPool);
                continue;
            }

            // An http column's uniq is a check of its answers, not an arrangement — see HttpUniq.
            // A counter never repeats, so there is nothing to arrange either.
            if (UniqShape.NeedsColumn(spec))
            {
                BuildUniq(spec);
                continue;
            }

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
                Reads reads = _reads;
                Func<int, bool>? keep = ParentFilter(spec, reads);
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
                            reads.Has,
                            name => reads.ValueAt(name, row),
                            null,
                            name => reads.ItemsAt(name, row));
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

            // A reference to a <pool>. The table was computed before the run, so only the per-row
            // PICK happens here — and it is seekable, so it costs the streaming engines nothing.
            if (spec.Gen is not null && spec.Gen.Type == "pool")
            {
                // A `<uniq>` over references compares the picks of every row, and gives a row that
                // repeats another combination: it needs all of them at once.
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
                Reads from = _reads;
                Func<int, bool>? covers = ParentFilter(spec, from);
                Put(
                    spec.Name,
                    row => covers is not null && !covers(row)
                        ? null
                        : Compute.Compute.EvaluateRow(
                            computed.Name,
                            row,
                            (TDCParser.OpenCloseElementContext)computed.Compute!,
                            // An empty cell is empty text; null means there is no such column.
                            Compute.Compute.FieldsOf(
                                name => from.Has(name) ? from.ValueAt(name, row) ?? "" : null)));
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
            Register(spec.Name, BuildGen(spec.Name, spec.Gen!, domain));
            if (DrawnValues.KeptBeside(spec, _config.Sequences) is { } drawn)
            {
                Put(DrawnValues.Name(spec.Name), BuildGen(spec.Name, drawn, domain).Column);
            }
        }

        _reads = _run;
        if (redraw is not null)
        {
            // Every read of a cell tells what it was made by, so none is kept.
            return;
        }

        foreach (IReadOnlyList<string> group in _config.EnvDistinctGroups)
        {
            ApplyEnvDistinct(MembersOf(group, byName));
        }

        // Env-level <uniq> comes last, for the same reason <distinct> comes second-to-last: the
        // constraint is about a tuple, so every member has to exist before it can be looked at.
        // Finding the tuples that repeat is a pass over every row, which is the run's to make.
        if (!_buildOnly)
        {
            foreach (IReadOnlyList<string> group in _config.EnvUniqGroups)
            {
                ApplyEnvUniq(MembersOf(group, byName), byName);
            }
        }

        // A row asks for one column more than once: `if="Hash == ''"` and the line both read Hash,
        // and each read drew it from scratch. Every column is a function of the row alone, so the
        // last answer is kept and a second read on the same row is free.
        foreach (string name in _columns.Keys.ToList())
        {
            _columns[name] = RememberLastRow(_columns[name]);
        }

        foreach ((string name, int window) in HttpColumn.InputWindows(_config, _count))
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

        if (_count == 0)
        {
            foreach (string name in _columns.Keys.ToList())
            {
                _columns[name] = _ => NoRows.Cell(name);
            }

            _lists.Clear();
            _rowPools.Clear();
        }

        // The same check the in-memory engine makes, on the same finished run: an assertion that
        // only held on one engine would be a check that depends on how the file was produced.
        Assertions.Check(_config, ValueAt, _columns.ContainsKey, ListAt);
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
    /// bounded memory, then draws their free cells again and rearranges the few offenders that have
    /// none in RAM. Its own refusal hands a pathologically tight config back to the in-memory engine,
    /// so nothing is lost when the space really is too small.
    /// </para>
    /// <para>
    /// <b>This changes the arrangement.</b> A repaired dataset is not the one the in-memory engine
    /// produced from the same seed. Both are correct — every tuple distinct, every column's multiset
    /// untouched, so the percentages hold — but they are different arrangements.
    /// </para>
    /// </remarks>
    private void ApplyEnvUniq(
        List<GroupMembers.Member> group, IReadOnlyDictionary<string, SequenceSpec> byName)
    {
        List<string> members = group.ConvertAll(member => member.Name);
        if (members.Count < 2)
        {
            return;
        }

        string label = string.Join(" × ", members);

        /*
         * A row where one member has no value — outside a `parent=` child's rows, or where no
         * branch fired — is a record like any other, and the blank stays on its row
         * (`GroupTies.Keys`). A row where EVERY member is blank holds no record, exactly as the
         * in-memory engine leaves it. Such a row is given a tuple of its own, so it never repeats,
         * and a block of its own, so it is never taken to donate a value. Only a group with a
         * member that can be empty pays for it.
         *
         * The private tuple rides on one member that can be empty — never on a switch subject,
         * because a switch reads its subject back while the row is being asked about, and the
         * subject would then ask about the row again.
         */
        bool CanBeEmpty(string name) =>
            byName.TryGetValue(name, out SequenceSpec? member)
            && (member.Parent is not null || member.IsConditional || member.SwitchSpec is not null);
        // What the members answer to (`BoundColumns`). Nothing for an ordinary group, and then every
        // row may trade with every other.
        GroupTies ties = GroupTies.Of(members, byName, _config.Inject, _columns.ContainsKey);
        string? carrier = members.TrueForAll(CanBeEmpty)
            ? members.Find(name => !ties.Read.Contains(name))
            : null;
        // The columns as drawn, captured before the repaired ones replace them.
        List<Column> drawn = members.Where(CanBeEmpty).Select(name => _columns[name]).ToList();
        Func<int, bool>? outside = carrier is null
            ? null
            : row => drawn.TrueForAll(column => column(row) is null);
        List<Func<int, bool>?> filled = members.ConvertAll(name =>
        {
            Column column = _columns[name];
            return CanBeEmpty(name) ? row => column(row) is not null : (Func<int, bool>?)null;
        });

        var resolvers = new List<ExactUniq.Resolver>(members.Count);
        foreach (string name in members)
        {
            Column column = _columns[name];
            if (name == carrier)
            {
                resolvers.Add(row => outside!(row)
                    ? ExactUniq.OutsideBlock + row.ToString(CultureInfo.InvariantCulture)
                    : column(row) ?? string.Empty);
            }
            else
            {
                resolvers.Add(row => column(row) ?? string.Empty);
            }
        }

        // A member is replaced below, and its block has to be asked of what it drew.
        var before = new Reads(this, members);
        var reader = new RowReader(
            before.Has,
            before.ValueAt,
            (when, row) => MemoryEngine.MissingRowEligible(
                when, before.Has, before.ValueAt, before.ItemsAt, row, string.Empty));
        (RowAnswer? key, List<RowAnswer?> each) = ties.Keys(reader, filled);
        Func<int, string>? blockOf = key is null ? null : row => key(row, row);
        if (outside is not null)
        {
            blockOf = row =>
                outside(row) ? ExactUniq.OutsideBlock : key?.Invoke(row, row) ?? string.Empty;
        }

        UniqCells cells = GroupMembers.CellsOf(group, row => row);

        // Told rather than worked out, when a coordinator already did it — and told back when
        // this IS the coordinator. The label is the key on both sides. Either way the rows that
        // changed are kept, for what stands beside a member's text.
        ExactUniq.Arrangement? preset = _uniqPlan?.GetValueOrDefault(label);
        ExactUniq.Arrangement arrangement = preset ?? ExactUniq.Arrangement.None;
        var plan = new ExactUniq.Plan(preset, settled =>
        {
            arrangement = settled;
            _onUniqPlan?.Invoke(label, settled);
        });
        IReadOnlyDictionary<string, ExactUniq.Resolver> repaired = ExactUniq.Repair(
            members, resolvers, _count, $"\"{label}\"", blockOf,
            _onProgress, plan, each: key is null ? null : each, cells: cells);
        Dictionary<int, int> redrawn = arrangement.Drawn;
        List<int> moved = arrangement.Moved.Keys.OrderBy(row => row).ToList();
        for (int at = 0; at < members.Count; at++)
        {
            int m = at;
            string name = members[m];
            ExactUniq.Resolver resolver = repaired[name];
            Column original = _columns[name];
            void Settle(Column arranged)
            {
                Func<int, IReadOnlyList<string>>? items = _lists.GetValueOrDefault(name);
                Func<int, long?>? dates = _instants.GetValueOrDefault(name);
                if (items is null && dates is null)
                {
                    Put(name, arranged);
                    return;
                }

                // What stands beside a cell follows it twice: from the draw it was given, then to the
                // row it moved to.
                SettledCells.Became? Became(int row) => SettledCells.Became.Drawn(
                    UniqRedraw.RedrawnCellAt(cells, m, redrawn, row));
                string? Between(int row) => Became(row) is { Again: { } again }
                    ? again.Value
                    : original(row);
                Func<int, int> sourceOf =
                    SettledCells.SourceOf(Between, arranged.Invoke, () => moved);
                items = items is null ? null : SettledCells.ItemsOf(items, Between, Became);
                dates = dates is null ? null : SettledCells.InstantsOf(dates, Became);
                Put(
                    name,
                    arranged,
                    items is null ? null : row => items(sourceOf(row)),
                    dates is null ? null : row => dates(sourceOf(row)));
            }

            if (!CanBeEmpty(name))
            {
                Settle(row => resolver(row));
                continue;
            }

            // A blank row is handed its blank back: the carrier may hold a private tuple there, and
            // every other member that can be empty holds "" — which is a value, where the row has
            // none. A blank is never moved, so what the member drew is still what the row holds.
            Settle(row =>
            {
                string value = resolver(row);
                bool mayBeBlank = value.Length == 0
                    || value.StartsWith(ExactUniq.OutsideBlock, StringComparison.Ordinal);
                return mayBeBlank && original(row) is null ? null : value;
            });
        }
    }

    /// <summary>
    /// Env-level <c>&lt;distinct&gt;</c>: the named sequences differ from each other on every row.
    /// </summary>
    /// <remarks>
    /// Layered over the columns already built rather than folded into them, because the constraint is
    /// between sequences that are otherwise independent. Members dealt from decks were dealt together
    /// already (<see cref="DistinctShares"/>); a row that still repeats a value is settled by
    /// <see cref="DistinctRepair.SettleRow"/>. A member of any shape is redrawn by the in-memory
    /// engine's own method, on the same stream, so the two engines repair a row alike.
    /// </remarks>
    private void ApplyEnvDistinct(List<GroupMembers.Member> members)
    {
        if (members.Count < 2)
        {
            return;
        }

        List<string> names = members.ConvertAll(member => member.Name);
        var repair = new RowRepair(
            names, names.ConvertAll(name => _columns[name]), members.ConvertAll(CellsOf));

        foreach (string name in names)
        {
            Column settled = repair.Over(name, _columns[name]);
            Func<int, IReadOnlyList<string>>? items = _lists.GetValueOrDefault(name);
            Put(
                name,
                settled,
                items is null
                    ? null
                    : SettledCells.ItemsOf(items, settled.Invoke, BecameIn(repair, name)),
                RedrawnDates(repair, name, _instants.GetValueOrDefault(name)));
        }

        static Func<string?, int, RowCell> CellsOf(GroupMembers.Member member) =>
            (value, row) => new RowCell(
                value ?? "",
                member.FirmnessAt(row),
                member.Missed,
                member.KeepsAt(row),
                (attempt, keep) => member.Redraw(row, $"ed{attempt}", keep),
                attempts => new InvalidOperationException(
                    "stream mode: <distinct> across sequences: could not find a value for "
                    + $"sequence \"{member.Name}\" different from the others after {attempts} "
                    + "attempts — its source likely has too few distinct values."));
    }

    /// <summary>The members of an env-level group, drawing as the in-memory engine draws them.</summary>
    /// <remarks>
    /// A redraw may read a fellow member too: <c>missing_when=</c>, a template's address, a switch's
    /// subject.
    /// </remarks>
    private List<GroupMembers.Member> MembersOf(
        IReadOnlyList<string> group, IReadOnlyDictionary<string, SequenceSpec> byName)
    {
        var reads = new Reads(this, group);
        return GroupMembers.Of(
            group,
            byName,
            name => reads.Has(name) ? row => reads.ValueAt(name, row) : null,
            OneRowCtx(_run, 0, ""),
            spec => DealtRowsOf(spec.Name),
            new GroupMembers.Drawing(
                (spec, stream, row, stays) => MemoryEngine.OneScalar(
                    spec, Seekable.Generator(_seed, stream, row), OneRowCtx(reads, row, stream), row,
                    stays),
                (cell, holds, stream, row) => MemoryEngine.LoosestAgain(
                    cell, holds, Seekable.Generator(_seed, stream, row),
                    OneRowCtx(reads, row, stream), row),
                name => _dealt.GetValueOrDefault(name)));
    }

    /// <summary>What the rows of a column were dealt before anything in them was drawn.</summary>
    private DealtRows DealtRowsOf(string name) =>
        new(_picks.GetValueOrDefault(name) ?? (_ => null), _held.GetValueOrDefault(name));

    /// <summary>
    /// The column of a generator under its name, with everything that stands beside its text.
    /// </summary>
    private void PutBuilt(string name, Built built)
    {
        Put(name, built.Column, built.Items, built.Dates);
        if (built.PickAt is not null)
        {
            _picks[name] = built.PickAt;
        }

        if (built.HeldAt is not null)
        {
            _held[name] = built.HeldAt;
        }

        if (built.DealtAt is not null)
        {
            _dealt[name] = built.DealtAt;
        }
    }

    private void Register(string name, Built built)
    {
        PutBuilt(name, built);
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

        // The one part that makes the whole of the value, when there is just one, and its dates.
        Gen? sole = ListItems.SoleItem(spec.Items);
        Func<int, long?>? dates = null;
        Func<int, int?>? pickAt = null;
        Func<int, IReadOnlyList<HeldElement>?>? heldAt = null;

        var fields = new Dictionary<string, Column>(StringComparer.Ordinal);

        // A named field that can be a parent, for a <switch on="P.g"> or an if="P.g == 'M'".
        var fieldParents = new Dictionary<string, ParentCapable>(StringComparer.Ordinal);

        foreach (Item item in spec.Items!)
        {
            if (item.ConstantName is not null)
            {
                string constant = item.Text ?? "";
                Put(
                    spec.Name + "." + item.ConstantName,
                    row => domain.Has(row) ? constant : null);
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
                PutBuilt(fieldId, built);
                fields[item.Field.Name] = field;
                if (built.Parent is not null)
                {
                    fieldParents[fieldId] = built.Parent;
                }

                witness ??= field;
                continue;
            }

            Built part = BuildGen($"{spec.Name}#p{unnamed++}", item.Gen!, domain);
            parts.Add(part.Column);
            // A member of a `<distinct>` or a `<uniq>` has one unnamed generator.
            pickAt = part.PickAt;
            heldAt = part.HeldAt;
            if (ReferenceEquals(item.Gen, sole))
            {
                dates = part.Dates;
            }
        }

        ApplyDistinct(spec, fields);
        AdvertiseFields(spec, fieldParents);

        if (!MemoryEngine.ComposesOwnValue(spec.Items!))
        {
            return;
        }

        int drawn = unnamed;
        Column? applicable = witness;
        Column own = row =>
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
        };
        Register(spec.Name, WithItems(sole, new Built(own, Dates: dates, PickAt: pickAt, HeldAt: heldAt)));
    }

    private void BuildCompound(SequenceSpec spec)
    {
        Domain domain = DomainOf(spec);
        var fields = new Dictionary<string, Column>(StringComparer.Ordinal);
        var fieldParents = new Dictionary<string, ParentCapable>(StringComparer.Ordinal);
        foreach (Field field in spec.Fields!)
        {
            // A field's column, and its deck as a parent under the dotted name — what a
            // <switch on="P.g"> numbers a case by. A `parent=` or an `anomaly_flag=` pointing at
            // a field is not something the reference offers.
            string fieldId = spec.Name + "." + field.Name;
            Built built = BuildGen(fieldId, field.Gen, domain);
            PutBuilt(fieldId, built);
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
    /// A <c>&lt;switch on="P.g"&gt;</c> or an <c>if="P.g == 'M'"</c> branch then counts its rows from
    /// the field's deck. A compound with <c>&lt;distinct&gt;</c> or <c>uniq="true"</c> rearranges its
    /// fields after the draw, so the deck no longer says which row holds which value: none of its
    /// fields is advertised, and such a branch counts its rows from the printed cells.
    /// </remarks>
    private void AdvertiseFields(SequenceSpec spec, IReadOnlyDictionary<string, ParentCapable> fields)
    {
        if (spec.DistinctGroups is not null || spec.Uniq)
        {
            return;
        }

        foreach (KeyValuePair<string, ParentCapable> field in fields)
        {
            _parents[field.Key] = field.Value;
        }
    }

    /// <summary>The rows a sequence covers — see <see cref="Domain.Of"/>.</summary>
    private Domain DomainOf(SequenceSpec spec) =>
        Domain.Of(spec, _parents, _reads.Has, _reads.ParentCell, _count, IsUniqMember(spec.Name));

    // ── one generator ────────────────────────────────────────────────────────────────────────

    /// <summary>One generator's column over its rows, with its lists' elements when it repeats.</summary>
    private Built BuildGen(string streamId, Gen gen, Domain domain)
    {
        if (_again is not null)
        {
            Firmness looseness = PackRedraw.LoosenessOf(gen, OneRowCtx(_reads, 0, streamId));
            if (looseness > Firmness.Dealt)
            {
                return DrawnAgainBuilt(streamId, gen, domain, looseness);
            }
        }

        Func<int, IReadOnlyList<HeldElement>?>? heldAt = HeldAt(streamId, gen, domain);
        Func<int, int?>? lengthAt = LengthAt(streamId, gen, domain);
        bool walked = _walksChoices
            && gen.Type == "advanced_regex"
            && AdvancedRegexGen.HasWeightedChoice(gen.Attr("value") ?? "");
        Built built = WithItems(
            gen,
            walked
                ? WalkedChoices(streamId, gen, heldAt!, lengthAt)
                : BuildValue(streamId, gen, domain)) with
        {
            HeldAt = heldAt,
        };
        return lengthAt is null ? built : built with { PickAt = lengthAt };
    }

    /// <summary>
    /// Which of the lengths its cells may have each row of a list was dealt; null for one length.
    /// </summary>
    private Func<int, int?>? LengthAt(string streamId, Gen gen, Domain domain)
    {
        if (DistinctShares.LengthsOfList(gen) is not { } repeat)
        {
            return null;
        }

        Repeat.ILengths? lengths = domain.Lengths;
        return row =>
        {
            int p = domain.PopIndexAt(row);
            lengths ??= Repeat.DealOf(repeat, _seed, streamId);
            return p < 0 ? null : lengths.KeepAt(p) - repeat.Min;
        };
    }

    /// <summary>
    /// A column of a pack's body whose cells are drawn again (<see cref="PackRedraw"/>).
    /// </summary>
    private Built DrawnAgainBuilt(string streamId, Gen gen, Domain domain, Firmness looseness)
    {
        DrawnAgain redraw = _again!;
        _again = null;
        Built was = BuildGen(streamId, gen, domain);
        _again = redraw;
        Func<int, Gen?> drawnAt = PackRedraw.RedrawnGen(gen, was, looseness, redraw);
        string key = $"{streamId}#{redraw.Stream}";
        Reads from = _reads;
        string? Cell(int row) => drawnAt(row) is { } drawn
            ? First(GenValues(from, drawn, Seekable.Generator(_seed, key, row), null, row, key))
            : was.Column(row);
        long? DateOf(int row)
        {
            if (drawnAt(row) is not { } drawn)
            {
                return was.Dates!(row);
            }

            var dates = new List<long?>(1);
            GenValues(from, drawn, Seekable.Generator(_seed, key, row), null, row, key, dates);
            return dates.Count > 0 ? dates[0] : null;
        }

        return new Built(
            Cell,
            Items: ListItems.SeparatorOf(gen) is { } separator
                ? row => ListItems.OfCell(Cell(row), separator)
                : null,
            Dates: was.Dates is null ? null : DateOf);
    }

    /// <summary>
    /// A pattern with a weighted choice, whose branches are dealt to the rows one after another.
    /// </summary>
    private Built WalkedChoices(
        string streamId, Gen gen, Func<int, IReadOnlyList<HeldElement>?> heldAt,
        Func<int, int?>? lengthAt)
    {
        Reads from = _reads;
        string? Drawn(int row, List<string>? labels)
        {
            if (heldAt(row) is not { } held)
            {
                return null;
            }

            // The first draw along the branches the row was dealt, off the stream the walk itself was
            // drawn on: one row of the column the in-memory engine builds whole.
            Gen dealt = DistinctShares.Keeping(gen, new Stays(lengthAt?.Invoke(row), held));
            MemoryEngine.Ctx ctx = OneRowCtx(from, row, streamId) with
            {
                OneRow = false, ColumnStreamId = null, ColumnRow = null,
            };
            var own = new PerRow.Stream(_seed, streamId, new[] { row });
            Sfc32 prng = Seekable.Generator(_seed, streamId, row);
            if (Repeat.Parse(dealt.Attrs) is { } repeat)
            {
                return MemoryEngine.RepeatValues(dealt, repeat, 1, prng, ctx, own, labels)[0];
            }

            var spiked = new bool[1];
            IReadOnlyList<string> value =
                MemoryEngine.ColumnValues(dealt, 1, prng, ctx, own, spiked);
            labels?.Add(spiked[0] ? "true" : "false");
            return value[0];
        }

        return new Built(
            row => Drawn(row, null), null, AnomalyFlagName(gen.Attrs),
            row =>
            {
                var labels = new List<string>(1);
                return Drawn(row, labels) is null ? null : labels[0];
            });
    }

    /// <summary>
    /// What the elements of each cell were dealt, by row; null when they are dealt nothing.
    /// </summary>
    private Func<int, IReadOnlyList<HeldElement>?>? HeldAt(string streamId, Gen gen, Domain domain)
    {
        if (HeldElements.Of(
            gen, new PerRow.Stream(_seed, streamId, null, domain.Lengths),
            OneRowCtx(_reads, 0, streamId), domain.RowsInTurn())
            is not { } heldOf)
        {
            return null;
        }

        return row => domain.PopIndexAt(row) is >= 0 and var p ? heldOf(p) : null;
    }

    /// <summary>
    /// The column with its elements beside it when <paramref name="gen"/>, which makes the whole of
    /// it, repeats. The cells are taken as they stand: a repaired column is cut again from its
    /// repaired text.
    /// </summary>
    /// <remarks>
    /// The last cell is kept, because a row that prints its list and counts it asks for the same
    /// cell twice.
    /// </remarks>
    private static Built WithItems(Gen? gen, Built built)
    {
        if (ListItems.SeparatorOf(gen) is not { } separator)
        {
            return built;
        }

        Column cellAt = RememberLastRow(built.Column);
        return built with
        {
            Column = cellAt,
            Items = row => ListItems.OfCell(cellAt(row), separator),
        };
    }

    /// <summary>
    /// A template whose address a column completes: the rows of each address are a column of their
    /// own. See <see cref="DynamicTemplate"/>.
    /// </summary>
    private Built ByAddress(string streamId, Gen gen, Domain domain)
    {
        StreamRefusals.RefuseIfAnAddressIs(gen, streamId, _packs, _config.Locale);
        Reads from = _reads;
        return DynamicTemplate.Streamed(
            streamId,
            gen,
            domain,
            _seed,
            _count,
            new DynamicTemplate.Addresses(
                gen, _config.Locale, _packs, row => new StreamLookup(this, row, from)),
            name => _parents.GetValueOrDefault(name),
            (id, one, rows) => ValueReading(from, id, one, rows));
    }

    /// <summary>
    /// <see cref="BuildValue"/> for a column built once the rows are being read, when
    /// <see cref="_reads"/> no longer says what its sequence reads. Under a lock, for the threads
    /// that share a finished run.
    /// </summary>
    private Built ValueReading(Reads from, string streamId, Gen gen, Domain domain)
    {
        lock (_run)
        {
            Reads now = _reads;
            _reads = from;
            try
            {
                return BuildValue(streamId, gen, domain);
            }
            finally
            {
                _reads = now;
            }
        }
    }

    private Built BuildValue(string streamId, Gen gen, Domain domain)
    {
        IReadOnlyDictionary<string, string> attrs = gen.Attrs;
        string type = gen.Type;
        Reads reads = _reads;

        if (DynamicAddress.IsDynamicTemplate(gen))
        {
            return ByAddress(streamId, gen, domain);
        }

        if (type == "advanced_regex"
            && AdvancedRegexGen.HasWeightedChoice(attrs.GetValueOrDefault("value", "")))
        {
            throw StreamRefusals.WeightedChoice(streamId);
        }

        // A date offset inside a `<case>` or an `if=` branch reads only its own row, like the
        // whole-column form: see BranchDateOffset.
        if (DateOffset.IsOffset(type, attrs))
        {
            return BranchDateOffset(streamId, attrs, domain);
        }

        // A formula in a branch reads only its own row: the same lazy column a whole-column
        // formula is, asked only for the rows the branch holds. An empty answer is an empty part.
        if (type == "formula")
        {
            string formulaSource = Formula.ExpressionOf(attrs);
            int? formulaDecimals = Formula.DecimalsOf(attrs);
            return new Built(
                row => domain.Has(row)
                    ? Formula.ValueAtRow(
                        formulaSource,
                        formulaDecimals,
                        row,
                        reads.Has,
                        name => reads.ValueAt(name, row),
                        null,
                        name => reads.ItemsAt(name, row)) ?? ""
                    : null);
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
        // With `repeat=` the body is read at the elements' slots instead of the rows' numbers, so
        // its share holds over the elements. Under `distinct="true"` a cell chooses its values, and
        // each is drawn off the row's own `#e{k}` stream below, as on any other generator pack.
        Repeat.Spec? repeat = Repeat.Parse(attrs);
        Modifier? mod = ModifierFor(streamId, attrs, repeat is { } rs ? rs.Max : 1);
        if (type == "template" && repeat is not { Distinct: true } && WholeColumnPack(gen))
        {
            // …unless this engine can plan the body over the column itself, which it now can:
            // the body's own sequences are built by a nested engine over the RUN's rows, so the
            // shares are dealt as a top-level `percent=` sequence deals them and each row reads
            // the body at its population index.
            Built? planned = WholeColumnPackBody(gen, streamId, domain, mod, repeat);
            if (planned is not null)
            {
                return planned;
            }

            throw StreamRefusals.Rejecting(attrs.GetValueOrDefault("value", ""));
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
                int r = domain.PopIndexAt(row);
                return r < 0 ? null : MemoryEngine.PickSequential(list, r, cycle);
            }, streamId, gen, domain);
        }

        // The same rule over a date range. The axis is arithmetic rather than a list, which is
        // what lets this stay seekable and bounded however long the range is.
        if (type == "date" && attrs.GetValueOrDefault("order") == "sequential")
        {
            DateGen.Axis axis = DateGen.DateAxis(attrs, LocaleOf(attrs), _nowMillis);
            bool walkCycle = attrs.GetValueOrDefault("cycle") != "false";
            // An OPEN axis has no size and never wraps: row r is simply the r-th step.
            long StepAt(int r) =>
                axis.Size is long size ? MemoryEngine.SequentialIndex(size, r, walkCycle) : r;
            return DatedBuilt(
                mod,
                r => axis.At(StepAt(r)),
                r => KeptDate.Of(
                    axis.ValueAt(StepAt(r)), KeptDate.PartsOf(attrs.GetValueOrDefault("format"))),
                streamId, gen, domain);
        }

        if (type is "increment" or "decrement")
        {
            bool up = type == "increment";
            return InlineBuilt(mod, row =>
            {
                int r = domain.PopIndexAt(row);
                return r < 0 ? null : Counter.ValueAt(attrs, r, up);
            }, streamId, gen, domain);
        }

        if (type == "timeseries")
        {
            Timeseries.Spec spec = Timeseries.Parse(attrs);
            Func<long, double> noise = Timeseries.NoiseAt(spec, r =>
            {
                double[] u = Seekable.Uniforms(_seed, streamId + ":ts", r, 2);
                return Timeseries.StandardNormal(u[0], u[1]);
            });
            // The value is read at the ROW, not at the population index a subset hands out: the
            // time axis is the run's, so a `<mix>` case or a `parent=` child continues the same
            // wave.
            return InlineBuilt(mod, row =>
            {
                if (!domain.Has(row))
                {
                    return null;
                }

                return Stats.Distribution.ToFixed(
                    Timeseries.ValueAt(spec, row, noise(row)), spec.Decimals);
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
                if (!domain.Has(row))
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
                (attrs.GetValueOrDefault("src") ?? "").Trimmed());
            int quantileDecimals = Quantile.DecimalsFor(attrs, quantileSource);
            return InlineBuilt(mod, row =>
            {
                // Read at the row's number in the domain, the index the in-memory engine reads the
                // same cell at.
                int r = domain.PopIndexAt(row);
                return r < 0
                    ? null
                    : Quantile.ExactAt(quantileSource, quantileDecimals, _seed, streamId, r);
            }, streamId, gen, domain);
        }

        // A row-linked file: every field on the key must land on the same record for a given row,
        // and a different one per row. The in-memory engine plans that for the whole column; here
        // the line is read off a deck keyed by the LINK, so the fields agree without one.
        if (type == "file" && weightColumn is null
            && TrimToNull(attrs.GetValueOrDefault("row")) is { } rowKey)
        {
            FileGen.RowSource source = FileGen.LoadRows(attrs, _baseDir, _packs.DataRoots);
            Func<int, int> lineAt = MemoryEngine.PlainLinkLines(
                _seed, MemoryEngine.RowLinkStream(rowKey), source.Rows.Count);
            // A link that stays in one group of rows is counted over that group.
            bool byGroup = RowLinkScope.CountsByGroup(attrs);
            return InlineBuilt(mod, row =>
            {
                int at = byGroup ? domain.PopIndexAt(row) : domain.Has(row) ? row : -1;
                return at < 0 ? null : FileGen.CellAt(source, lineAt(at));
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
        // With `repeat=` the deck is read at the elements' slots, below.
        IReadOnlyList<NumberGen.LengthChoice>? lengthChoices =
            type == "number" && repeat is null ? NumberGen.WeightedLengthChoices(attrs) : null;
        if (lengthChoices is not null)
        {
            double[] weights =
                Deck.PercentWeights(attrs.GetValueOrDefault("percent"), lengthChoices.Count);
            Func<Deck> deckAt = domain.DeckOf(weights, _seed, streamId + "#lenpct");
            int? GroupAt(int row)
            {
                int r = domain.PopIndexAt(row);
                return r < 0 ? null : deckAt().CategoryAt(r);
            }

            return InlineBuilt(mod, row =>
            {
                if (GroupAt(row) is not { } group)
                {
                    return null;
                }

                var pinned = new Gen(type, NumberGen.PinLength(attrs, lengthChoices[group]));
                return First(GenValues(reads, pinned, Seekable.Generator(_seed, streamId, row), null, row, streamId));
            }, streamId, gen, domain) with { PickAt = GroupAt };
        }

        // With `repeat`, each element of the cell is an independent draw on a stream of its own, so
        // the cell is reproducible without the row ever knowing what its neighbours produced.
        if (repeat is { } r2)
        {
            var single = new Gen(type, Repeat.Without(attrs));
            Repeat.ILengths deal = domain.Lengths ?? Repeat.DealOf(r2, _seed, streamId);
            Func<long, Gen>? groupAt = RepeatShares.LengthGroupAt(single, _seed, streamId);

            // The generator that draws each element of a row: the number held to the length group
            // its slot was dealt, or the same one all along.
            Gen[] ElementsAt(int p)
            {
                (int keep, long start) = groupAt is null ? (deal.KeepAt(p), 0) : deal.At(p);
                var drawn = new Gen[keep];
                for (int k = 0; k < keep; k++)
                {
                    drawn[k] = groupAt is null ? single : groupAt(start + k);
                }

                return drawn;
            }

            Column column = row =>
            {
                int p = domain.PopIndexAt(row);
                if (p < 0)
                {
                    return null;
                }

                var parts = new List<string>();
                Gen[] elements = ElementsAt(p);
                for (int k = 0; k < elements.Length; k++)
                {
                    int at = k;

                    // A drawn generator has no pool to draw down, so `distinct` is rejection
                    // sampling on fresh sub-streams — the same ids the reference uses, so the
                    // two agree value for value.
                    string DrawAt(string suffix) =>
                        First(
                            GenValues(
                                reads,
                                elements[at],
                                Seekable.Generator(_seed, streamId + "#e" + at + suffix, row),
                                null, row, streamId + "#e" + at + suffix));

                    parts.Add(
                        r2.Distinct ? Repeat.RedrawUntilFresh(parts, gen, DrawAt) : DrawAt(""));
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
                int p = domain.PopIndexAt(row);
                if (p < 0)
                {
                    return null;
                }

                // Under `distinct` the surviving value may have come off `#e{k}r3` rather than
                // the first attempt, so the flag has to be resolved on the SAME sub-stream.
                // Replaying the draw is what finds out which one won; asking the first attempt
                // would flag a value that was thrown away.
                var flags = new List<string>();
                var seen = new List<string>();
                Gen[] elements = ElementsAt(p);
                for (int k = 0; k < elements.Length; k++)
                {
                    string suffix = "";
                    if (r2.Distinct)
                    {
                        int at = k;
                        string DrawAt(string s2) =>
                            First(
                                GenValues(
                                    reads,
                                    elements[at],
                                    Seekable.Generator(_seed, streamId + "#e" + at + s2, row),
                                    null, row, streamId + "#e" + at + s2));

                        (string won, string winning) =
                            Repeat.RedrawUntilFreshAt(seen, gen, DrawAt);
                        seen.Add(won);
                        suffix = winning;
                    }

                    var spiked = new bool[1];
                    GenValues(
                        reads, elements[k],
                        Seekable.Generator(_seed, streamId + "#e" + k + suffix, row),
                        spiked, row, streamId + "#e" + k + suffix);
                    flags.Add(spiked[0] ? "true" : "false");
                }

                return string.Join(r2.Separator, flags);
            });
        }

        // Everything else draws independently, from a generator private to the row. Those types
        // apply their own modifiers inside, so this path must not wrap them again.
        Column plain = row => domain.Has(row)
            ? First(GenValues(reads, gen, Seekable.Generator(_seed, streamId, row), null, row, streamId))
            : null;
        return new Built(
            plain, null, AnomalyFlagName(attrs), AnomalyFlagColumn(streamId, gen, domain),
            Dates: DrawnDates(reads, gen, streamId, domain));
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
        Func<int, string, string?> spike = SpikedRow(streamId, gen);
        Func<int, string, bool>? blanked = BlankedRow(streamId, gen);
        Reads reads = _reads;
        return row =>
        {
            if (!domain.Has(row))
            {
                return null;
            }

            if (inline)
            {
                // Selection is only half of it: a spike replaces a NUMBER, so a selected word is
                // left exactly as it was. `raw` is the value BEFORE the modifiers ran, because
                // once `missing=` has blanked a cell a word and a spiked number look alike.
                string before = raw?.Invoke(row) ?? "";
                // A cell `missing=` blanked has no spike left to label.
                return spike(row, before) is not null && blanked?.Invoke(row, before) != true
                    ? "true"
                    : "false";
            }

            var spiked = new bool[1];
            GenValues(reads, gen, Seekable.Generator(_seed, streamId, row), spiked, row, streamId);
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
    /// <param name="reads">What the generator reads of the columns beside it.</param>
    /// <param name="gen">The generator, with its modifiers.</param>
    /// <param name="prng">The row's own draws.</param>
    /// <param name="flagsOut">Receives whether the value was spiked, when asked for.</param>
    /// <param name="row">
    /// The row this value belongs to, so a distribution parameter written as an expression can
    /// read the columns beside it. Nothing else looks at it, and a generator without one costs no
    /// lookup.
    /// </param>
    /// <param name="streamId">The stream the draws are keyed by.</param>
    /// <param name="dates">Receives the date the value was printed from, when asked for.</param>
    private IReadOnlyList<string> GenValues(
        Reads reads, Gen gen, Sfc32 prng, bool[]? flagsOut, int row, string streamId,
        List<long?>? dates = null) =>
        MemoryEngine.OneRowValues(gen, row, prng, OneRowCtx(reads, row, streamId), flagsOut, dates);

    /// <summary>The context of a one-row build: row <paramref name="row"/> of the column <paramref name="streamId"/>.</summary>
    private MemoryEngine.Ctx OneRowCtx(Reads reads, int row, string streamId) =>
        new MemoryEngine.Ctx(
            _config, _packs, _nowMillis, _baseDir,
            new Dictionary<string, MemoryEngine.RowLinkPlan>(StringComparer.Ordinal),
            null,
            // The streaming half of the sibling seam: a column is asked for a value at a row, and
            // the lazy registry computes exactly that row of exactly that column. A forward
            // reference cannot arrive here — TDC240 refuses a parameter naming a column declared
            // below it — so this never asks the registry to build a column that is asking for
            // this one.
            reads.Has,
            reads.ValueAt,
            reads.ItemsAt,
            InstantsOf: reads.InstantsOf,
            // The COLUMN's name and row travel with the one-row build under their own names,
            // because the in-memory engine's one-row path has them and anything derived from
            // them has to come out the same on both engines. A pack generator is the case that
            // showed it: its body is seeded from the column's identity.
            ColumnStreamId: streamId,
            ColumnRow: row,
            // One row of the run, which is what lets a pack body's seed carry the row.
            OneRow: true,
            // The run's length, for a pack body that prints `_total` or asks for `_last`.
            Total: _count,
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
            && Whitespace.IsBlank(gen.Attrs.GetValueOrDefault("row"))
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
    /// assemble the same rows. A cell reads the body at its number in the domain, the index the
    /// in-memory engine reads the body at too, and the body's <c>_total</c> and <c>_last</c>
    /// describe the run. Null for the one shape still left to memory: a body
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
    private Built? WholeColumnPackBody(
        Gen gen, string streamId, Domain domain, Modifier? mod, Repeat.Spec? repeat)
    {
        MemoryEngine.Ctx ctx = OneRowCtx(_reads, 0, streamId);
        if (PackRedraw.BodyOf(gen, ctx) is not { Guard: null } body)
        {
            return null;
        }

        StreamEngine inner = OfBody(
            ctx with { Config = body.Over(_config, _seed, streamId) }, _again, _walksChoices);
        string CellAt(int r) =>
            Interpolate.Apply(body.Output, body.Inject, inner.RowOfBody(r));

        // With `repeat=` a cell of the body belongs to an ELEMENT: a row reads the slots its length
        // deal gave it.
        if (repeat is { } spec)
        {
            Repeat.ILengths deal = domain.Lengths ?? Repeat.DealOf(spec, _seed, streamId);
            return LaidOutRepeat(streamId, gen, spec, mod, row =>
            {
                int p = domain.PopIndexAt(row);
                if (p < 0)
                {
                    return null;
                }

                (int keep, long start) = deal.At(p);
                return Enumerable.Range(0, keep)
                    .Select(k => CellAt(checked((int)(start + k))))
                    .ToList();
            });
        }

        // A body that prints one column and nothing else prints that column's date.
        string? printed = Interpolate.SoleReference(body.Output, body.Inject);
        return DatedBuilt(
            mod, CellAt, printed is null ? null : inner._instants.GetValueOrDefault(printed),
            streamId, gen, domain);
    }

    /// <summary>One row of the columns, as the output of a pack's body reads them.</summary>
    internal Interpolate.ILookup RowOfBody(int row) => new BodyLookup(this, row);

    /// <summary>The same for the <c>&lt;valid&gt;</c> of the pack.</summary>
    internal Compute.Compute.IFields FieldsOf(int row) =>
        Compute.Compute.FieldsOf(
            name => _columns.TryGetValue(name, out Column? column) ? column(row) ?? "" : null);

    /// <summary>The date behind a column's cell, or null when it keeps none.</summary>
    internal long? InstantAt(string name, int row) => InstantsOf(name)?.Invoke(row);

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

        // A synthetic address (person.b_day and its kind) has no pack file to ask about at all.
        if (address.Length == 0)
        {
            return false;
        }

        string? locale = LocaleOf(gen.Attrs);
        return _packs.Exists(address, locale)
            && _packs.NeedsWholeColumn(address, locale, _config.Locale);
    }

    /// <summary>
    /// A LISTED column — a <c>text</c> list, a weighted or plain pack, a weighted or plain file —
    /// dealt from a deck, resolved one row at a time.
    /// </summary>
    /// <remarks>
    /// <para>Without <c>repeat</c>, a row is dealt the card at its number in the domain and the
    /// column is published as a parent: the deck that deals its values also says which rows a
    /// <c>parent=</c> child, a <c>&lt;switch&gt;</c> branch or an <c>if=</c> branch takes, and how
    /// many came before.</para>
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
        Func<Deck> deckAt = (repeat is null ? domain : domain with { WholeRun = false })
            .DeckOf(weights, _seed, streamId, repeat is null ? _joint : null);

        if (repeat is not { } r2)
        {
            // The value the row was dealt, or null when the row is filtered out.
            Column raw = row =>
            {
                int r = domain.PopIndexAt(row);
                return r < 0 ? null : values[deckAt().CategoryAt(r)];
            };

            var parent = new ParentCapable(deckAt, domain, values, mod is null);

            // The flag is decided off the raw value and the very `#anom`/`#miss` draws `mod`
            // makes, so a cell `missing=` blanked carries no label. It used to read the spike
            // alone and said `true` beside a blanked cell.
            return new Built(
                Wrap(mod, raw), parent, AnomalyFlagName(gen.Attrs),
                AnomalyFlagColumn(streamId, gen, domain, raw));
        }

        Repeat.ILengths deal = domain.Lengths ?? Repeat.DealOf(r2, _seed, streamId);

        // The elements a row was dealt, before any modifier touched them, or null when the row is
        // filtered out.
        List<string>? RawsAt(int row)
        {
            int r = domain.PopIndexAt(row);
            if (r < 0)
            {
                return null;
            }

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
                    deal.KeepAt(r),
                    () => at < draws.Length ? draws[at++] : 1.0,
                    "the value list");
            }

            (int keep, long start) = deal.At(r);
            Deck deck = deckAt();
            var raws = new List<string>(keep);
            for (int k = 0; k < keep; k++)
            {
                raws.Add(values[deck.CategoryAt(start + k)]);
            }

            return raws;
        }

        return LaidOutRepeat(streamId, gen, r2, mod, RawsAt);
    }

    /// <summary>
    /// A repeating column whose elements are laid out rather than drawn.
    /// </summary>
    /// <remarks>
    /// <paramref name="rawsAt"/> answers with the elements a row was dealt, before any modifier
    /// touched them, or null when the row is filtered out. Each takes the column's modifier, and its
    /// <c>anomaly_flag</c> label off the same draws the in-memory engine reads (see
    /// <see cref="RepeatKeyed.ElementFlag"/>): one boolean for the row could not say which element
    /// of the batch was the one that spiked, and a blanked element has no spike left to label. A
    /// repeating column holds a LIST, so <c>parent="Name.value"</c> has nothing coherent to match
    /// against and it is not advertised as a parent.
    /// </remarks>
    private Built LaidOutRepeat(
        string streamId, Gen gen, Repeat.Spec repeat, Modifier? mod,
        Func<int, IReadOnlyList<string>?> rawsAt)
    {
        Column column = row => rawsAt(row) is { } raws
            ? Repeat.Join(
                raws.Select((raw, k) => mod is null ? raw : NullToEmpty(mod(row, raw, k))).ToList(),
                repeat)
            : null;

        Func<int, string, int, bool>? flag =
            RepeatKeyed.ElementFlag(gen.Attrs, repeat, new PerRow.Stream(_seed, streamId, null));
        if (flag is null)
        {
            return new Built(column, null, null, null);
        }

        // A parallel list of true/false joins with the separator alone, as every other repeating
        // column's flag does.
        return new Built(column, null, AnomalyFlagName(gen.Attrs), row => rawsAt(row) is { } raws
            ? string.Join(
                repeat.Separator, raws.Select((raw, k) => flag(row, raw, k) ? "true" : "false"))
            : null);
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
            int r = domain.PopIndexAt(row);
            return r < 0 ? null : elementsAt(r);
        }

        return LaidOutRepeat(streamId, gen, walk, mod, RawsAt);
    }

    // ── mix, switch, conditional ─────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>&lt;mix&gt;</c>: several ways to build one value, in stated proportions.
    /// </summary>
    /// <remarks>
    /// The same shape as a dealt text column — a case is dealt to the row from a deck at its number
    /// in the domain — with one addition: each case gets a domain of its own, the rows dealt that
    /// case numbered in file order, so a generator inside it is numbered within them. Without that, two cases drawing from the same pack would take the same values in the
    /// same order; with it, exact sub-percentages nest to any depth.
    /// </remarks>
    private Built BuildMix(string streamId, Mix mix, Domain domain)
    {
        IReadOnlyList<Case> cases = mix.Cases;
        string? flagName = TrimToNull(mix.Flag);

        if (cases.Count == 0)
        {
            Column empty = row => domain.Has(row) ? "" : null;
            Column flag = row => domain.Has(row) ? "false" : null;
            return new Built(empty, null, flagName, flagName is null ? null : flag);
        }

        double[] weights = Deck.PercentWeights(mix.Percent, cases.Count);
        Partition dealt = Partition.Dealt(
            domain.DeckOf(weights, _seed, streamId, _joint), domain, cases.Count, null);
        List<CaseCells> resolvers = cases
            .Select((body, c) => CaseResolver(body, streamId + "#c" + c, dealt.Domain(c)))
            .ToList();

        Column column = row =>
        {
            int c = dealt.PartAt(row);
            return c < 0 ? null : resolvers[c].ValueAt(row);
        };
        Func<int, IReadOnlyList<string>>? items =
            ListItems.MixHoldsList(mix) ? ItemsOfPart(dealt, resolvers) : null;
        Func<int, long?>? dates = DatesOfPart(dealt, resolvers);
        int? CaseAt(int row)
        {
            int c = dealt.PartAt(row);
            return c < 0 ? null : c;
        }

        IReadOnlyList<DealtPart>? DealtTo(int row)
        {
            int c = dealt.PartAt(row);
            return c < 0
                ? null
                : resolvers[c].DealtAt(row).Prepend(new DealtPart(c, "")).ToList();
        }

        if (flagName is null)
        {
            return new Built(
                column, Items: items, Dates: dates, PickAt: CaseAt, DealtAt: DealtTo);
        }

        // The label reads the SAME deal the value does, so the two cannot disagree on any row —
        // that is the point of a ground-truth column.
        return new Built(column, null, flagName, row =>
        {
            int c = dealt.PartAt(row);
            return c < 0 ? null : cases[c].Anomaly ? "true" : "false";
        }, items, dates, CaseAt, DealtTo);
    }

    /// <summary>
    /// One <c>&lt;case&gt;</c> over its rows: the value it gives a row, the elements in it, the date
    /// it was printed from when the case can make one, and what each part of it was dealt.
    /// </summary>
    private sealed record CaseCells(
        Func<int, string> ValueAt, Func<int, IReadOnlyList<string>> ItemsAt, Func<int, long?>? DateAt,
        Func<int, IEnumerable<DealtPart>> DealtAt);

    /// <summary>
    /// The elements of each row of a column whose rows are divided among
    /// <paramref name="cases"/>: those of the case the row took, and none for a row no case took.
    /// </summary>
    private static Func<int, IReadOnlyList<string>> ItemsOfPart(
        Partition rows, IReadOnlyList<CaseCells> cases) =>
        row =>
        {
            int c = rows.PartAt(row);
            return c < 0 ? NoElements : cases[c].ItemsAt(row);
        };

    /// <summary>The same for the date behind a row, or null when no case can make one.</summary>
    private static Func<int, long?>? DatesOfPart(Partition rows, IReadOnlyList<CaseCells> cases)
    {
        if (cases.All(cells => cells.DateAt is null))
        {
            return null;
        }

        return row =>
        {
            int c = rows.PartAt(row);
            return c < 0 ? null : cases[c].DateAt?.Invoke(row);
        };
    }

    /// <summary>A case body assembled from its pieces: literal text, a generator, or a nested mix.</summary>
    private CaseCells CaseResolver(Case caseSpec, string streamId, Domain domain)
    {
        // The part that makes the whole of the case's value, when there is one.
        Built? sole = null;
        var parts = new List<Column>();
        var dealtTo = new List<Func<int, IReadOnlyList<DealtPart>?>>();
        void Add(CasePart part, Built built)
        {
            parts.Add(built.Column);
            dealtTo.Add(part.Gen is null
                ? built.DealtAt!
                : row => new[]
                {
                    new DealtPart(
                        built.PickAt?.Invoke(row), built.Column(row) ?? "",
                        built.HeldAt is { } heldAt ? () => heldAt(row) : null),
                });
            if (ListItems.IsSolePart(caseSpec, part))
            {
                sole = built;
            }
        }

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
                Add(part, BuildGen(streamId + "#p" + p, part.Gen, domain));
            }
            else if (part.Mix is not null)
            {
                // A nested mix contributes its value only; `flag=` is a top-level idea.
                Add(part, BuildMix(streamId + "#p" + p, part.Mix, domain));
            }
            else
            {
                Add(part, NestedSwitch(streamId + "#p" + p, part.SwitchSpec!, domain));
            }
        }

        string ValueAt(int row)
        {
            var result = new StringBuilder();
            foreach (Column part in parts)
            {
                result.Append(NullToEmpty(part(row)));
            }

            return result.ToString();
        }

        // A case that makes one value holds a list of one, whatever commas are in it.
        return new CaseCells(
            ValueAt,
            row => sole?.Items?.Invoke(row) ?? ListItems.OfCell(ValueAt(row), null),
            sole?.Dates,
            row => dealtTo.SelectMany(at => at(row) ?? Array.Empty<DealtPart>()));
    }

    private void BuildConditional(SequenceSpec spec)
    {
        // `parent=` is asked first, as the in-memory engine asks it: outside the parent's rows no
        // branch fires, so the value, the flags and the constant fields are all empty there.
        Reads reads = _reads;
        Func<int, bool>? keep = ParentFilter(spec, reads);
        Partition rows = StreamPartitions.OfConditional(
            spec.Branches!,
            keep,
            (condition, row) => Evaluate.AsCondition(condition, new StreamLookup(this, row, reads)),
            reads.Has,
            _parents,
            _count,
            IsUniqMember(spec.Name));

        // Each branch draws over the rows it takes.
        List<Built> branches = spec.Branches!
            .Select((branch, b) => BuildGen(spec.Name + "#if" + b, branch.Gen, rows.Domain(b)))
            .ToList();

        Put(
            spec.Name,
            row =>
            {
                int b = rows.PartAt(row);
                return b < 0 ? null : branches[b].Column(row);
            },
            // The branch a row took says whether the row holds a list, and what joins it.
            ListItems.BranchesHoldList(spec.Branches!)
                ? row =>
                {
                    int b = rows.PartAt(row);
                    return b < 0
                        ? NoElements
                        : branches[b].Items?.Invoke(row)
                            ?? ListItems.OfCell(branches[b].Column(row), null);
                }
                : null,
            // And which date the row was printed from.
            branches.All(branch => branch.Dates is null)
                ? null
                : row =>
                {
                    int b = rows.PartAt(row);
                    return b < 0 ? null : branches[b].Dates?.Invoke(row);
                });
        // And what a deck chose for it there.
        _picks[spec.Name] = row =>
        {
            int b = rows.PartAt(row);
            return b < 0 ? null : branches[b].PickAt?.Invoke(row);
        };
        if (branches.Any(branch => branch.HeldAt is not null))
        {
            _held[spec.Name] = row =>
            {
                int b = rows.PartAt(row);
                return b < 0 ? null : branches[b].HeldAt?.Invoke(row);
            };
        }

        // A branch carrying anomaly_flag="NAME" mints the companion ground-truth column. It
        // answers over the SAME conditions: the row's flag comes from whichever branch produced
        // the row's value. A branch that did not declare this name answers "false" — not empty —
        // because the row IS covered and "no outlier" is the truth about it; a row no branch
        // matched gets null, masking the flag exactly like the value.
        var declared = new List<string>();
        foreach (Built branch in branches)
        {
            string trimmed = (branch.FlagName ?? string.Empty).Trimmed();
            if (trimmed.Length != 0 && !declared.Contains(trimmed))
            {
                declared.Add(trimmed);
            }
        }

        foreach (string flagName in declared)
        {
            Put(flagName, row =>
            {
                int b = rows.PartAt(row);
                if (b < 0)
                {
                    return null;
                }

                Column? flag = branches[b].Flag;
                return flag is null || (branches[b].FlagName ?? string.Empty).Trimmed() != flagName
                    ? "false"
                    : flag(row) ?? "false";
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
    /// Each branch resolves over the rows of the enclosing case that chose it, so a share inside it
    /// is exact among them.
    /// </remarks>
    private Built NestedSwitch(string streamId, Switch sw, Domain domain)
    {
        Partition rows = StreamPartitions.OfNestedSwitch(sw, domain, _reads.ValueAt, _count);
        return SwitchColumn(sw, streamId, rows);
    }

    /// <summary>The column a <c>&lt;switch&gt;</c> makes once its rows are divided among its branches.</summary>
    private Built SwitchColumn(Switch sw, string streamId, Partition rows)
    {
        List<CaseCells> resolvers = SwitchResolvers(sw, streamId, rows);
        return new Built(
            row =>
            {
                int k = rows.PartAt(row);
                return k < 0 ? null : resolvers[k].ValueAt(row);
            },
            Items: ListItems.SwitchHoldsList(sw) ? ItemsOfPart(rows, resolvers) : null,
            Dates: DatesOfPart(rows, resolvers),
            DealtAt: row =>
            {
                int k = rows.PartAt(row);
                return k < 0 ? null : resolvers[k].DealtAt(row).ToList();
            });
    }

    /// <summary>One case resolver per branch of a <c>&lt;switch&gt;</c>, each over its own rows.</summary>
    private List<CaseCells> SwitchResolvers(Switch sw, string streamId, Partition rows) =>
        Enumerable.Range(0, SwitchBranches.Count(sw))
            .Select(k => CaseResolver(
                SwitchBranches.Body(sw, k), SwitchBranches.StreamId(sw, streamId, k), rows.Domain(k)))
            .ToList();

    /// <summary>Whether a column takes part in a config-level <c>&lt;uniq&gt;</c> group.</summary>
    private bool IsUniqMember(string name) =>
        _config.EnvUniqGroups.Any(group => group.Contains(name));

    /// <summary>
    /// A column whose value is chosen by another column's. Each branch draws over THE ROWS THAT CHOSE
    /// IT, not over the whole run.
    /// </summary>
    /// <remarks>
    /// Drawn over the run, a <c>&lt;mix percent="20,80"&gt;</c> inside <c>&lt;case is="Male"&gt;</c>
    /// handed its 20% out over all the rows, and the ones that landed on female rows were lost.
    /// </remarks>
    private void BuildSwitch(SequenceSpec spec)
    {
        Switch sw = spec.SwitchSpec!;
        Partition rows = StreamPartitions.OfSwitch(
            sw, _reads.ValueAt, _parents, _count, IsUniqMember(spec.Name));
        Register(spec.Name, SwitchColumn(sw, spec.Name, rows));
    }

    // ── distinct ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>&lt;distinct&gt;</c>: fields of one record that must not repeat each other.
    /// </summary>
    /// <remarks>
    /// Two independent draws from the same pool collide about as often as chance says they should,
    /// which reads as a bug in a record where a person cannot be their own manager. Fields dealt from
    /// decks were dealt together already (<see cref="DistinctShares"/>). A row that still repeats a
    /// value is settled by <see cref="DistinctRepair.SettleRow"/>, which needs nothing but the row,
    /// and every implementation redraws in the same order on the same streams.
    /// </remarks>
    private void ApplyDistinct(SequenceSpec spec, IReadOnlyDictionary<string, Column> fields)
    {
        if (spec.DistinctGroups is null)
        {
            return;
        }

        // The named fields' generators, whichever shape the body has: all named, or named ones beside
        // the parts of a composed value.
        var genByField = ListItems.FieldGens(spec)
            .ToDictionary(f => f.Name, f => f.Gen, StringComparer.Ordinal);
        foreach (IReadOnlyList<string> group in spec.DistinctGroups)
        {
            List<string> present = group
                .Where(name => fields.ContainsKey(name) && genByField.ContainsKey(name))
                .ToList();
            if (present.Count >= 2)
            {
                SettleFields(spec.Name, present, fields, genByField);
            }
        }
    }

    /// <summary>
    /// The fields of one <c>&lt;distinct&gt;</c>, each read through the row the group settled.
    /// </summary>
    private void SettleFields(
        string sequence, List<string> group, IReadOnlyDictionary<string, Column> fields,
        IReadOnlyDictionary<string, Gen> genByField)
    {
        Reads reads = _reads;
        var repair = new RowRepair(
            group, group.ConvertAll(name => fields[name]), group.ConvertAll(CellsOf));

        foreach (string fieldName in group)
        {
            string id = sequence + "." + fieldName;
            // A field is always made by the same generator, so its repaired text is cut as any
            // other cell of it is.
            Register(
                id,
                WithItems(
                    genByField[fieldName],
                    new Built(
                        repair.Over(fieldName, fields[fieldName]),
                        Dates: RedrawnDates(repair, fieldName, _instants.GetValueOrDefault(id)))));
        }

        Func<string?, int, RowCell> CellsOf(string fieldName)
        {
            Gen gen = genByField[fieldName];
            string id = sequence + "." + fieldName;
            Firmness firmness = DistinctShares.FirmnessOf(gen, OneRowCtx(reads, 0, id));
            Func<string, bool> missed = DistinctRepair.MissingTextOf(gen);
            DealtRows dealt = DealtRowsOf(id);
            return (value, row) => new RowCell(
                value ?? "",
                firmness,
                missed,
                dealt.Any(row) ? Keep.Pick : Keep.Nothing,
                (attempt, keep) =>
                {
                    string key = id + "#d" + attempt;
                    var date = new List<long?>(1);
                    string drawn = First(
                        GenValues(
                            reads,
                            DistinctShares.Keeping(
                                gen, keep == Keep.Nothing ? default : dealt.At(row)),
                            Seekable.Generator(_seed, key, row), null, row, key, date));
                    return new DrawnCell(drawn, null, date.Count > 0 ? date[0] : null);
                },
                attempts => new InvalidOperationException(
                    $"stream mode: <distinct> in sequence \"{sequence}\": could not "
                    + $"find a value for field \"{fieldName}\" different from the "
                    + $"others after {attempts} attempts — its source likely has "
                    + "too few distinct values."));
        }
    }

    /// <summary>
    /// The dates of a member a group settled: the row's own, or the new draw's where it drew again.
    /// Null for a member whose cells are never dates.
    /// </summary>
    private static Func<int, long?>? RedrawnDates(
        RowRepair repair, string name, Func<int, long?>? drawn) =>
        drawn is null ? null : SettledCells.InstantsOf(drawn, BecameIn(repair, name));

    private static Func<int, SettledCells.Became?> BecameIn(RowRepair repair, string name) =>
        row => SettledCells.Became.Drawn(
            repair.At(row).Redrawn.TryGetValue(name, out DrawnCell again) ? again : null);

    /// <summary>One row a group settled: each member drawn again on it.</summary>
    private sealed record RepairedRow(int Row, IReadOnlyDictionary<string, DrawnCell> Redrawn);

    /// <summary>
    /// What one row's repair drew again, kept for as long as that row is the one being asked about:
    /// the members of a row are read one after another, and the row is settled once.
    /// </summary>
    private sealed class RowRepair
    {
        private static readonly Dictionary<string, DrawnCell> Nothing = new(StringComparer.Ordinal);

        private readonly List<string> _names;
        private readonly List<Column> _drawn;
        private readonly List<Func<string?, int, RowCell>> _cells;
        private RepairedRow? _last;

        /// <param name="names">The members, in the order they are declared.</param>
        /// <param name="drawn">What each of them drew.</param>
        /// <param name="cells">The cell of each on a row that holds a value.</param>
        internal RowRepair(
            List<string> names, List<Column> drawn, List<Func<string?, int, RowCell>> cells)
        {
            _names = names;
            _drawn = drawn;
            _cells = cells;
        }

        /// <summary>The column of a member as the repair leaves it.</summary>
        internal Column Over(string member, Column drawn) =>
            row => At(row).Redrawn.TryGetValue(member, out DrawnCell again)
                ? again.Value
                : drawn(row);

        internal RepairedRow At(int row)
        {
            RepairedRow? seen = Volatile.Read(ref _last);
            if (seen is not null && seen.Row == row)
            {
                return seen;
            }

            var repaired = new RepairedRow(row, Repaired(row));
            Volatile.Write(ref _last, repaired);
            return repaired;
        }

        private Dictionary<string, DrawnCell> Repaired(int row)
        {
            // Null on a row the member's parent filtered out: nothing to settle there.
            List<string?> values = _drawn.ConvertAll(column => column(row));
            if (!DistinctRepair.RepeatsOnRow(values))
            {
                return Nothing;
            }

            DrawnCell?[] drawn = DistinctRepair.SettleRow(
                _cells.Select((cellOf, m) => cellOf(values[m], row)).ToList());
            var redrawn = new Dictionary<string, DrawnCell>(StringComparer.Ordinal);
            for (int m = 0; m < drawn.Length; m++)
            {
                if (drawn[m] is { } again)
                {
                    redrawn[_names[m]] = again;
                }
            }

            return redrawn;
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

        if (UniqShape.Fields(spec).Count == 0)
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
        foreach (Field field in UniqShape.Fields(spec))
        {
            Gen gen = field.Gen;
            if (gen.Type != "text")
            {
                throw Unsupported(
                    $"uniq field \"{field.Name}\" of type \"{gen.Type}\" (only text lists)",
                    spec.Name);
            }

            if (gen.Attr("order") == "sequential")
            {
                throw Unsupported(
                    $"uniq field \"{field.Name}\" with order=\"sequential\"", spec.Name);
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
            fields, _count, _seed, $"\"{spec.Name}\"", _onProgress);
        foreach (KeyValuePair<string, ExactUniq.Resolver> entry in built)
        {
            ExactUniq.Resolver resolver = entry.Value;
            Put(entry.Key, row => resolver(row));
        }

        // Constants and literals beside the fields say the same on every row, whatever moved.
        IReadOnlyList<Item> items = spec.Items ?? Array.Empty<Item>();
        foreach (Item item in items)
        {
            if (item.ConstantName is not null)
            {
                string constant = item.Text ?? "";
                Put(spec.Name + "." + item.ConstantName, _ => constant);
            }
        }

        if (items.Count > 0 && MemoryEngine.ComposesOwnValue(items))
        {
            string text = string.Concat(items
                .Where(item => item.ConstantName is null && item.Field is null)
                .Select(item => item.Text));
            Put(spec.Name, _ => text);
        }
    }

    // ── writing ──────────────────────────────────────────────────────────────────────────────

    private void Write(TextWriter output, int from, int to)
    {
        Fixtures fx = _config.Fixtures;
        IReadOnlyList<(string Name, int Most)> eachInfo = Each.Lists(_config);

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
            Assertions.CheckRow(_config, ValueAt, _columns.ContainsKey, ListAt, row);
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
            Emit(unit, fx.After, Math.Max(_count - 1, 0), eachInfo);
            output.Write(text);
            text.Clear();
        }

        // Said at the end as well as along the way: a phase a watcher sees CLOSE is a phase it
        // can tell from a stall. The sweep above reports every half-percent and so stops short.
        _onProgress?.Invoke("render", to - from, to - from);
    }

    private void Emit(
        TextWriter output, IReadOnlyList<Line> lines, int row,
        IReadOnlyList<(string Name, int Most)> eachInfo)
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
        Line line, int row, IReadOnlyList<(string Name, int Most)> eachInfo)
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
    private static bool MissingEligible(
        Reads reads, Imperfections.Missing missing, int row, string value) =>
        MemoryEngine.MissingRowEligible(
            missing.When, reads.Has, reads.ValueAt, reads.ItemsAt, row, value);

    private sealed class StreamLookup : Interpolate.ILookup, Evaluate.IScope
    {
        private readonly Reads _reads;
        private readonly int _row;

        internal StreamLookup(StreamEngine engine, int row, Reads? reads = null)
        {
            _reads = reads ?? engine._run;
            _row = row;
        }

        public bool Has(string name) => _reads.Has(name);

        public string Value(string name) => NullToEmpty(_reads.ValueAt(name, _row));

        public IReadOnlyList<string>? List(string name) => _reads.ItemsAt(name, _row);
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

        Reads reads = _reads;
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
                && MissingEligible(reads, missing!.Value, row, result)
                && Seekable.Uniforms(_seed, streamId + "#miss", row, elementDraws)[element]
                    < missing.Value.Probability)
            {
                result = missing.Value.Token;
            }

            return Transforms.FormatCell(mask, caseName, result);
        };
    }

    private static Column Wrap(Modifier? mod, Column column) =>
        mod is null ? column : row => mod(row, column(row), 0);

    // ── small helpers ────────────────────────────────────────────────────────────────────────

    private string? LocaleOf(IReadOnlyDictionary<string, string> attrs) =>
        attrs.GetValueOrDefault("local") ?? _config.Locale;

    private static string First(IReadOnlyList<string> values) =>
        values.Count == 0 ? "" : values[0];

    private static long LongAttr(string? raw, long fallback) =>
        Whitespace.IsBlank(raw)
            ? fallback
            : long.Parse(raw.Trimmed(), CultureInfo.InvariantCulture);

    private static string NullToEmpty(string? value) => value ?? "";

    private static string? TrimToNull(string? value) =>
        Whitespace.IsBlank(value) ? null : value.Trimmed();
}
