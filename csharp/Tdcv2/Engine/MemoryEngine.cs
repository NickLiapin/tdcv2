using System.Globalization;
using System.Text;
using Tdcv2.Date;
using Tdcv2.Distribution;
using Tdcv2.Expr;
// `Tdcv2.Distribution` is the namespace apportionment lives in and `Distribution` is the class of
// named statistical distributions. Both names are right where they are; the alias keeps the two
// apart at this one call site rather than renaming either to avoid a collision.
using Distributions = Tdcv2.Stats.Distribution;
using DistParams = Tdcv2.Stats.DistParams;
using Tdcv2.Format;
using Tdcv2.Generators;
using Tdcv2.Model;
using Tdcv2.Packs;
using Tdcv2.Parser;
using Tdcv2.Prng;
using Tdcv2.Sequence;

namespace Tdcv2.Engine;

/// <summary>
/// The in-memory engine: every column materialised, then the block rendered row by row.
/// </summary>
/// <remarks>
/// <para>
/// One generator walks from the start of the seed, column by column in declaration order. That
/// order is the whole contract — a column drawing one value more or fewer than the reference
/// shifts every column after it, so the output is either identical or wrong, never nearly right.
/// </para>
/// <para>
/// What this port does not handle yet REFUSES rather than approximates. Compounds, conditionals,
/// mixes, switches, computes, parents, uniq and distinct all change what a column contains; a
/// port that ignored one would produce a plausible column that answers a different question,
/// which is the failure this project is built to prevent. <see cref="NotSupportedException"/> is
/// the honest answer until each is ported.
/// </para>
/// </remarks>
public static class MemoryEngine
{
    /// <summary>
    /// What every generator needs beyond its own attributes: the document it belongs to and the
    /// packs it may read.
    /// </summary>
    /// <remarks>
    /// One object rather than two more parameters on six signatures. Both travel together
    /// everywhere and neither means anything without the other.
    /// </remarks>
    internal readonly record struct Ctx(
        Config Config, DataPacks Packs, long NowMillis, string? BaseDir,
        Dictionary<string, RowLinkPlan> RowLinks,
        // The columns built so far. A `<switch>` inside a `<case>` is not a column itself and
        // never reaches the registry, so it reads its subject through this instead.
        Dictionary<string, string[]>? Columns = null,
        // Where a per-row expression reads the columns beside it. One seam, two fillings: the
        // in-memory engine answers from the columns it has already built, the streaming engine
        // from its lazy registry. It is the same split the reference makes with `ctx.valueAt`,
        // and it is what lets a distribution parameter be an expression without either engine
        // learning about the other. `Has` is separate from the value because an ABSENT name is
        // not an empty one — an unresolved bare word evaluates to the WORD.
        Func<string, bool>? HasSibling = null,
        Func<string, int, string?>? SiblingAt = null,
        // The elements of a list column on a row, or null when the name is not a list. The same
        // seam for the list functions of an expression, which read these and not the joined text.
        Func<string, int, IReadOnlyList<string>?>? ItemsOf = null,
        // The column this build belongs to, when the caller is a one-row resolver with no stream
        // of its own to lend. Only a pack generator reads it: its body is seeded from the
        // column's identity. Under its own name rather than as a stream, because giving a
        // one-row build a stream switches on every whole-column layout inside it.
        string? ColumnStreamId = null,
        // The absolute row a one-row build is standing on, for the same reason.
        int? ColumnRow = null,
        // This build is ONE ROW of a bigger one — a pack generator's body, built for a single
        // row of the column that names it. The row is already folded into the body's seed; a
        // body that ALSO planned per row would draw from a stream the salt never meant.
        bool OneRow = false,
        // Set while building a column that takes part in a `uniq` — a field of a compound
        // `uniq="true"`, or a member of a `<uniq>` group. Its layouts are then dealt WHOLE-RUN
        // over the positions being built instead of in windows: uniq rearranges the run as a
        // whole, and a small group is only feasible when each share is exact over it.
        bool WholeRun = false,
        // The rows of the run a `_total` and `_last` answer for. A pack body may be built over a
        // group of them, and its builtins speak for the run, as the streaming engine's body does.
        // Null means the build's own count, as for a one-row build that names no run.
        int? Total = null,
        // The instants behind the date columns some offset measures from. Filled as the run goes,
        // like Columns.
        Dictionary<string, long?[]>? Instants = null,
        // What a date offset inside a `<case>` or an `if=` branch reads of a column beside it: the
        // same seam as the three above, over the instants.
        Func<string, Func<int, long?>?>? InstantsOf = null,
        // Columns of this build that somebody OUTSIDE it measures a date from: a pool's fields, the
        // column a pack prints. They keep their instants, as the ones measured from inside do.
        IReadOnlySet<string>? Measured = null,
        // The run's http columns. A `type="http"` generator asks it for its column and waits for
        // the batches it needs, right where the column is built — so a column declared below
        // reads the real answer.
        HttpColumn.Session? Http = null,
        // Columns of the ROW a per-row pool is built inside — the row's one value on every
        // member, the instant behind it where the row kept one, and its elements where the row holds
        // a list. A member reads a name that is
        // not one of its fields from here: the visit after the patient's own admission. The
        // validator has made sure none of them is also a field (TDC320).
        IReadOnlyDictionary<string, string[]>? Outer = null,
        IReadOnlyDictionary<string, long?[]>? OuterInstants = null,
        IReadOnlyDictionary<string, Func<int, IReadOnlyList<string>>>? OuterLists = null,
        // This build is the body of a pack generator, or a part of one: see BodyBuild. Read once,
        // by the build it was made for.
        BodyBuild? Body = null,
        // Set while building ONE ELEMENT of a repeating pattern with weighted choices: the
        // element's branches are dealt by the column, not by this one-value build.
        Func<Sfc32, string>? ElementWalk = null,
        // The rows of the run behind the positions of a build with no stream of its own: a record
        // drawn again for uniq="true" under a parent= stands on these, and reads its columns here.
        IReadOnlyList<int>? Rows = null,
        // The decks this build's `<distinct>` groups were dealt together. A layout on one of their
        // streams is dealt from the deck here (DistinctShares).
        JointDecks? Joint = null,
        // The most rows this build can ever have, when it is a pool's built again on every row; null
        // when a longer run may follow.
        int? MostRows = null)
    {
        /// <summary>The row of the run behind position <paramref name="i"/> of this build.</summary>
        /// <remarks>
        /// A build of ONE row with no stream of its own — a <c>&lt;distinct&gt;</c> drawing a cell
        /// again — still stands on a row, and what it reads beside itself is that row's.
        /// </remarks>
        internal int RowOf(PerRow.Stream? stream, int i) =>
            stream?.RowAt(i) ?? (OneRow && ColumnRow is { } only ? only + i : Rows?[i] ?? i);

        internal int RegexMax => Config.RegexMaxLength;

        internal string? Locale => Config.Locale;
    }

    /// <summary>
    /// What a pack generator's body asks of the build that a run does not.
    /// </summary>
    /// <param name="Prng">
    /// The generator the caller's column has reached. A run starts its own off the seed.
    /// </param>
    /// <param name="RunTotal">
    /// The rows of the run the body speaks for, which <c>_total</c> and <c>_last</c> answer with,
    /// however few of them it is built over.
    /// </param>
    /// <param name="Siblings">
    /// Every sequence of the body, when only some of them are being built. A column keeps more than
    /// its text when another one reads more — the instant behind a date, the value before a mask —
    /// and that reader may not be among these.
    /// </param>
    /// <param name="Instants">Where the build puts those instants, for whoever builds the rest.</param>
    internal sealed record BodyBuild(
        Sfc32 Prng, int RunTotal, IReadOnlyList<SequenceSpec> Siblings,
        Dictionary<string, long?[]> Instants);

    public static string Render(Config config) => Render(config, null, null, null);

    /// <summary>
    /// The same, reading packs and files from where the caller names and against a clock it pins.
    /// </summary>
    /// <remarks>
    /// The clock is a parameter because <c>value="today"</c> reads it, and a test that could not fix
    /// it would pass today and fail tomorrow. <paramref name="baseDir"/> is the config file's own
    /// folder, which is what a relative <c>src=</c> is relative to — not the process's working
    /// directory, or the same config would work from one shell and fail from another.
    /// </remarks>
    public static string Render(
        Config config, DataPacks? packs, long? nowMillis = null, string? baseDir = null) =>
        Run(config, packs, nowMillis, baseDir).Text();

    /// <summary>
    /// The same run, as something a caller can read rows out of as well as text.
    /// </summary>
    /// <remarks>
    /// Both views read the very same generated values, so the two can never disagree. The row view
    /// ignores <c>&lt;block&gt;</c> and the wrappers entirely — those describe a file format, and a
    /// row has no format.
    /// </remarks>
    public static IRowSource Run(
        Config config, DataPacks? packs, long? nowMillis = null, string? baseDir = null,
        Progress? onProgress = null)
    {
        var ctx = new Ctx(
            config,
            packs ?? DataPacks.Discover(),
            nowMillis ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            baseDir,
            // Shared across the whole render: two sequences naming one row key must land on the
            // same rows, whichever of them reaches the key first.
            new Dictionary<string, RowLinkPlan>(StringComparer.Ordinal));
        IReadOnlyDictionary<string, PoolTable> tables = BuildPoolTables(ctx);
        RunColumns columns = BuildColumns(ctx, tables);
        // What the fixtures and the assertions read: the run's columns, or blanks when it has no row.
        RunColumns shown = config.Count > 0 ? columns : NoRows.Cells(columns.Keys);

        // A service's answers marked uniq="true" are checked first, for the same reason.
        foreach (string name in HttpUniq.Sequences(config))
        {
            if (columns.TryGetValue(name, out string[]? column))
            {
                HttpUniq.Check(name, row => row < column.Length ? column[row] : null, config.Count);
            }
        }

        // The run is finished; now the config gets to check its own output — before a single
        // line is written, because a file that exists is a file someone will use.
        Assertions.Check(
            config,
            (name, row) => shown.TryGetValue(name, out string[]? c) && row < c.Length
                ? c[row]
                : null,
            shown.ContainsKey,
            shown.ListAt);

        return new MaterializedRows(config, columns, tables, onProgress);
    }

    /// <summary>Every column already built; text is rendered on demand from those same values.</summary>
    private sealed class MaterializedRows : IRowSource
    {
        private readonly Config _config;
        private readonly RunColumns _columns;
        private readonly IReadOnlyDictionary<string, PoolTable> _pools;
        private readonly Progress? _onProgress;

        internal MaterializedRows(
            Config config, RunColumns columns, IReadOnlyDictionary<string, PoolTable> pools,
            Progress? onProgress)
        {
            _config = config;
            _columns = columns;
            _pools = pools;
            _onProgress = onProgress;
            SequenceNames = columns.Keys
                .Where(name => !name.StartsWith('_') && !DrawnValues.IsDrawnName(name))
                .ToArray();
        }

        public int Count => _config.Count;

        public IReadOnlyList<string> SequenceNames { get; }

        public string? Value(string column, int row) =>
            _columns.TryGetValue(column, out string[]? values) && row >= 0 && row < values.Length
                ? values[row]
                : null;

        public bool Has(string column) => _columns.ContainsKey(column);

        public IReadOnlyList<string>? Items(string column, int row) =>
            _columns.ListAt(column, row);

        public string Text() => Emit(_config, _columns, _pools, _onProgress);

        public void WriteTo(TextWriter output) => output.Write(Text());
    }

    private static string Emit(
        Config config, RunColumns columns, IReadOnlyDictionary<string, PoolTable> pools,
        Progress? onProgress = null)
    {
        Fixtures fx = config.Fixtures;
        var eachInfo = new EachSources(Each.Lists(config.Sequences), pools);
        var result = new StringBuilder();
        RunColumns shown = config.Count > 0 ? columns : NoRows.Cells(columns.Keys);

        Emit(result, eachInfo, fx.Before, shown, 0, config.Inject);
        // About one report per half-percent: cheap enough to leave on always.
        int reportEvery = Math.Max(1, config.Count / 200);
        for (int row = 0; row < config.Count; row++)
        {
            if (onProgress is not null && row % reportEvery == 0)
            {
                onProgress("render", row, config.Count);
            }

            // Before the row is written, not after: a row that fails its own config's claim
            // should not reach the file when the engine can still help it.
            Assertions.CheckRow(
                config,
                (name, at) => columns.TryGetValue(name, out string[]? c) && at < c.Length
                    ? c[at]
                    : null,
                columns.ContainsKey,
                columns.ListAt,
                row);
            Emit(result, eachInfo, fx.BeforeBlock, columns, row, config.Inject);

            // Drop the suppressed lines first. A delimiter belongs between the lines that
            // survive, so deciding that up front is what keeps a separator off the last one.
            var active = new List<Line>();
            foreach (Line line in config.Block)
            {
                // An each= line asks its if= of every element instead, with the element in scope.
                // A <group> decides its own if= as a whole.
                if (line.IfExpr is null || line.Each is not null || line.IsGroup || Condition(line.IfExpr, columns, row))
                {
                    active.Add(line);
                }
            }

            // The OUTPUT lines, not the <line> ELEMENTS. One `<line each="Items">` produces as
            // many output lines as the list has elements, and the three per-line fixtures are
            // documented as wrapping "the lines of a record" — so they have to see what the
            // reader sees. They used to see the elements, and <delimiter_line> between the
            // repetitions of an each= line therefore did nothing at all: no comma between the
            // members of an array, in silence.
            var emitted = new List<string>();
            foreach (Line line in active)
            {
                emitted.AddRange(RenderLine(line, columns, row, config.Inject, eachInfo));
            }

            for (int i = 0; i < emitted.Count; i++)
            {
                Emit(result, eachInfo, fx.BeforeLine, columns, row, config.Inject);
                result.Append(emitted[i]);
                Emit(result, eachInfo, fx.AfterLine, columns, row, config.Inject);
                if (i < emitted.Count - 1)
                {
                    Emit(result, eachInfo, fx.DelimiterLine, columns, row, config.Inject);
                }
            }

            Emit(result, eachInfo, fx.AfterBlock, columns, row, config.Inject);
            if (row < config.Count - 1)
            {
                Emit(result, eachInfo, fx.DelimiterBlock, columns, row, config.Inject);
            }
        }

        Emit(result, eachInfo, fx.After, shown, Math.Max(0, config.Count - 1), config.Inject);
        // Said at the end as well as along the way: a phase a watcher sees CLOSE is a
        // phase it can tell from a stall. The sweep above reports every half-percent
        // and so stops short.
        onProgress?.Invoke("render", config.Count, config.Count);
        return result.ToString();
    }

    /// <summary>
    /// Compute every <c>&lt;pool&gt;</c> declared in the config, once, before any row exists.
    ///
    /// A pool is built by the ORDINARY column machinery with <c>Count</c> set to the member count
    /// instead of the row count — which is the whole reason a <c>&lt;uniq&gt;</c>, a
    /// <c>&lt;mix&gt;</c>, an <c>if=</c> or a <c>parent=</c> inside a pool behaves exactly as it
    /// does outside one, with nothing here to make it so.
    /// </summary>
    /// <summary>
    /// Publish a running total.
    ///
    /// Reads its source out of the columns rather than drawing anything: a running total
    /// consumes no randomness at all, which is why adding one leaves every other column
    /// exactly where it was.
    /// </summary>
    private static void RunningColumn(
        SequenceSpec spec, Dictionary<string, string?[]> columns, int count)
    {
        IReadOnlyDictionary<string, string> attrs = spec.Gen!.Attrs;
        string of = (attrs.GetValueOrDefault("of") ?? "").Trim();
        string? op = Accumulate.Read(attrs);
        if (op is null || !columns.TryGetValue(of, out string?[]? source))
        {
            return; // the validator reports both
        }

        string resetName = (attrs.GetValueOrDefault("reset") ?? "").Trim();
        string?[]? resetAt = resetName.Length == 0
            ? null
            : columns.GetValueOrDefault(resetName);
        string baseText = (attrs.GetValueOrDefault("base") ?? "").Trim();
        columns[spec.Name] = Accumulate.ApplyColumn(
            source.Take(count).ToArray(), op, baseText.Length == 0 ? null : baseText, resetAt);
    }

    /// <summary>
    /// Publish a statistic over the whole run: ONE value, on every row.
    /// </summary>
    /// <remarks>
    /// Reads its source out of the columns rather than drawing anything, exactly as a running
    /// total does — which is why adding one leaves every other column where it was.
    /// </remarks>
    /// <summary><c>&lt;gen type="formula"&gt;</c> — arithmetic over the columns beside it.</summary>
    /// <remarks>
    /// Resolved here for the same reason <c>running</c> and <c>stat</c> are: it reads columns
    /// that already exist, so every name in <c>expr=</c> has to be declared above. Unlike them it
    /// needs only its OWN row, which is why it also streams — unless it calls <c>prev()</c>, and
    /// then <paramref name="sequential"/> hands it the row before.
    /// </remarks>
    private static void FormulaColumn(
        SequenceSpec spec,
        Dictionary<string, string?[]> columns,
        int count,
        bool sequential,
        bool[] mask)
    {
        IReadOnlyDictionary<string, string> attrs = spec.Gen!.Attrs;
        string source = Formula.ExpressionOf(attrs);
        int? decimals = Formula.DecimalsOf(attrs);
        var values = new string?[count];
        for (int row = 0; row < count; row++)
        {
            // `parent=`: a row the parent did not pick stays empty, as in any other column. It
            // used to be skipped here, so the formula came out on every row.
            if (row < mask.Length && !mask[row])
            {
                values[row] = null;
                continue;
            }

            int here = row;
            // The previous row, and only under the mode that promises there IS one. The column's
            // own earlier cells live in `values` — they are not in `columns` until the loop ends —
            // so its own past is read from there and every other column from the dictionary.
            Func<string, string?>? previousAt = !sequential
                ? null
                : name =>
                {
                    if (here == 0)
                    {
                        return null; // no earlier row: prev() falls back to its initial value
                    }

                    if (name == spec.Name)
                    {
                        return values[here - 1];
                    }

                    return columns.TryGetValue(name, out string?[]? earlier)
                        && here - 1 < earlier.Length
                            ? earlier[here - 1]
                            : null;
                };
            values[row] = Formula.ValueAtRow(
                source,
                decimals,
                here,
                columns.ContainsKey,
                name => columns.TryGetValue(name, out string?[]? column) && here < column.Length
                    ? column[here]
                    : null,
                previousAt,
                name => (columns as RunColumns)?.ListAt(name, here));
        }

        columns[spec.Name] = values;
    }

    private static void StatColumn(
        SequenceSpec spec, Dictionary<string, string?[]> columns, int count)
    {
        IReadOnlyDictionary<string, string> attrs = spec.Gen!.Attrs;
        string of = (attrs.GetValueOrDefault("of") ?? "").Trim();
        string? op = Stat.ReadOp(attrs);
        if (op is null || !columns.TryGetValue(of, out string?[]? source))
        {
            return; // the validator reports both
        }

        int? decimals;
        try
        {
            decimals = Stat.ParseDecimals(attrs);
        }
        catch (StatException)
        {
            return; // a bad decimals= is a diagnostic, not a crash
        }

        string?[] values = source.Take(count).ToArray();
        Stat.RefuseNonNumeric(spec.Name, of, op, values);
        string answer = Stat.Statistic(values, op, decimals);
        var column = new string?[count];
        Array.Fill(column, answer);
        columns[spec.Name] = column;
    }

    internal static IReadOnlyDictionary<string, PoolTable> BuildPoolTables(Ctx ctx)
    {
        var tables = new Dictionary<string, PoolTable>(StringComparer.Ordinal);
        IReadOnlyDictionary<string, HashSet<string>> measured =
            Instants.MeasuredPoolFields(ctx.Config.Pools, ctx.Config.Sequences);
        foreach (PoolSpec spec in ctx.Config.Pools)
        {
            if (string.IsNullOrEmpty(spec.Name) || spec.Count < 1)
            {
                continue; // the validator already said so
            }

            // The pools already built — so a MEMBER can reference one, exactly as a row does.
            // Declaration order is the whole cycle check: a pool sees only the pools above it.
            tables[spec.Name] = BuildPoolTable(
                spec, spec.Count, Pool.PoolSeed(ctx.Config.Seed, spec.Name), ctx, tables,
                measured[spec.Name], null, null, null, null);
        }

        return tables;
    }

    /// <summary>
    /// One pool's table: <paramref name="count"/> members built from <paramref name="seed"/>.
    /// </summary>
    /// <remarks>
    /// Shared by the run-wide pools above and by a per-row pool, which calls it once per row with
    /// that row's size, a seed keyed by the row and the row's own columns as
    /// <paramref name="outer"/> — so the two kinds of pool cannot drift apart in what a member
    /// may hold. <paramref name="measured"/> names the fields somebody outside measures a date from,
    /// and <paramref name="mostMembers"/> says how many members the pool can have on any row.
    /// </remarks>
    internal static PoolTable BuildPoolTable(
        PoolSpec spec,
        int count,
        string seed,
        Ctx ctx,
        IReadOnlyDictionary<string, PoolTable> pools,
        IReadOnlySet<string> measured,
        IReadOnlyDictionary<string, string[]>? outer,
        IReadOnlyDictionary<string, long?[]>? outerInstants,
        IReadOnlyDictionary<string, Func<int, IReadOnlyList<string>>>? outerLists,
        int? mostMembers)
    {
        if (count < 1)
        {
            return new PoolTable(
                spec.Name, 0, Array.Empty<string>(),
                new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal));
        }

        var inner = new Config(
            count,
            seed,
            ctx.Config.Locale,
            ctx.Config.Inject,
            ctx.Config.RegexMaxLength,
            spec.Sequences,
            ctx.Config.Block,
            ctx.Config.Fixtures,
            ctx.Config.Mode,
            ctx.Config.Engine,
            spec.UniqGroups,
            spec.DistinctGroups);
        var instants = new Dictionary<string, long?[]>(StringComparer.Ordinal);
        RunColumns built = BuildColumns(
            new Ctx(
                inner,
                ctx.Packs,
                ctx.NowMillis,
                ctx.BaseDir,
                new Dictionary<string, RowLinkPlan>(StringComparer.Ordinal),
                Instants: instants,
                Measured: measured,
                Outer: outer,
                OuterInstants: outerInstants,
                OuterLists: outerLists,
                MostRows: mostMembers),
            pools);

        var fields = new List<string>();
        var columns = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var lists = new Dictionary<string, Func<int, IReadOnlyList<string>>>(StringComparer.Ordinal);
        foreach (SequenceSpec member in spec.Sequences)
        {
            // A member that references another pool publishes ONLY `name.field` — a record
            // has no value of its own — which is why the dotted keys are matched here too.
            foreach (KeyValuePair<string, string[]> pair in built)
            {
                if (pair.Key != member.Name
                    && !pair.Key.StartsWith(member.Name + ".", StringComparison.Ordinal))
                {
                    continue;
                }

                fields.Add(pair.Key);
                columns[pair.Key] = pair.Value.Select(v => v ?? "").ToArray();
                if (built.ListOf(pair.Key) is { } items)
                {
                    lists[pair.Key] = items;
                }
            }
        }

