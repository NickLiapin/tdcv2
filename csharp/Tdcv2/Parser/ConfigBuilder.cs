using Antlr4.Runtime.Tree;
using Tdcv2.Model;

namespace Tdcv2.Parser;

/// <summary>Turns a parse tree into the <see cref="Config"/> the engine reads.</summary>
public static class ConfigBuilder
{
    private const int DefaultCount = 10;
    private const string DefaultLocale = "en";
    private const string DefaultInject = "${{%}}";

    /// <summary>The cap on what one regex generator may expand to, when nothing says otherwise.</summary>
    public const int DefaultRegexMaxLength = 32;

    /// <summary>The whole config, as the engines need it.</summary>
    /// <param name="defaultLocale">
    /// Fills in for a config that declares no <c>&lt;env local="…"&gt;</c> — it comes from the
    /// project's <c>tdcv2.config.json</c>, and it is a DEFAULT, never an override. Letting it beat
    /// what the config declares would make a config that says <c>local="ru"</c> produce English
    /// wherever a config file existed, which <c>init</c> always writes.
    /// </param>
    public static Config Build(
        TDCParser.DocumentContext document, string? defaultLocale = null)
    {
        TDCParser.OpenCloseElementContext? tdc = FindElement(document, "tdc")
            ?? throw new ArgumentException("document has no <tdc> root element");

        TDCParser.OpenCloseElementContext? env = FindElement(tdc.content(), "env");
        IReadOnlyDictionary<string, string> envAttrs =
            env is null ? new Dictionary<string, string>() : Attributes(env.attr());

        // regex_max_length sits on <tdc>, not <env>: it is a safety limit for the whole document
        // rather than a property of one run's data.
        int regexMaxLength = ParseMaxLength(Attributes(tdc.attr()).GetValueOrDefault("regex_max_length"));

        int count = DefaultCount;
        if (envAttrs.TryGetValue("count", out string? rawCount))
        {
            count = int.Parse(rawCount.Trim(), System.Globalization.CultureInfo.InvariantCulture);
        }

        var sequences = new List<SequenceSpec>();
        IReadOnlyList<Line> before = Array.Empty<Line>();
        IReadOnlyList<Line> after = Array.Empty<Line>();
        IReadOnlyList<Line> beforeBlock = Array.Empty<Line>();
        IReadOnlyList<Line> afterBlock = Array.Empty<Line>();
        IReadOnlyList<Line> delimiterBlock = Array.Empty<Line>();
        IReadOnlyList<Line> beforeLine = Array.Empty<Line>();
        IReadOnlyList<Line> afterLine = Array.Empty<Line>();
        IReadOnlyList<Line> delimiterLine = Array.Empty<Line>();

        var envUniq = new List<IReadOnlyList<string>>();
        var envDistinct = new List<IReadOnlyList<string>>();
        var pools = new List<PoolSpec>();
        var asserts = new List<AssertSpec>();

        if (env is not null)
        {
            foreach (TDCParser.ElementContext child in env.content().element())
            {
                // `<assert/>` is the one env child written self-closing, so it is read here
                // rather than lost by the open/close walk below.
                TDCParser.SelfClosingElementContext self = child.selfClosingElement();
                if (self is not null)
                {
                    if (self.name.Text == "assert")
                    {
                        IReadOnlyDictionary<string, string> a = Attributes(self.attr());
                        asserts.Add(new AssertSpec(
                            a.GetValueOrDefault("that") ?? "",
                            a.GetValueOrDefault("says") ?? "",
                            a.GetValueOrDefault("each") ?? ""));
                    }

                    continue;
                }

                TDCParser.OpenCloseElementContext open = child.openCloseElement();
                if (open is null)
                {
                    continue;
                }

                switch (open.name.Text)
                {
                    case "sequence":
                        sequences.Add(Sequence(open));
                        break;

                    case "pool":
                    {
                        // A pool that lives per row is not a table of the run: it stands among
                        // the sequences, where it is built again for each row after the columns
                        // above it. A nameless one is the validator's to report.
                        IReadOnlyDictionary<string, string> poolAttrs = Attributes(open.attr());
                        if (RowPoolCount.DeclaresLifetime(poolAttrs))
                        {
                            PoolSpec read = Pool(open);
                            string rowPoolName = read.Name.Trim();
                            if (rowPoolName.Length > 0)
                            {
                                var body = new PoolSpec(
                                    rowPoolName, 0, read.Sequences, read.UniqGroups, read.DistinctGroups);
                                sequences.Add(new SequenceSpec(
                                    rowPoolName, null, null,
                                    RowPool: new RowPoolSpec(
                                        body,
                                        RowPoolCount.Parse(poolAttrs.GetValueOrDefault("count")),
                                        GroupLifetime.Of(poolAttrs))));
                            }

                            break;
                        }

                        pools.Add(Pool(open));
                        break;
                    }

                    // <uniq> and <distinct> around whole sequences, rather than around the fields
                    // of one. The wrapper says what must hold between them; its children are
                    // ordinary sequences.
                    case "uniq":
                    {
                        IReadOnlyList<string> group = WrappedSequences(open, sequences);
                        if (group.Count >= 2)
                        {
                            envUniq.Add(group);
                        }

                        break;
                    }

                    case "distinct":
                    {
                        IReadOnlyList<string> group = WrappedSequences(open, sequences);
                        if (group.Count >= 2)
                        {
                            envDistinct.Add(group);
                        }

                        break;
                    }

                    case "mix":
                        sequences.Add(MixSequence(open));
                        break;
                    case "switch":
                        sequences.Add(SwitchSequence(open));
                        break;
                    case "before":
                        before = Lines(open.content());
                        break;
                    case "after":
                        after = Lines(open.content());
                        break;
                    case "before_block":
                        beforeBlock = Lines(open.content());
                        break;
                    case "after_block":
                        afterBlock = Lines(open.content());
                        break;
                    case "delimiter_block":
                        delimiterBlock = Lines(open.content());
                        break;
                    case "before_line":
                        beforeLine = Lines(open.content());
                        break;
                    case "after_line":
                        afterLine = Lines(open.content());
                        break;
                    case "delimiter_line":
                        delimiterLine = Lines(open.content());
                        break;
                    default:
                        // Anything else in <env> is not modelled yet. Silence here is a known gap,
                        // not a decision that it is unimportant — the fixtures that use it will
                        // surface it.
                        break;
                }
            }
        }

        TDCParser.OpenCloseElementContext? block = FindElement(tdc.content(), "block")
            ?? throw new ArgumentException("<tdc> has no <block> child — nothing to render");

        return new Config(
            count,
            envAttrs.GetValueOrDefault("seed") ?? "",
            envAttrs.GetValueOrDefault("local")
                ?? (string.IsNullOrWhiteSpace(defaultLocale) ? DefaultLocale : defaultLocale),
            envAttrs.GetValueOrDefault("inject") ?? DefaultInject,
            regexMaxLength,
            sequences,
            Lines(block.content()),
            new Fixtures(
                before, after, beforeBlock, afterBlock, delimiterBlock, beforeLine, afterLine,
                delimiterLine),
            envAttrs.GetValueOrDefault("mode"),
            envAttrs.GetValueOrDefault("engine"),
            envUniq,
            envDistinct,
            pools,
            asserts);
    }

