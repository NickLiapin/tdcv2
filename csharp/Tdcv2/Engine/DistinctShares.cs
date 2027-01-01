using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using Tdcv2.Distribution;
using Tdcv2.Format;
using Tdcv2.Generators;
using Tdcv2.Model;
using Tdcv2.Prng;

namespace Tdcv2.Engine;

/// <summary>A value list and the integer weights of the deck it is dealt from.</summary>
internal sealed record Listed(IReadOnlyList<string> Values, double[] Weights);

/// <summary>The decks a <c>&lt;distinct&gt;</c> dealt together, by the seed and the stream of each.</summary>
/// <remarks>
/// The seed is part of the name: the body of a pack is built inside a column, with streams of its
/// own under a seed of its own.
/// </remarks>
internal sealed class JointDecks
{
    private readonly Dictionary<(string Seed, string StreamId), Deck> _decks = new();

    internal Deck? Of(string seed, string streamId) => _decks.GetValueOrDefault((seed, streamId));

    internal void Add(string seed, string streamId, Deck deck) => _decks[(seed, streamId)] = deck;
}

/// <summary>
/// The shares of a <c>&lt;distinct&gt;</c>: which of its members are dealt from decks over the same
/// rows, so that the decks can be dealt together, and which cell of a row gives way when two hold
/// one text. The port of the reference's <c>sequence/distinct-shares.ts</c>.
/// </summary>
/// <remarks>
/// <para>
/// A <c>&lt;distinct&gt;</c> compares the finished texts of a row. Left to a redraw alone it broke
/// the shares it met: the cell drawn again was a card no deck held. So the decks of a group are dealt
/// together first (<see cref="JointDeal"/>), and what still collides afterwards — a number beside a
/// list, a list on rows only the run can tell — is settled a row at a time
/// (<see cref="DistinctRepair"/>), the cell that holds no share giving way to the one that does.
/// </para>
/// <para>
/// A member that stands on some of the rows — <c>parent="G.M"</c>, a <c>&lt;case&gt;</c>,
/// <c>if="G == 'M'"</c> — is dealt over those. Where <c>G</c> is a plain list, its deck tells which
/// rows they are before anything is built, and the members on every row are dealt around the ones
/// that are not.
/// </para>
/// </remarks>
internal static class DistinctShares
{
    /// <summary>A deck of one member: over which rows it is dealt, and what its cards print.</summary>
    /// <param name="StreamId">The stream the engines deal it on.</param>
    /// <param name="Rows">
    /// Two sources that say the same here are dealt over the same rows, numbered alike; empty is all
    /// of them.
    /// </param>
    /// <param name="Weights">The weights of the deck.</param>
    /// <param name="TextOf">Null for a blank and for a value still to be drawn.</param>
    /// <param name="Crowd"><see cref="JointDeal.CrowdOf"/> the deck and its texts.</param>
    /// <param name="Asked">The config writes the shares: <c>percent=</c>.</param>
    /// <param name="StandsOn">
    /// Which values of one other column its rows hold, as far as these columns tell; null when it is
    /// not a column's to say.
    /// </param>
    internal sealed record Source(
        string StreamId, string Rows, double[] Weights, Func<int, string?> TextOf, Func<long> Crowd,
        bool Asked, Func<Columns, IfBranchValues.Taken?>? StandsOn = null);

    /// <summary>What is known of the columns that decide where a member stands.</summary>
    /// <param name="ValuesOf">The values of a plain list; null for any other column.</param>
    /// <param name="IsColumn">Is this the name of a column of the build?</param>
    internal sealed record Columns(
        Func<string, IReadOnlyList<string>?> ValuesOf, Func<string, bool> IsColumn);

    /// <summary>A plain list: every row of the run prints exactly the value it was dealt.</summary>
    internal sealed record PlainList(string StreamId, IReadOnlyList<string> Values, double[] Weights);

    /// <summary>Where a member stands: on the rows of these values of a plain list.</summary>
    internal sealed record Place(PlainList List, IReadOnlySet<string> Values);

