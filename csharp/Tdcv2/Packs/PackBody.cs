using Tdcv2.Format;
using Tdcv2.Generators;
using Tdcv2.Model;
using Tdcv2.Parser;

namespace Tdcv2.Packs;

/// <summary>
/// The body of a pack that ships a rule rather than a list, read and checked.
/// </summary>
/// <remarks>
/// <para>
/// Two shapes: one <c>&lt;gen&gt;</c> standing alone, or local sequences and a <c>&lt;data&gt;</c>
/// text that joins them, with an optional <c>&lt;valid&gt;</c>. It is written in the language of a
/// config and read by the same parser, so a pack author needs no second dialect.
/// </para>
/// <para>
/// Everything a body may not say is refused here, before a run, so <c>check</c> and the run agree.
/// Whether the packs it draws from exist, and whether one of them leads back to this one, is a
/// question about other files: see <see cref="PackReach"/>.
/// </para>
/// </remarks>
/// <param name="Single">The lone <c>&lt;gen&gt;</c>, or <c>null</c> for a composed body.</param>
/// <param name="Inject">
/// The marker of the pack's own texts, from the <c>inject:</c> of its header. Never the config's: a
/// pack is written without knowing who will draw from it.
/// </param>
/// <param name="Draws">Every address the body draws from, each once.</param>
/// <param name="DeclaresShare">
/// The body declares a share: a <c>percent=</c>, or a weighted choice in an advanced_regex. A share
/// is laid out over a whole column; asked for one row, every row takes the largest.
/// </param>
/// <param name="WeightedChoice">That share is a choice in an advanced_regex, which engine 1 alone keeps.</param>
public sealed record PackBody(
    Gen? Single,
    IReadOnlyList<SequenceSpec> Sequences,
    string Output,
    string Inject,
    TDCParser.OpenCloseElementContext? Validate,
    IReadOnlyList<PackBody.Draw> Draws,
    bool DeclaresShare,
    bool WeightedChoice)
{
    /// <summary>One <c>&lt;gen type="template"&gt;</c> of a body: the address as written, and its own <c>local=</c>.</summary>
    public sealed record Draw(string Address, string? Local);

    /// <summary>What a pack is printed with when its header names no marker.</summary>
    internal const string DefaultInject = "${{%}}";

    /// <summary>
    /// What the ENGINE reads off the calling <c>&lt;gen type="template"&gt;</c>, or refuses on every
    /// <c>&lt;gen&gt;</c>. Anything else on it is a parameter of the pack.
    /// </summary>
    /// <remarks>
    /// One list for the three who ask: the run, which takes the rest for parameters; the validator,
    /// which calls the rest a mistake unless the pack declares it; and the check below, that a pack
    /// declares no parameter nobody could set. There used to be three, and they disagreed.
    /// </remarks>
    internal static readonly IReadOnlySet<string> EngineAttributes =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "type", "value", "local", "name", "if", "comment", "anomaly", "anomaly_factor",
            "anomaly_flag", "missing", "missing_as", "missing_when", "mask", "case", "order", "cycle",
            // Several values in one row, and what is done with the list.
            "repeat", "separator", "distinct", "lengths", "accumulate",
            // Refused on every <gen>, with a note saying what was meant instead.
            "parent", "count", "flag", "phase",
        };

    /// <summary>Generator types a pack may use as its whole body.</summary>
    /// <remarks>
    /// A pack is a value, so its body may only be something that PRODUCES one on its own. What is
    /// missing from this list is what makes it worth having: <c>file</c> would read a path relative
    /// to nothing in particular, <c>http</c> would put a network call behind an address that looks
    /// like a word list, and <c>template</c> alone would be another name for the pack it draws from.
    /// </remarks>
    private static readonly string[] PrimitiveTypes =
    {
        "text", "number", "regex", "advanced_regex", "symbol", "date"
    };

    /// <summary>Generators that number the rows of a column, which no pack body may use.</summary>
    /// <remarks>
    /// A pack knows no row: it is asked for one value at a time. A counter printed its first number
    /// on every row, except beside a <c>percent=</c>, where it counted.
    /// </remarks>
    private static readonly string[] Counters = { "increment", "decrement" };

    /// <summary>
    /// Whole-COLUMN declarations, which a pack body cannot honour.
    /// </summary>
    /// <remarks>
    /// A pack describes how to build ONE value and is asked for one per row. These two say
    /// something about the column as a whole — which values may repeat across rows, and in what
    /// order they come out — and answering that needs the row count and every other row, neither of
    /// which a pack has. Worse, one pack can be drawn from by several sequences in one config, so
    /// there is no single column for the pack to be speaking about.
    /// <para>
    /// <c>&lt;distinct&gt;</c> is deliberately NOT here. It reads like a sibling of <c>uniq=</c> and
    /// is not one: it constrains fields against each other WITHIN one row, which is exactly what a
    /// pack can answer on its own — and five shipped full-name packs rely on it to keep a person's
    /// two surnames from coming out the same.
    /// </para>
    /// </remarks>
    private static readonly string[] WholeColumnAttrs = { "uniq", "order" };

    /// <summary>
    /// Constructs that belong somewhere other than directly inside a <c>&lt;sequence&gt;</c>.
    /// </summary>
    /// <remarks>
    /// The same five the validator refuses in a config with TDC013, and refused here for the same
    /// reason. A <c>&lt;mix&gt;</c> written inside a pack's <c>&lt;sequence&gt;</c> produced no value
    /// and no complaint: the interpolation reached the output as it is written, which is the one
    /// outcome worse than an error, because the run looks like it worked.
    /// </remarks>
    private static readonly string[] MisplacedInSequence = { "mix", "switch", "case", "default", "map" };

    private static readonly string[] Builtins = { "_count", "_first", "_last", "_total" };

    /// <summary>
    /// The names that say which row it is. <c>_total</c> is not one of them: it is the same on every
    /// row.
    /// </summary>
    /// <remarks>
    /// A pack is asked for one value at a time, so these spoke of that one value: <c>_count</c> was 1
    /// on every row, and beside a <c>percent=</c>, where the body is laid out over the column, the
    /// row's number.
    /// </remarks>
    private static readonly string[] RowPlaces = { "_count", "_first", "_last" };

    /// <summary>The body, or the sentence saying why it cannot be used; exactly one of the two.</summary>
    internal static (PackBody? Body, string? Error) Read(string text, string? inject)
    {
        // Wrapped in a document before parsing, so a pack is written in the language of a config
        // and read by the same grammar.
        TdcParserFacade.Result parsed =
            TdcParserFacade.Parse("<tdc><env count=\"1\">" + text + "</env></tdc>");
        if (!parsed.Ok)
        {
            return (null, parsed.Problems[0].Message);
        }

        TDCParser.OpenCloseElementContext? tdc = ConfigBuilder.FindElement(parsed.Tree, "tdc");
        TDCParser.OpenCloseElementContext? env =
            tdc is null ? null : ConfigBuilder.FindElement(tdc.content(), "env");
        if (env is null)
        {
            return (null, "generator body did not parse");
        }

        IReadOnlyList<SequenceSpec> sequences = ConfigBuilder.BodySequences(env);
        string? output = OutputOf(env);
        if (sequences.Count == 0 && output is null)
        {
            return ReadSingle(env);
        }

        string marker = inject ?? DefaultInject;
        string? fault = output is null
            ? "a composed generator needs a <data>…</data> output template"
            : Interpolate.InjectFault(marker)
                ?? UnreadTag(env, ComposedParts)
                ?? FaultOfSequences(env)
                ?? sequences.SelectMany(BodyWalk.GensOf).Select(WholeColumnOf).FirstOrDefault(Said)
                ?? UnreachableParameter(env)
                ?? DisallowedType(sequences)
                ?? RowPlace(env, sequences, output, marker)
                ?? UndeclaredName(sequences, output, marker);
        if (fault is not null)
        {
            return (null, fault);
        }

        List<Gen> gens = sequences.SelectMany(BodyWalk.GensOf).ToList();
        bool weighted = gens.Any(HasWeightedChoice);
        return (new PackBody(
            null,
            sequences,
            output!,
            marker,
            ConfigBuilder.FindElement(env.content(), "valid"),
            gens.Where(gen => gen.Type == "template" && !string.IsNullOrEmpty(gen.Attr("value")))
                .Select(gen => new Draw(gen.Attr("value")!, gen.Attr("local"))).Distinct().ToList(),
            weighted || sequences.Any(DeclaresAShare),
            weighted), null);
    }

    private static (PackBody? Body, string? Error) ReadSingle(TDCParser.OpenCloseElementContext env)
    {
        TDCParser.AttrContext[]? written = env.content().element()
            .Select(ConfigBuilder.GenAttrsOf).FirstOrDefault(attrs => attrs is not null);
        if (written is null)
        {
            return (null, "generator body must contain a <gen> or <sequence>…</sequence> + <data>");
        }

        if (UnreadTag(env, SingleParts) is { } unread)
        {
            return (null, unread);
        }

        IReadOnlyDictionary<string, string> attrs = ConfigBuilder.Attributes(written);
        var gen = new Gen(attrs.GetValueOrDefault("type", ""), attrs);
        if (gen.Type.Length == 0)
        {
            return (null, "<gen> in a generator body is missing a \"type\" attribute");
        }

        if (Counters.Contains(gen.Type))
        {
            return (null, CounterRefusal(gen.Type));
        }

        if (!PrimitiveTypes.Contains(gen.Type))
        {
            return (null,
                $"generator type \"{gen.Type}\" is not supported as a single-<gen> body "
                + $"(supported: {string.Join(", ", PrimitiveTypes)}); "
                + "to reference data, use <sequence>…</sequence> + <data>");
        }

        if (WholeColumnOf(gen) is { } wholeColumn)
        {
            return (null, wholeColumn);
        }

        bool weighted = HasWeightedChoice(gen);
        return (new PackBody(
            gen, Array.Empty<SequenceSpec>(), "", DefaultInject, null, Array.Empty<Draw>(),
            weighted || SharesItsValues(gen), weighted), null);
    }

    /// <summary>Does this sequence of a body declare a share itself, wherever in it the share is written?</summary>
    internal static bool DeclaresAShare(SequenceSpec spec) =>
        BodyWalk.GensOf(spec).Any(gen => HasWeightedChoice(gen) || SharesItsValues(gen))
        || BodyWalk.MixesOf(spec).Any(mix => Declared(mix.Percent));

    /// <summary>The attributes of a generator that are a share of its values.</summary>
    private static readonly string[] Shares = { "percent", "missing", "anomaly" };

    private static bool SharesItsValues(Gen gen) => Shares.Any(name => Declared(gen.Attr(name)));

    private static bool Declared(string? share) => !Whitespace.IsBlank(share);

    private static bool HasWeightedChoice(Gen gen) =>
        gen.Type == "advanced_regex" && AdvancedRegexGen.HasWeightedChoice(gen.Attr("value") ?? "");

    private static bool Said(string? sentence) => sentence is not null;

    private static string? OutputOf(TDCParser.OpenCloseElementContext env)
    {
        foreach (TDCParser.ElementContext child in env.content().element())
        {
            if (child.dataElement() is { } data)
            {
                return data is TDCParser.DataWithBodyContext body
                    ? PairedData.Restore(body.dataContent().GetText())
                    : "";
            }
        }

        return null;
    }

    private static IEnumerable<TDCParser.OpenCloseElementContext> SequencesOf(
        TDCParser.OpenCloseElementContext env) =>
        env.content().element().Select(child => child.openCloseElement())
            .Where(open => open is not null && open.name.Text == "sequence");

    /// <summary>Why a <c>&lt;sequence&gt;</c> tag of the body is refused, or <c>null</c>.</summary>
    private static string? FaultOfSequences(TDCParser.OpenCloseElementContext env) =>
        SequencesOf(env).Select(Misplaced).FirstOrDefault(Said)
        ?? SequencesOf(env).Select(sequence =>
        {
            IReadOnlyDictionary<string, string> attrs = ConfigBuilder.Attributes(sequence.attr());
            return WholeColumn(attrs, attrs.TryGetValue("name", out string? name)
                ? $"<sequence name=\"{name}\">"
                : "<sequence>");
        }).FirstOrDefault(Said);

    /// <summary>The tags a body is made of, and whether each may stand in it more than once.</summary>
    private static readonly IReadOnlyDictionary<string, bool> SingleParts =
        new Dictionary<string, bool> { ["gen"] = false };

    private static readonly IReadOnlyDictionary<string, bool> ComposedParts =
        new Dictionary<string, bool>
        {
            ["sequence"] = true, ["mix"] = true, ["switch"] = true, ["data"] = false, ["valid"] = false,
        };

    private static string? TagName(TDCParser.ElementContext child) =>
        child.mapElement() is not null ? "map"
        : child.dataElement() is not null ? "data"
        : child.openCloseElement()?.name.Text ?? child.selfClosingElement()?.name.Text;

    /// <summary>
    /// A tag at the top of the body that nothing reads: a second <c>&lt;data&gt;</c>, a
    /// <c>&lt;block&gt;</c>, a misspelt one.
    /// </summary>
    /// <remarks>
    /// Such a tag was dropped without a word, and so was the first of two sequences with one name: a
    /// pack is read by people who did not write it, and what it leaves out they cannot see.
    /// </remarks>
    private static string? UnreadTag(
        TDCParser.OpenCloseElementContext env, IReadOnlyDictionary<string, bool> parts)
    {
        var seen = new HashSet<string>();
        var declared = new HashSet<string>();
        foreach (TDCParser.ElementContext child in env.content().element())
        {
            if (TagName(child) is not { } tag)
            {
                continue;
            }

            if (!parts.TryGetValue(tag, out bool many))
            {
                return $"generator body has <{tag}> at its top level, where nothing reads it. A body "
                    + "is one <gen>, or <sequence>, <mix> and <switch> tags with one <data> and at "
                    + "most one <valid>.";
            }

            if (!many)
            {
                if (!seen.Add(tag))
                {
                    return $"generator body has a second <{tag}>, and only the first is read. "
                        + "Write one.";
                }

                continue;
            }

            string? name = ConfigBuilder.Attributes(
                    child.openCloseElement()?.attr() ?? child.selfClosingElement().attr())
                .GetValueOrDefault("name");
            if (!string.IsNullOrEmpty(name) && !declared.Add(name))
            {
                return $"generator body declares \"{name}\" twice, and only the last is read. "
                    + "Rename one.";
            }
        }

        return null;
    }

    private static string? Misplaced(TDCParser.OpenCloseElementContext sequence)
    {
        foreach (TDCParser.ElementContext child in sequence.content().element())
        {
            string? name = TagName(child);
            if (name is not null && MisplacedInSequence.Contains(name))
            {
                return $"generator has <{name}> directly inside <sequence>, which is not allowed. "
                    + "A <mix> or <switch> is a named construct of its own — declare it beside the "
                    + "sequences in the pack body and reach it as ${{Name}}.";
            }
        }

        return null;
    }

    private static string? WholeColumn(IReadOnlyDictionary<string, string> attrs, string where)
    {
        string? attr = WholeColumnAttrs.FirstOrDefault(
            name => !Whitespace.IsBlank(attrs.GetValueOrDefault(name)));
        return attr is null
            ? null
            : $"generator declares {attr}= on {where}, which a pack cannot honour: a pack builds "
                + $"ONE value and is asked for one per row, while {attr}= is a property of the whole "
                + "column. Declare it on the sequence in the config that draws from this pack instead.";
    }

    /// <summary>The same two written on a <c>&lt;gen&gt;</c>, where they were accepted and did nothing.</summary>
    private static string? WholeColumnOf(Gen gen) =>
        WholeColumn(gen.Attrs, gen.Attr("name") is { } name ? $"<gen name=\"{name}\">" : "<gen>");

    /// <summary>
    /// A pack sequence whose name the engine takes for itself, so no caller can set it.
    /// </summary>
    /// <remarks>
    /// Measured before this was added: 34 shipped packs were in that state, including
    /// <c>common.internet.email</c>, whose documented <c>local=</c> chose a LOCALE instead of
    /// the address's local part.
    /// </remarks>
    private static string? UnreachableParameter(TDCParser.OpenCloseElementContext env)
    {
        string? name = SequencesOf(env)
            .Select(sequence => ConfigBuilder.Attributes(sequence.attr()).GetValueOrDefault("name"))
            .FirstOrDefault(n => n is not null && EngineAttributes.Contains(n));
        return name is null
            ? null
            : $"generator declares <sequence name=\"{name}\">, and \"{name}\" is read by the engine "
                + "off the calling <gen> before this pack runs, so no caller can ever set it. Rename "
                + "the sequence: a pack's parameters are its sequence names, and this one is taken.";
    }

    private static string? DisallowedType(IReadOnlyList<SequenceSpec> sequences)
    {
        string? type = sequences.SelectMany(BodyWalk.GensOf).Select(gen => gen.Type)
            .FirstOrDefault(t => t != "template" && !PrimitiveTypes.Contains(t));
        if (type is null)
        {
            return null;
        }

        return Counters.Contains(type)
            ? CounterRefusal(type)
            : $"generator uses <gen type=\"{type}\"> which is not allowed inside a pack generator";
    }

    private static string CounterRefusal(string type) =>
        $"generator uses <gen type=\"{type}\">, which a pack cannot honour: a pack builds ONE value "
        + "and is asked for one per row, while a counter numbers the rows of a column. Declare it "
        + "on a sequence in the config that draws from this pack instead.";

    private static string? RowPlace(
        TDCParser.OpenCloseElementContext env, IReadOnlyList<SequenceSpec> sequences, string output,
        string inject)
    {
        TDCParser.OpenCloseElementContext? guard = ConfigBuilder.FindElement(env.content(), "valid");
        List<string> texts = sequences.SelectMany(BodyWalk.ColumnTextsOf)
            .Concat(guard is null ? Enumerable.Empty<string>() : BodyWalk.FieldNamesIn(guard))
            .Concat(sequences.SelectMany(BodyWalk.CaseTextsOf).Append(output)
                .SelectMany(text => Interpolate.NamesIn(text, inject)))
            .ToList();
        string? read = RowPlaces.FirstOrDefault(
            name => texts.Any(text => BodyWalk.Mentions(text, name)));
        return read is null
            ? null
            : $"generator reads {read}, which a pack cannot honour: a pack builds ONE value and is "
                + $"asked for one per row, while {read} says which row of the run it is. Read it in "
                + "the config that draws from this pack instead.";
    }

    /// <summary>
    /// A reference that names no sequence of the pack.
    /// </summary>
    /// <remarks>
    /// It was printed as it is written, on every row, with exit 0. A config's own <c>&lt;data&gt;</c>
    /// has been refused for it for long (TDC193); a pack is read by people who did not write it, so
    /// it is worse there. A caller cannot supply the name either: a parameter replaces a sequence
    /// the pack declares.
    /// </remarks>
    private static string? UndeclaredName(
        IReadOnlyList<SequenceSpec> sequences, string output, string inject)
    {
        BodyWalk.Names names = BodyWalk.NamesOf(sequences);
        IEnumerable<string> texts = sequences.SelectMany(BodyWalk.CaseTextsOf).Append(output);
        string? name = texts.SelectMany(text => Interpolate.NamesIn(text, inject))
            .FirstOrDefault(n => n.Length > 0 && !names.Known.Contains(n) && !Builtins.Contains(n));
        if (name is null)
        {
            return null;
        }

        int hole = inject.LastIndexOf('%', inject.Length - 2);
        string shown = inject[..hole] + name + inject[(hole + 1)..];
        return names.Valueless.TryGetValue(name, out IReadOnlyList<string>? fields)
            ? $"<data> prints {shown}, and \"{name}\" has fields but no value of its own — it would "
                + "be printed literally. Its fields: "
                + string.Join(", ", fields.Select(field => name + "." + field)) + "."
            : $"<data> prints {shown}, and the pack declares no sequence \"{name}\" — it would be "
                + "printed literally. Declare it in the pack, or give the header another inject: if "
                + "the text itself is wanted.";
    }
}