    /// <summary>
    /// A <c>&lt;pool&gt;</c>, read with the very same walk its enclosing <c>&lt;env&gt;</c> gets.
    ///
    /// That is the whole design in one method: nothing here knows what a member is, because a
    /// member of a pool is a member of an <c>&lt;env&gt;</c>. Lenient about a missing name or an
    /// unreadable count — the validator is what says so, and declaring the failure twice lets
    /// the two drift apart.
    /// </summary>
    private static PoolSpec Pool(TDCParser.OpenCloseElementContext node)
    {
        IReadOnlyDictionary<string, string> attrs = Attributes(node.attr());
        int count = int.TryParse(
            (attrs.GetValueOrDefault("count") ?? "").Trim(),
            out int parsed)
            ? parsed
            : 0;

        var sequences = new List<SequenceSpec>();
        var uniq = new List<IReadOnlyList<string>>();
        var distinct = new List<IReadOnlyList<string>>();
        foreach (TDCParser.ElementContext child in node.content().element())
        {
            TDCParser.OpenCloseElementContext inner = child.openCloseElement();
            if (inner is null)
            {
                continue;
            }

            switch (inner.name.Text)
            {
                case "sequence":
                    sequences.Add(Sequence(inner));
                    break;
                case "mix":
                    sequences.Add(MixSequence(inner));
                    break;
                case "switch":
                    sequences.Add(SwitchSequence(inner));
                    break;
                case "uniq":
                {
                    IReadOnlyList<string> group = WrappedSequences(inner, sequences);
                    if (group.Count >= 2)
                    {
                        uniq.Add(group);
                    }

                    break;
                }

                case "distinct":
                {
                    IReadOnlyList<string> group = WrappedSequences(inner, sequences);
                    if (group.Count >= 2)
                    {
                        distinct.Add(group);
                    }

                    break;
                }
            }
        }

        return new PoolSpec(
            attrs.GetValueOrDefault("name") ?? "",
            count,
            sequences,
            uniq,
            distinct);
    }

    /// <summary>A positive <c>regex_max_length</c>, or the default when the attribute is absent.</summary>
    public static int ParseMaxLength(string? raw)
    {
        if (raw is null)
        {
            return DefaultRegexMaxLength;
        }

        if (!int.TryParse(raw.Trim(), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out int value) || value <= 0)
        {
            throw new ArgumentException($"regex_max_length must be a positive integer, got \"{raw}\"");
        }

        return value;
    }