    /// <summary>
    /// The decks of every <c>&lt;distinct&gt;</c> of this build, those of each group dealt together.
    /// </summary>
    /// <param name="config">The build.</param>
    /// <param name="alone">
    /// The columns that keep a deck of their own: a member of a <c>&lt;uniq&gt;</c> is dealt over the
    /// whole run.
    /// </param>
    /// <param name="listed">The list a generator reads.</param>
    /// <param name="mostRows">
    /// The most rows the build can ever have, <see cref="long.MaxValue"/> when a longer run may
    /// follow.
    /// </param>
    internal static JointDecks JointDecksOf(
        Config config, IReadOnlySet<string> alone, Func<Gen, Listed?> listed, long mostRows)
    {
        var moved = new HashSet<string>(
            config.EnvDistinctGroups.SelectMany(group => group).Concat(alone), StringComparer.Ordinal);
        var dealing = new Dealing(
            config, PlainLists(config.Sequences, moved.Contains, listed), mostRows);
        var byName = new Dictionary<string, SequenceSpec>(StringComparer.Ordinal);
        foreach (SequenceSpec spec in config.Sequences)
        {
            byName[spec.Name] = spec;
        }

        foreach (IReadOnlyList<string> group in config.EnvDistinctGroups)
        {
            List<SequenceSpec> specs =
                group.Where(byName.ContainsKey).Select(name => byName[name]).ToList();
            IReadOnlySet<string> read = ReadByFellows(specs, config.Inject);
            dealing.Deal(
                specs.ConvertAll(spec => alone.Contains(spec.Name)
                    ? Array.Empty<Source>()
                    : SourcesOf(spec, config.Inject, listed)),
                m => read.Contains(specs[m].Name));
        }

        foreach (SequenceSpec spec in config.Sequences.Where(spec => !alone.Contains(spec.Name)))
        {
            foreach (IReadOnlyList<string> group in
                     spec.DistinctGroups ?? Array.Empty<IReadOnlyList<string>>())
            {
                dealing.Deal(
                    group.Select(name => SourcesOfField(spec, name, listed)).ToList(), _ => false);
            }
        }

        return dealing.Joint;
    }

    /// <summary>The groups of one build, dealt one after another.</summary>
    private sealed class Dealing
    {
        private readonly string _seed;
        private readonly Func<string, PlainList?> _lists;
        private readonly Columns _columns;
        private readonly long _mostRows;

        internal Dealing(Config config, Func<string, PlainList?> lists, long mostRows)
        {
            _seed = config.Seed;
            _lists = lists;
            _columns = new Columns(column => lists(column)?.Values, IsColumnOf(config.Sequences));
            _mostRows = mostRows;
        }

        internal JointDecks Joint { get; } = new();

        /// <summary>Deal the decks of these members together.</summary>
        /// <param name="members">The decks of each member.</param>
        /// <param name="read">
        /// The members another one of the group reads: it counts their rows by their decks.
        /// </param>
        internal void Deal(IReadOnlyList<IReadOnlyList<Source>> members, Func<int, bool> read)
        {
            List<Cell> placed = members
                .SelectMany((sources, m) =>
                    sources.Select(source => new Cell(m, source, PlaceOf(source, _lists, _columns))))
                .ToList();
            List<Cell> known = placed.FindAll(cell => cell.IsKnown);
            bool across = known.Exists(one => known.Exists(one.MeetsApart));

            // Members on different rows are dealt over the rows of the run, the rest over their own.
            foreach (IGrouping<string, Cell> over in placed
                         .GroupBy(
                             cell => across && cell.IsKnown ? "" : cell.Source.Rows,
                             StringComparer.Ordinal)
                         .ToList())
            {
                List<List<Cell>> sides = over
                    .GroupBy(cell => cell.M)
                    .Select(side => side.ToList())
                    .ToList();
                if (sides.Count > 1)
                {
                    DealSides(sides, over.Key.Length == 0, read);
                }
            }
        }

