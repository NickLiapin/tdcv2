using Tdcv2.Model;
using Tdcv2.Packs;
using Tdcv2.Parser;
using Tdcv2.Sequence;

namespace Tdcv2.Engine;

/// <summary>
/// Reject-and-retry for a pack's <c>&lt;valid&gt;</c> guard.
/// </summary>
/// <remarks>
/// <para>
/// Some identifiers have combinations that were never issued — a region code that does not exist, a
/// date inside a national ID that never happened. A pack states the rule as a predicate and the
/// engine draws again until it passes.
/// </para>
/// <para>
/// What is drawn again is chosen so that a share the pack declares survives. A guard on a check
/// digit has nothing to say about a 60/40 split written beside it, and drawing the split again for
/// the rejected rows took it off its hundred: 597 rows of 1000 where 600 were asked for. So a
/// sequence the guard does not read is left alone; of those it reads, the ones that declare no share
/// go first; and only when those cannot answer the guard are the shares dealt again, over the
/// rejected rows as a column of their own. <c>C</c> of a 60/30/10 list that the guard never accepts
/// then leaves its rows to <c>A</c> and <c>B</c> at two to one, which is their share of what passes.
/// </para>
/// <para>
/// Every shape a body may hold is drawn again the way it was drawn: by the same builder.
/// </para>
/// </remarks>
internal sealed class PackValid
{
    /// <summary>How many redraws a guard gets before the pack is called impossible.</summary>
    private const int Fuse = 100;

    /// <summary>Attempts that leave a declared share where it is, before the shares are dealt again too.</summary>
    private const int KeepSharesFor = 50;

    private readonly IReadOnlyList<SequenceSpec> _specs;
    private readonly RunColumns _columns;
    private readonly MemoryEngine.BodyBuild _build;
    private readonly int _count;
    private readonly MemoryEngine.Ctx _ctx;

    private PackValid(
        IReadOnlyList<SequenceSpec> specs, RunColumns columns,
        MemoryEngine.BodyBuild build, int count, MemoryEngine.Ctx ctx)
    {
        _specs = specs;
        _columns = columns;
        _build = build;
        _count = count;
        _ctx = ctx;
    }

    /// <summary>
    /// Draw again, for every row whose predicate is false, what the predicate reads.
    /// </summary>
    /// <remarks>
    /// Each attempt has a stream of its own, so the result is a function of the seed and the row. A
    /// sequence the caller pinned with a parameter is never drawn again.
    /// </remarks>
    internal static void Enforce(
        PackBody body, PackGenerator.Pinned pinned, RunColumns columns,
        MemoryEngine.BodyBuild build, int count, MemoryEngine.Ctx ctx)
    {
        if (body.Validate is not { } guard)
        {
            return;
        }

        bool Holds(int row) => Tdcv2.Compute.Compute.EvaluatePredicate(
            guard, MemoryEngine.FieldsOfRow(columns, row));
        List<int> rejected = Enumerable.Range(0, count).Where(row => !Holds(row)).ToList();
        if (rejected.Count > 0)
        {
            new PackValid(pinned.Specs, columns, build, count, ctx).Run(guard, pinned, rejected, Holds);
        }
    }

    private void Run(
        TDCParser.OpenCloseElementContext guard, PackGenerator.Pinned pinned, List<int> rejected,
        Func<int, bool> holds)
    {
        bool IsPinned(SequenceSpec spec) => pinned.Values.ContainsKey(spec.Name);
        IReadOnlySet<SequenceSpec> read = BodyReads.ReadBy(BodyReads.FieldNamesIn(guard), _specs);

        // What decides the answer: everything the guard reads but a value worked out from the
        // rest, and a parameter the caller pinned.
        List<SequenceSpec> deciding =
            _specs.Where(s => read.Contains(s) && !s.IsComputed && !IsPinned(s)).ToList();
        if (deciding.Count == 0)
        {
            throw NothingToRedraw(pinned);
        }

        IReadOnlySet<SequenceSpec> followers = BodyReads.ReadersOf(deciding, _specs);
        List<SequenceSpec> free =
            deciding.Where(s => !followers.Contains(s) && !KeepsShare(s)).ToList();
        IReadOnlySet<SequenceSpec> moved = BodyReads.ReadersOf(free, _specs);
        List<SequenceSpec> movedAndRead =
            _specs.Where(s => read.Contains(s) && moved.Contains(s) && !IsPinned(s)).ToList();
        List<SequenceSpec> computedAndRead =
            _specs.Where(s => read.Contains(s) && s.IsComputed && !IsPinned(s)).ToList();

        for (int attempt = 1; attempt <= Fuse; attempt++)
        {
            if (attempt <= KeepSharesFor && free.Count > 0)
            {
                DrawAgain(free, rejected, attempt);
                Follow(movedAndRead, rejected);
            }
            else
            {
                DrawAgain(deciding, rejected, attempt);
                Follow(computedAndRead, rejected);
            }

            rejected = rejected.Where(row => !holds(row)).ToList();
            if (rejected.Count > 0)
            {
                continue;
            }

            // And whatever else in the body reads a value that has changed.
            Follow(
                _specs.Where(s => followers.Contains(s) && !read.Contains(s) && !IsPinned(s)).ToList(),
                Enumerable.Range(0, _count).ToList());
            return;
        }

        throw new InvalidOperationException(
            $"pack generator <valid> constraint could not be satisfied for row {rejected[0]} "
            + $"after {Fuse} attempts — the base cannot produce a valid value");
    }