    /// <summary>
    /// The sequences inside an env-level <c>&lt;uniq&gt;</c> or <c>&lt;distinct&gt;</c>, declared
    /// as they go.
    /// </summary>
    /// <remarks>
    /// Wrapping changes what must hold between them, not what they are, so each is built exactly
    /// as it would have been on its own and the wrapper keeps only the names.
    /// </remarks>
    private static IReadOnlyList<string> WrappedSequences(
        TDCParser.OpenCloseElementContext wrapper, List<SequenceSpec> sequences)
    {
        var names = new List<string>();
        foreach (TDCParser.ElementContext inner in wrapper.content().element())
        {
            TDCParser.OpenCloseElementContext open = inner.openCloseElement();
            if (open is null)
            {
                continue;
            }

            // A <mix> is a member like any other: a group rearranges whole columns between
            // rows, and a mix keeps its value multiset whatever the order, so its percentages
            // survive the move. A <switch> joins too, but the group may only move its value
            // between rows that share a subject.
            SequenceSpec spec;
            if (open.name.Text == "sequence")
            {
                spec = Sequence(open);
            }
            else if (open.name.Text == "mix")
            {
                spec = MixSequence(open);
            }
            else if (open.name.Text == "switch")
            {
                spec = SwitchSequence(open);
            }
            else
            {
                continue;
            }

            sequences.Add(spec);
            if (!string.IsNullOrEmpty(spec.Name))
            {
                names.Add(spec.Name);
            }
        }

        return names;
    }

    /// <summary>A standalone <c>&lt;mix name="…"&gt;</c> in <c>&lt;env&gt;</c> is a sequence.</summary>
    /// <summary>One <c>&lt;gen&gt;</c> as a body item: a field when named, a drawn part otherwise.</summary>
    private static Item ItemOf(IReadOnlyDictionary<string, string> attrs, ref int unnamed)
    {
        var gen = new Gen(attrs.GetValueOrDefault("type") ?? "", attrs);
        string? fieldName = attrs.GetValueOrDefault("name");
        if (!string.IsNullOrEmpty(fieldName))
        {
            return new Item(Field: new Field(fieldName, gen));
        }

        unnamed++;
        return new Item(Gen: gen);
    }

    private static SequenceSpec MixSequence(TDCParser.OpenCloseElementContext element)
    {
        IReadOnlyDictionary<string, string> attrs = Attributes(element.attr());
        return new SequenceSpec(
            attrs.GetValueOrDefault("name") ?? "",
            attrs.GetValueOrDefault("parent"),
            null,
            Mix: MixOf(element));
    }

    private static Mix MixOf(TDCParser.OpenCloseElementContext element)
    {
        IReadOnlyDictionary<string, string> attrs = Attributes(element.attr());
        var cases = new List<Case>();
        foreach (TDCParser.ElementContext child in element.content().element())
        {
            TDCParser.OpenCloseElementContext open = child.openCloseElement();
            if (open is not null && open.name.Text == "case")
            {
                cases.Add(CaseSpec(open));
            }
        }

        return new Mix(attrs.GetValueOrDefault("percent"), attrs.GetValueOrDefault("flag"), cases);
    }

    /// <summary>A case body: literal text, generators and nested mixes, concatenated in order.</summary>
    private static Case CaseSpec(TDCParser.OpenCloseElementContext element)
    {
        var parts = new List<CasePart>();
        foreach (TDCParser.ElementContext child in element.content().element())
        {
            if (child.dataElement() is TDCParser.DataWithBodyContext body)
            {
                parts.Add(new CasePart(
                    PairedData.Restore(body.dataContent().GetText()), null, null));
                continue;
            }

            TDCParser.AttrContext[]? selfAttrs = GenAttrsOf(child);
            if (selfAttrs is not null)
            {
                IReadOnlyDictionary<string, string> genAttrs = Attributes(selfAttrs);
                parts.Add(new CasePart(
                    null, new Gen(genAttrs.GetValueOrDefault("type") ?? "", genAttrs), null));
                continue;
            }

            TDCParser.OpenCloseElementContext open = child.openCloseElement();
            if (open is not null && open.name.Text == "mix")
            {
                parts.Add(new CasePart(null, null, MixOf(open)));
            }
            else if (open is not null && open.name.Text == "switch")
            {
                parts.Add(new CasePart(null, null, null, SwitchBody(open)));
            }
        }

        return new Case(parts, Attributes(element.attr()).GetValueOrDefault("anomaly") == "true");
    }

    /// <summary>
    /// The body of a <c>&lt;switch on="…"&gt;</c> — its subject, entries and fallback.
    /// </summary>
    /// <remarks>
    /// Shared by the env-level form, which becomes a column, and the form written inside a
    /// <c>&lt;case&gt;</c>, which contributes a value. One reader, so the two cannot drift apart.
    /// </remarks>
    private static Switch SwitchBody(TDCParser.OpenCloseElementContext element)
    {
        IReadOnlyDictionary<string, string> attrs = Attributes(element.attr());
        var entries = new List<SwitchEntry>();
        Case? fallback = null;

        foreach (TDCParser.ElementContext child in element.content().element())
        {
            TDCParser.MapElementContext mapEl = child.mapElement();
            if (mapEl is not null)
            {
                entries.AddRange(MapEntries(MapText(mapEl)));
                continue;
            }

            TDCParser.OpenCloseElementContext open = child.openCloseElement();
            if (open is null)
            {
                continue;
            }

            switch (open.name.Text)
            {
                case "case":
                {
                    IReadOnlyList<string> keys =
                        SplitKeys(Attributes(open.attr()).GetValueOrDefault("is") ?? "");
                    if (keys.Count > 0)
                    {
                        entries.Add(new SwitchEntry(keys, CaseSpec(open)));
                    }

                    break;
                }

                case "default":
                    fallback = CaseSpec(open);
                    break;
                default:
                    // Nothing else is meaningful inside a <switch>; the validator names it.
                    break;
            }
        }

        return new Switch(attrs.GetValueOrDefault("on") ?? "", entries, fallback);
    }