        private void DealSides(List<List<Cell>> sides, bool overTheRun, Func<int, bool> read)
        {
            List<List<Deck>> dealt = JointDeal.DealTogether(
                sides.ConvertAll(side => side.ConvertAll(cell =>
                {
                    Source source = cell.Source;
                    Deck? held = Joint.Of(_seed, source.StreamId);
                    return new JointDeal.Member(
                        held ?? DeckOf(source.Weights, source.StreamId),
                        source.TextOf,
                        source.Crowd(),
                        overTheRun && cell.Place is not null ? StandingOf(cell.Place) : null,

                        // Dealt with another group already, or counted by its deck's windows.
                        held is not null || (cell.Place is not null && read(cell.M)));
                })),
                _mostRows);
            for (int k = 0; k < sides.Count; k++)
            {
                for (int d = 0; d < sides[k].Count; d++)
                {
                    string streamId = sides[k][d].Source.StreamId;
                    if (Joint.Of(_seed, streamId) is null)
                    {
                        Joint.Add(_seed, streamId, dealt[k][d]);
                    }
                }
            }
        }

        private Deck DeckOf(double[] weights, string streamId) =>
            Deck.Of(weights, Permute.Key(_seed, streamId));

        /// <summary>The rows of a place, counted by the deck of the list.</summary>
        private JointDeal.Standing StandingOf(Place place)
        {
            Deck deck = DeckOf(place.List.Weights, place.List.StreamId);
            int[] laneOf = place.List.Values
                .Select(value => place.Values.Contains(value) ? 0 : -1)
                .ToArray();
            Tally rows = Tally.OfDeck(deck, 1, laneOf);
            return new JointDeal.Standing(rows.Before, held => rows.RowOf(0, held), deck.W);
        }
    }

    /// <summary>A source of member <c>M</c> of a group, and where it stands.</summary>
    private sealed record Cell(int M, Source Source, Place? Place)
    {
        /// <summary>Is it told before the run which rows it stands on?</summary>
        internal bool IsKnown => Source.Rows.Length == 0 || Place is not null;

        /// <summary>
        /// Do two sources of different members meet on a row though they stand on different ones?
        /// </summary>
        internal bool MeetsApart(Cell other) =>
            M != other.M
            && Source.Rows != other.Source.Rows
            && (Place is null
                || other.Place is null
                || Place.List.StreamId != other.Place.List.StreamId
                || Place.Values.Overlaps(other.Place.Values));
    }

    /// <summary>
    /// What may stand on a plain list: what names it, where its values are, and their shares.
    /// </summary>
    private static readonly HashSet<string> PlainAttrs = new(StringComparer.Ordinal)
    {
        "type", "name", "value", "percent", "local", "src", "column", "header", "delimiter", "weight",
    };

    /// <summary>
    /// The plain lists of a build by the name a <c>parent=</c>, an <c>on=</c> or a condition gives
    /// them, null for any other column.
    /// </summary>
    /// <param name="specs">The columns of the build.</param>
    /// <param name="moved">
    /// The columns whose finished cells are not the ones their decks dealt.
    /// </param>
    /// <param name="listed">The list a generator reads.</param>
    internal static Func<string, PlainList?> PlainLists(
        IReadOnlyList<SequenceSpec> specs, Func<string, bool> moved, Func<Gen, Listed?> listed)
    {
        var known = new Dictionary<string, PlainList?>(StringComparer.Ordinal);
        return column =>
        {
            if (!known.TryGetValue(column, out PlainList? list))
            {
                list = PlainGen(specs, moved, column) is { } gen && listed(gen) is { } held
                    ? new PlainList(column, held.Values, held.Weights)
                    : null;
                known[column] = list;
            }

            return list;
        };
    }

    /// <summary>
    /// The generator of a column that prints on every row what it was dealt; null for any other.
    /// </summary>
    internal static Gen? PlainGen(
        IReadOnlyList<SequenceSpec> specs, Func<string, bool> moved, string column)
    {
        int dot = column.IndexOf('.');
        string name = dot < 0 ? column : column[..dot];
        SequenceSpec? spec = specs.FirstOrDefault(one => one.Name == name);
        if (spec is null || spec.Parent is not null || spec.Uniq || moved(name)
            || (dot >= 0 && spec.DistinctGroups is { Count: > 0 }))
        {
            return null;
        }

        Gen? gen = dot < 0
            ? spec.Gen
            : ListItems.FieldGens(spec).FirstOrDefault(own => own.Name == column[(dot + 1)..])?.Gen;
        return gen is not null && gen.Attrs.Keys.All(PlainAttrs.Contains) ? gen : null;
    }