        return new PoolTable(
            spec.Name, count, fields, columns, lists,
            instants.Where(pair => measured.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal));
    }

    /// <summary>
    /// Publish one member of a pool per row, under <c>Ref.field</c> for every field it has.
    ///
    /// One pick per ROW, shared by every field: that is what makes the first name and the last
    /// name in a row belong to the same doctor. Not one pick per field, which is exactly how
    /// "Дмитрий Иванова" would get out.
    /// </summary>
    /// <summary>
    /// The members row <c>row</c> may draw from: all of them, or what a <c>filter=</c> leaves.
    /// </summary>
    /// <remarks>
    /// Its own method because three callers need the same answer — the reference itself, and a
    /// config-level <c>&lt;distinct&gt;</c> or <c>&lt;uniq&gt;</c> deciding which member each of
    /// its references may still take. The group draws again from what this returns MINUS what the
    /// row has already given away, which is why the set matters and not just the pick.
    /// </remarks>
    private static List<int> RefCandidates(
        string expression,
        (string Field, string Column)? equality,
        Dictionary<string, List<int>>? buckets,
        string poolName,
        PoolTable table,
        Dictionary<string, string[]> columns,
        int row)
    {
        if (expression.Length == 0)
        {
            var all = new List<int>(table.Count);
            for (int m = 0; m < table.Count; m++)
            {
                all.Add(m);
            }

            return all;
        }

        List<int> eligible;
        string detail;
        if (equality is not null && buckets is not null)
        {
            string wanted = columns.TryGetValue(equality.Value.Column, out string[]? driver)
                ? driver[row] ?? ""
                : "";
            eligible = buckets.TryGetValue(MatchKey.Of(wanted), out List<int>? found)
                ? found
                : new List<int>();
            detail = $" ({equality.Value.Column}=\"{wanted}\")";
        }
        else
        {
            eligible = new List<int>();
            var read = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int m = 0; m < table.Count; m++)
            {
                if (Evaluate.AsCondition(expression, new MemberScope(columns, table, m, row, read)))
                {
                    eligible.Add(m);
                }
            }

            detail = Pool.RowValuesDetail(read);
        }

        if (eligible.Count == 0)
        {
            throw new InvalidOperationException(
                Pool.NoCandidateMessage(poolName, expression, row, detail));
        }

        return eligible;
    }

    /// <summary>Draw one of <c>candidates</c> for <c>row</c>, on the reference's own stream.</summary>
    /// <remarks>
    /// Attempt 0 is the plain stream, so a reference in no group produces exactly what it always
    /// did. A repair draw is a NEW stream named for the attempt. Both names are part of the
    /// cross-language contract.
    /// </remarks>
    private static int DrawMember(
        string seed, string refName, List<int> candidates, int row, int attempt)
    {
        string stream = attempt == 0
            ? Pool.RefStream(refName)
            : $"{Pool.RefStream(refName)}#ed{attempt}";
        int slot = Seekable.NextInt(seed, stream, row, candidates.Count);
        return slot < candidates.Count ? candidates[slot] : 0;
    }

    /// <summary>What one reference in a group needs to answer for itself, gathered once.</summary>
    private sealed record GroupRef(
        string Name,
        string Pool,
        PoolTable Table,
        string Expression,
        (string Field, string Column)? Equality,
        Dictionary<string, List<int>>? Buckets,
        bool[] Mask);

    /// <summary>The references a group holds, or nothing when it holds fewer than two.</summary>
    private static List<GroupRef> GroupRefs(
        IReadOnlyList<string> group,
        Config config,
        Dictionary<string, string[]> columns,
        int count,
        IReadOnlyDictionary<string, PoolTable> tables)
    {
        var refs = new List<GroupRef>();
        foreach (string name in group)
        {
            SequenceSpec? spec = null;
            foreach (SequenceSpec s in config.Sequences)
            {
                if (string.Equals(s.Name, name, StringComparison.Ordinal))
                {
                    spec = s;
                    break;
                }
            }

            if (spec?.Gen is null || !string.Equals(spec.Gen.Type, "pool", StringComparison.Ordinal))
            {
                continue;
            }

            string poolName = (spec.Gen.Attr("value") ?? "").Trim();
            if (!tables.TryGetValue(poolName, out PoolTable? table) || table.Count < 1)
            {
                continue;
            }

            string expression = (spec.Gen.Attr("filter") ?? "").Trim();
            (string Field, string Column)? equality = expression.Length == 0
                ? null
                : Pool.ParseEqualityFilter(expression, table, columns.ContainsKey);
            Dictionary<string, List<int>>? buckets =
                equality is null ? null : Pool.BucketByField(table, equality.Value.Field);
            refs.Add(new GroupRef(
                name, poolName, table, expression, equality, buckets,
                ParentMask(spec, columns, count)));
        }

        return refs.Count < 2 ? new List<GroupRef>() : refs;
    }

    /// <summary><c>&lt;distinct&gt;</c> around two or more references to the same pool.</summary>
    /// <remarks>
    /// A record has no value of its own to compare, so the group keeps its promise by IDENTITY:
    /// no two of its references hand one row the same member. Settled while the members are being
    /// picked, not on the finished columns — a column declared after the group must read the
    /// repaired value. A collision draws again from what the row has not already given away.
    /// </remarks>
    private static Dictionary<string, int[]> PoolDistinctPicks(
        List<GroupRef> refs, Dictionary<string, string[]> columns, int count, string seed)
    {
        var outPicks = new Dictionary<string, int[]>(StringComparer.Ordinal);
        foreach (GroupRef r in refs)
        {
            var column = new int[count];
            Array.Fill(column, -1);
            outPicks[r.Name] = column;
        }

        for (int row = 0; row < count; row++)
        {
            var taken = new List<int>();
            foreach (GroupRef r in refs)
            {
                // A row this reference does not cover prints nothing, so it takes nothing:
                // counting it would let an absent column narrow a present one.
                if (!r.Mask[row])
                {
                    continue;
                }

                List<int> candidates = RefCandidates(
                    r.Expression, r.Equality, r.Buckets, r.Pool, r.Table, columns, row);
                int pick = DrawMember(seed, r.Name, candidates, row, 0);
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
                            + $"\"{r.Name}\" — the sequences in this group have taken every "
                            + $"candidate the pool offers. A group of {refs.Count} references "
                            + $"needs {refs.Count} members to choose from.");
                    }

                    pick = DrawMember(seed, r.Name, free, row, 1);
                }

                taken.Add(pick);
                outPicks[r.Name][row] = pick;
            }
        }

        return outPicks;
    }

    /// <summary><c>&lt;uniq&gt;</c> around two or more references to the same pool.</summary>
    /// <remarks>
    /// One axis further out than <c>&lt;distinct&gt;</c>: no two ROWS take the same combination
    /// of members. Kept by rearranging the picks rather than redrawing, so every reference keeps
    /// its multiset — and the fields follow, because a field is a pure function of the member.
    /// </remarks>
    private static Dictionary<string, int[]> PoolUniqPicks(
        List<GroupRef> refs, Dictionary<string, string[]> columns, int count, string seed)
    {
        var plain = new Dictionary<string, int[]>(StringComparer.Ordinal);
        foreach (GroupRef r in refs)
        {
            var column = new int[count];
            Array.Fill(column, -1);
            for (int row = 0; row < count; row++)
            {
                if (!r.Mask[row])
                {
                    continue;
                }

                List<int> candidates = RefCandidates(
                    r.Expression, r.Equality, r.Buckets, r.Pool, r.Table, columns, row);
                column[row] = DrawMember(seed, r.Name, candidates, row, 0);
            }

            plain[r.Name] = column;
        }

        // As for scalars: only a row where every reference is absent has no combination, and an
        // absent one stays absent on its row.
        var rows = new List<int>();
        for (int row = 0; row < count; row++)
        {
            if (refs.Exists(r => plain[r.Name][row] >= 0))
            {
                rows.Add(row);
            }
        }

        if (rows.Count == 0)
        {
            return plain;
        }

        List<int[]> picks = refs.ConvertAll(r => plain[r.Name]);
        (RowAnswer? key, List<RowAnswer?> each) = GroupTies.Free(refs.Count).Keys(
            ReaderOf(columns, null),
            picks.ConvertAll(column => Filled(rows, row => column[row] >= 0)));
        UniqBlocks.Arrangement arranged = UniqBlocks
            .Cut(rows, key, each)
            .Arrange(picks.ConvertAll(column => (IReadOnlyList<string>)rows.ConvertAll(
                row => column[row] < 0
                    ? string.Empty
                    : column[row].ToString(CultureInfo.InvariantCulture))));
        if (arranged.Distinct < rows.Count)
        {
            string label = string.Join(" × ", refs.ConvertAll(r => r.Name));
            throw new InvalidOperationException(
                UniqGroupMessage(label, rows.Count, arranged.Distinct));
        }

        for (int m = 0; m < refs.Count; m++)
        {
            int[] column = plain[refs[m].Name];
            for (int k = 0; k < rows.Count; k++)
            {
                if (column[rows[k]] >= 0)
                {
                    column[rows[k]] = int.Parse(
                        arranged.Columns[m][k], CultureInfo.InvariantCulture);
                }
            }
        }

        return plain;
    }

    /// <summary>
    /// A reference to a group pool: row <c>i</c> takes one member of ITS GROUP's table.
    /// </summary>
    /// <remarks>
    /// The pick is the ordinary one — <c>filter=</c> and all — over the table the row's group has,
    /// so a patient seen on Monday gets one of Monday's doctors. A filter's buckets are the
    /// table's, so they are worked out again when the table changes. A row with no group, or a
    /// group with no members, reads blank. Never in a config-level group nor drawn without
    /// replacement: the validator refuses both (TDC325, TDC218).
    /// </remarks>
    private static void GroupPoolReference(
        SequenceSpec spec,
        string poolName,
        RowPoolAccess access,
        RunColumns columns,
        IReadOnlySet<string> measured,
        Dictionary<string, long?[]> instants,
        bool[] mask,
        int count,
        string seed)
    {
        string expression = (spec.Gen!.Attr("filter") ?? "").Trim();
        PoolTable? pickerTable = null;
        (string Field, string Column)? equality = null;
        Dictionary<string, List<int>>? buckets = null;
        var values = new string[access.Fields.Count][];
        for (int f = 0; f < values.Length; f++)
        {
            values[f] = new string[count];
        }

        // Which member each row took, kept only for a field that can hold a list on one member.
        int[]? members = access.ListFields.Count == 0 ? null : new int[count];
        long?[]?[] dates = access.Fields
            .Select(field => measured.Contains(spec.Name + "." + field) ? new long?[count] : null)
            .ToArray();
        if (members is not null)
        {
            Array.Fill(members, -1);
        }

        for (int row = 0; row < count; row++)
        {
            if (!mask[row])
            {
                continue;
            }

            PoolTable table = access.TableAt(row);
            if (table.Count < 1)
            {
                continue;
            }

            if (!ReferenceEquals(table, pickerTable))
            {
                equality = expression.Length == 0
                    ? null
                    : Pool.ParseEqualityFilter(expression, table, columns.ContainsKey);
                buckets = equality is null ? null : Pool.BucketByField(table, equality.Value.Field);
                pickerTable = table;
            }

            List<int> eligible =
                RefCandidates(expression, equality, buckets, poolName, table, columns, row);
            int m = DrawMember(seed, spec.Name, eligible, row, 0);
            if (members is not null)
            {
                members[row] = m;
            }

            for (int f = 0; f < values.Length; f++)
            {
                values[f][row] = table.Columns.TryGetValue(access.Fields[f], out IReadOnlyList<string>? c)
                    ? (m < c.Count ? c[m] : "")
                    : "";
                if (dates[f] is { } moments && table.Instants.TryGetValue(access.Fields[f], out long?[]? of))
                {
                    moments[row] = of[m];
                }
            }
        }

        for (int f = 0; f < values.Length; f++)
        {
            string field = access.Fields[f];
            columns[spec.Name + "." + field] = values[f];
            if (dates[f] is { } moments)
            {
                instants[spec.Name + "." + field] = moments;
            }

            if (members is not null && access.ListFields.Contains(field))
            {
                columns.ListOf(spec.Name + "." + field, row => ElementsOf(
                    members[row] < 0 ? null : access.TableAt(row).ListAt(field, members[row])));
            }
        }
    }

    /// <summary>The elements a member holds; none for a row that took no member.</summary>
    private static IReadOnlyList<string> ElementsOf(IReadOnlyList<string>? items) =>
        items ?? Array.Empty<string>();

    private static void PoolReference(
        SequenceSpec spec,
        RunColumns columns,
        IReadOnlySet<string> measured,
        Dictionary<string, long?[]> instants,
        bool[] mask,
        int count,
        IReadOnlyDictionary<string, PoolTable> tables,
        string seed,
        Config? config,
        Dictionary<string, int[]>? groupPicks)
    {
        string poolName = (spec.Gen!.Attr("value") ?? "").Trim();
        if (columns.RowPools.TryGetValue(poolName, out RowPoolAccess? lived) && lived.IsGroup)
        {
            GroupPoolReference(
                spec, poolName, lived, columns, measured, instants, mask, count, seed);
            return;
        }

        if (!tables.TryGetValue(poolName, out PoolTable? table) || table.Count < 1)
        {
            return; // unknown pool — the validator reports it
        }

        string expression = (spec.Gen.Attr("filter") ?? "").Trim();
        (string Field, string Column)? equality = expression.Length == 0
            ? null
            : Pool.ParseEqualityFilter(expression, table, columns.ContainsKey);
        Dictionary<string, List<int>>? buckets =
            equality is null ? null : Pool.BucketByField(table, equality.Value.Field);

        // A `<distinct>` or `<uniq>` around this reference decides its picks, and decides them
        // for the whole group at once — a later member needs the ones before it, and a pick is
        // not a column anybody could read back.
        if (config is not null && groupPicks is not null && !groupPicks.ContainsKey(spec.Name))
        {
            for (int kind = 0; kind < 2; kind++)
            {
                IReadOnlyList<IReadOnlyList<string>> groups =
                    kind == 0 ? config.EnvDistinctGroups : config.EnvUniqGroups;
                foreach (IReadOnlyList<string> group in groups)
                {
                    if (!group.Contains(spec.Name))
                    {
                        continue;
                    }

                    List<GroupRef> refs = GroupRefs(group, config, columns, count, tables);
                    if (refs.Count == 0)
                    {
                        continue;
                    }

                    Dictionary<string, int[]> settled = kind == 0
                        ? PoolDistinctPicks(refs, columns, count, seed)
                        : PoolUniqPicks(refs, columns, count, seed);
                    foreach (KeyValuePair<string, int[]> entry in settled)
                    {
                        groupPicks[entry.Key] = entry.Value;
                    }
                }
            }
        }

        // A group settled this reference's picks; take them and draw nothing. `uniq="true"` —
        // valid only inside a pool — settles them too: the members of THIS pool take different
        // members of the referenced one, drawn without replacement.
        int[]? settledPicks = groupPicks is null ? null
            : groupPicks.TryGetValue(spec.Name, out int[]? found) ? found : null;
        if (spec.Uniq)
        {
            settledPicks = new int[count];
            Pool.DistinctMembers(spec.Name, poolName, table.Count, mask, seed, settledPicks);
        }

        var members = settledPicks ?? new int[count];
        for (int row = 0; settledPicks is null && row < count; row++)
        {
            if (!mask[row])
            {
                members[row] = -1;
                continue;
            }

            List<int> eligible =
                RefCandidates(expression, equality, buckets, poolName, table, columns, row);
            members[row] = DrawMember(seed, spec.Name, eligible, row, 0);
        }

        foreach (string field in table.Fields)
        {
            IReadOnlyList<string> column =
                table.Columns.TryGetValue(field, out IReadOnlyList<string>? c)
                    ? c
                    : Array.Empty<string>();
            var values = new string[count];
            for (int row = 0; row < count; row++)
            {
                int m = members[row];
                values[row] = m < 0 ? null! : (m < column.Count ? column[m] : "");
            }

            columns[spec.Name + "." + field] = values;
            if (table.Lists.TryGetValue(field, out Func<int, IReadOnlyList<string>>? items))
            {
                // The member's own elements: the row took the whole member, lists and all.
                columns.ListOf(
                    spec.Name + "." + field,
                    row => ElementsOf(members[row] < 0 ? null : items(members[row])));
            }

            // And the member's own date, whatever the pool printed it as.
            if (measured.Contains(spec.Name + "." + field)
                && table.Instants.TryGetValue(field, out long?[]? dates))
            {
                instants[spec.Name + "." + field] =
                    members.Select(m => m < 0 ? null : dates[m]).ToArray();
            }
        }
    }

    /// <summary>
    /// A candidate member's fields first, then the row's columns.
    ///
    /// A qualified <c>Pool.field</c> always means the member's field. A name that is both a field
    /// and a column is refused by the validator, so this never has to guess.
    /// </summary>
    private sealed class MemberScope : Evaluate.IScope
    {
        private readonly Dictionary<string, string[]> columns;
        private readonly PoolTable table;
        private readonly int member;
        private readonly int row;

        /// <summary>The ROW columns the filter read — see <c>Pool.RowValuesDetail</c>.</summary>
        private readonly Dictionary<string, string> read;

        public MemberScope(
            Dictionary<string, string[]> columns,
            PoolTable table,
            int member,
            int row,
            Dictionary<string, string> read)
        {
            this.columns = columns;
            this.table = table;
            this.member = member;
            this.row = row;
            this.read = read;
        }

        public bool Has(string name) => Field(name) is not null || this.columns.ContainsKey(name);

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

            IReadOnlyList<string>? items = (this.columns as RunColumns)?.ListAt(name, this.row);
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

            if (!this.columns.TryGetValue(name, out string[]? column))
            {
                return "";
            }

            string value = column[this.row] ?? "";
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
    /// The columns of a run. The pools come in already built — a run's own, which its
    /// <c>each=</c> lines print as well, or the outer run's, which is how a POOL body is
    /// materialised so that one of its members can draw from a pool declared above it.
    /// </summary>
    internal static RunColumns BuildColumns(
        Ctx ctx, IReadOnlyDictionary<string, PoolTable>? prebuilt)
    {
        Config config = ctx.Config;
        int count = config.Count;
        BodyBuild? body = ctx.Body;
        ctx = ctx with { Body = null };
        int runTotal = body?.RunTotal ?? count;
        IReadOnlyList<SequenceSpec> siblings = body?.Siblings ?? config.Sequences;
        // Before a single row exists: can the uniq groups cover `count` at all? The post-build
        // check asks the same question over the finished columns, which means reaching it costs
        // the allocation this refusal is meant to save.
        CheckEnvUniqCapacity(config, count);

        // The columns, and beside them what only some columns know: a list's elements, and the
        // table each row built for a per-row pool.
        var columns = new RunColumns();
        // A config-level group over pool references settles every one of its members at once,
        // the first time any of them is reached: a later member needs the picks of the ones
        // before it, and a pick is not a column to read back.
        var poolGroupPicks = new Dictionary<string, int[]>(StringComparer.Ordinal);
        // The REAL value behind a date's text, for the columns some offset measures from.
        //
        // A date cell holds a PRESENTATION: `02/03/2026` in an en locale, `03.02.2026` in a ru
        // one, `March 2` under format="MMMM D". Reading a date back out of that is guesswork at
        // best and impossible at worst — the last form has thrown the year away. So the column
        // that produced it keeps what it actually generated, and an offset measures from THAT.
        // Only the columns named by some `of=` are kept, so a config with no offset pays nothing.
        // The caller hands the dictionary in when it wants to read what is left in it.
        Dictionary<string, long?[]> instants =
            body?.Instants ?? ctx.Instants ?? new Dictionary<string, long?[]>(StringComparer.Ordinal);
        // An offset inside a `<case>` or an `if=` branch counts too, and so does one outside.
        HashSet<string> measured = Instants.Measured(siblings);
        measured.UnionWith(ctx.Measured ?? new HashSet<string>());

        // Handed to every builder below, so a nested <switch> can look its subject up. The
        // dictionary is filled as the loop runs and read only when a row is resolved, by which
        // time the subject — declared earlier, as the validator insists — is in it.
        // The same dictionary answers the sibling seam: a parameter expression may only name a
        // column DECLARED ABOVE it (TDC240), so whatever it reads is already in here by the time
        // the column that reads it is built.
        ctx = ctx with
        {
            Columns = columns,
            HasSibling = columns.ContainsKey,
            SiblingAt = (name, row) =>
                columns.TryGetValue(name, out string[]? column) && row < column.Length
                    ? column[row]
                    : null,
            ItemsOf = columns.ListAt,
            Instants = instants,
            InstantsOf = name => DateOffset.ReaderOf(instants.GetValueOrDefault(name)),
            // Said of this build's columns, not of a pack body built inside one of them.
            Measured = null,
            Http = ctx.Http ?? new HttpColumn.Session(ctx.Config.Seed, ctx.BaseDir ?? "."),
        };

        // Built-ins first. They are positional, consume no randomness, and are therefore
        // identical for a given count no matter what else the config does.
        var counts = new string[count];
        var first = new string[count];
        var last = new string[count];
        var total = new string[count];
        for (int i = 0; i < count; i++)
        {
            counts[i] = (i + 1).ToString(CultureInfo.InvariantCulture);
            first[i] = i == 0 ? "true" : "false";
            last[i] = i == runTotal - 1 ? "true" : "false";
            total[i] = runTotal.ToString(CultureInfo.InvariantCulture);
        }

        columns["_count"] = counts;
        columns["_first"] = first;
        columns["_last"] = last;
        columns["_total"] = total;

        // A per-row pool's members are built inside a row: the row's columns are theirs to read,
        // after the builtins, which stay the pool's own — `_count` here is the member's place.
        foreach (KeyValuePair<string, string[]> outer in ctx.Outer
                     ?? new Dictionary<string, string[]>(StringComparer.Ordinal))
        {
            columns[outer.Key] = outer.Value;
        }

        foreach (KeyValuePair<string, long?[]> outer in ctx.OuterInstants
                     ?? new Dictionary<string, long?[]>(StringComparer.Ordinal))
        {
            instants[outer.Key] = outer.Value;
        }

        foreach (KeyValuePair<string, Func<int, IReadOnlyList<string>>> outer in ctx.OuterLists
                     ?? new Dictionary<string, Func<int, IReadOnlyList<string>>>(
                         StringComparer.Ordinal))
        {
            columns.ListOf(outer.Key, outer.Value);
        }

        Sfc32 prng = body?.Prng ?? Prng.Prng.Create(config.Seed);
        // The run every pack body inside this build speaks for, as `_total` and `_last` do here.
        ctx = ctx with { Total = runTotal };

        // A column that takes part in a uniq is dealt over the whole run — see `WholeRun` on the
        // context for why uniq keeps that guarantee.
        var uniqMembers = new HashSet<string>(
            config.EnvUniqGroups.SelectMany(group => group), StringComparer.Ordinal);
        Ctx listing = ctx;
        ctx = ctx with
        {
            // One row built on its own is dealt by a draw, not from the column's deck.
            Joint = ctx.OneRow && count == 1
                ? null
                : DistinctShares.JointDecksOf(
                    config, uniqMembers, gen => ListedValues(gen, listing),
                    ctx.MostRows ?? long.MaxValue),
        };
        Ctx baseCtx = ctx;

        // Pools first, and off a DERIVED seed. A pool must be invisible to every column it does
        // not feed: adding one leaves the ids, the ages and the names exactly where they were, so
        // an old snapshot still matches.
        IReadOnlyDictionary<string, PoolTable> tables = prebuilt ?? BuildPoolTables(ctx);

        // Env-level groups are settled the moment their last member exists, not after the whole
        // table: a column declared below a group reads its members, and has to read the values
        // the group leaves behind. Settled after the loop, a <uniq> rearranged B under a pool
        // lookup that had already picked by the old B, and a formula of a <distinct> member kept
        // the value the group then repaired. Members sit together inside their group's tag and a
        // column reads only what is declared above it, so "after the last member" is early enough
        // for every reader. Both draw from keyed streams, so settling earlier moves no other column.
        var groups = new PendingGroups(config);
        var settler = new DrawnValues.Settler(config, name => columns.Remove(DrawnValues.Name(name)));
        for (int index = 0; index < config.Sequences.Count; index++)
        {
            settler.Reach(index);
            groups.Settle(index, baseCtx, columns, count, uniqMembers);
            SequenceSpec spec = config.Sequences[index];
            IReadOnlyList<Field> uniqFields = UniqShape.Fields(spec);
            ctx = uniqMembers.Contains(spec.Name) || uniqFields.Count > 0
                ? baseCtx with { WholeRun = true }
                : baseCtx;
            bool[] mask = ParentMask(spec, columns, count);

            // In the order of the file: a row's place in this list is its number in the group.
            List<int> rows = PerRow.RowsOf(mask);
            int applicable = rows.Count;
            PerRow.Stream Named(string id) => new(config.Seed, id, rows);
            IReadOnlyList<string> UniqueValues(string name, Gen gen) =>
                applicable == 0
                    ? Array.Empty<string>()
                    : UniqSimple.Build(
                        name, gen, applicable, OwnStream(config.Seed, name),
                        ctx.Packs, ctx.Config.Locale, ctx.BaseDir, ctx.RegexMax,
                        ctx.OneRow && applicable == 1 ? null : Named(name));

            // A pool built again for every row, at its place among the columns: it reads the
            // ones above it, and the ones below read it back by its fields.
            if (spec.RowPool is not null)
            {
                string renew = spec.RowPool.Lifetime is GroupLifetime.Renew r ? r.Expression : "";
                RowPoolColumns.Build(
                    spec.RowPool, columns, count, ctx, tables, instants,
                    row => Condition(renew, columns, row));
                continue;
            }

            // A reference to a <pool>: this row gets one member, and every field of that member
            // is published under `Ref.field`. Resolved HERE, in declaration order, so a later
            // `<switch on="Doc.city">` finds the field already registered.
            if (spec.Gen is not null && spec.Gen.Type == "pool")
            {
                PoolReference(
                    spec, columns, measured, instants, mask, count, tables, config.Seed, config,
                    poolGroupPicks);
                continue;
            }

            // A running total down a column. Resolved HERE, in declaration order, so it reads
            // a column that already exists — which is also why `of=` must name a sequence
            // declared above it.
            if (spec.Gen is not null && spec.Gen.Type == "running")
            {
                RunningColumn(spec, columns!, count);
                continue;
            }

            // Arithmetic over the columns beside it. Resolved here for the same reason as the
            // two below: it reads columns that already exist, so every name in `expr=` has to be
            // declared above. Unlike them it needs only its OWN row, which is why it also
            // streams.
            if (spec.Gen is not null && spec.Gen.Type == "formula")
            {
                FormulaColumn(spec, columns!, count, config.InOrder, mask);
                continue;
            }

            // A statistic over the whole run. Resolved here for the same reason and by the same
            // rule: it reads a column that already exists, so `of=` has to name one above it.
            if (spec.Gen is not null && spec.Gen.Type == "stat")
            {
                StatColumn(spec, columns!, count);
                continue;
            }

            // A date measured from another date, for the same reason and by the same rule: it
            // reads a column that already exists.
            if (spec.Gen is not null && DateOffset.IsOffset(spec.Gen.Type, spec.Gen.Attrs))
            {
                string of = DateOffset.SourceOf(spec.Gen.Attrs);
                if (columns.TryGetValue(of, out string[]? offsetSource))
                {
                    (string[] offsetValues, long?[]? own) = DateOffset.Build(
                        spec.Name,
                        spec.Gen.Attrs,
                        offsetSource,
                        instants.GetValueOrDefault(of),
                        count,
                        config.Seed,
                        ctx.Locale,
                        measured.Contains(spec.Name),
                        columns,
                        mask);
                    // `parent=` blanks the rows its parent did not pick — AFTER the build. Each
                    // row's draw is keyed by the row, so a blanked row moves nothing either way.
                    for (int row = 0; row < count && row < mask.Length; row++)
                    {
                        if (mask[row])
                        {
                            continue;
                        }

                        if (row < offsetValues.Length)
                        {
                            offsetValues[row] = null!;
                        }

                        if (own is not null && row < own.Length)
                        {
                            own[row] = null;
                        }
                    }

                    columns[spec.Name] = offsetValues;
                    if (own is not null)
                    {
                        instants[spec.Name] = own;
                    }
                }

                continue;
            }

            // Named one by one rather than as "that shape": each is a separate piece of work,
            // and a single message would hide which one is actually holding a config up.
            if (spec.IsComputed)
            {
                // Derived, not drawn: it reads the columns already built and takes no randomness,
                // which is why declaration order alone decides what it can see.
                var derived = new string[count];
                for (int i = 0; i < count; i++)
                {
                    derived[i] = mask[i] ? ComputeRow(spec, columns, i) : null!;
                }

                columns[spec.Name] = derived;
                continue;
            }

            if (spec.IsConditional)
            {
                long?[]? dates = measured.Contains(spec.Name) ? new long?[count] : null;
                columns[spec.Name] = Conditional(
                    spec, count, prng, columns, ctx, mask, dates,
                    out Dictionary<string, string[]> flagCols, out int[] winners);
                if (dates is not null)
                {
                    instants[spec.Name] = dates;
                }

                if (ListItems.BranchesHoldList(spec.Branches!))
                {
                    string?[] joins =
                        spec.Branches!.Select(branch => ListItems.SeparatorOf(branch.Gen)).ToArray();
                    columns.ListOf(
                        spec.Name, row => winners[row] < 0 ? null : joins[winners[row]]);
                }

                foreach (KeyValuePair<string, string[]> flag in flagCols)
                {
                    columns[flag.Key] = flag.Value;
                }

                // A constant field is the same text on every row, whichever branch fired or
                // none, as a constant is in any body; it costs no draw. Outside the parent's
                // rows it is empty, as every child's columns are.
                foreach (ConstantField constant in spec.Constants ?? Array.Empty<ConstantField>())
                {
                    var constantValues = new string[count];
                    for (int i = 0; i < count; i++)
                    {
                        constantValues[i] = mask[i] ? constant.Text : null!;
                    }

                    columns[spec.Name + "." + constant.Name] = constantValues;
                }
                continue;
            }

            if (spec.IsMix)
            {
                var flags = new bool[applicable];
                CellNotes? notes = CellNotes.Of(
                    applicable, ListItems.MixHoldsList(spec.Mix!), measured.Contains(spec.Name));
                // The '#switch' suffix is a stable historical key: the streaming engine spells
                // it that way so a <mix> keeps the values of the <switch> it replaced.
                columns[spec.Name] = Spread(
                    rows,
                    MixValues(
                        spec.Mix!, applicable, prng, flags, ctx, Named(spec.Name + "#switch"),
                        notes),
                    count);
                if (notes?.Separators is { } separators)
                {
                    string?[] byRow = OverRows(rows, separators, count);
                    columns.ListOf(spec.Name, row => byRow[row]);
                }

                if (notes?.Instants is { } dates)
                {
                    instants[spec.Name] = Instants.Over(rows, dates, count);
                }

                string? flagName = spec.Mix!.Flag;
                if (!string.IsNullOrWhiteSpace(flagName))
                {
                    // The ground-truth companion: which rows took a case declared anomalous. It
                    // shares the parent mask, so the label is absent exactly where the value is.
                    columns[flagName] = Spread(
                        rows, flags.Select(on => on ? "true" : "false").ToList(), count);
                }

                continue;
            }

            if (spec.IsSwitch)
            {
                CellNotes? notes = CellNotes.Of(
                    count, ListItems.SwitchHoldsList(spec.SwitchSpec!), measured.Contains(spec.Name));
                columns[spec.Name] = SwitchValues(
                    spec.SwitchSpec!, count, rows, prng, columns, ctx, spec.Name, notes);
                if (notes?.Separators is { } separators)
                {
                    columns.ListOf(spec.Name, row => separators[row]);
                }

                if (notes?.Instants is { } dates)
                {
                    instants[spec.Name] = dates;
                }

                continue;
            }

            if (spec.IsComposed)
            {
                // The body in declaration order — one pass, because the order the gens draw in is
                // part of the contract and taking the named ones first would shift every column
                // after this sequence.
                var composed = new string[applicable];
                Array.Fill(composed, "");
                var built = new Dictionary<string, List<string>>(StringComparer.Ordinal);

                // `uniq="true"` on a composed value. A concatenation is unique exactly when the
                // join is injective — true when ONE part is drawn and the rest are constants,
                // because appending a constant cannot make two different draws collide. Two drawn
                // parts is the variable-width trap and the validator refuses it (TDC220), so this is
                // null there. A counter is unique already and keeps its build.
                List<Item> drawnParts = spec.Items!
                    .Where(i => i.Gen is not null && i.Field is null).ToList();
                Item? uniqPart =
                    UniqShape.NeedsColumn(spec) && drawnParts.Count == 1 ? drawnParts[0] : null;

                // Unnamed parts are numbered among ALL parts, literals included, because that is
                // how the streaming engine numbers them.
                int unnamed = 0;
                var dates = new DateKeeper(measured, spec.Name);
                Gen? sole = ListItems.SoleItem(spec.Items);

                foreach (Item item in spec.Items!)
                {
                    if (item.ConstantName is not null)
                    {
                        // A constant costs no draw at all — that is the whole reason it exists
                        // rather than a one-value generator.
                        built[item.ConstantName] =
                            Enumerable.Repeat(item.Text ?? "", applicable).ToList();
                        continue;
                    }

                    if (item.Text is not null)
                    {
                        for (int i = 0; i < applicable; i++)
                        {
                            composed[i] += item.Text;
                        }

                        continue;
                    }

                    if (item.Field is not null)
                    {
                        built[item.Field.Name] = applicable == 0
                            ? new List<string>()
                            : ColumnValues(
                                item.Field.Gen, applicable, prng, ctx,
                                Named($"{spec.Name}.{item.Field.Name}"), null,
                                dates.OfField(item.Field.Name)).ToList();
                        continue;
                    }

                    PerRow.Stream part = Named($"{spec.Name}#p{unnamed}");
                    unnamed++;

                    IReadOnlyList<string> drawn;
                    if (applicable == 0)
                    {
                        drawn = Array.Empty<string>();
                    }
                    else if (ReferenceEquals(item, uniqPart))
                    {
                        drawn = UniqSimple.Build(
                            spec.Name, item.Gen!, applicable, OwnStream(config.Seed, spec.Name),
                            ctx.Packs, ctx.Config.Locale, ctx.BaseDir, ctx.RegexMax,
                            ctx.OneRow && applicable == 1 ? null : part);
                    }
                    else
                    {
                        drawn = ColumnValues(
                            item.Gen!, applicable, prng, ctx, part, null,
                            ReferenceEquals(item.Gen, sole) ? dates.OfValue() : null);
                    }

                    for (int i = 0; i < applicable; i++)
                    {
                        composed[i] += drawn[i];
                    }
                }

                if (spec.DistinctGroups is not null)
                {
                    // The groups name FIELDS, and a composed body carries its fields in `Items` —
                    // so the constraint is checked against a spec that spells them out.
                    EnforceDistinct(
                        spec with { Fields = FieldsOf(spec.Items!) }, built, applicable, ctx,
                        rows, dates.Fields);
                }

                // Nothing but named fields, with constants or literals beside them: the attribute
                // asks of them what it asks of a plain compound, that no combination repeats.
                if (uniqFields.Count > 0 && applicable > 0)
                {
                    EnforceUniqRedrawing(
                        spec with { Fields = uniqFields }, built, applicable, prng, ctx, dates.Fields,
                        rows);
                }

                // Only when something unnamed actually composed it. A body of nothing but named
                // items has no value of its own, and ${{Name}} stays the literal marker that says
                // you meant a field.
                if (ComposesOwnValue(spec.Items!))
                {
                    columns[spec.Name] = Spread(rows, composed, count);
                    columns.ListOf(spec.Name, ListItems.SoleItem(spec.Items));
                }

                foreach (KeyValuePair<string, List<string>> entry in built)
                {
                    columns[spec.Name + "." + entry.Key] = Spread(rows, entry.Value, count);
                }

                foreach (Field field in FieldsOf(spec.Items!))
                {
                    columns.ListOf(spec.Name + "." + field.Name, field.Gen);
                }

                dates.Publish(instants, rows, count);
                continue;
            }

            if (spec.IsCompound)
            {
                // Every field draws from the SHARED stream, in declaration order. That is what
                // keeps a compound coherent: the city and the postcode of one generated address
                // belong to the same row, not to two independent ones. Interleaving them
                // differently would still produce plausible values and pair the wrong ones.
                var produced = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                var dates = new DateKeeper(measured, spec.Name);
                foreach (Field field in spec.Fields!)
                {
                    produced[field.Name] = applicable == 0
                        ? new List<string>()
                        : ColumnValues(
                            field.Gen, applicable, prng, ctx,
                            Named($"{spec.Name}.{field.Name}"), null,
                            dates.OfField(field.Name)).ToList();
                }

                if (spec.DistinctGroups is not null)
                {
                    EnforceDistinct(spec, produced, applicable, ctx, rows, dates.Fields);
                }

                if (spec.Uniq)
                {
                    EnforceUniqRedrawing(
                        spec, produced, applicable, prng, ctx, dates.Fields, rows);
                }

                foreach (Field field in spec.Fields!)
                {
                    columns[spec.Name + "." + field.Name] =
                        Spread(rows, produced[field.Name], count);
                    columns.ListOf(spec.Name + "." + field.Name, field.Gen);
                }

                dates.Publish(instants, rows, count);
                continue;
            }

            // What the column drew, kept beside what its cells print, for the children that name
            // it. Keyed by the column's own name, a second build draws what the first one drew.
            if (DrawnValues.KeptBeside(spec, siblings) is { } drawnGen)
            {
                IReadOnlyList<string> asDrawn =
                    applicable == 0 ? Array.Empty<string>()
                    : DrawsWithoutReplacement(spec) ? UniqueValues(spec.Name, drawnGen)
                    : ColumnValues(drawnGen, applicable, prng, ctx, Named(spec.Name));
                columns[DrawnValues.Name(spec.Name)] = Spread(rows, asDrawn, count);
            }

            var kept = new DateKeeper(measured, spec.Name);
            if (DrawsWithoutReplacement(spec))
            {
                columns[spec.Name] = Spread(rows, UniqueValues(spec.Name, spec.Gen!), count);
                continue;
            }

            var anomalyFlags = new bool[applicable];
            Repeat.Spec? repeat = Repeat.Parse(spec.Gen!.Attrs);
            PerRow.Stream stream = Named(spec.Name);
            string anomalyFlagName = (spec.Gen!.Attr("anomaly_flag") ?? "").Trim();
            bool flagNamed = anomalyFlagName.Length > 0;

            // With `repeat` the anomaly label is a LIST parallel to the values, saying which
            // ELEMENT spiked rather than merely that one did.
            List<string>? repeatFlags = null;
            IReadOnlyList<string> values;
            if (applicable == 0)
            {
                values = Array.Empty<string>();
            }
            else if (repeat is { } r)
            {
                repeatFlags = flagNamed ? new List<string>() : null;
                values = RepeatValues(spec.Gen, r, applicable, prng, ctx, stream, repeatFlags);
                // No anomaly= to label: the flag column stays the plain `false` per row.
                repeatFlags = repeatFlags is { Count: > 0 } ? repeatFlags : null;
            }
            else
            {
                values = ColumnValues(
                    spec.Gen!, applicable, prng, ctx, stream, anomalyFlags, kept.OfValue());
            }

            kept.Publish(instants, rows, count);
            columns[spec.Name] = Spread(rows, values, count);
            // The list functions read a repeating column's elements rather than its text.
            columns.ListOf(spec.Name, spec.Gen);

            if (flagNamed)
            {
                // The ground-truth companion: which rows the run chose to spike. It shares the
                // parent mask, so the label is absent exactly where the value is — a detector
                // trained on this cannot learn from a label the data never had.
                columns[anomalyFlagName] = Spread(
                    rows,
                    repeatFlags ?? anomalyFlags.Select(on => on ? "true" : "false").ToList(),
                    count);
            }
        }

        // Whatever is left: a group whose last member is the last sequence.
        groups.Settle(config.Sequences.Count, baseCtx, columns, count, uniqMembers);
        return columns;
    }

    /// <summary>Does <c>uniq="true"</c> on this simple sequence change its draw?</summary>
    /// <remarks>
    /// A single column cannot be both proportional and unique, so — unlike the compound path,
    /// which only rearranges — uniq changes the draw: without replacement, one PRNG draw per pick
    /// (<see cref="UniqSimple"/>). A counter is unique by construction, and an http column's uniq
    /// is a check of the answers (<see cref="HttpUniq"/>) with nothing to draw here.
    /// </remarks>
    private static bool DrawsWithoutReplacement(SequenceSpec spec) => UniqShape.NeedsColumn(spec);

    /// <summary>One answer per position laid over the real rows; <c>null</c> on the others.</summary>
    private static string?[] OverRows(IReadOnlyList<int> rows, string?[] answers, int count)
    {
        var over = new string?[count];
        for (int at = 0; at < rows.Count; at++)
        {
            over[rows[at]] = answers[at];
        }

        return over;
    }

    /// <summary>The env-level groups not yet settled — see the call before the build loop.</summary>
    /// <remarks>
    /// <c>Settle(index)</c> settles every group whose members all lie before <c>index</c>;
    /// <c>Sequences.Count</c> settles whatever is left. Within one call, <c>&lt;distinct&gt;</c>
    /// before <c>&lt;uniq&gt;</c>, the order they had when both ran after the loop.
    /// </remarks>
    private sealed class PendingGroups
    {
        private readonly Dictionary<string, int> _position = new(StringComparer.Ordinal);
        private List<IReadOnlyList<string>> _distinct;
        private List<IReadOnlyList<string>> _uniq;

        public PendingGroups(Config config)
        {
            for (int i = 0; i < config.Sequences.Count; i++)
            {
                _position[config.Sequences[i].Name] = i;
            }

            _distinct = config.EnvDistinctGroups.ToList();
            _uniq = config.EnvUniqGroups.ToList();
        }

        private bool Ready(IReadOnlyList<string> group, int index) =>
            group.All(name => !_position.TryGetValue(name, out int at) || at < index);

        public void Settle(
            int index, Ctx ctx, RunColumns columns, int count, IReadOnlySet<string> uniqMembers)
        {
            var distinct = _distinct.Where(g => Ready(g, index)).ToList();
            var uniq = _uniq.Where(g => Ready(g, index)).ToList();
            _distinct = _distinct.Where(g => !Ready(g, index)).ToList();
            _uniq = _uniq.Where(g => !Ready(g, index)).ToList();
            if (distinct.Count > 0)
            {
                EnforceEnvDistinct(ctx, columns, count, uniqMembers, distinct);
            }

            if (uniq.Count > 0)
            {
                EnforceEnvUniq(ctx, columns, count, uniq);
            }
        }
    }

    /// <summary>
    /// One generator's values.
    /// </summary>
    /// <remarks>
    /// Shared with the streaming engine, which calls it with a count of one and a generator private
    /// to the row. Two copies of this dispatch would be two places for the languages to drift apart
    /// from each other and from themselves.
    /// </remarks>
    internal static IReadOnlyList<string> Generate(Gen gen, int count, Sfc32 prng, Ctx ctx) =>
        Generate(gen, count, prng, ctx, null);

    /// <summary>
    /// One generator's values, optionally keeping the instants behind a date column.
    /// </summary>
    /// <remarks>
    /// Threaded rather than derived afterwards because a date's cell is a RENDERING —
    /// <c>02/03/2026</c> in an en locale, <c>03.02.2026</c> in a ru one — and reading a date back
    /// out of that is a guess. The column that produced it keeps what it generated, and an offset
    /// measures from THAT.
    /// </remarks>
    /// <param name="rowAt">
    /// The absolute row behind each position, for the one generator that reads a sibling column:
    /// a distribution whose parameter is an expression. <c>null</c> means the positions ARE the
    /// rows — the whole-column build of an unfiltered sequence.
    /// </param>
    internal static IReadOnlyList<string> Generate(
        Gen gen, int count, Sfc32 prng, Ctx ctx, List<long?>? instants,
        Func<int, int>? rowAt = null, PerRow.Stream? stream = null)
    {
        switch (gen.Type)
        {
            case "text":
            {
                IReadOnlyList<string> list = SplitText(gen.Attr("value") ?? "");
                if (gen.Attrs.GetValueOrDefault("order") == "sequential")
                {
                    bool cycle = gen.Attrs.GetValueOrDefault("cycle") != "false";
                    var walked = new List<string>(count);
                    for (int i = 0; i < count; i++)
                    {
                        walked.Add(PickSequential(list, i, cycle));
                    }

                    return walked;
                }

                // No `percent=` simply means equal weights, and either way the values are dealt
                // from a deck — one mechanism, the one every engine uses. A build with no column
                // of its own deals under a key drawn from its PRNG.
                return PerRow.ExactTextLayout(
                    list, Deck.PercentWeights(gen.Attr("percent"), list.Count), count, stream,
                    ctx, prng);
            }

            case "number":
                // `length="2,10-12" percent="85,15"`: the length GROUP is dealt from a deck, the
                // digits are the row's own draw — the way the streaming engine resolves the same
                // cell. Here rather than in ColumnValues so every build of the generator takes
                // it: an element of a repeat, built alone, used to pick its group off a percent
                // mask instead and landed on other lengths than the streaming engines.
                if (NumberGen.WeightedLengthChoices(gen.Attrs) is { Count: > 1 } lengths)
                {
                    return NumberLengthValues(gen, lengths, count, prng, ctx, stream);
                }

                return !string.IsNullOrEmpty(gen.Attr("distribution"))
                    ? Distribute(gen.Attrs, count, prng, ctx, rowAt)
                    : NumberGen.Generate(gen.Attrs, count, prng);
            case "pattern":
                // One row built on its own — a `<distinct>` redraw — reads the run's curve at its row.
                return Pattern.PatternGen.Generate(
                    gen.Attrs, count, prng, ctx.BaseDir, ctx.Packs.DataRoots, rowAt,
                    ctx.Config.Count);
            case "regex":
                return RegexGen.Generate(gen.Attrs, count, ctx.RegexMax, prng);
            case "advanced_regex":
                return AdvancedRegexColumn(gen, count, prng, ctx, stream);
            case "symbol":
                return SymbolGen.Generate(gen.Attrs, count, prng);
            case "http":
            {
                // The build waits here for the service, exactly where the column is built, so
                // everything declared below — an if= that reads the answer, a second http with in=
                // on it, a case that prints it — sees the real value. Row i of the column is
                // answer i of the RUN, wherever this generator sits; `rowAt` names which rows this
                // build is for.
                HttpColumn.Session session = ctx.Http ?? throw new InvalidOperationException(
                    "gen type \"http\" makes a network call, and this render was started without"
                    + " an http session");
                string? inName = gen.Attrs.GetValueOrDefault("in")?.Trim();
                if (string.IsNullOrEmpty(inName))
                {
                    inName = null;
                }

                var rows = new int[count];
                for (int i = 0; i < count; i++)
                {
                    rows[i] = rowAt is null ? i : rowAt(i);
                }

                Func<string, int, string?>? siblingAt = ctx.SiblingAt;
                try
                {
                    // Keyed by the COLUMN the reader wrote — `Name`, or `Name.field` — not by the
                    // stream a branch draws from (`Name#if0`): X-TDC-Seed is derived from it, and
                    // an internal stream name would change a service's answers whenever one was
                    // renamed.
                    string sequence = (ctx.ColumnStreamId ?? "").Split('#')[0];
                    HttpColumn column = session.Column(
                        gen, gen.Attrs, sequence, ctx.Config.Count);
                    Func<int, string> inputAt =
                        row => inName is null ? "" : siblingAt?.Invoke(inName, row) ?? "";
                    // One row is a reader walking forward — the streaming engines, a branch built
                    // row by row — so the batches after this one go on the wire while it works.
                    // Several rows are a whole column or a subset of one, known in full: only
                    // their batches are asked for.
                    return rows.Length == 1
                        ? new List<string> { column.ValueAt(rows[0], inputAt) }
                        : column.ValuesAt(rows, inputAt);
                }
                catch (HttpColumn.ColumnException e)
                {
                    throw new InvalidOperationException(e.Message, e);
                }
            }

            case "template":
                return Template(gen, count, prng, ctx, stream, rowAt, instants);
            case "date":
            {
                // The same rule over a date range: row i is the i-th step from the start. The
                // axis is arithmetic rather than a list, so a long range costs nothing to walk.
                if (gen.Attrs.GetValueOrDefault("order") == "sequential")
                {
                    DateGen.Axis axis = DateGen.DateAxis(gen.Attrs, ctx.Locale, ctx.NowMillis);
                    bool cycle = gen.Attrs.GetValueOrDefault("cycle") != "false";
                    var walked = new List<string>(count);
                    for (int i = 0; i < count; i++)
                    {
                        // An OPEN axis has no size and never wraps: row i is simply the i-th step.
                        long k = axis.Size is long size ? SequentialIndex(size, i, cycle) : i;
                        // A WALKED date keeps its instant too. It is the pairing a real record
                        // asks for most — orders march down the calendar, delivery is a few days
                        // after its own order — and this branch returns before the drawn-date one,
                        // so without this the sink stayed empty and the offset read every row as
                        // "this row has no date". A silent empty column, from a config that was
                        // right.
                        instants?.Add(KeptDate.Of(
                            axis.ValueAt(k), KeptDate.PartsOf(gen.Attrs.GetValueOrDefault("format"))));
                        walked.Add(axis.At(k));
                    }

                    return walked;
                }

                return DateGen.Generate(
                    gen.Attrs, ctx.Locale, ctx.NowMillis, count, prng, instants);
            }
            case "timeseries":
                return Stats.Timeseries.Generate(gen.Attrs, count, prng, rowAt);
            case "file":
            {
                if (gen.Attrs.GetValueOrDefault("order") == "sequential")
                {
                    IReadOnlyList<string> rows =
                        FileGen.Load(gen.Attrs, ctx.BaseDir, ctx.Packs.DataRoots);
                    bool cycle = gen.Attrs.GetValueOrDefault("cycle") != "false";
                    var walked = new List<string>(count);
                    for (int i = 0; i < count; i++)
                    {
                        walked.Add(PickSequential(rows, i, cycle));
                    }

                    return walked;
                }

                // `read="quantile"` reads the SAME file as a distribution rather than a bag:
                // sorted once, a row lands anywhere on it, and the values between observations
                // appear on their own. One uniform per row and nothing shared, so this needs no
                // branch of its own on the streaming engine — it arrives here a row at a time and
                // answers the same way. The EXACT sweep is a plan over the whole column and lives
                // where the stream is.
                if (Quantile.IsQuantile(gen.Attrs))
                {
                    IReadOnlyList<string> raw =
                        FileGen.Load(gen.Attrs, ctx.BaseDir, ctx.Packs.DataRoots);
                    var source = Quantile.Read(
                        raw, (gen.Attrs.GetValueOrDefault("src") ?? "").Trim());
                    int decimals = Quantile.DecimalsFor(gen.Attrs, source);
                    var drawn = new List<string>(count);
                    for (int i = 0; i < count; i++)
                    {
                        drawn.Add(Quantile.Render(
                            Quantile.At(source.Sorted, Seekable.OpenUnit(prng.Next())), decimals));
                    }

                    return drawn;
                }

                string? rowKey = gen.Attrs.GetValueOrDefault("row")?.Trim();
                if (!string.IsNullOrEmpty(rowKey))
                {
                    return LinkedFileValues(
                        rowKey, gen.Attrs, count, ctx,
                        i => stream?.RowAt(i) ?? rowAt?.Invoke(i) ?? i);
                }

                // `weight=` takes the proportions from a column of the file and honours them
                // EXACTLY — dealt from the same deck `percent=` is, not a weighted coin flip. A
                // plain list takes the same road with equal weights.
                FileGen.Weighted? weighted =
                    FileGen.LoadWeighted(gen.Attrs, ctx.BaseDir, ctx.Packs.DataRoots);
                if (weighted is not null)
                {
                    return PerRow.ExactTextLayout(
                        weighted.Values, weighted.Weights, count, stream, ctx, prng);
                }

                IReadOnlyList<string> plain = FileGen.Load(gen.Attrs, ctx.BaseDir, ctx.Packs.DataRoots);
                return PerRow.ExactTextLayout(
                    plain, Deck.EqualWeights(plain.Count), count, stream, ctx, prng);
            }
            case "increment":
            case "decrement":
            {
                // Inside a group it counts the group's rows as they stand in the file, on every
                // engine.
                var counted = new string[count];
                for (int i = 0; i < count; i++)
                {
                    counted[i] = Counter.ValueAt(gen.Attrs, i, gen.Type == "increment");
                }

                return counted;
            }
            case "running":
            case "stat":
            case "pool":
                // Whole columns by nature. The validator keeps them out of every place that
                // reaches here — a <case>, an if= branch, a part or a field (TDC295, TDC268).
                throw new InvalidOperationException(
                    $"<gen type=\"{gen.Type}\"> is a whole column, so it has to be a <sequence> of its own");
            default:
                throw new NotSupportedException(
                    $"generator type \"{gen.Type}\" is not ported to C# yet");
        }
    }

    // The two template addresses that are generators rather than packs.
    private const string BirthDayPath = "person.b_day";
    private const string DateRangePath = "date.range";

    /// <summary>Whether an address is one of those two.</summary>
    internal static bool IsBuiltinTemplate(string address) => address is BirthDayPath or DateRangePath;

    /// <summary>
    /// <c>&lt;gen type="template" value="person.lastName"/&gt;</c> — a value out of a data pack.
    /// </summary>
    /// <remarks>
    /// Three kinds of pack answer to the same tag. A plain list is drawn from uniformly. A weighted
    /// list is laid out <em>exactly</em> rather than sampled — the counts in the file are
    /// proportions the run has to hit, so 30,000 rows from the census file hold precisely as many
    /// Smiths as the census says. And a pack marked <c>generator: tdc</c> ships a rule instead of
    /// values, because nobody can list every UUID.
    /// </remarks>
    private static IReadOnlyList<string> Template(
        Gen gen, int count, Sfc32 prng, Ctx ctx, PerRow.Stream? stream, Func<int, int>? rowAt,
        List<long?>? instants)
    {
        string path = gen.Attr("value") ?? "";
        // Two template paths are generators rather than packs, resolved before the registry is
        // consulted — which is why no pack file is named after either of them.
        if (path == BirthDayPath)
        {
            var born = new List<string>(count);
            for (int i = 0; i < count; i++)
            {
                born.Add(DateGen.BirthDay(gen.Attrs, ctx.Locale, ctx.NowMillis, prng, instants));
            }

            return born;
        }

        if (path == DateRangePath)
        {
            return DateGen.LegacyRange(
                gen.Attrs, ctx.Locale, ctx.NowMillis, count, prng, instants);
        }

        DataPacks.Entry entry = ctx.Packs.Load(path, PackLocale(gen, ctx));

        if (entry.IsGenerator)
        {
            return PackGenerator.Values(entry, count, prng, ctx, gen.Attrs, gen, instants);
        }

        // A weighted pack is dealt from a deck of its own line counts — the same road percent=
        // and weight= take — and a plain one from a deck of equal weights. One mechanism for both
        // kinds, one output on every engine; a one-row build is keyed by its own row.
        return PerRow.ExactTextLayout(
            entry.Values,
            entry.Weights ?? Deck.EqualWeights(entry.Values.Count),
            count,
            stream,
            ctx,
            prng);
    }

    internal static string ComputeRow(
        SequenceSpec spec, IReadOnlyDictionary<string, string[]> columns, int row) =>
        Tdcv2.Compute.Compute.EvaluateRow(
            spec.Name,
            row,
            (TDCParser.OpenCloseElementContext)spec.Compute!,
            FieldsOfRow(columns, row));

    /// <summary>What <c>&lt;field name="…"/&gt;</c> reads on one row.</summary>
    /// <remarks>
    /// A cell left empty by <c>parent=</c>, an <c>if=</c> or a <c>&lt;switch&gt;</c> is empty text,
    /// as one blanked by <c>missing=</c> is. Null means there is no such column.
    /// </remarks>
    internal static Tdcv2.Compute.Compute.IFields FieldsOfRow(
        IReadOnlyDictionary<string, string[]> columns, int row) =>
        Tdcv2.Compute.Compute.FieldsOf(
            name => columns.TryGetValue(name, out string[]? column) ? column[row] ?? "" : null);

    // ── row-linked files ─────────────────────────────────────────────────────────────────────

    /// <summary>One row link's plan: which line of the file each output row reads.</summary>
    /// <remarks>
    /// The line is asked for by the ABSOLUTE row. A field under <c>parent=</c> or in a
    /// <c>&lt;mix&gt;</c> case is still on that output row, so it reads the line its unfiltered
    /// siblings read there.
    /// </remarks>
    internal sealed record RowLinkPlan(string SourceKey, Func<int, int> LineAt);

    /// <summary>
    /// <c>row="key"</c> — every sequence on the same key reads the same row of the file.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The first sequence to use a key draws the plan — one row index per record — and every later
    /// one follows it. That is the whole point: a city and its postcode taken from one real record
    /// are consistent, where two independent draws produce a pairing no validator would accept.
    /// </para>
    /// <para>
    /// Because only the first draws, adding a second field to an existing link consumes no further
    /// randomness and leaves every other column exactly where it was.
    /// </para>
    /// </remarks>
    /// <summary>The named <c>&lt;gen&gt;</c> fields of a composed body, in order.</summary>
    internal static IReadOnlyList<Field> FieldsOf(IReadOnlyList<Item> items) =>
        items.Where(item => item.Field is not null).Select(item => item.Field!).ToList();

    /// <summary>Whether a composed body builds a value of its own.</summary>
    /// <remarks>A body of nothing but named items — fields and constants — has none.</remarks>
    internal static bool ComposesOwnValue(IReadOnlyList<Item> items) =>
        items.Any(item => item.ConstantName is null && (item.Gen is not null || item.Text is not null));

    /// <summary>
    /// The stream a WHOLE-COLUMN draw takes — <c>uniq="true"</c> without replacement: its own,
    /// named after the column.
    /// </summary>
    /// <remarks>
    /// It used to be the stream this engine threads through the whole config, so a ranged date
    /// offset declared above moved every value of it. Inside a pool the seed is the pool's.
    /// </remarks>
    private static Sfc32 OwnStream(string seed, string column) =>
        Prng.Prng.Create(seed + "|" + column + "|uniq");

    private static IReadOnlyList<string> LinkedFileValues(
        string rowKey, IReadOnlyDictionary<string, string> attrs, int count, Ctx ctx,
        Func<int, int> rowAt)
    {
        FileGen.RowSource source = FileGen.LoadRows(attrs, ctx.BaseDir, ctx.Packs.DataRoots);

        if (!ctx.RowLinks.TryGetValue(rowKey, out RowLinkPlan? plan))
        {
            plan = LinkedRowPlan(rowKey, attrs, source, ctx.Config.Seed);
            ctx.RowLinks[rowKey] = plan;
        }
        else if (plan.SourceKey != source.SourceKey)
        {
            throw new InvalidOperationException(
                $"sequence: row link \"{rowKey}\" cannot mix different file sources");
        }

        // The plan answers for any row, so a filtered field holding fewer positions than its
        // sibling reads the very lines the sibling reads on those rows. A link that stays in one
        // group of rows is counted over that group.
        bool byGroup = RowLinkScope.CountsByGroup(attrs);
        var cells = new string[count];
        for (int i = 0; i < count; i++)
        {
            cells[i] = FileGen.CellAt(source, plan.LineAt(byGroup ? i : rowAt(i)));
        }

        return cells;
    }

    /// <summary>Which line of the file each output row of a <c>row="K"</c> link reads.</summary>
    /// <remarks>
    /// <para>
    /// Either way the lines are dealt from a deck: of the weight column with <c>weight=</c>, of
    /// equal weights without it, so every line comes up exactly as often as its share says. Row
    /// <c>r</c> reads card <c>r</c> of a deck keyed by a stream of the link's own, so every field
    /// on the link follows the same lines, the columns around it do not move it, and a longer run
    /// deals the same lines to the same rows. The streaming engines read the very same deck of a
    /// plain link.
    /// </para>
    /// <para>
    /// Asked by the ABSOLUTE row whenever the link reaches over the whole run: a field under
    /// <c>parent=</c> is on the same output row as its unfiltered siblings and must read the same
    /// line they do. A link whose fields all stand on one group of rows is asked by the row's
    /// number in that group, so its lines are shared out over the rows that read them — see
    /// <see cref="RowLinkScope"/>.
    /// </para>
    /// </remarks>
    private static RowLinkPlan LinkedRowPlan(
        string rowKey, IReadOnlyDictionary<string, string> attrs, FileGen.RowSource source,
        string seed)
    {
        string linkStream = RowLinkStream(rowKey);
        FileGen.Weighted? weighted = FileGen.WeightedRows(attrs, source);
        if (weighted is not null)
        {
            Deck deck = Deck.Of(weighted.Weights, Permute.Key(seed, linkStream + "|weight"));
            int[] lines = weighted.Values
                .Select(v => int.Parse(v, CultureInfo.InvariantCulture))
                .ToArray();
            return new RowLinkPlan(source.SourceKey, row => lines[deck.CategoryAt(row)]);
        }

        return new RowLinkPlan(
            source.SourceKey, PlainLinkLines(seed, linkStream, source.Rows.Count));
    }

    /// <summary>
    /// The stream a link's draws are keyed by: the key alone, never a field or a file path.
    /// </summary>
    internal static string RowLinkStream(string rowKey) => "filerowlink|" + rowKey;

    /// <summary>
    /// Which line of a file of <paramref name="size"/> lines each output row of a plain link reads.
    /// </summary>
    /// <remarks>
    /// Dealt from a deck of equal weights, as a plain list of values is, so every line comes up
    /// equally often. One rule for all three engines, and one deck for every field on the link.
    /// </remarks>
    internal static Func<int, int> PlainLinkLines(string seed, string stream, int size)
    {
        Deck deck = Deck.Of(Deck.EqualWeights(size), Permute.Key(seed, stream + "|line"));
        return row => deck.CategoryAt(row);
    }

    // ── parent= ──────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Which rows a column applies to. No <c>parent=</c>: every row. <c>parent="Name"</c>: rows
    /// where the parent produced anything. <c>parent="Name.value"</c>: rows where the parent DREW
    /// exactly that value (see <see cref="DrawnValues"/>).
    /// </summary>
    internal static bool[] ParentMask(
        SequenceSpec spec, IReadOnlyDictionary<string, string[]> columns, int count)
    {
        var mask = new bool[count];
        if (spec.Parent is null)
        {
            Array.Fill(mask, true);
            return mask;
        }

        int dot = spec.Parent.IndexOf('.');
        string parentName = dot < 0 ? spec.Parent : spec.Parent[..dot];
        string? parentValue = dot < 0 ? null : spec.Parent[(dot + 1)..];

        if (!DrawnValues.TryParentColumn(columns, parentName, out string[]? parent) || parent is null)
        {
            throw new ArgumentException(
                $"sequence \"{spec.Name}\" references unknown parent \"{parentName}\". Parent "
                + "sequences must be declared before their children.");
        }

        for (int i = 0; i < count; i++)
        {
            mask[i] = parentValue is null ? parent[i] is not null : parentValue == parent[i];
        }

        return mask;
    }

    /// <summary>
    /// Lay dense produced values back over the full row range, leaving filtered rows null.
    /// </summary>
    /// <remarks>
    /// A null means "this row is outside the column's parent filter", which renders as empty rather
    /// than as a neighbour's value shifted up — the failure a dense array would produce silently.
    /// </remarks>
    private static string[] Spread(
        IReadOnlyList<int> rows, IReadOnlyList<string> produced, int count)
    {
        var values = new string[count];
        for (int at = 0; at < rows.Count; at++)
        {
            values[rows[at]] = at < produced.Count ? produced[at] : null!;
        }

        return values;
    }

    // ── uniq and distinct ────────────────────────────────────────────────────────────────────

    /// <summary>How many independent redraws before a <c>uniq=</c> config is declared impossible.</summary>
    private const int UniqRedrawAttempts = 8;

    /// <summary>
    /// <c>&lt;distinct&gt;</c> — fields inside one group must differ from each other within a row.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A person's city of birth and city of residence come from the same list and are usually
    /// different; without this they coincide about as often as the list is short.
    /// </para>
    /// <para>
    /// Fields dealt from decks were dealt together already (<see cref="DistinctShares"/>); a row that
    /// still repeats a value is settled by <see cref="DistinctRepair.SettleRow"/>. Every attempt has
    /// a stream of its own, so the result stays deterministic.
    /// </para>
    /// <para>
    /// A pack body is repaired the same way, under the seed the body is built with: a Spanish or
    /// Portuguese full name is two given names and two surnames, each pair <c>&lt;distinct&gt;</c>.
    /// </para>
    /// <para>
    /// <paramref name="instants"/> holds the dates behind the fields measured from; a field drawn
    /// again takes the new draw's.
    /// </para>
    /// </remarks>
    private static void EnforceDistinct(
        SequenceSpec spec, Dictionary<string, List<string>> produced, int count, Ctx ctx,
        IReadOnlyList<int> rows, IReadOnlyDictionary<string, List<long?>> instants)
    {
        var genByField = spec.Fields!.ToDictionary(f => f.Name, f => f.Gen, StringComparer.Ordinal);

        foreach (IReadOnlyList<string> group in spec.DistinctGroups!)
        {
            List<string> fields = group
                .Where(name => produced.ContainsKey(name) && genByField.ContainsKey(name))
                .ToList();
            if (fields.Count < 2)
            {
                continue;
            }

            Func<int, RowCell>[] cells = fields.Select(CellsOf).ToArray();
            for (int i = 0; i < count; i++)
            {
                int at = i;
                if (!DistinctRepair.RepeatsOnRow(fields.Select(name => produced[name][at])))
                {
                    continue;
                }

                DrawnCell?[] drawn = DistinctRepair.SettleRow(Array.ConvertAll(cells, cell => cell(at)));
                for (int m = 0; m < fields.Count; m++)
                {
                    if (drawn[m] is not { } again)
                    {
                        continue;
                    }

                    produced[fields[m]][at] = again.Value;
                    if (instants.TryGetValue(fields[m], out List<long?>? dates))
                    {
                        dates[at] = again.Instant;
                    }
                }
            }
        }

        Func<int, RowCell> CellsOf(string fieldName)
        {
            List<string> values = produced[fieldName];
            Gen gen = genByField[fieldName];
            string id = $"{spec.Name}.{fieldName}";
            Firmness firmness = DistinctShares.FirmnessOf(gen, ctx);
            Func<string, bool> missed = DistinctRepair.MissingTextOf(gen);
            Func<int, int?> pickAt =
                DistinctShares.PicksOf(DistinctShares.PickDeckOf(gen, id), count, ctx);
            return i => new RowCell(
                values[i],
                firmness,
                missed,
                (attempt, keep) =>
                {
                    // Named for the field and the attempt number — the names the streaming engine
                    // redraws under, so both engines land on the same replacement.
                    string stream = $"{id}#d{attempt}";
                    int row = i < rows.Count ? rows[i] : i;
                    var one = new List<long?>(1);
                    string drawn = OneRowValues(
                        DistinctShares.KeepingPick(gen, keep ? pickAt(i) : null), row,
                        Seekable.Generator(ctx.Config.Seed, stream, row),
                        RedrawCtx(ctx, row, stream), null, one)[0];
                    return new DrawnCell(drawn, null, one.Count > 0 ? one[0] : null);
                },
                attempts => new InvalidOperationException(
                    $"<distinct> in sequence \"{spec.Name}\": could not find a value "
                    + $"for field \"{fieldName}\" different from the others after "
                    + $"{attempts} attempts — its source likely has too few "
                    + "distinct values."));
        }
    }

    /// <summary>Thrown by the arranger alone, so the retry below can tell it from a real failure.</summary>
    private sealed class UniqInfeasible : Exception
    {
        internal readonly int Achievable;

        internal UniqInfeasible(int achievable)
            : base("uniq is infeasible") => Achievable = achievable;
    }

    /// <summary>
    /// <c>uniq="true"</c> — no two rows carry the same tuple.
    /// </summary>
    /// <remarks>
    /// The values are only rearranged, never replaced, so a declared <c>percent=</c> share comes
    /// through untouched. Uniqueness and an exact distribution are not a trade here. Checked before
    /// any output: a cheap upper bound first, then the builder's own answer.
    /// </remarks>
    private static void ArrangeUnique(
        SequenceSpec spec, Dictionary<string, List<string>> produced, int count,
        Dictionary<string, List<long?>> instants, UniqBlocks ties)
    {
        var columns = new List<IReadOnlyList<string>>();
        foreach (Field field in spec.Fields!)
        {
            columns.Add(produced[field.Name]);
        }

        // Already unique as drawn? Then there is nothing to rearrange, and moving values anyway
        // would only make this engine disagree with the exact one, which checks the same thing
        // first and leaves a passing draw untouched. Cheap enough to always ask: one pass, one
        // set. NUL joins the tuple because a generated value cannot contain it, so no two
        // different tuples can join into the same key.
        var seenTuples = new HashSet<string>(StringComparer.Ordinal);
        bool collided = false;
        for (int i = 0; i < count && !collided; i++)
        {
            collided = !seenTuples.Add(string.Join(
                '\0', columns.Select(c => i < c.Count ? c[i] : "")));
        }

        if (!collided)
        {
            return;
        }

        UniqBlocks.Arrangement arranged = ties.Arrange(columns);
        if (arranged.Distinct < count)
        {
            throw new UniqInfeasible(arranged.Distinct);
        }

        for (int i = 0; i < spec.Fields.Count; i++)
        {
            string name = spec.Fields[i].Name;
            List<string> before = produced[name];
            List<string> after = arranged.Columns[i];
            produced[name] = after;
            if (instants.TryGetValue(name, out List<long?>? dates))
            {
                // A date moves with the cell printed from it.
                IReadOnlyDictionary<int, int> from = SettledCells.SourceRows(
                    row => before[row], row => after[row], Enumerable.Range(0, count).ToList());
                instants[name] = Enumerable.Range(0, count)
                    .Select(row => dates[from.TryGetValue(row, out int source) ? source : row])
                    .ToList();
            }
        }
    }

    /// <summary>
    /// <c>uniq="true"</c>, and a fresh draw when the first one happened to be unarrangeable.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The arranger may only rearrange what was drawn — that is what keeps <c>percent=</c> exact.
    /// But when nothing pins the proportions, a lopsided draw is an accident of sampling rather than
    /// something to protect, and refusing the whole run over it blames the value lists for a problem
    /// they do not have: four values by eight values over twenty rows has thirty-two combinations,
    /// and a draw of 7/6/3/4 would report "at most 19".
    /// </para>
    /// <para>
    /// This runs only where the arranger threw, so no config that works today shifts by a byte — a
    /// successful run consumes exactly the draws it always did.
    /// </para>
    /// <para>
    /// When the columns come from an exact quota, a redraw returns the same multiset in a different
    /// order and cannot help. That is detected after one attempt and reported as what it is, rather
    /// than retried seven more times for nothing.
    /// </para>
    /// </remarks>
    private static void EnforceUniqRedrawing(
        SequenceSpec spec, Dictionary<string, List<string>> produced, int count, Sfc32 prng,
        Ctx ctx, Dictionary<string, List<long?>> instants, IReadOnlyList<int> rows)
    {
        // A field that reads a column belongs to the rows that agree on it. One that belongs to its
        // own row is not drawn again: half of a `row=` link would leave the other half, and a list
        // walked from its start again is the same list.
        UniqBlocks ties = UniqBlocks.OfRecord(
            spec.Fields!, rows, ReaderOf(ctx.Columns!, ctx.ItemsOf), produced);
        Ctx again = ctx with { Rows = rows };
        try
        {
            ArrangeUnique(spec, produced, count, instants, ties);
            return;
        }
        catch (UniqInfeasible)
        {
            // Fall through to the redraw.
        }

        string firstSignature = UniqSignature(spec, produced);
        int best = 0;
        for (int attempt = 0; attempt < UniqRedrawAttempts; attempt++)
        {
            foreach (Field field in spec.Fields!.Where((_, c) => !ties.Kept![c]))
            {
                List<long?>? dates = instants.ContainsKey(field.Name) ? new List<long?>(count) : null;
                produced[field.Name] = ColumnValues(
                    field.Gen, count, prng, again, null, null, dates).ToList();
                if (dates is not null)
                {
                    Instants.Fill(dates, count);
                    instants[field.Name] = dates;
                }
            }

            // The same value frequencies mean the draw is quota-fixed: every further attempt would
            // produce this multiset again.
            bool quotaFixed = attempt == 0 && UniqSignature(spec, produced) == firstSignature;
            try
            {
                ArrangeUnique(spec, produced, count, instants, ties);
                return;
            }
            catch (UniqInfeasible e)
            {
                best = Math.Max(best, e.Achievable);
                if (quotaFixed)
                {
                    throw new InvalidOperationException(
                        $"uniq: sequence \"{spec.Name}\" cannot produce {count} unique "
                        + "combinations. Its values are drawn to an exact share (percent=, or a "
                        + "weighted pack), so their proportions are fixed by the config, and those "
                        + $"proportions allow at most {e.Achievable} distinct rows. Add more values "
                        + "to a field (more distinct names, wider ranges…), relax the share, or "
                        + "lower the count.");
                }
            }
        }

        throw new InvalidOperationException(
            $"uniq: sequence \"{spec.Name}\" cannot produce {count} unique combinations — "
            + $"{UniqRedrawAttempts} independent draws each topped out around {best} distinct rows. "
            + "Its fields do not hold enough distinct values between them. Add more values to a "
            + "field (more distinct names, wider ranges…) or lower the count.");
    }

    /// <summary>Per field, its value frequencies sorted — what changes when a draw is not quota-fixed.</summary>
    private static string UniqSignature(
        SequenceSpec spec, Dictionary<string, List<string>> produced) =>
        string.Join(
            "|",
            spec.Fields!.Select(f =>
            {
                List<int> counts = Uniq.ValueCounts(produced[f.Name]);
                counts.Sort();
                return string.Join(",", counts);
            }));

    /// <summary>
    /// Env-level <c>&lt;distinct&gt;</c>: the wrapped sequences differ from each other on every row.
    /// </summary>
    /// <remarks>
    /// Members dealt from decks were dealt together already (<see cref="DistinctShares"/>); a row
    /// that still repeats a value is settled by <see cref="DistinctRepair.SettleRow"/>. The repaired cells are gathered beside the columns and published once the group is done: a
    /// redraw that reads a fellow member — a <c>missing_when=</c>, a <c>&lt;switch&gt;</c> subject —
    /// reads it as it was DRAWN, which is what the streaming engines have to read.
    /// </remarks>
    private static void EnforceEnvDistinct(
        Ctx ctx,
        RunColumns columns,
        int count,
        IReadOnlySet<string> uniqMembers,
        IReadOnlyList<IReadOnlyList<string>> groups)
    {
        if (groups.Count == 0)
        {
            return;
        }

        var byName = ctx.Config.Sequences.ToDictionary(s => s.Name, StringComparer.Ordinal);

        foreach (IReadOnlyList<string> group in groups)
        {
            List<string> names = ScalarMembers(group, byName, columns);
            if (names.Count < 2)
            {
                continue;
            }

            IReadOnlySet<string> read = DistinctShares.ReadByFellows(
                group.Where(byName.ContainsKey).Select(name => byName[name]).ToList(),
                ctx.Config.Inject);
            DistinctMember[] members = names
                .Select(name => new DistinctMember(
                    byName[name], columns[name],
                    DistinctShares.StandsOf(byName[name], read.Contains(name), ctx),
                    ctx with { WholeRun = uniqMembers.Contains(name) }))
                .ToArray();
            for (int i = 0; i < count; i++)
            {
                int row = i;
                if (!DistinctRepair.RepeatsOnRow(members.Select(member => member.Values[row])))
                {
                    continue;
                }

                DrawnCell?[] drawn = DistinctRepair.SettleRow(
                    Array.ConvertAll(members, member => member.CellAt(row)));
                for (int m = 0; m < members.Length; m++)
                {
                    if (drawn[m] is { } again)
                    {
                        members[m].Values[row] = again.Value;
                        members[m].Redrawn[row] = again;
                    }
                }
            }

            foreach (DistinctMember member in members)
            {
                string name = member.Spec.Name;
                string[] after = member.Values;
                Dictionary<int, DrawnCell> again = member.Redrawn;
                columns[name] = after;

                // A row the group left alone keeps its elements; one it drew again has those of the
                // new draw, cut at the separator of the branch or case that made it.
                if (columns.ListOf(name) is { } before)
                {
                    columns.ListOf(name, row => again.TryGetValue(row, out DrawnCell cell)
                        ? ListItems.OfCell(after[row], cell.Separator)
                        : before(row));
                }

                // The date goes the same way: the row's own, or the new draw's.
                if (ctx.Instants?.GetValueOrDefault(name) is { } drawn)
                {
                    var dates = (long?[])drawn.Clone();
                    foreach ((int row, DrawnCell cell) in again)
                    {
                        dates[row] = cell.Instant;
                    }

                    ctx.Instants[name] = dates;
                }
            }
        }
    }

    /// <summary>
    /// One sequence of a <c>&lt;distinct&gt;</c> around sequences, with what a row asks of it.
    /// </summary>
    private sealed class DistinctMember
    {
        private readonly Ctx _ctx;
        private readonly DistinctShares.Stands _stands;
        private readonly Func<string, bool> _missed;

        /// <summary>
        /// The number of each row among the rows the member has; −1 for a row it does not.
        /// </summary>
        private readonly int[] _places;
        private readonly Func<int, int?> _pickAt;

        internal DistinctMember(
            SequenceSpec spec, string[] column, DistinctShares.Stands stands, Ctx ctx)
        {
            Spec = spec;
            Values = (string[])column.Clone();
            _ctx = ctx;
            _stands = stands;
            _missed = DistinctRepair.MissingTextOf(DistinctRepair.CellGens(spec));
            int filled = 0;
            _places = Array.ConvertAll(column, value => value is null ? -1 : filled++);
            _pickAt = DistinctShares.PicksOf(DistinctShares.PickDeckOf(spec), filled, ctx);
        }

        internal SequenceSpec Spec { get; }

        internal string[] Values { get; }

        /// <summary>Each row drawn again.</summary>
        internal Dictionary<int, DrawnCell> Redrawn { get; } = new();

        internal RowCell CellAt(int row)
        {
            int? pick = _places[row] < 0 ? null : _pickAt(_places[row]);
            return new RowCell(
                Values[row] ?? "",
                _stands(pick, name => _ctx.SiblingAt?.Invoke(name, row) ?? ""),
                _missed,
                (attempt, keep) =>
                {
                    // Named for the sequence and the attempt, exactly as the streaming engine names
                    // it, so the replacement is the same on both engines.
                    string stream = $"{Spec.Name}#ed{attempt}";
                    return OneScalar(
                        Spec, Seekable.Generator(_ctx.Config.Seed, stream, row),
                        RedrawCtx(_ctx, row, stream), row, keep ? pick : null);
                },
                attempts => new InvalidOperationException(
                    "<distinct> across sequences: could not find a value for sequence "
                    + $"\"{Spec.Name}\" different from the others after {attempts} "
                    + "attempts — its source likely has too few distinct values."));
        }
    }

    /// <summary>
    /// Env-level <c>&lt;uniq&gt;</c>: the tuple of the wrapped sequences is unique across the run.
    /// </summary>
    /// <remarks>
    /// The values are already drawn, so this rearranges rather than redraws — each column keeps the
    /// multiset it produced and only the pairings change. That is what keeps a weighted member's
    /// proportions intact while the combinations become distinct.
    /// </remarks>
    private static void EnforceEnvUniq(
        Ctx ctx,
        RunColumns columns,
        int count,
        IReadOnlyList<IReadOnlyList<string>> groups)
    {
        if (groups.Count == 0)
        {
            return;
        }

        var byName = ctx.Config.Sequences.ToDictionary(s => s.Name, StringComparer.Ordinal);

        foreach (IReadOnlyList<string> group in groups)
        {
            List<string> members = ScalarMembers(group, byName, columns);
            if (members.Count < 2)
            {
                continue;
            }

            // Only a row where every member is blank holds no record. One blank beside a value is a
            // record like any other, and may not repeat.
            var rows = new List<int>();
            for (int i = 0; i < count; i++)
            {
                if (members.Exists(name => columns[name][i] is not null))
                {
                    rows.Add(i);
                }
            }

            if (rows.Count == 0)
            {
                continue;
            }

            string label = string.Join(" × ", members);

            // What each member answers to in its row, and so which rows may trade with which. A
            // member that another one reads is held back too: the blocks were cut by its values.
            RowReader reader = ReaderOf(columns, columns.ListAt);
            GroupTies ties = GroupTies.Of(members, byName, ctx.Config.Inject, reader.IsColumn);
            List<string?[]> drawn = members.ConvertAll(name => (string?[])columns[name]);
            (RowAnswer? key, List<RowAnswer?> each) = ties.Keys(
                reader, drawn.ConvertAll(column => Filled(rows, row => column[row] is not null)));
            UniqBlocks.Arrangement arranged = UniqBlocks
                .Cut(rows, key, each)
                .Arrange(drawn.ConvertAll(
                    column => (IReadOnlyList<string>)rows.ConvertAll(row => column[row] ?? string.Empty)));
            if (arranged.Distinct < rows.Count)
            {
                throw new InvalidOperationException(
                    UniqGroupMessage(label, rows.Count, arranged.Distinct));
            }

            for (int m = 0; m < members.Count; m++)
            {
                string name = members[m];
                string[] before = columns[name];
                var values = (string[])before.Clone();
                for (int k = 0; k < rows.Count; k++)
                {
                    if (before[rows[k]] is not null)
                    {
                        values[rows[k]] = arranged.Columns[m][k];
                    }
                }

                columns[name] = values;

                // What stands beside a cell moves with it.
                Func<int, int> sourceOf = SettledCells.SourceOf(
                    row => before[row], row => values[row], () => rows);
                if (columns.ListOf(name) is { } items)
                {
                    columns.ListOf(name, row => items(sourceOf(row)));
                }

                if (ctx.Instants?.GetValueOrDefault(name) is { } dates)
                {
                    ctx.Instants[name] =
                        Enumerable.Range(0, count).Select(row => dates[sourceOf(row)]).ToArray();
                }
            }
        }
    }

    /// <summary><paramref name="has"/>, or null when it holds on every one of the rows.</summary>
    private static Func<int, bool>? Filled(List<int> rows, Func<int, bool> has) =>
        rows.TrueForAll(row => has(row)) ? null : has;

    /// <summary>The most distinct values this spec can produce, or null when unknowable.</summary>
    private static long? StaticCapacity(SequenceSpec spec)
    {
        Gen? gen = spec.Gen;
        if (gen is null)
        {
            return null; // a mix, a switch, a compound — not bounded here
        }

        // `repeat=` makes the cell a LIST of draws, whose distinct combinations are a different
        // and larger count than one draw's. Not bounded here.
        if (gen.Attrs.ContainsKey("repeat"))
        {
            return null;
        }

        if (gen.Type == "text")
        {
            string? raw = gen.Attrs.GetValueOrDefault("value");
            if (raw is null)
            {
                return null;
            }

            return SplitText(raw).Distinct(StringComparer.Ordinal).Count();
        }

        if (gen.Type == "number")
        {
            // A decimal range holds far more than its integer span, and `distribution=` draws a
            // real number: neither is the count of whole numbers between the bounds.
            if (gen.Attrs.ContainsKey("decimals") || gen.Attrs.ContainsKey("distribution"))
            {
                return null;
            }

            string source =
                (gen.Attrs.GetValueOrDefault("value") ?? gen.Attrs.GetValueOrDefault("range") ?? "")
                    .Trim();
            if (source.Length == 0)
            {
                return null;
            }

            try
            {
                System.Numerics.BigInteger total = 0;
                foreach (NumberGen.Range range in NumberGen.ParseRanges(source))
                {
                    total += (System.Numerics.BigInteger)range.Max - range.Min + 1;
                }

                // The whole 64-bit domain holds one number more than a long counts to, and either
                // way it is more than any run asks for.
                return (long)System.Numerics.BigInteger.Min(total, long.MaxValue);
            }
            catch (Exception)
            {
                // A range this cannot read is the validator's to report, not this check's.
                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// Can each <c>&lt;uniq&gt;</c> group cover <c>count</c> at all — asked before a single row
    /// is built.
    /// </summary>
    /// <remarks>
    /// The group already had this check, and its message is the right one. But it ran over the
    /// FINISHED columns, so reaching it meant materialising them first: two lists of ten values
    /// and <c>count="1000000000"</c> died in the allocator instead, exactly where the warning is
    /// worth most, because the alternative is a long run that was never going to succeed.
    /// <para>
    /// A member whose capacity is not knowable from its spec makes the group unbounded, and then
    /// this says nothing and the post-build check does its work as before. A refusal here is a
    /// PROOF, never a guess: no config that could have worked is turned away.
    /// </para>
    /// </remarks>
    internal static void CheckEnvUniqCapacity(Config config, int count)
    {
        foreach (IReadOnlyList<string> group in config.EnvUniqGroups)
        {
            if (UniqGroupShortfall(config, group, count) is { } message)
            {
                throw new InvalidOperationException(message);
            }
        }
    }

    /// <summary>
    /// Why this <c>&lt;uniq&gt;</c> group cannot possibly cover <c>count</c> rows, or null when it
    /// may. <c>check</c> asks the same question (TDC341), so a run started from a config reaches it
    /// only with a count it was given later.
    /// </summary>
    internal static string? UniqGroupShortfall(
        Config config, IReadOnlyList<string> group, long count)
    {
        List<SequenceSpec> members = group
            .Select(name => config.Sequences.LastOrDefault(spec => spec.Name == name))
            .OfType<SequenceSpec>()
            .Where(IsScalarSpec)
            .ToList();

        // A parent filter means fewer rows carry the tuple than `count`, and the exact number is
        // not known until the parent is built.
        if (members.Count < 2 || members.Exists(s => !string.IsNullOrEmpty(s.Parent)))
        {
            return null;
        }

        double ceiling = 1;
        foreach (SequenceSpec spec in members)
        {
            if (StaticCapacity(spec) is not { } known)
            {
                return null;
            }

            ceiling *= known;
            if (ceiling >= count)
            {
                return null;
            }
        }

        return UniqGroupMessage(string.Join(" × ", group), count, (long)ceiling);
    }

    private static string UniqGroupMessage(string label, long need, long available) =>
        $"uniq: group \"{label}\" cannot produce {need} unique combinations — the values drawn for "
        + $"these sequences allow at most {available} distinct rows. Add more values to a member "
        + "(more distinct names, wider ranges…) or lower the count.";

    private static List<string> ScalarMembers(
        IReadOnlyList<string> group, IReadOnlyDictionary<string, SequenceSpec> byName,
        IReadOnlyDictionary<string, string[]> columns) =>
        group
            .Where(name =>
                byName.TryGetValue(name, out SequenceSpec? spec)
                && IsScalarSpec(spec)
                && columns.ContainsKey(name))
            .ToList();

    /// <summary>
    /// A sequence yields a single value per row (not a compound of fields): one generator, with or
    /// without <c>if=</c> or a literal glued to it, a <c>&lt;mix&gt;</c> or a <c>&lt;switch&gt;</c>.
    /// </summary>
    /// <remarks>
    /// The glued and the <c>if=</c> forms used to be missing here while the validator let them into
    /// a group: a <c>&lt;distinct&gt;</c> printed the same value twice in a row, and said nothing.
    /// </remarks>
    internal static bool IsScalarSpec(SequenceSpec spec) =>
        spec.Gen is not null
        || spec.IsMix
        || spec.IsSwitch
        || spec.IsConditional
        || (spec.Items is not null && ComposesOwnValue(spec.Items));

    /// <summary>
    /// The context a <c>&lt;distinct&gt;</c> repair draws ONE fresh value with — the one the streaming
    /// engine redraws with, so no whole-column layout can kick in on a build of one row and hand back
    /// the same value it was trying to replace.
    /// </summary>
    /// <remarks>
    /// The caller supplies the draws through the PRNG it passes. The row stays named: a generator may
    /// read other columns on it (<c>missing_when=</c>, a distribution's parameter), and it is the
    /// redrawn row's cells it has to read.
    /// </remarks>
    private static Ctx RedrawCtx(Ctx ctx, int row, string streamId) =>
        ctx with { ColumnStreamId = streamId, ColumnRow = row, OneRow = true };

    /// <summary>
    /// One row's worth of a generator, its modifiers and <c>repeat=</c> included: what both engines
    /// resolve a cell with when it is drawn on its own.
    /// </summary>
    /// <remarks>
    /// The values and the modifiers come off the same generator, in that order, because that is the
    /// order the whole-column build takes them in.
    /// </remarks>
    internal static IReadOnlyList<string> OneRowValues(
        Gen gen, int row, Sfc32 prng, Ctx ctx, bool[]? flags = null, List<long?>? instants = null)
    {
        if (DynamicAddress.IsDynamicTemplate(gen))
        {
            DynamicTemplate.Addresses addresses = AddressesOf(gen, ctx);
            gen = addresses.GenOf(addresses.At(row));
        }

        // A formula or a date offset reads the row's own columns and lays nothing out.
        if (BranchDerived.IsRowLocal(gen))
        {
            return BranchDerived.Values(
                gen, 1, prng, ctx with { ColumnRow = row, OneRow = true }, null, instants);
        }

        // A repeating gen built for one row deals its lengths under a key drawn from this generator.
        if (Repeat.Parse(gen.Attrs) is { } repeat)
        {
            return RepeatValues(gen, repeat, 1, prng, ctx, null);
        }

        return Finish(
            Generate(gen, 1, prng, ctx, instants, _ => row), gen.Attrs, prng, flags ?? new bool[1],
            instants,
            // One value, on THIS row — what `missing_when=` needs to read a sibling.
            ctx, _ => row);
    }

    /// <summary>
    /// One fresh value from a member of a <c>&lt;distinct&gt;</c> group, whatever its shape, with what
    /// is known of it beside the text.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One method for every engine: the streaming one calls it with the same stream and the same row,
    /// and <paramref name="ctx"/> reads the columns beside it.
    /// </para>
    /// <para>
    /// A switch needs the ROW, which the other shapes do not: its branch is chosen by the subject
    /// column's value on that row, so a redraw has to land in the branch the original did — a
    /// <c>&lt;case is="p"&gt;</c> row must come back with another p value. Without the row this
    /// returned the empty string, which the caller then accepted as "different from the others"
    /// and wrote into the cell: colliding rows came out BLANK, with no diagnostic, from a config
    /// the docs describe as supported.
    /// </para>
    /// </remarks>
    /// <param name="spec">The member.</param>
    /// <param name="prng">The generator of this redraw.</param>
    /// <param name="ctx">The build the redraw reads.</param>
    /// <param name="row">The row it is drawn for.</param>
    /// <param name="pick">
    /// The case, or the length group, the row was dealt, when the redraw is to stay with it.
    /// </param>
    internal static DrawnCell OneScalar(
        SequenceSpec spec, Sfc32 prng, Ctx ctx, int row, int? pick)
    {
        DrawnCell FromGen(Gen gen)
        {
            var instants = new List<long?>(1);
            IReadOnlyList<string> built = OneRowValues(gen, row, prng, ctx, null, instants);
            return new DrawnCell(
                built.Count == 0 ? "" : built[0],
                ListItems.SeparatorOf(gen),
                instants.Count == 0 ? null : instants[0]);
        }

        if (spec.Gen is not null)
        {
            return FromGen(DistinctShares.KeepingPick(spec.Gen, pick));
        }

        CellNotes notes = CellNotes.Of(1, true, true)!;
        DrawnCell Noted(IReadOnlyList<string> built) =>
            new(built.Count == 0 ? "" : built[0], notes.Separators![0], notes.Instants![0]);
        if (spec.IsMix)
        {
            return Noted(pick is { } dealt
                ? CaseValues(spec.Mix!.Cases[dealt], 1, prng, ctx, null, notes)
                : MixValues(spec.Mix!, 1, prng, new bool[1], ctx, null, notes));
        }

        if (spec.SwitchSpec is not null)
        {
            // The FIRST entry whose keys hold the subject's value, else <default>, else empty —
            // the precedence SwitchValues builds the whole column with.
            string key = ctx.SiblingAt?.Invoke(spec.SwitchSpec.On, row) ?? "";
            Case? chosen = spec.SwitchSpec.Entries
                .FirstOrDefault(e => e.Keys.Contains(key, StringComparer.Ordinal))?.Value
                ?? spec.SwitchSpec.Fallback;
            if (chosen is null)
            {
                return new DrawnCell("", null, null);
            }

            return Noted(CaseValues(chosen, 1, prng, ctx, null, notes));
        }

        // A group takes one generator per member (TDC129), so there is one branch, and a row that
        // holds a value to redraw is a row it took.
        if (spec.Branches is { Count: > 0 } branches)
        {
            return FromGen(DistinctShares.KeepingPick(branches[0].Gen, pick));
        }

        if (ListItems.SoleItem(spec.Items) is { } sole)
        {
            return FromGen(sole);
        }

        string text = "";
        foreach (Item item in spec.Items ?? Array.Empty<Item>())
        {
            text += item.ConstantName is not null || item.Field is not null ? ""
                : item.Gen is not null ? FromGen(item.Gen).Value
                : item.Text;
        }

        return new DrawnCell(text, null, null);
    }

    /// <summary>
    /// A conditional sequence: the first branch whose condition holds wins.
    /// </summary>
    /// <remarks>
    /// Which branch takes each row is settled first; then each branch is built over the rows it
    /// took, numbered in the order of the file: a share inside it is a share of them, and a counter
    /// counts them. <paramref name="dates"/>, when given, receives the date behind each row's value.
    /// </remarks>
    private static string[] Conditional(
        SequenceSpec spec, int count, Sfc32 prng, IReadOnlyDictionary<string, string[]> columns,
        Ctx ctx, bool[] parentMask, long?[]? dates,
        out Dictionary<string, string[]> extraColumns, out int[] winners)
    {
        extraColumns = new Dictionary<string, string[]>();
        winners = new int[count];
        if (count == 0)
        {
            return Array.Empty<string>();
        }

        // Each branch draws under its OWN stream — `Name#if0`, `Name#if1` — the ids the
        // streaming engine gives them. They used to take the run's shared PRNG, which made a
        // branch's values depend on how many draws the columns before it had made, so the same
        // config and seed produced different data here than when streaming.
        //
        // Which branch takes each row is decided by the conditions alone, so it is settled BEFORE
        // any branch is built.
        //
        // `parent=` is one more question about the row, asked before the branches: a row outside
        // the parent's rows takes no branch, so its value, flags and constant fields stay empty,
        // as every child's do.
        var won = new List<List<int>>();
        for (int b = 0; b < spec.Branches!.Count; b++)
        {
            won.Add(new List<int>());
        }

        for (int i = 0; i < count; i++)
        {
            int winner = -1;
            for (int b = 0; parentMask[i] && b < spec.Branches.Count; b++)
            {
                string? condition = spec.Branches[b].IfExpr;
                if (condition is null || Condition(condition, columns, i))
                {
                    winner = b;
                    break;
                }
            }

            winners[i] = winner;
            if (winner >= 0)
            {
                won[winner].Add(i);
            }
        }

        var built = new List<string[]>();
        var flagNames = new List<string?>();
        var flags = new List<string[]>();
        for (int b = 0; b < spec.Branches.Count; b++)
        {
            Gen gen = spec.Branches[b].Gen;
            string declared = (gen.Attrs.TryGetValue("anomaly_flag", out string? f) ? f : "").Trim();
            flagNames.Add(declared.Length == 0 ? null : declared);
            var values = new string[count];
            var marks = new string[count];
            built.Add(values);
            flags.Add(marks);
            List<int> rows = won[b];
            if (rows.Count == 0)
            {
                continue;
            }

            var spiked = new bool[rows.Count];
            // With `repeat=` the label is a list parallel to the values, one answer per element.
            List<string>? perElement = declared.Length == 0 ? null : new List<string>();
            List<long?>? made = dates is null ? null : new List<long?>(rows.Count);
            IReadOnlyList<string> produced = ColumnValues(
                gen, rows.Count, prng, ctx,
                new PerRow.Stream(ctx.Config.Seed, $"{spec.Name}#if{b}", rows), spiked,
                made, perElement);
            for (int p = 0; made is not null && p < made.Count; p++)
            {
                dates![rows[p]] = made[p];
            }

            for (int p = 0; p < rows.Count; p++)
            {
                values[rows[p]] = (p < produced.Count ? produced[p] : null) ?? "";
                marks[rows[p]] = perElement is { Count: > 0 }
                    ? perElement[p]
                    : spiked[p] ? "true" : "false";
            }
        }

        // One column per DISTINCT name: branches sharing anomaly_flag="IsOutlier" share the
        // column, which is the point of writing it on each branch.
        var flagColumns = new Dictionary<string, string[]>();
        foreach (string? name in flagNames)
        {
            if (name is not null && !flagColumns.ContainsKey(name))
            {
                flagColumns[name] = new string[count];
            }
        }

        var result = new string[count];
        for (int i = 0; i < count; i++)
        {
            int winner = winners[i];

            // No branch matched: the row is not covered, so neither the value nor any claim
            // about it exists — every flag column stays null here, masked like the value.
            result[i] = winner < 0 ? null! : built[winner][i];
            if (winner < 0)
            {
                continue;
            }

            foreach (string name in flagColumns.Keys)
            {
                // A covered row always has an answer. "false" — not empty — when the branch
                // that produced it cannot spike at all, because "no outlier" is the truth about
                // that row and a detector scored against the column needs it stated.
                flagColumns[name][i] = flagNames[winner] == name ? flags[winner][i] : "false";
            }
        }

        extraColumns = flagColumns;
        return result;
    }

    /// <summary>
    /// Evaluate an <c>if</c> against one row.
    /// </summary>
    /// <remarks>
    /// A column that has no value on this row reads as empty rather than as missing, so a
    /// condition on a child column is false on the rows its parent did not select — which is what
    /// a config expects when it asks about a field that only some records have.
    /// </remarks>
    private static bool Condition(
        string expression, IReadOnlyDictionary<string, string[]> columns, int row) =>
        Evaluate.AsCondition(expression, new RowScope(columns, row));

    /// <summary>
    /// Is this row eligible to go missing? True for every row when there is no condition, so an
    /// MCAR column costs no evaluation at all.
    /// </summary>
    /// <remarks>
    /// The scope is deliberately the one <c>if=</c> gets, plus a single reserved name.
    /// <c>_value</c> is what this generator produced for the row, which is what MNAR means: the
    /// chance of a hole depends on what the hole would hide. Everything else resolves through the
    /// sibling seam, so this reaches another column exactly as far as the rest of the language
    /// does and no further — a column declared LATER is not there to read, on either engine.
    /// </remarks>
    internal static bool MissingRowEligible(
        string? when,
        Func<string, bool>? has,
        Func<string, int, string?>? at,
        Func<string, int, IReadOnlyList<string>?>? items,
        int row,
        string value) =>
        when is null || Evaluate.AsCondition(when, new MissingScope(has, at, items, row, value));

    /// <summary>The finished columns of this engine, as a <c>uniq</c> asks about them.</summary>
    private static RowReader ReaderOf(
        IReadOnlyDictionary<string, string[]> columns,
        Func<string, int, IReadOnlyList<string>?>? itemsOf)
    {
        string? ValueAt(string name, int row) => columns[name][row];
        return new RowReader(
            columns.ContainsKey,
            ValueAt,
            (when, row) => MissingRowEligible(
                when, columns.ContainsKey, ValueAt, itemsOf, row, string.Empty));
    }

    private sealed class MissingScope : Evaluate.IScope
    {
        private readonly Func<string, bool>? _has;
        private readonly Func<string, int, string?>? _at;
        private readonly Func<string, int, IReadOnlyList<string>?>? _items;
        private readonly int _row;
        private readonly string _value;

        internal MissingScope(
            Func<string, bool>? has, Func<string, int, string?>? at,
            Func<string, int, IReadOnlyList<string>?>? items, int row, string value)
        {
            _has = has;
            _at = at;
            _items = items;
            _row = row;
            _value = value;
        }

        public bool Has(string name) =>
            name == Imperfections.MissingValueName || (_has is not null && _has(name));

        public string Value(string name) =>
            name == Imperfections.MissingValueName ? _value : _at?.Invoke(name, _row) ?? "";

        public IReadOnlyList<string>? List(string name) =>
            name == Imperfections.MissingValueName ? null : _items?.Invoke(name, _row);
    }

    private sealed class RowScope : Evaluate.IScope
    {
        private readonly IReadOnlyDictionary<string, string[]> _columns;
        private readonly int _row;

        internal RowScope(IReadOnlyDictionary<string, string[]> columns, int row)
        {
            _columns = columns;
            _row = row;
        }

        public bool Has(string name) => _columns.ContainsKey(name);

        public string Value(string name) =>
            _columns.TryGetValue(name, out string[]? column) && _row < column.Length
                ? column[_row] ?? ""
                : "";

        public IReadOnlyList<string>? List(string name) =>
            (_columns as RunColumns)?.ListAt(name, _row);
    }

    /// <summary>
    /// A <c>&lt;mix&gt;</c>: several ways to build one value, dealt from a deck exactly as the
    /// streaming engine deals it.
    /// </summary>
    /// <remarks>
    /// <para>Which rows take which case is decided first, by a deck keyed by the column, and each
    /// case then builds values only for the rows that chose it. Building every case for every row
    /// would be simpler and would take a different number of draws.</para>
    ///
    /// <para>A case's body is built over the rows dealt that case, in the order of the file: a
    /// row's place among them is its number in the case, which the streaming engine counts to the
    /// same value, and its absolute index is what a per-row draw keys on.</para>
    ///
    /// <para>Without a name of its own — an inline mix inside a pack generator body — or building
    /// one row, the deck is keyed by a draw and the cases are built the way a nameless body
    /// is.</para>
    /// </remarks>
    private static IReadOnlyList<string> MixValues(
        Mix mix, int count, Sfc32 prng, bool[]? flags, Ctx ctx, PerRow.Stream? stream,
        CellNotes? notes)
    {
        if (count == 0)
        {
            return Array.Empty<string>();
        }

        IReadOnlyList<Case> cases = mix.Cases;
        if (cases.Count == 0)
        {
            if (flags is not null)
            {
                Array.Fill(flags, false, 0, Math.Min(count, flags.Length));
            }

            return Enumerable.Repeat("", count).ToArray();
        }

        (string seed, string id, bool keyed) = PerRow.LayoutDraws(stream, ctx.OneRow, count, prng);
        if (keyed)
        {
            var rows = new int[count];
            for (int i = 0; i < count; i++)
            {
                rows[i] = stream!.RowAt(i);
            }

            return KeyedMixValues(mix, rows, seed, id, prng, ctx, flags, notes);
        }

        var result = new string[count];
        Array.Fill(result, "");
        List<int>[] dealt = DealCases(mix, count, seed, id, ctx, flags);
        for (int c = 0; c < cases.Count; c++)
        {
            List<int> taken = dealt[c];
            if (taken.Count == 0)
            {
                continue;
            }

            CellNotes? ofCase = notes?.Fresh(taken.Count);
            IReadOnlyList<string> drawn =
                CaseValues(cases[c], taken.Count, prng, ctx, stream, ofCase);
            for (int i = 0; i < taken.Count; i++)
            {
                result[taken[i]] = drawn[i];
                notes?.Take(taken[i], ofCase, i);
            }
        }

        return result;
    }

    /// <summary>
    /// Deal each of <paramref name="count"/> positions a case, and list the positions each case got.
    /// </summary>
    /// <remarks>
    /// Inside a uniq the deck is whole-run over the positions (see <see cref="PerRow.LayoutDeck"/>).
    /// The flag reads the same deal the value does, so the two cannot disagree on a row — that is
    /// the point of a ground-truth column.
    /// </remarks>
    private static List<int>[] DealCases(
        Mix mix, int count, string seed, string id, Ctx ctx, bool[]? flags)
    {
        IReadOnlyList<Case> cases = mix.Cases;
        Deck deck = PerRow.LayoutDeck(
            ctx, count, Deck.PercentWeights(mix.Percent, cases.Count), seed, id);
        List<int>[] dealt = cases.Select(_ => new List<int>()).ToArray();
        for (int i = 0; i < count; i++)
        {
            int c = deck.CategoryAt(i);
            dealt[c].Add(i);
            if (flags is not null && i < flags.Length)
            {
                flags[i] = cases[c].Anomaly;
            }
        }

        return dealt;
    }

    /// <summary>A keyed mix over the rows it covers, one value per position.</summary>
    private static string[] KeyedMixValues(
        Mix mix,
        IReadOnlyList<int> rows,
        string seed,
        string id,
        Sfc32 prng,
        Ctx ctx,
        bool[]? flags,
        CellNotes? notes)
    {
        var result = new string[rows.Count];
        Array.Fill(result, "");
        List<int>[] dealt = DealCases(mix, rows.Count, seed, id, ctx, flags);
        for (int c = 0; c < mix.Cases.Count; c++)
        {
            List<int> positions = dealt[c];
            if (positions.Count == 0)
            {
                continue;
            }

            int[] caseRows = positions.Select(i => rows[i]).ToArray();
            CellNotes? ofCase = notes?.Fresh(positions.Count);
            IReadOnlyList<string> drawn = CaseValues(
                mix.Cases[c], positions.Count, prng, ctx,
                new PerRow.Stream(seed, $"{id}#c{c}", caseRows),
                ofCase,
                keyedMix: true);
            for (int local = 0; local < positions.Count; local++)
            {
                result[positions[local]] = drawn[local];
                notes?.Take(positions[local], ofCase, local);
            }
        }

        return result;
    }

    /// <summary>A case body: its pieces concatenated, each built for the rows that chose it.</summary>
    /// <remarks>
    /// <paramref name="keyedMix"/> marks a case dealt by a KEYED mix: a mix nested in it is dealt
    /// over the very same rows, keyed, without a draw of its own — whatever the size of the
    /// case. <paramref name="notes"/>, when given, receives what is known of each cell beside its
    /// text.
    /// </remarks>
    private static IReadOnlyList<string> CaseValues(
        Case caseSpec, int count, Sfc32 prng, Ctx ctx, PerRow.Stream? stream,
        CellNotes? notes, bool keyedMix = false)
    {
        var parts = new System.Text.StringBuilder[count];
        for (int i = 0; i < count; i++)
        {
            parts[i] = new System.Text.StringBuilder();
        }

        // Parts are numbered among ALL of them, literals included: the streaming engine numbers
        // them off the same list, and a different count here would key the same part under a
        // different name.
        for (int p = 0; p < caseSpec.Parts.Count; p++)
        {
            CasePart part = caseSpec.Parts[p];
            PerRow.Stream? sub = stream?.Named($"{stream.Id}#p{p}");
            // Only a part that is the whole value can make it a list, or a date.
            CellNotes? ofPart = ListItems.IsSolePart(caseSpec, part) ? notes : null;
            IReadOnlyList<string> values;
            if (part.Text is not null)
            {
                // `${{Name}}` in a case body reads the row the case is on — the same seam a
                // nested `<switch>` finds its subject through. A generator beside it draws a NEW
                // value; a reference keeps the record coherent with what the row already holds.
                var built = new string[count];
                for (int i = 0; i < count; i++)
                {
                    built[i] = Interpolate.Apply(
                        part.Text, ctx.Config.Inject, new CaseLookup(ctx, ctx.RowOf(stream, i)));
                }

                values = built;
            }
            else if (part.Gen is not null)
            {
                List<long?>? dates = ofPart?.Instants is null ? null : new List<long?>(count);
                values = ColumnValues(part.Gen, count, prng, ctx, sub, null, dates);
                ofPart?.Made(part.Gen, dates);
            }
            else if (part.Mix is not null)
            {
                values = keyedMix
                    ? KeyedMixValues(
                        part.Mix, stream!.Rows!, stream.Seed, sub!.Id, prng, ctx, null, ofPart)
                    : MixValues(part.Mix, count, prng, null, ctx, sub, ofPart);
            }
            else
            {
                values = NestedSwitchValues(part.SwitchSpec!, count, prng, ctx, sub, ofPart);
            }

            for (int i = 0; i < count; i++)
            {
                parts[i].Append(values[i]);
            }
        }

        return parts.Select(b => b.ToString()).ToArray();
    }

    /// <summary>
    /// A switch: look the subject's value up in the table.
    /// </summary>
    /// <remarks>
    /// An entry is built over THE ROWS THAT CHOSE IT, exactly as a mix builds a case over the
    /// rows it won. Built over the whole run, the values that land on rows belonging to another
    /// branch would be dropped, and a <c>&lt;mix percent="20,80"&gt;</c>
    /// inside <c>&lt;case is="Male"&gt;</c> would apportion its 20% across all the rows rather
    /// than across the men, where the config plainly asks for one man in five.
    /// <para>
    /// A row with no match and no default is empty — which is a value, not a failure: a country
    /// with no currency listed simply has none here.
    /// </para>
    /// </remarks>
    private static string[] SwitchValues(
        Switch spec, int count, IReadOnlyList<int> rows, Sfc32 prng,
        IReadOnlyDictionary<string, string[]> columns, Ctx ctx, string name, CellNotes? notes)
    {
        // The subject's whole column is already here.
        columns.TryGetValue(spec.On, out string[]? subject);
        var result = new string[count];
        FillBranches(
            spec, name, rows, row => subject?[row], prng, ctx, notes,
            (at, value, ofBranch, local) =>
            {
                result[rows[at]] = value;
                notes?.Take(rows[at], ofBranch, local);
            });
        return result;
    }

    /// <summary>
    /// A <c>&lt;switch&gt;</c> written inside a <c>&lt;case&gt;</c> — the nested form, which
    /// contributes a value rather than a column.
    /// </summary>
    /// <remarks>
    /// It splits THE ROWS OF THE BRANCH IT SITS IN. <c>stream</c> already carries those rows and
    /// this part's name, so position <c>i</c> here is the cell the streaming engine resolves at the
    /// absolute row.
    /// </remarks>
    private static IReadOnlyList<string> NestedSwitchValues(
        Switch spec, int count, Sfc32 prng, Ctx ctx, PerRow.Stream? stream, CellNotes? notes)
    {
        var rows = new int[count];
        for (int i = 0; i < count; i++)
        {
            rows[i] = ctx.RowOf(stream, i);
        }

        var result = new string[count];
        Array.Fill(result, "");
        FillBranches(
            spec, stream?.Id ?? "", rows,
            row => ctx.SiblingAt?.Invoke(spec.On, row),
            prng, ctx, notes,
            (at, value, ofBranch, local) =>
            {
                result[at] = value;
                notes?.Take(at, ofBranch, local);
            });
        return result;
    }

    /// <summary>
    /// Split <paramref name="rows"/> by branch, build each branch over its own, and hand every row
    /// its value by its place in <paramref name="rows"/> — with the branch's notes and the cell's
    /// place in them, of the kinds <paramref name="like"/> asks for.
    /// </summary>
    private static void FillBranches(
        Switch spec, string streamId, IReadOnlyList<int> rows, Func<int, string?> subjectAt,
        Sfc32 prng, Ctx ctx, CellNotes? like, Action<int, string, CellNotes?, int> place)
    {
        Func<string, int> branchOf = SwitchBranches.Of(spec);
        List<int>[] taken = Enumerable.Range(0, SwitchBranches.Count(spec))
            .Select(_ => new List<int>())
            .ToArray();
        for (int at = 0; at < rows.Count; at++)
        {
            int branch = branchOf(subjectAt(rows[at]) ?? "");
            if (branch >= 0)
            {
                taken[branch].Add(at);
            }
        }

        for (int k = 0; k < taken.Length; k++)
        {
            List<int> positions = taken[k];

            // A branch no row chose draws nothing at all.
            if (positions.Count == 0)
            {
                continue;
            }

            CellNotes? ofBranch = like?.Fresh(positions.Count);
            IReadOnlyList<string> values = CaseValues(
                SwitchBranches.Body(spec, k), positions.Count, prng, ctx,
                new PerRow.Stream(
                    ctx.Config.Seed, SwitchBranches.StreamId(spec, streamId, k),
                    positions.Select(at => rows[at]).ToArray()),
                ofBranch);
            for (int local = 0; local < positions.Count; local++)
            {
                place(positions[local], values[local], ofBranch, local);
            }
        }
    }

    /// <summary>
    /// A column drawn from a named distribution.
    /// </summary>
    /// <remarks>
    /// Every row takes the SAME number of uniforms, however the distribution is shaped. That is
    /// not an implementation detail: a variable draw count would make a row depend on the rows
    /// before it, and the streaming engines could not then compute row nine million on its own.
    /// </remarks>
    private static IReadOnlyList<string> Distribute(
        IReadOnlyDictionary<string, string> attrs, int count, Sfc32 prng, Ctx ctx,
        Func<int, int>? rowAt)
    {
        IReadOnlyList<string> dynamic = DistParams.ExpressionParams(attrs);
        Distributions.Spec? fixedSpec = dynamic.Count == 0 ? Distributions.Parse(attrs) : null;
        var result = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            DistParams.Resolved? resolved = null;
            if (fixedSpec is null)
            {
                int row = rowAt is null ? i : rowAt(i);
                resolved = DistParams.Resolve(
                    attrs,
                    dynamic,
                    row,
                    name => ctx.HasSibling is not null && ctx.HasSibling(name),
                    name => ctx.SiblingAt?.Invoke(name, row),
                    name => ctx.ItemsOf?.Invoke(name, row));
            }

            // Nothing to draw from, so nothing is drawn: the row comes out empty, which is what
            // `<gen type="formula">` does with the same input. One rule for "the source said
            // nothing", wherever the source is read.
            if (resolved is { Empty: true })
            {
                // The uniforms are spent anyway. Otherwise blanking one cell would slide every
                // value after it, and a `parent=` filter would quietly rewrite the rest of the
                // column.
                for (int d = 0; d < DistParams.Draws(attrs); d++)
                {
                    prng.Next();
                }

                result.Add("");
                continue;
            }

            Distributions.Spec spec =
                fixedSpec ?? Distributions.Parse(resolved?.Attrs ?? attrs);
            var uniforms = new double[spec.Draws];
            for (int d = 0; d < spec.Draws; d++)
            {
                uniforms[d] = Seekable.OpenUnit(prng.Next());
            }

            result.Add(Distributions.Format(Distributions.Sample(spec, uniforms), spec));
        }

        return result;
    }

    /// <summary>What a finished value still goes through: the mask and the case transform.</summary>
    /// <summary>
    /// The passes that run over a finished column, in this order: outliers, then blanks, then
    /// formatting.
    /// </summary>
    /// <remarks>
    /// The order is the contract. Spiking after blanking would multiply an empty string, and
    /// formatting before either would format a value that is about to be replaced.
    /// </remarks>
    /// <summary>
    /// One generator's finished values for a whole column, keyed the way the streaming engine
    /// keys them.
    /// </summary>
    /// <remarks>
    /// Three shapes, and which one applies is the streaming engine's own split: a LISTED column
    /// — a <c>text</c> list, a weighted file column, a weighted pack — is laid out exactly over
    /// the rows and permuted, never picked per row; an independent generator is built ROW BY ROW
    /// off <c>(seed, streamId, row)</c>, with the modifiers applied inside that loop so
    /// <c>anomaly=</c> spends the row's own draw; everything else keeps the older shape.
    /// <para>Without a <paramref name="stream"/> — an inline generator, a nested pack body — all
    /// three collapse to the last, which is what those callers want.</para>
    /// </remarks>
    /// <summary>
    /// A repeating generator's cells — a LIST per row — wherever the generator is written.
    /// </summary>
    /// <remarks>
    /// A <c>&lt;gen&gt;</c> inside a <c>&lt;switch&gt;</c> or <c>&lt;mix&gt;</c> branch repeats
    /// exactly as one at the top of a sequence. Only the sequence level used to reach the repeat
    /// code, so a branch's <c>repeat="1..3"</c> came out as one value a row on this engine — and
    /// on this engine alone, since the streaming one and the reference build the branch with the
    /// same code as any other column.
    /// <para>
    /// <paramref name="flagTextOut"/> receives one label per element, parallel to the values, when
    /// the caller names an <c>anomaly_flag</c>; it is left empty when there is nothing to label.
    /// </para>
    /// </remarks>
    private static IReadOnlyList<string> RepeatValues(
        Gen gen, Repeat.Spec repeat, int count, Sfc32 prng, Ctx ctx, PerRow.Stream? stream,
        List<string>? flagTextOut = null)
    {
        // order="sequential" with a fixed repeat: the row's values are decided by its position,
        // so none of the layout below applies — there is nothing to lay out, and the only draws
        // are the per-element modifiers'.
        if (WalkedRepeat(gen, repeat, count, prng, ctx, stream, flagTextOut) is { } walked)
        {
            return walked;
        }

        if (DynamicAddress.IsDynamicTemplate(gen))
        {
            return RepeatByAddress(gen, repeat, count, prng, ctx, stream, flagTextOut);
        }

        PerRow.Stream dealt = DealtStream(stream, count, prng, ctx);

        // A listed column deals every element of every row from one deck and reads the slots the
        // length deck gave the row; anything drawn takes one sub-stream per element. Which of the
        // two is the streaming engine's own split.
        Gen element = new(gen.Type, Repeat.Without(gen.Attrs));
        Func<int, string, int, string>? modify = ElementModifier(gen, repeat, dealt);
        if (ListedValues(gen, ctx) is { } listed)
        {
            return RepeatKeyed.BuildLayout(
                repeat, listed.Values, listed.Weights, count, dealt, modify, gen.Attrs, flagTextOut);
        }

        // A pack whose own body keeps a share is built over the slots — but not under `distinct`,
        // where a cell chooses its values rather than being dealt them.
        if (!repeat.Distinct && PackNeedsWholeColumn(element, ctx))
        {
            Gen bare = new(gen.Type, NumberGen.WithoutModifiers(element.Attrs));
            Ctx overSlots = ctx with
            {
                Config = ctx.Config.WithSeed(dealt.Seed), ColumnRow = null, OneRow = false,
            };
            return RepeatKeyed.BuildBody(
                repeat, count, dealt,
                slots => ColumnValues(
                    bare, slots, prng, overSlots, new PerRow.Stream(dealt.Seed, dealt.Id, null)),
                modify, gen.Attrs, flagTextOut);
        }

        return RepeatKeyed.BuildDraws(
            repeat, count, dealt, element, ctx.RegexMax,
            // One element of ONE row, told which row and which element stream it is, as the
            // streaming engine's one-row build is: a pack body seeds itself from them, and a
            // distribution reads its parameter off the row.
            e =>
            {
                IReadOnlyList<string> done = Finish(
                    Generate(
                        e.Gen,
                        1,
                        e.Prng,
                        ctx with
                        {
                            ColumnStreamId = e.StreamId, ColumnRow = e.Row, OneRow = true,
                            ElementWalk = e.Walk,
                        },
                        null,
                        _ => e.Row),
                    e.Gen.Attrs,
                    e.Prng,
                    e.Flag);
                return done.Count > 0 ? done[0] : "";
            },
            flagTextOut);
    }

    /// <summary>The stream a repeating column is dealt from.</summary>
    /// <remarks>
    /// Its own, when it has one and covers more than a single row. A build with no column of its own
    /// — an inline generator inside a pack body — or one building a single row is dealt under a key
    /// drawn from its PRNG, and takes the same road. The ROW stays the run's own either way: a
    /// <c>&lt;distinct&gt;</c> redrawing row 43 draws the list's elements at row 43.
    /// </remarks>
    private static PerRow.Stream DealtStream(PerRow.Stream? stream, int count, Sfc32 prng, Ctx ctx)
    {
        (string seed, string id, bool keyed) = PerRow.LayoutDraws(stream, ctx.OneRow, count, prng);
        return keyed
            ? stream!
            : new PerRow.Stream(
                seed,
                id,
                stream?.Rows ?? (count == 1 && ctx.ColumnRow is int row ? new[] { row } : ctx.Rows));
    }

    /// <summary>The addresses of a template a column completes, read off the columns beside it.</summary>
    private static DynamicTemplate.Addresses AddressesOf(Gen gen, Ctx ctx) =>
        new(gen, ctx.Locale, ctx.Packs, row => new CaseLookup(ctx, row));

    /// <summary>A repeating template whose address a column completes: the lists of each address apart.</summary>
    private static IReadOnlyList<string> RepeatByAddress(
        Gen gen, Repeat.Spec repeat, int count, Sfc32 prng, Ctx ctx, PerRow.Stream? stream,
        List<string>? flagTextOut)
    {
        var result = new string[count];
        var labels = new string[count];
        Array.Fill(labels, "false");
        foreach (DynamicTemplate.Part part in DynamicTemplate.Parts(
            gen, count, AddressesOf(gen, ctx), i => ctx.RowOf(stream, i), stream, ctx.OneRow))
        {
            List<string>? own = flagTextOut is null ? null : new List<string>();
            IReadOnlyList<string> values = RepeatValues(
                part.Gen, repeat, part.Positions.Count, prng, ctx with { Rows = part.Rows },
                part.Stream, own);
            for (int k = 0; k < part.Positions.Count; k++)
            {
                result[part.Positions[k]] = values[k];
                if (own is not null && k < own.Count)
                {
                    labels[part.Positions[k]] = own[k];
                }
            }
        }

        flagTextOut?.AddRange(labels);
        return result;
    }

    /// <summary>A template whose address a column completes: the cells of each address apart.</summary>
    private static IReadOnlyList<string> CellsByAddress(
        Gen gen, int count, Sfc32 prng, Ctx ctx, PerRow.Stream? stream, bool[]? anomalyFlags,
        List<long?>? instants)
    {
        var result = new string[count];
        var dates = new long?[count];
        foreach (DynamicTemplate.Part part in DynamicTemplate.Parts(
            gen, count, AddressesOf(gen, ctx), i => ctx.RowOf(stream, i), stream, ctx.OneRow))
        {
            var spiked = new bool[part.Positions.Count];
            List<long?>? made = instants is null ? null : new List<long?>(part.Positions.Count);
            IReadOnlyList<string> values = ColumnValues(
                part.Gen, part.Positions.Count, prng, ctx with { Rows = part.Rows }, part.Stream,
                spiked, made);
            for (int k = 0; k < part.Positions.Count; k++)
            {
                int at = part.Positions[k];
                result[at] = values[k];
                if (anomalyFlags is not null && at < anomalyFlags.Length)
                {
                    anomalyFlags[at] = spiked[k];
                }

                // A row whose address named a list has a text and no date.
                dates[at] = made is not null && k < made.Count ? made[k] : null;
            }
        }

        instants?.AddRange(dates);
        return result;
    }

    internal static IReadOnlyList<string> ColumnValues(
        Gen gen,
        int count,
        Sfc32 prng,
        Ctx ctx,
        PerRow.Stream? stream,
        bool[]? anomalyFlags = null,
        List<long?>? instants = null,
        List<string>? repeatFlags = null)
    {
        // A formula or a date offset in a branch reads the row's own columns; it has nothing to
        // lay out and nothing of the per-row draw below to share.
        if (BranchDerived.IsRowLocal(gen))
        {
            return BranchDerived.Values(gen, count, prng, ctx, stream, instants);
        }

        if (Repeat.Parse(gen.Attrs) is { } repeat)
        {
            return RepeatValues(gen, repeat, count, prng, ctx, stream, repeatFlags);
        }

        if (DynamicAddress.IsDynamicTemplate(gen))
        {
            return CellsByAddress(gen, count, prng, ctx, stream, anomalyFlags, instants);
        }

        // A number's length groups are laid out inside `Generate` (see NumberLengthValues) and
        // come back bare, so they take the whole-column road below like any other layout and
        // get their modifiers once, keyed.
        if (stream is null)
        {
            return Finish(
                Generate(gen, count, prng, ctx, instants, i => ctx.RowOf(null, i)), gen.Attrs, prng,
                anomalyFlags, instants, ctx, i => ctx.RowOf(null, i));
        }

        // A LISTED column — a text list, a weighted file column, a pack, a plain file — is dealt
        // from a deck, keyed by the column, exactly as the streaming engine deals it.
        if (ListedValues(gen, ctx) is { } list)
        {
            string[] laid = PerRow.ExactTextLayout(
                list.Values, list.Weights, count, stream, ctx, prng);
            return FinishKeyed(laid, gen, prng, anomalyFlags, stream, ctx);
        }

        // `sample="exact"` on a quantile read deals the distribution's strata instead of drawing
        // from it. Built a row at a time it would see a count of one and hand every row the
        // median.
        if (gen.Type == "file" && Quantile.IsQuantile(gen.Attrs) && Quantile.IsExactSample(gen.Attrs))
        {
            IReadOnlyList<string> raw = FileGen.Load(gen.Attrs, ctx.BaseDir, ctx.Packs.DataRoots);
            var source = Quantile.Read(raw, (gen.Attrs.GetValueOrDefault("src") ?? "").Trim());
            int decimals = Quantile.DecimalsFor(gen.Attrs, source);
            var swept = new string[count];
            for (int i = 0; i < count; i++)
            {
                swept[i] = Quantile.ExactAt(source, decimals, stream.Seed, stream.Id, i);
            }

            return FinishKeyed(swept, gen, prng, anomalyFlags, stream, ctx);
        }

        // Two types the streaming engine builds INLINE: the value follows the position, and only
        // the one draw that perturbs it is keyed by the row.
        if (gen.Type == "timeseries")
        {
            return FinishKeyed(
                TimeseriesKeyed(gen.Attrs, count, stream), gen, prng, anomalyFlags, stream, ctx);
        }

        if (gen.Type == "pattern")
        {
            return FinishKeyed(
                PatternKeyed(gen.Attrs, count, ctx, stream), gen, prng, anomalyFlags, stream, ctx);
        }

        // A weighted choice inside an advanced_regex — `(?%{RU:70|US:20|DE:10})` — is a quota
        // over the column like any other share. Decided one row at a time it awards every row to
        // the largest share: 100% RU, not 70/20/10.
        bool weighted = WeightedTemplatePack(gen, ctx) is not null
            || PlainListedValues(gen, ctx) is not null
            || (gen.Type == "advanced_regex"
                && AdvancedRegexGen.HasWeightedChoice(gen.Attr("value") ?? ""));
        if (PerRow.PerRowBuildable(
            gen, count, weighted, PackNeedsWholeColumn(gen, ctx), ctx.OneRow))
        {
            var built = new List<string>(count);
            for (int i = 0; i < count; i++)
            {
                Sfc32 rowPrng = PerRow.RowGenerator(stream, stream.RowAt(i));
                var one = new bool[1];
                // One row's instant lands in its own scratch: the inner call knows nothing of
                // `i`, and a later `missing=` pass has to line up with the values it blanked.
                List<long?>? scratch = instants is null ? null : new List<long?>(1);
                int here = stream.RowAt(i);
                IReadOnlyList<string> done = Finish(
                    Generate(
                        gen,
                        1,
                        rowPrng,
                        ctx with { ColumnStreamId = stream.Id, ColumnRow = here, OneRow = true },
                        scratch,
                        _ => here),
                    gen.Attrs, rowPrng, one, scratch,
                    // One value, on ONE row of the run — so the view carries that row rather
                    // than letting position 0 read row 0 of every sibling.
                    ctx, _ => here);
                built.Add(done.Count > 0 ? done[0] : "");
                if (anomalyFlags is not null)
                {
                    anomalyFlags[i] = one[0];
                }

                instants?.Add(scratch is { Count: > 0 } ? scratch[0] : null);
            }

            return built;
        }

        return FinishKeyed(
            Generate(
                gen,
                count,
                prng,
                // `OneRow` is NOT set here: this is the whole-column path, and a pack that
                // needs the WHOLE column in a run of count="1" is a column-wide build that
                // happens to hold one row. Salting its body's seed with that row made this
                // engine answer differently from the streaming ones. The row is still carried,
                // because a pack body built for one row runs its own sequences through this
                // same path and inherits `OneRow` from the build around it.
                ctx with
                {
                    ColumnStreamId = stream.Id,
                    ColumnRow = count == 1 ? stream.RowAt(0) : null,
                },
                // The sink goes down this path too. A WALKED date is never built row by row — it
                // reads the position, not the randomness — so a keyed build of one lands here, and
                // with no sink its instants were never kept: the offset fell back to reading the
                // printed text, and a source with format="YYYY-MM-DD" put every offset at
                // midnight.
                instants,
                stream.RowAt,
                stream),
            gen, prng, anomalyFlags, stream, ctx, instants);
    }

    /// <summary>
    /// An <c>advanced_regex</c> column: walked row by row off the column's own streams, with a deck
    /// per weighted choice, when it has a column of its own — see <see cref="AdvancedRegexGen.Column"/>.
    /// </summary>
    /// <remarks>
    /// An element of a repeating column is dealt its branches by the column (see
    /// <see cref="RepeatShares.ElementWalks"/>). Any other one-row build is a pick, not a column: it
    /// draws from the PRNG it was handed, exactly as the streaming engine's one-row build does.
    /// </remarks>
    private static IReadOnlyList<string> AdvancedRegexColumn(
        Gen gen, int count, Sfc32 prng, Ctx ctx, PerRow.Stream? stream)
    {
        if (ctx.ElementWalk is { } walk)
        {
            return new[] { walk(prng) };
        }

        PerRow.Stream? keyed = ctx.OneRow && count == 1 ? null : stream;
        return AdvancedRegexGen.Column(
            gen.Attrs, count, ctx.RegexMax, prng, keyed?.Seed, keyed?.Id,
            keyed is null ? i => i : keyed.RowAt);
    }

    /// <summary>
    /// <c>&lt;gen type="number" length="2,10-12" percent="85,15"&gt;</c>: the length GROUP is dealt
    /// from a deck, the digits are the row's own draw.
    /// </summary>
    /// <remarks>
    /// The deck is keyed by <c>{streamId}#lenpct</c> and read at the row's number in its group,
    /// exactly as the streaming engine reads it; the digits come from the row's seekable stream
    /// through the same one-row build the streaming engine runs on the gen pinned to that group.
    /// Without a column of its own (an inline build, a one-row build), the key comes from the PRNG
    /// and the digits follow it in order.
    /// <para>The digits come back BARE. <c>anomaly=</c>, <c>missing=</c>, <c>mask=</c> and
    /// <c>case=</c> belong to the caller, applied once over the column — see
    /// <see cref="NumberGen.PinLength"/>, which drops them from the pinned gen.</para>
    /// </remarks>
    private static IReadOnlyList<string> NumberLengthValues(
        Gen gen,
        IReadOnlyList<NumberGen.LengthChoice> lengths,
        int count,
        Sfc32 prng,
        Ctx ctx,
        PerRow.Stream? stream)
    {
        (string seed, string id, bool keyed) = PerRow.LayoutDraws(stream, ctx.OneRow, count, prng);
        Deck deck = PerRow.LayoutDeck(
            ctx,
            count,
            Deck.PercentWeights(gen.Attr("percent"), lengths.Count),
            seed,
            id + "#lenpct");
        var result = new string[count];
        for (int i = 0; i < count; i++)
        {
            Gen pinned = new(gen.Type, NumberGen.PinLength(gen.Attrs, lengths[deck.CategoryAt(i)]));
            IReadOnlyList<string> done;
            if (keyed)
            {
                int row = stream!.RowAt(i);
                done = Generate(
                    pinned,
                    1,
                    Seekable.Generator(seed, id, row),
                    ctx with { ColumnStreamId = id, ColumnRow = row, OneRow = true },
                    null,
                    _ => row);
            }
            else
            {
                // Unkeyed with a stream means a one-row build, so the one position is the
                // stream's one row.
                int row = stream?.RowAt(i) ?? i;
                done = Generate(pinned, 1, prng, ctx with { OneRow = true }, null, _ => row);
            }

            result[i] = done.Count > 0 ? done[0] : "";
        }

        return result;
    }

    /// <summary>
    /// <see cref="Finish"/>, with the two modifier draws taken from the column's own
    /// <c>#anom</c> and <c>#miss</c> streams, keyed by the row, wherever the streaming engines
    /// take them from there.
    /// </summary>
    /// <remarks>
    /// That is every column built WHOLE — an inline type, a pack, a file, a body's share, a
    /// number's length groups, a walk in order, an exact quantile sweep, a row link — because the
    /// streaming engines lay those out and then apply both modifiers on the keyed streams, a row
    /// at a time. Only a one-row build draws them off its own PRNG: that PRNG is the row's seekable
    /// stream, which is exactly what the streaming engines hand the same build. An http column is
    /// the exception that is not laid out: the streaming engines resolve it a row at a time, so its
    /// modifiers follow that build's stream. This engine used to key only the inline types, and
    /// blanked and spiked different rows of a pack or a file than the streaming engines did.
    /// </remarks>
    private static IReadOnlyList<string> FinishKeyed(
        IReadOnlyList<string> values,
        Gen gen,
        Sfc32 prng,
        bool[]? anomalyFlags,
        PerRow.Stream stream,
        Ctx? cols = null,
        List<long?>? instants = null) =>
        KeysModifierDraws(gen, cols)
            ? FinishWith(values, gen.Attrs, anomalyFlags, stream, cols, instants)
            : Finish(values, gen.Attrs, prng, anomalyFlags, instants, cols);

    /// <summary>Whether a build with a column of its own keys its modifier draws by the row.</summary>
    private static bool KeysModifierDraws(Gen gen, Ctx? ctx) =>
        PerRow.InlineAnomalyTypes.Contains(gen.Type)
        || (ctx?.OneRow != true && gen.Type != "http");

    /// <summary>
    /// <see cref="Finish"/>, with the anomaly and missing draws taken from a stream rather than
    /// in order.
    /// </summary>
    private static IReadOnlyList<string> FinishWith(
        IReadOnlyList<string> values,
        IReadOnlyDictionary<string, string> attrs,
        bool[]? anomalyFlags,
        PerRow.Stream stream,
        Ctx? cols = null,
        List<long?>? instants = null)
    {
        var result = new List<string>(values);

        Imperfections.Anomaly? anomaly = Imperfections.ParseAnomaly(attrs);
        if (anomaly is { } a)
        {
            for (int i = 0; i < result.Count; i++)
            {
                bool selected = a.Probability > 0
                    && PerRow.PurposeDraw(stream, "#anom", stream.RowAt(i)) < a.Probability;
                // The flag says what happened off the very draw that did it: a selected word, or
                // a number the spike printed the same, is left as it was, so it is not an outlier.
                string? outlier = selected ? Imperfections.SpikeOf(result[i], a.Factor) : null;
                if (anomalyFlags is not null && i < anomalyFlags.Length)
                {
                    anomalyFlags[i] = outlier is not null;
                }

                if (outlier is not null)
                {
                    result[i] = outlier;
                }
            }
        }

        Imperfections.Missing? missing = Imperfections.ParseMissing(attrs);
        if (missing is { } m && m.Probability > 0)
        {
            for (int i = 0; i < result.Count; i++)
            {
                // The eligibility test comes BEFORE the draw — see `ApplyMissing`.
                if (!MissingRowEligible(
                        m.When, cols?.HasSibling, cols?.SiblingAt, cols?.ItemsOf, stream.RowAt(i),
                        result[i]))
                {
                    continue;
                }

                if (PerRow.PurposeDraw(stream, "#miss", stream.RowAt(i)) < m.Probability)
                {
                    result[i] = m.Token;
                    // A blanked cell has no spike left to label. `anomaly_flag` is the ground
                    // truth an outlier detector is scored against, and the anomalies page
                    // promises the flag and the spike "can never disagree".
                    if (anomalyFlags is not null && i < anomalyFlags.Length)
                    {
                        anomalyFlags[i] = false;
                    }

                    // Nor a date for a column measuring from this one to start at.
                    if (instants is not null && i < instants.Count && instants[i] is not null)
                    {
                        instants[i] = Instants.NoDate;
                    }
                }
            }
        }

        return FormatValues(result, attrs);
    }

    /// <summary>
    /// The value list and the deck weights a column lays out, when its values are LISTED rather
    /// than drawn: a <c>text</c> list, a weighted file column, a pack, a plain file.
    /// </summary>
    /// <remarks>
    /// These are the ones the streaming engine sends down one path — it has no separate uniform
    /// case, so an unweighted list arrives here too, with equal weights. Anything else returns null
    /// and is drawn per row.
    /// </remarks>
    internal static Listed? ListedValues(Gen gen, Ctx ctx)
    {
        // `order="sequential"` reads the position, so there is no layout to speak of.
        if (gen.Attrs.GetValueOrDefault("order") == "sequential")
        {
            return null;
        }

        if (gen.Attrs.ContainsKey("weight"))
        {
            // `row=` links whole rows of the file; the choice is not this column's.
            if (!string.IsNullOrWhiteSpace(gen.Attrs.GetValueOrDefault("row")))
            {
                return null;
            }

            FileGen.Weighted? weighted =
                FileGen.LoadWeighted(gen.Attrs, ctx.BaseDir, ctx.Packs.DataRoots);
            return weighted is null ? null : new Listed(weighted.Values, weighted.Weights);
        }

        if (WeightedTemplatePack(gen, ctx) is { } pack)
        {
            return new Listed(pack.Values, pack.Weights);
        }

        // A PLAIN pack and a PLAIN file list take the same road as a plain text list: dealt from a
        // deck of equal weights, not picked row by row. A per-row pick leaves every value's count
        // to chance, and inside a <uniq> that chance decided whether the run collects.
        if (PlainListedValues(gen, ctx) is { } plain)
        {
            return new Listed(plain, Deck.EqualWeights(plain.Count));
        }

        if (gen.Type != "text")
        {
            return null;
        }

        IReadOnlyList<string> values = SplitText(gen.Attr("value") ?? "");
        return new Listed(values, Deck.PercentWeights(gen.Attr("percent"), values.Count));
    }

    /// <summary>The value list of a PLAIN pack or a PLAIN file — no weights, no rows, no quantile.</summary>
    private static IReadOnlyList<string>? PlainListedValues(Gen gen, Ctx ctx)
    {
        if (gen.Type == "template")
        {
            string address = gen.Attr("value") ?? "";
            string? locale = PackLocale(gen, ctx);
            if (address.Length == 0 || !ctx.Packs.Exists(address, locale))
            {
                return null;
            }

            DataPacks.Entry entry = ctx.Packs.Load(address, locale);
            if (entry.Generator is not null || entry.Weighted || entry.Values.Count == 0)
            {
                return null;
            }

            return entry.Values;
        }

        if (gen.Type == "file"
            && gen.Attrs.GetValueOrDefault("order") != "sequential"
            && !gen.Attrs.ContainsKey("weight")
            && string.IsNullOrWhiteSpace(gen.Attrs.GetValueOrDefault("row"))
            && !Quantile.IsQuantile(gen.Attrs))
        {
            try
            {
                IReadOnlyList<string> values = FileGen.Load(gen.Attrs, ctx.BaseDir, ctx.Packs.DataRoots);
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

    /// <summary>
    /// A <c>&lt;gen type="template"&gt;</c> pointing at a pack that carries its own weights — its
    /// line counts, as written.
    /// </summary>
    /// <remarks>
    /// A synthetic address (<c>person.b_day</c> and its kind) is resolved inside the generator
    /// and has no pack file behind it, so asking the registry would throw rather than answer.
    /// </remarks>
    private static (IReadOnlyList<string> Values, double[] Weights)? WeightedTemplatePack(
        Gen gen, Ctx ctx)
    {
        if (gen.Type != "template")
        {
            return null;
        }

        string path = gen.Attr("value") ?? "";
        string? locale = PackLocale(gen, ctx);
        if (path.Length == 0 || !ctx.Packs.Exists(path, locale))
        {
            return null;
        }

        DataPacks.Entry entry = ctx.Packs.Load(path, locale);
        return entry.Weighted && entry.Weights is not null
            ? (entry.Values, entry.Weights)
            : null;
    }

    /// <summary>
    /// Whether a pack GENERATOR apportions a share over the whole column. Its values are
    /// computed rather than listed, so there is no list to lay out.
    /// </summary>
    internal static bool PackNeedsWholeColumn(Gen gen, Ctx ctx)
    {
        if (gen.Type != "template")
        {
            return false;
        }

        string path = gen.Attr("value") ?? "";
        string? locale = PackLocale(gen, ctx);
        return path.Length != 0
            && ctx.Packs.Exists(path, locale)
            && ctx.Packs.NeedsWholeColumn(path, locale, ctx.Locale);
    }

    /// <summary>
    /// The locale a pack address resolves in: <c>local=</c> on the <c>&lt;gen&gt;</c> when it
    /// carries one, the run's locale otherwise — the same rule <c>&lt;env local=&gt;</c> follows.
    ///
    /// Reading only the run's locale made a gen-level <c>local=</c> a NO-OP. Measured:
    /// <c>&lt;gen type="template" value="person.lastName" local="de"/&gt;</c> gave
    /// Voigt/Riedel/Winkelmann in the reference and <c>Smith Smith Smith</c> here. Not merely the
    /// wrong language — <c>Smith</c> is the heaviest line of the weighted ENGLISH file, so the
    /// column came out a CONSTANT, and <c>check</c> called it valid.
    /// </summary>
    private static string? PackLocale(Gen gen, Ctx ctx)
    {
        string? local = gen.Attr("local");
        return string.IsNullOrWhiteSpace(local) ? ctx.Locale : local;
    }


    /// <summary>
    /// <c>&lt;gen type="timeseries" noise=…&gt;</c> keyed by the row.
    /// </summary>
    /// <remarks>
    /// The value follows the POSITION — a series read at a point of the run — while the noise
    /// follows the ROW, on the dedicated <c>:ts</c> stream the streaming engine uses. Same two
    /// names, same two uniforms, same series.
    /// </remarks>
    private static IReadOnlyList<string> TimeseriesKeyed(
        IReadOnlyDictionary<string, string> attrs, int count, PerRow.Stream stream)
    {
        Stats.Timeseries.Spec spec = Stats.Timeseries.Parse(attrs);
        Func<long, double> noise = Stats.Timeseries.NoiseAt(spec, r =>
        {
            double[] u = Seekable.Uniforms(stream.Seed, $"{stream.Id}:ts", r, 2);
            return Stats.Timeseries.StandardNormal(u[0], u[1]);
        });

        var result = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            // Read at the ROW: inside a `parent=` child or a `<mix>` case, row 7 is still row 7 of
            // the run, not the 7th slot the subset was dealt.
            int row = stream.RowAt(i);
            result.Add(Distributions.ToFixed(
                Stats.Timeseries.ValueAt(spec, row, noise(row)), spec.Decimals));
        }

        return result;
    }

    /// <summary>
    /// <c>&lt;gen type="pattern"&gt;</c> keyed by the row.
    /// </summary>
    /// <remarks>
    /// As with timeseries: the curve is read at the ROW, and so is the one draw that places the
    /// value inside its band, on the streaming engine's <c>:pat</c> stream. A subset reads the
    /// run's curve at its own rows, so the curve is stretched over the whole run, not over the
    /// rows the subset was dealt.
    /// </remarks>
    private static IReadOnlyList<string> PatternKeyed(
        IReadOnlyDictionary<string, string> attrs, int count, Ctx ctx, PerRow.Stream stream)
    {
        Pattern.PatternGen gen = Pattern.PatternGen.Of(attrs, ctx.BaseDir, ctx.Packs.DataRoots);
        bool draws = gen.Draws;
        int span = stream.Rows is not null ? ctx.Config.Count : count;
        double denom = span > 1 ? span - 1 : 1;
        var result = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            double u = draws
                ? Seekable.Uniforms(stream.Seed, $"{stream.Id}:pat", stream.RowAt(i), 1)[0]
                : 0;
            result.Add(gen.ValueAt(stream.RowAt(i) / denom, u));
        }

        return result;
    }

    /// <summary>
    /// <c>anomaly=</c>, <c>missing=</c> and the formatting layer for ONE element of a repeating
    /// LISTED column.
    /// </summary>
    /// <remarks>
    /// The two probability draws come off the row's <c>#anom</c> and <c>#miss</c> streams with a
    /// budget of the row's maximum length, so element k always gets the same uniform however
    /// long its row turned out to be.
    /// </remarks>
    private static Func<int, string, int, string>? ElementModifier(
        Gen gen, Repeat.Spec spec, PerRow.Stream stream)
    {
        Imperfections.Anomaly? anomaly = Imperfections.ParseAnomaly(gen.Attrs);
        Imperfections.Missing? missing = Imperfections.ParseMissing(gen.Attrs);
        string? mask = gen.Attrs.GetValueOrDefault("mask");
        string? kase = gen.Attrs.GetValueOrDefault("case");
        bool hasAnomaly = anomaly is { Probability: > 0 };
        bool hasMissing = missing is { Probability: > 0 };
        bool hasFormat = mask is not null || (kase is not null && Transforms.IsCaseTransform(kase));
        if (!hasAnomaly && !hasMissing && !hasFormat)
        {
            return null;
        }

        int budget = Math.Max(1, spec.Max);
        Func<int, int, double>? anomalyAt =
            hasAnomaly ? RepeatKeyed.ElementUniforms(stream, "#anom", budget) : null;
        Func<int, int, double>? missingAt =
            hasMissing ? RepeatKeyed.ElementUniforms(stream, "#miss", budget) : null;

        return (row, value, k) =>
        {
            string result = value;
            if (anomalyAt is not null && anomalyAt(row, k) < anomaly!.Value.Probability)
            {
                result = Imperfections.SpikeOf(result, anomaly.Value.Factor) ?? result;
            }

            if (missingAt is not null && missingAt(row, k) < missing!.Value.Probability)
            {
                result = missing.Value.Token;
            }

            return Transforms.FormatCell(mask, kase, result);
        };
    }

    internal static IReadOnlyList<string> Finish(
        IReadOnlyList<string> values, IReadOnlyDictionary<string, string> attrs, Sfc32 prng,
        bool[]? anomalyFlags = null, List<long?>? instants = null,
        // What `missing_when=` reads when it names another column, and which row of the run each
        // position of this build sits on. `rowAt` of null means the position IS the row.
        Ctx? cols = null, Func<int, int>? rowAt = null)
    {
        var result = new List<string>(values);

        Imperfections.Anomaly? anomaly = Imperfections.ParseAnomaly(attrs);
        if (anomaly is not null)
        {
            Imperfections.ApplyAnomaly(result, anomaly.Value, prng, anomalyFlags);
        }

        Imperfections.Missing? missing = Imperfections.ParseMissing(attrs);
        if (missing is not null)
        {
            var before = new List<string>(result);
            Imperfections.ApplyMissing(
                result,
                missing.Value,
                prng,
                missing.Value.When is null
                    ? null
                    : (i, value) => MissingRowEligible(
                        missing.Value.When, cols?.HasSibling, cols?.SiblingAt, cols?.ItemsOf,
                        rowAt is null ? i : rowAt(i), value));
            // A cell `missing=` blanked no longer shows the date it was built from, so the instant
            // behind it goes too — otherwise a column measuring from this one would produce a date
            // on a row whose source says nothing. `mask=`/`case=` below change only the SPELLING,
            // which is exactly what the instant outlives.
            if (instants is not null)
            {
                for (int i = 0; i < Math.Min(result.Count, instants.Count); i++)
                {
                    if (result[i] != before[i] && instants[i] is not null)
                    {
                        instants[i] = Instants.NoDate;
                    }
                }
            }

            // And the ground-truth flag goes with it, for the same reason. `anomaly_flag` is sold
            // as the label an outlier detector is scored against, and the anomalies page promises
            // the flag and the spike "can never disagree" — but a blanked cell HAS no spike to
            // agree with.
            if (anomalyFlags is not null)
            {
                for (int i = 0; i < Math.Min(result.Count, anomalyFlags.Length); i++)
                {
                    if (result[i] != before[i])
                    {
                        anomalyFlags[i] = false;
                    }
                }
            }
        }

        return FormatValues(result, attrs);
    }

    /// <summary>
    /// <c>case=</c> and <c>mask=</c>, which reach the same code the <c>|upper</c> and
    /// <c>|mask:</c> filters do so the three ways of asking cannot drift apart.
    /// </summary>
    private static IReadOnlyList<string> FormatValues(
        List<string> result, IReadOnlyDictionary<string, string> attrs)
    {
        string? mask = attrs.GetValueOrDefault("mask");
        string? kase = attrs.GetValueOrDefault("case");
        if (mask is null && kase is null)
        {
            return result;
        }

        for (int i = 0; i < result.Count; i++)
        {
            result[i] = Transforms.FormatCell(mask, kase, result[i]);
        }

        return result;
    }

    /// <summary>
    /// Element <c>index mod N</c>, or a refusal once the data runs out under <c>cycle="false"</c>.
    /// </summary>
    /// <remarks>
    /// Looping is the default because a short list walked over many rows is the ordinary case —
    /// twelve months across a year of daily records. <c>cycle="false"</c> is for when running out is
    /// a mistake worth hearing about rather than something to paper over by starting again.
    /// </remarks>
    /// <summary>
    /// Which of <c>size</c> positions row <c>index</c> reads, wrapping unless
    /// <c>cycle="false"</c>.
    /// </summary>
    /// <remarks>
    /// Split out of <see cref="PickSequential"/> because a walked date range has positions without
    /// having a list: its values are computed from an index, and only this part applies.
    /// </remarks>
    internal static long SequentialIndex(long size, long index, bool cycle)
    {
        if (size <= 0)
        {
            return 0;
        }

        if (!cycle && index >= size)
        {
            throw new InvalidOperationException(
                $"order=\"sequential\" cycle=\"false\": the source has only {size} "
                + $"values, so row {index + 1} has none — shorten count= or lengthen the source");
        }

        return index % size;
    }

    internal static string PickSequential(IReadOnlyList<string> list, int index, bool cycle) =>
        list.Count == 0 ? "" : list[(int)SequentialIndex(list.Count, index, cycle)];

    /// <summary>
    /// The values of ONE row when a fixed <c>repeat="N"</c> rides <c>order="sequential"</c>.
    /// </summary>
    /// <remarks>
    /// Element k of row r takes source index <c>r * N + k</c>: the walk carries on across rows
    /// rather than restarting, which is what makes <c>repeat="1"</c> mean exactly what
    /// <c>order="sequential"</c> alone has always meant. A row is still a function of its own
    /// number, so this resolves the same way on every engine.
    /// <para>
    /// Only a FIXED repeat reaches here. A ranged one has no stride, and the validator refuses it
    /// (<c>TDC254</c>) rather than inventing one.
    /// </para>
    /// </remarks>
    internal static IReadOnlyList<string> SequentialRow(
        IReadOnlyList<string> list, int row, int n, bool cycle)
    {
        var out_ = new List<string>(n);
        for (int k = 0; k < n; k++)
        {
            int at = (row * n) + k;
            // The bound is checked here rather than in SequentialIndex, because with a repeat the
            // number that ran out is a position in the walk and not a row — and a message naming
            // the wrong one sends a reader to the wrong attribute.
            if (!cycle && list.Count > 0 && at >= list.Count)
            {
                throw new InvalidOperationException(
                    $"order=\"sequential\" cycle=\"false\": the source has only {list.Count} "
                    + $"values, so row {row + 1} runs out at element {k + 1} — shorten count=, "
                    + "shorten repeat=, or lengthen the source");
            }

            out_.Add(PickSequential(list, at, true));
        }

        return out_;
    }

    /// <summary>
    /// The elements of a row of the walk a fixed <c>repeat="N"</c> rides, or null when this is not
    /// that column.
    /// </summary>
    /// <remarks>
    /// Both engines ask the same question here, so neither spells the condition out and they cannot
    /// drift apart on which configs are walked; and both apply <c>missing=</c>, <c>anomaly=</c> and
    /// the formatting layer to these elements one by one, as every other repeating column does.
    /// </remarks>
    internal static Func<int, IReadOnlyList<string>>? WalkedElements(
        Gen gen, Repeat.Spec? spec, string? baseDir, IReadOnlyList<string>? dataRoots)
    {
        if (spec is not { } walk || walk.Min != walk.Max)
        {
            return null;
        }

        if (gen.Type is not ("text" or "file")
            || gen.Attrs.GetValueOrDefault("order") != "sequential")
        {
            return null;
        }

        IReadOnlyList<string> list = gen.Type == "file"
            ? FileGen.Load(gen.Attrs, baseDir, dataRoots)
            : SplitText(gen.Attrs.GetValueOrDefault("value", ""));
        bool cycle = gen.Attrs.GetValueOrDefault("cycle") != "false";
        return row => SequentialRow(list, row, walk.Max, cycle);
    }

    /// <summary>
    /// A fixed <c>repeat="N"</c> riding <c>order="sequential"</c>, or null when this is not that
    /// column.
    /// </summary>
    /// <remarks>
    /// Each element takes <c>missing=</c>, <c>anomaly=</c> and the formatting layer on its own and
    /// is labelled on its own, off the same <c>#miss</c>/<c>#anom</c> draws the streaming engine
    /// reads. The walk used to be returned joined and untouched: every modifier was ignored here,
    /// while the streaming engine blanked or re-cased the whole cell and never spiked it.
    /// <para>
    /// <paramref name="flagTextOut"/> receives one label per element, parallel to the values, when
    /// the column names an <c>anomaly_flag</c> and has an <c>anomaly=</c> to label; it is left
    /// empty otherwise, so the caller keeps its plain <c>false</c> per row.
    /// </para>
    /// </remarks>
    private static IReadOnlyList<string>? WalkedRepeat(
        Gen gen, Repeat.Spec spec, int count, Sfc32 prng, Ctx ctx, PerRow.Stream? stream,
        List<string>? flagTextOut)
    {
        Func<int, IReadOnlyList<string>>? elementsAt =
            WalkedElements(gen, spec, ctx.BaseDir, ctx.Packs.DataRoots);
        if (elementsAt is null)
        {
            return null;
        }

        var probeStream = new PerRow.Stream("", "", null);
        bool wantsModifier = ElementModifier(gen, spec, probeStream) is not null;
        bool wantsFlag = flagTextOut is not null
            && RepeatKeyed.ElementFlag(gen.Attrs, spec, probeStream) is not null;
        var result = new List<string>(count);

        // Nothing to apply: no draw is taken, so a walk without modifiers is exactly what it was.
        if (!wantsModifier && !wantsFlag)
        {
            for (int i = 0; i < count; i++)
            {
                result.Add(Repeat.Join(elementsAt(i), spec));
            }

            return result;
        }

        PerRow.Stream dealt = DealtStream(stream, count, prng, ctx);
        Func<int, string, int, string>? modify = ElementModifier(gen, spec, dealt);
        Func<int, string, int, bool>? flag =
            wantsFlag ? RepeatKeyed.ElementFlag(gen.Attrs, spec, dealt) : null;
        for (int i = 0; i < count; i++)
        {
            int row = dealt.RowAt(i);
            IReadOnlyList<string> raws = elementsAt(i);
            var parts = new List<string>(raws.Count);
            for (int k = 0; k < raws.Count; k++)
            {
                parts.Add(modify is null ? raws[k] : modify(row, raws[k], k));
            }

            result.Add(Repeat.Join(parts, spec));
            if (flag is not null)
            {
                var marks = new List<string>(raws.Count);
                for (int k = 0; k < raws.Count; k++)
                {
                    marks.Add(flag(row, raws[k], k) ? "true" : "false");
                }

                // A parallel list of true/false joins with the separator alone, as every other
                // repeating column's flag does.
                flagTextOut!.Add(string.Join(spec.Separator, marks));
            }
        }

        return result;
    }

    internal static IReadOnlyList<string> SplitText(string value) =>
        value.Split(',').Select(Whitespace.Trim).ToArray();

    private static void Emit(
        StringBuilder to, EachSources eachInfo,
        IReadOnlyList<Line> lines,
        IReadOnlyDictionary<string, string[]> columns, int row, string? inject)
    {
        foreach (Line line in lines)
        {
            // Its if= is read on the row the fixture stands beside: it used to be ignored in all
            // five, so a header the config said to leave out was printed anyway.
            if (!line.IsGroup && line.Each is null && line.IfExpr is not null
                && !Condition(line.IfExpr, columns, row))
            {
                continue;
            }

            // A fixture line is one output line, and RenderLine hands back the LINES.
            foreach (string text in RenderLine(line, columns, row, inject, eachInfo))
            {
                to.Append(text);
            }
        }
    }

    /// <summary>What an <c>each=</c> line can walk: the repeating sequences, and the pools.</summary>
    private sealed record EachSources(
        IReadOnlyDictionary<string, Repeat.Spec> Info, IReadOnlyDictionary<string, PoolTable> Pools);

    /// <summary>
    /// One line — or, with <c>each="NAME"</c>, one line per element of that list or pool record.
    /// </summary>
    /// <remarks>
    /// Returns the text with its newline already attached, because a line with <c>each</c> may
    /// produce several and a list with nothing in it must produce none at all: a customer with no
    /// orders leaves no blank row behind.
    /// </remarks>
    private static IReadOnlyList<string> RenderLine(
        Line line, IReadOnlyDictionary<string, string[]> columns, int row, string? inject,
        EachSources each)
    {
        // A per-row pool walks THIS row's table; a run-wide one the table every row shares.
        Each.Walked? Pool(string name) =>
            (columns as RunColumns)?.RowPools.TryGetValue(name, out RowPoolAccess? own) == true
                ? Each.Walked.OfRow(own!, row)
                : each.Pools.TryGetValue(name, out PoolTable? table) ? new Each.Walked(table, 0) : null;
        if (line.IsGroup)
        {
            return Each.RenderGroup(line, row, inject, each.Info, Pool, new RowLookup(columns, row));
        }

        string? listName = line.Each?.Trim();
        if (!string.IsNullOrEmpty(listName))
        {
            return Each.Render(line, listName, row, inject, each.Info, Pool, new RowLookup(columns, row));
        }

        var text = new StringBuilder();
        foreach (DataPart part in line.Parts)
        {
            if (part.IfExpr is null || Condition(part.IfExpr, columns, row))
            {
                text.Append(part.Text);
            }
        }

        return new[] { Interpolate.Apply(text.ToString(), inject, new RowLookup(columns, row)) + "\n" };
    }

    /// <summary>A <c>&lt;data&gt;</c> inside a <c>&lt;case&gt;</c>, resolved for ONE row.</summary>
    /// <remarks>
    /// <c>Has</c> is asked separately from the value because an ABSENT name is not an empty one:
    /// a name nobody declared leaves its <c>${{…}}</c> as written, which the validator has
    /// already refused, while a declared column empty on this row renders as nothing.
    /// </remarks>
    private sealed class CaseLookup : Interpolate.ILookup
    {
        private readonly Ctx _ctx;
        private readonly int _row;

        internal CaseLookup(Ctx ctx, int row)
        {
            _ctx = ctx;
            _row = row;
        }

        public bool Has(string name) =>
            _ctx.Columns is { } columns
                ? columns.ContainsKey(name)
                : _ctx.HasSibling?.Invoke(name) ?? false;

        public string Value(string name)
        {
            if (_ctx.Columns is { } columns)
            {
                string[] column = columns[name];
                return _row < column.Length ? column[_row] : "";
            }

            return _ctx.SiblingAt?.Invoke(name, _row) ?? "";
        }
    }

    internal sealed class RowLookup : Interpolate.ILookup, Evaluate.IScope
    {
        private readonly IReadOnlyDictionary<string, string[]> _columns;
        private readonly int _row;

        internal RowLookup(IReadOnlyDictionary<string, string[]> columns, int row)
        {
            _columns = columns;
            _row = row;
        }

        public bool Has(string name) => _columns.ContainsKey(name);

        public string Value(string name)
        {
            string[] column = _columns[name];
            return _row < column.Length ? column[_row] : "";
        }

        public IReadOnlyList<string>? List(string name) =>
            (_columns as RunColumns)?.ListAt(name, _row);
    }
}
