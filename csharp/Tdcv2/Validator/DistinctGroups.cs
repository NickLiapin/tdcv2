using System.Globalization;
using Tdcv2.Distribution;
using Tdcv2.Engine;
using Tdcv2.Model;
using Tdcv2.Parser;

namespace Tdcv2.Validation;

/// <summary>
/// TDC345: a <c>&lt;distinct&gt;</c> whose members cannot all keep the shares they write. The port of
/// the reference's <c>validator/distinct-shares.ts</c>.
/// </summary>
/// <remarks>
/// <para>
/// Members are dealt together, and every <c>percent=</c> stays exact as long as an arrangement
/// exists. Two things take it away, and both are in the config before the run. A text asked for on
/// more rows than there are, on all of them or on those a <c>parent=</c>, an <c>if=</c> or a
/// <c>&lt;case&gt;</c> picks: on some row two members have to hold it, or one is left with nothing to
/// print. And a member on rows that no plain list tells: it is dealt on its own, and where it meets
/// another one is drawn again. The run still keeps the members different, so this is a warning.
/// </para>
/// <para>
/// Only the lists and cases the config writes are read. A file or a pack is left to the run.
/// </para>
/// </remarks>
internal sealed class DistinctGroups
{
    private static readonly HashSet<string> Columns =
        new(StringComparer.Ordinal) { "sequence", "mix", "switch" };

    private static readonly HashSet<string> Gens = new(StringComparer.Ordinal) { "gen" };

    private readonly string? _inject;
    private readonly List<Problem> _found = new();

    private DistinctGroups(string? inject) => _inject = inject;

    /// <summary>One warning, and the <c>&lt;distinct&gt;</c> it is about.</summary>
    internal sealed record Problem(
        TDCParser.OpenCloseElementContext Group, string Message, string Hint);

    /// <summary>One member of a group: the name it is written under, and its decks.</summary>
    private sealed record Member(string Name, IReadOnlyList<DistinctShares.Source> Sources);

    /// <summary>
    /// Every <c>&lt;distinct&gt;</c> of an <c>&lt;env&gt;</c> or a <c>&lt;pool&gt;</c>: around
    /// sequences, and inside each of them.
    /// </summary>
    internal static IReadOnlyList<Problem> Check(
        TDCParser.OpenCloseElementContext container, string? inject)
    {
        var walk = new DistinctGroups(inject);
        walk.In(container);
        return walk._found;
    }

    private void In(TDCParser.OpenCloseElementContext container)
    {
        PoolSpec body = ConfigBuilder.ColumnsOf(container);
        var specs = new Dictionary<string, SequenceSpec>(StringComparer.Ordinal);
        foreach (SequenceSpec spec in body.Sequences)
        {
            specs[spec.Name] = spec;
        }

        Inside(container, specs, PlacesOf(body));
    }

    /// <summary>
    /// Tells where a source stands; <c>Unread</c> when a pack or a file says so, neither when no list
    /// does.
    /// </summary>
    private delegate (DistinctShares.Place? Place, bool Unread) PlaceOf(DistinctShares.Source source);

    private static PlaceOf PlacesOf(PoolSpec body)
    {
        var moved = new HashSet<string>(
            body.DistinctGroups.Concat(body.UniqGroups).SelectMany(group => group),
            StringComparer.Ordinal);
        Func<string, DistinctShares.PlainList?> lists =
            DistinctShares.PlainLists(body.Sequences, moved.Contains, Written);
        Func<string, bool> isColumn = DistinctShares.IsColumnOf(body.Sequences);
        return source =>
        {
            bool unread = false;
            IReadOnlyList<string>? ValuesOf(string column)
            {
                DistinctShares.PlainList? list = lists(column);
                unread |= list is null
                    && DistinctShares.PlainGen(body.Sequences, moved.Contains, column)?.Type
                        is "template" or "file";
                return list?.Values;
            }

            DistinctShares.Place? place = DistinctShares.PlaceOf(
                source, lists, new DistinctShares.Columns(ValuesOf, isColumn));
            return (place, place is null && unread);
        };
    }