    /// <summary>Is this the name of a column of the build, or of a field in one?</summary>
    internal static Func<string, bool> IsColumnOf(IReadOnlyList<SequenceSpec> specs)
    {
        var names = new HashSet<string>(specs.Select(spec => spec.Name), StringComparer.Ordinal);
        return name => names.Contains(name.Split('.', 2)[0]);
    }

    /// <summary>
    /// The place of a source; null for one on every row, and where no plain list says.
    /// </summary>
    internal static Place? PlaceOf(Source source, Func<string, PlainList?> lists, Columns columns) =>
        source.StandsOn?.Invoke(columns) is { } on && lists(on.On) is { } list
            ? new Place(list, on.Values)
            : null;

    /// <summary>The deck of one field of a compound sequence.</summary>
    internal static IReadOnlyList<Source> SourcesOfField(
        SequenceSpec spec, string field, Func<Gen, Listed?> listed) =>
        ListItems.FieldGens(spec).FirstOrDefault(own => own.Name == field) is { } found
            ? OfGen(found.Gen, $"{spec.Name}.{field}", "", listed)
            : Array.Empty<Source>();

    /// <summary>
    /// The decks of a member that makes one value a row, by the streams the engines deal them on.
    /// </summary>
    internal static IReadOnlyList<Source> SourcesOf(
        SequenceSpec spec, string? inject, Func<Gen, Listed?> listed)
    {
        if (spec.Uniq)
        {
            return Array.Empty<Source>();
        }

        string name = spec.Name;
        string rows = (spec.Parent ?? "").Trimmed();
        if (spec.Gen is not null)
        {
            return Standing(OfGen(spec.Gen, name, rows, listed), UnderParent(rows));
        }

        if (spec.Mix is not null)
        {
            return Standing(OfMix(spec.Mix, name + "#switch", rows, inject), UnderParent(rows));
        }

        if (spec.Branches is { Count: 1 } branches)
        {
            string stream = name + "#if0";
            if (branches[0].IfExpr is not { } condition)
            {
                return Standing(OfGen(branches[0].Gen, stream, rows, listed), UnderParent(rows));
            }

            string over = RowsNamed(rows, "if", condition.Trimmed());
            return Standing(
                OfGen(branches[0].Gen, stream, over, listed),
                Alone(rows, columns => IfBranchValues.Of(
                    branches, 0, columns.ValuesOf, columns.IsColumn)));
        }

        return spec.SwitchSpec is { } sw
            ? OfSwitch(sw, name, rows, inject, listed)
            : Array.Empty<Source>();
    }

    private static List<Source> OfSwitch(
        Switch sw, string name, string parent, string? inject, Func<Gen, Listed?> listed)
    {
        var taken = new SortedSet<string>(StringComparer.Ordinal);
        var sources = new List<Source>();
        Func<string, int> branchOf = SwitchBranches.Of(sw);
        for (int k = 0; k < SwitchBranches.Count(sw); k++)
        {
            string over;
            if (k < sw.Entries.Count)
            {
                // The rows an entry takes are those of its keys that no entry above it took.
                var own = new SortedSet<string>(sw.Entries[k].Keys, StringComparer.Ordinal);
                own.ExceptWith(taken);
                taken.UnionWith(own);
                if (own.Count == 0)
                {
                    continue;
                }

                over = RowsNamed(own.Prepend(sw.On).Prepend("is").Prepend(parent).ToArray());
            }
            else
            {
                over = RowsNamed(taken.Prepend(sw.On).Prepend("not").Prepend(parent).ToArray());
            }

            sources.AddRange(Standing(
                OfCase(
                    SwitchBranches.Body(sw, k), SwitchBranches.StreamId(sw, name, k), over, inject,
                    listed),
                Alone(parent, InBranch(sw, branchOf, k))));
        }

        return sources;
    }

    private static List<Source> Standing(
        IEnumerable<Source> sources, Func<Columns, IfBranchValues.Taken?>? where) =>
        sources.Select(source => source with { StandsOn = where }).ToList();