    private static SequenceSpec SwitchSequence(TDCParser.OpenCloseElementContext element)
    {
        IReadOnlyDictionary<string, string> attrs = Attributes(element.attr());
        return new SequenceSpec(
            attrs.GetValueOrDefault("name") ?? "",
            attrs.GetValueOrDefault("parent"),
            null,
            SwitchSpec: SwitchBody(element));
    }

    /// <summary>The raw body of a <c>&lt;map&gt;</c>; a self-closing one carries none.</summary>
    private static string MapText(TDCParser.MapElementContext element) =>
        element is TDCParser.MapWithBodyContext body ? body.mapContent().GetText() : "";

    /// <summary>
    /// A compact <c>&lt;map&gt;</c> table: comma-separated rows of <c>KEYS:VALUE</c>.
    /// </summary>
    /// <remarks>
    /// Split on the <em>first</em> colon only, so a value may contain colons — a time of day or a
    /// namespaced identifier survives on the right-hand side.
    /// </remarks>
    private static IReadOnlyList<SwitchEntry> MapEntries(string text)
    {
        var result = new List<SwitchEntry>();
        foreach (string rawRow in text.Split(','))
        {
            string row = rawRow.Trim();
            if (row.Length == 0)
            {
                continue;
            }

            int colon = row.IndexOf(':');
            if (colon < 0)
            {
                continue;
            }

            IReadOnlyList<string> keys = SplitKeys(row[..colon]);
            if (keys.Count == 0)
            {
                continue;
            }

            string value = row[(colon + 1)..].Trim();
            result.Add(new SwitchEntry(
                keys, new Case(new[] { new CasePart(value, null, null) }, false)));
        }

        return result;
    }

    /// <summary><c>US|CA|MX</c> — any one of them selects the entry.</summary>
    private static IReadOnlyList<string> SplitKeys(string raw) =>
        raw.Split('|').Select(k => k.Trim()).Where(k => k.Length > 0).ToArray();

    /// <summary>
    /// The field name of a <c>&lt;data&gt;</c> inside a <c>&lt;sequence&gt;</c>, when it is a
    /// constant field; null when it is a literal.
    /// </summary>
    /// <remarks>
    /// The one rule every reader of a sequence body applies — the validator declaring
    /// <c>Seq.field</c>, the builder registering the column — so the two cannot disagree: a
    /// <c>&lt;data&gt;</c> whose <c>name=</c> is not blank is a constant field, under that name
    /// trimmed, and <c>&lt;data name="x"/&gt;</c> is one too, with empty text. They used to
    /// differ: the validator trimmed and skipped the self-closing form while the builder did
    /// neither, so <c>${{Seq.x}}</c> passed <c>check</c> and found no column, or the other way
    /// round.
    /// </remarks>
    public static string? ConstantFieldName(TDCParser.DataElementContext data)
    {
        TDCParser.AttrContext[] attrs = data switch
        {
            TDCParser.DataWithBodyContext body => body.attr(),
            TDCParser.DataSelfClosedContext self => self.attr(),
            _ => Array.Empty<TDCParser.AttrContext>(),
        };
        string? name = Attributes(attrs).GetValueOrDefault("name")?.Trim();
        return string.IsNullOrEmpty(name) ? null : name;
    }