    private void Inside(
        TDCParser.OpenCloseElementContext wrapper, IReadOnlyDictionary<string, SequenceSpec> specs,
        PlaceOf placeOf)
    {
        foreach (TDCParser.OpenCloseElementContext open in OpenChildren(wrapper))
        {
            switch (open.name.Text)
            {
                case "pool":
                    In(open);
                    break;
                case "distinct":
                    Report(
                        open,
                        Members(open, Columns, name => specs.TryGetValue(name, out SequenceSpec? spec)
                            ? DistinctShares.SourcesOf(spec, _inject, Written)
                            : Array.Empty<DistinctShares.Source>()),
                        placeOf);
                    Inside(open, specs, placeOf);
                    break;
                case "uniq":
                    Inside(open, specs, placeOf);
                    break;
                case "sequence":
                {
                    if (!specs.TryGetValue(NameOf(open.attr()), out SequenceSpec? spec))
                    {
                        break;
                    }

                    foreach (TDCParser.OpenCloseElementContext group in OpenChildren(open)
                                 .Where(child => child.name.Text == "distinct"))
                    {
                        Report(
                            group,
                            Members(
                                group, Gens, name => DistinctShares.SourcesOfField(spec, name, Written)),
                            placeOf);
                    }

                    break;
                }
            }
        }
    }

    /// <summary>The members written in a group, each with its decks.</summary>
    private static List<Member> Members(
        TDCParser.OpenCloseElementContext group, IReadOnlySet<string> tags,
        Func<string, IReadOnlyList<DistinctShares.Source>> sourcesOf) =>
        Names(group, tags).ConvertAll(name => new Member(name, sourcesOf(name)));

    /// <summary>The values and the weights of a list the config writes.</summary>
    private static Listed? Written(Gen gen)
    {
        if (gen.Type != "text" || gen.Attr("order") == "sequential")
        {
            return null;
        }

        IReadOnlyList<string> values = MemoryEngine.SplitText(gen.Attr("value") ?? "");
        return new Listed(values, Deck.PercentWeights(gen.Attr("percent"), values.Count));
    }

    private static IEnumerable<TDCParser.OpenCloseElementContext> OpenChildren(
        TDCParser.OpenCloseElementContext element) =>
        element.content().element()
            .Select(child => child.openCloseElement())
            .Where(open => open is not null);

    /// <summary>The names of the elements of these tags written in this group.</summary>
    private static List<string> Names(
        TDCParser.OpenCloseElementContext group, IReadOnlySet<string> tags)
    {
        var names = new List<string>();
        foreach (TDCParser.ElementContext child in group.content().element())
        {
            if (child.openCloseElement() is { } open)
            {
                if (tags.Contains(open.name.Text))
                {
                    names.Add(NameOf(open.attr()));
                }
            }
            else if (child.selfClosingElement() is { } closed && tags.Contains(closed.name.Text))
            {
                names.Add(NameOf(closed.attr()));
            }
        }

        names.RemoveAll(name => name.Length == 0);
        return names;
    }

    private static string NameOf(TDCParser.AttrContext[] attrs) =>
        ConfigBuilder.Attributes(attrs).GetValueOrDefault("name") ?? "";

    /// <summary>One warning a group: a text with no room, or else two members dealt apart.</summary>
    private void Report(
        TDCParser.OpenCloseElementContext group, IReadOnlyList<Member> members, PlaceOf placeOf)
    {
        if ((Overfull(members, placeOf) ?? CrowdedOut(members, placeOf) ?? DealtApart(members, placeOf))
            is { } said)
        {
            _found.Add(new Problem(group, said.Message, said.Hint));
        }
    }

