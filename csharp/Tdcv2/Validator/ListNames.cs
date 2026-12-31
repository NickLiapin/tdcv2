using Tdcv2.Parser;

namespace Tdcv2.Validation;

/// <summary>
/// The names an expression's list functions read as elements, so <c>at(Prices, 0)</c> is a question
/// with an answer rather than TDC260.
/// </summary>
/// <remarks>
/// The rule is the engine's own (<see cref="Engine.ListItems"/>): a value is a list when the one
/// <c>&lt;gen&gt;</c> that made the whole of it repeats. A name is here when SOME row of it can hold a
/// list — one branch, one <c>&lt;case&gt;</c> — because the other rows are then lists of one.
/// </remarks>
internal static class ListNames
{
    /// <summary>
    /// Per pool, the fields that hold a list on one member: <c>tags</c>, <c>product.tags</c>.
    /// </summary>
    internal static IReadOnlyDictionary<string, IReadOnlyList<string>> OfPools(
        TDCParser.OpenCloseElementContext env)
    {
        // Pools stand in declaration order and a member draws from a pool above, so one pass settles
        // what each pool hands to a reference.
        var byPool = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (TDCParser.ElementContext child in env.content().element())
        {
            if (child.openCloseElement() is not { } pool || pool.name.Text != "pool")
            {
                continue;
            }

            byPool[NameOf(pool)] = Validator.PoolMemberNodes(pool)
                .SelectMany(member => NamesOf(member, byPool))
                .ToList();
        }

        return byPool;
    }

    /// <summary>
    /// The names that are lists in the columns of the <c>&lt;env&gt;</c> and in its pools, read from
    /// the row, from a pool or inside one.
    /// </summary>
    internal static IEnumerable<string> OfEnv(
        TDCParser.OpenCloseElementContext env,
        IReadOnlyDictionary<string, IReadOnlyList<string>> byPool)
    {
        foreach ((string pool, IReadOnlyList<string> fields) in byPool)
        {
            foreach (string field in fields)
            {
                // A member is read by its bare name inside the pool and in a filter, and as
                // `Pool.member` inside an `each` over it.
                yield return field;
                yield return $"{pool}.{field}";
            }
        }

        foreach (string name in OfRows(env, byPool))
        {
            yield return name;
        }
    }

    /// <summary>The lists among the columns of the rows, under the names the rows read them by.</summary>
    internal static IEnumerable<string> OfRows(
        TDCParser.OpenCloseElementContext env,
        IReadOnlyDictionary<string, IReadOnlyList<string>> byPool) =>
        Validator.PoolMemberNodes(env).SelectMany(column => NamesOf(column, byPool));

    /// <summary>
    /// The lists a gen can name from where it stands: in the rows, or among the members of
    /// <paramref name="pool"/> — which see the row's own only when <paramref name="seesRow"/>.
    /// </summary>
    /// <remarks>
    /// Exact, where <see cref="OfEnv"/> only lets a name through: outside its pool, the bare name of
    /// a member that repeats is another column's.
    /// </remarks>
    internal static IReadOnlySet<string> InReach(
        TDCParser.OpenCloseElementContext env,
        IReadOnlyDictionary<string, IReadOnlyList<string>> byPool,
        string? pool,
        bool seesRow)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (pool is not null)
        {
            names.UnionWith(byPool.GetValueOrDefault(pool) ?? Array.Empty<string>());
        }

        if (pool is null || seesRow)
        {
            names.UnionWith(OfRows(env, byPool));
        }