    /// <summary>
    /// A guard whose every input is pinned has had its answer from the start, and a hundred attempts
    /// would be a hundred no-ops ending in an error that named neither the parameter nor the value.
    /// </summary>
    private static Exception NothingToRedraw(PackGenerator.Pinned pinned)
    {
        string named = pinned.Values.Count == 0
            ? "the pinned parameters"
            : string.Join(", ", pinned.Values.Select(p => $"{p.Key}=\"{p.Value}\""));
        return new InvalidOperationException(
            $"pack generator <valid> rejects the value built from {named}, and every "
            + "sequence the guard reads is pinned, so there is nothing left to redraw. "
            + "Pass a value the pack accepts, or drop the parameter and let the pack "
            + "draw its own.");
    }

    /// <summary>Does this sequence keep a share: one it declares, or one of the weighted list it draws from?</summary>
    private bool KeepsShare(SequenceSpec spec) =>
        PackBody.DeclaresAShare(spec)
        || BodyWalk.GensOf(spec).Any(gen =>
        {
            string path = gen.Attr("value") ?? "";
            string? locale = gen.Attr("local") ?? _ctx.Locale;
            return gen.Type == "template"
                && (_ctx.Packs.Find(_ctx.Packs.Resolve(path, locale))?.Weighted == true
                    || _ctx.Packs.NeedsWholeColumn(path, locale, _ctx.Locale));
        });

    /// <summary>Draw <paramref name="specs"/> again for <paramref name="rows"/>, as a column that holds nothing but those rows.</summary>
    private void DrawAgain(IReadOnlyList<SequenceSpec> specs, IReadOnlyList<int> rows, int attempt) =>
        CopyRows(
            specs,
            Build(specs, rows, _ctx.Config.Seed + "|valid|" + attempt),
            rows.Select((row, from) => (from, row)));

    /// <summary>
    /// Bring the sequences that read a redrawn value up to date, on <paramref name="rows"/>.
    /// </summary>
    /// <remarks>
    /// A computed one is worked out again from its row. Any other is built as it was the first time,
    /// off the same seed, so a <c>&lt;mix&gt;</c> that prints the redrawn number keeps every row on
    /// the branch its share gave it.
    /// </remarks>
    private void Follow(IReadOnlyList<SequenceSpec> specs, IReadOnlyList<int> rows)
    {
        foreach (SequenceSpec spec in specs)
        {
            if (spec.IsComputed)
            {
                bool[] mask = MemoryEngine.ParentMask(spec, _columns, _count);
                foreach (int row in rows)
                {
                    _columns[spec.Name][row] =
                        mask[row] ? MemoryEngine.ComputeRow(spec, _columns, row) : null!;
                }

                continue;
            }

            var alone = new[] { spec };
            CopyRows(
                alone,
                Build(alone, Enumerable.Range(0, _count).ToList(), _ctx.Config.Seed),
                rows.Select(row => (row, row)));
        }
    }

    private (RunColumns Columns, Dictionary<string, long?[]> Instants) Build(
        IReadOnlyList<SequenceSpec> specs, IReadOnlyList<int> rows, string seed)
    {
        // Every column but those being built, cut down to the rows: what they may read.
        bool Kept(string column) => !specs.Any(spec => BodyReads.OwnsColumn(spec, column));
        var instants = new Dictionary<string, long?[]>(StringComparer.Ordinal);
        var lists = new Dictionary<string, Func<int, IReadOnlyList<string>>>(StringComparer.Ordinal);
        foreach (string name in _columns.Keys.Where(Kept))
        {
            if (_columns.ListOf(name) is { } items)
            {
                lists[name] = at => items(rows[at]);
            }
        }

        Config config = _ctx.Config;
        RunColumns built = MemoryEngine.BuildColumns(
            _ctx with
            {
                Config = new Config(
                    rows.Count, seed, config.Locale, config.Inject, config.RegexMaxLength, specs,
                    config.Block, config.Fixtures),
                Outer = _columns.Where(c => Kept(c.Key))
                    .ToDictionary(c => c.Key, c => rows.Select(row => c.Value[row]).ToArray()),
                OuterInstants = _build.Instants.Where(c => Kept(c.Key))
                    .ToDictionary(c => c.Key, c => rows.Select(row => c.Value[row]).ToArray()),
                OuterLists = lists,
                Body = _build with { Instants = instants },
            },
            new Dictionary<string, PoolTable>(StringComparer.Ordinal));
        return (built, instants);
    }

    /// <summary>Put the rebuilt rows into the body's own columns.</summary>
    private void CopyRows(
        IReadOnlyList<SequenceSpec> specs,
        (RunColumns Columns, Dictionary<string, long?[]> Instants) built,
        IEnumerable<(int From, int Row)> moves)
    {
        List<(int From, int Row)> all = moves.ToList();
        foreach ((string name, string[] values) in built.Columns)
        {
            if (!_columns.TryGetValue(name, out string[]? target)
                || !specs.Any(spec => BodyReads.OwnsColumn(spec, name)))
            {
                continue;
            }

            long?[]? to = _build.Instants.GetValueOrDefault(name);
            long?[]? from = built.Instants.GetValueOrDefault(name);
            foreach ((int source, int row) in all)
            {
                target[row] = values[source];
                if (to is not null)
                {
                    to[row] = from?[source];
                }
            }

            // Another `if=` branch may join its list with another separator.
            if (_columns.ListOf(name) is { } was && built.Columns.ListOf(name) is { } now)
            {
                Dictionary<int, int> moved = all.ToDictionary(move => move.Row, move => move.From);
                _columns.ListOf(
                    name,
                    row => moved.TryGetValue(row, out int source) ? now(source) : was(row));
            }
        }
    }
}