    /// <summary>Under a <c>parent=</c> as well, two columns say where a member stands.</summary>
    private static Func<Columns, IfBranchValues.Taken?>? Alone(
        string parent, Func<Columns, IfBranchValues.Taken?> where) =>
        parent.Length == 0 ? where : null;

    /// <summary>The rows of <c>parent="G.M"</c>.</summary>
    private static Func<Columns, IfBranchValues.Taken?>? UnderParent(string parent)
    {
        int dot = parent.IndexOf('.');
        if (dot < 0)
        {
            return null;
        }

        var on = new IfBranchValues.Taken(
            parent[..dot], new HashSet<string>(StringComparer.Ordinal) { parent[(dot + 1)..] });
        return columns => columns.ValuesOf(on.On) is null ? null : on;
    }

    /// <summary>The rows a <c>&lt;switch&gt;</c> gives to its branch <paramref name="k"/>.</summary>
    private static Func<Columns, IfBranchValues.Taken?> InBranch(
        Switch sw, Func<string, int> branchOf, int k) =>
        columns => columns.ValuesOf(sw.On) is { } values
            ? new IfBranchValues.Taken(
                sw.On,
                new HashSet<string>(values.Where(value => branchOf(value) == k), StringComparer.Ordinal))
            : null;

    private static string RowsNamed(params string[] by) => string.Join("\u0001", by);

    /// <summary>A case whose whole value is one generator, one mix, or plain text.</summary>
    private static IReadOnlyList<Source> OfCase(
        Case body, string streamId, string rows, string? inject, Func<Gen, Listed?> listed)
    {
        for (int p = 0; p < body.Parts.Count; p++)
        {
            CasePart part = body.Parts[p];
            if (!ListItems.IsSolePart(body, part))
            {
                continue;
            }

            if (part.Gen is not null)
            {
                return OfGen(part.Gen, $"{streamId}#p{p}", rows, listed);
            }

            if (part.Mix is not null)
            {
                return OfMix(part.Mix, $"{streamId}#p{p}", rows, inject);
            }
        }

        return LiteralOf(body, inject) is { } text
            ? new[] { new Source(streamId, rows, Deck.EqualWeights(1), _ => text, () => 10, false) }
            : Array.Empty<Source>();
    }

    private static IReadOnlyList<Source> OfGen(
        Gen gen, string streamId, string rows, Func<Gen, Listed?> listed)
    {
        // A list in a cell is dealt by its elements, not by the row.
        if (Repeats(gen) || SharedList(gen, listed) is not { } list)
        {
            return Array.Empty<Source>();
        }

        string? mask = gen.Attr("mask");
        string? caseName = gen.Attr("case");
        string? TextOf(int card)
        {
            string text = Transforms.FormatCell(mask, caseName, list.Values[card]);
            return text.Length == 0 ? null : text;
        }

        long Crowd() => JointDeal.CrowdOf(Deck.ShapeOf(list.Weights), TextOf);

        // A short plain list has the weights of every other plain list of its length.
        bool read = gen.Type != "text" && list.Weights.Length > 100;
        return new[]
        {
            new Source(
                streamId, rows, list.Weights, TextOf,
                read
                    ? () => PackCrowds
                        .GetValue(list.Weights, _ => new(StringComparer.Ordinal))
                        .GetOrAdd($"{mask}\u0001{caseName}", _ => Crowd())
                    : Crowd,
                gen.Attr("percent") is not null),
        };
    }

    /// <summary>
    /// The crowds of the lists read from packs and files, by the weights that came with each and by
    /// what dresses its values: a pool built again on every row must not go through a thousand names
    /// there.
    /// </summary>
    private static readonly ConditionalWeakTable<double[], ConcurrentDictionary<string, long>>
        PackCrowds = new();

    private static IReadOnlyList<Source> OfMix(Mix mix, string streamId, string rows, string? inject)
    {
        if (mix.Cases.Count == 0)
        {
            return Array.Empty<Source>();
        }

        string?[] texts = mix.Cases.Select(body => LiteralOf(body, inject)).ToArray();
        double[] weights = Deck.PercentWeights(mix.Percent, texts.Length);
        return new[]
        {
            new Source(
                streamId, rows, weights, card => texts[card],
                () => JointDeal.CrowdOf(Deck.ShapeOf(weights), card => texts[card]),
                mix.Percent is not null),
        };
    }

