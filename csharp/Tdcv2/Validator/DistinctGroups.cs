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
/// Members that stand on the same rows are dealt together, and every <c>percent=</c> stays exact as
/// long as an arrangement exists. Two things take it away, and both are in the config before the
/// run. One text asked for on more than 100% of the rows between the members: on some row two of them
/// have to hold it. And members that share a text while one stands on every row and the other on some
/// of them, by <c>parent=</c>, <c>if=</c> or a <c>&lt;switch&gt;</c>: they are dealt apart, and where
/// they meet one is drawn again. The run still keeps the members different, so this is a warning.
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
        var specs = new Dictionary<string, SequenceSpec>(StringComparer.Ordinal);
        foreach (SequenceSpec spec in ConfigBuilder.ColumnsOf(container).Sequences)
        {
            specs[spec.Name] = spec;
        }

        Inside(container, specs);
    }

    private void Inside(
        TDCParser.OpenCloseElementContext wrapper, IReadOnlyDictionary<string, SequenceSpec> specs)
    {
        foreach (TDCParser.OpenCloseElementContext open in OpenChildren(wrapper))
        {
            switch (open.name.Text)
            {
                case "pool":
                    In(open);
                    break;
                case "distinct":
                    Report(open, Members(open, Columns, name => specs.TryGetValue(name, out SequenceSpec? spec)
                        ? DistinctShares.SourcesOf(spec, _inject, Written)
                        : Array.Empty<DistinctShares.Source>()));
                    Inside(open, specs);
                    break;
                case "uniq":
                    Inside(open, specs);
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
                        Report(group, Members(
                            group, Gens, name => DistinctShares.SourcesOfField(spec, name, Written)));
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
    private void Report(TDCParser.OpenCloseElementContext group, IReadOnlyList<Member> members)
    {
        if ((Overfull(members) ?? DealtApart(members)) is { } said)
        {
            _found.Add(new Problem(group, said.Message, said.Hint));
        }
    }

    /// <summary>
    /// The text the members ask for on more rows than there are, the most crowded of them.
    /// </summary>
    private static (string Message, string Hint)? Overfull(IReadOnlyList<Member> members)
    {
        string? worst = null;
        double most = 1;
        foreach (IGrouping<string, DistinctShares.Source> sources in members
                     .SelectMany(member => member.Sources)
                     .GroupBy(source => source.Rows, StringComparer.Ordinal)
                     .Where(held => held.Count() > 1 && held.Any(source => source.Asked)))
        {
            var shares = new TextShares();
            foreach (DistinctShares.Source source in sources)
            {
                shares.Add(source);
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

        if (worst is null)
        {
            return null;
        }

        string percent = ((decimal)Math.Floor((most * 10_000) + 0.5) / 100)
            .ToString("0.##", CultureInfo.InvariantCulture);
        return (
            $"the members of this <distinct> ask for \"{worst}\" on {percent}% of the rows between "
            + "them, so their shares cannot all be kept",
            "Only one member of a row can hold a text, so its shares may add up to 100% at most. "
            + "Lower one of them, or take the text out of one member.");
    }

    /// <summary>A member on every row and one on some of them that can print the same text.</summary>
    private static (string Message, string Hint)? DealtApart(IReadOnlyList<Member> members)
    {
        foreach (Member whole in members)
        {
            foreach (Member part in members)
            {
                if (ReferenceEquals(part, whole) || CommonText(whole, part) is not { } text)
                {
                    continue;
                }

                return (
                    $"\"{whole.Name}\" and \"{part.Name}\" can both print \"{text}\", and "
                    + $"\"{part.Name}\" stands on some of the rows only: where they meet one is drawn "
                    + "again, so a share moves",
                    "Members that stand on the same rows are dealt together and keep their shares. "
                    + "Give the two the same parent= or if=, or lists with no text in common.");
            }
        }

        return null;
    }

    /// <summary>
    /// A text of <paramref name="whole"/>, dealt over every row, that <paramref name="part"/> prints
    /// on some, when either wrote shares.
    /// </summary>
    private static string? CommonText(Member whole, Member part)
    {
        foreach (DistinctShares.Source wide in whole.Sources.Where(source => source.Rows.Length == 0))
        {
            var texts = new TextShares();
            texts.Add(wide);
            foreach (DistinctShares.Source narrow in part.Sources
                         .Where(source => source.Rows.Length > 0 && (wide.Asked || source.Asked)))
            {
                var own = new TextShares();
                own.Add(narrow);
                foreach ((string text, _) in own.InOrder())
                {
                    if (texts.Holds(text))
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

        internal void Add(DistinctShares.Source source)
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

                _shares[text] = _shares.GetValueOrDefault(text) + own[text];
            }
        }

        internal bool Holds(string text) => _shares.ContainsKey(text);

        internal IEnumerable<(string Text, double Share)> InOrder() =>
            _order.Select(text => (text, _shares[text]));
    }
}
