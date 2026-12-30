using System.Collections.Concurrent;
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
/// A <c>&lt;distinct&gt;</c> compares the finished texts of a row. Left to a redraw alone it broke
/// the shares it met: the cell drawn again was a card no deck held. So the decks of a group are dealt
/// together first (<see cref="JointDeal"/>), and what still collides afterwards — a number beside a
/// list, a list under another <c>parent=</c> — is settled a row at a time
/// (<see cref="DistinctRepair"/>), the cell that holds no share giving way to the one that does.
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
    internal sealed record Source(
        string StreamId, string Rows, double[] Weights, Func<int, string?> TextOf, Func<long> Crowd,
        bool Asked);

    /// <summary>
    /// The decks of every <c>&lt;distinct&gt;</c> of this build, those of each group dealt together.
    /// </summary>
    /// <param name="config">The build.</param>
    /// <param name="alone">
    /// The columns that keep a deck of their own: a member of a <c>&lt;uniq&gt;</c> is dealt over the
    /// whole run.
    /// </param>
    /// <param name="listed">The list a generator reads.</param>
    internal static JointDecks JointDecksOf(
        Config config, IReadOnlySet<string> alone, Func<Gen, Listed?> listed)
    {
        var joint = new JointDecks();
        var byName = new Dictionary<string, SequenceSpec>(StringComparer.Ordinal);
        foreach (SequenceSpec spec in config.Sequences)
        {
            byName[spec.Name] = spec;
        }

        foreach (IReadOnlyList<string> group in config.EnvDistinctGroups)
        {
            Deal(
                group
                    .Where(name => byName.ContainsKey(name) && !alone.Contains(name))
                    .SelectMany(name => SourcesOf(byName[name], config.Inject, listed)),
                config.Seed, joint);
        }

        foreach (SequenceSpec spec in config.Sequences.Where(spec => !alone.Contains(spec.Name)))
        {
            foreach (IReadOnlyList<string> group in
                     spec.DistinctGroups ?? Array.Empty<IReadOnlyList<string>>())
            {
                Deal(
                    group.SelectMany(name => SourcesOfField(spec, name, listed)), config.Seed, joint);
            }
        }

        return joint;
    }

    private static void Deal(IEnumerable<Source> sources, string seed, JointDecks joint)
    {
        // A member dealt with another group already keeps that deck.
        List<List<Source>> byRows = sources
            .Where(source => joint.Of(seed, source.StreamId) is null)
            .GroupBy(source => source.Rows, StringComparer.Ordinal)
            .Select(held => held.ToList())
            .Where(held => held.Count > 1)
            .ToList();
        foreach (List<Source> held in byRows)
        {
            List<Deck> dealt = JointDeal.DealTogether(held.ConvertAll(source => new JointDeal.Member(
                Deck.Of(source.Weights, Permute.Key(seed, source.StreamId)), source.TextOf,
                source.Crowd())));
            for (int m = 0; m < held.Count; m++)
            {
                joint.Add(seed, held[m].StreamId, dealt[m]);
            }
        }
    }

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
        string rows = (spec.Parent ?? "").Trim();
        if (spec.Gen is not null)
        {
            return OfGen(spec.Gen, name, rows, listed);
        }

        if (spec.Mix is not null)
        {
            return OfMix(spec.Mix, name + "#switch", rows, inject);
        }

        if (spec.Branches is { Count: 1 } branches)
        {
            string over = branches[0].IfExpr is { } condition
                ? RowsNamed(rows, "if", condition.Trim())
                : rows;
            return OfGen(branches[0].Gen, name + "#if0", over, listed);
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

            sources.AddRange(OfCase(
                SwitchBranches.Body(sw, k), SwitchBranches.StreamId(sw, name, k), over, inject, listed));
        }

        return sources;
    }

    private static string RowsNamed(params string[] by) => string.Join("\u0001", by);

    /// <summary>A case whose whole value is one generator or one mix.</summary>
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

        return Array.Empty<Source>();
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

    private static bool Repeats(Gen gen) => !string.IsNullOrWhiteSpace(gen.Attr("repeat"));

    /// <summary>
    /// The values and weights of a generator dealt from a deck that has shares to keep.
    /// </summary>
    /// <remarks>
    /// A plain list of more than a hundred values has none: it is shuffled, and any of its values is
    /// as good as another.
    /// </remarks>
    private static Listed? SharedList(Gen gen, Func<Gen, Listed?> listed) =>
        listed(gen) is { } list && Deck.ShapeOf(list.Weights).Even is not null ? list : null;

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
    private static Firmness Least(Firmness a, Firmness b) => a > b ? a : b;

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

        if (SharedList(gen, one => MemoryEngine.ListedValues(one, ctx)) is { } list)
        {
            return SeveralTexts(list) ? Firmness.Dealt : Firmness.Fixed;
        }

        bool keepsShare = gen.Attr("sample") == "exact"
            || (gen.Type == "advanced_regex"
                && AdvancedRegexGen.HasWeightedChoice(gen.Attr("value") ?? ""))
            || MemoryEngine.PackNeedsWholeColumn(gen, ctx);
        return keepsShare ? Firmness.Dealt : Firmness.Drawn;
    }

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

    private static Firmness OfBody(Case body, MemoryEngine.Ctx ctx) =>
        body.Parts.Select(part => OfPart(part, ctx)).Aggregate(Firmness.Fixed, Least);

    private static Firmness OfPart(CasePart part, MemoryEngine.Ctx ctx)
    {
        if (part.Gen is not null)
        {
            return FirmnessOf(part.Gen, ctx);
        }

        if (part.Mix is not null)
        {
            return part.Mix.Cases.Select(body => OfBody(body, ctx)).Aggregate(Firmness.Dealt, Least);
        }

        return part.SwitchSpec is not { } sw
            ? Firmness.Fixed
            : Enumerable.Range(0, SwitchBranches.Count(sw))
                .Select(k => OfBody(SwitchBranches.Body(sw, k), ctx))
                .Aggregate(Firmness.Fixed, Least);
    }

    /// <summary>The deck a member's cell was picked by before anything in it was drawn.</summary>
    internal sealed record PickDeck(string StreamId, double[] Weights);

    /// <summary>
    /// The deck that dealt this member its case, or its length group; null for any other shape.
    /// </summary>
    internal static PickDeck? PickDeckOf(SequenceSpec spec) =>
        spec.Mix is { Cases.Count: > 0 } mix
            ? new PickDeck(spec.Name + "#switch", Deck.PercentWeights(mix.Percent, mix.Cases.Count))
            : spec.Gen is not null ? PickDeckOf(spec.Gen, spec.Name)
            : spec.Branches is { Count: > 0 } branches
                ? PickDeckOf(branches[0].Gen, spec.Name + "#if0")
                : null;

    /// <summary>The deck that dealt a number its length group; null for any other generator.</summary>
    internal static PickDeck? PickDeckOf(Gen gen, string streamId) =>
        LengthsOf(gen) is { } lengths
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

        Deck dealt = PerRow.LayoutDeck(ctx, count, pick.Weights, ctx.Config.Seed, pick.StreamId);
        return position => dealt.CategoryAt(position);
    }

    /// <summary>The generator held to the length group its row was dealt.</summary>
    internal static Gen KeepingPick(Gen gen, int? pick) =>
        pick is { } group && LengthsOf(gen) is { } lengths
            ? new Gen(gen.Type, NumberGen.WithLength(gen.Attrs, lengths[group]))
            : gen;

    private static IReadOnlyList<NumberGen.LengthChoice>? LengthsOf(Gen gen) =>
        Repeats(gen) || gen.Type != "number" ? null : NumberGen.WeightedLengthChoices(gen.Attrs);
}