    /// <summary>
    /// The text the members ask for on more rows than there are, the most crowded of them.
    /// </summary>
    private static (string Message, string Hint)? Overfull(
        IReadOnlyList<Member> members, PlaceOf placeOf)
    {
        // A source among the ones over the same rows, and the part of those rows it stands on.
        var held = new List<(string Rows, DistinctShares.Source Source, double Part)>();
        foreach (DistinctShares.Source source in members.SelectMany(member => member.Sources))
        {
            held.Add((source.Rows, source, 1));

            // Beside the members on every row it takes the part of the run it stands on.
            if (source.Rows.Length > 0 && placeOf(source).Place is { } place)
            {
                held.Add(("", source, PartOfRun(place)));
            }
        }

        string? worst = null;
        double most = 1;
        foreach (var sources in held
                     .GroupBy(one => one.Rows, StringComparer.Ordinal)
                     .Where(over => over.Count() > 1 && over.Any(one => one.Source.Asked)))
        {
            var shares = new TextShares();
            foreach ((_, DistinctShares.Source source, double part) in sources)
            {
                shares.Add(source, part);
            }

            foreach ((string text, double share) in shares.InOrder())
            {
                // A sum of fractions: a hair over one is one.
                if (share > most + 1e-9)
                {
                    worst = text;
                    most = share;
                }
            }
        }

        return worst is null ? null : NoRoomFor(worst, most, "");
    }

    /// <summary>
    /// Said of a text the members ask for on more than all of the rows; <paramref name="where"/>
    /// names those rows.
    /// </summary>
    private static (string Message, string Hint) NoRoomFor(string text, double share, string where) => (
        $"{where}the members of this <distinct> ask for \"{text}\" on {PercentOf(share)}% of the rows "
        + "between them, so their shares cannot all be kept",
        "Only one member of a row can hold a text, so its shares may add up to 100% at most. "
        + "Lower one of them, or take the text out of one member.");

    /// <summary>A source that stands on the rows of a list, and the part of the run they are.</summary>
    private sealed record Placed(
        DistinctShares.Source Source, DistinctShares.Place Place, double Part);

    /// <summary>
    /// The same on the rows some members stand on: a text asked for on more of them than there are, or
    /// a member on every row whose texts the others hold so often there that it runs out of them.
    /// </summary>
    private static (string Message, string Hint)? CrowdedOut(
        IReadOnlyList<Member> members, PlaceOf placeOf)
    {
        var placed = new List<Placed>();
        foreach (DistinctShares.Source source in members.SelectMany(member => member.Sources))
        {
            if (source.Rows.Length > 0 && placeOf(source).Place is { } place)
            {
                placed.Add(new Placed(source, place, PartOfRun(place)));
            }
        }

        foreach (Placed rows in placed.Where(one => one.Part > 0))
        {
            if (CrowdedOn(rows, placed, members) is { } said)
            {
                return said;
            }
        }

        return null;
    }

    private static (string Message, string Hint)? CrowdedOn(
        Placed rows, IReadOnlyList<Placed> placed, IReadOnlyList<Member> members)
    {
        // The least part of these rows on which the others hold each text.
        var held = new Dictionary<string, double>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (Placed other in placed.Where(other => IsWithin(rows.Place, other.Place)))
        {
            foreach ((string text, double share) in TextShares.Of(other.Source))
            {
                if (!held.ContainsKey(text))
                {
                    order.Add(text);
                }

                held[text] = held.GetValueOrDefault(text)
                    + Math.Max(0, 1 - ((1 - share) * other.Part / rows.Part));
            }
        }

        // In the order of the list, each value once.
        string values = string.Join(" or ", rows.Place.List.Values
            .Where(rows.Place.Values.Contains)
            .Distinct(StringComparer.Ordinal)
            .Select(value => $"\"{value}\""));
        string where = $"where \"{rows.Place.List.StreamId}\" is {values}, ";
        if (order.Find(text => held[text] > 1 + 1e-9) is { } crowded)
        {
            return NoRoomFor(crowded, held[crowded], where);
        }

        foreach (Member member in members
                     .Where(member => member.Sources.Count > 0 && member.Sources[0].Rows.Length == 0))
        {
            double room = 0;
            foreach ((string text, double share) in TextShares.Of(member.Sources[0]))
            {
                double free = Math.Max(0, 1 - held.GetValueOrDefault(text));
                room += Math.Min(free, share / rows.Part);
            }

            if (room <= 1 - 1e-9)
            {
                return (
                    $"{where}the other members of this <distinct> leave \"{member.Name}\" enough texts "
                    + $"for {PercentOf(room)}% of the rows only, so a share moves",
                    "Every row needs a text for each member that no other member holds there. Give "
                    + $"\"{member.Name}\" more texts, or lower the shares of the others on those rows.");
            }
        }

        return null;
    }

