using System.Text.RegularExpressions;
using Tdcv2.Errors;
using Tdcv2.Expr;
using Tdcv2.Parser;

namespace Tdcv2.Validation;

/// <summary>
/// Words and names the run cannot use, said before the run: what it would stop at, or — worse —
/// pass over in silence.
/// </summary>
public sealed partial class Validator
{
    /// <summary>What to write instead of a word that is neither true nor false, by attribute.</summary>
    private static readonly IReadOnlyDictionary<string, string> BooleanHints =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["distinct"] =
                "distinct=\"true\" draws a repeat list without replacement. Omit it, or write "
                + "distinct=\"false\".",
            ["uniq"] =
                "uniq=\"true\" gives every row a value no other row has. Omit it, or write "
                + "uniq=\"false\".",
            ["cycle"] =
                "cycle=\"false\" stops the run when an order=\"sequential\" list has no value "
                + "left; cycle=\"true\", which is also what leaving it out means, starts the list "
                + "again.",
            ["anomaly"] =
                "anomaly=\"true\" on a <case> marks its rows in the column flag= names. Omit it, "
                + "or write anomaly=\"false\".",
        };

    /// <summary>
    /// The positions the condition being checked may not read — <c>Orders._last</c> in the
    /// <c>if=</c> of <c>&lt;line each="Orders"&gt;</c>.
    /// </summary>
    /// <remarks>
    /// They count the elements the condition keeps, so they are not there yet when it is asked. For
    /// a pool nothing of that name was declared and the condition was refused; a list IS a
    /// sequence, so <c>Orders._last</c> read as "is this order the word _last", which is never
    /// true, and the line vanished without a word.
    /// </remarks>
    private HashSet<string>? _expressionWithheld;

    /// <summary>TDC289 when the attribute is written and its value is not one the run knows.</summary>
    /// <remarks>
    /// <c>uniq="yes"</c> used to pass <c>check</c> and do nothing: the run looks for <c>true</c>,
    /// found another word and printed a column full of repeats, from a config that asked for none.
    /// <c>cycle="no"</c> was the mirror of it.
    /// </remarks>
    /// <param name="accepts">
    /// The words the run reads; without it <c>true</c> or <c>false</c> in any case, with spaces
    /// around it, which is how <c>uniq=</c> and a case's <c>anomaly=</c> are read.
    /// </param>
    private bool CheckBooleanAttr(
        TDCParser.AttrContext[] attrs, string name, Func<string, bool>? accepts = null)
    {
        if (!Attributes(attrs).TryGetValue(name, out string? raw))
        {
            return true;
        }

        accepts ??= word => word.Trim().ToLowerInvariant() is "true" or "false";
        if (accepts(raw))
        {
            return true;
        }

        (int line, int column) = At(attrs, name, 0, 0);
        Error(
            "TDC289", $"\"{name}\" takes true or false, not \"{raw.Trim()}\"", BooleanHints[name],
            line, column);
        return false;
    }

    /// <summary>
    /// A compound whose drawn fields are all <c>type="text"</c> and that has no <c>parent=</c>: the
    /// one <c>uniq</c> the disk engine lays out from the lists alone, in memory that does not
    /// follow the row count. The router's own rule, read from the tags.
    /// </summary>
    private static bool LaidOutOnDisk(TDCParser.OpenCloseElementContext sequence)
    {
        if (Attributes(sequence.attr()).ContainsKey("parent"))
        {
            return false;
        }

        List<IReadOnlyDictionary<string, string>> drawn = sequence.content().element()
            .Select(child => child.openCloseElement()?.attr() ?? child.selfClosingElement()?.attr())
            .Where(attrs => attrs is not null)
            .Select(attrs => Attributes(attrs!))
            .ToList();
        return drawn.Count > 0
            && drawn.All(g => g.ContainsKey("name") && g.GetValueOrDefault("type") == "text");
    }

    /// <summary>Why the column is held, for the shape at hand — and the shape that is not.</summary>
    private static string WhyHeld(bool inPool, bool onDisk)
    {
        const string Measured = "About 250 bytes a value, measured; a compound measures higher.";
        if (inPool)
        {
            return "A pool is built in memory before the first row, and a uniq column in it is held "
                + $"whole. {Measured}";
        }

        return onDisk
            ? $"The in-memory engine was asked for, and it holds the whole column. {Measured} "
                + "Without mode= and engine= this compound is laid out on disk, in memory that does "
                + "not follow the row count."
            : "Never repeating a value means remembering every one taken, so this sequence runs in "
                + $"memory whatever mode= asks for. {Measured} A compound whose fields are all "
                + "type=\"text\" is the exception: it is laid out on disk.";
    }

    /// <summary>
    /// <c>base</c>, <c>trend</c>, <c>noise</c>, <c>period</c> and <c>amplitude</c> are numbers, the
    /// last two one per wave.
    /// </summary>
    /// <remarks>
    /// Read only where the series is drawn, so <c>base="x"</c> was a valid config that stopped the
    /// run with a sentence carrying no line. Blank is left alone: every one of them has a default,
    /// and the run reads an empty attribute as an absent one.
    /// </remarks>
    private void CheckLevels(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        foreach (string name in new[] { "base", "trend", "noise", "period", "amplitude" })
        {
            string raw = attrs.GetValueOrDefault(name) ?? "";
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            IReadOnlyList<string> values =
                name is "period" or "amplitude" ? WaveEntries(raw) : new[] { raw };
            bool negative = name is "noise" or "period" && values.Any(v => AsNumber(v) < 0);
            if (AllNumbers(values) && !negative)
            {
                continue;
            }

            string wanted = values.Count > 1 ? "numbers separated by commas" : "a number";
            (int line, int column) = At(gen, name);
            Error(
                "TDC090",
                $"invalid {name} \"{raw}\" — expected {wanted}{(negative ? ", zero or more" : "")}",
                "", line, column);
        }
    }

    /// <summary>
    /// A template whose address reads another column — <c>common.vehicle.model.${{Brand}}</c> —
    /// anywhere but as a whole <c>&lt;sequence&gt;</c>.
    /// </summary>
    /// <remarks>
    /// It looks its pack up row by row, which only a whole sequence does. Anywhere else every
    /// engine stopped the run, from a config <c>check</c> had called valid.
    /// </remarks>
    private void CheckRowAddressPlace(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs,
        string place)
    {
        (int line, int column) = At(gen, "value");
        string where = place == "branch" && attrs.ContainsKey("if") ? "carry if=" : PlaceWhere(place);
        Error(
            "TDC295",
            "a template whose address holds ${{…}} picks its pack for each row, so it cannot "
            + where,
            place is "part" or "field"
                ? "Declare it as a <sequence> of its own and put it into the record where the "
                    + "record is printed: <data>${{Model}}</data>."
                : "Declare it as a <sequence> of its own, above this one, and use it by name in a "
                    + "<case>: <case><data>${{Model}}</data></case>.",
            line, column);
    }

    /// <summary>The columns named inside an address: declared above, as a formula's are.</summary>
    /// <remarks>
    /// A name that is no column used to pass, and then the run looked for a pack called
    /// <c>common.vehicle.model.${{Brand}}</c>. A column declared below had two answers: the
    /// streaming engine found it and the in-memory one did not.
    /// </remarks>
    private void CheckAddressNames(TDCParser.SelfClosingElementContext gen, string address)
    {
        foreach (Match m in Interpolation.Matches(address))
        {
            string name = m.Groups[1].Value.Split('|')[0].Trim();
            if (name.Length == 0
                || _declaredAboveOrder.Contains(name, StringComparer.Ordinal)
                || Checks.IsRowBuiltin(name))
            {
                continue;
            }

            (int line, int column) = At(gen, "value");
            ErrorNear(
                "TDC240", $"\"{name}\" in value= is not a sequence declared above this one",
                _declaredAboveOrder.Count == 0
                    ? "An address is looked up with the values of columns that already exist, so "
                        + "the columns it reads have to come first."
                    : "Declared above: " + Candidates(_declaredAboveOrder, 6) + ".",
                line, column, Diagnostic.ClosestMatch(name, _declaredAboveOrder));
        }
    }

    /// <summary><c>prev()</c> in a formula inside a <c>&lt;pool&gt;</c>.</summary>
    /// <remarks>
    /// It reads a column one row back, and a member of a pool is not a row: the pool is a table of
    /// its own, filled before the rows or inside one. The run said <c>add mode="sequential" to
    /// &lt;env&gt;</c> — to a config that had it, because no mode gives a member a row before it.
    /// Asked only where the mode IS sequential: without it the ordinary answer is already the right
    /// one, and one mistake is worth one message. Inside a branch or a record TDC295 has the whole
    /// story.
    /// </remarks>
    private void CheckPrevInPool(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs,
        string? type, string place)
    {
        if (type != "formula" || place != "sequence" || !_sequential || _exprScope is null
            || !CallsPrev(attrs.GetValueOrDefault("expr") ?? ""))
        {
            return;
        }

        (int line, int column) = At(gen, "expr");
        Error(
            "TDC331",
            "prev() cannot be read inside a <pool> — a member of a pool has no row before it",
            "Compute the lookback in a <sequence> of <env>, outside the pool, where "
            + "mode=\"sequential\" gives every row the one before it.",
            line, column);
    }

    /// <summary>Nothing goes inside an <c>&lt;assert&gt;</c>: the condition and the message are attributes.</summary>
    private void CheckAssertBody(TDCParser.OpenCloseElementContext assertion)
    {
        foreach (TDCParser.ElementContext child in assertion.content().element())
        {
            string name = child.openCloseElement()?.name.Text
                ?? child.selfClosingElement()?.name.Text
                ?? (child.mapElement() is not null ? "map" : "data");
            Error(
                "TDC010", $"unknown child of <assert>: \"<{name}>\"",
                "<assert> holds nothing: its condition goes in that= or each=, its message in "
                + "says=.",
                child.Start.Line, child.Start.Column);
        }
    }

    /// <summary>What a walked name publishes about the walk: which element this is, first, last.</summary>
    private static IEnumerable<string> PositionNames(string eachName) =>
        new[] { "_item", "_first", "_last" }.Select(position => eachName + "." + position);

    /// <summary>
    /// The positions a condition on the walking tag itself may not read — unless a group around it
    /// walks the same name, whose positions are settled by then.
    /// </summary>
    private static HashSet<string>? OwnPositions(string eachName, OutputScope outer) =>
        eachName.Length == 0
            ? null
            : new HashSet<string>(
                PositionNames(eachName).Where(name => !outer.Names.Contains(name)),
                StringComparer.Ordinal);

    /// <summary><c>Gender == 'Mal'</c> — TDC216 with the word in quotes, on either side.</summary>
    /// <remarks>
    /// Quotes settle that a word is meant and not a column, so nothing has to be declared or not:
    /// only the values are asked. They are compared as the operator compares them — <c>==</c> reads
    /// <c>'01'</c> and <c>1</c> as one number, <c>===</c> does not. An empty pair of quotes asks
    /// whether the cell is blank, which <c>missing=</c> may make it.
    /// </remarks>
    private void CheckQuotedValue(Expr.Expr.Binary binary, int line, int column)
    {
        (Expr.Expr named, Expr.Expr literal) = binary.Left is Expr.Expr.Name
            ? (binary.Left, binary.Right)
            : (binary.Right, binary.Left);
        if (_scopedExpression
            || named is not Expr.Expr.Name name
            || literal is not Expr.Expr.Str { Value: { Length: > 0 } word }
            || !_finiteValues.TryGetValue(name.Value, out List<string>? values))
        {
            return;
        }

        Func<string, string> key = binary.Op.Length == 3 ? v => v : MatchKey.Of;
        if (values.Any(v => key(v) == key(word)))
        {
            return;
        }

        WarnNear(
            "TDC216",
            $"\"{name.Value}\" never produces \"{word}\", so this branch is taken on "
            + (binary.Op is "==" or "===" ? "no" : "every") + " row",
            $"\"{name.Value}\" produces: {string.Join(", ", values)}.",
            line, column, Diagnostic.ClosestMatch(word, values));
    }

    private static readonly Regex Quoted =
        new("^(?:'([^'\\\\]+)'|\"([^\"\\\\]+)\")$", RegexOptions.CultureInvariant);

    /// <summary>
    /// The text of <c>'North'</c> or <c>"North"</c> — null for a name, an empty pair of quotes or an
    /// escape.
    /// </summary>
    private static string? QuotedText(string text)
    {
        Match m = Quoted.Match(text);
        return !m.Success ? null : m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
    }
}