    /// <summary>
    /// What a case prints on every row; null when it prints nothing, draws or reads the row.
    /// </summary>
    private static string? LiteralOf(Case body, string? inject)
    {
        if (body.Parts.Any(part => part.Text is null || Interpolate.NamesIn(part.Text, inject).Any()))
        {
            return null;
        }

        string text = string.Concat(body.Parts.Select(part => part.Text));
        return text.Length == 0 ? null : text;
    }

    private static bool Repeats(Gen gen) => !Whitespace.IsBlank(gen.Attr("repeat"));

    /// <summary>
    /// The values and weights of a generator dealt from a deck that has shares to keep.
    /// </summary>
    /// <remarks>
    /// A plain list of more than a hundred values has none: it is shuffled, and any of its values is
    /// as good as another.
    /// </remarks>
    private static Listed? SharedList(Gen gen, Func<Gen, Listed?> listed) =>
        listed(gen) is { } list && HasShares(list) ? list : null;

    private static bool HasShares(Listed list) => Deck.ShapeOf(list.Weights).Even is not null;

    /// <summary>
    /// The members of a group that a fellow member reads: by <c>parent=</c>, <c>if=</c>, <c>on=</c>,
    /// an expression.
    /// </summary>
    /// <remarks>
    /// The reader took its rows from the values these drew, so they are the last to be drawn again.
    /// </remarks>
    internal static IReadOnlySet<string> ReadByFellows(
        IReadOnlyList<SequenceSpec> members, string? inject)
    {
        var names = new HashSet<string>(members.Select(spec => spec.Name), StringComparer.Ordinal);
        var read = new HashSet<string>(StringComparer.Ordinal);
        foreach (SequenceSpec spec in members)
        {
            RowTies ties = BoundColumns.Of(spec, inject, names.Contains, names.Contains);
            read.UnionWith(ties.Columns.Concat(ties.Tested).Where(name => name != spec.Name));
        }

        return read;
    }

    /// <summary>How firmly the cell of one row stands.</summary>
    /// <param name="pick">The case its mix dealt the row; null when none did.</param>
    /// <param name="subject">Reads a column on the row.</param>
    internal delegate Firmness Stands(int? pick, Func<string, string> subject);

    /// <summary>
    /// How firmly each cell of this member stands; <paramref name="read"/> when a fellow member reads
    /// it.
    /// </summary>
    internal static Stands StandsOf(SequenceSpec spec, bool read, MemoryEngine.Ctx ctx)
    {
        if (read)
        {
            return (_, _) => Firmness.Fixed;
        }

        if (spec.Mix is not null)
        {
            Firmness[] cases = spec.Mix.Cases
                .Select(body => Least(Firmness.Dealt, OfBody(body, ctx)))
                .ToArray();
            return (pick, _) => pick is { } dealt ? cases[dealt] : Firmness.Dealt;
        }

        if (spec.SwitchSpec is { } sw)
        {
            Func<string, int> branchOf = SwitchBranches.Of(sw);
            Firmness[] each = Enumerable.Range(0, SwitchBranches.Count(sw))
                .Select(k => OfBody(SwitchBranches.Body(sw, k), ctx))
                .ToArray();
            // A row no branch takes has no value to draw again.
            return (_, subject) =>
                branchOf(subject(sw.On)) is >= 0 and var branch ? each[branch] : Firmness.Fixed;
        }

        Firmness all = OwnGens(spec)
            .Select(gen => FirmnessOf(gen, ctx))
            .Aggregate(Firmness.Fixed, Least);
        return (_, _) => all;
    }

    /// <summary>The less firm of the two.</summary>
    internal static Firmness Least(Firmness a, Firmness b) => a > b ? a : b;

    private static IEnumerable<Gen> OwnGens(SequenceSpec spec) =>
        new[] { spec.Gen }
            .Concat((spec.Branches ?? Array.Empty<Branch>()).Select(branch => branch.Gen))
            .Concat((spec.Items ?? Array.Empty<Item>()).Select(item => item.Gen))
            .OfType<Gen>();