    private static SequenceSpec Sequence(TDCParser.OpenCloseElementContext element)
    {
        IReadOnlyDictionary<string, string> attrs = Attributes(element.attr());
        string name = attrs.GetValueOrDefault("name") ?? "";
        string? parent = attrs.GetValueOrDefault("parent");

        var gens = new List<IReadOnlyDictionary<string, string>>();
        var distinctGroups = new List<IReadOnlyList<string>>();
        // The body in source order, kept beside `gens` so the ordinary shapes are read exactly as
        // they were and only a body that composes takes the new path.
        var items = new List<Item>();
        bool sawData = false;
        int unnamedGens = 0;

        foreach (TDCParser.ElementContext child in element.content().element())
        {
            // A <data> composes the body only when it adds something: a constant field, or text.
            // <data></data> adds neither — it is as empty as <data/> — so it leaves a simple body
            // simple and a compound a compound. A single space is text, and does compose.
            if (child.dataElement() is TDCParser.DataWithBodyContext data)
            {
                string text = PairedData.Restore(data.dataContent().GetText());
                string? constantName = ConstantFieldName(data);
                if (constantName is not null)
                {
                    sawData = true;
                    items.Add(new Item(Text: text, ConstantName: constantName));
                }
                else if (text.Length > 0)
                {
                    sawData = true;
                    items.Add(new Item(Text: text));
                }

                continue;
            }

            // A self-closing <data name="x"/> is a constant field too, with empty text; without a
            // name it is an empty literal and changes nothing.
            if (child.dataElement() is TDCParser.DataSelfClosedContext selfData
                && ConstantFieldName(selfData) is { } selfConstant)
            {
                sawData = true;
                items.Add(new Item(Text: "", ConstantName: selfConstant));
                continue;
            }

            TDCParser.AttrContext[]? selfAttrs = GenAttrsOf(child);
            if (selfAttrs is not null)
            {
                IReadOnlyDictionary<string, string> genAttrs = Attributes(selfAttrs);
                items.Add(ItemOf(genAttrs, ref unnamedGens));
                gens.Add(genAttrs);
                continue;
            }

            // A <distinct> wrapper holds gens that must differ from each other within one row. Its
            // children are ordinary fields of the compound; the wrapper only records the constraint.
            TDCParser.OpenCloseElementContext open = child.openCloseElement();
            if (open is not null && open.name.Text == "distinct")
            {
                var group = new List<string>();
                foreach (TDCParser.ElementContext inner in open.content().element())
                {
                    TDCParser.AttrContext[]? innerGen = GenAttrsOf(inner);
                    if (innerGen is not null)
                    {
                        IReadOnlyDictionary<string, string> genAttrs = Attributes(innerGen);
                        items.Add(ItemOf(genAttrs, ref unnamedGens));
                        gens.Add(genAttrs);
                        string? fieldName = genAttrs.GetValueOrDefault("name");
                        if (!string.IsNullOrEmpty(fieldName))
                        {
                            group.Add(fieldName);
                        }
                    }
                }

                // A group of one carries no constraint — there is nothing for it to differ from.
                if (group.Count >= 2)
                {
                    distinctGroups.Add(group);
                }
            }
        }

        // A <compute> sequence derives its value instead of drawing one, so it has no <gen> at all.
        // This is how a check digit lives as editable pack data rather than as engine code.
        TDCParser.OpenCloseElementContext? compute = FindElement(element.content(), "compute");
        if (compute is not null)
        {
            return new SequenceSpec(name, parent, null, Compute: compute);
        }

        if (gens.Count == 0)
        {
            throw new ArgumentException($"sequence \"{name}\" has no <gen> child");
        }

        // Conditional is checked first, so a branch written as `<gen if="...">` is not asked for a
        // name it has no use for.
        if (gens.Any(g => g.ContainsKey("if")))
        {
            var branches = new List<Branch>();
            foreach (IReadOnlyDictionary<string, string> g in gens)
            {
                var genAttrs = new Dictionary<string, string>(g.ToDictionary(e => e.Key, e => e.Value));
                // `if` is the branch's condition, not a setting the generator should see.
                genAttrs.Remove("if", out string? condition);
                branches.Add(new Branch(
                    condition, new Gen(genAttrs.GetValueOrDefault("type") ?? "", genAttrs)));
            }

            // A named <data> beside the branches is a constant field, as in any other body:
            // `${{Name.field}}` is its text on every row, whichever branch fired.
            var constants = items
                .Where(i => i.ConstantName is not null)
                .Select(i => new ConstantField(i.ConstantName!, i.Text ?? ""))
                .ToList();
            return new SequenceSpec(
                name, parent, null, Branches: branches,
                Constants: constants.Count == 0 ? null : constants);
        }

        // Composed when the body is not simply one unnamed gen or a set of named ones: the unnamed
        // gens and the literals build the sequence's own value and the named ones stay fields beside
        // it. Checked before compound, because a body with both readings is the composed one — that
        // is where ${{Name}} gets a value.
        if (sawData || (unnamedGens > 0 && gens.Count > 1))
        {
            return new SequenceSpec(
                name, parent, null, Items: items,
                DistinctGroups: distinctGroups.Count == 0 ? null : distinctGroups,
                Uniq: IsTrue(attrs.GetValueOrDefault("uniq")));
        }

        // Compound when there is more than one gen, or when the only one is named — the second case
        // lets a one-field compound be written deliberately.
        if (gens.Count > 1 || gens[0].ContainsKey("name"))
        {
            var fields = new List<Field>();
            foreach (IReadOnlyDictionary<string, string> g in gens)
            {
                string? fieldName = g.GetValueOrDefault("name");
                if (string.IsNullOrEmpty(fieldName))
                {
                    continue;
                }

                fields.Add(new Field(fieldName, new Gen(g.GetValueOrDefault("type") ?? "", g)));
            }

            return new SequenceSpec(
                name,
                parent,
                null,
                Fields: fields,
                DistinctGroups: distinctGroups.Count == 0 ? null : distinctGroups,
                Uniq: IsTrue(attrs.GetValueOrDefault("uniq")));
        }

        IReadOnlyDictionary<string, string> only = gens[0];
        // `uniq` travels to the simple shape too — a draw without replacement
        // (Engine/UniqSimple.cs); dropping it silently was the bug that made
        // 100 "unique" names repeat.
        return new SequenceSpec(
            name,
            parent,
            new Gen(only.GetValueOrDefault("type") ?? "", only),
            Uniq: IsTrue(attrs.GetValueOrDefault("uniq")));
    }