        return names;
    }

    /// <summary>The names of one column that are lists, the record of a pool it draws included.</summary>
    private static IEnumerable<string> NamesOf(
        TDCParser.OpenCloseElementContext column,
        IReadOnlyDictionary<string, IReadOnlyList<string>> byPool)
    {
        string name = NameOf(column);
        if (name.Length == 0)
        {
            return Array.Empty<string>();
        }

        string? drawn = column.name.Text == "sequence" ? Validator.MemberPoolRef(column) : null;
        IReadOnlyList<string> paths = drawn is null
            ? Paths(column)
            : byPool.GetValueOrDefault(drawn) ?? Array.Empty<string>();
        return paths.Select(path => path.Length == 0 ? name : $"{name}.{path}");
    }

    /// <summary>The <c>name=</c> of an element.</summary>
    internal static string NameOf(TDCParser.OpenCloseElementContext node) =>
        (Validator.Attributes(node.attr()).GetValueOrDefault("name") ?? "").Trimmed();

    /// <summary>
    /// Which of a column's own value and named fields can be a list: <c>""</c> for its own value, a
    /// field by its name.
    /// </summary>
    private static IReadOnlyList<string> Paths(TDCParser.OpenCloseElementContext column)
    {
        var paths = new List<string>();
        if (column.name.Text is "mix" or "switch")
        {
            if (ChoiceHoldsList(column))
            {
                paths.Add("");
            }

            return paths;
        }

        int parts = 0;
        bool ownRepeats = false;
        bool branches = false;
        foreach (TDCParser.ElementContext part in BodyOf(column))
        {
            IReadOnlyDictionary<string, string> attrs = AttributesOf(part);
            string field = (attrs.GetValueOrDefault("name") ?? "").Trimmed();
            bool repeats = Repeats(attrs);
            if (field.Length > 0)
            {
                if (repeats)
                {
                    paths.Add(field);
                }

                continue;
            }

            parts++;
            branches |= attrs.ContainsKey("if");
            ownRepeats |= repeats;
        }

        // One part makes the value alone, and so does the one branch of several a row takes.
        if (ownRepeats && (branches || parts == 1))
        {
            paths.Add("");
        }

        return paths;
    }

    /// <summary>
    /// Can some <c>&lt;case&gt;</c> of a <c>&lt;mix&gt;</c> or <c>&lt;switch&gt;</c> fill a row with a
    /// list?
    /// </summary>
    private static bool ChoiceHoldsList(TDCParser.OpenCloseElementContext choice) =>
        choice.content().element().Any(child =>
        {
            if (child.openCloseElement() is not { } body)
            {
                return false;
            }

            List<TDCParser.ElementContext> parts = BodyOf(body);
            if (parts.Count != 1)
            {
                return false;
            }

            return Repeats(AttributesOf(parts[0]))
                || (parts[0].openCloseElement() is { } inner
                    && inner.name.Text is "mix" or "switch"
                    && ChoiceHoldsList(inner));
        });

    /// <summary>
    /// The columns of the rows with a list beside other text, which makes it a part of that text.
    /// </summary>
    internal static IEnumerable<string> InText(TDCParser.OpenCloseElementContext env) =>
        Validator.PoolMemberNodes(env).Where(JoinsListWithText).Select(NameOf);

    /// <summary>
    /// Does a <c>repeat=</c> stand beside other parts of the value, in the column's body or in a case?
    /// </summary>
    private static bool JoinsListWithText(TDCParser.OpenCloseElementContext column)
    {
        if (column.name.Text is "mix" or "switch")
        {
            return column.content().element()
                .Any(child => child.openCloseElement() is { } body && JoinsListWithText(body));
        }

        List<TDCParser.ElementContext> parts = BodyOf(column)
            .Where(part => (AttributesOf(part).GetValueOrDefault("name") ?? "").Trimmed().Length == 0)
            .ToList();
        return (parts.Count > 1 && parts.Any(part => Repeats(AttributesOf(part))))
            || parts.Any(part => part.openCloseElement() is { } inner
                && inner.name.Text is "mix" or "switch"
                && JoinsListWithText(inner));
    }

    /// <summary>The gens and literals of a body, <c>&lt;distinct&gt;</c> looked through.</summary>
    internal static List<TDCParser.ElementContext> BodyOf(TDCParser.OpenCloseElementContext node)
    {
        var body = new List<TDCParser.ElementContext>();
        foreach (TDCParser.ElementContext child in node.content().element())
        {
            if (child.dataElement() is { } data)
            {
                // A constant field makes no part of the value and is never a list; neither is empty
                // text.
                if (ConfigBuilder.ConstantFieldName(data) is null
                    && data is TDCParser.DataWithBodyContext literal
                    && PairedData.Restore(literal.dataContent().GetText()).Length > 0)
                {
                    body.Add(child);
                }
            }
            else if (child.openCloseElement() is { } open && open.name.Text == "distinct")
            {
                body.AddRange(BodyOf(open));
            }
            else if (child.openCloseElement() is not null || child.selfClosingElement() is not null)
            {
                body.Add(child);
            }
        }

        return body;
    }

    private static bool Repeats(IReadOnlyDictionary<string, string> attrs) =>
        (attrs.GetValueOrDefault("repeat") ?? "").Trimmed().Length > 0;

    /// <summary>The attributes of one part of a body; a <c>&lt;data&gt;</c> has none here.</summary>
    internal static IReadOnlyDictionary<string, string> AttributesOf(TDCParser.ElementContext child) =>
        child.openCloseElement() is { } open ? Validator.Attributes(open.attr())
        : child.selfClosingElement() is { } self ? Validator.Attributes(self.attr())
        : NoAttributes;

    private static readonly IReadOnlyDictionary<string, string> NoAttributes =
        new Dictionary<string, string>(StringComparer.Ordinal);
}