    /// <summary>How firmly a cell made by this generator stands.</summary>
    internal static Firmness FirmnessOf(Gen gen, MemoryEngine.Ctx ctx)
    {
        // An http answer is the service's word about its row.
        if (BoundColumns.BelongsToItsRow(gen) || gen.Type == "http")
        {
            return Firmness.Fixed;
        }

        if (MemoryEngine.ListedValues(gen, ctx) is { } list)
        {
            return !SeveralTexts(list) ? Firmness.Fixed
                : HasShares(list) ? Firmness.Dealt
                : Firmness.Even;
        }

        if (MemoryEngine.PackNeedsWholeColumn(gen, ctx))
        {
            return PackRedraw.FirmnessOf(gen, ctx);
        }

        bool keepsShare = gen.Attr("sample") == "exact" || DealsBranchesOnly(gen);
        return keepsShare ? Firmness.Dealt : Firmness.Drawn;
    }

    /// <summary>A pattern of weighted choices with nothing to draw beside them.</summary>
    private static bool DealsBranchesOnly(Gen gen) =>
        gen.Type == "advanced_regex"
        && gen.Attr("value") is { } pattern
        && AdvancedRegexGen.HasWeightedChoice(pattern)
        && !AdvancedRegexGen.DrawsFreely(pattern);

    private static bool SeveralTexts(Listed list)
    {
        string? first = null;
        for (int card = 0; card < list.Weights.Length; card++)
        {
            string value = list.Values[card];
            if (list.Weights[card] <= 0 || value == first)
            {
                continue;
            }

            if (first is not null)
            {
                return true;
            }

            first = value;
        }

        return false;
    }

    /// <summary>
    /// A case with one generator at most: any other tells its parts apart (<see cref="DealtParts"/>).
    /// </summary>
    private static Firmness OfBody(Case body, MemoryEngine.Ctx ctx) =>
        body.Parts.Where(part => part.Gen is not null)
            .Select(part => FirmnessOf(part.Gen!, ctx))
            .Aggregate(Firmness.Fixed, Least);

    /// <summary>The deck a member's cell was picked by before anything in it was drawn.</summary>
    /// <param name="Windowed">
    /// Dealt in windows even to a member of a <c>&lt;uniq&gt;</c> (<see cref="PerRow.LayoutDeck"/>).
    /// </param>
    internal sealed record PickDeck(string StreamId, double[] Weights, bool Windowed = false);

    /// <summary>
    /// The deck that dealt this member its case, or its length; null for any other shape.
    /// </summary>
    internal static PickDeck? PickDeckOf(SequenceSpec spec) =>
        spec.Mix is { Cases.Count: > 0 } mix
            ? new PickDeck(spec.Name + "#switch", Deck.PercentWeights(mix.Percent, mix.Cases.Count))
            : OwnGenOf(spec) is var (gen, streamId) ? PickDeckOf(gen, streamId)
            : null;

    /// <summary>
    /// The one generator of a member that is neither a mix nor a switch, and the stream it draws on;
    /// null for one that is.
    /// </summary>
    internal static (Gen Gen, string StreamId)? OwnGenOf(SequenceSpec spec) =>
        spec.Gen is not null ? (spec.Gen, spec.Name)
        // One generator with text around it: a member has no more than one.
        : spec.Items?.FirstOrDefault(i => i.Gen is not null && i.Field is null) is { } inside
            ? (inside.Gen!, spec.Name + "#p0")
        : spec.Branches is { Count: > 0 } branches
            ? (branches[0].Gen, spec.Name + "#if0")
            : null;

    /// <summary>
    /// The deck that dealt a number its length group, or a list its length; null for any other
    /// generator.
    /// </summary>
    internal static PickDeck? PickDeckOf(Gen gen, string streamId) =>
        LengthsOfList(gen) is { } repeat
            ? new PickDeck(streamId + "#replen", Repeat.LengthWeights(repeat), Windowed: true)
            : LengthsOf(gen) is { } lengths
                ? new PickDeck(
                    streamId + "#lenpct", Deck.PercentWeights(gen.Attr("percent"), lengths.Count))
                : null;