    /// <summary>
    /// Every <c>&lt;line&gt;</c> and <c>&lt;group&gt;</c> under a container, a line flattened to
    /// its data text.
    /// </summary>
    private static IReadOnlyList<Line> Lines(TDCParser.ContentContext? content)
    {
        var result = new List<Line>();
        if (content is null)
        {
            return result;
        }

        foreach (TDCParser.ElementContext child in content.element())
        {
            TDCParser.OpenCloseElementContext open = child.openCloseElement();
            if (open is not null && open.name.Text == "group")
            {
                IReadOnlyDictionary<string, string> groupAttrs = Attributes(open.attr());
                result.Add(new Line(
                    Array.Empty<DataPart>(),
                    groupAttrs.GetValueOrDefault("if"),
                    groupAttrs.GetValueOrDefault("each"),
                    Lines(open.content())));
                continue;
            }

            if (open is null || open.name.Text != "line")
            {
                continue;
            }

            var parts = new List<DataPart>();
            foreach (TDCParser.ElementContext inner in open.content().element())
            {
                if (inner.dataElement() is TDCParser.DataWithBodyContext body)
                {
                    IReadOnlyDictionary<string, string> dataAttrs = Attributes(body.attr());
                    parts.Add(new DataPart(
                        PairedData.Restore(body.dataContent().GetText()),
                        dataAttrs.GetValueOrDefault("if"),
                        dataAttrs.GetValueOrDefault("name"),
                        dataAttrs.GetValueOrDefault("type")));
                }
            }

            IReadOnlyDictionary<string, string> lineAttrs = Attributes(open.attr());
            result.Add(new Line(
                parts, lineAttrs.GetValueOrDefault("if"), lineAttrs.GetValueOrDefault("each")));
        }

        return result;
    }


    /// <summary>
    /// A pack whose body is a lone <c>&lt;gen&gt;</c> tag rather than a list of values.
    /// </summary>
    /// <remarks>
    /// Some things cannot be listed — every UUID, every account number — so the pack ships the rule
    /// that makes one instead. It is written in the same language a config is, and parsed by the
    /// same grammar, so a pack author needs no second dialect.
    /// </remarks>
    public static Gen ParseGenTag(string source)
    {
        TdcParserFacade.Result parsed = TdcParserFacade.Parse(source);
        if (!parsed.Ok)
        {
            throw new ArgumentException(
                "pack generator did not parse: " + string.Join("; ", parsed.Problems));
        }

        foreach (TDCParser.ElementContext element in parsed.Tree.element())
        {
            TDCParser.AttrContext[]? selfAttrs = GenAttrsOf(element);
            if (selfAttrs is not null)
            {
                IReadOnlyDictionary<string, string> attrs = Attributes(selfAttrs);
                string type = attrs.GetValueOrDefault("type", "");
                if (type.Length == 0)
                {
                    throw new ArgumentException(
                        "<gen> in a generator body is missing a \"type\" attribute");
                }

                if (!PrimitiveGeneratorTypes.Contains(type))
                {
                    throw new ArgumentException(
                        $"generator type \"{type}\" is not supported as a single-<gen> body "
                            + $"(supported: {string.Join(", ", PrimitiveGeneratorTypes)}); "
                            + "to reference data, use <sequence>\u2026</sequence> + <data>");
                }

                return new Gen(type, attrs);
            }
        }

        throw new ArgumentException($"pack generator body has no <gen> tag: {source}");
    }

    /// <summary>
    /// A composed pack generator: local sequences, an output template, and an optional
    /// <c>&lt;valid&gt;</c> predicate.
    /// </summary>
    /// <remarks>
    /// This is how an identifier with a check digit is expressed as editable data rather than as
    /// engine code: the pack declares the parts, computes the digit, and names the shape they join
    /// into.
    /// </remarks>
    public sealed record PackGenerator(
        IReadOnlyList<SequenceSpec> Sequences,
        string Output,
        TDCParser.OpenCloseElementContext? Validate);

    public static PackGenerator ParsePackBody(string body)
    {
        // Wrapped in a document before parsing, exactly as the reference does, so a pack is written
        // in the same language as a config and read by the same grammar.
        TdcParserFacade.Result parsed =
            TdcParserFacade.Parse("<tdc><env count=\"1\">" + body + "</env></tdc>");
        if (!parsed.Ok)
        {
            throw new ArgumentException(
                "pack generator did not parse: " + string.Join("; ", parsed.Problems));
        }

        TDCParser.OpenCloseElementContext? tdc = FindElement(parsed.Tree, "tdc");
        TDCParser.OpenCloseElementContext? env =
            tdc is null ? null : FindElement(tdc.content(), "env");
        if (env is null)
        {
            throw new ArgumentException("pack generator body did not parse");
        }

        var sequences = new List<SequenceSpec>();
        string? output = null;
        foreach (TDCParser.ElementContext child in env.content().element())
        {
            TDCParser.OpenCloseElementContext open = child.openCloseElement();
            if (open is not null && open.name.Text == "sequence")
            {
                string? refused = WholeColumnDeclaration(open) ?? UnreachableParameter(open);
                if (refused is not null)
                {
                    throw new ArgumentException(refused);
                }

                string? misplaced = MisplacedInSequence(open);
                if (misplaced is not null)
                {
                    throw new ArgumentException(misplaced);
                }

                string? badType = DisallowedGenType(open);
                if (badType is not null)
                {
                    throw new ArgumentException(badType);
                }

                sequences.Add(Sequence(open));
                continue;
            }

            // A standalone `<mix name="…">` or `<switch name="…">` is a SEQUENCE, declared beside
            // the others rather than inside one — the same reading the config parser gives it
            // above. Skipping them here left the `${{name}}` in the output template with nothing
            // to resolve against, so the pack emitted its own placeholder as data: `${{p}}` on
            // every row, exit 0, and `check` calling it valid. It is a documented shape ("Exact
            // percentages inside a generator") and two shipped packs use it.
            if (open is not null && open.name.Text is "mix" or "switch")
            {
                sequences.Add(open.name.Text == "mix" ? MixSequence(open) : SwitchSequence(open));
                continue;
            }

            if (child.dataElement() is TDCParser.DataWithBodyContext withBody)
            {
                output = PairedData.Restore(withBody.dataContent().GetText());
            }
        }

        if (output is null)
        {
            throw new ArgumentException(
                "a composed pack generator needs a <data>...</data> output template");
        }

        return new PackGenerator(sequences, output, FindElement(env.content(), "valid"));
    }