    /// <summary>Is every row of one place a row of the other?</summary>
    private static bool IsWithin(DistinctShares.Place one, DistinctShares.Place other) =>
        one.List.StreamId == other.List.StreamId && one.Values.IsSubsetOf(other.Values);

    private static string PercentOf(double share) =>
        ((decimal)Math.Floor((share * 10_000) + 0.5) / 100)
            .ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>The part of the run's rows a place takes.</summary>
    private static double PartOfRun(DistinctShares.Place place)
    {
        Deck.Shape shape = Deck.ShapeOf(place.List.Weights);
        long taken = 0;
        for (int card = 0; card < shape.A.Length; card++)
        {
            taken += place.Values.Contains(place.List.Values[card]) ? shape.A[card] : 0;
        }

        return (double)taken / shape.S;
    }

    /// <summary>
    /// Two members that can print the same text, one of them on rows that no list tells.
    /// </summary>
    private static (string Message, string Hint)? DealtApart(
        IReadOnlyList<Member> members, PlaceOf placeOf)
    {
        foreach (Member whole in members)
        {
            foreach (Member part in members)
            {
                if (ReferenceEquals(part, whole) || CommonText(whole, part, placeOf) is not { } text)
                {
                    continue;
                }

                return (
                    $"\"{whole.Name}\" and \"{part.Name}\" can both print \"{text}\", and "
                    + $"\"{part.Name}\" stands on rows that only the run can tell: where they meet one "
                    + "is drawn again, so a share moves",
                    "Members are dealt together when they stand on the same rows, or when a plain list "
                    + "of values says which rows those are. Give the two the same parent= or if=, or "
                    + "lists with no text in common.");
            }
        }

        return null;
    }

    /// <summary>
    /// A text both members print, <paramref name="part"/> on some of the rows, when either wrote
    /// shares.
    /// </summary>
    private static string? CommonText(Member whole, Member part, PlaceOf placeOf)
    {
        foreach (DistinctShares.Source wide in whole.Sources)
        {
            var texts = new HashSet<string>(
                TextShares.Of(wide).Select(own => own.Text), StringComparer.Ordinal);
            foreach (DistinctShares.Source narrow in part.Sources)
            {
                if (narrow.Rows.Length == 0 || !(wide.Asked || narrow.Asked)
                    || wide.Rows == narrow.Rows || placeOf(narrow) is not (null, false))
                {
                    continue;
                }

                foreach ((string text, _) in TextShares.Of(narrow))
                {
                    if (texts.Contains(text))
                    {
                        return text;
                    }
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The part of its rows on which a deck prints each text, added up over the decks, in the order
    /// the texts came.
    /// </summary>
    private sealed class TextShares
    {
        private readonly Dictionary<string, double> _shares = new(StringComparer.Ordinal);
        private readonly List<string> _order = new();

        /// <summary>The shares of one deck.</summary>
        internal static IEnumerable<(string Text, double Share)> Of(DistinctShares.Source source)
        {
            var shares = new TextShares();
            shares.Add(source, 1);
            return shares.InOrder();
        }

        /// <summary>
        /// Add a deck that stands on a <paramref name="part"/> of the rows.
        /// </summary>
        internal void Add(DistinctShares.Source source, double part)
        {
            // Each source first on its own: the sum is then taken in the order every port takes it.
            var own = new Dictionary<string, double>(StringComparer.Ordinal);
            var order = new List<string>();
            Deck.Shape shape = Deck.ShapeOf(source.Weights);
            for (int card = 0; card < shape.A.Length; card++)
            {
                if (shape.A[card] > 0 && source.TextOf(card) is { } text)
                {
                    if (!own.ContainsKey(text))
                    {
                        order.Add(text);
                    }

                    own[text] = own.GetValueOrDefault(text) + ((double)shape.A[card] / shape.S);
                }
            }

            foreach (string text in order)
            {
                if (!_shares.ContainsKey(text))
                {
                    _order.Add(text);
                }

                _shares[text] = _shares.GetValueOrDefault(text) + (own[text] * part);
            }
        }

        internal IEnumerable<(string Text, double Share)> InOrder() =>
            _order.Select(text => (text, _shares[text]));
    }
}