    /// <summary>
    /// The picks of a column built in memory over <paramref name="count"/> positions, by position.
    /// </summary>
    internal static Func<int, int?> PicksOf(PickDeck? pick, int count, MemoryEngine.Ctx ctx)
    {
        // On one row alone the column was dealt by a draw.
        if (pick is null || (ctx.OneRow && count == 1))
        {
            return _ => null;
        }

        Deck dealt = pick.Windowed
            ? Deck.Of(pick.Weights, Permute.Key(ctx.Config.Seed, pick.StreamId))
            : PerRow.LayoutDeck(ctx, count, pick.Weights, ctx.Config.Seed, pick.StreamId);
        return position => dealt.CategoryAt(position);
    }

    /// <summary>
    /// What the elements of a column built in memory over <paramref name="count"/> positions were
    /// dealt, by position; null when it deals them nothing.
    /// </summary>
    internal static Func<int, IReadOnlyList<HeldElement>>? HeldInColumn(
        Gen gen, PerRow.Stream? stream, int count, MemoryEngine.Ctx ctx)
    {
        if (stream is null
            || (ctx.OneRow && count == 1)
            || HeldElements.Of(gen, stream, ctx) is not { } heldOf)
        {
            return null;
        }

        List<bool>? noted = ctx.Eligible?.GetValueOrDefault(stream.Id);
        return position => heldOf(position, noted?[position]);
    }

    /// <summary>
    /// The generator held to what its row was dealt: the length, and what each element was.
    /// </summary>
    internal static Gen Keeping(Gen gen, Stays stays)
    {
        Gen kept = OfLength(gen, stays.Pick);
        return stays.Held is null ? kept : kept with { Held = stays.Held };
    }

    private static Gen OfLength(Gen gen, int? pick)
    {
        if (pick is not { } group)
        {
            return gen;
        }

        if (LengthsOfList(gen) is { } repeat)
        {
            var attrs = gen.Attrs.Where(attr => attr.Key != "lengths")
                .ToDictionary(attr => attr.Key, attr => attr.Value, StringComparer.Ordinal);
            attrs["repeat"] = (repeat.Min + group).ToString(CultureInfo.InvariantCulture);
            return new Gen(gen.Type, attrs);
        }

        return LengthsOf(gen) is { } lengths
            ? new Gen(gen.Type, NumberGen.WithLength(gen.Attrs, lengths[group]))
            : gen;
    }

    /// <summary>The lengths a list may have, when there are several; null otherwise.</summary>
    internal static Repeat.Spec? LengthsOfList(Gen gen) =>
        Repeat.Parse(gen.Attrs) is { } repeat && repeat.Max > repeat.Min ? repeat : null;

    private static IReadOnlyList<NumberGen.LengthChoice>? LengthsOf(Gen gen) =>
        Repeats(gen) || gen.Type != "number" ? null : NumberGen.WeightedLengthChoices(gen.Attrs);
}

/// <summary>What a redraw leaves as its row was dealt it.</summary>
/// <param name="Pick">The case, the length group or the length of a list; null when none stays.</param>
/// <param name="Held">What each element was dealt; null when none stays.</param>
internal readonly record struct Stays(int? Pick, IReadOnlyList<HeldElement>? Held)
{
    /// <summary>The same for cells alike in what they keep.</summary>
    internal string Key => $"{Pick};{HeldElements.KeyOf(Held)}";
}

/// <summary>What the rows of a member were dealt; a cell drawn again keeps it.</summary>
/// <param name="PickAt">
/// The case of a mix, the length group of a number or the length of a list.
/// </param>
/// <param name="HeldAt">What the elements were dealt; null when they were dealt nothing.</param>
internal sealed record DealtRows(
    Func<int, int?> PickAt, Func<int, IReadOnlyList<HeldElement>?>? HeldAt)
{
    internal Stays At(int row) => new(PickAt(row), HeldAt?.Invoke(row));

    /// <summary>Is there anything on this row to keep?</summary>
    internal bool Any(int row) => HeldAt is not null || PickAt(row) is not null;
}