    /// <summary>
    /// Constructs that belong somewhere other than directly inside a <c>&lt;sequence&gt;</c>.
    /// </summary>
    /// <remarks>
    /// The same five the validator refuses in a config with TDC013, and refused here for the same
    /// reason — except that in a pack body nothing was refusing them at all. A <c>&lt;mix&gt;</c>
    /// written inside a pack's <c>&lt;sequence&gt;</c> produced no value and no complaint in the
    /// reference: the interpolation reached the output as eight literal characters, which is the
    /// one outcome worse than an error, because the run looks like it worked.
    /// <para>
    /// Distribution is an env-level construct: a pack declares its own shares with a
    /// <c>&lt;mix&gt;</c> at the top of its body, beside the sequences rather than inside one.
    /// </para>
    /// </remarks>
    private static readonly string[] MisplacedInSequenceTags =
    {
        "mix", "switch", "case", "default", "map"
    };

    /// <summary>Why this pack sequence is refused, or null when its children all belong.</summary>
    private static string? MisplacedInSequence(TDCParser.OpenCloseElementContext sequence)
    {
        if (sequence.content() is null)
        {
            return null;
        }

        foreach (TDCParser.ElementContext child in sequence.content().element())
        {
            TDCParser.OpenCloseElementContext open = child.openCloseElement();
            TDCParser.SelfClosingElementContext self = child.selfClosingElement();
            string? name = open?.name.Text ?? self?.name.Text;
            if (name is null || !MisplacedInSequenceTags.Contains(name))
            {
                continue;
            }

            return $"generator has <{name}> directly inside <sequence>, which is not allowed. "
                + "A <mix> or <switch> is a named construct of its own — declare it beside the "
                + "sequences in the pack body and reach it as ${{Name}}.";
        }

        return null;
    }

    /// <summary>Generator types a pack may use as its whole body.</summary>
    /// <remarks>
    /// A pack is a value, so its body may only be something that PRODUCES one on its own. What is
    /// missing from this list is what makes it worth having: <c>file</c> would read a path relative
    /// to nothing in particular, <c>http</c> would put a network call behind an address that looks
    /// like a word list, and <c>template</c> would let one pack call another and cycle.
    /// </remarks>
    private static readonly string[] PrimitiveGeneratorTypes =
    {
        "text", "number", "regex", "advanced_regex", "symbol", "date", "increment", "decrement"
    };

    /// <summary>
    /// Types allowed for a <c>&lt;gen&gt;</c> inside a composed pack's local sequences.
    /// </summary>
    /// <remarks>
    /// <c>template</c> is allowed here and not above: a composed body's whole purpose is to join
    /// values that come from data lists, and a data list is a leaf, so no cycle is possible through
    /// one.
    /// </remarks>
    private static readonly string[] ComposedGenTypes =
    {
        "text", "number", "regex", "advanced_regex", "symbol", "date", "increment", "decrement",
        "template"
    };

    /// <summary>
    /// The first <c>&lt;gen&gt;</c> in this subtree whose type a pack may not use, said as a
    /// refusal, or null when every one of them is allowed.
    /// </summary>
    /// <remarks>
    /// The parse tree is walked rather than the built spec: a <c>&lt;mix&gt;</c> nested inside a
    /// pack's <c>&lt;sequence&gt;</c> does not reach the spec here, so walking the spec would look
    /// straight past the one place a network call is easiest to hide.
    /// </remarks>
    private static string? DisallowedGenType(TDCParser.OpenCloseElementContext element)
    {
        foreach ((string name, IReadOnlyDictionary<string, string> attrs) in Descendants(element))
        {
            if (name != "gen")
            {
                continue;
            }

            string type = attrs.GetValueOrDefault("type", "");
            if (type.Length > 0 && !ComposedGenTypes.Contains(type))
            {
                return $"generator uses <gen type=\"{type}\"> which is not allowed inside a pack "
                    + "generator";
            }
        }

        return null;
    }

    /// <summary>Every element below this one, self-closing and paired alike, depth first.</summary>
    private static List<(string Name, IReadOnlyDictionary<string, string> Attrs)> Descendants(
        TDCParser.OpenCloseElementContext element)
    {
        var found = new List<(string, IReadOnlyDictionary<string, string>)>();
        if (element.content() is null)
        {
            return found;
        }

        foreach (TDCParser.ElementContext child in element.content().element())
        {
            TDCParser.SelfClosingElementContext self = child.selfClosingElement();
            if (self is not null)
            {
                found.Add((self.name.Text, Attributes(self.attr())));
                continue;
            }

            TDCParser.OpenCloseElementContext open = child.openCloseElement();
            if (open is not null)
            {
                found.Add((open.name.Text, Attributes(open.attr())));
                found.AddRange(Descendants(open));
            }
        }

        return found;
    }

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
    /// What the ENGINE reads off the calling <c>&lt;gen type="template"&gt;</c> before the pack
    /// runs. A <c>&lt;sequence&gt;</c> named one of these can never be set by a caller: the
    /// parameter simply does not exist, however plainly the pack declares it.
    /// </summary>
    private static readonly string[] ReservedTemplateNames =
        new[]
        {
            "type", "value", "local", "name", "if", "comment", "anomaly", "anomaly_factor",
            "anomaly_flag", "missing", "missing_as", "missing_when", "mask", "case", "order", "cycle",
        };

    /// <summary>
    /// A pack sequence whose name the engine takes for itself, so no caller can set it.
    /// </summary>
    /// <remarks>
    /// Measured before this was added: 34 shipped packs were in that state, including
    /// <c>common.internet.email</c>, whose documented <c>local=</c> chose a LOCALE instead of
    /// the address's local part.
    /// </remarks>
    private static string? UnreachableParameter(TDCParser.OpenCloseElementContext sequence)
    {
        IReadOnlyDictionary<string, string> attrs = Attributes(sequence.attr());
        if (!attrs.TryGetValue("name", out string? name)
            || Array.IndexOf(ReservedTemplateNames, name) < 0)
        {
            return null;
        }

        return $"generator declares <sequence name=\"{name}\">, and \"{name}\" is read by the "
            + "engine off the calling <gen> before this pack runs, so no caller can ever set it. "
            + "Rename the sequence: a pack's parameters are its sequence names, and this one is "
            + "taken.";
    }

    /// <summary>Why this pack sequence is refused, or null when there is nothing wrong.</summary>
    private static string? WholeColumnDeclaration(TDCParser.OpenCloseElementContext sequence)
    {
        IReadOnlyDictionary<string, string> attrs = Attributes(sequence.attr());
        string where = attrs.TryGetValue("name", out string? named)
            ? $"<sequence name=\"{named}\">"
            : "<sequence>";

        foreach (string attr in WholeColumnAttrs)
        {
            if (!attrs.TryGetValue(attr, out string? value) || value.Trim().Length == 0)
            {
                continue;
            }

            return $"generator declares {attr}= on {where}, which a pack cannot honour: a pack "
                + $"builds ONE value and is asked for one per row, while {attr}= is a property of "
                + "the whole column. Declare it on the sequence in the config that draws from this "
                + "pack instead.";
        }

        return null;
    }

    private static IReadOnlyDictionary<string, string> Attributes(TDCParser.AttrContext[] attrs)
    {
        var result = new Dictionary<string, string>();
        foreach (TDCParser.AttrContext attr in attrs)
        {
            string raw = attr.attrValue.Text;
            // The lexer hands back the quotes as part of the token.
            result[attr.attrName.Text] = raw.Substring(1, raw.Length - 2);
        }

        return result;
    }

    private static TDCParser.OpenCloseElementContext? FindElement(IParseTree? parent, string name)
    {
        if (parent is null)
        {
            return null;
        }

        for (int i = 0; i < parent.ChildCount; i++)
        {
            IParseTree child = parent.GetChild(i);
            TDCParser.OpenCloseElementContext? open = child switch
            {
                TDCParser.ElementContext element => element.openCloseElement(),
                TDCParser.OpenCloseElementContext direct => direct,
                _ => null,
            };
            if (open is not null && open.name.Text == name)
            {
                return open;
            }
        }

        return null;
    }

    /// <summary>
    /// A boolean attribute, read the way every other one in the DSL is read.
    /// </summary>
    /// <remarks>
    /// <c>uniq</c> alone used to be compared against the bare literal <c>"true"</c> while the
    /// validator lowercased it first, so <c>uniq="True"</c> passed validation as a uniqueness
    /// promise and then did nothing — a column with duplicates that <c>check</c> had already
    /// called valid.
    /// </remarks>
    private static bool IsTrue(string? raw) =>
        string.Equals(raw?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The attributes of a <c>&lt;gen&gt;</c>, whichever way it was punctuated.
    /// </summary>
    /// <remarks>
    /// Four of the five implementations only ever looked for the SELF-CLOSING form, so
    /// <c>&lt;gen type="text" value="a,b"&gt;&lt;/gen&gt;</c> — the ordinary alternative spelling
    /// — was not seen as a generator at all, and the sequence was blamed for having none.
    /// </remarks>
    private static TDCParser.AttrContext[]? GenAttrsOf(TDCParser.ElementContext child)
    {
        TDCParser.SelfClosingElementContext self = child.selfClosingElement();
        if (self is not null && self.name.Text == "gen")
        {
            return self.attr();
        }

        TDCParser.OpenCloseElementContext open = child.openCloseElement();
        if (open is not null && open.name.Text == "gen")
        {
            return open.attr();
        }

        return null;
    }

}
