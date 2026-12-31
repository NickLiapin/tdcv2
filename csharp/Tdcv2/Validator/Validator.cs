using System.Globalization;
using Tdcv2.Sequence;
using System.Text.RegularExpressions;
using Antlr4.Runtime;
using Antlr4.Runtime.Tree;
using Tdcv2.Date;
using Tdcv2.Distribution;
using Tdcv2.Errors;
using Tdcv2.Format;
using Tdcv2.Generators;
using Tdcv2.Output;
using Tdcv2.Packs;
using Tdcv2.Parser;

using Tdcv2.Expr;

namespace Tdcv2.Validation;

/// <summary>
/// Checks a config before it runs, and reports what is wrong by stable code.
/// </summary>
/// <remarks>
/// <para>
/// This exists because "the same config produces the same data everywhere" is only half a promise if
/// one implementation accepts what another refuses. A config that runs in C# and fails in TypeScript
/// is a portability bug even when no value was ever wrong.
/// </para>
/// <para>
/// The grammar is deliberately permissive — it lets any element nest anywhere — so every rule about
/// <em>where</em> a tag may live is owned here rather than by the parser. That keeps the grammar
/// shared and small while the rules stay readable.
/// </para>
/// <para>
/// Codes and their meanings come from the reference. Nothing is invented here: a rule that exists in
/// one implementation and not the other is exactly the divergence this file is meant to prevent.
/// </para>
/// </remarks>
public sealed partial class Validator
{
    /// <summary>The generator types in the order the reference lists them.</summary>
    private static readonly IReadOnlyList<string> GenTypeOrder = new[]
    {
        "text",
        "file",
        "template",
        "number",
        "regex",
        "advanced_regex",
        "symbol",
        "date",
        "increment",
        "decrement",
        "timeseries",
        "pattern",
        "http",
        "pool",
        "running",
        "stat",
        "formula",
    };

    /// <summary>The nine builtin template paths, in the order the reference lists them.</summary>
    internal static readonly IReadOnlyList<string> KnownTemplatePaths = new[]
    {
        "person.male.firstName",
        "person.female.firstName",
        "person.lastName",
        "person.male.diagnosis",
        "person.female.diagnosis",
        "person.gender",
        "person.b_day",
        "location.country",
        "date.range",
    };

    /// <summary>What may sit directly inside <c>&lt;tdc&gt;</c>.</summary>
    private static readonly IReadOnlySet<string> TdcChildren = Set("env", "block");

    /// <summary>
    /// What each closed tag reads.
    /// </summary>
    /// <remarks>
    /// An attribute a tag does not read is a request the config made and silently did not get, which
    /// is indistinguishable from a typo — and the data comes out looking fine either way.
    /// <c>comment</c> is accepted everywhere: it is documented as a note that never renders, and
    /// refusing it on a tag that happens not to list it would be a pointless trap.
    /// <para>
    /// Each list is in the reference's order, which is the order a near name is searched in.
    /// </para>
    /// </remarks>
    private static readonly IReadOnlyDictionary<string, string[]> ClosedTagAttributes =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["env"] = Of("count", "seed", "local", "inject", "mode", "engine", "comment"),
            ["sequence"] = Of("name", "parent", "uniq", "comment"),
            ["line"] = Of("if", "each", "comment"),
            ["group"] = Of("if", "each", "comment"),
            ["tdc"] = Of("version", "v", "regex_max_length", "comment"),
            ["mix"] = Of("name", "percent", "parent", "flag", "comment"),
            // `percent` is NOT here: a <switch> picks its case from `on=`, and <case>
            // requires `is=` (TDC137). The percentage short-form belongs to <mix>.
            ["switch"] = Of("name", "on", "comment"),
            ["case"] = Of("is", "if", "anomaly", "default", "comment"),
            ["map"] = Of("comment"),
            ["default"] = Of("comment"),
            ["data"] = Of("if", "pair", "name", "type", "comment"),
            ["pool"] = Of("name", "count", "per", "renew", "comment"),
            // A group wrapper says what must hold BETWEEN the sequences inside it; it has
            // no settings of its own. uniq="true" is an attribute of <sequence>, not of
            // <uniq> — writing it on the wrapper is a common slip and now says so.
            ["uniq"] = Of("comment"),

            // An assertion is its two attributes and nothing else.
            ["assert"] = Of("that", "each", "says", "comment"),
            ["distinct"] = Of("comment"),

            // A block and the fixtures hold lines and read nothing themselves.
            ["block"] = Of("comment"),
            ["before"] = Of("comment"),
            ["after"] = Of("comment"),
            ["before_block"] = Of("comment"),
            ["after_block"] = Of("comment"),
            ["delimiter_block"] = Of("comment"),
            ["before_line"] = Of("comment"),
            ["after_line"] = Of("comment"),
            ["delimiter_line"] = Of("comment"),
        };

    /// <summary>
    /// The tags that hold lines and read nothing themselves: a block and the fixtures.
    /// </summary>
    private static readonly IReadOnlySet<string> LineHolders = Set(
        "block", "before", "after", "before_block", "after_block", "delimiter_block",
        "before_line", "after_line", "delimiter_line");

    /// <summary>
    /// Where an attribute written on the wrong tag belongs, or null for a misspelling.
    /// </summary>
    private static string? MisplacedOn(string tag, string name) => name switch
    {
        "if" when LineHolders.Contains(tag) =>
            "if= belongs on a <line>: <line if=\"…\">. This tag only holds the lines.",
        "each" when LineHolders.Contains(tag) =>
            "each= belongs on a <line> or a <group> inside: <line each=\"…\">.",
        _ => Misplaced.GetValueOrDefault(tag + ":" + name),
    };

    /// <summary>Constructs that live at env level; inside a &lt;sequence&gt; they are simply misplaced.</summary>
    private static readonly IReadOnlySet<string> MisplacedInSequence =
        Set("mix", "switch", "case", "default", "map");

    /// <summary>
    /// The same, for a date measured from another column — keyed on <c>of=</c>, not on a type.
    /// </summary>
    /// <remarks>
    /// <c>percent=</c> is here and not in the map below because the other three are numbers and
    /// a quota over a derived number is a different argument; a date offset is a DATE, and a
    /// quota over "row N plus seven days" would have to invent which rows get the offset and
    /// which keep the original. Refused, like the rest.
    /// </remarks>
    private static readonly IReadOnlySet<string> OffsetWrappersNotRead =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "mask", "case", "missing", "missing_as", "missing_when", "repeat", "anomaly", "anomaly_factor",
            "percent",
        };

    /// <summary>The output wrappers a generator type does NOT put its value through.</summary>
    /// <remarks>
    /// <c>running</c> and <c>stat</c> are resolved before the formatting layer runs — they read
    /// a column that already exists and publish the number as it stands — so these sat on them
    /// doing nothing while <c>check</c> called the config valid. Refused rather than
    /// implemented: the interpolation filter runs where the value is PRINTED, so
    /// <c>${{Total|mask:x}}</c> works today.
    /// </remarks>
    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> WrappersNotRead =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["running"] = Set("mask", "case", "missing", "missing_as", "missing_when", "repeat", "anomaly", "anomaly_factor"),
            ["stat"] = Set("mask", "case", "missing", "missing_as", "missing_when", "repeat", "anomaly", "anomaly_factor"),
            // A formula is resolved in declaration order, before the formatting layer runs — the
            // place `running` and `stat` hold, so the same list. mask= left 483 as 483 and repeat=
            // produced one value while `check` called the config valid; the interpolation filter
            // runs where the value is PRINTED, so `${{Weight|mask:x}}` is the answer that exists.
            ["formula"] = Set("mask", "case", "missing", "missing_as", "missing_when", "repeat", "anomaly", "anomaly_factor"),
            // A pool reference hands the row a whole MEMBER from a table built before the run,
            // so there is no value of its own for the formatting layer to reach.
            ["pool"] = Set("mask", "case", "missing", "missing_as", "missing_when", "repeat", "anomaly", "anomaly_factor", "percent"),
        };

    /// <summary>
    /// Which generator types actually read a given attribute.
    /// </summary>
    /// <remarks>
    /// An attribute in <see cref="GenAttrs"/> is spelled correctly for SOME generator; this says
    /// whether it means anything for THIS one. Without it a <c>min=</c>/<c>max=</c> on a number and
    /// a <c>range=</c> on anything but a date pass silently and are dropped.
    /// </remarks>
    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> AttributeOwners =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            // A list to walk — or, on a date, a range walked instead of drawn.
            ["order"] = Set("text", "file", "date"),
            ["cycle"] = Set("text", "file", "date"),

            // How far each row moves. A counter's stride and a walked date range mean the same
            // thing in their own units, which is why they borrow one word.
            ["step"] = Set("date", "increment", "decrement"),
            ["weekdays"] = Set("date"),

            // The seasonal wave's highest row.
            ["peak_at"] = Set("timeseries"),

            // Where the characters come from.
            ["alphabet"] = Set("symbol"),

            // The external source and how to read it. `pattern` is here because a drawn curve is
            // loaded the same way — src="curve.svg", src="curve.png".
            // Only `pool` takes a filter: everywhere else there are no candidates
            // to narrow, and the row-level question is `if=`.
            ["filter"] = Set("pool"),
            ["src"] = Set("file", "http", "pattern"),
            ["column"] = Set("file"),
            ["header"] = Set("file"),
            ["delimiter"] = Set("file"),
            ["row"] = Set("file"),

            // The network generator's own knobs.
            ["in"] = Set("http"),
            ["on_error"] = Set("http"),
            ["timeout"] = Set("http"),
            ["batch"] = Set("http"),
            ["parallel"] = Set("http"),
            ["secret"] = Set("http"),

            // The drawn curve.
            ["points"] = Set("pattern"),
            ["upper"] = Set("pattern"),
            ["lower"] = Set("pattern"),
            ["y_range"] = Set("pattern"),
            ["fit"] = Set("pattern"),
            ["interp"] = Set("pattern"),
            ["spread"] = Set("pattern"),
            ["ink_threshold"] = Set("pattern"),

            // The synthetic series.
            // On a date, `of=` measures from a sibling instead of drawing, and `plus=` is the
            // distance.
            ["of"] = Set("running", "stat", "date"),
            ["plus"] = Set("date"),
            ["reset"] = Set("running"),
            ["op"] = Set("stat"),
            ["base"] = Set("timeseries", "running"),
            ["trend"] = Set("timeseries"),
            ["period"] = Set("timeseries"),
            ["amplitude"] = Set("timeseries"),
            ["noise"] = Set("timeseries"),
            ["noise_correlation"] = Set("timeseries"),

            // Zero-padding a numeric range.
            ["first_zero"] = Set("number"),

            // ── The date's own vocabulary ─────────────────────────────────────────────
            //
            // from=/to= are the trap that reopened this table. They are the natural words for
            // a numeric range, they are real attributes, and a number generator has never read
            // them: <gen type="number" from="1000" to="9999"/> produced 3 4 4 6 — four-digit
            // ids asked for, single digits produced, check calling the config valid.
            ["from"] = Set("date"),
            ["to"] = Set("date"),
            ["format"] = Set("date"),
            ["precision"] = Set("date"),

            // The birth window, read only where a birthday is drawn.
            ["oldest"] = Set("date"),
            ["youngest"] = Set("date"),

            // The language of month names, and which data packs an address is looked up in.
            // Anywhere else there is no text of the engine's own to translate.
            ["local"] = Set("date", "template"),

            // ── The shape of a drawn value ────────────────────────────────────────────
            //
            // length= on a text or a regex is the second-most natural thing to write and does
            // nothing: a text walks the list you gave it, and a regex is as long as its
            // pattern says.
            ["length"] = Set("number", "symbol"),
            ["include"] = Set("number", "symbol"),
            ["exclude"] = Set("number", "symbol"),

            // How many places the answer is printed to. Four generators produce a number they
            // may have to round; the rest produce text, which has no places.
            ["decimals"] = Set("number", "timeseries", "pattern", "stat", "formula", "file"),
            // How a file is READ, and how the distribution behind it is sampled.
            ["read"] = Set("file"),
            ["sample"] = Set("file"),
            // The shape of a repeat's LENGTHS — meaningless without `repeat=`, which the
            // validator checks separately.
            ["lengths"] = Set(
                "text", "number", "date", "regex", "advanced_regex", "symbol", "template", "file",
                "formula"),
            // The expression a formula evaluates. Only `formula` — `if=` and `filter=` hold one
            // too, but those are wrappers every type takes, not this one's own parameter.
            ["expr"] = Set("formula"),
            ["distribution"] = Set("number"),

            // The ceiling on what an unbounded pattern may expand to.
            ["regex_max_length"] = Set("regex", "advanced_regex"),

            // How a drawing is read — as a curve or as a density.
            ["mode"] = Set("pattern"),

            // A share of the generator's own list: the values of a text, the lengths of a number.
            // The shares of a <mix> stand on the <mix> itself, so no other type has a use for it.
            ["percent"] = Set("number", "text"),

            // The legacy two-date span, read by the date generator and by the `date.range` builtin
            // template. On a number it is the wrong word for value="10..99" — and silently gave
            // single digits.
            ["range"] = Set("date", "template"),
        };

    /// <summary>
    /// Parameters of the named distributions.
    /// </summary>
    /// <remarks>
    /// They shape the DRAW, so they mean nothing unless <c>distribution=</c> asked for one —
    /// <c>min="10" max="20"</c> on a plain number is the trap this catches. Gated on the attribute
    /// rather than on the type, because that is how the engine reads them.
    /// </remarks>
    private static readonly IReadOnlySet<string> DistributionParams = Set(
        "mean", "sd", "meanlog", "sdlog", "rate", "alpha", "xmin", "shape", "scale",
        "min", "max", "lambda", "beta", "s", "n");

    /// <summary>
    /// The two template paths no pack backs, and the parameters each reads.
    /// </summary>
    /// <remarks>
    /// A pack declares its own parameters and is judged against the registry; these two would
    /// otherwise be checked by nobody, and <c>oldst="30"</c> for <c>oldest</c> is the same silent
    /// failure <c>persent</c> used to be.
    /// </remarks>
    private static readonly IReadOnlyDictionary<string, string[]> BuiltinTemplateParams =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["person.b_day"] = Of("oldest", "youngest", "format", "precision"),
            ["date.range"] = Of("range", "format", "precision"),
        };

    /// <summary>
    /// What any <c>&lt;gen&gt;</c> takes regardless of what it generates — the wrappers the
    /// engine applies around the produced value.
    /// </summary>
    private static readonly string[] TemplateWrappers = Of(
        "name", "type", "value", "if", "comment", "case", "mask", "repeat", "separator",
        "accumulate", "distinct", "missing", "missing_as", "anomaly", "anomaly_factor",
        "anomaly_flag", "flag", "local", "count");

    private static readonly IReadOnlyDictionary<string, string> PlacementHints =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["gen"] = "A <gen> lives inside a <sequence> (or a <case> of a <mix>/<switch>).",
            ["mix"] = "A <mix> is a named env-level construct — declare it directly in <env> and "
                + "use ${{Name}}.",
            ["switch"] = "A <switch> is a named env-level construct — declare it directly in <env> "
                + "and use ${{Name}}.",
            ["case"] = "A <case> belongs inside a <mix> or a <switch>.",
            ["map"] = "A <map> belongs inside a <switch>.",
            ["default"] = "A <default> belongs inside a <switch>.",
            ["line"] = "A <line> belongs inside a <block> (or a before/after fixture).",
            ["group"] = "A <group> belongs inside a <block> or a fixture, around the <line>s it repeats.",
            ["sequence"] = "A <sequence> belongs directly inside <env>.",
            // A <data> has no value of its own: it JOINS the value of the thing around it.
            // Written where there is nothing to join — straight into <tdc>, <env>, <block> or
            // <pool> — it rendered nothing and said nothing.
            ["data"] = "A <data> joins the value of the <line>, <sequence> or <case> it sits in "
                + "— on its own there is nothing for it to join.",
        };

    /// <summary>The binary operators the evaluator implements. Anything else is refused, not ignored.</summary>
    private static readonly IReadOnlyList<string> SupportedBinaryOperators =
        new[]
        {
            "==", "!=", "===", "!==", "<", ">", "<=", ">=", "&&", "||", "+", "-", "*", "/",
            // Euclidean, matching <mod>: -3 % 2 is 1 here and -1 in C#'s own %.
            "%",
            // Set membership: `Country in [US, CA, MX]`.
            "in",
        };

    /// <summary>
    /// What an <c>if=</c> may call: the name, then the smallest and largest argument count
    /// (<c>int.MaxValue</c> for variadic).
    ///
    /// The exact ones are built from comparisons and the arithmetic IEEE-754 pins down. The
    /// transcendental ones are computed by TDC itself (<c>Tdcv2.Maths.TdcMath</c>) rather than by
    /// the host libm, which is what keeps five implementations on one double.
    /// </summary>
    private static readonly IReadOnlyList<(string Name, int Low, int High)> ExprFunctions =
        new[]
        {
            ("abs", 1, 1), ("acos", 1, 1), ("acosh", 1, 1), ("asin", 1, 1), ("asinh", 1, 1),
            ("at", 2, 2), ("atan", 1, 1), ("atan2", 2, 2), ("atanh", 1, 1), ("beta", 2, 2),
            ("cbrt", 1, 1),
            ("ceil", 1, 1), ("contains", 2, 2), ("cos", 1, 1), ("cosh", 1, 1), ("count", 1, 1),
            ("degrees", 1, 1), ("digamma", 1, 1), ("ends_with", 2, 2),
            ("erf", 1, 1), ("erfc", 1, 1), ("exp", 1, 1), ("expm1", 1, 1), ("floor", 1, 1),
            ("gamma", 1, 1), ("gauss", 3, 3), ("hash", 2, 2), ("noise", 3, 3), ("clamp", 3, 3), ("lerp", 3, 3), ("hypot", 2, 2),
            ("prev", 2, 2),
            ("is_empty", 1, 1), ("join", 2, 2), ("len", 1, 1), ("lgamma", 1, 1), ("log", 1, 1),
            ("log10", 1, 1), ("log1p", 1, 1),
            ("log2", 1, 1), ("lower", 1, 1), ("max", 1, int.MaxValue), ("mean", 1, 1),
            ("median", 1, 1), ("min", 1, int.MaxValue),
            ("pow", 2, 2), ("radians", 1, 1), ("round", 1, 1), ("sign", 1, 1), ("sin", 1, 1),
            ("sinh", 1, 1), ("split", 2, 2), ("sqrt", 1, 1), ("starts_with", 2, 2),
            ("stddev", 1, 1), ("sum", 1, 1), ("tan", 1, 1), ("tanh", 1, 1),
            ("trunc", 1, 1), ("upper", 1, 1), ("zeta", 1, 1),
        };

    private static readonly IReadOnlyList<string> ExprFunctionNames =
        new[]
        {
            "abs", "acos", "acosh", "asin", "asinh", "at", "atan", "atan2", "atanh", "beta",
            "cbrt", "ceil", "contains", "cos", "cosh", "count", "degrees", "digamma",
            "ends_with", "erf", "erfc",
            "clamp", "exp", "expm1", "floor", "gamma", "gauss", "hash", "hypot", "is_empty", "join",
            "noise",
            "len",
            "lerp", "lgamma", "prev",
            "log", "log10", "log1p", "log2", "lower", "max", "mean", "median", "min", "pow",
            "radians", "round", "sign",
            "sin", "sinh", "split", "sqrt", "starts_with", "stddev", "sum", "tan", "tanh",
            "trunc", "upper", "zeta",
        };

    /// <summary>
    /// Not available, and not typos either. Someone writing <c>besselj(_count)</c> knows what they
    /// meant, and "did you mean beta?" is worse than saying nothing. What is left is the
    /// mathematics a data generator has no business carrying.
    ///
    /// <para>Every name here has to be built and pinned to its bits in five languages before it
    /// can be offered, which is the only thing keeping it on this list.</para>
    /// </summary>
    private static readonly IReadOnlyList<string> PlannedExprFunctions =
        new[] { "airy", "besselj", "bessely", "elliptic_e", "elliptic_k", "polygamma" };

    /// <summary>
    /// The functions that hand back a list. <c>at</c> reads one, and nothing else does today;
    /// when a second joins, it goes here and the check stays put.
    /// </summary>
    private static readonly IReadOnlySet<string> ListReturningFunctions = Set("split");

    private static readonly IReadOnlyList<string> SupportedUnaryOperators = new[] { "!", "-", "+" };

    /// <summary>What may sit directly inside <c>&lt;env&gt;</c>.</summary>
    private static readonly IReadOnlySet<string> EnvChildren = Set(
        "sequence", "mix", "switch", "pool", "uniq", "distinct", "assert", "before", "after",
        "before_block",
        "after_block", "delimiter_block", "before_line", "after_line", "delimiter_line");

    /// <summary>
    /// What an <c>&lt;env&gt;</c>-level <c>&lt;uniq&gt;</c> / <c>&lt;distinct&gt;</c> may wrap.
    /// </summary>
    /// <remarks>
    /// Inside a <c>&lt;sequence&gt;</c> those two group the FIELDS of one record; at env level
    /// they group whole COLUMNS, so their members are declarations. There was no list here at
    /// all, so an invented tag inside a group was accepted in silence while the reference
    /// refused it — measured with <c>&lt;banana/&gt;</c>: TDC010 in TypeScript, nothing here.
    /// </remarks>
    private static readonly IReadOnlySet<string> EnvGroupChildren =
        Set("sequence", "mix", "switch");

    /// <summary>
    /// A template address this locale cannot resolve: real elsewhere (TDC217), or unknown
    /// (TDC071).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The path may be real and only missing DATA for this locale — some locale or country ships
    /// it. Said as its own code because "unknown template path" reads as a typo and sends the
    /// reader hunting for one that is not there. Judged as the reference judges it, over the
    /// addresses the packs answer to: a locale variant inherits from its base language at render
    /// time, so a path its base ships is no complaint.
    /// </para>
    /// <para>
    /// An unknown path is offered its neighbours: across the whole pack list the nearest string
    /// to <c>usa.geo.province</c> is <c>cuba.geo.province</c> — a real path, in the wrong
    /// country, and worse than no suggestion at all — so the namespace is searched first.
    /// </para>
    /// </remarks>
    private void UnresolvedTemplatePath(
        TDCParser.SelfClosingElementContext gen, string value, string path, string locale)
    {
        (int line, int column) = At(gen, "value");
        IReadOnlyCollection<string> addresses = _packs!.AddressList();
        IReadOnlyList<string> havers = LocalesHaving(_packs, path);
        bool known = KnownTemplatePaths.Contains(path) || addresses.Contains(path)
            || havers.Count > 0;
        if (known)
        {
            if (addresses.Contains(path) || havers.Count == 0
                || DataPacks.LocaleSteps(locale).Any(havers.Contains))
            {
                return;
            }

            Error(
                "TDC217",
                $"template path \"{value}\" has no data for locale \"{locale}\"",
                $"It exists in: {Candidates(havers, 6)}. "
                + "Set local=\"…\" on this <gen> or on <env>, or choose a path "
                + "your locale ships.", line, column);
            return;
        }

        List<string> candidates = CandidateTemplatePaths(addresses);
        int dot = path.LastIndexOf('.');
        List<string> siblings = dot <= 0
            ? new List<string>()
            : candidates
                .Where(c => c != path && c.StartsWith(path[..(dot + 1)], StringComparison.Ordinal))
                .OrderBy(c => c, StringComparer.Ordinal)
                .ToList();
        ErrorNear(
            "TDC071", $"unknown template path \"{value}\"",
            siblings.Count > 0
                ? $"Beside it: {Candidates(siblings, 6)}."
                : $"Known paths: {Candidates(KnownTemplatePaths, 6)}.",
            line, column,
            Diagnostic.ClosestMatch(path, siblings.Count > 0 ? siblings : candidates));
    }

    /// <summary>
    /// Every address a template may be written as: the canonical shapes, then each pack address
    /// both hard (<c>en.person.lastName</c>) and soft (<c>person.lastName</c>).
    /// </summary>
    private static List<string> CandidateTemplatePaths(IEnumerable<string> addresses)
    {
        var seen = new HashSet<string>(KnownTemplatePaths, StringComparer.Ordinal);
        var all = new List<string>(KnownTemplatePaths);
        foreach (string address in addresses)
        {
            if (seen.Add(address))
            {
                all.Add(address);
            }

            int dot = address.IndexOf('.', StringComparison.Ordinal);
            if (dot > 0 && seen.Add(address[(dot + 1)..]))
            {
                all.Add(address[(dot + 1)..]);
            }
        }

        return all;
    }

    /// <summary>
    /// The locales that ship this path, sorted — what the refusal offers instead of guessing.
    /// "The `en` pack ships it" was true and narrow: a path may live in eighty-six locales, and
    /// naming one told a reader to write local="en" when the locale they wanted was there all along.
    /// </summary>
    private static IReadOnlyList<string> LocalesHaving(DataPacks? packs, string path)
    {
        if (packs is null)
        {
            return Array.Empty<string>();
        }

        var found = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string address in packs.AddressList())
        {
            int dot = address.IndexOf('.', StringComparison.Ordinal);
            if (dot > 0 && address[(dot + 1)..] == path)
            {
                found.Add(address[..dot]);
            }
        }

        return found.ToList();
    }

    /// <summary>
    /// A list of allowed names, truncated the way the reference truncates every long one.
    ///
    /// Six then "… (N more)". Printed in full, a fifteen-name list buries the one the reader is
    /// scanning for, and each implementation cut it at a different place — or not at all.
    /// </summary>
    private static string Candidates(IEnumerable<string> names) =>
        Candidates(names.OrderBy(a => a, StringComparer.Ordinal), 6);

    /// <summary>
    /// The same, cut at a caller-chosen length and in the order GIVEN.
    ///
    /// Sorting is right for a set of tag names and wrong for a list whose order is the answer:
    /// the alphabets read general-first, and sorted they would open with <c>arabic.letters</c>
    /// on a list the refusal then cuts at eight.
    /// </summary>
    private static string Candidates(IEnumerable<string> names, int most)
    {
        List<string> all = names.ToList();
        return all.Count <= most
            ? string.Join(", ", all)
            : string.Join(", ", all.Take(most)) + $", … ({all.Count - most} more)";
    }

    /// <summary>
    /// Attributes whose refusal has a SENTENCE of its own, keyed <c>tag:attribute</c>.
    ///
    /// The generic complaint — check the spelling — is right about a typo and useless about a
    /// word written in the wrong place, which is what these are. <c>count=</c> on a
    /// <c>&lt;gen&gt;</c> is not a misspelling of anything; it is <c>&lt;env count=&gt;</c> or
    /// <c>repeat=</c>, and saying so is the difference between a reader fixing it and a reader
    /// hunting for a spelling that was never wrong.
    /// </summary>
    private static readonly Dictionary<string, string> Misplaced = new(StringComparer.Ordinal)
    {
        ["gen:parent"] =
            "parent= selects which rows a whole <sequence> or <mix> builds on; move it there. "
            + "A <gen> inside one is already filtered by it.",

        // Not a misplacement but the same failure: a word readers reach for that the language
        // spells differently. The nearest accepted string to `phase` is `case`, which sends
        // someone shifting a seasonal wave off to look at branching.
        ["gen:phase"] =
            "A seasonal wave is shifted with peak_at=, which names the ROW the wave peaks on, "
            + "counted from 0, rather than an angle: peak_at=\"181\" over period=\"365\" puts the "
            + "peak at the first of July.",

        // `count` belongs to <env> (rows in the run) and to <pool> (members in the table). On a
        // <gen> nothing reads it, and it looks exactly like a way to ask for several values —
        // which is `repeat=`.
        ["gen:count"] =
            "count= is the size of the run on <env> and the size of the table on <pool>. For "
            + "several values in ONE row use repeat=.",

        // `flag` names the ground-truth column of a <mix>. The nearest thing on a <gen> is
        // anomaly_flag=, and someone reaching for `flag` there wants it.
        ["gen:flag"] =
            "flag= names the branch-recording column of a <mix>. The <gen> equivalent is "
            + "anomaly_flag=, which records which rows were made outliers.",

        ["switch:percent"] =
            "percent= splits rows between the branches of a <mix>. A <switch> chooses its case "
            + "from the value of on=, so there is nothing here to split.",
    };

    /// <summary>The generic complaint, for an attribute with no sentence of its own.</summary>
    private const string UnknownGenAttr =
        "Check the spelling, or see the attributes reference for what a generator takes.";

    /// <summary>
    /// Everything a <c>&lt;gen&gt;</c> may carry, whatever its type.
    ///
    /// Eight names are deliberately ABSENT: <c>seed</c>, <c>engine</c>, <c>version</c> and
    /// <c>inject</c> belong to <c>&lt;env&gt;</c> or <c>&lt;tdc&gt;</c>, <c>uniq</c> to
    /// <c>&lt;sequence&gt;</c>, <c>is</c> to <c>&lt;case&gt;</c>, <c>on</c> to
    /// <c>&lt;switch&gt;</c>, <c>v</c> to <c>&lt;tdc&gt;</c>. This was one flat union of every
    /// attribute name in the language, so writing any of them on a <c>&lt;gen&gt;</c> passed in
    /// silence here while the reference refused it.
    ///
    /// In the reference's order, which is the order a near name is searched in: two candidates
    /// can tie on edit distance, and the FIRST one wins.
    /// </summary>
    private static readonly string[] GenAttrOrder =
    {
        "name", "type", "value", "if", "comment", "case", "mask", "order", "cycle", "repeat",
        "separator", "accumulate", "distinct", "of", "reset", "op", "plus", "missing",
        "missing_as", "missing_when", "anomaly", "anomaly_factor", "anomaly_flag", "local",
        "weight", "read", "sample", "expr", "lengths", "filter", "percent", "first_zero",
        "include", "exclude", "length", "decimals", "distribution", "regex_max_length",
        "alphabet", "format", "from", "to", "oldest", "youngest", "precision", "range", "step",
        "weekdays", "src", "column", "header", "delimiter", "row", "base", "trend", "period",
        "amplitude", "peak_at", "noise", "noise_correlation", "points", "upper", "lower",
        "y_range", "fit", "interp", "spread", "ink_threshold", "mode", "in", "on_error",
        "timeout", "secret", "batch", "parallel", "mean", "sd", "meanlog", "sdlog", "rate",
        "alpha", "xmin", "shape", "scale", "min", "max", "lambda", "beta", "s", "n",
    };

    /// <summary>The same names as a set, for asking whether one is among them.</summary>
    private static readonly IReadOnlySet<string> GenAttrs = Set(GenAttrOrder);

    private static readonly IReadOnlySet<string> GenTypes = Set(
        "text", "file", "template", "number", "regex", "advanced_regex", "symbol", "date",
        "increment", "decrement", "timeseries", "pattern", "http", "pool", "running",
        "stat", "formula");

    /// <summary>
    /// Template paths that are generators rather than pack files.
    /// </summary>
    /// <remarks>
    /// No pack is named after them, so looking them up on disk would report a missing address for
    /// the two paths that always work.
    /// </remarks>
    internal static readonly IReadOnlySet<string> BuiltinTemplatePaths =
        Set("person.b_day", "date.range");

    /// <summary>The document versions this runtime understands.</summary>
    private const string SupportedVersion = "0.1.0";

    private static readonly Regex Interpolation =
        new(@"\$\{\{([^}]+)}}", RegexOptions.Compiled);

    private static readonly Regex VersionText =
        new(@"^[0-9]+(?:\.[0-9]+)*$", RegexOptions.Compiled);

    private readonly List<Diagnostic> _diagnostics = new();
    private readonly string? _baseDir;
    private readonly DataPacks? _packs;
    private int _documentRegexMaxLength = RegexGen.DefaultMaxLength;
    private string _locale = "en";

    /// <summary>
    /// The run length from <c>&lt;env count="…"&gt;</c>. Needed by checks whose answer depends on
    /// SIZE rather than shape — a <c>uniq</c> column costs nothing at a hundred rows and gigabytes
    /// at ten million.
    /// </summary>
    private long _envCount;

    /// <summary><c>--count</c>, when the caller has one.</summary>
    /// <remarks>
    /// Several warnings are arithmetic over the count — a share that rounds to less than one
    /// record, a <c>uniq</c> column too wide to hold — and one computed over the declared value
    /// while the run uses another is describing a run that is not happening.
    /// </remarks>
    private long? _countOverride;

    /// <summary>The locale the caller asked for, which the config's own does not change.</summary>
    private readonly string? _localeOverride;

    /// <summary>Every sequence name the config declares — what an interpolation may refer to.</summary>
    private readonly HashSet<string> _declaredNames = new(StringComparer.Ordinal);

    /// <summary>
    /// Dotted field names in DECLARATION order — <c>P.zeta</c>, <c>P.alpha</c>, not sorted.
    ///
    /// <c>_declaredNames</c> is a HashSet, and a set has no order to lend a message. The
    /// reference lists a compound's fields the way the config writes them, so a reader matching
    /// the note against the &lt;sequence&gt; above reads down the same list.
    /// </summary>
    private readonly List<string> _declaredFields = new();

    /// <summary>
    /// Of those, the ones declared at the TOP level — which is what a <c>filter=</c> compares
    /// against. A pool's members share no namespace with the run's, so a pool holding an
    /// <c>id</c> must not collide with the run's <c>id</c>, nor look like an ambiguity.
    /// </summary>
    private readonly HashSet<string> _envNames = new(StringComparer.Ordinal);

    /// <summary>The sequences declared BEFORE the one being walked — see CheckRunning.</summary>
    private List<string> _declaredOrder = new();

    /// <summary>The sequence whose gens are being walked, or null outside one.</summary>
    /// <remarks>
    /// Only <c>prev()</c> needs it: a column reading its OWN past is the point of the function,
    /// and its own name is not "declared above" itself.
    /// </remarks>
    private string? _currentSequence;

    /// <summary>Field names per <c>&lt;pool&gt;</c>, and the sequences drawing a member.</summary>
    private readonly Dictionary<string, List<string>> _poolFields = new(StringComparer.Ordinal);

    /// <summary>Of those fields, the ones whose value list the config writes down — TDC225.</summary>
    private readonly Dictionary<string, Dictionary<string, List<string>>> _poolFieldValues =
        new(StringComparer.Ordinal);

    /// <summary>Every pool a <c>&lt;gen type="pool"&gt;</c> names, gathered before the walk.</summary>
    private readonly HashSet<string> _poolsRead = new(StringComparer.Ordinal);

    /// <summary>The pools a <c>&lt;line each="Pool"&gt;</c> prints, read as surely as a reference reads one.</summary>
    private HashSet<string> _eachPools = new(StringComparer.Ordinal);

    /// <summary>Every list by the path <c>${{…}}</c> names it with, and its separator — TDC312.</summary>
    private Dictionary<string, string> _listSeparators = new(StringComparer.Ordinal);

    /// <summary>
    /// The names the <c>&lt;line&gt;</c> being checked publishes — a walked pool's fields and the
    /// walked name's positions — and, while a deferred condition is checked, the names its line
    /// gave it. Both are whole paths whose root need not be a sequence: <c>Doctors.dept.id</c>.
    /// </summary>
    private HashSet<string> _lineNames = new(StringComparer.Ordinal);

    private HashSet<string> _expressionExtra = new(StringComparer.Ordinal);

    private readonly HashSet<string> _poolReferences = new(StringComparer.Ordinal);

    /// <summary>Per pool, those of its members that draw a member of another pool.</summary>
    private readonly Dictionary<string, HashSet<string>> _memberReferences = new(StringComparer.Ordinal);

    private readonly HashSet<TDCParser.OpenCloseElementContext> poolMemberNodes = new();

    /// <summary>
    /// The pools built again for every row (<c>per=</c>), by name: every field, and the fields that
    /// are a list on each member. Collected before the walk so every check sees them.
    /// </summary>
    private readonly Dictionary<string, RowPoolInfo> _rowPools = new(StringComparer.Ordinal);

    /// <summary>
    /// Each pool node, with the scope its members' expressions are checked against — filled when
    /// the walk leaves the pool, every name known.
    /// </summary>
    private readonly Dictionary<TDCParser.OpenCloseElementContext, List<string>> _poolScopes =
        new();

    /// <summary>The per-row pool nodes the walk has entered and not yet left.</summary>
    private readonly HashSet<TDCParser.OpenCloseElementContext> _rowPoolsOpen = new();

    /// <summary>For each per-row pool by name, the row's columns declared above it.</summary>
    private readonly Dictionary<string, List<string>> _rowPoolColumns = new(StringComparer.Ordinal);

    /// <summary>
    /// Every name that can hold a list — what a <c>repeat=</c> made, a per-row pool's field — which
    /// the list functions read as elements, so <c>at()</c> on one is not TDC260.
    /// </summary>
    private readonly HashSet<string> _listColumns = new(StringComparer.Ordinal);

    /// <summary>The columns that print dates, and whether they can be compared (TDC344).</summary>
    private Ordering _ordering = new();

    /// <summary>The row's view of one per-row pool.</summary>
    /// <param name="Fields">Every field, dotted ones included: <c>qty</c>, <c>product.sku</c>.</param>
    /// <param name="ListFields">Fields that can be a list on one member (<c>repeat=</c>) — a list of lists outside <c>each</c>.</param>
    /// <param name="Group">
    /// Shared by a group of rows (<c>per="Day"</c>, <c>renew=</c>) rather than built per row. Such
    /// a pool may be drawn from by a <c>&lt;gen type="pool"&gt;</c> below it, and has <c>_renewed</c>.
    /// </param>
    private sealed record RowPoolInfo(
        IReadOnlyList<string> Fields, IReadOnlySet<string> ListFields, bool Group);

    /// <summary>
    /// The lists a gen of the rows, or of the pool the walk is inside, can name: a date is measured
    /// from one cell, so <c>of=</c> on any of these is refused.
    /// </summary>
    private IReadOnlySet<string> _listsInReach = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// The lists among the columns of the rows, which is what <c>each=</c> may walk, in the order
    /// they are declared.
    /// </summary>
    private IReadOnlyList<string> _listsInRows = Array.Empty<string>();

    /// <summary>The columns with a list beside other text, which makes it a part of that text.</summary>
    private IReadOnlyList<string> _listsInText = Array.Empty<string>();

    /// <summary>
    /// Every <c>&lt;gen&gt;</c> carrying a <c>row=</c>, wherever it sits. A link is checked once
    /// the whole <c>&lt;env&gt;</c> has been walked because its members are free to live in
    /// different sequences — which is exactly the case a per-sequence check misses.
    /// </summary>
    private readonly List<RowLinks.Member> _rowLinkGens = new();

    /// <summary>The <c>&lt;pool&gt;</c> being walked, or null while the run's own columns are.</summary>
    private string? _walkedPoolName;

    /// <summary>
    /// <c>&lt;env inject="…"&gt;</c> names a marker other than <c>${{%}}</c>: a <c>${{…}}</c> in a
    /// <c>&lt;data&gt;</c> is then text to print, and nothing in it is a name to look up.
    /// </summary>
    private bool _customInject;

    /// <summary>
    /// Of the declared names, the compounds: every <c>&lt;gen&gt;</c> named, so the sequence is a
    /// group of fields and produces no value of its own — which is what <c>parent=</c> filters on.
    /// </summary>
    private readonly HashSet<string> _valuelessNames = new(StringComparer.Ordinal);

    /// <summary>
    /// Sequences whose produced values are plainly the list in their <c>value=</c>.
    /// </summary>
    /// <remarks>
    /// Which is what lets <c>if="Gender.Mail"</c> be caught: the dot on a plain sequence asks
    /// about a VALUE, and here the values are known. Only recorded where nothing rewrites them —
    /// see <see cref="FiniteTextValues"/>.
    /// </remarks>
    private readonly Dictionary<string, List<string>> _finiteValues = new(StringComparer.Ordinal);

    /// <summary>
    /// The same, for what a sequence DRAWS before <c>case=</c> or <c>mask=</c> reshapes the cell.
    /// <c>parent="Kind.alpha"</c> is a question about the draw.
    /// </summary>
    private readonly Dictionary<string, List<string>> _drawnValues = new(StringComparer.Ordinal);

    /// <summary>
    /// Every <c>if=</c> seen, where its complaint belongs in the report, and whether the builtins
    /// of an <c>each=</c> line are in scope.
    /// </summary>
    /// <remarks>
    /// The names cannot be checked as the walk passes: an expression may name a sequence declared
    /// BELOW it, and the run resolves that happily, so checking mid-walk would invent errors on
    /// configs that work.
    /// </remarks>
    private readonly List<(int At, string Expression, int Line, int Column, bool Each,
        List<string>? Scope, string? Extra,
        (HashSet<string> Names, List<string> Listed)? DeclaredAbove,
        HashSet<string>? Published, HashSet<string>? Withheld, string Attribute,
        HashSet<string>? Records, string? RowPool)>
        _pendingExpressions = new();

    /// <summary>
    /// Every <c>&lt;data&gt;</c> written inside a <c>&lt;case&gt;</c>, held back until every name is
    /// known: only then is a name declared BELOW the case told apart from one nobody declared.
    /// </summary>
    private readonly List<(int At, string Text, int Line, int Column, ReadAbove.Scope Scope)>
        _pendingCaseData = new();

    /// <summary>
    /// The names a deferred expression may see, where they are NOT the run's.
    /// </summary>
    /// <remarks>
    /// A <c>&lt;pool&gt;</c> member reads its own pool and nothing else: the table is built before
    /// any row exists, so a condition naming an env column is constant-false on every member. Null
    /// is every expression outside a pool.
    /// </remarks>
    private List<string>? _exprScope;

    /// <summary>
    /// The records a pool's members may read, for the expressions put aside inside it; filled when
    /// the walk leaves the pool, so that a condition on a member below is told so.
    /// </summary>
    private HashSet<string> _poolRecords = new(StringComparer.Ordinal);

    private HashSet<string>? RecordsInScope => _exprScope is null ? null : _poolRecords;

    /// <summary>
    /// The pools built in the row that read every column above them, and not the key of a group.
    /// </summary>
    private readonly HashSet<string> _rowReadingPools = new(StringComparer.Ordinal);

    /// <summary>The pool being walked, when it is one of those; null otherwise.</summary>
    private string? RowPoolHere =>
        _walkedPoolName is { } pool && _rowReadingPools.Contains(pool) ? pool : null;

    /// <summary>
    /// The columns of the run a member of a pool built in the row cannot see, as they are declared
    /// below the pool: named so, and not as names nobody declared.
    /// </summary>
    private HashSet<string> _belowPool = new(StringComparer.Ordinal);

    /// <summary>
    /// Which of the names not built yet the expression being checked was told about: once each.
    /// </summary>
    private readonly HashSet<string> _toldNotBuilt = new(StringComparer.Ordinal);

    /// <summary>
    /// The names declared ABOVE the expression being walked, when it is a condition that decides
    /// a column while that column is BUILT — <c>&lt;gen if=&gt;</c> and <c>missing_when=</c>.
    /// </summary>
    /// <remarks>
    /// Naming a column declared below it was answered differently by the two engines, and both
    /// answers were defensible: the in-memory engine has not built that column yet, so the
    /// condition is constant-false, while the lazy registry builds it on demand and the condition
    /// resolves for real. Measured over five rows from one seed, so the config is refused instead
    /// (TDC308) — the rule <c>&lt;switch on=&gt;</c> has always enforced. Null is a condition read
    /// once the row is finished (<c>&lt;data if=&gt;</c>, <c>&lt;line if=&gt;</c>,
    /// <c>&lt;assert that=&gt;</c>), where any column may be named.
    /// </remarks>
    private HashSet<string>? _declaredAbove;

    /// <summary>
    /// The same names as the hint lists them: in the order they are declared, as the reference
    /// keeps them — see <see cref="_declaredAboveOrder"/>. Null where <see cref="_declaredAbove"/>
    /// is.
    /// </summary>
    private List<string>? _declaredAboveListed;

    /// <summary>
    /// The names declared so far, in the order the reference declares them: a sequence's fields
    /// and anomaly flags, then the sequence, then what it publishes; a per-row pool's names where
    /// the pool closes.
    /// </summary>
    /// <remarks>
    /// The one list every "Declared above" hint reads — TDC308, and TDC240 for a formula, a
    /// running total, a stat and a date offset — what TDC240 checks a name against, and the row a
    /// per-row pool's members see where the pool opens. While a pool is walked its members are on
    /// it too, as they see each other; they leave it with the pool, since the run cannot read
    /// them by their bare names. Once the walk is done it holds every name the run declares, in
    /// order, which is what a "did you mean" picks from.
    /// </remarks>
    private readonly List<string> _declaredAboveOrder = new();

    /// <summary>The <c>&lt;pool&gt;</c> each pool member is declared in.</summary>
    private readonly Dictionary<TDCParser.OpenCloseElementContext, TDCParser.OpenCloseElementContext>
        _poolOfMember = new();

    private readonly Dictionary<TDCParser.OpenCloseElementContext, List<string>>
        _poolMemberScope = new();

    /// <summary>The row's columns the members of a pool with a lifetime may read; absent for a pool of the run.</summary>
    private readonly Dictionary<TDCParser.OpenCloseElementContext, List<string>> _poolSees = new();

    /// <summary>
    /// Which pool each member belongs to: a filter written on one reads that pool's fields.
    /// </summary>
    private readonly Dictionary<TDCParser.OpenCloseElementContext, string> _poolMemberPool = new();

    /// <summary>
    /// Each member's pool size, for what a uniq column INSIDE a pool costs; absent if malformed.
    /// </summary>
    private readonly Dictionary<TDCParser.OpenCloseElementContext, long> _poolMemberSize = new();

    /// <summary>
    /// Put an expression aside, together with the names it will be checked against.
    /// </summary>
    /// <remarks>
    /// The scope is taken HERE rather than at the end: by then a pool's members have left the walk,
    /// and checking one of their conditions against the run's names got it wrong in both directions
    /// — a sibling field read as undeclared, and an env column read as fine.
    /// </remarks>
    private void DeferExpression(
        string expression, int line, int column, bool each, string attribute = "if") =>
        _pendingExpressions.Add(
            (_diagnostics.Count, expression, line, column, each, _exprScope, null, null, null, null,
                attribute, RecordsInScope, RowPoolHere));

    /// <summary>The same, for a condition on an <c>each</c> line, with the names that line publishes.</summary>
    private void DeferLineExpression(
        string expression, int line, int column, bool each, HashSet<string> published,
        HashSet<string>? withheld = null) =>
        _pendingExpressions.Add(
            (_diagnostics.Count, expression, line, column, each, _exprScope, null, null, published,
                withheld, "if", RecordsInScope, RowPoolHere));

    /// <summary>
    /// The same, for a condition that decides a column while that column is BUILT.
    /// </summary>
    /// <remarks>
    /// It carries the names declared above it, because those are the only ones it can read — see
    /// <see cref="_declaredAbove"/> for the two answers the engines gave before this existed.
    /// Snapshotted rather than read at the end: <c>_declaredNames</c> keeps growing, and this
    /// sequence's own name is not on it yet, which is exactly the line the rule draws. Inside a
    /// pool those are its own members above this one and the columns of the row it may read.
    /// </remarks>
    private void DeferBuildCondition(
        string expression, int line, int column, string attribute, string? extra = null) =>
        _pendingExpressions.Add(
            (_diagnostics.Count, expression, line, column, false, _exprScope, extra,
                (new HashSet<string>(_declaredNames, StringComparer.Ordinal),
                    new List<string>(_declaredAboveOrder)),
                null, null, attribute, RecordsInScope, RowPoolHere));

    /// <summary>
    /// Every question about a <c>filter=</c> that waits for the names, and where its complaint
    /// belongs in the report.
    /// </summary>
    /// <remarks>
    /// Held back for the same reason an <c>if=</c> is: which of the names in it are columns, and
    /// what those columns draw, is known once the walk is done.
    /// </remarks>
    private readonly List<(int At, Func<Diagnostic?> Decide)> _pendingFilters = new();

    private Validator(
        string? baseDir, DataPacks? packs, long? countOverride, string? locale,
        string? defaultLocale)
    {
        _baseDir = baseDir;
        _packs = packs;
        _countOverride = countOverride;
        _localeOverride = locale;
        _locale = locale ?? defaultLocale ?? "en";
    }

    public static IReadOnlyList<Diagnostic> Validate(TDCParser.DocumentContext document) =>
        Validate(document, null, null);

    /// <param name="baseDir">Where a relative <c>src=</c> resolves from — the config file's own folder.</param>
    public static IReadOnlyList<Diagnostic> Validate(
        TDCParser.DocumentContext document, string? baseDir, DataPacks? packs) =>
        Validate(document, baseDir, packs, null);

    /// <summary>
    /// The same, plus the row count the run will ACTUALLY use when <c>--count</c> overrides the
    /// one in <c>&lt;env&gt;</c>.
    /// </summary>
    public static IReadOnlyList<Diagnostic> Validate(
        TDCParser.DocumentContext document, string? baseDir, DataPacks? packs, long? count) =>
        Validate(document, baseDir, packs, count, null, null);

    /// <summary>
    /// The same, plus the locale the run will use.
    /// </summary>
    /// <param name="locale">
    /// The locale the CALLER asked for — <c>--locale</c>, or the option of that name — which the run
    /// takes instead of <c>&lt;env local="…"&gt;</c>. Without it a config was checked against one
    /// language and rendered in another: refused for a name list the run would never open, or passed
    /// and then stopped at the first row.
    /// </param>
    /// <param name="defaultLocale">
    /// The project's own, from <c>tdcv2.config.json</c>, for a config that names none.
    /// </param>
    public static IReadOnlyList<Diagnostic> Validate(
        TDCParser.DocumentContext document, string? baseDir, DataPacks? packs, long? count,
        string? locale, string? defaultLocale)
    {
        var v = new Validator(baseDir, packs, count, locale, defaultLocale);
        v.Run(document);
        if (packs is null)
        {
            return v._diagnostics;
        }

        // What is wrong with the pack folders themselves: a file the scan read and could not place.
        var found = new List<Diagnostic>(v._diagnostics);
        found.AddRange(packs.HeaderWarnings());
        return found;
    }

    /// <summary>The folders a file source may name. Absent packs mean none were configured.</summary>
    private IReadOnlyList<string> DataRoots =>
        _packs?.DataRoots ?? Array.Empty<string>();

    private void Run(TDCParser.DocumentContext document)
    {
        TDCParser.OpenCloseElementContext? tdc = FindElement(document, "tdc");
        if (tdc is null)
        {
            // A point, not a span: the complaint is that the document begins without a <tdc>, so
            // whatever does begin there is not the thing being complained about.
            _diagnostics.Add(Diagnostic.ErrorAt(
                "TDC001", "document has no <tdc> root element",
                "Wrap your configuration in a single <tdc>…</tdc> root tag.", 1, 0));
            return;
        }

        CheckVersion(tdc);
        CheckRegexMaxLength(tdc);
        try
        {
            _documentRegexMaxLength =
                RegexGen.ParseMaxLength(Attributes(tdc.attr()).GetValueOrDefault("regex_max_length"));
        }
        catch (ArgumentException)
        {
            _documentRegexMaxLength = RegexGen.DefaultMaxLength;
        }

        CheckOneTdc(document, tdc);
        CheckOneEnvOneBlock(tdc);
        TDCParser.OpenCloseElementContext? env = FindElement(tdc.content(), "env");
        TDCParser.OpenCloseElementContext? block = FindElement(tdc.content(), "block");
        if (block is null)
        {
            Error(
                "TDC002", "<tdc> has no <block> child — nothing to render",
                "<block> describes the layout of each generated card. Add a <block>…</block> "
                + "inside <tdc>.",
                Line(tdc), Column(tdc));
        }

        CheckTdcChildren(tdc);

        // One pass over the whole document: an attribute the engine never reads is a silent
        // no-op, and a near-miss spelling produces plausible, wrong data.
        CheckAllUnknownAttrs(tdc.content().element(), insideCompute: false);
        CheckClosedTagAttrs("tdc", tdc.attr(), Line(tdc), Column(tdc));
        CheckEnvEngine(env);

        // Printed anywhere in the output: a lookup table printed once in <before> is read too.
        _eachPools = JsonLists.EachPools(block);
        foreach (TDCParser.ElementContext child in env?.content()?.element() ?? Array.Empty<TDCParser.ElementContext>())
        {
            if (child.openCloseElement() is { } fixture && FixtureTagNames.Contains(fixture.name.Text))
            {
                _eachPools.UnionWith(JsonLists.EachPools(fixture));
            }
        }
        _listSeparators = JsonLists.Separators(env);
        if (env is not null)
        {
            CheckEnv(env);
            CheckFixtures(env);
        }

        if (block is not null)
        {
            CheckBlock(block);
        }

        // Two second passes, pools before expressions. Both splice their complaints back at the
        // position the attribute was found, so the report still reads top to bottom; running the
        // pool pass first is what makes the two independent — an expression's recorded position is
        // relative to the walk, and re-splicing it after another pass has inserted would need that
        // pass's shifts as well.
        this.RunPendingFilters();

        // Now that every name is known, the expressions can be checked — and each complaint goes
        // back where its attribute was, so the report stays in source order.
        var pending = new List<(int At, string Expression, int Line, int Column, bool Each,
            List<string>? Scope, string? Extra,
            (HashSet<string> Names, List<string> Listed)? DeclaredAbove,
            HashSet<string>? Published, HashSet<string>? Withheld, string Attribute,
            HashSet<string>? Records, string? RowPool)>(_pendingExpressions);
        _pendingExpressions.Clear();
        int shift = 0;
        foreach ((int at, string expression, int line, int column, bool each,
            List<string>? scope, string? extra,
            (HashSet<string> Names, List<string> Listed)? above,
            HashSet<string>? published, HashSet<string>? withheld, string attribute,
            HashSet<string>? records, string? rowPool) in pending)
        {
            int before = _diagnostics.Count;
            // A pool member's names are its own, and so are the records among them. What a column
            // of the run produces is a question about the run.
            NameFacts? run = records is null ? null : KnownNames();
            if (records is not null)
            {
                KnowNames(new NameFacts(records, new(), new(), new()));
            }

            _belowPool = new HashSet<string>(
                rowPool is null
                    ? Array.Empty<string>()
                    : ReadAbove.ColumnsBeside(rowPool, _declaredAboveOrder),
                StringComparer.Ordinal);
            WithNames(new ReadAbove.Scope(Array.Empty<string>(), scope, null), () =>
            {
                // `extra` carries the one name the LANGUAGE provides for this expression — today
                // just `_value` inside `missing_when`. Added rather than substituted, so a condition
                // can still read the columns beside it.
                bool added = extra is not null && _declaredNames.Add(extra);

                // `extra` is provided by the language rather than declared, so it is never "below".
                if (above is null)
                {
                    _declaredAbove = null;
                    _declaredAboveListed = null;
                }
                else
                {
                    _declaredAbove = new HashSet<string>(above.Value.Names, StringComparer.Ordinal);
                    _declaredAboveListed = above.Value.Listed;
                    if (extra is not null)
                    {
                        _declaredAbove.Add(extra);
                    }
                }

                // What the line publishes joins the run's names for this one expression.
                var publishedAdded = new List<string>();
                foreach (string name in published ?? Enumerable.Empty<string>())
                {
                    if (_declaredNames.Add(name))
                    {
                        publishedAdded.Add(name);
                    }
                }

                _expressionExtra = published ?? new HashSet<string>(StringComparer.Ordinal);
                _expressionWithheld = withheld;
                _toldNotBuilt.Clear();
                CheckExpressionNames(expression, line, column, each, extra, attribute);
                _expressionWithheld = null;
                _expressionExtra = new HashSet<string>(StringComparer.Ordinal);
                foreach (string name in publishedAdded)
                {
                    _declaredNames.Remove(name);
                }

                _declaredAbove = null;
                _declaredAboveListed = null;
                if (added)
                {
                    _declaredNames.Remove(extra!);
                }
            });
            if (run is not null)
            {
                KnowNames(run);
            }

            var found = _diagnostics.GetRange(before, _diagnostics.Count - before);
            _diagnostics.RemoveRange(before, _diagnostics.Count - before);
            _diagnostics.InsertRange(at + shift, found);
            shift += found.Count;
        }

        this.RunPendingCaseData();

        // Last, over the whole document in order: an entity prints the same wherever a <data>
        // stands, so the pass does not care where that is.
        CheckDataEntities(tdc);

        // Asked of a config that is right in every other way: it reads the columns as the run does.
        if (env is not null && !Diagnostic.HasErrors(_diagnostics))
        {
            CheckUniqGroupsFit(document, env);
            string inject =
                Attributes(env.attr()).GetValueOrDefault("inject") ?? ConfigBuilder.DefaultInject;
            foreach (DistinctGroups.Problem p in DistinctGroups.Check(env, inject))
            {
                Warn("TDC345", p.Message, p.Hint, Line(p.Group), Column(p.Group));
            }
        }
    }

    /// <summary>The code a run takes back; <c>check</c> and an editor are where it is shown.</summary>
    public const string NoSeedCode = "TDC309";

    private static readonly System.Text.RegularExpressions.Regex Entity = new(
        "&(?:quot|lt|gt|amp|apos|#[0-9]+|#[xX][0-9a-fA-F]+);",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// An XML entity inside <c>&lt;data&gt;</c>: printed as written, because TDC expands none.
    /// </summary>
    /// <remarks>
    /// <c>&lt;data&gt;</c> holds raw text — quotes, angle brackets and ampersands all go in as they
    /// are — so an entity there is almost always the XML habit of the person writing it, and the
    /// output is not the JSON it was meant to be. A warning and not an error: a config that writes
    /// HTML may want <c>&amp;amp;</c> in its output and get exactly that. Only XML's own five and
    /// numeric references are looked for — the ones that habit produces. One warning per
    /// <c>&lt;data&gt;</c>, in document order, wherever it stands.
    /// </remarks>
    private void CheckDataEntities(Antlr4.Runtime.Tree.IParseTree node)
    {
        if (node is TDCParser.DataElementContext data)
        {
            string text = data is TDCParser.DataWithBodyContext body
                ? PairedData.Restore(body.dataContent().GetText())
                : "";
            var found = new List<string>();
            foreach (System.Text.RegularExpressions.Match m in Entity.Matches(text))
            {
                if (!found.Contains(m.Value))
                {
                    found.Add(m.Value);
                }
            }

            if (found.Count > 0)
            {
                Warn(
                    "TDC311",
                    string.Join(", ", found)
                    + " in <data> reaches the output as written — TDC expands no entities",
                    "Write the character itself — <data> takes \" < > & ' as they are, so &quot; is "
                    + "just \". If the entity is what the output should hold — HTML, say — leave it "
                    + "and ignore this.",
                    data.Start.Line, data.Start.Column);
            }
        }

        for (int i = 0; i < node.ChildCount; i++)
        {
            CheckDataEntities(node.GetChild(i));
        }
    }

    /// <summary>A stray tag at document level.</summary>
    /// <remarks>
    /// Two different mistakes, two different fixes — the same split every other container makes.
    /// A construct this language KNOWS is in the wrong place and needs moving (TDC013, with where
    /// it belongs); a tag nobody has heard of is a typo (TDC010). This walk used to call both
    /// unknown, so a <c>&lt;sequence&gt;</c> written at document level was reported as a tag that
    /// does not exist.
    /// </remarks>
    private void MisplacedAtTdc(string name, int line, int column)
    {
        string takes = $"Allowed inside <tdc>: {Candidates(TdcChildren)}.";
        if (PlacementHints.TryGetValue(name, out string? hint))
        {
            Error(
                "TDC013", $"<{name}> is not allowed directly inside <tdc>",
                $"{hint} {takes}", line, column);
        }
        else
        {
            ErrorNear(
                "TDC010", $"unknown child of <tdc>: \"<{name}>\"", takes, line, column,
                NearTag(name, TdcChildren));
        }
    }

    /// <summary>
    /// <c>&lt;tdc&gt;</c> holds <c>&lt;env&gt;</c> and <c>&lt;block&gt;</c>, and a self-closing
    /// spelling of either is refused rather than honoured in part.
    /// </summary>
    /// <remarks>
    /// <c>&lt;env count="3" seed="demo"/&gt;</c> parses, and then every attribute on it is
    /// discarded: the run silently falls back to a default count on a random seed. Half-honouring it
    /// is worse than refusing it.
    /// </remarks>
    private void CheckOneEnvOneBlock(TDCParser.OpenCloseElementContext tdc)
    {
        // Both containers are read by taking the FIRST of their kind, so a second one is dropped
        // whole — every sequence it declares, every line it lays out — and the run finishes
        // looking healthy while half the config produced nothing. The same silent discard TDC014
        // refuses for the self-closing spelling, one level up. Reported on the SECOND one: the
        // first is what runs, so the second is the surprise.
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (TDCParser.ElementContext child in tdc.content().element())
        {
            // The self-closing spelling counts too: `<env count="3"/>` after a full <env> is
            // still a second one, refused here on top of TDC014.
            IToken? start = child.openCloseElement()?.Start ?? child.selfClosingElement()?.Start;
            string? tag = child.openCloseElement()?.name.Text ?? child.selfClosingElement()?.name.Text;
            if (start is not null && tag is "env" or "block")
            {
                seen[tag] = seen.GetValueOrDefault(tag) + 1;
                if (seen[tag] > 1)
                {
                    Error(
                        "TDC270",
                        $"<tdc> holds more than one <{tag}> — only the first is read, and this "
                        + "one is discarded whole",
                        tag == "env"
                            ? "Every sequence declared here would be missing at render time. "
                              + "Move them into the first <env>."
                            : "Every line laid out here would be missing from the output. Move "
                              + "them into the first <block>, or use <line if=\"\u2026\"> to "
                              + "switch layouts per row.",
                        start.Line, start.Column);
                }
            }
        }
    }

    /// <summary>What may stand directly inside <c>&lt;tdc&gt;</c>, checked child by child.</summary>
    private void CheckTdcChildren(TDCParser.OpenCloseElementContext tdc)
    {
        foreach (TDCParser.ElementContext child in tdc.content().element())
        {
            if (child.mapElement() is { } map)
            {
                // A lookup table belongs to a <switch>; at the top it was passed over in silence.
                MisplacedAtTdc("map", map.Start.Line, map.Start.Column);
                continue;
            }

            TDCParser.SelfClosingElementContext self = child.selfClosingElement();
            if (self is not null)
            {
                string name = self.name.Text;
                if (name is "env" or "block")
                {
                    Error(
                        "TDC014",
                        $"<{name}/> cannot be self-closing — its attributes and children would be "
                        + "ignored",
                        $"Write <{name}> … </{name}>. A self-closing <{name}/> silently "
                        + "discards count, seed and everything inside.",
                        Line(self), Column(self));
                    continue;
                }

                MisplacedAtTdc(name, Line(self), Column(self));
                continue;
            }

            TDCParser.DataElementContext data = child.dataElement();
            if (data is not null)
            {
                // Its own node in the grammar, so this walk stepped over it in silence and the
                // text was dropped without a word.
                Error(
                    "TDC013", "<data> is not allowed directly inside <tdc>",
                    $"{PlacementHints["data"]} Allowed inside <tdc>: {Candidates(TdcChildren)}.",
                    data.Start.Line, data.Start.Column);
                continue;
            }

            TDCParser.OpenCloseElementContext open = child.openCloseElement();
            if (open is not null && !TdcChildren.Contains(open.name.Text))
            {
                MisplacedAtTdc(open.name.Text, Line(open), Column(open));
            }
        }
    }

    // ── document ─────────────────────────────────────────────────────────────────────────────

    private void CheckVersion(TDCParser.OpenCloseElementContext tdc)
    {
        IReadOnlyDictionary<string, string> attrs = Attributes(tdc.attr());
        string? versionAttr = attrs.GetValueOrDefault("version");
        string? shortAttr = attrs.GetValueOrDefault("v");

        if (versionAttr is not null && shortAttr is not null)
        {
            Error(
                "TDC003", "<tdc> declares both \"version\" and \"v\"",
                "Use one root version attribute. Prefer the canonical form: <tdc version=\"0.1.0\">.", Line(tdc), Column(tdc));
            return;
        }

        string? raw = versionAttr ?? shortAttr;
        if (raw is null)
        {
            return;
        }

        // Any dot-separated numeric version: "0.1", "0.1.0", "1.2.3". Insisting on exactly two
        // parts would reject the version this runtime itself declares.
        if (!VersionText.IsMatch(raw.Trimmed()))
        {
            (int line, int column) = At(tdc, versionAttr is not null ? "version" : "v");
            Error(
                "TDC004", $"invalid TDC document version \"{raw}\"",
                "Use dot-separated numeric versions, e.g. \"0.1\", \"0.1.0\", or \"1.2.3\".",
                line, column);
            return;
        }

        // A document from the future may use tags this runtime has never heard of, and rendering it
        // as best we can would produce data that is quietly missing whatever it did not understand.
        if (CompareVersions(raw, SupportedVersion) > 0)
        {
            (int line, int column) = At(tdc, versionAttr is not null ? "version" : "v");
            Error(
                "TDC005",
                $"TDC document version \"{raw}\" is newer than this runtime "
                + $"({SupportedVersion})",
                "Update TDC before processing this file; newer DSL features may not exist in "
                + "this runtime.", line, column);
        }
    }

    private static int CompareVersions(string a, string b)
    {
        string[] x = a.Split('.');
        string[] y = b.Split('.');
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            int xi = i < x.Length ? int.Parse(x[i]) : 0;
            int yi = i < y.Length ? int.Parse(y[i]) : 0;
            if (xi != yi)
            {
                return xi.CompareTo(yi);
            }
        }

        return 0;
    }

    private void CheckRegexMaxLength(TDCParser.OpenCloseElementContext tdc)
    {
        string? raw = Attributes(tdc.attr()).GetValueOrDefault("regex_max_length");
        if (raw is null)
        {
            return;
        }

        if (!int.TryParse(raw.Trimmed(), out int value) || value <= 0)
        {
            (int line, int column) = At(tdc, "regex_max_length");
            Error(
                "TDC096", $"regex_max_length must be a positive integer, got \"{raw}\"",
                "Use a positive integer, e.g. regex_max_length=\"64\".", line, column);
        }
    }

    // ── env ──────────────────────────────────────────────────────────────────────────────────

    // ── a share below one whole row ───────────────────────────────────────────────────────

    /// <summary>A <c>percent</c> share that asks for less than one whole row.</summary>
    /// <remarks>
    /// <c>percent</c> is an exact quota over the rows that reach it, not a chance rolled per row.
    /// Ten percent of a five-row subset asks for HALF a record, and half a record cannot be
    /// emitted — so the branch produces one or none and the seed alone decides which. The engine
    /// rounds and says nothing, which is how a column that came out empty reads as a config that
    /// was never written rather than one that rounded away.
    /// <para>
    /// The denominator is knowable for the shapes people write: <c>count</c> at the top of
    /// <c>&lt;env&gt;</c>, <c>count</c> × a parent's share, or <c>count</c> × the share a
    /// <c>&lt;switch&gt;</c> branch matches. Where the subject writes no shares of its own this
    /// stays SILENT — a check that guessed would fire on working configs and be turned off.
    /// </para>
    /// </remarks>
    private void CheckSmallShares(TDCParser.OpenCloseElementContext env)
    {
        if (_envCount <= 0)
        {
            return;
        }

        var shares = new Dictionary<string, Dictionary<string, double>>(StringComparer.Ordinal);
        foreach (TDCParser.OpenCloseElementContext child in OpenChildren(env))
        {
            switch (child.name.Text)
            {
                case "sequence":
                    this.ReadSequenceShares(child, shares);
                    break;
                case "mix":
                    this.ReportThin(
                        child, BranchCount(child),
                        this.RowsOf(Attributes(child.attr()).GetValueOrDefault("parent"), shares));
                    break;
                case "switch":
                    this.ReadSwitchShares(child, shares);
                    break;
                default:
                    break;
            }
        }
    }

    /// <summary>Record what a sequence's values are worth, and check its own share.</summary>
    private void ReadSequenceShares(
        TDCParser.OpenCloseElementContext seq,
        Dictionary<string, Dictionary<string, double>> shares)
    {
        IReadOnlyDictionary<string, string> seqAttrs = Attributes(seq.attr());
        double? rows = this.RowsOf(seqAttrs.GetValueOrDefault("parent"), shares);

        // A `<gen …/>` is SELF-CLOSING, and one written as `<gen …></gen>` is not. Both are the
        // sequence's generator, so both are collected.
        var gens = new List<Antlr4.Runtime.ParserRuleContext>();
        var genAttrs = new List<IReadOnlyDictionary<string, string>>();
        if (seq.content() is not null)
        {
            foreach (TDCParser.ElementContext c in seq.content().element())
            {
                TDCParser.SelfClosingElementContext self = c.selfClosingElement();
                TDCParser.OpenCloseElementContext open = c.openCloseElement();
                if (self is not null && self.name.Text == "gen")
                {
                    gens.Add(self);
                    genAttrs.Add(Attributes(self.attr()));
                }
                else if (open is not null && open.name.Text == "gen")
                {
                    gens.Add(open);
                    genAttrs.Add(Attributes(open.attr()));
                }
            }
        }

        if (gens.Count != 1)
        {
            return;
        }

        IReadOnlyDictionary<string, string> attrs = genAttrs[0];
        if (attrs.GetValueOrDefault("type") != "text")
        {
            return;
        }

        var values = new List<string>();
        foreach (string v in (attrs.GetValueOrDefault("value") ?? "").Split(','))
        {
            if (v.Trimmed().Length > 0)
            {
                values.Add(v.Trimmed());
            }
        }

        string? mask = attrs.GetValueOrDefault("percent");
        if (values.Count == 0 || mask is null)
        {
            return;
        }

        double[]? percents = SafeExpand(mask, values.Count);
        if (percents is null)
        {
            return;
        }

        string? name = seqAttrs.GetValueOrDefault("name");
        if (!string.IsNullOrEmpty(name) && rows is not null)
        {
            var table = new Dictionary<string, double>(StringComparer.Ordinal);
            for (int i = 0; i < values.Count; i++)
            {
                table[values[i]] = percents[i] / 100;
            }

            shares[name] = table;
        }

        this.ReportThinAttrs(attrs, gens[0], values.Count, rows);
    }

    /// <summary>Each <c>&lt;case is="X"&gt;</c>, with the rows that value takes.</summary>
    private void ReadSwitchShares(
        TDCParser.OpenCloseElementContext switchEl,
        Dictionary<string, Dictionary<string, double>> shares)
    {
        string? subject = Attributes(switchEl.attr()).GetValueOrDefault("on");
        if (subject is null || !shares.TryGetValue(subject, out Dictionary<string, double>? table))
        {
            return;
        }

        foreach (TDCParser.OpenCloseElementContext caseEl in OpenChildren(switchEl))
        {
            if (caseEl.name.Text != "case")
            {
                continue;
            }

            string? isValue = Attributes(caseEl.attr()).GetValueOrDefault("is");
            if (isValue is null)
            {
                continue;
            }

            // `is="US|CA"` matches either, so the branch takes both their shares.
            double fraction = 0;
            bool known = true;
            foreach (string key in isValue.Split('|'))
            {
                if (table.TryGetValue(key.Trimmed(), out double share))
                {
                    fraction += share;
                }
                else
                {
                    known = false;
                }
            }

            if (!known)
            {
                continue;
            }

            foreach (TDCParser.OpenCloseElementContext inner in OpenChildren(caseEl))
            {
                if (inner.name.Text == "mix")
                {
                    this.ReportThin(inner, BranchCount(inner), _envCount * fraction);
                }
            }
        }
    }

    /// <summary>How many <c>&lt;case&gt;</c> branches a <c>&lt;mix&gt;</c> holds.</summary>
    private static int BranchCount(TDCParser.OpenCloseElementContext mix)
    {
        int n = 0;
        foreach (TDCParser.OpenCloseElementContext c in OpenChildren(mix))
        {
            if (c.name.Text == "case")
            {
                n++;
            }
        }

        return n;
    }

    /// <summary>Rows reaching something with this <c>parent</c>, or null when unresolvable.</summary>
    private double? RowsOf(string? parent, Dictionary<string, Dictionary<string, double>> shares)
    {
        if (Whitespace.IsBlank(parent))
        {
            return _envCount;
        }

        int at = parent.IndexOf('.', StringComparison.Ordinal);
        if (at < 0)
        {
            return null;
        }

        return shares.TryGetValue(parent[..at], out Dictionary<string, double>? table)
            && table.TryGetValue(parent[(at + 1)..], out double share)
            ? _envCount * share
            : null;
    }

    /// <summary>The mask, or null when it does not parse — somebody else's diagnostic.</summary>
    private static double[]? SafeExpand(string mask, int values)
    {
        try
        {
            return PercentMask.Expand(mask, values);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void ReportThin(
        TDCParser.OpenCloseElementContext el, int branches, double? rows) =>
        this.ReportThinAttrs(Attributes(el.attr()), el, branches, rows);

    /// <summary>Report the smallest share that asks for less than a row, once per element.</summary>
    private void ReportThinAttrs(
        IReadOnlyDictionary<string, string> own, Antlr4.Runtime.ParserRuleContext el,
        int branches, double? rows)
    {
        if (rows is not > 0 || branches <= 0)
        {
            return;
        }

        string? mask = own.GetValueOrDefault("percent");
        if (mask is null)
        {
            return;
        }

        // `repeat=` plans the quota over ELEMENTS, not rows: three per row over four rows is
        // twelve draws, and `repeat="1..3"` does not even fix how many. Rows is the wrong
        // denominator here, so say nothing.
        if (!Whitespace.IsBlank(own.GetValueOrDefault("repeat")))
        {
            return;
        }

        double[]? percents = SafeExpand(mask, branches);
        if (percents is null)
        {
            return;
        }

        double? worst = null;
        foreach (double percent in percents)
        {
            if (percent <= 0)
            {
                continue; // a zero share asks for nothing on purpose
            }

            if (percent / 100 * rows.Value >= 1)
            {
                continue;
            }

            if (worst is null || percent < worst)
            {
                worst = percent;
            }
        }

        if (worst is null)
        {
            return;
        }

        this.Warn(
            "TDC251",
            $"percent=\"{TwoPlaces(worst.Value)}\" over {TwoPlaces(rows.Value)} rows asks for "
            + $"{TwoPlaces(worst.Value / 100 * rows.Value)} records — fewer than one, so the "
            + "seed decides how many appear",
            "Shares are exact in every full window of rows — 100 for whole-number percents — "
            + "and a shorter run is dealt evenly from that window. A share below one row may still "
            + "come out zero times or more than once. Raise the share, or raise count= to a whole "
            + "window.",
            el.Start.Line, el.Start.Column);
    }

    /// <summary>Every child that is an open-close tag, in source order.</summary>
    private static List<TDCParser.OpenCloseElementContext> OpenChildren(
        TDCParser.OpenCloseElementContext parent)
    {
        var out_ = new List<TDCParser.OpenCloseElementContext>();
        if (parent.content() is null)
        {
            return out_;
        }

        foreach (TDCParser.ElementContext c in parent.content().element())
        {
            TDCParser.OpenCloseElementContext el = c.openCloseElement();
            if (el is not null)
            {
                out_.Add(el);
            }
        }

        return out_;
    }

    /// <summary>Two decimals at most, and no trailing zeros — <c>0.5</c>, not <c>0.50</c>.</summary>
    private static string TwoPlaces(double value)
    {
        double rounded = Math.Round(value, 2, MidpointRounding.AwayFromZero);
        return rounded == Math.Truncate(rounded)
            ? ((long)rounded).ToString(CultureInfo.InvariantCulture)
            : rounded.ToString(CultureInfo.InvariantCulture);
    }

    private static string? NullIfBlank(string? text) =>
        Whitespace.IsBlank(text) ? null : text.Trimmed();

    private void CheckEnv(TDCParser.OpenCloseElementContext env)
    {
        IReadOnlyDictionary<string, string> envAttrs = Attributes(env.attr());
        // As written, because the run looks for ` de ` too.
        _locale = _localeOverride ?? envAttrs.GetValueOrDefault("local") ?? _locale;

        // `--count` decides what the run does, so it decides what the arithmetic checks are about.
        // The declared one still has to parse: an override does not excuse `count="x"`.
        int? declaredCount = envAttrs.GetValueOrDefault("count") is { } count
            ? ReadEnvCount(env, count)
            : null;
        _envCount = _countOverride ?? declaredCount ?? _envCount;
        _rows = _countOverride ?? declaredCount ?? DefaultCount;

        // The renderer splits on `(.+)%(.+)`, so the pattern needs a `%` with something on
        // BOTH sides. Counting the `%` alone let "%%" and "%x" through: they have one, they
        // cannot be split, and the renderer quietly stopped interpolating.
        // Several holes is the other half of the same defect: the renderer takes the
        // RIGHTMOST, so the rest survive as a literal `%` in the wrapper and the text would
        // have to carry one to match. inject="[%]-[%]" with <data>[Id]-[Id]</data> came out as
        // [Id]-[Id] in five implementations and was refused by none.
        string? inject = envAttrs.GetValueOrDefault("inject");
        _customInject = inject is not null && inject != Packs.PackBody.DefaultInject;
        if (_customInject)
        {
            _listSeparators.Clear();
        }

        if (inject is not null && Format.Interpolate.InjectFault(inject) is { } injectFault)
        {
            (int line, int column) = At(env, "inject");
            Error(
                "TDC021",
                injectFault,
                injectFault.Contains(" holes — ")
                    ? "A `%` is the hole where the sequence name goes, and there is one of them. The "
                        + "engine reads the rightmost, so the others stay as a literal `%` in the "
                        + "wrapper and your text would have to contain one to match. Write a single "
                        + "hole — inject=\"[%]\" — and repeat the name in the <data> instead: "
                        + "<data>[Id]-[Id]</data>. inject=\"%{%}%\" is fine, because only its middle "
                        + "`%` has text on both sides."
                    : "The `%` is where the sequence name goes, and it needs an opening and a closing "
                        + "part around it: inject=\"${{%}}\", inject=\"[%]\", inject=\"%{%}%\".",
                line, column);
        }

        // No seed=: a file that will not come out the same twice. A warning, because fresh data
        // every run is sometimes the point; a run with a seed from outside, or one that prints the
        // seed it drew, takes it back (see Tdc and the command line).
        // An empty one is no seed either.
        bool written = envAttrs.TryGetValue("seed", out string? seed);
        if (string.IsNullOrEmpty(seed))
        {
            Warn(
                NoSeedCode,
                $"<env> has {(written ? "an empty" : "no")} seed=, so every run draws a different file",
                "Add seed=\"…\" — any text will do — and this config gives the same bytes on every "
                + "run, in all five implementations. Leave it out only when fresh data each time is "
                + "the point.",
                env.name.Line, env.name.Column);
        }

        // A share below one whole row: its own pass, because the denominator of a <mix> in a
        // switch branch belongs to the switch and not to the walk that follows.
        this.CheckSmallShares(env);

        // Pools first, and only their shape: a reference may stand above the pool it names, and
        // complaining about an unknown field in that case would report the wrong problem.
        this.CollectPoolFields(env);
        this.CollectPoolFieldValues(env);
        this.CollectPoolReferences(env);
        IReadOnlyDictionary<string, IReadOnlyList<string>> poolLists = ListNames.OfPools(env);
        _listsInRows = ListNames.OfRows(env, poolLists).ToList();
        _listsInText = ListNames.InText(env).ToList();
        this.CollectRowPools(env, poolLists);
        this.CollectListColumns(env, poolLists);
        _ordering = new Ordering(env, _locale);
        _poolsRead.UnionWith(_eachPools);

        var names = new HashSet<string>(StringComparer.Ordinal);
        var declared = new List<string>();
        _declaredOrder = declared;
        _declaredAboveOrder.Clear();

        // A pool's members are ITS columns, not the run's. They see each other while the pool is
        // walked, and are gone afterwards: the run reads one by its pool — P.m, or a reference's
        // Ref.field — and a bare member name outside the pool names nothing.
        TDCParser.OpenCloseElementContext? walkedPool = null;
        var outside = (Declared: new List<string>(), Listed: new List<string>(),
            Fields: new List<string>(), Names: new HashSet<string>(StringComparer.Ordinal));

        // A pool's member names are unique within the pool, as the run's are within the run.
        HashSet<string>? poolNames = null;
        NameFacts? runFacts = null;
        void LeavePool()
        {
            // All that was declared by the time the walk is through: a condition on a member below
            // is told so, not that there is no such name.
            if (walkedPool is not null)
            {
                Put(_poolScopes[walkedPool], _declaredAboveOrder);
            }

            Put(declared, outside.Declared);
            Put(_declaredAboveOrder, outside.Listed);
            Put(_declaredFields, outside.Fields);
            _declaredNames.Clear();
            _declaredNames.UnionWith(outside.Names);
            walkedPool = null;
            _walkedPoolName = null;
            _listsInReach = ListNames.InReach(env, poolLists, null, true);
        }

        _listsInReach = ListNames.InReach(env, poolLists, null, true);

        // What a member may not read is put away for the walk rather than left in sight. A formula,
        // a <switch on=>, an of=, a parent= and a <compute> all ask these lists what is declared,
        // so expr="Price + 1" naming a column no member can see was a valid config — and the run
        // read the name as a word and printed `Price1`. Only if= was ever told the difference.
        void EnterPool(TDCParser.OpenCloseElementContext pool)
        {
            outside = (
                new List<string>(declared),
                new List<string>(_declaredAboveOrder),
                new List<string>(_declaredFields),
                new HashSet<string>(_declaredNames, StringComparer.Ordinal));
            List<string> visible = _poolSees.GetValueOrDefault(pool) ?? new List<string>();
            declared.RemoveAll(name => !visible.Contains(name));
            Put(_declaredAboveOrder, visible);
            _declaredFields.RemoveAll(name => !visible.Contains(name));
            _declaredNames.IntersectWith(visible);
            walkedPool = pool;
            IReadOnlyDictionary<string, string> poolAttrs = Attributes(pool.attr());
            _walkedPoolName = (poolAttrs.GetValueOrDefault("name") ?? "").Trimmed();
            _memberReferences[_walkedPoolName] = new HashSet<string>(StringComparer.Ordinal);
            _listsInReach = ListNames.InReach(
                env, poolLists, _walkedPoolName,
                Model.RowPoolCount.DeclaresLifetime(poolAttrs));
        }

        static void Put(List<string> list, List<string> names)
        {
            list.Clear();
            list.AddRange(names);
        }

        // The children of <env> that declare nothing are judged as the walk passes them, so the
        // report reads in the order the file does.
        TDCParser.ElementContext[] envChildren = env.content().element();
        int reached = 0;
        void Reach(int upTo)
        {
            List<string>? scope = _exprScope;
            _exprScope = null;
            for (; reached <= upTo && reached < envChildren.Length; reached++)
            {
                this.CheckEnvChild(envChildren[reached]);
            }

            _exprScope = scope;
        }

        foreach (TDCParser.OpenCloseElementContext open in Declarations(env))
        {
            string tag = open.name.Text;
            TDCParser.OpenCloseElementContext? memberOf = _poolOfMember.GetValueOrDefault(open);
            if (walkedPool is not null && memberOf != walkedPool)
            {
                LeavePool();
            }

            Reach(_envChildOf[open]);
            if (tag is "uniq" or "distinct")
            {
                _diagnostics.AddRange(_groupHead[open]);
                continue;
            }

            if (_memberHead.TryGetValue(open, out List<Diagnostic>? memberHead))
            {
                _diagnostics.AddRange(memberHead);
            }

            if (memberOf is not null && walkedPool is null)
            {
                poolNames = new HashSet<string>(StringComparer.Ordinal);
                EnterPool(memberOf);
            }

            // A pool stands in the list twice, before its members and after them. A per-row one is
            // built inside the row, so what is declared above it is known only here.
            if (tag == "pool")
            {
                bool opens = _poolsEntered.Add(open);
                bool perRow = Model.RowPoolCount.DeclaresLifetime(Attributes(open.attr()));
                if (opens)
                {
                    runFacts = KnownNames();
                    _poolRecords = new HashSet<string>(StringComparer.Ordinal);
                }
                else
                {
                    _poolRecords.UnionWith(_valuelessNames);
                    KnowNames(runFacts!);
                }

                if (perRow)
                {
                    this.RowPoolBoundary(env, open, declared);
                }
                else if (opens)
                {
                    KnowNames(NameFacts.None);
                }

                _diagnostics.AddRange(opens ? _poolHead[open] : _poolTail[open]);
                continue;
            }

            int declaredBefore = declared.Count;

            // Every expression deferred while this declaration is walked is a pool member's or the
            // run's, and the two see different names.
            _exprScope = this._poolMemberScope.GetValueOrDefault(open);
            IReadOnlyDictionary<string, string> attrs = Attributes(open.attr());
            string? name = attrs.GetValueOrDefault("name");
            if (Whitespace.IsBlank(name))
            {
                Error(
                    "TDC030", $"<{tag}> is missing a required \"name\" attribute",
                    $"Every {tag} needs a unique name for interpolation, e.g. <{tag} name=\"Gender\">.",
                    Line(open), Column(open));
            }
            else if (this.poolMemberNodes.Contains(open)
                ? poolNames is not null && !poolNames.Add(name)
                : !names.Add(name))
            {
                // A second declaration first, whatever the name is: `_mine` written twice is a
                // duplicate before it is a reserved prefix, as in the reference.
                (int line, int column) = At(open, "name");
                Error(
                    "TDC032", $"duplicate sequence name \"{name}\"",
                    "Each <sequence>/<mix> must declare a unique name; rename or remove the duplicate.",
                    line, column);
            }
            else if (Checks.IsBuiltin(name))
            {
                (int line, int column) = At(open, "name");
                Error(
                    "TDC033", $"sequence name \"{name}\" collides with a builtin",
                    "Builtins: " + string.Join(", ", Checks.Builtins.OrderBy(b => b, StringComparer.Ordinal))
                    + ". Pick a different name.",
                    line, column);
            }
            else if (name.StartsWith('_'))
            {
                // The leading underscore is the engine's namespace. Letting a config into it means a
                // future builtin would silently shadow somebody's column.
                (int line, int column) = At(open, "name");
                Error(
                    "TDC031", $"sequence name \"{name}\" starts with \"_\" — reserved for builtins",
                    "Builtin names: _count, _first, _item, _item_id, _last, _total. User sequences should avoid the leading underscore.", line, column);
            }

            // Declaration order decides who can filter whom: a parent must already exist, because
            // the rows it selects are what the child is built over.
            // Read as written, as the reference does: parent="" names nothing (TDC034), and
            // parent=" " names a sequence called " ", which no config declares (TDC035).
            string? parent = attrs.GetValueOrDefault("parent");
            if (parent is not null)
            {
                int dot = parent.IndexOf('.');
                string parentName = dot < 0 ? parent : parent[..dot];
                // The row builtins are values every row has, so a parent may name them too.
                bool known = Known(parentName);
                // `parent="Gender."` asks for a row whose Gender is nothing at all, which no row
                // is: the column came out blank from top to bottom. A dot promises a value.
                if (parentName.Length == 0 || dot == parent.Length - 1)
                {
                    (int line, int column) = At(open, "parent");
                    Error(
                        "TDC034", $"invalid parent reference \"{parent}\"",
                        "Syntax: parent=\"ParentName\" or parent=\"ParentName.Value\".",
                        line, column);
                }
                else if (!known)
                {
                    (int line, int column) = At(open, "parent");
                    ErrorNear(
                        "TDC035",
                        $"parent sequence \"{parentName}\" is not declared before this sequence",
                        "Parent sequences must be declared earlier in the same <env>. Forward references and cycles are not supported.",
                        line, column,
                        Diagnostic.ClosestMatch(
                            parentName, _declaredAboveOrder.Concat(Checks.RowBuiltinOrder)));
                }
                else
                {
                    // parent="Gender.Male" where Gender produces M and F: active on no row. The
                    // same warning, in the same words, as if="Gender.Male" gets. A parent written
                    // with case="upper" is compared by what it drew, so the printed spelling lands
                    // here too.
                    string wanted = dot < 0 ? "" : parent[(dot + 1)..];
                    if (wanted.Length > 0
                        && _drawnValues.TryGetValue(parentName, out List<string>? parentValues)
                        && !parentValues.Contains(wanted, StringComparer.Ordinal))
                    {
                        (int line, int column) = At(open, "parent");
                        string listed = string.Join(", ", parentValues);
                        WarnNear(
                            "TDC216",
                            $"\"{parentName}\" never produces \"{wanted}\", so this sequence is "
                            + "drawn on no row",
                            _finiteValues.ContainsKey(parentName)
                                ? $"\"{parentName}\" produces: {listed}."
                                : $"\"{parentName}\" draws: {listed}. parent= compares the value "
                                    + "drawn, before case= or mask= changes how it prints.",
                            line, column, Diagnostic.ClosestMatch(wanted, parentValues));
                    }

                    CheckParentOnWholeColumn(open, parent);
                }

                if (parentName.Length > 0 && dot != parent.Length - 1 && known
                    && _valuelessNames.Contains(parentName))
                {
                    // A parent selects rows by the VALUE it produced. A compound is a group of
                    // fields and produces none, so no row can ever match — the run used to
                    // discover that and report the parent as unknown, sending the reader after a
                    // name that is declared right above.
                    (int line, int column) = At(open, "parent");
                    Error(
                        "TDC214",
                        $"compound sequence \"{parentName}\" has no value of its own to filter on",
                        "A parent is chosen by the value it produced, e.g. parent=\"Gender.Male\". "
                        + $"\"{parentName}\" is a group of fields and produces none — name one of "
                        + "its fields, or a sequence that has a single value.",
                        line, column);
                }
            }

            switch (tag)
            {
                case "switch":
                    CheckSwitch(open, true);
                    break;
                case "mix":
                    CheckMix(open);
                    break;
                case "sequence":
                    CheckBooleanAttr(open.attr(), "uniq");
                    // Size, not shape: what this column will COST at this run length.
                    CheckUniqMemory(open, name);
                    CheckSequenceBody(open, name);
                    break;
            }

            // A sequence's gens. A <mix> or <switch> judges its own as its branches are walked
            // (CheckCaseBody), in the order the reference reports them.
            string? shape = tag == "sequence" ? SequenceShape(open) : null;
            if (shape is not null)
            {
                _currentSequence = name;

                // A sequence's fields are declared as the reference declares them, so a condition
                // put aside on the way sees what it would see there. A body with no <gen> to check
                // has none at all: a constant beside nothing but unknown tags is not a field of a
                // name that holds no value. A conditional body declares its constants before its
                // branches are walked; any other body declares each named gen once it is checked,
                // then its constants.
                string? owner = !Whitespace.IsBlank(name) && HasSequenceGen(open) ? name : null;
                if (owner is not null && shape == "conditional")
                {
                    DeclareConstantFields(open, owner, intoDistinct: false);
                }

                // The field names seen so far, for a body whose named gens are fields: a duplicate
                // is reported where it stands, after the errors of the fields before it.
                _fieldsSeen = shape != "conditional"
                    ? new HashSet<string>(StringComparer.Ordinal)
                    : null;
                _fieldsOf = name;
                _fieldOwner = shape != "conditional" ? owner : null;
                _fieldsRead.Clear();
                foreach (TDCParser.ElementContext inner in open.content().element())
                {
                    CheckGensIn(inner, shape);
                }

                _fieldOwner = null;
                foreach (string field in _fieldsRead)
                {
                    DeclareBodyName(field, field: true);
                }

                CheckWalkIsLongEnough(open);
                if (owner is not null && shape != "conditional")
                {
                    DeclareConstantFields(open, owner, intoDistinct: true);
                }

                _fieldsSeen = null;
                _currentSequence = null;
            }

            // A conditional sequence's uniq= refusal follows its branches' own checks, as the
            // reference reports them: what is wrong with a branch first, then the promise the
            // sequence cannot keep.
            if (shape == "conditional")
            {
                UniqUnsupported(
                    open, name,
                    "its value is picked per row from <gen if=\"…\"> branches rather than drawn as one pool, so it cannot promise uniqueness");
            }

            if (!Whitespace.IsBlank(name))
            {
                declared.Add(name);
                _declaredNames.Add(name);
                if (this.poolMemberNodes.Contains(open))
                {
                    // A reference inside a pool is checked like one at the top level — it was
                    // skipped entirely: no TDC224, TDC226, TDC232 or TDC225 inside a pool — and
                    // its fields are names the pool's own members may read, such as the subject
                    // of a <switch on="payer.payer_no">.
                    foreach (string drawn in this.CheckPoolReferences(
                                 open, this._poolMemberPool.GetValueOrDefault(open)))
                    {
                        // A record, not a value, for as long as the pool is walked: its own
                        // members read it by a field.
                        _valuelessNames.Add(name);
                        foreach (string field in _poolFields[drawn])
                        {
                            _declaredNames.Add($"{name}.{field}");
                            _declaredFields.Add($"{name}.{field}");
                            _declaredOrder.Add($"{name}.{field}");
                        }

                        _valuelessNames.Add(name);
                        _memberReferences[_walkedPoolName!].Add(name);
                    }
                }

                if (!this.poolMemberNodes.Contains(open))
                {
                    _envNames.Add(name);
                    this.RegisterPoolReference(open, name);

                    // A pool reference draws no column of its own — it hands the row a whole
                    // member from a table built before the run — so there is nothing to take
                    // without replacement.
                    bool drawsPool = open.content().element()
                        .Select(GenNodeOf)
                        .Any(gn => gn is not null
                            && Attributes(gn.Attrs).GetValueOrDefault("type") == "pool");
                    if (drawsPool)
                    {
                        this.UniqUnsupported(
                            open, name,
                            "it draws a whole member from a <pool> rather than a column of its own, so there is nothing to draw without replacement \u2014 put uniq= on a <sequence> inside the <pool> to make the members distinct");
                    }
                }
                foreach (string key in new[] { "flag", "anomaly_flag" })
                {
                    string? extra = attrs.GetValueOrDefault(key);
                    if (!Whitespace.IsBlank(extra))
                    {
                        _declaredNames.Add(extra);
                        // A <mix>'s flag is a sequence in its own right, as in the reference:
                        // parent=, of= and a formula may name it. It used to be visible to an if=
                        // alone (TDC035 / TDC240 here).
                        if (key == "flag" && tag == "mix" && !declared.Contains(extra))
                        {
                            declared.Add(extra);
                        }
                    }
                }
            }

            // The reference's order: a sequence's fields and flags first (declared as its body was
            // walked), then the sequence itself and what it publishes. A pool member's names leave
            // again with its pool.
            _declaredAboveOrder.AddRange(declared.Skip(declaredBefore));
        }

        if (walkedPool is not null)
        {
            LeavePool();
        }

        Reach(int.MaxValue - 1);

        // Once, at the end: a row= link is free to span sequences, so its members are only all in
        // view now.
        foreach (RowLinks.Problem p in RowLinks.Check(_rowLinkGens))
        {
            (int line, int column) = At(p.Gen, p.Attr);
            Error(p.Code, p.Message, p.Hint, line, column);
        }

        _exprScope = null;
    }

    /// <summary>
    /// What the walk knows of the names so far: which are records, which values they take.
    /// </summary>
    /// <remarks>
    /// It is kept under the name, and a pool's names are its own. Past the pool, <c>color</c> drawn
    /// from "red,blue" inside it refused <c>parent="color.3"</c> on the run's own <c>color</c>.
    /// </remarks>
    private sealed record NameFacts(
        HashSet<string> Records,
        HashSet<string> References,
        Dictionary<string, List<string>> Finite,
        Dictionary<string, List<string>> Drawn)
    {
        public static readonly NameFacts None = new(new(), new(), new(), new());
    }

    private NameFacts KnownNames() =>
        new(new(_valuelessNames), new(_poolReferences), new(_finiteValues), new(_drawnValues));

    /// <summary>Puts <see cref="NameFacts"/> in force, as a pool begins and when it ends.</summary>
    private void KnowNames(NameFacts facts)
    {
        _valuelessNames.Clear();
        _valuelessNames.UnionWith(facts.Records);
        _poolReferences.Clear();
        _poolReferences.UnionWith(facts.References);
        _finiteValues.Clear();
        _drawnValues.Clear();
        foreach ((string name, List<string> values) in facts.Finite)
        {
            _finiteValues[name] = values;
        }

        foreach ((string name, List<string> values) in facts.Drawn)
        {
            _drawnValues[name] = values;
        }
    }

    /// <summary>Field names per pool, gathered before the members are walked.</summary>
    private void CollectPoolFields(TDCParser.OpenCloseElementContext env)
    {
        foreach (TDCParser.ElementContext child in env.content().element())
        {
            TDCParser.OpenCloseElementContext open = child.openCloseElement();
            if (open is null || open.name.Text != "pool")
            {
                continue;
            }

            string? name = Attributes(open.attr()).GetValueOrDefault("name");
            if (Whitespace.IsBlank(name))
            {
                continue;
            }

            var fields = new List<string>();
            foreach (TDCParser.ElementContext member in open.content().element())
            {
                TDCParser.OpenCloseElementContext inner = member.openCloseElement();
                if (inner is null)
                {
                    continue;
                }

                if (inner.name.Text is "sequence" or "mix" or "switch")
                {
                    this.AddMemberFields(fields, inner);
                }
                else if (inner.name.Text is "uniq" or "distinct")
                {
                    foreach (TDCParser.ElementContext w in inner.content().element())
                    {
                        TDCParser.OpenCloseElementContext wrapped = w.openCloseElement();
                        if (wrapped is not null)
                        {
                            this.AddMemberFields(fields, wrapped);
                        }
                    }
                }
            }

            _poolFields[name] = fields;
        }
    }

    /// <summary>
    /// The values each pool field can hold, where the config says them outright.
    /// </summary>
    /// <remarks>
    /// A member whose body is one unnamed <c>&lt;gen type="text" value="A,B"&gt;</c> produces
    /// nothing but <c>A</c> and <c>B</c>, so the set recorded here is a SUPERSET of what the built
    /// pool will hold — a pool of two members drawn from three values holds at most two of them.
    /// That direction is what TDC225 needs: a value outside the superset can match no member,
    /// whatever the draw turns out to be.
    /// </remarks>
    private void CollectPoolFieldValues(TDCParser.OpenCloseElementContext env)
    {
        foreach (TDCParser.ElementContext child in env.content().element())
        {
            TDCParser.OpenCloseElementContext open = child.openCloseElement();
            if (open is null || open.name.Text != "pool")
            {
                continue;
            }

            string? name = Attributes(open.attr()).GetValueOrDefault("name");
            if (Whitespace.IsBlank(name))
            {
                continue;
            }

            var fields = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (TDCParser.OpenCloseElementContext member in PoolMemberNodesOf(open))
            {
                string? field = Attributes(member.attr()).GetValueOrDefault("name");
                if (Whitespace.IsBlank(field))
                {
                    continue;
                }

                List<string>? values = LiteralTextValues(member);
                if (values is not null)
                {
                    fields[field] = values;
                }
            }

            _poolFieldValues[name] = fields;
        }
    }

    /// <summary>Every declaration inside a pool, flattened out of any group wrapper.</summary>
    private static List<TDCParser.OpenCloseElementContext> PoolMemberNodesOf(
        TDCParser.OpenCloseElementContext pool)
    {
        var result = new List<TDCParser.OpenCloseElementContext>();
        foreach (TDCParser.ElementContext member in pool.content().element())
        {
            TDCParser.OpenCloseElementContext inner = member.openCloseElement();
            if (inner is null)
            {
                continue;
            }

            if (inner.name.Text is "sequence" or "mix" or "switch")
            {
                result.Add(inner);
            }
            else if (inner.name.Text is "uniq" or "distinct")
            {
                foreach (TDCParser.ElementContext w in inner.content().element())
                {
                    TDCParser.OpenCloseElementContext wrapped = w.openCloseElement();
                    if (wrapped is not null && wrapped.name.Text is "sequence" or "mix" or "switch")
                    {
                        result.Add(wrapped);
                    }
                }
            }
        }

        return result;
    }

    /// <summary>The literal <c>value=</c> list of a member whose body is a single plain text gen.</summary>
    private static List<string>? LiteralTextValues(TDCParser.OpenCloseElementContext member)
    {
        var gens = new List<IReadOnlyDictionary<string, string>>();
        foreach (TDCParser.ElementContext child in member.content().element())
        {
            TDCParser.SelfClosingElementContext self = child.selfClosingElement();
            TDCParser.OpenCloseElementContext open = child.openCloseElement();
            string? tag = self is not null ? self.name.Text : open?.name.Text;
            if (tag == "gen")
            {
                gens.Add(self is not null ? Attributes(self.attr()) : Attributes(open!.attr()));
            }
        }

        if (gens.Count != 1 || gens[0].ContainsKey("name"))
        {
            return null;
        }

        return FiniteTextValues(gens[0]);
    }

    /// <summary>
    /// Every pool named by a <c>&lt;gen type="pool" value="…"&gt;</c>, anywhere under
    /// <c>&lt;env&gt;</c>.
    /// </summary>
    /// <remarks>
    /// Collected in one descent rather than tallied during the walk, because a reference may stand
    /// above the pool it names and TDC231 has to know about it by the time that pool is reached.
    /// </remarks>
    private void CollectPoolReferences(TDCParser.OpenCloseElementContext node)
    {
        foreach (TDCParser.ElementContext child in node.content().element())
        {
            TDCParser.SelfClosingElementContext self = child.selfClosingElement();
            TDCParser.OpenCloseElementContext open = child.openCloseElement();
            string? tag = self is not null ? self.name.Text : open?.name.Text;
            if (tag is null)
            {
                continue;
            }

            if (tag == "gen")
            {
                IReadOnlyDictionary<string, string> attrs =
                    self is not null ? Attributes(self.attr()) : Attributes(open!.attr());
                if (attrs.GetValueOrDefault("type") == "pool")
                {
                    _poolsRead.Add(attrs.GetValueOrDefault("value", string.Empty).Trimmed());
                }

                continue;
            }

            if (open is not null)
            {
                this.CollectPoolReferences(open);
            }
        }
    }

    /// <summary>The per-row pools of the <c>&lt;env&gt;</c>, by name, gathered before the walk.</summary>
    private void CollectRowPools(
        TDCParser.OpenCloseElementContext env,
        IReadOnlyDictionary<string, IReadOnlyList<string>> poolLists)
    {
        _rowPools.Clear();
        foreach (TDCParser.ElementContext child in env.content().element())
        {
            TDCParser.OpenCloseElementContext open = child.openCloseElement();
            if (open is null
                || open.name.Text != "pool"
                || !Model.RowPoolCount.DeclaresLifetime(Attributes(open.attr())))
            {
                continue;
            }

            string? raw = Attributes(open.attr()).GetValueOrDefault("name");
            string name = (raw ?? "").Trimmed();
            if (name.Length == 0)
            {
                continue;
            }

            _rowPools[name] = new RowPoolInfo(
                _poolFields.GetValueOrDefault(raw!) ?? _poolFields.GetValueOrDefault(name) ?? new List<string>(),
                new HashSet<string>(
                    poolLists.GetValueOrDefault(name) ?? Array.Empty<string>(), StringComparer.Ordinal),
                Model.GroupLifetime.Of(Attributes(open.attr())) is not null);
        }
    }

    /// <summary>
    /// Every name in the config that is a list: every field of every per-row pool, and what
    /// <see cref="ListNames"/> finds. An expression's list functions read these as elements, so
    /// <c>at(Prices, 0)</c> is a question with an answer rather than TDC260.
    /// </summary>
    private void CollectListColumns(
        TDCParser.OpenCloseElementContext env,
        IReadOnlyDictionary<string, IReadOnlyList<string>> poolLists)
    {
        _listColumns.Clear();
        foreach ((string pool, RowPoolInfo info) in _rowPools)
        {
            _listColumns.UnionWith(info.Fields.Select(field => $"{pool}.{field}"));
        }

        _listColumns.UnionWith(ListNames.OfEnv(env, poolLists));
    }

    /// <summary>
    /// The walk reaching a per-row pool, or leaving it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Built inside a row rather than before the run, a per-row pool's members may read the row's
    /// columns declared above it, and its <c>count=</c> may name one — so both are checked here,
    /// where "above" is known. Its body is otherwise checked exactly as a run-wide pool's is: the
    /// same member checks, the same codes.
    /// </para>
    /// <para>
    /// On the way out the row reads it back, by its fields, from everything declared below:
    /// <c>Lines.qty</c> and <c>Lines._length</c>. The pool's own name is never a name of its own.
    /// </para>
    /// </remarks>
    private void RowPoolBoundary(
        TDCParser.OpenCloseElementContext env,
        TDCParser.OpenCloseElementContext pool,
        List<string> declared)
    {
        IReadOnlyDictionary<string, string> poolAttrs = Attributes(pool.attr());
        string poolName = (poolAttrs.GetValueOrDefault("name") ?? "").Trimmed();
        if (_rowPoolsOpen.Add(pool))
        {
            // The row as it stands, compound fields (X.f) and anomaly flags included: what a
            // per-row pool's members may read and what its count= may name. The walk has left any
            // pool above, so no other pool's members are on the list.
            List<string> rowColumns = VisibleRowColumns(poolAttrs, _declaredAboveOrder);
            // A renew= condition decides which table a row gets, so it may read only what is
            // built before the pool — the rule `<gen if=>` follows, with the same code for a name
            // below. Taken while the run's names are in scope, not the pool members'.
            string renew = (poolAttrs.GetValueOrDefault("renew") ?? "").Trimmed();
            if (renew.Length > 0)
            {
                (int rl, int rc) = At(pool, "renew");
                CheckIfExpression(renew, rl, rc, "renew= expression", "a");
                List<string>? memberScope = _exprScope;
                _exprScope = null;
                this.DeferBuildCondition(renew, rl, rc, "renew");
                _exprScope = memberScope;
            }

            // In the reference's order: a member clashing with a row column, the missing name,
            // then the lifetime.
            this.CheckRowPoolFieldNames(pool, poolName, rowColumns);
            this.CheckMeasuredKey(env, pool);
            this.CheckPoolName(pool);
            this.CheckRowPoolLifetime(pool, rowColumns);
            _poolSees[pool] = rowColumns;
            if (poolName.Length > 0)
            {
                _rowPoolColumns[poolName] = rowColumns;
                if (GroupColumn(poolAttrs) is null)
                {
                    _rowReadingPools.Add(poolName);
                }
            }

            ReadKeyAsPrinted(poolAttrs);
            return;
        }

        _rowPoolsOpen.Remove(pool);
        if (!_rowPools.TryGetValue(poolName, out RowPoolInfo? info))
        {
            return;
        }

        foreach (string path in RowPoolNames(poolName, info))
        {
            declared.Add(path);
            _declaredAboveOrder.Add(path);
            _declaredNames.Add(path);
            _declaredFields.Add(path);
        }
    }

    /// <summary>
    /// <c>per=</c> and <c>count=</c> of a pool that lives per row.
    /// </summary>
    /// <remarks>
    /// A run-wide pool's count is "how big is the table"; a per-row pool's is "how many members
    /// does THIS row get", so it reads differently: zero is allowed, a range draws per row, and a
    /// column declared above can say it row by row. Anything else is TDC318 — a count that cannot
    /// be read is a pool that cannot be built.
    /// </remarks>
    private void CheckRowPoolLifetime(
        TDCParser.OpenCloseElementContext pool, IReadOnlyList<string> rowColumns)
    {
        IReadOnlyDictionary<string, string> attrs = Attributes(pool.attr());
        string? per = attrs.GetValueOrDefault("per");
        string? renew = attrs.GetValueOrDefault("renew");
        if (per is not null && renew is not null)
        {
            (int bl, int bc) = At(pool, "renew");
            Error(
                "TDC322",
                "per= and renew= give one pool two lifetimes",
                "per=\"Day\" shares one table among the rows that hold the same Day; renew=\"…\" "
                + "starts a new table on every row where the condition holds. Keep the one you mean.",
                bl, bc);
            return;
        }

        if (renew is not null && renew.Trimmed().Length == 0)
        {
            (int el, int ec) = At(pool, "renew");
            Error(
                "TDC323",
                "renew= has no condition",
                "renew= takes a condition, as if= does: renew=\"Event == 'restock'\" starts a new "
                + "table on every row where it holds, and the first row always starts one.",
                el, ec);
            return;
        }

        string key = (per ?? "").Trimmed();
        if (per is not null && key != "row" && !rowColumns.Contains(key))
        {
            (int pl, int pc) = At(pool, "per");
            Error(
                "TDC317",
                key.Length == 0 || !Regex.IsMatch(key, "^[A-Za-z_][A-Za-z0-9_]*$")
                    ? $"per=\"{key}\" is not how long a pool can live"
                    : $"per=\"{key}\" names no column declared above the pool",
                "Without per= a pool is built once for the whole run. per=\"row\" builds it again "
                + "for every row; per=\"Day\", with Day a column declared above, builds one table "
                + "for every value of Day and shares it among the rows that hold it.",
                pl, pc);
            return;
        }

        string raw = attrs.GetValueOrDefault("count") ?? "";
        Model.RowPoolCount? count = Model.RowPoolCount.Parse(raw);
        // A table shared by every row with the same Day has no one row to read its size from.
        if (per is not null && key != "row" && count is Model.RowPoolCount.Column sizer)
        {
            (int cl, int cc) = At(pool, "count");
            Error(
                "TDC318",
                $"count=\"{raw}\" reads a column, and a pool per value of {key} has no one row to "
                + "read it on",
                $"Every row holding the same {key} shares the table, and they need not agree on "
                + $"{sizer.Name}. Give the size as a number, count=\"3\", or a range drawn per "
                + "value, count=\"1..4\".",
                cl, cc);
            return;
        }

        if (count is not null
            && (count is not Model.RowPoolCount.Column column || rowColumns.Contains(column.Name)))
        {
            return;
        }

        (int line, int col) = At(pool, "count");
        Error(
            "TDC318",
            count is Model.RowPoolCount.Column
                ? $"count=\"{raw}\" names no column declared above the pool"
                : $"count=\"{raw}\" is not a number of members for one row",
            "A per-row pool takes count=\"3\", count=\"1..4\" (the smaller bound first) or the "
            + "name of a column declared above it, whose whole number sizes each row — from 0 to "
            + Model.RowPoolCount.MaxMembers.ToString("N0", CultureInfo.InvariantCulture) + ".",
            line, col);
    }

    /// <summary>
    /// The names the row reads a per-row pool by: every field, and how many members it has — and,
    /// for a group pool, whether this row starts a new group.
    /// </summary>
    private static IEnumerable<string> RowPoolNames(string name, RowPoolInfo info)
    {
        IEnumerable<string> names =
            info.Fields.Select(f => $"{name}.{f}").Append($"{name}._length");
        return info.Group ? names.Append($"{name}._renewed") : names;
    }

    /// <summary>
    /// The row's columns a pool with a lifetime may read: every column declared above it, except
    /// under <c>per="Day"</c>, where a table is shared by rows that differ in everything but Day —
    /// so its members see Day alone. A Day that is not declared above leaves nothing; TDC317 says
    /// why.
    /// </summary>
    private static List<string> VisibleRowColumns(
        IReadOnlyDictionary<string, string> attrs, IReadOnlyList<string> declared)
    {
        if (GroupColumn(attrs) is { } per)
        {
            return declared.Contains(per) ? new List<string> { per } : new List<string>();
        }

        return new List<string>(declared);
    }

    /// <summary>
    /// The column a <c>per="Day"</c> pool shares its table by; null for <c>per="row"</c> and
    /// <c>renew=</c>.
    /// </summary>
    private static string? GroupColumn(IReadOnlyDictionary<string, string> attrs)
    {
        string per = (attrs.GetValueOrDefault("per") ?? "").Trimmed();
        return !attrs.ContainsKey("renew") && per.Length > 0 && per != "row" ? per : null;
    }

    /// <summary>
    /// Inside a <c>per="Day"</c> pool <c>parent="Day.…"</c> is asked about the Day the rows share,
    /// which is the one they print, so TDC216 has to look at the printed values there.
    /// </summary>
    private void ReadKeyAsPrinted(IReadOnlyDictionary<string, string> poolAttrs)
    {
        if (GroupColumn(poolAttrs) is not { } per
            || !_drawnValues.ContainsKey(per))
        {
            return;
        }

        if (_finiteValues.TryGetValue(per, out List<string>? printed))
        {
            _drawnValues[per] = printed;
        }
        else
        {
            _drawnValues.Remove(per);
        }
    }

    /// <summary>
    /// TDC240: a member of a <c>per="Day"</c> pool measures a date from a Day that prints no whole
    /// date.
    /// </summary>
    /// <remarks>
    /// The rows of one Day share the table because they print the same Day, so the members measure
    /// from what it prints. <c>DD.MM</c> prints alike on the same day of two years, and there is no
    /// one date behind it.
    /// </remarks>
    private void CheckMeasuredKey(
        TDCParser.OpenCloseElementContext env, TDCParser.OpenCloseElementContext pool)
    {
        if (GroupColumn(Attributes(pool.attr())) is not { } per
            || HalfPrintedDate(env, per) is not { } format)
        {
            return;
        }

        foreach (GenNode gen in PoolMemberNodes(pool).SelectMany(GensWithin))
        {
            IReadOnlyDictionary<string, string> attrs = Attributes(gen.Attrs);
            if (attrs.GetValueOrDefault("type") != "date"
                || (attrs.GetValueOrDefault("of") ?? "").Trimmed() != per)
            {
                continue;
            }

            (int line, int column) = At(gen.Attrs, "of", gen.Line, gen.Column);
            Error(
                "TDC240",
                $"of=\"{per}\" measures from a date that format=\"{format}\" does not print whole",
                $"Every row that prints the same {per} shares this pool's table, so a member "
                + $"measures from what {per} prints. Print the year in four digits, the month and "
                + "the day: format=\"YYYY-MM-DD\".",
                line, column);
        }
    }

    /// <summary>
    /// The <c>format=</c> of the date column <paramref name="name"/>, when it leaves out the year or
    /// a part of the date; null otherwise.
    /// </summary>
    private string? HalfPrintedDate(TDCParser.OpenCloseElementContext env, string name)
    {
        foreach (TDCParser.ElementContext child in env.content().element())
        {
            TDCParser.OpenCloseElementContext? sequence = child.openCloseElement();
            if (sequence is null
                || sequence.name.Text != "sequence"
                || (Attributes(sequence.attr()).GetValueOrDefault("name") ?? "").Trimmed() != name)
            {
                continue;
            }

            // A value put together from several parts is text, and is read as text.
            List<GenNode> gens = GensWithin(sequence);
            if (gens.Count != 1 || HasDataLiteral(sequence))
            {
                return null;
            }

            IReadOnlyDictionary<string, string> attrs = Attributes(gens[0].Attrs);
            string format = (attrs.GetValueOrDefault("format") ?? "").Trimmed();
            bool half = attrs.GetValueOrDefault("type") == "date"
                && format.Length > 0
                && DateFormatter.PrintedParts(format) == 0;
            return half ? format : null;
        }

        return null;
    }

    /// <summary>Every <c>&lt;gen&gt;</c> inside an element, at any depth.</summary>
    private List<GenNode> GensWithin(TDCParser.OpenCloseElementContext element)
    {
        var gens = new List<GenNode>();
        foreach (TDCParser.ElementContext child in element.content().element())
        {
            if (GenNodeOf(child) is { } gen)
            {
                gens.Add(gen);
            }

            if (child.openCloseElement() is { } inner)
            {
                gens.AddRange(GensWithin(inner));
            }
        }

        return gens;
    }

    /// <summary>
    /// TDC325: a <c>&lt;uniq&gt;</c> or <c>&lt;distinct&gt;</c> member that draws from a group pool.
    /// </summary>
    /// <remarks>
    /// Such a group compares which member each row took out of ONE table, and a group pool has one
    /// per group.
    /// </remarks>
    private void CheckGroupMembersOnGroupPools(TDCParser.OpenCloseElementContext wrapper, string tag)
    {
        foreach (TDCParser.ElementContext inner in wrapper.content().element())
        {
            TDCParser.OpenCloseElementContext? member = inner.openCloseElement();
            if (member is null || member.name.Text != "sequence")
            {
                continue;
            }

            string? pool = null;
            foreach (TDCParser.ElementContext child in member.content().element())
            {
                GenNode? gen = GenNodeOf(child);
                IReadOnlyDictionary<string, string>? genAttrs =
                    gen is null ? null : Attributes(gen.Attrs);
                if (genAttrs is not null && genAttrs.GetValueOrDefault("type") == "pool")
                {
                    pool = (genAttrs.GetValueOrDefault("value") ?? "").Trimmed();
                    break;
                }
            }

            if (pool is null || !_rowPools.TryGetValue(pool, out RowPoolInfo? info) || !info.Group)
            {
                continue;
            }

            string name = Attributes(member.attr()).GetValueOrDefault("name") ?? "?";
            Error(
                "TDC325",
                $"<{tag}> holds <sequence name=\"{name}\">, which draws from \"{pool}\", a pool "
                + "shared by a group of rows",
                "The rows of one group draw from the same table and the rows of another from a "
                + "different one, so there is no one set of members to draw from without "
                + "replacement. To keep a group's members apart, write uniq=\"true\" on a member "
                + "inside the pool.",
                Line(member),
                Column(member));
        }
    }

    /// <summary>
    /// TDC320: a member named like a row column declared above the pool.
    /// </summary>
    /// <remarks>
    /// Inside the pool both are readable, so <c>Id</c> would be the member's field in one
    /// expression and the row's column in the reader's head. Refused rather than resolved by a
    /// precedence rule nobody reads.
    /// </remarks>
    private void CheckRowPoolFieldNames(
        TDCParser.OpenCloseElementContext pool, string poolName, IReadOnlyList<string> rowColumns)
    {
        foreach (TDCParser.OpenCloseElementContext member in PoolMemberNodes(pool))
        {
            string field = (Attributes(member.attr()).GetValueOrDefault("name") ?? "").Trimmed();
            if (field.Length == 0 || !rowColumns.Contains(field))
            {
                continue;
            }

            (int line, int column) = At(member, "name");
            Error(
                "TDC320",
                $"\"{field}\" in per-row pool \"{poolName}\" is also a column of the row",
                $"Inside the pool a name that is not one of its fields reads the row's column, so "
                + $"\"{field}\" would mean two things. Rename the field.",
                line, column);
        }
    }

    /// <summary>
    /// TDC321: a list field of a per-row pool read outside an <c>each</c> over that pool.
    /// </summary>
    /// <remarks>
    /// <c>Lines.qty</c> outside <c>each</c> is the list of every member's qty. When <c>tags</c> is
    /// itself a list on a member, <c>Lines.tags</c> would be a list of lists, and a line has no
    /// way to print one. Inside <c>each="Lines"</c> it is one member's list, which prints like any
    /// other.
    /// </remarks>
    private void CheckRowPoolListRefs(
        string text, IReadOnlyList<string> walked, int line, int column)
    {
        if (_rowPools.Count == 0)
        {
            return;
        }

        foreach (Match m in Regex.Matches(text, @"\$\{\{([^}]*)\}\}"))
        {
            string reference = m.Groups[1].Value.Split('|')[0].Trimmed();
            int dot = reference.IndexOf('.', StringComparison.Ordinal);
            if (dot < 0)
            {
                continue;
            }

            string pool = reference[..dot];
            string field = reference[(dot + 1)..];
            if (!_rowPools.TryGetValue(pool, out RowPoolInfo? info)
                || !info.ListFields.Contains(field)
                || walked.Contains(pool))
            {
                continue;
            }

            Error(
                "TDC321",
                $"${{{{{reference}}}}} can be a list on one member of \"{pool}\", so outside an each "
                + "over the pool it is a list of lists",
                $"Print it inside <line each=\"{pool}\">, where it is one member's list.",
                line, column);
        }
    }

    /// <summary>A pool nobody draws from.</summary>
    /// <remarks>
    /// A warning rather than an error, on the same reasoning as TDC234: the config runs, and every
    /// row is exactly what it would have been. What it costs is the build — a pool is computed in
    /// full before the first row and held in memory for the whole run — so an unread
    /// <c>count="50000"</c> is paid for and thrown away. It is also the shape a rename leaves
    /// behind, where the reference points at a new pool and the old one sits there looking
    /// deliberate.
    /// </remarks>
    private void CheckPoolIsRead(TDCParser.OpenCloseElementContext pool)
    {
        string? name = Attributes(pool.attr()).GetValueOrDefault("name");
        if (Whitespace.IsBlank(name) || _poolsRead.Contains(name))
        {
            return;
        }

        Warn(
            "TDC231",
            $"pool \"{name}\" is never drawn from",
            "A pool is built in full before the first row and kept in memory for the whole run, so "
            + "an unread one costs its members for nothing. Read it with "
            + $"<gen type=\"pool\" value=\"{name}\"/>, or remove it.",
            Line(pool),
            Column(pool));
    }

    /// <summary>TDC222: a <c>&lt;pool&gt;</c> with no name, which nothing can read.</summary>
    private void CheckPoolName(TDCParser.OpenCloseElementContext node)
    {
        if (Whitespace.IsBlank(Attributes(node.attr()).GetValueOrDefault("name")))
        {
            Error(
                "TDC222", "<pool> has no name",
                "A pool is read by name: <pool name=\"Doctors\" count=\"30\">, then "
                + "<gen type=\"pool\" value=\"Doctors\"/>.",
                Line(node), Column(node));
        }
    }

    /// <summary>
    /// A <c>&lt;pool&gt;</c>'s own attributes and the tags it may hold.
    ///
    /// What is inside a legal child is NOT checked here — the pool's members go through the same
    /// checks the top level gets, which is the whole point of the construct.
    /// </summary>
    private void CheckPool(TDCParser.OpenCloseElementContext node)
    {
        IReadOnlyDictionary<string, string> attrs = Attributes(node.attr());
        int line = Line(node);
        int column = Column(node);
        string? name = attrs.GetValueOrDefault("name");
        if (!Model.RowPoolCount.DeclaresLifetime(attrs))
        {
            CheckPoolName(node);
        }

        string? raw = attrs.GetValueOrDefault("count");
        if (Model.RowPoolCount.DeclaresLifetime(attrs))
        {
            // A per-row pool's count is "how many members does THIS row get", and may name a
            // column declared above — which is known only when the walk reaches the pool. Its
            // missing name is said there too, just before the count, as the reference orders the
            // two: see RowPoolBoundary.
        }
        else if (Whitespace.IsBlank(raw))
        {
            string shown = Whitespace.IsBlank(name) ? "" : $" name=\"{name}\"";
            Error(
                "TDC222", $"<pool{shown}> has no count",
                "count is how many members the table holds — thirty doctors for two thousand "
                + "patients: count=\"30\".",
                line, column);
        }
        else if (!long.TryParse(raw.Trimmed(), out long count) || count < 1)
        {
            Error(
                "TDC223", $"<pool> count \"{raw}\" is not a whole number of members",
                "Use a whole number of at least 1 — a pool of nothing has no member to hand out.",
                line, column);
        }
        else if (count > Pool.MaxMembers)
        {
            Error(
                "TDC235",
                $"<pool> holds {count:N0} members — more than the {Pool.MaxMembers:N0} a pool may hold",
                "A pool is kept in memory for the whole run (measured: ~320 bytes a member with "
                + "four fields), so this would cost hundreds of megabytes before the first row. "
                + "If you meant the number of ROWS, that is count on <env>.",
                line, column);
        }
        else if (count > Pool.WarnMembers)
        {
            Warn(
                "TDC234",
                $"<pool> holds {count:N0} members and stays in memory for the whole run",
                "Measured at ~320 bytes a member with four fields — 100,000 members cost about "
                + "29 MB. It works; it is worth being deliberate about. If you meant the number "
                + "of ROWS, that is count on <env>.",
                line, column);
        }

        // Either punctuation: a <block/> or a <pool …/> inside a pool is refused for the same reason
        // as its paired form.
        foreach (TDCParser.ElementContext child in node.content().element())
        {
            TDCParser.OpenCloseElementContext inner = child.openCloseElement();
            TDCParser.SelfClosingElementContext self = child.selfClosingElement();
            string? tag = inner?.name.Text ?? self?.name.Text;
            string? reason = tag is null ? null : ForbiddenInPool(tag);
            if (reason is null)
            {
                continue;
            }

            Error(
                "TDC230", $"<{tag}> cannot live inside a <pool>", reason + ".",
                inner is not null ? Line(inner) : Line(self!),
                inner is not null ? Column(inner) : Column(self!));
        }
    }

    /// <summary>
    /// What one member contributes to its pool's field list.
    ///
    /// Usually its own name. A member that is itself a reference to another pool contributes
    /// that pool's fields under its name instead — <c>at</c> pointing at <c>Clinics</c> gives
    /// <c>at.city</c> and no bare <c>at</c>, because a record has no value to print. Only pools
    /// declared ABOVE are visible, which is exactly what the engine can compute.
    /// </summary>
    private void AddMemberFields(List<string> fields, TDCParser.OpenCloseElementContext node)
    {
        string? name = Attributes(node.attr()).GetValueOrDefault("name");
        if (Whitespace.IsBlank(name))
        {
            return;
        }

        string? target = MemberPoolRef(node);
        if (target is null || !_poolFields.TryGetValue(target, out List<string>? nested))
        {
            fields.Add(name);

            // A COMPOUND member publishes Name.Field for each of its named gens, and the pool
            // exposes those under the same dotted name — the engine does it, so the CLI must
            // accept it. ${{Seen.addr.city}} printed Paris on a run and was TDC193 on a check.
            foreach (GenNode gen in SequenceGens(node))
            {
                string field = (Attributes(gen.Attrs).GetValueOrDefault("name") ?? string.Empty).Trimmed();
                if (field.Length > 0)
                {
                    fields.Add($"{name}.{field}");
                }
            }

            return;
        }

        foreach (string field in nested)
        {
            fields.Add($"{name}.{field}");
        }
    }

    /// <summary>
    /// The <c>&lt;gen&gt;</c>s of a sequence in document order, those a <c>&lt;distinct&gt;</c>
    /// keeps apart included: the wrapper groups fields without changing whose they are.
    /// </summary>
    private IEnumerable<GenNode> SequenceGens(TDCParser.OpenCloseElementContext sequence)
    {
        foreach (TDCParser.ElementContext child in sequence.content().element())
        {
            if (GenNodeOf(child) is { } gen)
            {
                yield return gen;
            }
            else if (child.openCloseElement() is { } wrapper && wrapper.name.Text == "distinct")
            {
                foreach (TDCParser.ElementContext inner in wrapper.content().element())
                {
                    if (GenNodeOf(inner) is { } wrapped)
                    {
                        yield return wrapped;
                    }
                }
            }
        }
    }

    /// <summary>
    /// A member that draws from another pool may only name a pool declared ABOVE.
    ///
    /// The engine builds pools in declaration order, so this is not a style rule: a pool named
    /// below has no table yet when this one is computed, and a pool naming itself never would.
    /// Both used to pass validation and produce a member with no fields, which surfaced far away
    /// as "not a field of R" — blaming the line that reads for a mistake in the declaration.
    /// Declaration order is also the entire cycle check: a cycle cannot be written down.
    /// </summary>
    private void CheckPoolMemberRefs(
        TDCParser.OpenCloseElementContext pool, IReadOnlyList<string> above)
    {
        string poolName = Attributes(pool.attr()).GetValueOrDefault("name") ?? "";
        foreach (TDCParser.OpenCloseElementContext member in PoolMemberNodes(pool))
        {
            string? target = MemberPoolRef(member);
            if (target is null || above.Contains(target, StringComparer.Ordinal))
            {
                continue;
            }

            bool itself = string.Equals(target, poolName, StringComparison.Ordinal);
            string message = itself
                ? $"pool \"{poolName}\" draws from itself"
                : $"pool \"{poolName}\" draws from \"{target}\", which is not declared above it";
            string hint = itself
                ? "A pool is built before its own members exist, so there is nothing to draw. "
                : "Pools are built in declaration order, so a pool can only read the pools above "
                    + $"it. Move \"{target}\" above \"{poolName}\". ";
            Error(
                "TDC236",
                message,
                hint + "That order is also why a cycle between pools cannot be written down.",
                Line(member),
                Column(member));
        }
    }

    /// <summary>Every declaration inside a pool, flattened out of any group wrapper.</summary>
    internal static List<TDCParser.OpenCloseElementContext> PoolMemberNodes(
        TDCParser.OpenCloseElementContext pool)
    {
        var out_ = new List<TDCParser.OpenCloseElementContext>();
        foreach (TDCParser.ElementContext child in pool.content().element())
        {
            TDCParser.OpenCloseElementContext member = child.openCloseElement();
            if (member is null)
            {
                continue;
            }

            if (member.name.Text is "sequence" or "mix" or "switch")
            {
                out_.Add(member);
            }
            else if (member.name.Text is "uniq" or "distinct")
            {
                foreach (TDCParser.ElementContext w in member.content().element())
                {
                    TDCParser.OpenCloseElementContext wrapped = w.openCloseElement();
                    if (wrapped is not null)
                    {
                        out_.Add(wrapped);
                    }
                }
            }
        }

        return out_;
    }

    /// <summary>The pool a member draws from, when the member is a <c>&lt;gen type="pool"&gt;</c>.</summary>
    internal static string? MemberPoolRef(TDCParser.OpenCloseElementContext node)
    {
        foreach (TDCParser.ElementContext child in node.content().element())
        {
            TDCParser.SelfClosingElementContext self = child.selfClosingElement();
            TDCParser.OpenCloseElementContext open = child.openCloseElement();
            string? tag = self?.name.Text ?? open?.name.Text;
            if (tag != "gen")
            {
                continue;
            }

            IReadOnlyDictionary<string, string> attrs =
                self is not null ? Attributes(self.attr()) : Attributes(open!.attr());
            if (attrs.GetValueOrDefault("type") != "pool")
            {
                continue;
            }

            return (attrs.GetValueOrDefault("value") ?? "").Trimmed();
        }

        return null;
    }

    private static string? ForbiddenInPool(string tag) => tag switch
    {
        "block" => "a pool has no output of its own — it is a table other columns read",
        "before" or "after" or "before_block" or "after_block" or "delimiter_block"
            or "before_line" or "after_line" or "delimiter_line" =>
            "fixtures describe a file, and a pool is not written to one",
        "pool" => "a pool stays a flat table — point one pool at another instead of nesting them",
        _ => null,
    };

    /// <summary>Publish <c>Ref.field</c> for a <c>&lt;gen type="pool"&gt;</c>.</summary>
    private void RegisterPoolReference(TDCParser.OpenCloseElementContext sequence, string name)
    {
        foreach (string poolName in this.CheckPoolReferences(sequence, null))
        {
            foreach (string field in _poolFields[poolName])
            {
                _declaredNames.Add($"{name}.{field}");
                _declaredFields.Add($"{name}.{field}");
                // Declared above whatever follows, like the reference itself: of="ADay.ddate"
                // measures from a field of a record drawn a few columns up.
                _declaredOrder.Add($"{name}.{field}");
            }

            // The reference itself is a record, not a value: nothing to print.
            _valuelessNames.Add(name);
            _poolReferences.Add(name);
        }
    }

    /// <summary>
    /// Is this a name something declared above can be read by: a column, <c>Name.field</c> of a
    /// record or of a pool with <c>per=</c>, a flag column, or a built-in such as <c>_count</c>?
    /// </summary>
    private bool Known(string name) =>
        _declaredAboveOrder.Contains(name) || Checks.IsRowBuiltin(name);

    /// <summary>
    /// What each <c>&lt;gen type="pool"&gt;</c> of a sequence names: the pool, and its filter.
    /// Returns the declared pools it draws from.
    /// </summary>
    /// <param name="enclosing">
    /// The pool the sequence is a member of, whose fields are what a filter written there reads;
    /// null at the top level.
    /// </param>
    private List<string> CheckPoolReferences(
        TDCParser.OpenCloseElementContext sequence, string? enclosing)
    {
        var drawn = new List<string>();
        foreach (TDCParser.ElementContext child in sequence.content().element())
        {
            TDCParser.SelfClosingElementContext self = child.selfClosingElement();
            TDCParser.OpenCloseElementContext open = child.openCloseElement();
            string? tag = self?.name.Text ?? open?.name.Text;
            if (tag != "gen")
            {
                continue;
            }

            IReadOnlyDictionary<string, string> attrs =
                self is not null ? Attributes(self.attr()) : Attributes(open!.attr());
            if (attrs.GetValueOrDefault("type") != "pool")
            {
                continue;
            }

            int line = self is not null ? Line(self) : Line(open!);
            int column = self is not null ? Column(self) : Column(open!);
            string poolName = (attrs.GetValueOrDefault("value") ?? "").Trimmed();
            _rowPools.TryGetValue(poolName, out RowPoolInfo? lived);
            if (lived is { Group: true } && enclosing is not null)
            {
                // A pool's members are drawn before the rows they would read a group from exist,
                // or — inside another pool with a lifetime — from tables of their own; there is
                // no group here. Said where the member is walked, after what the member itself
                // got wrong, as in the reference.
                Error(
                    "TDC319",
                    $"<gen type=\"pool\"> inside a pool draws from \"{poolName}\", which is shared "
                    + "by a group of rows",
                    $"A group pool's table belongs to the rows of a group, and a pool's members are "
                    + $"not rows. Draw from \"{poolName}\" in a <sequence> of the row, declared below it.",
                    line, column);
                continue;
            }

            if (lived is { Group: true } && !_declaredAboveOrder.Contains($"{poolName}._length"))
            {
                Error(
                    "TDC324",
                    $"<gen type=\"pool\"> draws from \"{poolName}\", which is declared below it",
                    "A pool shared by a group of rows is built inside the run, row by row, so a "
                    + $"column reads it only after it: move <pool name=\"{poolName}\"> above this "
                    + "sequence.",
                    line, column);
                continue;
            }

            if (lived is { Group: false })
            {
                // Not "unknown pool": it is declared, and saying otherwise would send the reader
                // looking for a typo. It is the row's own list, with no single member to take.
                Error(
                    "TDC319",
                    $"<gen type=\"pool\"> draws from \"{poolName}\", which is built per row",
                    $"A per-row pool belongs to its row whole. Read its fields as "
                    + $"${{{{{poolName}.field}}}}, count its members with "
                    + $"${{{{{poolName}._length}}}}, or print them one per line with "
                    + $"<line each=\"{poolName}\">.",
                    line, column);
                continue;
            }

            if (!_poolFields.TryGetValue(poolName, out List<string>? fields))
            {
                // Listed in declaration order, the order a reader wrote them in.
                ErrorNear(
                    "TDC224",
                    $"<gen type=\"pool\"> draws from \"{poolName}\", which is not a declared pool",
                    _poolFields.Count == 0
                        ? "Declare it first: <pool name=\"…\" count=\"…\"> inside the same <env>."
                        : "Declared pools: " + string.Join(", ", _poolFields.Keys) + ".",
                    line, column, Diagnostic.ClosestMatch(poolName, _poolFields.Keys));
                continue;
            }

            this.CheckPoolFilter(
                attrs, poolName, fields, line, column,
                self is not null ? self.attr() : open!.attr(),
                Attributes(sequence.attr()).GetValueOrDefault("name"), enclosing);
            drawn.Add(poolName);
        }

        return drawn;
    }

    /// <summary>
    /// What <c>filter=</c> may name.
    ///
    /// A qualified <c>Pool.field</c> says exactly what it means, so a field the pool has not got
    /// is a certain mistake. An UNQUALIFIED unknown name is left alone: the expression language
    /// reads a bare word as a string literal, which is how <c>filter="c == North"</c> says
    /// "northern only".
    /// </summary>
    private void CheckPoolFilter(
        IReadOnlyDictionary<string, string> attrs,
        string poolName,
        List<string> fields,
        int line,
        int column,
        TDCParser.AttrContext[] attrNodes,
        string? owner,
        string? enclosing)
    {
        string? expression = attrs.GetValueOrDefault("filter");
        if (Whitespace.IsBlank(expression))
        {
            return;
        }

        // The little language itself. The name checks below are about THIS pool's fields and
        // say nothing about whether the expression is runnable at all.
        (int fl, int fc) = At(attrNodes, "filter", line, column);
        CheckIfExpression(expression, fl, fc, "filter= expression", "a");

        foreach (Match m in Regex.Matches(expression, @"([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z_][A-Za-z0-9_]*)"))
        {
            if (m.Groups[1].Value != poolName || fields.Contains(m.Groups[2].Value))
            {
                continue;
            }

            Error(
                "TDC226",
                $"filter= reads \"{m.Value}\", but pool \"{poolName}\" has no field \"{m.Groups[2].Value}\"",
                fields.Count == 0
                    ? $"Pool \"{poolName}\" declares no fields."
                    : $"Fields of \"{poolName}\": " + string.Join(", ", fields) + ".",
                line, column);
        }

        // The columns a filter can also mean: the run's, or — written inside a pool — that
        // pool's own fields, the only names its members read.
        HashSet<string> visible = enclosing is null
            ? _envNames
            : new HashSet<string>(
                _poolFields.GetValueOrDefault(enclosing) ?? new List<string>(),
                StringComparer.Ordinal);
        // A per-row pool's members read the row's columns above it as well.
        if (enclosing is not null && _rowPoolColumns.TryGetValue(enclosing, out List<string>? row))
        {
            visible.UnionWith(row);
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(expression, @"[A-Za-z_][A-Za-z0-9_]*"))
        {
            string word = m.Value;
            if (!seen.Add(word) || !fields.Contains(word) || !visible.Contains(word))
            {
                continue;
            }

            Error(
                "TDC232",
                $"\"{word}\" in filter= is both a field of pool \"{poolName}\" and a sequence — which one is meant is not decidable",
                $"Rename one of them. Qualifying one side (\"{poolName}.{word}\") does not help: "
                + $"the other \"{word}\" still reads as the member's field, so the test would "
                + "compare a value with itself.",
                line, column);
        }

        // The reference's own name is not above itself: a filter reading the member it is choosing
        // has no answer.
        ReadAbove.Scope here = NamesHere(except: owner);
        var records = new HashSet<string>(_valuelessNames, StringComparer.Ordinal);
        foreach (ReadAbove.FilterRead read in ReadAbove.FilterReads(expression!, poolName, fields))
        {
            _pendingFilters.Add((
                _diagnostics.Count, () => FilterRead(read, here, records, fl, fc)));
        }

        // `field == Something` — the one filter shape a check can decide, recognised the same way
        // the engine's fast path recognises it, by looking at the text rather than a parsed tree,
        // so what the reader sees and what is checked are the same thing.
        string[] sides = expression!.Split("==");
        if (sides.Length != 2)
        {
            return;
        }

        string left = sides[0].Trimmed();
        string right = sides[1].Trimmed();
        // `dept == 'North'` is `dept == North` with the word marked as one. Only the bare spelling
        // was read here, so a filter that could never match passed the check and stopped the run.
        foreach ((string field, string? literal) in new[]
                 {
                     (left, QuotedText(right)), (right, QuotedText(left)),
                 })
        {
            if (literal is not null && fields.Contains(field))
            {
                _pendingFilters.Add((
                    _diagnostics.Count,
                    () => NeverMatches(
                        expression.Trimmed(), poolName, field, literal, line, column, enclosing,
                        quoted: true)));
                return;
            }
        }

        if (!Regex.IsMatch(left, @"^[A-Za-z_][A-Za-z0-9_]*$")
            || !Regex.IsMatch(right, @"^[A-Za-z_][A-Za-z0-9_]*$"))
        {
            return;
        }

        bool leftIsField = fields.Contains(left);
        bool rightIsField = fields.Contains(right);
        // Both sides a field compares the candidate with itself, which is a different mistake.
        if (leftIsField == rightIsField)
        {
            return;
        }

        _pendingFilters.Add((
            _diagnostics.Count,
            () => NeverMatches(
                expression.Trimmed(),
                poolName,
                leftIsField ? left : right,
                leftIsField ? right : left,
                line,
                column,
                enclosing,
                quoted: false)));
    }

    /// <summary>
    /// The names readable where the walk stands: in a pool its own members above this one, and — in
    /// a pool with a lifetime — the row's columns above the pool; otherwise the run's.
    /// </summary>
    private ReadAbove.Scope NamesHere(string? except = null)
    {
        bool Kept(string name) =>
            except is null
            || (name != except && !name.StartsWith(except + ".", StringComparison.Ordinal));
        if (_walkedPoolName is not { } pool)
        {
            return new ReadAbove.Scope(_declaredAboveOrder.Where(Kept).ToList(), null, null);
        }

        List<string> row = _rowPoolColumns.GetValueOrDefault(pool) ?? new List<string>();
        return new ReadAbove.Scope(
            _declaredAboveOrder.Where(Kept).ToList(),
            row.Concat(_poolFields.GetValueOrDefault(pool) ?? new List<string>()).ToList(),
            _memberReferences.GetValueOrDefault(pool),
            RowPoolHere);
    }

    /// <summary>TDC240 for a name read at <paramref name="where"/> before it is built.</summary>
    private static Diagnostic NotDeclaredAbove(
        string name, string where, ReadAbove.Scope scope, int line, int column) =>
        Diagnostic.Error(
            "TDC240",
            $"\"{name}\" in {where} is not a sequence declared above this one",
            ReadAbove.IsBelowPool(name, scope) ? ReadAbove.MoveAbovePool(name)
            : scope.Above.Count == 0
                ? "It is read while this column is being built, so the column it names has to come "
                    + "first."
                : "Declared above: " + Candidates(scope.Above, 6) + ".",
            line, column);

    /// <summary>
    /// The <c>${{…}}</c> of every <c>&lt;data&gt;</c> inside a <c>&lt;case&gt;</c>, spliced back
    /// where the tag stood, so a reader gets them in the order the file reads.
    /// </summary>
    /// <remarks>
    /// A case is built with its column, so a name declared below it is refused as surely as one
    /// nobody declared: the in-memory engine printed the braces. Inside a <c>&lt;pool&gt;</c> the
    /// names are the pool's own.
    /// </remarks>
    private void RunPendingCaseData()
    {
        int shift = 0;
        foreach ((int at, string text, int line, int column, ReadAbove.Scope scope) in _pendingCaseData)
        {
            int before = _diagnostics.Count;
            IReadOnlyList<string> around = ReadAbove.NamesAround(scope, _declaredAboveOrder);
            WithNames(
                scope.All is null ? scope : scope with { All = around },
                () => CheckInterpolationRefs(text, line, column));
            foreach (string name in _customInject
                         ? Array.Empty<string>()
                         : ReadAbove.AddressColumns(text))
            {
                if (!around.Contains(name, StringComparer.Ordinal))
                {
                    continue;
                }

                if (ReadAbove.DeclaredBelow(name, scope, _declaredAboveOrder) is { } below)
                {
                    _diagnostics.Add(NotDeclaredAbove(below, "<data>", scope, line, column));
                }
            }

            List<Diagnostic> found = TakeFrom(before);
            _diagnostics.InsertRange(at + shift, found);
            shift += found.Count;
        }

        _pendingCaseData.Clear();
    }

    /// <summary>Run <paramref name="check"/> with a pool's names in place of the run's, where it stands in one.</summary>
    private void WithNames(ReadAbove.Scope scope, Action check)
    {
        if (scope.All is not { } names)
        {
            check();
            return;
        }

        List<string> order = _declaredOrder;
        var declared = new List<string>(_declaredNames);
        var fields = new List<string>(_declaredFields);
        var above = new List<string>(_declaredAboveOrder);
        var references = new List<string>(_poolReferences);
        _declaredOrder = names.ToList();
        Refill(_declaredNames, names);
        Refill(_declaredFields, names.Where(n => n.Contains('.')));
        Refill(_declaredAboveOrder, names);
        Refill(_poolReferences, scope.References);
        check();
        _declaredOrder = order;
        Refill(_declaredNames, declared);
        Refill(_declaredFields, fields);
        Refill(_declaredAboveOrder, above);
        Refill(_poolReferences, references);
    }

    private static void Refill(ICollection<string> names, IEnumerable<string> with)
    {
        names.Clear();
        foreach (string name in with)
        {
            names.Add(name);
        }
    }

    /// <summary>
    /// The put-aside filters, decided now that every column is known.
    /// </summary>
    private void RunPendingFilters()
    {
        int shift = 0;
        foreach ((int at, Func<Diagnostic?> decide) in _pendingFilters)
        {
            if (decide() is { } problem)
            {
                _diagnostics.Insert(at + shift, problem);
                shift += 1;
            }
        }

        _pendingFilters.Clear();
    }

    /// <summary>The complaint about one put-aside read of a <c>filter=</c>, or null.</summary>
    private Diagnostic? FilterRead(
        ReadAbove.FilterRead read, ReadAbove.Scope here, HashSet<string> records, int line,
        int column)
    {
        if (ReadAbove.DeclaredBelow(read.Name, here, _declaredAboveOrder) is { } below)
        {
            return NotDeclaredAbove(below, "filter=", here, line, column);
        }

        var word = new ExprReads.Read(read.Name, null);
        if (word.Text == word.Root && !read.Listed)
        {
            return null; // a bare word may be meant as text
        }

        var site = new ExprReads.Site("filter", line, column);
        var visible = new ExprReads.VisibleNames(
            here.Above, records, new Dictionary<string, List<string>>());
        return ExprReads.Settled(word, visible, site, out Diagnostic? complaint)
            ? complaint
            : PoolReads.TableRead(word, read.Listed, PoolTables, site);
    }

    /// <summary>The pools built once for the run: tables, of which no row has a column.</summary>
    private IEnumerable<string> PoolTables =>
        _poolFields.Keys.Where(name => !_rowPools.ContainsKey(name));

    /// <summary>TDC225: a <c>field == other</c> filter no member can pass, or null.</summary>
    /// <remarks>
    /// What can be said before a single value exists: the member's field and the other side of the
    /// <c>==</c> each draw from a set the config writes down, and when those two sets do not
    /// overlap the filter can never match — not on some row, on every row. The run already refuses
    /// that, on row one, after building the pool; saying it at check time costs nothing.
    /// Only DISJOINT sets are reported: a value that is merely rare is a refusal waiting for the
    /// row that draws it, and <c>percent="100,0"</c> may never draw it at all.
    /// </remarks>
    private Diagnostic? NeverMatches(
        string expression, string pool, string field, string other, int line, int column,
        string? enclosing, bool quoted)
    {
        if (!_poolFieldValues.TryGetValue(pool, out Dictionary<string, List<string>>? byField)
            || !byField.TryGetValue(field, out List<string>? fieldValues)
            || fieldValues.Count == 0)
        {
            return null;
        }

        // A name no sequence has is a bare word, and the expression language reads a bare word
        // as its own text — that is how filter="clinic == North" says "northern only". So it
        // is a set of exactly one value.
        //
        // Inside a pool the names are the pool's own; at the top level they are the run's,
        // which a pool's fields are not. Read among every name, a field of a pool was a column
        // wherever the filter stood.
        bool isColumn;
        List<string>? columnValues;
        if (enclosing is not null
            && _rowPoolColumns.TryGetValue(enclosing, out List<string>? row) && row.Contains(other))
        {
            // A member of a pool with a lifetime reads a column of its row like any filter at the
            // top.
            isColumn = true;
            columnValues = _finiteValues.GetValueOrDefault(other);
        }
        else if (enclosing is not null)
        {
            isColumn = _poolFields.GetValueOrDefault(enclosing)?.Contains(other) ?? false;
            if (!isColumn && !quoted && _rowReadingPools.Contains(enclosing)
                && _declaredAboveOrder.Contains(other))
            {
                return null; // declared below the pool, and TDC240 says so
            }

            columnValues =
                _poolFieldValues.GetValueOrDefault(enclosing)?.GetValueOrDefault(other);
        }
        else
        {
            bool poolOnly = _poolFields.Values.Any(names => names.Contains(other));
            isColumn = _envNames.Contains(other)
                || (_declaredNames.Contains(other) && !poolOnly);
            columnValues = _finiteValues.GetValueOrDefault(other);
        }

        // In quotes it is a word whatever the columns are called.
        isColumn &= !quoted;
        List<string>? otherValues = isColumn ? columnValues : new List<string> { other };
        if (otherValues is null || otherValues.Count == 0)
        {
            return null;
        }

        // Compared the way `==` compares two texts, so the check cannot refuse a config
        // the run would have answered. Raw text refused `code == Want` where the members
        // hold 01,02,03 and the column produces 1,2,3 — the same question written with one
        // extra term matched every row.
        var fieldKeys = new HashSet<string>(fieldValues.Select(MatchKey.Of), StringComparer.Ordinal);
        if (otherValues.Any(v => fieldKeys.Contains(MatchKey.Of(v))))
        {
            return null;
        }

        string message = isColumn
            ? $"filter=\"{expression}\" can never match — no value \"{other}\" produces is a "
                + $"\"{field}\" any member of pool \"{pool}\" could hold"
            : $"filter=\"{expression}\" can never match — no member of pool \"{pool}\" holds "
                + $"\"{field}\" = \"{other}\"";
        string produced = isColumn
            ? $"\"{other}\" produces: " + string.Join(", ", otherValues) + ". "
            : string.Empty;
        return Diagnostic.Error(
            "TDC225",
            message,
            $"\"{field}\" is drawn from: " + string.Join(", ", fieldValues) + ". "
                + produced
                + "A filter narrows the members a row may draw from, and every row would be "
                + "left with none.",
            line,
            column);
    }

    /// <summary>What a pool says about itself before its members are walked.</summary>
    private readonly Dictionary<TDCParser.OpenCloseElementContext, List<Diagnostic>> _poolHead = new();

    /// <summary>What a pool says about itself after its members are walked.</summary>
    private readonly Dictionary<TDCParser.OpenCloseElementContext, List<Diagnostic>> _poolTail = new();

    /// <summary>The pools the walk has entered, so the second time one is met it is left.</summary>
    private readonly HashSet<TDCParser.OpenCloseElementContext> _poolsEntered = new();

    /// <summary>Remove and return every diagnostic reported since <paramref name="from"/>.</summary>
    private List<Diagnostic> TakeFrom(int from)
    {
        List<Diagnostic> taken = _diagnostics.GetRange(from, _diagnostics.Count - from);
        _diagnostics.RemoveRange(from, _diagnostics.Count - from);
        return taken;
    }

    /// <summary>One child of a <c>&lt;pool&gt;</c>, as the reference judges it.</summary>
    /// <remarks>
    /// A pool holds members, so anything that is not one is an unknown child of it (TDC010) — a
    /// <c>&lt;gen&gt;</c> included, which belongs one level in. A <c>&lt;data&gt;</c> is the
    /// exception: it is a known tag that joins nothing here (TDC013). <c>&lt;block&gt;</c> has a
    /// reason of its own (TDC230), which says far more. A self-closing
    /// <c>&lt;sequence/&gt;</c> is a member with nothing to draw (TDC036).
    /// </remarks>
    private void CheckPoolChild(TDCParser.ElementContext child)
    {
        string listed = Candidates(PoolChildren);
        if (child.dataElement() is { } data)
        {
            Error(
                "TDC013", "<data> is not allowed directly inside <pool>",
                $"{PlacementHints["data"]} Allowed inside <pool>: {listed}.",
                data.Start.Line, data.Start.Column);
            return;
        }

        TDCParser.OpenCloseElementContext open = child.openCloseElement();
        TDCParser.SelfClosingElementContext self = child.selfClosingElement();
        ParserRuleContext? node = (ParserRuleContext?)open ?? self;
        string? name = open?.name.Text ?? self?.name.Text;
        if (node is null || name is null)
        {
            return;
        }

        if (name != "block" && !PoolChildren.Contains(name))
        {
            ErrorNear(
                "TDC010", $"unknown child of <pool>: \"<{name}>\"",
                $"Allowed inside <pool>: {listed}.", node.Start.Line, node.Start.Column,
                NearTag(name, PoolChildren.OrderBy(a => a, StringComparer.Ordinal)));
        }
        else if (self is not null)
        {
            this.SelfClosingSequence(self);
        }
    }

    /// <summary>
    /// Every sequence-like declaration in <c>&lt;env&gt;</c>, in the order they appear.
    /// </summary>
    /// <remarks>
    /// A <c>&lt;uniq&gt;</c> or <c>&lt;distinct&gt;</c> wrapper is not a declaration of its own — it
    /// says what must hold between the sequences inside it. So its children are flattened into the
    /// same list, and each is checked, named and ordered exactly as if it had been written directly
    /// under <c>&lt;env&gt;</c>. Anything else would make wrapping a sequence change what the
    /// sequence is.
    /// </remarks>
    private List<TDCParser.OpenCloseElementContext> Declarations(
        TDCParser.OpenCloseElementContext env)
    {
        var result = new List<TDCParser.OpenCloseElementContext>();
        var poolsAbove = new List<string>();
        TDCParser.ElementContext[] envChildren = env.content().element();
        for (int index = 0; index < envChildren.Length; index++)
        {
            // Every declaration remembers which child of <env> it came from, so the walk can say
            // what is wrong with the children that declare nothing at their own place.
            int listedBefore = result.Count;
            this.DeclarationsOf(envChildren[index], env, result, poolsAbove);
            for (int i = listedBefore; i < result.Count; i++)
            {
                _envChildOf[result[i]] = index;
            }
        }

        return result;
    }

    /// <summary>Which child of <c>&lt;env&gt;</c> each declaration came from, by position.</summary>
    private readonly Dictionary<TDCParser.OpenCloseElementContext, int> _envChildOf = new();

    /// <summary>What an env-level group says about itself, before its members are walked.</summary>
    private readonly Dictionary<TDCParser.OpenCloseElementContext, List<Diagnostic>> _groupHead = new();

    /// <summary>What is said about one group member just before it is walked (TDC129).</summary>
    private readonly Dictionary<TDCParser.OpenCloseElementContext, List<Diagnostic>> _memberHead = new();

    /// <summary>The declarations one child of <c>&lt;env&gt;</c> contributes, in walk order.</summary>
    private void DeclarationsOf(
        TDCParser.ElementContext child,
        TDCParser.OpenCloseElementContext env,
        List<TDCParser.OpenCloseElementContext> result,
        List<string> poolsAbove)
    {
        TDCParser.OpenCloseElementContext open = child.openCloseElement();
        if (open is null)
        {
            return;
        }

        string tag = open.name.Text;
        if (tag is "sequence" or "mix" or "switch")
        {
            result.Add(open);
        }
        else if (tag == "pool")
        {
            // A pool stands in the list twice, before its members and after them: the walk
            // enters and leaves it there, and says what is wrong with the pool itself at the
            // two points the reference does — its shape before its members, whether it is
            // unique and read after them. A per-row pool is also built there — see
            // RowPoolBoundary.
            bool perRow = Model.RowPoolCount.DeclaresLifetime(Attributes(open.attr()));
            result.Add(open);

            // A pool's members are declarations too — checked exactly as at the top level —
            // but its names are ITS columns, not the run's, so they are recorded separately
            // and kept out of the shared namespace.
            int headFrom = _diagnostics.Count;
            this.CheckPool(open);
            // Only the pools ALREADY seen: a member may draw from one of those and from
            // nothing else, which is what makes a cycle unwritable.
            this.CheckPoolMemberRefs(open, poolsAbove);
            _poolHead[open] = TakeFrom(headFrom);
            int tailFrom = _diagnostics.Count;
            string? declaredPool = Attributes(open.attr()).GetValueOrDefault("name");
            if (!Whitespace.IsBlank(declaredPool) && poolsAbove.Contains(declaredPool))
            {
                // The second pool quietly replaced the first, and the only sign was a
                // TDC193 in the block about a field that "does not exist".
                Error(
                    "TDC241",
                    $"duplicate pool name \"{declaredPool}\"",
                    "A pool is reached by name, so two of them cannot share one. Rename or remove the second.",
                    Line(open),
                    Column(open));
            }
            else if (!Whitespace.IsBlank(declaredPool))
            {
                poolsAbove.Add(declaredPool);
            }

            // A per-row pool is read whole by its row, never drawn from, so "never drawn
            // from" says nothing about it.
            if (!perRow)
            {
                this.CheckPoolIsRead(open);
            }

            _poolTail[open] = TakeFrom(tailFrom);

            // What a member of THIS pool may name in an `if=`: the pool's own names, filled in as
            // the walk leaves it. A condition naming an env column is not merely out of scope —
            // the pool is built before any row exists, so it is constant-false on every member,
            // and the column it guards came out empty on every row. A per-row pool is built
            // inside a row, so the row's columns above it are among them.
            var scope = new List<string>();
            _poolScopes[open] = scope;

            // A malformed count is TDC223's business; here it only means nothing to size.
            long? poolSize = long.TryParse(
                Attributes(open.attr()).GetValueOrDefault("count", "").Trimmed(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out long parsedSize) && parsedSize > 0
                ? parsedSize
                : null;
            // The pool's children in order, as the reference walks them: what is wrong with a
            // child that is not a member is said just before the next member is walked —
            // or, after the last one, before what is wrong with the pool as a whole.
            var pending = new List<Diagnostic>();
            void Member(TDCParser.OpenCloseElementContext node)
            {
                if (poolSize is long size)
                {
                    this._poolMemberSize[node] = size;
                }

                this.poolMemberNodes.Add(node);
                this._poolOfMember[node] = open;
                this._poolMemberScope[node] = scope;
                this._poolMemberPool[node] = declaredPool?.Trimmed() ?? "";
                _memberHead[node] = new List<Diagnostic>(pending);
                pending.Clear();
                result.Add(node);
            }

            foreach (TDCParser.ElementContext member in open.content().element())
            {
                int noteFrom = _diagnostics.Count;
                this.CheckPoolChild(member);
                pending.AddRange(TakeFrom(noteFrom));
                TDCParser.OpenCloseElementContext inner = member.openCloseElement();
                if (inner is null)
                {
                    continue;
                }

                if (inner.name.Text is "sequence" or "mix" or "switch")
                {
                    Member(inner);
                }
                else if (inner.name.Text is "uniq" or "distinct")
                {
                    noteFrom = _diagnostics.Count;
                    this.CheckGroupSize(inner, inner.name.Text, CountGroupMembers(inner));
                    pending.AddRange(TakeFrom(noteFrom));
                    foreach (TDCParser.ElementContext w in inner.content().element())
                    {
                        noteFrom = _diagnostics.Count;
                        if (w.selfClosingElement() is { } stray)
                        {
                            this.SelfClosingSequence(stray);
                        }

                        TDCParser.OpenCloseElementContext wrapped = w.openCloseElement();
                        if (wrapped is not null && wrapped.name.Text == "sequence")
                        {
                            this.CheckEnvGroupMember(wrapped, inner.name.Text);
                        }

                        pending.AddRange(TakeFrom(noteFrom));
                        if (wrapped is not null
                            && wrapped.name.Text is "sequence" or "mix" or "switch")
                        {
                            Member(wrapped);
                        }
                    }
                }
            }

            _poolTail[open].InsertRange(0, pending);
            result.Add(open);
        }
        else if (tag is "uniq" or "distinct")
        {
            // The group stands in the list before its members, and the walk says what is
            // wrong with it there, as the reference does: its body, its size, what its
            // members may not be — then each member, the one-value rule (TDC129) first.
            result.Add(open);
            int headFrom = _diagnostics.Count;
            CheckChildren(
                open.content(), tag, EnvGroupChildren, "TDC010", EnvGroupChildren,
                placement: false);
            CheckGroupSize(open, tag, CountGroupMembers(open));
            var members = new List<TDCParser.OpenCloseElementContext>();
            foreach (TDCParser.ElementContext inner in open.content().element())
            {
                if (inner.openCloseElement() is { } wrapped
                    && wrapped.name.Text is "sequence" or "mix" or "switch")
                {
                    members.Add(wrapped);
                }
            }

            foreach (TDCParser.OpenCloseElementContext member in members)
            {
                if (member.name.Text == "sequence")
                {
                    CheckGroupDerivedMember(member, tag);
                }
            }

            foreach (TDCParser.OpenCloseElementContext member in members)
            {
                CheckGroupHttpMember(member, tag);
            }

            CheckGroupMembersOnGroupPools(open, tag);
            CheckGroupPoolMembers(open, tag, env);
            foreach (TDCParser.ElementContext inner in open.content().element())
            {
                if (inner.selfClosingElement() is { } stray)
                {
                    this.SelfClosingSequence(stray);
                }
            }

            _groupHead[open] = TakeFrom(headFrom);

            // A <mix> or <switch> inside the group is a member and a declaration both —
            // without this the name never exists and every reference reads as undeclared.
            foreach (TDCParser.OpenCloseElementContext member in members)
            {
                if (member.name.Text == "sequence")
                {
                    int memberFrom = _diagnostics.Count;
                    CheckEnvGroupMember(member, tag);
                    _memberHead[member] = TakeFrom(memberFrom);
                }

                result.Add(member);
            }
        }
    }

    /// <summary>How many members a group wraps: every sequence, mix and switch, in either punctuation.</summary>
    private static int CountGroupMembers(TDCParser.OpenCloseElementContext wrapper) =>
        wrapper.content().element().Count(e =>
            (e.openCloseElement()?.name.Text ?? e.selfClosingElement()?.name.Text)
                is "sequence" or "mix" or "switch");

    /// <summary>TDC036 for <c>&lt;sequence name="…"/&gt;</c>: a sequence with nothing to draw.</summary>
    /// <remarks>
    /// The self-closing spelling parses, and then has no <c>&lt;gen&gt;</c> to say how its values
    /// are made — the same complaint as the paired tag with an empty body, which it is.
    /// </remarks>
    private void SelfClosingSequence(TDCParser.SelfClosingElementContext node)
    {
        if (node.name.Text != "sequence")
        {
            return;
        }

        string name = Attributes(node.attr()).GetValueOrDefault("name") ?? "?";
        Error(
            "TDC036", $"<sequence name=\"{name}\"> has no <gen> child",
            "A sequence needs at least one <gen type=\"…\"/> describing how values are produced. For a percentage distribution use a standalone <mix name=\"…\"> in <env>.",
            Line(node), Column(node));
    }

    /// <summary>
    /// What is wrong with one child of <c>&lt;env&gt;</c> that the declaration walk does not
    /// cover, said at its place in the walk: a tag that does not belong, a self-closing sequence,
    /// an assertion, a fixture.
    /// </summary>
    private void CheckEnvChild(TDCParser.ElementContext child)
    {
        CheckChild(child, "env", EnvChildren, "TDC010", EnvChildren);
        if (child.selfClosingElement() is { } self)
        {
            if (self.name.Text == "sequence")
            {
                this.SelfClosingSequence(self);
            }
            else if (self.name.Text == "assert")
            {
                this.CheckAssert(self.attr(), Line(self), Column(self));
            }
        }
        else if (child.openCloseElement() is { } assertion && assertion.name.Text == "assert")
        {
            this.CheckAssertBody(assertion);
            this.CheckAssert(assertion.attr(), Line(assertion), Column(assertion));
        }
        else if (child.openCloseElement() is { } fixture
            && FixtureTagNames.Contains(fixture.name.Text))
        {
            // A fixture holds text and <line>s; anything else was ignored in silence. A <data>
            // written straight into one is not an unknown child — the tag is known and the
            // placement is what is wrong; the renderer only ever walks <line> children.
            CheckFixtureItems(fixture, fixture.name.Text);
        }
    }

    /// <summary>A group whose members draw from a <c>&lt;pool&gt;</c>.</summary>
    /// <remarks>
    /// The group's promise is kept by member IDENTITY here — no two of them hand one row the same
    /// member — because a record has no value of its own to compare. That works, and these are
    /// the three shapes it cannot mean: a reference beside an ordinary sequence, references to
    /// two DIFFERENT pools, and more references than the pool has members. All three used to be
    /// accepted and then do nothing at all.
    /// </remarks>
    private void CheckGroupPoolMembers(
        TDCParser.OpenCloseElementContext wrapper,
        string tag,
        TDCParser.OpenCloseElementContext env)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (TDCParser.ElementContext child in env.content().element())
        {
            TDCParser.OpenCloseElementContext? pool = child.openCloseElement();
            if (pool is null || pool.name.Text != "pool")
            {
                continue;
            }

            IReadOnlyDictionary<string, string> attrs = Attributes(pool.attr());
            string? name = attrs.GetValueOrDefault("name");
            string? raw = attrs.GetValueOrDefault("count");
            if (name is null || raw is null)
            {
                continue;
            }

            if (int.TryParse(raw.Trimmed(), out int n) && n > 0)
            {
                counts[name] = n;
            }
        }

        var pooled = new List<(string Name, string Pool)>();
        var plain = new List<(string Name, TDCParser.OpenCloseElementContext Node)>();
        foreach (TDCParser.ElementContext inner in wrapper.content().element())
        {
            TDCParser.OpenCloseElementContext? member = inner.openCloseElement();
            if (member is null || member.name.Text != "sequence")
            {
                continue;
            }

            string name = Attributes(member.attr()).GetValueOrDefault("name") ?? "?";
            var gens = new List<TDCParser.SelfClosingElementContext>();
            foreach (TDCParser.ElementContext g in member.content().element())
            {
                TDCParser.SelfClosingElementContext? self = g.selfClosingElement();
                if (self is not null && self.name.Text == "gen")
                {
                    gens.Add(self);
                }
            }

            string? pool = null;
            if (gens.Count == 1)
            {
                IReadOnlyDictionary<string, string> genAttrs = Attributes(gens[0].attr());
                if (genAttrs.GetValueOrDefault("type") == "pool")
                {
                    pool = (genAttrs.GetValueOrDefault("value") ?? "").Trimmed();
                }
            }

            if (pool is null)
            {
                plain.Add((name, member));
            }
            else
            {
                pooled.Add((name, pool));
            }
        }

        if (pooled.Count == 0)
        {
            return;
        }

        if (plain.Count > 0)
        {
            Error(
                "TDC302",
                $"<{tag}> mixes <sequence name=\"{plain[0].Name}\">, which draws a value, with "
                + $"<sequence name=\"{pooled[0].Name}\">, which draws a whole member of pool "
                + $"\"{pooled[0].Pool}\" — there is nothing the two can be compared on",
                $"A <{tag}> over pool references compares WHICH MEMBER each row took; over "
                + "ordinary sequences it compares the value. One group does one of the two. To "
                + "keep a value away from a member's field, filter instead: <gen type=\"pool\" "
                + "filter=\"field != Other\"/>.",
                Line(plain[0].Node),
                Column(plain[0].Node));
            return;
        }

        var pools = new List<string>();
        foreach ((_, string pool) in pooled)
        {
            if (!pools.Contains(pool))
            {
                pools.Add(pool);
            }
        }

        if (pools.Count > 1)
        {
            Error(
                "TDC302",
                $"<{tag}> holds references to {pools.Count} different pools "
                + $"({string.Join(", ", pools)}) — a member of one is never a member of another, "
                + "so the group would be satisfied without changing anything",
                "Group the references that draw from the SAME pool. Two pools cannot collide.",
                Line(wrapper),
                Column(wrapper));
            return;
        }

        string only = pools[0];
        if (counts.TryGetValue(only, out int available) && available < pooled.Count)
        {
            Error(
                "TDC302",
                $"<{tag}> puts {pooled.Count} references on pool \"{only}\", which has "
                + $"{available} members — one row cannot give each of them a different one",
                $"Raise count= on <pool name=\"{only}\"> to at least {pooled.Count}, or take a "
                + "reference out of the group.",
                Line(wrapper),
                Column(wrapper));
        }
    }

    /// <summary>
    /// A group of fewer than two sequences constrains nothing.
    /// </summary>
    /// <remarks>
    /// It used to be dropped in silence: check called the config valid and the
    /// run drew repeats anyway. A warning rather than an error — the config
    /// still runs, it just does not do what it was written for.
    /// </remarks>
    private void CheckGroupSize(TDCParser.OpenCloseElementContext wrapper, string tag, int members)
    {
        if (members >= 2)
        {
            return;
        }

        string counted = members == 0 ? "no sequences" : "one sequence";
        string hint = tag == "uniq"
            ? "Put at least two <sequence> members in it, or drop the wrapper and write "
                + "uniq=\"true\" on the one sequence — that draws without replacement."
            : "Put at least two <sequence> members in it, or drop the wrapper: there is nothing "
                + "for a single value to differ from.";

        Warn(
            "TDC221",
            $"<{tag}> wraps {counted} — a group constrains its members against each other, so it "
                + "does nothing here",
            hint,
            wrapper.Start.Line,
            wrapper.Start.Column);
    }

    /// <summary>
    /// A member of an env-level group has to produce one value per row.
    /// </summary>
    /// <remarks>
    /// The constraint is stated between sequences, so a compound has no single value to compare or
    /// to make unique. Refusing is the only honest answer: silently using its first field would
    /// enforce something the config did not ask for.
    /// </remarks>
    private void CheckEnvGroupMember(TDCParser.OpenCloseElementContext sequence, string tag)
    {
        int named = 0;
        int total = 0;
        foreach (TDCParser.ElementContext child in sequence.content().element())
        {
            TDCParser.SelfClosingElementContext self = child.selfClosingElement();
            if (self is not null && self.name.Text == "gen")
            {
                total++;
                if (Attributes(self.attr()).ContainsKey("name"))
                {
                    named++;
                }
            }
        }

        if (named > 0 || total > 1)
        {
            string name = Attributes(sequence.attr()).GetValueOrDefault("name") ?? "?";
            Error(
                "TDC129",
                $"<sequence name=\"{name}\"> inside a config-level <{tag}> must produce a single "
                + "value",
                $"A <{tag}> around sequences uses one value per sequence. Use a simple <gen> or a "
                + "<switch> sequence, not a compound (multi-field) one.",
                Line(sequence), Column(sequence));
        }
    }

    /// <summary>A <c>&lt;uniq&gt;</c> or <c>&lt;distinct&gt;</c> member that calls a web service — TDC314.</summary>
    /// <remarks>
    /// <c>&lt;uniq&gt;</c> MOVES values between rows, and a service's answer belongs to the row it
    /// was asked for: measured on the reference, 197 of 200 hashes beside their password column
    /// landed on another row. <c>&lt;distinct&gt;</c> asks for another value, and a service answers
    /// each row once, so every retry was the same request again. Anywhere inside the member counts.
    /// </remarks>
    private void CheckGroupHttpMember(TDCParser.OpenCloseElementContext member, string tag)
    {
        Antlr4.Runtime.ParserRuleContext? gen = FirstHttpGen(member);
        if (gen is null)
        {
            return;
        }

        string name = Attributes(member.attr()).GetValueOrDefault("name") ?? "?";
        string why = tag == "uniq"
            ? "the group moves values between rows, and an answer belongs to the row it was asked for"
            : "the group asks for another value, and a service answers each row once";
        Error(
            "TDC314",
            $"<{member.name.Text} name=\"{name}\"> calls a web service (type=\"http\"), which "
            + $"cannot be a member of <{tag}>: {why}",
            $"Put the <{tag}> around the columns the service reads (in=) and leave the http column "
            + "outside it \u2014 it follows its inputs. To require the answers themselves to differ, "
            + "write uniq=\"true\" on the http sequence: the run checks them and stops at the first "
            + "repeat.",
            gen.Start.Line,
            gen.Start.Column);
    }

    /// <summary>
    /// <c>parent=</c> on a column built for the whole run — <c>running</c>, <c>stat</c>, or a
    /// formula that reads <c>prev()</c> (TDC315).
    /// </summary>
    /// <remarks>
    /// The four derived columns used to skip the parent filter altogether: the column came out on
    /// every row and <c>check</c> called the config valid. A plain formula and a date offset read
    /// only their own row, so they now follow the parent. These three read the rows around this
    /// one, and "only the rows the parent picked" could mean two different columns — so it is
    /// refused rather than guessed, with the form that says which.
    /// </remarks>
    private void CheckParentOnWholeColumn(TDCParser.OpenCloseElementContext open, string parent)
    {
        var gens = new List<IReadOnlyDictionary<string, string>>();
        foreach (TDCParser.ElementContext child in open.content().element())
        {
            TDCParser.SelfClosingElementContext? self = child.selfClosingElement();
            if (self is not null && self.name.Text == "gen")
            {
                gens.Add(Attributes(self.attr()));
            }

            TDCParser.OpenCloseElementContext? inner = child.openCloseElement();
            if (inner is not null && inner.name.Text == "gen")
            {
                gens.Add(Attributes(inner.attr()));
            }
        }

        // Only the whole-sequence form: a branch or a part already meets TDC295.
        if (gens.Count != 1)
        {
            return;
        }

        IReadOnlyDictionary<string, string> gen = gens[0];
        if (gen.ContainsKey("if") || gen.ContainsKey("name"))
        {
            return;
        }

        string type = gen.GetValueOrDefault("type") ?? "";
        bool prev = type == "formula" && CallsPrev(gen.GetValueOrDefault("expr") ?? "");
        if (type != "running" && type != "stat" && !prev)
        {
            return;
        }

        string what = prev ? "a formula that reads prev()" : $"a type=\"{type}\" column";
        string reads = type == "stat" ? "every row of the run" : "the rows before this one";
        string hint = prev
            ? "Write the condition into the expression instead: expr=\"Status == 'paid' ? "
              + "prev(Total, 0) + Amount : prev(Total, 0)\" carries the total over the rows it skips."
            : $"Put parent=\"{parent}\" on the column it reads (of=) instead: a "
              + (type == "stat" ? "statistic" : "running total")
              + " skips an empty cell, so it then covers exactly the rows the parent picked.";
        (int line, int column) = At(open, "parent");
        Error(
            "TDC315",
            $"parent=\"{parent}\" cannot filter {what}: it reads {reads}, not one row",
            hint,
            line,
            column);
    }

    /// <summary>The first <c>&lt;gen type="http"&gt;</c> anywhere under <paramref name="node"/>.</summary>
    private static Antlr4.Runtime.ParserRuleContext? FirstHttpGen(TDCParser.OpenCloseElementContext node)
    {
        foreach (TDCParser.ElementContext child in node.content().element())
        {
            TDCParser.SelfClosingElementContext? self = child.selfClosingElement();
            if (self is not null && self.name.Text == "gen"
                && Attributes(self.attr()).GetValueOrDefault("type") == "http")
            {
                return self;
            }

            TDCParser.OpenCloseElementContext? open = child.openCloseElement();
            if (open is null)
            {
                continue;
            }

            if (open.name.Text == "gen" && Attributes(open.attr()).GetValueOrDefault("type") == "http")
            {
                return open;
            }

            Antlr4.Runtime.ParserRuleContext? inner = FirstHttpGen(open);
            if (inner is not null)
            {
                return inner;
            }
        }

        return null;
    }

    /// <summary>A DERIVED column inside a <c>&lt;uniq&gt;</c> or <c>&lt;distinct&gt;</c> group.</summary>
    /// <remarks>
    /// <para>A group is a rearrangement: it keeps every member's multiset of values and permutes
    /// the columns until each record is unique. Sound for drawn columns — a draw means the same
    /// wherever it lands — and destructive for a derived one, whose value is a statement ABOUT the
    /// row it was computed for. Measured on the reference, <c>&lt;uniq&gt;</c> over <c>A</c> (1..5)
    /// and <c>F = A * 10</c> gave <c>2|20  3|20  3|30  2|30  5|50</c>: two rows of five saying that
    /// ten times three is twenty, with <c>check</c> calling the config valid.</para>
    ///
    /// <para>A <c>&lt;compute&gt;</c> is the same case from the other side — <c>f(x)</c> is
    /// <c>f(x)</c>, so it has no pool to draw from and no column of its own to rearrange.</para>
    /// </remarks>
    private void CheckGroupDerivedMember(TDCParser.OpenCloseElementContext sequence, string tag)
    {
        string name = Attributes(sequence.attr()).GetValueOrDefault("name") ?? "?";
        foreach (TDCParser.ElementContext child in sequence.content().element())
        {
            TDCParser.OpenCloseElementContext open = child.openCloseElement();
            if (open is not null && open.name.Text == "compute")
            {
                Error(
                    "TDC296",
                    $"<sequence name=\"{name}\"> holds a <compute>, which cannot be a member of "
                    + $"<{tag}>: it derives its value from other columns, so it has nothing of its "
                    + "own to rearrange and cannot keep the group's promise",
                    $"Put the <{tag}> around the <gen> sequences the <compute> READS. Its value "
                    + "follows them, so arranging the inputs arranges the result.",
                    Line(open), Column(open));
                return;
            }

            TDCParser.SelfClosingElementContext gen = child.selfClosingElement();
            if (gen is null || gen.name.Text != "gen")
            {
                continue;
            }

            IReadOnlyDictionary<string, string> attrs = Attributes(gen.attr());
            string? type = attrs.GetValueOrDefault("type");
            if (!IsDerived(type, attrs))
            {
                continue;
            }

            string described = type == "date"
                ? "a date measured from another column (of=)"
                : $"a type=\"{type}\" column";
            Error(
                "TDC296",
                $"<sequence name=\"{name}\"> holds {described}, which cannot be a member of "
                + $"<{tag}>: the group rearranges finished columns, and a computed value moved to "
                + "another row no longer describes that row",
                $"Put the {tag} group around the columns this one READS, and leave the computed "
                + "column outside it. It follows whatever the group arranges, so it stays true row "
                + "by row.",
                Line(gen), Column(gen));
            return;
        }
    }

    /// <summary>A <c>&lt;gen&gt;</c> whose whole COLUMN is read from other columns rather than drawn.</summary>
    /// <remarks>
    /// A date is on the list only when <c>of=</c> makes it one: without it a date draws like
    /// anything else.
    /// </remarks>
    private static bool IsDerived(string? type, IReadOnlyDictionary<string, string> attrs) =>
        type switch
        {
            "formula" or "running" or "stat" => true,
            "date" => (attrs.GetValueOrDefault("of") ?? "").Trimmed().Length > 0,
            _ => false,
        };

    /// <summary><c>expr=</c> is what a formula IS, and every name in it must be declared above.</summary>
    private void CheckFormula(
        TDCParser.SelfClosingElementContext gen,
        IReadOnlyDictionary<string, string> attrs,
        string? type,
        string place)
    {
        if (type != "formula")
        {
            return;
        }

        string source = (attrs.GetValueOrDefault("expr") ?? "").Trimmed();
        if (source.Length == 0)
        {
            // An ABSENT attribute has no value to underline, so the tag is the target —
            // as for every other missing-attribute refusal. Pointing at type= put the
            // caret on the one thing written correctly.
            (int line, int column) = (Line(gen), Column(gen));
            Error(
                "TDC294", "<gen type=\"formula\"> does not say what to compute",
                "Add expr=\"…\" — the arithmetic this column is, written the way an if= condition is written: expr=\"0.75 * Height - 58\".",
                line, column);
            return;
        }

        (int el, int ec) = At(gen, "expr");

        // Before the parser gets a chance to blame the "&": a config is XML-SHAPED and not XML, so
        // `&amp;&amp;` is five literal characters, and a parse error pointing at a character the
        // author never typed explains nothing.
        var entity = XmlEntity(source);
        if (entity is not null)
        {
            Error(
                "TDC294",
                $"expr=\"{source}\": nothing is expanded here, so \"{entity.Value.Found}\" is "
                    + $"{entity.Value.Found.Length} literal characters, not \"{entity.Value.Means}\"",
                $"Write {entity.Value.Means} directly \u2014 TDC reads the characters as typed, and the "
                    + "raw character is what the expression parser reads.",
                el, ec);
            return;
        }

        // Text the expression parser cannot read at all is the formula's own refusal. Two
        // expressions side by side, and one nested past the ceiling, DO parse in the reference;
        // the little language's own check below says what is wrong with them.
        try
        {
            Expr.Expr.Parse(source);
        }
        catch (ArgumentException e)
        {
            if (e.Message != Expr.Expr.NotOneExpression
                && !e.Message.StartsWith("nests deeper than", StringComparison.Ordinal))
            {
                Error(
                    "TDC294", $"expr=\"{source}\" is not an expression: {e.Message}",
                    "The same little language as if= \u2014 see the expressions reference.",
                    el, ec);
                return;
            }
        }

        try
        {
            Generators.Formula.DecimalsOf(attrs);
        }
        catch (ArgumentException e)
        {
            (int dl, int dc) = At(gen, "decimals");
            Error(
                "TDC294", e.Message,
                "decimals= rounds the answer. Without it the value prints in full.",
                dl, dc);
        }

        CheckParamNames(gen, "expr", source, place);
    }

    /// <summary>A derived column in a place it cannot mean anything.</summary>
    /// <remarks>
    /// <c>running</c>, <c>stat</c> and a formula that reads <c>prev()</c> are WHOLE columns — the
    /// rows before this one, or all of them — so they must be a <c>&lt;sequence&gt;</c> of their
    /// own. A plain formula and a date offset read only their own row, so a branch (a
    /// <c>&lt;case&gt;</c>, an <c>if=</c> branch) can hold them. None of the four is a part or a
    /// field of a record: a record's parts are drawn and rearranged together, and a computed value
    /// moved to another row no longer describes it.
    /// </remarks>
    private void CheckDerivedPlace(
        TDCParser.SelfClosingElementContext gen,
        IReadOnlyDictionary<string, string> attrs,
        string? type,
        string place)
    {
        if (place == "sequence")
        {
            return;
        }

        if (!IsDerived(type, attrs))
        {
            return;
        }

        bool wholeRun = type is "running" or "stat"
            || (type == "formula" && CallsPrev(attrs.GetValueOrDefault("expr") ?? ""));
        bool inRecord = place is "part" or "field";
        if (!wholeRun && !inRecord)
        {
            return;
        }

        bool carriesIf = attrs.ContainsKey("if");
        (int line, int column) = At(gen, place == "branch" && carriesIf ? "if" : "type");
        string what = type == "date"
            ? "a date measured from another column (of=)"
            : type == "formula" && wholeRun
                ? "a type=\"formula\" column that reads prev()"
                : $"a type=\"{type}\" column";
        string where = place == "branch" && carriesIf ? "carry if=" : PlaceWhere(place);
        string message;
        string hint;
        if (wholeRun)
        {
            message = $"{what} is built for the whole run, so it cannot {where}";
            hint = place == "branch" && carriesIf
                ? "It reads other columns in declaration order and produces one column, not a "
                    + "value chosen per row. Put the condition where the value is USED \u2014 "
                    + "`<data if=\"\u2026\">` \u2014 or compute the column unconditionally and "
                    + "branch on it afterwards."
                : "It reads other columns in declaration order and produces one column. Declare "
                    + "it as a <sequence> of its own, above this one, and use it here by name "
                    + "\u2014 ${{Total}} in a <data>, or Total inside a formula.";
        }
        else
        {
            message = $"{what} is computed from other columns, so it cannot {where}";
            hint = "Declare it as a <sequence> of its own and put it into the record where the "
                + "record is printed: <data>ID-${{Total}}</data>.";
        }

        Error("TDC295", message, hint, line, column);
    }

    /// <summary>Does this expression call <c>prev()</c> at all? Unparseable text answers no (TDC294).</summary>
    private static bool CallsPrev(string source)
    {
        try
        {
            return CallsPrev(Expr.Expr.Parse(source));
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool CallsPrev(Expr.Expr root) =>
        Expr.Chain.EachNode(root).Any(node => node is Expr.Expr.Call { Callee: "prev" });

    /// <summary>
    /// TDC328: <c>repeat=</c> beside a reading of the file that hands each row exactly ONE value.
    /// </summary>
    /// <remarks>
    /// <c>read="quantile" sample="exact"</c> deals each row one stratum of the distribution, which
    /// is how the column comes to cover it evenly; <c>row="K"</c> gives each row one line of the
    /// file, and every field on the link reads that same line. A repeating cell asks for several
    /// values, and neither reading has a second one to give. Left to the engines, the in-memory
    /// one repeated the single answer (or stopped on a link with an internal error) while the
    /// streaming ones dropped <c>repeat=</c> — three different columns from one config. It points
    /// at <c>repeat=</c> because the reading is the part the author chose the file for; the drawn
    /// quantile and an unlinked file both repeat.
    /// </remarks>
    private void CheckOneValueReadingRepeat(
        TDCParser.SelfClosingElementContext gen,
        IReadOnlyDictionary<string, string> attrs,
        string? type)
    {
        if (type != "file")
        {
            return;
        }

        string repeat = (attrs.GetValueOrDefault("repeat") ?? "").Trimmed();
        if (repeat.Length == 0)
        {
            return;
        }

        (int line, int column) = At(gen, "repeat");
        if ((attrs.GetValueOrDefault("read") ?? "").Trimmed() == "quantile"
            && (attrs.GetValueOrDefault("sample") ?? "").Trimmed() == "exact")
        {
            Error(
                "TDC328",
                $"repeat=\"{repeat}\" cannot be combined with read=\"quantile\" sample=\"exact\"",
                "sample=\"exact\" deals each row one stratum of the distribution, so the column "
                + "covers it evenly; a row holding several values has no stratum of its own for "
                + "each. Drop sample=\"exact\" to draw every value from the distribution, or drop "
                + "repeat=.",
                line, column);
        }

        if ((attrs.GetValueOrDefault("row") ?? "").Trimmed().Length > 0)
        {
            Error(
                "TDC328",
                $"repeat=\"{repeat}\" cannot be combined with row=",
                "row= gives each row one line of the file, and every field on the link reads that "
                + "same line; a cell holding several values has no single line to share. Drop "
                + "repeat= to keep the record together, or drop row= to repeat this column on its "
                + "own.",
                line, column);
        }
    }

    /// <summary><c>read="quantile"</c> — the file as a sorted sample rather than a bag of values.</summary>
    /// <remarks>
    /// Everything refused here asks for TWO readings of one file at once. <c>weight=</c> says the
    /// shares live in a second column; <c>read="quantile"</c> says the values ARE the distribution.
    /// <c>row=</c> links several columns to one LINE, and a quantile answer is a point between two
    /// of them. <c>order="sequential"</c> walks the list in order, which a distribution has no
    /// notion of.
    /// </remarks>
    private void CheckQuantileRead(
        TDCParser.SelfClosingElementContext gen,
        IReadOnlyDictionary<string, string> attrs,
        string? type)
    {
        if (type != "file")
        {
            return;
        }

        string read = (attrs.GetValueOrDefault("read") ?? "").Trimmed();
        string sample = (attrs.GetValueOrDefault("sample") ?? "").Trimmed();

        if (attrs.ContainsKey("read") && read != "quantile")
        {
            (int line, int column) = At(gen, "read");
            Error(
                "TDC297",
                $"read=\"{read}\" is not a way of reading a file \u2014 the only one is "
                + "\"quantile\"",
                "Leave read= off to pick one of the file's values at random, or write "
                + "read=\"quantile\" to read the file as a sorted sample and land anywhere on it.",
                line, column);
            return;
        }

        if (attrs.ContainsKey("sample") && sample != "exact")
        {
            (int line, int column) = At(gen, "sample");
            Error(
                "TDC297",
                $"sample=\"{sample}\" is not a sampling mode \u2014 the only one is \"exact\"",
                "Leave sample= off to draw from the distribution row by row, or write "
                + "sample=\"exact\" to sweep it evenly so the run reproduces the sample with no "
                + "sampling noise.",
                line, column);
        }

        if (attrs.ContainsKey("sample") && read != "quantile")
        {
            (int line, int column) = At(gen, "sample");
            Error(
                "TDC297", "sample= only means something beside read=\"quantile\"",
                "It chooses between drawing from the distribution and sweeping it evenly, and a "
                + "file read as a plain list of values has no distribution to sweep.",
                line, column);
        }

        if (read != "quantile")
        {
            return;
        }

        CheckDecimalsAttr(gen, attrs);

        foreach ((string name, string why, string hint) in new[]
        {
            ("weight",
                "weight= puts the shares in a COLUMN beside the values, and read=\"quantile\" "
                + "says the values are the distribution themselves \u2014 how often one appears "
                + "in the file IS its share",
                "Keep one of the two readings. A countable value — a city, a status, a number of orders — wants weight= and its exact quota; a measured one wants the quantile read, which also fills in the values "
                + "between the observations."),
            ("row",
                "row= links several columns to one LINE of the file, and a quantile answer is not "
                + "a line: it is a point between two of them",
                "To keep a record together, read the file as lines with row= and leave read= off."),
        })
        {
            if ((attrs.GetValueOrDefault(name) ?? "").Trimmed().Length == 0)
            {
                continue;
            }

            (int line, int column) = At(gen, name);
            Error(
                "TDC297", $"{name}= cannot be combined with read=\"quantile\": {why}", hint,
                line, column);
        }

        if ((attrs.GetValueOrDefault("order") ?? "").Trimmed() == "sequential")
        {
            (int line, int column) = At(gen, "order");
            Error(
                "TDC297", "order=\"sequential\" cannot be combined with read=\"quantile\"",
                "Walking a list in order and sampling a distribution are different jobs: one hands "
                + "out the file's lines one after another, the other says where on the sorted "
                + "sample a row lands.",
                line, column);
        }
    }

    /// <summary>
    /// A <c>&lt;compute&gt;</c> sequence's tree, checked against everything declared so far.
    /// </summary>
    /// <remarks>
    /// Its <c>&lt;field&gt;</c> references can only name a sequence that already exists — the value
    /// is derived from the row, and a row is built in declaration order.
    /// </remarks>
    private void CheckComputeBody(TDCParser.OpenCloseElementContext sequence)
    {
        foreach (TDCParser.ElementContext child in sequence.content().element())
        {
            TDCParser.OpenCloseElementContext open = child.openCloseElement();
            if (open is null || open.name.Text != "compute")
            {
                continue;
            }

            var known = new HashSet<string>(_declaredNames, StringComparer.Ordinal);
            known.UnionWith(Checks.RowBuiltins);
            new ComputeCheck(_diagnostics).Check(open, known);
        }
    }

    /// <summary>
    /// The sequence whose named gens are fields while its body is walked; null in a conditional
    /// body, whose branches make none, and in an unnamed one.
    /// </summary>
    private string? _fieldOwner;

    /// <summary>
    /// The fields of the body being walked, declared once all of them are checked: the fields of one
    /// record are built together, so none of them is above another.
    /// </summary>
    private readonly List<string> _fieldsRead = new();

    /// <summary>A name the body being walked declares, in the reference's order.</summary>
    /// <remarks>
    /// Straight onto <see cref="_declaredAboveOrder"/>: a condition later in the same body reads
    /// it as declared above, and so does every "Declared above" hint after it.
    /// </remarks>
    private void DeclareBodyName(string path, bool field)
    {
        _declaredNames.Add(path);
        if (field)
        {
            _declaredFields.Add(path);
        }

        _declaredAboveOrder.Add(path);
    }

    /// <summary>A named <c>&lt;gen&gt;</c> of a body that is not conditional, once it is checked.</summary>
    /// <remarks>
    /// Declared whatever its checks said — even of a type nobody knows — so a reference to it is
    /// not a second error. A duplicate is reported instead and declares nothing more.
    /// </remarks>
    private void DeclareField(TDCParser.SelfClosingElementContext gen)
    {
        if (_fieldOwner is not null
            && Attributes(gen.attr()).TryGetValue("name", out string? field)
            && !Whitespace.IsBlank(field))
        {
            _fieldsRead.Add(_fieldOwner + "." + field);
        }
    }

    /// <summary>Whether a sequence body holds a <c>&lt;gen&gt;</c>, directly or in a <c>&lt;distinct&gt;</c>.</summary>
    private bool HasSequenceGen(TDCParser.OpenCloseElementContext sequence)
    {
        foreach (TDCParser.ElementContext child in sequence.content().element())
        {
            if (GenNodeOf(child) is not null)
            {
                return true;
            }

            TDCParser.OpenCloseElementContext inner = child.openCloseElement();
            if (inner is not null && inner.name.Text == "distinct"
                && inner.content().element().Any(e => GenNodeOf(e) is not null))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A named <c>&lt;data&gt;</c> is a constant field and a real column, so a reference to it must
    /// not read as a typo for a sequence nobody declared.
    /// </summary>
    /// <remarks>
    /// Under the trimmed name: the rule the builder registers the column by. A
    /// <c>&lt;distinct&gt;</c> groups gens without changing what the body means, so a constant
    /// inside one is still a field of a composed or compound body; beside <c>if=</c> branches the
    /// reference reads only the constants written directly in the sequence.
    /// </remarks>
    private void DeclareConstantFields(
        TDCParser.OpenCloseElementContext element, string name, bool intoDistinct)
    {
        foreach (TDCParser.ElementContext child in element.content().element())
        {
            if (child.dataElement() is { } data)
            {
                string? constantName = ConfigBuilder.ConstantFieldName(data);
                if (constantName is not null)
                {
                    DeclareBodyName(name + "." + constantName, field: true);
                }

                continue;
            }

            TDCParser.OpenCloseElementContext inner = child.openCloseElement();
            if (intoDistinct && inner is not null && inner.name.Text == "distinct")
            {
                DeclareConstantFields(inner, name, intoDistinct);
            }
        }
    }

    /// <summary>Bytes a value costs while <c>uniq</c> holds the column — MEASURED.</summary>
    private const long UniqBytesPerValue = 250;

    /// <summary>Where to start talking, matching <c>&lt;pool&gt;</c>'s TDC234 threshold.</summary>
    private const long UniqWarnRows = 100_000;

    /// <summary>
    /// <c>uniq</c> over many rows holds the whole column in memory — say so before the run.
    /// <para>A <c>&lt;pool&gt;</c> has warned since TDC234; <c>uniq</c> does the same thing and
    /// said nothing. 250 bytes a value is measured — peak RSS against row count, the slope over an
    /// eight-fold range; the table is in <c>typescript/src/validator/uniq-memory.ts</c>.</para>
    /// <para>Not for a counter: it holds no column (see <see cref="DrawsCounter"/>).</para>
    /// </summary>
    private void CheckUniqMemory(TDCParser.OpenCloseElementContext open, string? name)
    {
        IReadOnlyDictionary<string, string> attrs = Attributes(open.attr());
        if (attrs.GetValueOrDefault("uniq", "").Trimmed().ToLowerInvariant() != "true"
            || DrawsCounter(open))
        {
            return;
        }

        // Inside a <pool> the column is the pool's, built once before the run: it holds the
        // pool's count of values, whatever the run's count is.
        bool inPool = this.poolMemberNodes.Contains(open);
        long count;
        if (inPool)
        {
            if (!this._poolMemberSize.TryGetValue(open, out count))
            {
                return;
            }
        }
        else
        {
            count = _envCount;
        }

        // A compound of text lists is laid out on disk and holds no column, so it is worth a word
        // only when <env> asks for the in-memory engine by name.
        bool onDisk = !inPool && LaidOutOnDisk(open);
        if (count < UniqWarnRows || (onDisk && !_inMemory))
        {
            return;
        }

        double mb = count * (double)UniqBytesPerValue / 1024 / 1024;
        string size = mb >= 1024
            ? $"{mb / 1024:F1} GB"
            : $"{Math.Round(mb):N0} MB";
        Warn(
            "TDC299",
            $"uniq on \"{name ?? "?"}\" costs about {size} at {count:N0} "
            + (inPool
                ? "pool members — memory that follows the pool's count"
                : "rows — memory that follows the row count"),
            WhyHeld(inPool, onDisk),
            Line(open), Column(open));
    }

    /// <summary>
    /// Is the sequence's own value a counter? It never repeats, so <c>uniq</c> on it holds no column:
    /// no row has to remember what another one printed.
    /// </summary>
    private static bool DrawsCounter(TDCParser.OpenCloseElementContext open)
    {
        var drawn = new List<string?>();
        foreach (TDCParser.ElementContext child in open.content().element())
        {
            TDCParser.AttrContext[]? nodes =
                child.openCloseElement()?.attr() ?? child.selfClosingElement()?.attr();
            if (nodes is null)
            {
                continue;
            }

            IReadOnlyDictionary<string, string> attrs = Attributes(nodes);
            if (!attrs.ContainsKey("name"))
            {
                drawn.Add(attrs.GetValueOrDefault("type"));
            }
        }

        return drawn.Count == 1 && drawn[0] is "increment" or "decrement";
    }

    /// <summary>A sequence must actually produce something, and a compound must name its fields.</summary>
    private void CheckSequenceBody(TDCParser.OpenCloseElementContext open, string? name)
    {
        var gens = new List<IReadOnlyDictionary<string, string>>();
        // Attributes and a position, rather than the typed node: a <gen> reaches here in
        // either punctuation, and pointing at it is all this list is ever used for.
        var genNodes = new List<GenNode>();
        bool hasCompute = false;
        TDCParser.OpenCloseElementContext? computeEl = null;
        foreach (TDCParser.ElementContext child in open.content().element())
        {
            GenNode? self = GenNodeOf(child);
            if (self is not null)
            {
                gens.Add(Attributes(self.Attrs));
                genNodes.Add(self);
                continue;
            }

            TDCParser.OpenCloseElementContext inner = child.openCloseElement();
            if (inner is null)
            {
                continue;
            }

            if (inner.name.Text == "compute")
            {
                hasCompute = true;
                computeEl = inner;
            }
            else if (inner.name.Text == "distinct")
            {
                foreach (TDCParser.ElementContext g in inner.content().element())
                {
                    GenNode? gen = GenNodeOf(g);
                    if (gen is not null)
                    {
                        gens.Add(Attributes(gen.Attrs));
                        genNodes.Add(gen);
                    }
                }
            }
        }

        if (hasCompute && gens.Count > 0)
        {
            // One <sequence>, two producers. The engine cannot honour both, and the five
            // implementations did not even agree on which one to drop — same config,
            // different data. Refuse instead.
            Error(
                "TDC219",
                $"<compute> cannot sit beside a <gen> in <sequence name=\"{name ?? "?"}\"> \u2014 "
                    + "one of the two would be dropped",
                "A sequence either DERIVES its value with <compute> or DRAWS it with <gen>. "
                    + "Move the <compute> into its own <sequence> and read the drawn one from "
                    + "it with <field name=\"\u2026\"/>.",
                Line(computeEl!), Column(computeEl!));
        }

        // The <compute> tree is judged only where it is the producer: beside a <gen> the TDC219
        // above is the one refusal. Its own errors come before the uniq= one, as the reference
        // reports them.
        if (hasCompute && gens.Count == 0)
        {
            CheckComputeBody(open);
            UniqUnsupported(open, name, "<compute> processes the values it reads rather than drawing any of its own, so it cannot promise uniqueness");

            // A <compute> sequence is judged by its compute tree, and nothing else in it is
            // reported — the reference stops here.
            return;
        }

        // An invented tag here used to pass in SILENCE: the config validated, exit 0, and
        // the run went ahead as if the tag had done something.
        // MisplacedInSequence is handled by the dedicated loop below, which also counts
        // them so TDC036 stays quiet. Reporting them here as well printed the same TDC013
        // twice — invisible in the full report, obvious once the brief output put the two
        // lines together.
        var seqPasses = new HashSet<string>(SequenceChildren);
        seqPasses.UnionWith(MisplacedInSequence);

        // A <uniq> wrapper here is let through as the reference lets it through: its body is
        // checked below, and with no <gen> beside it the sequence is TDC036 — never offered as
        // allowed, since uniq="true" on the <sequence> is the spelling that works.
        seqPasses.Add("uniq");
        int unknownFrom = _diagnostics.Count;
        CheckChildren(open.content(), "sequence", seqPasses, "TDC010", SequenceChildren);

        // An unknown child already says what is wrong with this body, so "has no <gen>" on top
        // of it would name a symptom of the same mistake — as for a misplaced one below.
        int unknown = _diagnostics.Count - unknownFrom;
        foreach (TDCParser.ElementContext c in open.content().element())
        {
            TDCParser.OpenCloseElementContext w = c.openCloseElement();
            if (w is not null && (w.name.Text == "distinct" || w.name.Text == "uniq"))
            {
                // The wrapper is allowed here, but its own body was never looked at.
                CheckChildren(
                    w.content(), w.name.Text, DistinctChildren, "TDC010", DistinctChildren,
                    placement: false);
            }
        }

        // A <sequence> holds only <gen> (optionally wrapped in <distinct>). A construct that belongs
        // at env level is a placement mistake — saying so beats letting it fall through to a
        // confusing "no <gen>", which names a symptom rather than the cause.
        int misplaced = unknown;
        foreach (TDCParser.ElementContext child in open.content().element())
        {
            string? tag = null;
            ParserRuleContext? node = null;
            if (child.mapElement() is { } map)
            {
                tag = "map";
                node = map;
            }
            else if (child.openCloseElement() is { } oc)
            {
                tag = oc.name.Text;
                node = oc;
            }
            else if (child.selfClosingElement() is { } sc)
            {
                tag = sc.name.Text;
                node = sc;
            }

            if (tag is not null && MisplacedInSequence.Contains(tag))
            {
                Error(
                    "TDC013", $"<{tag}> is not allowed directly inside <sequence>",
                    PlacementHints.GetValueOrDefault(tag, "")
                    + $" Allowed inside <sequence>: {string.Join(", ", SequenceChildren.OrderBy(a => a, StringComparer.Ordinal))}.",
                    node!.Start.Line, node.Start.Column);
                misplaced++;
            }
        }

        if (gens.Count == 0 && !hasCompute && misplaced == 0)
        {
            Error(
                "TDC036", $"<sequence name=\"{name ?? "?"}\"> has no <gen> child",
                "A sequence needs at least one <gen type=\"…\"/> describing how values are produced. For a percentage distribution use a standalone <mix name=\"…\"> in <env>.",
                Line(open), Column(open));
            return;
        }

        // Conditional first, exactly as the reference orders it: gens carrying `if` are branches,
        // and a branch has no need of a name.
        if (gens.Any(g => g.ContainsKey("if")))
        {
            // Before the branches' own checks, as the reference orders it. The uniq= refusal
            // comes after them, once the branches are walked.
            CheckConditionalSequenceData(open);
            CheckBranchNames(genNodes);
            DistinctNames(open, branches: true);
            return;
        }

        // The body's own <data> first, then the uniq= checks — the reference's order. A
        // conditional sequence's <data> is refused whole (TDC327) above, so its attributes are
        // not reported on top; a named one there is a constant field and is checked as one by
        // CheckConditionalSequenceData.
        if (SequenceDraws(open))
        {
            CheckSequenceDataAttrs(open);
            CheckSequenceDataInterpolation(open);
        }

        UniqOnComposed(open, name, gens);
        UniqDraw(open, name, gens);
        UniqDropsGenAttrs(open, name, gens, HasDataLiteral(open));
        UniqWithDistinct(open, name);
        DistinctNames(open, branches: false);

        // Three readings, and the body says which: every gen named is a compound (several columns,
        // no value of its own), one unnamed gen alone is a simple sequence, and anything else
        // COMPOSES — the unnamed gens and the literals concatenate into the sequence's own value
        // while the named ones stay fields beside it. None of the three is an error; two fields
        // sharing a name is, and is reported where the second one stands, as the gens are walked
        // (TDC111, in CheckGensIn).
        var fieldNames = new HashSet<string>(StringComparer.Ordinal);
        for (int g = 0; g < gens.Count; g++)
        {
            string? fieldName = gens[g].GetValueOrDefault("name");
            if (!Whitespace.IsBlank(fieldName))
            {
                fieldNames.Add(fieldName);
            }
        }

        bool composes = HasDataLiteral(open);

        // Compound: every gen named, and no literal beside them. With a literal the body is
        // composed and the literal is its value — the builder builds it so — so it may be a
        // parent. Recorded so a later parent= naming a compound can be refused before the run
        // rather than during it.
        if (gens.Count > 0 && fieldNames.Count == gens.Count && !composes && name is not null)
        {
            _valuelessNames.Add(name);
        }

        // A simple body — one unnamed gen and nothing else — may say outright what it produces.
        if (gens.Count == 1 && fieldNames.Count == 0 && !composes && name is not null)
        {
            List<string>? values = FiniteTextValues(gens[0]);
            if (values is not null)
            {
                _finiteValues[name] = values;
            }

            List<string>? drawn = InsideGroup(open) ? values : FiniteTextValues(gens[0], true);
            if (drawn is not null)
            {
                _drawnValues[name] = drawn;
            }
        }
    }

    /// <summary>
    /// Is this sequence written inside a <c>&lt;distinct&gt;</c> or <c>&lt;uniq&gt;</c>? The group
    /// rearranges its members' finished cells, so a child of one compares what the cell prints, not
    /// what was drawn.
    /// </summary>
    private static bool InsideGroup(TDCParser.OpenCloseElementContext sequence)
    {
        Antlr4.Runtime.RuleContext? up = sequence.Parent;
        while (up is not null and not TDCParser.OpenCloseElementContext)
        {
            up = up.Parent;
        }

        return up is TDCParser.OpenCloseElementContext { name.Text: "distinct" or "uniq" };
    }

    /// <summary>Whether a sequence body writes a <c>&lt;data&gt;</c> literal beside its gens.</summary>
    /// <remarks>
    /// A literal is any <c>&lt;data&gt;</c> with text — a single space included, since the space
    /// between a first and a last name is part of the value. <c>&lt;data&gt;&lt;/data&gt;</c> has
    /// none and changes nothing. A <c>&lt;distinct&gt;</c> wrapper is looked into, as the
    /// reference does.
    /// </remarks>
    private static bool HasDataLiteral(TDCParser.OpenCloseElementContext open)
    {
        foreach (TDCParser.ElementContext child in open.content().element())
        {
            if (child.dataElement() is TDCParser.DataWithBodyContext literal
                && PairedData.Restore(literal.dataContent().GetText()).Length > 0)
            {
                return true;
            }

            if (child.openCloseElement() is { } inner && inner.name.Text == "distinct"
                && HasDataLiteral(inner))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>TDC327: a <c>&lt;data&gt;</c> literal beside <c>&lt;gen if="…"&gt;</c> branches.</summary>
    /// <remarks>
    /// A sequence with <c>if=</c> branches picks ONE branch per row, and its value is what that
    /// branch draws. Text written beside the branches belongs to none of them: the engine dropped
    /// it and <c>check</c> said nothing, so <c>&lt;data&gt;X-&lt;/data&gt;</c> in front of the
    /// branches simply never appeared. No config writes it, so it is refused rather than given a
    /// meaning nobody asked for.
    ///
    /// A NAMED <c>&lt;data&gt;</c> is not text beside the branches: it is a constant field of the
    /// sequence, as in any other body, and is checked as one.
    /// </remarks>
    private void CheckConditionalSequenceData(TDCParser.OpenCloseElementContext open)
    {
        foreach (TDCParser.ElementContext child in open.content().element())
        {
            // Both forms: a self-closed <data name="…"/> is a constant field with empty text, and
            // a self-closed <data/> is refused like any other literal here.
            if (child.dataElement() is not { } data)
            {
                continue;
            }

            // A named <data> is a constant field, of this body as of any other: it is read as
            // ${{Name.field}} and never was part of the value. It answers to the rules every
            // constant field does.
            if (ConfigBuilder.ConstantFieldName(data) is not null)
            {
                CheckDataAttrs(data, open);
                if (data is TDCParser.DataWithBodyContext body)
                {
                    CheckDataInterpolation(body);
                }

                continue;
            }

            Error(
                "TDC327",
                "<data> cannot stand beside <gen if=\"…\"> branches — it belongs to none of them",
                "A sequence with if= branches picks one branch per row, and its value is what that "
                + "branch draws, so text beside the branches would never appear. Put the text in the "
                + "<line> that prints the value (<data>X-${{Name}}</data>), build the value in a "
                + "<compute> sequence, or give each branch its own text with a <mix> or a <switch>. "
                + "A <data name=\"…\"> may stand here: it is a constant field, read as "
                + "${{Name.field}}.",
                data.Start.Line, data.Start.Column);
        }
    }

    /// <summary>TDC015: a <c>name=</c> on a <c>&lt;gen&gt;</c> in a sequence with <c>&lt;gen if="…"&gt;</c> branches.</summary>
    /// <remarks>
    /// Such a sequence has one value — what the branch that fired drew — and no field per branch,
    /// so the name did nothing: <c>check</c> called the config valid, and <c>${{Seq.name}}</c> was
    /// then refused as a field the sequence does not have. Reported as the attribute it is, one the
    /// generator does not read here.
    /// </remarks>
    private void CheckBranchNames(IReadOnlyList<GenNode> gens)
    {
        foreach (GenNode gen in gens)
        {
            if (!gen.Attrs.Any(a => a.attrName is not null && a.attrName.Text == "name"))
            {
                continue;
            }

            (int line, int column) = At(gen.Attrs, "name", gen.Line, gen.Column);
            Error(
                "TDC015",
                "a <gen> beside if= branches takes no name — the sequence has one value, not fields",
                "A sequence with if= branches picks one branch per row, and its value is what that "
                + "branch draws: read it as ${{Name}}. Remove name=. For several columns per row, use "
                + "one conditional sequence per column, or a <data name=\"…\"> beside the branches "
                + "for a constant one.",
                line, column);
        }
    }

    /// <summary>A <c>&lt;data&gt;</c> inside a <c>&lt;sequence&gt;</c> reads <c>name</c> and nothing else.</summary>
    /// <remarks>
    /// It is a literal, or — with a name — a constant field. An output type belongs on the
    /// <c>&lt;data&gt;</c> in the <c>&lt;line&gt;</c>, where the column is actually emitted;
    /// dropping one here is the silent loss this whole reading was introduced to end.
    /// </remarks>
    private void CheckSequenceDataAttrs(TDCParser.OpenCloseElementContext open)
    {
        foreach (TDCParser.ElementContext child in open.content().element())
        {
            if (child.dataElement() is { } data)
            {
                CheckDataAttrs(data, open);
            }
        }
    }

    /// <summary>TDC015 for one <c>&lt;data&gt;</c> of a <c>&lt;sequence&gt;</c>.</summary>
    /// <remarks>
    /// Both forms: <c>&lt;data type="int"/&gt;</c> in a sequence reads its type no more than the
    /// paired form does.
    /// </remarks>
    private void CheckDataAttrs(
        TDCParser.DataElementContext data, TDCParser.OpenCloseElementContext open)
    {
        TDCParser.AttrContext[] attrs = data switch
        {
            TDCParser.DataWithBodyContext body => body.attr(),
            TDCParser.DataSelfClosedContext self => self.attr(),
            _ => Array.Empty<TDCParser.AttrContext>(),
        };
        foreach (TDCParser.AttrContext attr in attrs)
        {
            string attrName = attr.attrName.Text;
            if (attrName is "name" or "comment")
            {
                continue;
            }

            (int line, int column) = At(attrs, attrName, Line(open), Column(open));
            Error(
                "TDC015",
                $"<data> inside <sequence> does not read \"{attrName}\" — it is ignored",
                "Inside a <sequence> a <data> is a literal or, with name=\"…\", a constant "
                + "field. Output types belong on the <data> in the <line>.",
                line, column);
        }
    }

    /// <summary>
    /// A sequence that draws: at least one <c>&lt;gen&gt;</c> (bare or inside <c>&lt;distinct&gt;</c>), none
    /// of them an <c>if=</c> branch — the sequences whose <c>&lt;data&gt;</c> the reference checks as
    /// part of the value (TDC015, TDC326). A conditional one is checked as branches (TDC327).
    /// </summary>
    private bool SequenceDraws(TDCParser.OpenCloseElementContext open)
    {
        // The reference asks this only of a sequence that draws: at least one <gen> (bare or
        // inside <distinct>), none of them an if= branch. A sequence with no <gen> already
        // stops at TDC036 or is a <compute>, and a conditional one is checked as branches —
        // asking it here too would warn where the reference stays silent.
        bool draws = false;
        foreach (TDCParser.ElementContext child in open.content().element())
        {
            var found = new List<GenNode>();
            if (GenNodeOf(child) is { } gen)
            {
                found.Add(gen);
            }
            else if (child.openCloseElement() is { } wrapper && wrapper.name.Text == "distinct")
            {
                foreach (TDCParser.ElementContext inner in wrapper.content().element())
                {
                    if (GenNodeOf(inner) is { } wrapped)
                    {
                        found.Add(wrapped);
                    }
                }
            }

            foreach (GenNode g in found)
            {
                if (Attributes(g.Attrs).ContainsKey("if"))
                {
                    return false;
                }

                draws = true;
            }
        }

        return draws;
    }

    /// <summary>TDC326: <c>${{…}}</c> in a <c>&lt;data&gt;</c> inside a <c>&lt;sequence&gt;</c>.</summary>
    /// <remarks>
    /// The same tag reads two ways. In a <c>&lt;line&gt;</c> its text is output, and
    /// <c>${{Name}}</c> is filled in with the row's value. In a <c>&lt;sequence&gt;</c> it is part
    /// of the value — the space between a first name and a last name, or a constant field — and
    /// every character of it is text, the braces included. Moving
    /// <c>&lt;data&gt;${{FirstName}}.&lt;/data&gt;</c> from a line into a sequence to build an
    /// email puts <c>${{FirstName}}.42@mail.com</c> in the data, and <c>check</c> used to call
    /// that valid. A warning, not an error: the run does what the config says; it is the config
    /// that does not say what was meant.
    /// </remarks>
    private void CheckSequenceDataInterpolation(TDCParser.OpenCloseElementContext open)
    {
        if (!SequenceDraws(open))
        {
            return;
        }

        foreach (TDCParser.ElementContext child in open.content().element())
        {
            // A self-closed <data/> has no text, so nothing in it can look like interpolation.
            if (child.dataElement() is TDCParser.DataWithBodyContext body)
            {
                CheckDataInterpolation(body);
            }
        }
    }

    /// <summary>TDC326 for one <c>&lt;data&gt;</c> of a <c>&lt;sequence&gt;</c>.</summary>
    private void CheckDataInterpolation(TDCParser.DataWithBodyContext body)
    {
        if (!PairedData.Restore(body.dataContent().GetText()).Contains("${{", StringComparison.Ordinal))
        {
            return;
        }

        Warn(
            "TDC326",
            "${{…}} in a <data> inside a <sequence> is not filled in — it is printed as written",
            "Inside a <sequence>, <data> is fixed text that becomes part of the value, and all "
            + "of it is text: the braces too. ${{Name}} is filled in in the <data> of a <line> "
            + "or of a <case>, not here. To build a value from another column, use a "
            + "<compute> sequence, or write the parts side by side in the <line>: "
            + "<data>${{FirstName}}.${{N}}@mail.com</data>.",
            body.Start.Line, body.Start.Column);
    }

    /// <summary>
    /// <c>if=</c> or <c>default=</c> on a <c>&lt;case&gt;</c> reads as a condition, and nothing
    /// reads it. <c>&lt;case if="Age &lt; 18"&gt;</c> looks like if/elif/else and silently hands
    /// out cases by share (a <c>&lt;mix&gt;</c>) or by key (a <c>&lt;switch&gt;</c>) — wrong data
    /// that looks plausible. The reference has refused both since the trap was found; this port
    /// accepted them until 0.3.7.
    /// </summary>
    private void CheckCaseCondition(TDCParser.OpenCloseElementContext caseEl, bool inSwitch)
    {
        IReadOnlyDictionary<string, string> attrs = Attributes(caseEl.attr());
        foreach (string bad in new[] { "if", "default" })
        {
            if (!attrs.ContainsKey(bad))
            {
                continue;
            }

            (int line, int column) = At(caseEl, bad);
            if (inSwitch)
            {
                Error(
                    "TDC128",
                    $"\"{bad}\" on <case> is not supported — <switch> selects by the \"is\" key, not "
                    + "by condition",
                    "Match keys go in `is` (e.g. is=\"US|CA\"). For condition-driven values use "
                    + "<gen if=\"…\"> in a <sequence>.",
                    line, column);
            }
            else
            {
                Error(
                    "TDC128",
                    $"\"{bad}\" on <case> is not supported — <mix> picks cases by percentage, not by "
                    + "condition",
                    "Case selection is random (Hamilton distribution over `percent`), not conditional. "
                    + "For condition-driven values use a <sequence> with <gen if=\"…\"> branches. "
                    + "See the <mix> page in the documentation.",
                    line, column);
            }
        }
    }

    private void CheckMix(TDCParser.OpenCloseElementContext open) => CheckMix(open, true);

    /// <summary>A mix needs branches, and only branches.</summary>
    /// <param name="named">
    /// Whether this mix sits at env level and can therefore own a flag column. A nested one
    /// contributes a value to somebody else's column and has nowhere to put a flag.
    /// </param>
    private void CheckMix(TDCParser.OpenCloseElementContext open, bool named)
    {
        // The reference's order: what the mix holds, then its own attributes, then each branch.
        var cases = new List<TDCParser.OpenCloseElementContext>();
        foreach (TDCParser.ElementContext child in open.content().element())
        {
            if (child.mapElement() is { } map)
            {
                Error(
                    "TDC013", "<map> is not allowed directly inside <mix>",
                    $"{PlacementHints["map"]} Allowed inside <mix>: case.",
                    map.Start.Line, map.Start.Column);
                continue;
            }

            TDCParser.OpenCloseElementContext inner = child.openCloseElement();
            ParserRuleContext? node = (ParserRuleContext?)child.dataElement()
                ?? (ParserRuleContext?)inner ?? child.selfClosingElement();
            string? tag = child.dataElement() is not null
                ? "data"
                : inner?.name.Text ?? child.selfClosingElement()?.name.Text;
            if (node is null || tag is null)
            {
                continue;
            }

            if (inner is not null && tag == "case")
            {
                cases.Add(inner);
                continue;
            }

            // A self-closing <case/> has no body to be a branch with, so it is one more child the
            // mix does not take — as is a <data>, which joins nothing here.
            ErrorNear(
                "TDC124", $"unknown child of <mix>: \"<{tag}>\"", "Allowed inside <mix>: case.",
                node.Start.Line, node.Start.Column, NearTag(tag, new[] { "case" }));
        }

        IReadOnlyDictionary<string, string> mixAttrs = Attributes(open.attr());
        if (cases.Count == 0)
        {
            Error(
                "TDC120", "<mix> has no <case> children",
                "Add at least one <case>...</case> inside <mix>.", Line(open), Column(open));
        }
        else
        {
            (int line, int column) = At(open, "percent");
            CheckPercentMask(
                mixAttrs.GetValueOrDefault("percent"), cases.Count,
                new[] { "TDC121", "TDC122", "TDC123" }, line, column);
        }

        this.CheckMixFlag(open, mixAttrs, cases, named);

        foreach (string listy in new[] { "repeat", "separator" })
        {
            if (mixAttrs.ContainsKey(listy))
            {
                (int line, int column) = At(open, listy);
                Error(
                    "TDC196",
                    $"\"{listy}\" is not supported on <mix> — it picks one branch, it does not "
                    + "produce a list",
                    "Put repeat= on the <gen> inside a <case>, or on a plain <sequence>.",
                    line, column);
            }
        }

        foreach (TDCParser.OpenCloseElementContext caseEl in cases)
        {
            CheckCaseCondition(caseEl, inSwitch: false);
            CheckCaseBody(caseEl);
        }
    }

    /// <summary><c>flag=</c> on a <c>&lt;mix&gt;</c> and the <c>anomaly="true"</c> marks it records.</summary>
    private void CheckMixFlag(
        TDCParser.OpenCloseElementContext open, IReadOnlyDictionary<string, string> mixAttrs,
        IReadOnlyList<TDCParser.OpenCloseElementContext> cases, bool named)
    {
        // A word that is neither says nothing about which branch was meant, so the wiring waits
        // for it.
        if (cases.Count(c => !CheckBooleanAttr(c.attr(), "anomaly")) > 0)
        {
            return;
        }

        bool hasFlag = mixAttrs.ContainsKey("flag");
        List<TDCParser.OpenCloseElementContext> marked = cases
            .Where(c => (Attributes(c.attr()).GetValueOrDefault("anomaly") ?? "")
                .Trimmed().ToLowerInvariant() == "true")
            .ToList();

        if (hasFlag && !named)
        {
            // One complaint per mix: whether its branches are marked is beside the point once the
            // flag itself cannot exist.
            (int line, int column) = At(open, "flag");
            Error(
                "TDC203",
                "\"flag\" on a nested <mix> is not supported — only a named env-level <mix> can "
                + "declare one",
                "A flag becomes its own sequence, so it needs a <mix name=\"…\"> at env level.",
                line, column);
            return;
        }

        if (hasFlag && marked.Count == 0)
        {
            // A label that is false on every row is not a label. It reads as ground truth and
            // teaches whatever consumes it that nothing is ever anomalous.
            (int line, int column) = At(open, "flag");
            Error(
                "TDC202",
                "flag=\"…\" but no <case> is marked anomaly=\"true\" — the column would be all "
                + "\"false\"",
                "Mark the outlier branch: <case anomaly=\"true\">…</case>.", line, column);
        }

        if (!hasFlag && marked.Count > 0)
        {
            // A branch marked as the outlier, and nothing recording which rows took it. The label is
            // the only reason to mark it, so the complaint points at the branch.
            (int line, int column) = At(marked[0], "anomaly");
            Error(
                "TDC203",
                "anomaly=\"true\" on <case> does nothing — the enclosing <mix> declares no "
                + "flag=\"…\"",
                "Name the ground-truth column: <mix name=\"…\" flag=\"IsAnomaly\">.", line, column);
        }
    }

    /// <summary>TDC124: a child of <c>&lt;switch&gt;</c> that is not an entry of it.</summary>
    /// <remarks>
    /// Any tag but an open <c>&lt;case&gt;</c> or <c>&lt;default&gt;</c> — a self-closing
    /// invention included, which the entries walk once stepped over. A <c>&lt;gen&gt;</c> is no
    /// exception: it is a child the switch does not take, and the reference names it so.
    /// </remarks>
    private void UnknownSwitchChild(ParserRuleContext node, string name)
    {
        IEnumerable<string> allowed = SwitchChildren.OrderBy(a => a, StringComparer.Ordinal);
        ErrorNear(
            "TDC124", $"unknown child of <switch>: \"<{name}>\"",
            $"Allowed inside <switch>: {Candidates(allowed)}.",
            node.Start.Line, node.Start.Column, NearTag(name, allowed));
    }

    /// <summary>
    /// <c>named</c> is false for the form written inside a <c>&lt;case&gt;</c>: it contributes a
    /// value to that branch rather than a column of its own, so it has no name to declare and
    /// nothing can interpolate it. Every other rule is the same, from this one method.
    /// </summary>
    private void CheckSwitch(TDCParser.OpenCloseElementContext open, bool named)
    {
        IReadOnlyDictionary<string, string> attrs = Attributes(open.attr());
        if (!named && attrs.GetValueOrDefault("name") is not null)
        {
            (int nameLine, int nameColumn) = At(open, "name");
            Error(
                "TDC245",
                "\"name\" on a nested <switch> is not supported — only an env-level <switch> "
                + "becomes a column",
                "A nested <switch> contributes its value to the <case> around it. Nothing can "
                + "interpolate it, so a name would name nothing. Move it to <env> if you want "
                + "${{Name}}.",
                nameLine, nameColumn);
        }

        string? on = attrs.GetValueOrDefault("on");
        if (Whitespace.IsBlank(on))
        {
            Error(
                "TDC133", "<switch> is missing a required \"on\" attribute",
                "Name the subject sequence to look up, e.g. <switch name=\"Currency\" on=\"Country\">.",
                Line(open), Column(open));
        }
        else if (!Known(on))
        {
            (int line, int column) = At(open, "on");
            // A dot with a KNOWN root is a field mistake. Reported as an unknown sequence it
            // sent the reader off to check a name that is declared right above.
            int dot = on.IndexOf('.', StringComparison.Ordinal);
            string root = dot < 0 ? on : on[..dot];
            bool fieldMistake = dot >= 0 && Known(root);
            if (fieldMistake)
            {
                string prefix = root + ".";
                List<string> fields = _declaredFields
                    .Where(n => n.StartsWith(prefix, StringComparison.Ordinal)
                                && _declaredNames.Contains(n))
                    .Select(n => n[prefix.Length..])
                    .ToList();
                string leaf = on[(dot + 1)..];
                string near = Diagnostic.ClosestMatch(leaf, fields);
                ErrorNear(
                    "TDC134",
                    $"<switch on=\"{on}\"> refers to \"{leaf}\", which is not a field of \"{root}\"",
                    fields.Count == 0
                        ? $"\"{root}\" has no fields — switch on it directly, or on a sequence "
                          + "that has some."
                        : $"Fields of \"{root}\": {string.Join(", ", fields)}.",
                    line, column, near.Length == 0 ? "" : root + "." + near);
            }
            else
            {
                ErrorNear(
                    "TDC134", $"<switch on=\"{on}\"> refers to an unknown sequence",
                    "The `on` subject must be a sequence declared earlier in the same <env>.",
                    line, column,
                    Diagnostic.ClosestMatch(
                        on, _declaredAboveOrder.Concat(Checks.RowBuiltinOrder).ToList()));
            }
        }

        // What the subject produces, where the config says so outright: a key outside it is an
        // entry nothing can reach. A <default> is not an entry — it is what is left over.
        IReadOnlyList<string>? subjectValues =
            on is not null && _finiteValues.TryGetValue(on, out List<string>? produced)
                ? produced
                : null;
        int entries = 0;
        foreach (TDCParser.ElementContext child in open.content().element())
        {
            if (child.mapElement() is { } map)
            {
                entries += CheckMapRows(map, subjectValues);
                continue;
            }

            TDCParser.OpenCloseElementContext inner = child.openCloseElement();
            if (inner is null)
            {
                if (child.selfClosingElement() is { } stray)
                {
                    UnknownSwitchChild(stray, stray.name.Text);
                }

                continue;
            }

            if (inner.name.Text == "case")
            {
                entries++;
                // An empty key matches nothing: a row whose subject is blank goes to <default>.
                string? keys = Attributes(inner.attr()).GetValueOrDefault("is");
                if (!Whitespace.IsBlank(keys))
                {
                    CheckCaseKeysReachable(inner, keys, subjectValues);
                }
                else
                {
                    Error(
                        "TDC137", "<case> inside <switch> is missing a required \"is\" attribute",
                        "Give the match key(s): <case is=\"US\"> or multi-key <case is=\"US|CA|MX\">.",
                        Line(inner), Column(inner));
                }

                CheckCaseCondition(inner, inSwitch: true);
                CheckCaseBody(inner);
            }
            else if (inner.name.Text == "default")
            {
                CheckCaseBody(inner);
            }
            else
            {
                UnknownSwitchChild(inner, inner.name.Text);
            }
        }

        if (entries == 0)
        {
            Error(
                "TDC135", "<switch> has no entries",
                "Add a <map>KEY:VALUE, …</map> table and/or <case is=\"…\">…</case> entries.", Line(open), Column(open));
        }
    }

    /// <summary>The field names of the sequence body being walked, or null where gens are not fields.</summary>
    private HashSet<string>? _fieldsSeen;

    /// <summary>The name of that sequence, for the message.</summary>
    private string? _fieldsOf;

    /// <summary>
    /// TDC111: a named <c>&lt;gen&gt;</c> whose field name an earlier one in the same body took.
    /// </summary>
    /// <remarks>
    /// True when it is one — the gen is then not judged any further, as in the reference: it is
    /// the duplicate, not a field.
    /// </remarks>
    private bool DuplicateField(TDCParser.SelfClosingElementContext gen)
    {
        if (_fieldsSeen is null
            || !Attributes(gen.attr()).TryGetValue("name", out string? field)
            || Whitespace.IsBlank(field)
            || _fieldsSeen.Add(field))
        {
            return false;
        }

        (int line, int column) = At(gen, "name");
        Error(
            "TDC111",
            $"duplicate field name \"{field}\" inside compound <sequence name=\"{_fieldsOf ?? "?"}\">",
            "Each <gen name=\"…\"> within a compound sequence must have a unique name.",
            line, column);
        return true;
    }

    /// <summary>Walk into a sequence body so a <c>&lt;gen&gt;</c> inside a <c>&lt;distinct&gt;</c> is checked too.</summary>
    /// <remarks>
    /// <paramref name="shape"/> is what the enclosing <c>&lt;sequence&gt;</c> is — see
    /// <see cref="SequenceShape"/>. It decides the gen's PLACE, which is what the placement rules
    /// (TDC295, TDC268) read. A gen inside a <c>&lt;case&gt;</c> is judged by the case walk
    /// (<see cref="CheckCaseBody"/>) instead.
    /// </remarks>
    private void CheckGensIn(TDCParser.ElementContext element, string shape)
    {
        TDCParser.SelfClosingElementContext self = element.selfClosingElement();
        if (self is not null && self.name.Text == "gen")
        {
            if (!DuplicateField(self))
            {
                CheckGen(self, GenPlace(shape, Attributes(self.attr())));
                DeclareField(self);
            }

            return;
        }

        TDCParser.OpenCloseElementContext open = element.openCloseElement();
        if (open is null)
        {
            return;
        }

        if (open.name.Text == "gen")
        {
            TDCParser.SelfClosingElementContext gen = CheckPairedGenBody(open);
            if (!DuplicateField(gen))
            {
                CheckGen(gen, GenPlace(shape, Attributes(gen.attr())));
                DeclareField(gen);
            }

            return;
        }

        // Into a <distinct> and nowhere else, as the reference walks: any other tag in a sequence
        // is reported where it stands — misplaced or unknown — and what is inside it is not
        // judged as if it had been written somewhere it is read.
        if (open.name.Text == "distinct")
        {
            foreach (TDCParser.ElementContext inner in open.content().element())
            {
                CheckGensIn(inner, shape);
            }
        }
    }

    /// <summary>
    /// The body of a paired <c>&lt;gen …&gt;&lt;/gen&gt;</c>, then the generator itself, seen as the
    /// self-closing tag it is judged like.
    /// </summary>
    /// <remarks>
    /// The body used to be ignored but for <c>&lt;data&gt;</c>: a <c>&lt;case&gt;</c> written there
    /// was neither read nor reported.
    /// </remarks>
    private TDCParser.SelfClosingElementContext CheckPairedGenBody(
        TDCParser.OpenCloseElementContext open)
    {
        CheckChildren(
            open.content(), "gen", GenChildren, "TDC010", GenChildren, placement: false);
        return AsSelfClosing(open);
    }

    /// <summary>What a <c>&lt;sequence&gt;</c> is, for the placement rules: conditional, simple, or a record.</summary>
    /// <remarks>
    /// The reference's reading: any <c>if=</c> makes it conditional; every gen named and no literal
    /// beside them makes it compound; more than one gen, or a <c>&lt;data&gt;</c> with text beside
    /// them, composed; one unnamed gen alone, simple.
    /// </remarks>
    private static string SequenceShape(TDCParser.OpenCloseElementContext seq)
    {
        var gens = new List<IReadOnlyDictionary<string, string>>();
        bool literal = false;
        foreach (TDCParser.ElementContext child in seq.content().element())
        {
            literal |= ShapePart(child, gens);
            TDCParser.OpenCloseElementContext inner = child.openCloseElement();
            if (inner is not null && inner.name.Text == "distinct")
            {
                foreach (TDCParser.ElementContext wrapped in inner.content().element())
                {
                    literal |= ShapePart(wrapped, gens);
                }
            }
        }

        if (gens.Any(g => g.ContainsKey("if")))
        {
            return "conditional";
        }

        if (gens.Count(g => g.ContainsKey("name")) == gens.Count && !literal)
        {
            return "compound";
        }

        return gens.Count > 1 || literal ? "composed" : "simple";
    }

    /// <summary>Collect a <c>&lt;gen&gt;</c>'s attributes, or say whether this is a <c>&lt;data&gt;</c> with text.</summary>
    private static bool ShapePart(
        TDCParser.ElementContext child, List<IReadOnlyDictionary<string, string>> gens)
    {
        TDCParser.SelfClosingElementContext self = child.selfClosingElement();
        if (self is not null && self.name.Text == "gen")
        {
            gens.Add(Attributes(self.attr()));
            return false;
        }

        TDCParser.OpenCloseElementContext open = child.openCloseElement();
        if (open is not null && open.name.Text == "gen")
        {
            gens.Add(Attributes(open.attr()));
            return false;
        }

        return child.dataElement() is TDCParser.DataWithBodyContext body
            && PairedData.Restore(body.dataContent().GetText()).Length > 0;
    }

    /// <summary>Where one <c>&lt;gen&gt;</c> stands, given what its enclosing element is.</summary>
    private static string GenPlace(string? shape, IReadOnlyDictionary<string, string> attrs) =>
        shape switch
        {
            "case" => "case",
            "conditional" => "branch",
            "composed" or "compound" => attrs.ContainsKey("name") ? "field" : "part",
            _ => "sequence",
        };

    /// <summary>The end of a placement sentence, by where the <c>&lt;gen&gt;</c> stands.</summary>
    private static string PlaceWhere(string place) =>
        place switch
        {
            "branch" => "be the fallback branch of a conditional sequence",
            "case" => "sit inside a <case>",
            "part" => "be one part of a composed <sequence>",
            _ => "be a field of a compound <sequence>",
        };

    // ── gen ──────────────────────────────────────────────────────────────────────────────────

    private void CheckGen(TDCParser.SelfClosingElementContext gen, string place)
    {
        IReadOnlyDictionary<string, string> attrs = Attributes(gen.attr());
        string? type = attrs.GetValueOrDefault("type");
        if (!Whitespace.IsBlank(attrs.GetValueOrDefault("row")))
        {
            _rowLinkGens.Add(new RowLinks.Member(_walkedPoolName, gen, attrs));
        }

        // The reference's order. First what applies to a generator of any type — the list it
        // may draw, its weights, its mask, its imperfections — and where it stands; then the
        // type; then what the type reads; last, when it fires.
        CheckRepeat(gen, attrs, type);
        CheckWeight(gen, attrs, type);
        CheckMask(gen, attrs);
        this.CheckImperfections(gen, attrs, type);
        CheckPoolRefPlace(gen, attrs, type, place);
        if (Whitespace.IsBlank(type))
        {
            // An absent attribute has no value to underline, so the tag is the target.
            (int line, int column) = (Line(gen), Column(gen));
            Error(
                "TDC040", "<gen> is missing a required \"type\" attribute",
                "Allowed types: text, file, template, number, regex, advanced_regex, … (11 more).", line, column);
        }
        else if (!GenTypes.Contains(type))
        {
            (int line, int column) = At(gen, "type");
            ErrorNear(
                "TDC041", $"unknown gen type \"{type}\"",
                "Allowed types: " + Candidates(GenTypeOrder, 6) + ".",
                line, column, Diagnostic.ClosestMatch(type, GenTypeOrder));

            // Nothing more is said about a generator of no known type: every other check asks
            // what the type reads, and its if= is a branch of something that cannot run.
            return;
        }

        CheckCaseAndOrder(gen, attrs);
        CheckAnomalyFlag(gen, attrs, place);
        if (place == "case")
        {
            CheckCaseGenIf(attrs.GetValueOrDefault("if"), At(gen, "if"));
        }

        this.CheckSequentialRepeat(gen, attrs);

        // Before the per-type checks, and INSTEAD of them when it fires: a value holding
        // ${{…}} is not the value its generator will try to parse, so letting the generator
        // also complain would put a wrong explanation beside the right one.
        if (CheckAttrInterpolation(gen, attrs, type))
        {
            return;
        }

        // Where the generator stands comes before what it lacks or reads, as in the reference.
        CheckDerivedPlace(gen, attrs, type, place);

        // A text or a file generator opens with these, as the reference's checks for them do: a
        // share nothing reads, then — for a file — the way it is read, before whether there is a
        // file to read. A file read the wrong way is a mistake about the READING, and hearing "no
        // such file" first would send the reader looking in the wrong place.
        CheckSequentialDropsPercent(gen, attrs, type);
        CheckQuantileRead(gen, attrs, type);
        CheckOneValueReadingRepeat(gen, attrs, type);
        CheckRequiredValue(gen, attrs, type);
        CheckTextPercent(gen, attrs, type);
        CheckNumber(gen, attrs, type);
        CheckRegexes(gen, attrs, type);
        CheckSymbol(gen, attrs, type);
        CheckDate(gen, attrs, type);
        this.CheckTimeseries(gen, attrs, type);
        CheckTemplatePackParams(gen, attrs, type);

        CheckSource(gen, attrs, type);
        CheckHttp(gen, attrs, type);
        CheckRunning(gen, attrs, type);
        CheckStat(gen, attrs, type);
        CheckFormula(gen, attrs, type, place);
        CheckPrevInPool(gen, attrs, type, place);
        CheckCounter(gen, attrs, type);
        CheckDateTemplates(gen, attrs, type);

        // A conditional gen carries `if` as its branch condition, and a plain one may have one
        // too. An expression here is an expression like any other: left unchecked, a branch that
        // can never be taken looks exactly like a branch nobody happened to hit. After the
        // generator's own checks, as in the reference: what it draws, then when.
        if (attrs.TryGetValue("if", out string? genCondition))
        {
            (int gl, int gc) = At(gen, "if");
            CheckIfExpression(genCondition, gl, gc);
            this.DeferBuildCondition(genCondition, gl, gc, "if");
        }

        this.CheckMissingWhenExpression(gen, attrs);
    }

    /// <summary>TDC268: a <c>&lt;gen type="pool"&gt;</c> anywhere but alone in its own sequence.</summary>
    /// <remarks>
    /// A pool reference publishes a whole MEMBER as <c>Ref.field</c> columns. Carrying <c>if=</c>
    /// it becomes a conditional branch the pool resolver does not recognise, so no field was
    /// registered and <c>${{Ref.name}}</c> reached the output as its own literal text. Every other
    /// place a <c>&lt;gen&gt;</c> can stand has the same hole: the fallback after the if=
    /// branches and a part of a composed sequence printed the marker too, and inside a
    /// <c>&lt;case&gt;</c> or as a field the run stopped after a clean <c>check</c>.
    /// </remarks>
    private void CheckPoolRefPlace(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs,
        string? type, string place)
    {
        if (type != "pool" || place == "sequence")
        {
            return;
        }

        if (attrs.ContainsKey("if"))
        {
            (int gl, int gc) = At(gen, "if");
            Error(
                "TDC268",
                "if= is not supported on <gen type=\"pool\">: the reference publishes a "
                    + "whole MEMBER, and a conditional one would register no fields at all",
                "To leave some rows without a member, use parent=\"\u2026\" \u2014 it masks "
                    + "the reference the same way it masks any other sequence, and the fields "
                    + "come out empty on the rows it excludes.",
                gl, gc);
            return;
        }

        (int pl, int pc) = At(gen, "type");
        Error(
            "TDC268",
            "<gen type=\"pool\"> publishes a whole MEMBER as Ref.field columns, so it cannot "
                + PlaceWhere(place),
            "Draw the member in a <sequence> of its own \u2014 <sequence name=\"Doc\"><gen "
                + "type=\"pool\" value=\"Doctors\"/></sequence> \u2014 and read its fields "
                + "where they are needed: ${{Doc.name}}.",
            pl, pc);
    }

    /// <summary>
    /// <c>anomaly_flag="NAME"</c> — the ground-truth column naming which rows were made outliers.
    /// </summary>
    /// <remarks>
    /// <para>Inside a <c>&lt;case&gt;</c> it is TDC246, reported with the case's body. One level
    /// out the same shape: a sequence mints the flag column only where the flagged gen IS its value.
    /// A <c>name=</c> turns the gen into a FIELD and a second part makes it one piece of a joined
    /// string, and in both the engine minted nothing while <c>check</c> called the config valid. The
    /// anomaly still fired — the values came out perturbed — so the only thing missing was the
    /// record of WHICH rows, and <c>${{NAME}}</c> reached the output as its own literal text.</para>
    /// <para>Anywhere else, as in the reference: the flag needs a name, and an
    /// <c>anomaly=</c> beside it to have anything to flag — a branch of a conditional sequence
    /// included.</para>
    /// </remarks>
    private void CheckAnomalyFlag(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs,
        string place)
    {
        if (!attrs.TryGetValue("anomaly_flag", out string? raw))
        {
            return;
        }

        // Declared wherever the gen stands, and even when refused below, so `${{NAME}}` does not
        // raise TDC193 on top of the real error and send the reader after the wrong thing — an
        // unnamed sequence's flag included.
        string flag = raw.Trimmed();
        if (flag.Length > 0)
        {
            DeclareBodyName(flag, field: false);
        }

        if (place == "case")
        {
            CheckCaseGenFlag(raw, At(gen, "anomaly_flag"));
            return;
        }

        (int line, int column) = At(gen, "anomaly_flag");
        if (place is "part" or "field")
        {
            Error(
                "TDC283",
                $"anomaly_flag=\"{flag}\" is not read on a <gen> that is one part of its <sequence>",
                "The flag records which ROWS were made outliers, and a sequence built from "
                + "several parts has no row-level column to put it in. Move this <gen> into a "
                + "<sequence> of its own \u2014 that also gives you the value as its own column.",
                line, column);
            return;
        }

        if (flag.Length == 0)
        {
            Error(
                "TDC193",
                "anomaly_flag must name the ground-truth column, e.g. anomaly_flag=\"IsOutlier\"",
                "",
                line, column);
            return;
        }

        if (Whitespace.IsBlank(attrs.GetValueOrDefault("anomaly")))
        {
            Error(
                "TDC193",
                $"anomaly_flag=\"{flag}\" has no \"anomaly\" on the same <gen> \u2014 nothing to flag",
                "Add anomaly=\"p\" (a probability 0..1) to inject outliers, or remove anomaly_flag.",
                line, column);
        }
    }

    /// <summary>
    /// The <c>http</c> generator: everything knowable before the run.
    /// </summary>
    /// <remarks>
    /// A missing endpoint, an address that is not a URL, an <c>in=</c> naming nothing. The transport
    /// failures — the service down, slow or wrong — cannot be known until the run and are reported
    /// then; these can, and a run that calls a service is the most expensive kind to discover a typo
    /// in.
    /// </remarks>
    private void CheckHttp(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs,
        string? type)
    {
        if (type != "http")
        {
            return;
        }

        string? src = attrs.GetValueOrDefault("src");
        if (Whitespace.IsBlank(src))
        {
            (int line, int column) = At(gen, "src");
            Error(
                "TDC065", "<gen type=\"http\"> requires a \"src\" attribute",
                "Point it at the service, e.g. src=\"http://127.0.0.1:5566/gen\".", line, column);
        }
        else if (!IsHttpUrl(src.Trimmed()))
        {
            (int line, int column) = At(gen, "src");
            Error(
                "TDC066",
                $"invalid http src \"{src.Trimmed()}\" — must be an http:// or https:// URL",
                "e.g. src=\"http://127.0.0.1:5566/gen\" or src=\"https://svc.example.com/gen\".",
                line, column);
        }
        else if (HttpTarget.DotSegmentOf(src.Trimmed()) is { } dot)
        {
            // The path is signed, so it must reach the service exactly as TDC signed it — and a
            // `.` or `..` segment does not: some HTTP clients resolve it on the way, others send
            // it as written. See Generators/HttpTarget.cs.
            (int line, int column) = At(gen, "src");
            Error(
                "TDC066",
                $"invalid http src \"{src.Trimmed()}\" — the path has a \"{dot}\" segment",
                "Write the path the service sees: \"http://host/a/../b\" is \"http://host/b\". "
                + "The path is signed exactly as written, so it cannot be left to the HTTP client "
                + "to resolve.",
                line, column);
        }

        string? inAttr = attrs.GetValueOrDefault("in");
        if (inAttr is not null && !_declaredNames.Contains(inAttr.Trimmed()))
        {
            (int line, int column) = At(gen, "in");
            Error(
                "TDC067",
                $"in=\"{inAttr.Trimmed()}\" does not name a sequence declared before this one",
                "The value sent per row comes from an earlier <sequence>; declare it above.",
                line, column);
        }

        string? onError = attrs.GetValueOrDefault("on_error");
        if (onError is not null && onError is not ("fail" or "empty"))
        {
            (int line, int column) = At(gen, "on_error");
            Error(
                "TDC068", $"invalid on_error \"{onError}\" — expected \"fail\" or \"empty\"",
                "fail (default) stops the run; empty blanks the cell and continues.", line, column);
        }

        // `timeout=` is SECONDS. Left unchecked, the five implementations
        // disagreed twice: four fell back to the default in silence, Python threw
        // at run time — and Python read it as milliseconds, so the documented
        // `timeout="30"` gave up after 30ms.
        string? timeout = attrs.GetValueOrDefault("timeout");
        if (timeout is not null && !IsPositiveSeconds(timeout))
        {
            (int line, int column) = At(gen, "timeout");
            Error(
                "TDC069",
                $"invalid timeout \"{timeout.Trimmed()}\" — expected a positive number of seconds",
                "timeout=\"30\" waits thirty seconds for one answer. Omit it for the default of 30.",
                line, column);
        }

        // batch / parallel — how the column is cut into requests, and how many may be on the wire
        // at once. Whole numbers above zero: a batch of 2.5 rows or of none is a config asking for
        // something no request can be.
        foreach ((string name, string hint) in new[]
        {
            ("batch",
                "batch=\"10000\" sends ten thousand rows per request. Omit it for the default of"
                + " 10000."),
            ("parallel",
                "parallel=\"4\" lets four requests be on the wire at once. Omit it for one at a"
                + " time."),
        })
        {
            string? raw = attrs.GetValueOrDefault(name);
            if (raw is null)
            {
                continue;
            }

            string text = raw.Trimmed();
            // 2^53 - 1: the largest whole number the reference reads exactly.
            bool ok = text.Length > 0
                && text.All(c => c is >= '0' and <= '9')
                && System.Numerics.BigInteger.TryParse(
                    text, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                && n > 0
                && n <= 9_007_199_254_740_991L;
            if (!ok)
            {
                (int line, int column) = At(gen, name);
                Error(
                    "TDC313",
                    $"invalid {name} \"{text}\" — expected a whole number above zero",
                    hint,
                    line, column);
            }
        }

        // secret — the key a request is signed with. Three spellings, and only the literal is
        // worth saying anything about: a config travels into version control, and the secret would
        // travel with it. A warning rather than an error, because a service on 127.0.0.1 for an
        // afternoon is a real use and refusing it would only teach people to write it somewhere
        // worse.
        string? secret = attrs.GetValueOrDefault("secret");
        if (secret is not null)
        {
            string raw = secret.Trimmed();
            (int line, int column) = At(gen, "secret");
            if (raw.Length == 0)
            {
                Error(
                    "TDC284",
                    "secret=\"\" has no key to sign with",
                    "Name where the key lives: secret=\"env:TDC_HTTP_SECRET\" or "
                    + "secret=\"file:~/.tdc/service.key\". Remove the attribute to send the "
                    + "request unsigned.",
                    line, column);
            }
            else if (!raw.StartsWith("env:", StringComparison.Ordinal)
                && !raw.StartsWith("file:", StringComparison.Ordinal))
            {
                Warn(
                    "TDC284",
                    "secret= is written into the config, so it travels wherever the config does",
                    "A config goes into version control and the key goes with it. "
                    + "secret=\"env:TDC_HTTP_SECRET\" reads it from the environment, "
                    + "secret=\"file:~/.tdc/service.key\" from a file the repository does not hold.",
                    line, column);
            }
        }
    }

    private static bool IsPositiveSeconds(string raw) =>
        Stats.Numbers.Plain(raw) is double seconds && double.IsFinite(seconds) && seconds > 0;

    // A backslash before the path: the reference's URL parser reads it as `/`, and
    // System.Uri does the same, so the signed path would not be the one sent.
    // Refused in all five.
    private static bool IsHttpUrl(string value) =>
        !HostHasBackslash(value)
        && Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
        && (uri.Scheme == "http" || uri.Scheme == "https")
        && !string.IsNullOrEmpty(uri.Host);

    private static bool HostHasBackslash(string value)
    {
        int scheme = value.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0) return false;
        for (int i = scheme + 3; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '/' || c == '?' || c == '#') return false;
            if (c == '\\') return true;
        }
        return false;
    }

    /// <summary>A <c>mask=</c> that does not parse. Caught here rather than on the first row.</summary>
    private void CheckMask(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        if (!attrs.TryGetValue("mask", out string? mask))
        {
            return;
        }

        try
        {
            Mask.Check(mask);
        }
        catch (ArgumentException e)
        {
            (int line, int column) = At(gen, "mask");
            Error(
                "TDC199", e.Message,
                "Indices are 0-based; ranges use \"..\", e.g. mask=\"x[0..3]\" or "
                + "mask=\"w[-1], w[0]\".",
                line, column);
        }
    }

    /// <summary>
    /// <c>missing_when="…"</c> — the condition that turns MCAR into MAR or MNAR.
    /// </summary>
    /// <remarks>
    /// Only the STRUCTURAL mistakes are caught here. The expression itself takes the road every
    /// other condition takes: the parser now, the deferred name pass afterwards, which reports a
    /// word that looks like a column and is not. A second name rule written here would have been
    /// the easy thing and the wrong one — <c>if="Tier == hi"</c> proves a bare word is a legal
    /// literal, and a rule invented here would refuse configs the language accepts elsewhere.
    /// </remarks>
    private void CheckMissingWhen(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        if (!attrs.TryGetValue("missing_when", out string? when))
        {
            return;
        }

        (int line, int column) = At(gen.attr(), "missing_when", Line(gen), Column(gen));
        if (Whitespace.IsBlank(when))
        {
            Error(
                "TDC303",
                "missing_when=\"\" is empty — it decides which rows may go missing",
                "Give it a condition (missing_when=\"Age < 30\"), or drop it: without one every "
                    + "row is eligible, which is MCAR.",
                line, column);
            return;
        }

        // Either refusal below leaves the condition itself to be checked as any other is — see
        // CheckMissingWhenExpression: a misspelt name or a broken expression is still a mistake
        // worth naming.
        if (Whitespace.IsBlank(attrs.GetValueOrDefault("missing")))
        {
            Error(
                "TDC303",
                "missing_when= without missing= — nothing can go missing, so the condition "
                    + "decides nothing",
                "Add the rate the eligible rows go missing at: missing=\"0.4\".",
                line, column);
        }
        else if (!Whitespace.IsBlank(attrs.GetValueOrDefault("repeat")))
        {
            // A repeated cell holds SEVERAL values on one row, and the condition asks about one.
            // Both readings are defensible — test each element, or test the row — so the
            // combination is refused rather than guessed at. It used to be accepted and ignored.
            Error(
                "TDC303",
                "missing_when= is not read on a <gen> with repeat= — a repeated cell holds "
                    + "several values, and the condition asks about one",
                "Drop repeat=, or drop missing_when= and use plain missing=\"p\", which does "
                    + "apply to every element of the cell.",
                line, column);
        }
    }

    /// <summary>
    /// <c>missing_when=</c>'s condition, read as every other condition is: its syntax now, its
    /// names once every declaration is known.
    /// </summary>
    /// <remarks>
    /// After the generator's own checks, as the reference orders it. <c>_value</c> rides along as a
    /// name for this one expression — the value being hidden, which is what makes the difference
    /// between MAR and MNAR, and a name no config declares.
    /// </remarks>
    private void CheckMissingWhenExpression(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        string when = (attrs.GetValueOrDefault("missing_when") ?? "").Trimmed();
        if (when.Length == 0)
        {
            return;
        }

        (int line, int column) = At(gen.attr(), "missing_when", Line(gen), Column(gen));
        CheckIfExpression(when, line, column);
        this.DeferBuildCondition(
            when, line, column, "missing_when", Generators.Imperfections.MissingValueName);
    }

    /// <summary>
    /// <c>missing="p"</c> and <c>anomaly="p"</c>: a probability, and something to spend it on.
    /// </summary>
    /// <remarks>
    /// <para>Both were parsed only where they are used, deep in the sequence builder, so
    /// <c>check</c> called a config valid and the run then stopped on <c>anomaly="10x"</c>. A check
    /// that passes what the very next command refuses is worse than no check. The generator keeps
    /// its own parse as a backstop, for callers who build a gen through the library.</para>
    /// <para>The second half is a request that would be honoured and still do nothing. An anomaly
    /// multiplies the selected value by <c>anomaly_factor</c>, so a <c>value=</c> list with no
    /// number anywhere in it has nothing to perturb and ten rows come back ordinary with no sign
    /// that 30% of them were meant to be outliers. Only a <c>type="text"</c> list is judged: it is
    /// the only source whose whole candidate set is written in the config.</para>
    /// </remarks>
    private void CheckImperfections(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs,
        string? type)
    {
        this.CheckMissingWhen(gen, attrs);
        foreach (string key in new[] { "anomaly", "missing" })
        {
            string? probability = attrs.GetValueOrDefault(key);
            if (Whitespace.IsBlank(probability) || IsProbability(probability))
            {
                continue;
            }

            (int line, int column) = At(gen, key);
            Error(
                "TDC242",
                $"{key}=\"{probability}\" is not a probability — it must be a number in [0, 1]",
                key == "anomaly"
                    ? "It is the share of values turned into outliers: anomaly=\"0.05\" spikes one "
                        + "value in twenty."
                    : "It is the share of values blanked: missing=\"0.1\" empties one value in ten.",
                line, column);
        }

        this.CheckFactorOfOne(gen, attrs);

        string? raw = attrs.GetValueOrDefault("anomaly");
        if (raw is null || !IsProbability(raw) || AsNumber(raw) == 0.0)
        {
            return;
        }

        if (Ordering.PrintsNoNumber(attrs))
        {
            (int dateLine, int dateColumn) = At(gen, "anomaly");
            Error(
                "TDC243",
                $"anomaly=\"{raw}\" has nothing to perturb — a date printed as "
                + $"\"{attrs.GetValueOrDefault("format", "L")}\" is not a number",
                "An anomaly multiplies a number by anomaly_factor, so a date comes back unchanged. "
                + "For dates far from the others, give a <mix> a second range, or drop anomaly=.",
                dateLine, dateColumn);
            return;
        }

        if (type != "text")
        {
            return;
        }

        string? listed = attrs.GetValueOrDefault("value");
        if (Whitespace.IsBlank(listed))
        {
            return;
        }

        // The very rule the generators spike by — a plain decimal — rather than a host number
        // parser, which counted `0x10`, `1e3` and `+7` as something to perturb that the run then
        // leaves untouched.
        if (listed.Split(',').Any(piece => Imperfections.IsSpikeable(piece.Trimmed())))
        {
            return;
        }

        (int anomalyLine, int anomalyColumn) = At(gen, "anomaly");
        Error(
            "TDC243",
            $"anomaly=\"{raw}\" has nothing to perturb — no value in \"{listed}\" is a number",
            "An anomaly multiplies a numeric value by anomaly_factor, so a list of words comes "
            + "back unchanged. Put the anomaly on a numeric generator, or drop it.",
            anomalyLine, anomalyColumn);
    }

    /// <summary><c>anomaly_factor="1"</c>: a spike that moves nothing.</summary>
    /// <remarks>
    /// A factor of 1 multiplies every spiked value by one, so no value moves and the
    /// <c>anomaly_flag</c> column is <c>false</c> on every row: a column that looks dirtied and is
    /// not. A warning, not an error — the config runs, it just does nothing. Only 1 is named. Zero
    /// and a negative factor move every value but 0, so they are real anomalies however odd they
    /// look. The factor is read as a plain decimal, the one number shape all five implementations
    /// agree on, so <c>1</c>, <c>1.0</c> and <c>01</c> are named and nothing that only one host's
    /// parser calls 1 is.
    /// </remarks>
    private void CheckFactorOfOne(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        string? raw = attrs.GetValueOrDefault("anomaly_factor");
        if (raw is null)
        {
            return;
        }

        (int line, int column) = At(gen, "anomaly_factor");
        if (raw.Trimmed().Length > 0 && !double.IsFinite(AsNumber(raw)))
        {
            Error(
                "TDC090", $"invalid anomaly_factor \"{raw}\" — expected a number", "",
                line, column);
            return;
        }

        if (Imperfections.Spikeable(raw.Trimmed()) != 1.0)
        {
            return;
        }

        Warn(
            "TDC329",
            $"anomaly_factor=\"{raw}\" leaves every value as it was",
            "A spike multiplies the value by anomaly_factor, so a factor of 1 changes nothing and "
            + "anomaly_flag is false on every row. Use a factor other than 1, or drop anomaly=.",
            line, column);
    }

    /// <summary>The text as a number, or NaN — the same reading the generators apply.</summary>
    private static double AsNumber(string raw) =>
        double.TryParse(
            raw.Trimmed(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double value)
            ? value
            : double.NaN;

    /// <summary>True when the text is a probability the generators will accept.</summary>
    private static bool IsProbability(string raw)
    {
        double p = AsNumber(raw);
        return double.IsFinite(p) && p >= 0.0 && p <= 1.0;
    }

    /// <summary>
    /// <c>fit="low..high"</c> — where a drawing read from a FILE lands on the value axis.
    /// </summary>
    /// <remarks>
    /// A file carries a shape and nothing else, so its own lowest and highest point are the only
    /// two things that can be measured; <c>fit=</c> says what they become. Typed points already
    /// carry a board, so the two spellings cannot both be right about the same drawing.
    /// </remarks>
    private void CheckFit(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        string? value = attrs.GetValueOrDefault("fit");
        if (Whitespace.IsBlank(value))
        {
            return;
        }

        string raw = value.Trimmed();
        (int line, int column) = At(gen, "fit");

        string[] drawn = new[] { "points", "upper", "lower" }
            .Where(name => !Whitespace.IsBlank(attrs.GetValueOrDefault(name)))
            .Select(name => name + "=")
            .ToArray();
        if (drawn.Length > 0)
        {
            Error(
                "TDC300",
                $"fit= is not read beside {string.Join(" and ", drawn)} — those points already "
                + "carry a board",
                "A typed point is a percentage of the 0..100 board, so 80 already means 80% of "
                + "y_range and there is nothing left for fit= to place. fit= is for a drawing "
                + "read from src=, whose numbers are in some other tool's units. Drop one of the "
                + "two.",
                line, column);
            return;
        }

        string[] parts = raw.Split("..");
        if (parts.Length != 2
            || !double.TryParse(parts[0].Trimmed(), NumberStyles.Float, CultureInfo.InvariantCulture, out double low)
            || !double.TryParse(parts[1].Trimmed(), NumberStyles.Float, CultureInfo.InvariantCulture, out double high)
            || !double.IsFinite(low) || !double.IsFinite(high))
        {
            Error(
                "TDC300",
                $"fit=\"{raw}\" is not a band",
                "Write fit=\"low..high\" with two numbers — the values the drawing's lowest and "
                + "highest point become. Omit it entirely to have the drawing fill y_range.",
                line, column);
            return;
        }

        if (low > high)
        {
            Error(
                "TDC300",
                $"fit=\"{raw}\" counts down — the low bound is above the high one",
                "Write the smaller number first. Turning the drawing upside down is a different "
                + "request, and it is not what this attribute does.",
                line, column);
            return;
        }

        string yRange = (attrs.GetValueOrDefault("y_range") ?? "").Trimmed();
        string[] axis = yRange.Split("..");
        double c = axis.Length == 2 ? AsNumber(axis[0].Trimmed()) : double.NaN;
        double d = axis.Length == 2 ? AsNumber(axis[1].Trimmed()) : double.NaN;
        if (!double.IsFinite(c) || !double.IsFinite(d) // y_range's own fault
            || (low >= Math.Min(c, d) && high <= Math.Max(c, d)))
        {
            return;
        }

        Error(
            "TDC300",
            $"fit=\"{raw}\" goes outside y_range=\"{yRange}\"",
            "fit= places the drawing on the value axis, and y_range= is that axis: nothing leaves "
            + "it. Keep both ends of fit= inside y_range, or widen y_range.",
            line, column);
    }

    /// <summary>
    /// Two drawings on one gen.
    /// </summary>
    /// <remarks>
    /// <c>upper=</c>/<c>lower=</c> was read before <c>points=</c>, and <c>points=</c> before
    /// <c>src=</c>, so the second one was drawn, exported, typed in — and left out without a word.
    /// </remarks>
    private void CheckOneDrawing(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        bool Given(string name) => !Whitespace.IsBlank(attrs.GetValueOrDefault(name));
        var drawings = new List<string>();
        if (Given("points"))
        {
            drawings.Add("points=");
        }

        if (Given("upper") || Given("lower"))
        {
            drawings.Add(
                string.Join("/", new[] { "upper", "lower" }.Where(Given).Select(name => name + "=")));
        }

        if (Given("src"))
        {
            drawings.Add("src=");
        }

        if (drawings.Count < 2)
        {
            return;
        }

        string listed = string.Join(", ", drawings.Take(drawings.Count - 1)) + " and " + drawings[^1];
        Error(
            "TDC244",
            $"<gen type=\"pattern\"> carries {listed} — a pattern reads one drawing",
            "Keep one: points= for a line, upper= with an optional lower= for a band, or src= for a "
            + "drawing in a file.",
            Line(gen), Column(gen));
    }

    /// <summary><c>spread=</c> as the run reads it, refused beside a drawing read as a distribution.</summary>
    private static void CheckSpreadForMode(IReadOnlyDictionary<string, string> attrs)
    {
        double spread = Pattern.PatternGen.Spread(attrs);
        if ((attrs.GetValueOrDefault("mode") ?? "").Trimmed().ToLowerInvariant() == "density")
        {
            Pattern.PatternGen.RefuseSpreadInDensity(spread);
        }
    }

    /// <summary>What the generator said about one drawing attribute, said by <c>check</c> in the same words.</summary>
    private void RefusedDrawing(
        TDCParser.SelfClosingElementContext gen, string attribute, Exception refusal)
    {
        (int line, int column) = At(gen, attribute);
        Error(
            "TDC285", refusal.Message,
            "Every drawing attribute is checked before the run, so `check` and the run agree.",
            line, column);
    }

    /// <summary>
    /// A <c>src=</c> that names a file nobody can read.
    /// </summary>
    /// <remarks>
    /// Checked before the run rather than during it: a missing file discovered on row one of a
    /// million-row job has already cost whatever the job cost.
    /// </remarks>
    private void CheckSource(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs,
        string? type)
    {
        if (type is not ("file" or "pattern"))
        {
            return;
        }

        int before = _diagnostics.Count;
        if (type == "pattern")
        {
            CheckFit(gen, attrs);
            CheckOneDrawing(gen, attrs);
        }

        // `y_range=` is the value axis a drawing is brought into, and a drawing has no scale of
        // its own. The generator refuses without it, but a refusal at run time is not enough: a
        // config that passes `check` and then dies is the exact defect this validator closes.
        if (type == "pattern" && Whitespace.IsBlank(attrs.GetValueOrDefault("y_range")))
        {
            Error(
                "TDC293",
                "<gen type=\"pattern\"> needs y_range — a drawing has no scale of its own",
                "y_range=\"min..max\" is the value axis the picture is brought into: its floor "
                + "is the minimum, its top is the maximum, and nothing leaves the range. Without "
                + "it the drawing would be measured against its own ink, so a flat line halfway "
                + "up would come out at the floor. Write y_range=\"0..100\" for a percentage "
                + "canvas, or the units you actually mean.",
                Line(gen), Column(gen));
        }

        // `src=` is one of three ways to hand a drawing a shape, so its absence is only a mistake
        // when the other two are absent too — the drawing equivalent of a regex with no pattern,
        // which TDC095 and TDC128 have always caught before the run.
        if (type == "pattern"
            && !new[] { "points", "src", "upper" }.Any(
                key => !Whitespace.IsBlank(attrs.GetValueOrDefault(key))))
        {
            Error(
                "TDC244",
                "<gen type=\"pattern\"> has nothing to draw from",
                "Give it a shape: points=\"0,0 1,5 2,3\", src=\"curve.svg\" (or a PNG), or "
                + "upper=\"…\" with an optional lower=\"…\" for a band.",
                Line(gen), Column(gen));
            return;
        }

        // The drawing attributes whose value is a fixed word, a number or a list of points. They
        // used to be read only by the generator, so `check` called mode="banana" valid and the run
        // then refused it with a bare sentence and no code. The GENERATOR's own readers are called
        // here rather than their rules repeated: a second copy is a second thing to keep in step,
        // and drifting apart is exactly the failure being closed.
        if (type == "pattern")
        {
            foreach (string name in new[]
                     {
                         "points", "upper", "lower", "mode", "interp", "spread", "ink_threshold",
                         "decimals", "y_range",
                     })
            {
                // A blank y_range= is TDC293: the axis is missing, not misspelt.
                if (!attrs.TryGetValue(name, out string? written)
                    || (name == "y_range" && Whitespace.IsBlank(written)))
                {
                    continue;
                }

                try
                {
                    switch (name)
                    {
                        // The three that carry a DRAWING, read by the same code the run
                        // uses: a `;` that becomes one curve, and points with no width.
                        case "points":
                        case "upper":
                        case "lower":
                            Pattern.Curve.Of(Pattern.PatternGen.Points(attrs[name]), null, 0, null, Pattern.Interp.Linear);
                            break;
                        case "mode": Pattern.PatternGen.Mode(attrs[name]); break;
                        case "interp": Pattern.PatternGen.InterpOf(attrs[name]); break;
                        case "spread": CheckSpreadForMode(attrs); break;
                        case "ink_threshold": Pattern.PatternGen.InkThreshold(attrs); break;
                        case "y_range": Pattern.PatternGen.YRange(attrs[name]); break;
                        default: Pattern.PatternGen.DecimalsOf(attrs); break;
                    }
                }
                catch (Exception e) when (e is ArgumentException or FormatException)
                {
                    RefusedDrawing(gen, name, e);
                }
            }
        }

        // Read only where the file is, so on a plain list header="maybe" stopped the run alone.
        bool headerKnown =
            type != "file" || CheckBooleanAttr(gen.attr(), "header", FileGen.IsHeaderWord);

        string? src = attrs.GetValueOrDefault("src");
        if (Whitespace.IsBlank(src))
        {
            return;
        }

        // The same resolution the generator itself performs, or the validator would refuse a config
        // the run would have handled — an @data/ source above all.
        string path;
        try
        {
            path = FileGen.Resolve(src, _baseDir, DataRoots);
        }
        catch (ArgumentException)
        {
            // Worded as any other unreadable source, as the reference words it: what was asked
            // for, then what was searched — which for an @data/ path with no data folder is
            // nothing at all, and the note says so.
            (int line, int column) = At(gen, "src");
            Error(
                "TDC061", $"cannot read file \"{src}\"",
                FileGen.FormatAttempts(FileGen.Attempts(src, _baseDir, DataRoots)),
                line, column);
            return;
        }

        if (!File.Exists(path))
        {
            (int line, int column) = At(gen, "src");
            Error(
                "TDC061", $"cannot read file \"{src}\"",
                FileGen.FormatAttempts(FileGen.Attempts(src, _baseDir, DataRoots)), line, column);
            return;
        }

        if (type == "pattern")
        {
            // Read as the run will read it, once nothing else is wrong with the gen: a picture with
            // no ink and an interlaced PNG are refused only by looking inside.
            if (_diagnostics.Count == before)
            {
                try
                {
                    Pattern.PatternGen.Of(attrs, _baseDir, DataRoots);
                }
                catch (Exception e)
                {
                    RefusedDrawing(gen, "src", e);
                }
            }

            return;
        }

        if (!attrs.ContainsKey("column") || !headerKnown)
        {
            return;
        }

        // A column that names nothing in the file: caught by loading it, which is the only way to
        // know, and cheap next to discovering it a million rows in.
        try
        {
            FileGen.Load(attrs, _baseDir, DataRoots);
        }
        catch (Exception e) when (e is ArgumentException or IOException)
        {
            (int line, int column) = At(gen, "column");
            Error(
                "TDC062", e.Message,
                "For CSV files, use a header name like column=\"email\" or a 1-based index like "
                + "column=\"2\".",
                line, column);
        }
    }

    /// <summary>
    /// Every attribute is spelled right AND read by this generator.
    /// </summary>
    /// <remarks>
    /// An ignored attribute is a request the config made and silently did not get, which is
    /// indistinguishable from a typo — and the data comes out looking fine either way, which is what
    /// makes it worth stopping for. All errors, matching the reference.
    /// </remarks>
    private void CheckGenAttributes(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs,
        string? type)
    {
        if (type == "template")
        {
            CheckBuiltinTemplateAttrs(gen, attrs);
            // A pack's parameters are open-ended, so the "is this a known name" half cannot run
            // here — but which type reads order= does not depend on the pack, and that half is
            // why order= and parent= sat on a template generator doing nothing.
            foreach (string name in attrs.Keys)
            {
                if (Misplaced.ContainsKey("gen:" + name))
                {
                    Ignored(gen, name, "");
                }
                else if (PackBody.EngineAttributes.Contains(name)
                    && AttributeOwners.TryGetValue(name, out IReadOnlySet<string>? owns)
                    && !owns.Contains("template"))
                {
                    // A name the pack may claim is the pack's business, and the pack-parameter
                    // check judges it with the registry in hand. The line is drawn by what the
                    // ENGINE reads before the pack runs; everything else is handed to the pack.
                    Ignored(
                        gen, name,
                        $"\"{name}\" belongs to {OwnedBy(owns)} — a type=\"template\" generator "
                        + "ignores it.");
                }
                else
                {
                    SayUnread(gen, name, type, attrs);
                }
            }

            return;
        }

        bool hasDistribution =
            !Whitespace.IsBlank(attrs.GetValueOrDefault("distribution"));
        string order = attrs.GetValueOrDefault("order", string.Empty).Trimmed();

        // A misspelled attribute, said below, may be the very one another waits for.
        bool misspelled = attrs.Keys.Any(name => !GenAttrs.Contains(name));

        foreach (string name in attrs.Keys)
        {
            if (!GenAttrs.Contains(name))
            {
                Ignored(
                    gen, name, Misplaced.GetValueOrDefault("gen:" + name, UnknownGenAttr));
                continue;
            }

            // A distribution parameter with no distribution asked for shapes nothing.
            if (DistributionParams.Contains(name) && !hasDistribution)
            {
                Ignored(
                    gen, name,
                    $"\"{name}\" is a parameter of a named distribution — add distribution=\"…\" "
                    + "for it to mean anything. To bound a plain number, put the range in "
                    + "value=\"10..20\".");
                continue;
            }

            // cycle= says what happens when a WALK runs out. Without a walk there is nothing
            // to run out of: the generator draws, and a draw never ends.
            if (name == "cycle" && order != "sequential")
            {
                Ignored(
                    gen, name,
                    "cycle= says what happens when order=\"sequential\" reaches the end of its "
                    + "source. Without order=\"sequential\" the generator draws, and a draw never "
                    + "runs out.");
                continue;
            }

            // A date measured from another column is the fourth member of the derived family,
            // and it was the one nobody added. `running`, `stat` and `formula` are keyed by
            // TYPE below, which a date offset cannot be: it is `type="date"` plus `of=`, and a
            // plain `type="date"` reads every one of these correctly. So it is keyed on `of=`.
            //
            // Measured over six rows, each byte-identical to the plain run: mask=, case=,
            // missing=, missing_as=, anomaly= with its factor, repeat= and percent= all did
            // nothing while `check` called the config valid.
            if (type == "date"
                && attrs.TryGetValue("of", out string? measuredFrom)
                && !Whitespace.IsBlank(measuredFrom)
                && OffsetWrappersNotRead.Contains(name))
            {
                Ignored(
                    gen, name,
                    name == "repeat"
                        ? RepeatNote(type, attrs.GetValueOrDefault("value"), true)
                        : "a date measured from another column with of= is built in declaration "
                          + "order, before the formatting layer runs — the same place a running "
                          + "total is built. Apply it where the value is printed instead: "
                          + "${{Later|mask:x}}, ${{Later|upper}}.");
                continue;
            }

            // A wrapper the type never puts its value through. Separate from the ownership
            // table because the name IS a general wrapper — it works on almost every type,
            // and these two resolve before the layer that applies it.
            if (type is not null
                && WrappersNotRead.TryGetValue(type, out IReadOnlySet<string>? unread)
                && unread.Contains(name))
            {
                // A pool reference is the odd one here: it hands the row a whole MEMBER,
                // not a number. The note said "its number" because the sentence was written
                // for `running` and `stat` and then templated over the type name.
                string held = type == "pool" ? "the member it drew" : "its number";
                Ignored(
                    gen, name,
                    name == "repeat"
                        ? RepeatNote(type, attrs.GetValueOrDefault("value"), false)
                        : $"a type=\"{type}\" generator publishes {held} as it stands — the "
                          + "formatting layer does not run for it. Apply it where the value is "
                          + "printed instead: ${{Total|mask:x}}, ${{Total|upper}}.");
                continue;
            }

            if (AttributeOwners.TryGetValue(name, out IReadOnlySet<string>? owners)
                && type is not null && !owners.Contains(type))
            {
                Ignored(
                    gen, name,
                    $"\"{name}\" belongs to {OwnedBy(owners)} — a type=\"{type}\" generator "
                    + "ignores it.");
            }
            else if (!misspelled)
            {
                SayUnread(gen, name, type, attrs);
            }
        }
    }

    /// <summary>
    /// Report <paramref name="name"/> when nobody reads it beside the attributes this
    /// <c>&lt;gen&gt;</c> has.
    /// </summary>
    private void SayUnread(
        TDCParser.SelfClosingElementContext gen, string name, string? type,
        IReadOnlyDictionary<string, string> attrs)
    {
        if (Companions.Unread(name, type, attrs) is (string message, string hint))
        {
            (int line, int column) = At(gen, name);
            Error("TDC015", message, hint, line, column);
        }
    }

    /// <summary>Why <c>repeat=</c> cannot sit on a generator that publishes one value per row.</summary>
    /// <remarks>
    /// Kept apart from the formatting-layer note the other wrappers get: that one ends by pointing
    /// at <c>${{Total|mask:x}}</c>, which answers <c>mask=</c> and is no answer to someone asking
    /// for a list.
    /// </remarks>
    private static string RepeatNote(string? type, string? value, bool measuresFrom)
    {
        if (type == "pool")
        {
            string pool = (value ?? string.Empty).Trimmed();
            if (pool.Length == 0)
            {
                pool = "Products";
            }

            return $"a type=\"pool\" reference draws one member of \"{pool}\" per row — a whole "
                + "record — so there is no list for repeat= to build. A list in one cell is "
                + "repeat= on a generator that draws values, such as type=\"text\" or "
                + "type=\"regex\"; to print every member of the pool, iterate it with "
                + $"<line each=\"{pool}\">.";
        }

        if (measuresFrom)
        {
            return "a date measured from another column with of= has one date per row, measured "
                + "from that row's source, so there is no list for repeat= to build.";
        }

        return $"a type=\"{type}\" generator publishes one value per row, computed from columns "
            + "that already exist, so there is no list for repeat= to build.";
    }

    /// <summary>The generator types that read an attribute, as a reader is told them.</summary>
    private static string OwnedBy(IEnumerable<string> owners) =>
        Candidates(owners.OrderBy(o => o, StringComparer.Ordinal).Select(o => $"type=\"{o}\""), 6);

    /// <summary>
    /// The two pack-less template paths, against their own closed parameter sets.
    /// </summary>
    /// <remarks>
    /// A pack declares its own parameters and is judged with the registry in hand, where the
    /// template is checked — see <see cref="CheckTemplatePackParams"/>. These two are backed by no
    /// pack, so nothing else checks them.
    /// </remarks>
    private void CheckBuiltinTemplateAttrs(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        if (!attrs.TryGetValue("value", out string? path)
            || !BuiltinTemplateParams.TryGetValue(path, out string[]? parameters))
        {
            return;
        }

        List<string> allowed = parameters.Concat(TemplateWrappers).Distinct().ToList();
        foreach (string name in attrs.Keys)
        {
            if (allowed.Contains(name))
            {
                continue;
            }

            Ignored(
                gen, name,
                $"Parameters of \"{path}\": {Candidates(parameters)}.",
                allowed);
        }
    }

    /// <summary>
    /// A <c>type="template"</c> generator's parameters, judged against the pack it names.
    /// </summary>
    /// <remarks>
    /// Only for an address a pack answers: the two built-in paths have closed sets of their own,
    /// and an address that names a field is not known until the row is.
    /// </remarks>
    private void CheckTemplatePackParams(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs,
        string? type)
    {
        string? value = attrs.GetValueOrDefault("value");
        if (type != "template" || Whitespace.IsBlank(value))
        {
            return;
        }

        // An address that names a column resolves per row, so there is no pack to check here.
        if (value.Contains("${{"))
        {
            return;
        }

        string path = value.Trimmed();
        if (!BuiltinTemplateParams.ContainsKey(path))
        {
            CheckPackParams(gen, attrs, path);
        }
    }

    /// <summary>
    /// Attributes on a template <c>&lt;gen&gt;</c> that the target pack CAN act on.
    /// </summary>
    /// <remarks>
    /// A pack whose body declares <c>&lt;sequence name="domain"&gt;</c> accepts
    /// <c>domain="…"</c> from the caller, and the engine replaces that sequence with the
    /// constant. So the attribute is neither a typo nor ignored — refusing it, as this used to,
    /// made a config that runs in the reference fail here.
    /// <para>
    /// Returns false — leaving the ordinary check to run — when nothing is known about the pack:
    /// an unresolvable address, or no registry at all. Guessing there would produce exactly the
    /// false errors this must not create.
    /// </para>
    /// </remarks>
    private bool CheckPackParams(
        TDCParser.SelfClosingElementContext gen,
        IReadOnlyDictionary<string, string> attrs,
        string path)
    {
        if (_packs is null || path.Length == 0)
        {
            return false;
        }

        // In the locale the pack is picked in: the <gen>'s own `local=`, or the run's.
        string? own = attrs.GetValueOrDefault("local");
        IReadOnlyList<string>? declared = _packs.ParameterNames(path, own ?? _locale);
        if (declared is null)
        {
            return false;
        }

        JudgeParams(gen, attrs, path, declared, _packs.ParameterWidths(path, own ?? _locale));
        return true;
    }

    /// <summary>The same for an address with a column in it, asked of every pack it can name.</summary>
    private void CheckDynamicParams(
        TDCParser.SelfClosingElementContext gen,
        IReadOnlyDictionary<string, string> attrs,
        string path)
    {
        // Asking a pack for its parameters opens its file, so only for an attribute that has to be
        // one.
        if (_packs is null || attrs.Keys.All(PackBody.EngineAttributes.Contains))
        {
            return;
        }

        string locale = attrs.GetValueOrDefault("local") ?? _locale;
        if (DynamicParams.Taken(_packs, path, locale, BuiltinTemplateParams) is { } taken)
        {
            JudgeParams(gen, attrs, path, taken.Declared, taken.Widths);
        }
    }

    private void JudgeParams(
        TDCParser.SelfClosingElementContext gen,
        IReadOnlyDictionary<string, string> attrs,
        string path,
        IReadOnlyList<string> declared,
        IReadOnlyDictionary<string, int> widths)
    {
        foreach (KeyValuePair<string, string> attr in attrs)
        {
            // What the ENGINE reads off any template <gen>, or refuses on all of them under a rule
            // of its own, is no parameter of the pack's. Everything else has to be one the pack
            // declares.
            if (PackBody.EngineAttributes.Contains(attr.Key))
            {
                continue;
            }

            if (declared.Contains(attr.Key))
            {
                // A parameter the pack DOES accept, pinned to a value of the wrong width.
                //
                // The packs that carry a check digit compute it over a fixed layout, so a
                // wrong-width value does not shift the layout — it breaks it. Measured on
                // usa.finance.aba_routing, whose own prefix is 2 characters: prefix="12345"
                // aborted the run with "<at>: index 8 is out of range", naming no file, line
                // or code, and tail="678" said nothing at all and wrote a six-digit number
                // that is not a routing number. check passed on both. Only reported where the
                // width is a FACT read off the pack's own body.
                if (widths.TryGetValue(attr.Key, out int want)
                    && attr.Value.Length != want)
                {
                    (int wl, int wc) = At(gen, attr.Key);
                    Error(
                        "TDC276",
                        $"\"{attr.Key}\" is pinned to {attr.Value.Length} characters, and "
                        + $"\"{path}\" builds its value around a {attr.Key}= of exactly {want}",
                        "A pinned parameter replaces the pack's own value, and this pack has a "
                        + "fixed layout — a check digit is computed over the whole of it. Use a "
                        + $"{attr.Key}= of {want} characters, or drop it and let the pack draw "
                        + "its own.",
                        wl,
                        wc);
                }

                continue;
            }

            string hint = declared.Count > 0
                ? "Parameters of this generator: " + Candidates(declared, 6) + "."
                : "This generator takes no parameters — it produces a fixed shape. "
                    + $"Value passed: \"{attr.Value}\".";
            (int line, int column) = At(gen, attr.Key);
            ErrorNear(
                "TDC072",
                $"\"{attr.Key}\" is not a parameter of \"{path}\" — it would be ignored",
                hint,
                line,
                column,
                Diagnostic.ClosestMatch(attr.Key, declared));
        }
    }

    private void Ignored(
        TDCParser.SelfClosingElementContext gen, string name, string why,
        IEnumerable<string>? candidates = null)
    {
        (int line, int column) = At(gen, name);

        // No near name when the attribute has a sentence of its OWN: `count=` is not a
        // misspelling of anything, and offering `case` beside an explanation of where count=
        // belongs is two answers to one question. In the reference's order, because two
        // candidates can tie on edit distance and the FIRST one wins.
        bool misplaced = Misplaced.TryGetValue("gen:" + name, out string? sentence);
        string near = misplaced
            ? ""
            : Diagnostic.ClosestMatch(name, candidates ?? GenAttrOrder);
        ErrorNear(
            "TDC015", $"<gen> has no \"{name}\" attribute", misplaced ? sentence! : why,
            line, column, near == name ? "" : near);
    }

    /// <summary>TDC271: <c>percent=</c> beside <c>order="sequential"</c> on a text or a file.</summary>
    /// <remarks>
    /// order="sequential" gives row r element <c>r mod N</c> — a rule about POSITION, which leaves
    /// no room for a rule about SHARE. The engine ignores the percent outright, and nothing told
    /// the user: percent="98,1,1" over a hundred rows came out 34/33/33 from a config check had
    /// called valid.
    /// </remarks>
    private void CheckSequentialDropsPercent(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs,
        string? type)
    {
        if (type is not ("text" or "file")
            || attrs.GetValueOrDefault("order")?.Trimmed() != "sequential"
            || !attrs.ContainsKey("percent"))
        {
            return;
        }

        (int line, int column) = At(gen, "percent");
        Error(
            "TDC271",
            $"percent=\"{attrs["percent"]}\" is not read beside order=\"sequential\": "
            + "walking the list in order fixes which value each row gets, so there is no "
            + "share left to apportion",
            "Drop order=\"sequential\" to have the shares apportioned exactly, or drop "
            + "percent= and take the values in the order they are written \u2014 each one "
            + "as often as the others.",
            line, column);
    }

    /// <summary>A text generator's <c>percent=</c>, against the values it shares out.</summary>
    /// <remarks>
    /// Only when there ARE values: without them TDC050 is the whole story, and a mask measured
    /// against nothing would be a second complaint about the same missing attribute.
    /// </remarks>
    private void CheckTextPercent(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs,
        string? type)
    {
        if (type != "text"
            || !attrs.ContainsKey("percent")
            || Whitespace.IsBlank(attrs.GetValueOrDefault("value")))
        {
            return;
        }

        (int line, int column) = At(gen, "percent");
        CheckPercentMask(
            attrs["percent"], SplitCount(attrs["value"]),
            new[] { "TDC051", "TDC052", "TDC053" }, line, column);
        WarnInferredZeros(attrs["percent"], attrs["value"], line, column);
    }

    private void CheckRequiredValue(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs,
        string? type)
    {
        string? value = attrs.GetValueOrDefault("value");
        bool missing = Whitespace.IsBlank(value);
        switch (type)
        {
            case "text":
                if (missing)
                {
                    Error(
                        "TDC050", "<gen type=\"text\"> requires a \"value\" attribute",
                        "Provide comma-separated values, e.g. value=\"Male,Female\".",
                        Line(gen), Column(gen));
                }

                return;

            case "file":
            {
                if (Whitespace.IsBlank(attrs.GetValueOrDefault("src")))
                {
                    Error(
                        "TDC060", "<gen type=\"file\"> requires a \"src\" attribute",
                        "Provide the path to a UTF-8 text file with one value per line.",
                        Line(gen), Column(gen));
                }

                string? row = attrs.GetValueOrDefault("row");
                if (!Whitespace.IsBlank(row)
                    && Whitespace.IsBlank(attrs.GetValueOrDefault("column")))
                {
                    (int line, int column) = At(gen, "row");
                    Error(
                        "TDC064", "row-linked file generators require a CSV \"column\" attribute",
                        "Use column=\"name\" or column=\"2\" together with row=\"sharedKey\".",
                        line, column);
                }

                return;
            }

            case "template":
            {
                if (missing)
                {
                    Error(
                        "TDC070", "<gen type=\"template\"> requires a \"value\" attribute",
                        $"Use a known template path, e.g. {Candidates(KnownTemplatePaths, 3)}.",
                        Line(gen), Column(gen));
                    return;
                }

                if (value!.Contains("${{"))
                {
                    // An address that names a field is not known until the row is, so there is
                    // nothing to look up here but the columns it is made of and what its packs
                    // take.
                    CheckAddressNames(gen, value);
                    CheckDynamicParams(gen, attrs, value);
                    return;
                }

                string path = value;
                if (BuiltinTemplatePaths.Contains(path) || _packs is null)
                {
                    return;
                }

                // `local=` on the <gen> picks the pack, so it decides which locale this check
                // asks about. Reading only the env locale validated a DIFFERENT config than the
                // one that would run: `local="zh"` on a path zh does not ship passed `check`, and
                // the run then died with a raw "unknown template path" from the pack reader.
                // Both as written: ` de ` names no folder, and the run would look for one.
                string tLocale = attrs.GetValueOrDefault("local") ?? _locale;

                if (_packs.Exists(path, tLocale))
                {
                    // The address resolves; whether the file behind it is usable, and every pack
                    // that file draws from, is a separate question, and one worth answering now. A
                    // pack a user wrote themselves is exactly the kind that is malformed, and
                    // finding out on the first row wastes the run.
                    if (_packs.Fault(path, tLocale, _locale) is { } fault)
                    {
                        (int line, int column) = At(gen, "value");
                        Error("TDC170", fault, "", line, column);
                    }
                }
                else
                {
                    this.UnresolvedTemplatePath(gen, value, path, tLocale);
                }

                return;
            }

            case "regex":
                if (missing)
                {
                    Error(
                        "TDC095", "<gen type=\"regex\"> requires a \"value\" attribute",
                        "Provide a finite regex pattern, e.g. value=\"[A-Z]{2}[0-9]{6}\".",
                        Line(gen), Column(gen));
                }

                return;

            case "advanced_regex":
                if (missing)
                {
                    Error(
                        "TDC128", "<gen type=\"advanced_regex\"> requires a \"value\" attribute",
                        "Provide a finite advanced regex pattern, e.g. value=\"(?%{70:RU;30:US})-[0-9]{6}\".",
                        Line(gen), Column(gen));
                }

                return;

            default:
                // Nothing else has a single required attribute.
                return;
        }
    }

    /// <summary>
    /// The number generator's own parsers decide what is valid.
    /// </summary>
    /// <remarks>
    /// A validator with its own idea of a valid range drifts from the generator that reads it, and
    /// then a config passes the check and fails at run time — the worst of both.
    /// </remarks>
    private void CheckNumber(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs,
        string? type)
    {
        if (type != "number")
        {
            return;
        }

        string? distribution = attrs.GetValueOrDefault("distribution");
        if (!Whitespace.IsBlank(distribution))
        {
            foreach (string key in Checks.DistributionConflicts)
            {
                if (attrs.ContainsKey(key))
                {
                    (int line, int column) = At(gen, key);
                    Error(
                        "TDC088",
                        $"<gen type=\"number\" distribution=\"...\"> cannot be combined with "
                        + $"\"{key}\"",
                        $"A distribution replaces the range/percent. Remove \"{key}\", or drop "
                        + "\"distribution\" to use a range.",
                        line, column);
                }
            }

            // rate= beside a normal shapes nothing: it is the exponential's.
            string asked = attrs.GetValueOrDefault("distribution") ?? "";
            foreach (string key in attrs.Keys)
            {
                if (DistributionParams.Contains(key) && !Stats.Distribution.ReadsParam(asked, key))
                {
                    (int line, int column) = At(gen, key);
                    Error(
                        "TDC089", $"\"{key}\" is not a parameter of distribution=\"{asked}\"",
                        Stats.Distribution.Hint(asked), line, column);
                }
            }

            // A parameter written as an EXPRESSION is resolved per row against the other columns,
            // so its VALUE is not knowable here. Stand a plausible number in its place and check
            // everything else — the distribution's name, the parameters it requires, the
            // attributes it refuses — so writing `lambda="Traffic * 0.5"` does not buy silence
            // about the rest of the generator.
            //
            // `1` is the stand-in because every parameter of every distribution accepts it: the
            // positive ones are happy, the unbounded ones do not care. A parameter that resolves
            // to something the distribution rejects — a negative `sd` — is caught by the run,
            // where the value finally exists, with this same message.
            IReadOnlyList<string> dynamic = Stats.DistParams.ExpressionParams(attrs);
            foreach (string param in dynamic)
            {
                CheckParamNames(gen, param, attrs.GetValueOrDefault(param) ?? "");
            }

            var forCheck = new Dictionary<string, string>(attrs, StringComparer.Ordinal);
            foreach (string param in dynamic)
            {
                forCheck[param] = "1";
            }

            // The distribution's own parameters: a shape nobody can draw from is an error before the
            // run, not a surprise on the first row.
            try
            {
                Stats.Distribution.Parse(forCheck);
            }
            catch (ArgumentException e)
            {
                (int line, int column) = At(gen, "distribution");
                Error(
                    "TDC089", e.Message,
                    Stats.Distribution.Hint(attrs.GetValueOrDefault("distribution") ?? ""),
                    line, column);
            }

            return;
        }

        if (attrs.ContainsKey("value"))
        {
            this.CheckDecimalsAttr(gen, attrs);
        }

        // A blank value= is a written attribute, not an absent one. Skipping it here let the
        // generator fall back to its default range and invent numbers for a config that had
        // named none: value="" produced 4 2 8 while the reference refused the same file.
        string? value = attrs.GetValueOrDefault("value");
        if (value is not null && Checks.NumberRangeProblem(value) is not null)
        {
            (int line, int column) = At(gen, "value");
            Error(
                "TDC081", $"invalid number range \"{value}\"",
                "Expected \"bit\", a single number like \"50\", a list like \"10,20,35\", a range \"MIN..MAX\", or a mix of those: \"0,10..20,99\".", line, column);

            // Everything after reads the range — its modifiers, its widths, its shares — so a
            // range that does not parse is the one thing to say, as in the reference.
            return;
        }

        string? firstZero = attrs.GetValueOrDefault("first_zero");
        if (firstZero is not null && !Checks.IsBooleanText(firstZero))
        {
            (int line, int column) = At(gen, "first_zero");
            Error(
                "TDC082", $"invalid first_zero \"{firstZero}\" — expected \"true\" or \"false\"",
                "", line, column);
        }

        string? length = attrs.GetValueOrDefault("length");
        if (length is not null && !Checks.IsValidLength(length))
        {
            (int line, int column) = At(gen, "length");
            Error(
                "TDC083",
                $"invalid length \"{length}\" — expected a positive integer, range, or "
                + "comma-separated length groups",
                "Examples: length=\"10\", length=\"2-10\", length=\"2,10-12\".", line, column);
            return;
        }

        bool hasInclude = !Whitespace.IsBlank(attrs.GetValueOrDefault("include"));
        bool hasExclude = !Whitespace.IsBlank(attrs.GetValueOrDefault("exclude"));
        bool hasModifier = hasInclude || hasExclude;

        // include/exclude turn the draw into a pick from an explicit set of WHOLE numbers, so a
        // fractional value can never be in it: decimals described a draw that is no longer
        // happening. The engine dropped it and emitted integers, and a config asking for 7.71
        // got 8 without a word.
        string decimalsRaw = attrs.GetValueOrDefault("decimals", string.Empty).Trimmed();
        if (hasModifier && decimalsRaw.Length > 0 && decimalsRaw != "0")
        {
            string which = hasInclude && hasExclude ? "include/exclude"
                : hasInclude ? "include" : "exclude";
            (int decLine, int decColumn) = At(gen, "decimals");
            Error(
                "TDC255",
                $"decimals=\"{decimalsRaw}\" cannot be combined with {which}",
                "include= and exclude= build a set of whole numbers and pick one uniformly, so "
                + "there are no fractional values to round. Drop decimals=, or bound the range "
                + "with value= instead of a set.",
                decLine, decColumn);
        }

        if (hasModifier && Whitespace.IsBlank(value))
        {
            Error(
                "TDC087",
                "<gen type=\"number\"> include/exclude require a numeric range in \"value\"",
                "Add a range first, e.g. value=\"0..9\" exclude=\"3\".", Line(gen), Column(gen));
        }
        else if (hasModifier)
        {
            CheckIncludeExclude(gen, attrs, value!);
        }

        this.CheckDecimalsReachSomething(gen, attrs);
        this.CheckFirstZeroIsReachable(gen, attrs);

        // A number's shares are over its LENGTH groups. Without length= there is nothing to share
        // out, and the percent would be dropped in silence — so it is measured against none.
        if (attrs.ContainsKey("percent"))
        {
            (int line, int column) = At(gen, "percent");
            int groups = attrs.ContainsKey("length") ? SplitCount(attrs["length"]) : 0;
            CheckPercentMask(
                attrs["percent"], groups,
                new[] { "TDC084", "TDC085", "TDC086" }, line, column,
                groups == 0
                    ? "Number percent currently applies to length groups, so provide "
                      + "length=\"A,B-C\" first."
                    : null);
        }
    }

    /// <summary>
    /// <c>include=</c> and <c>exclude=</c> read by the generator's own parser, so <c>check</c> says
    /// what the run would stop on: a list that is no list, a set with nothing left in it.
    /// </summary>
    private void CheckIncludeExclude(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs, string value)
    {
        bool readable = true;
        foreach (string label in new[] { "include", "exclude" })
        {
            string? list = attrs.GetValueOrDefault(label);
            if (Whitespace.IsBlank(list))
            {
                continue;
            }

            try
            {
                NumberGen.ParseIntervalList(list, label);
            }
            catch (ArgumentException e)
            {
                readable = false;
                (int line, int column) = At(gen, label);
                Error(
                    "TDC087", e.Message,
                    "Use integers or ranges, e.g. exclude=\"3\" or exclude=\"3,7,40..60\".", line, column);
            }
        }

        if (!readable)
        {
            return;
        }

        try
        {
            NumberGen.ComputeAllowed(
                NumberGen.ParseRanges(value),
                attrs.GetValueOrDefault("include"), attrs.GetValueOrDefault("exclude"));
        }
        catch (ArgumentException e)
        {
            Error(
                "TDC087", e.Message,
                "Make sure include/exclude do not remove every value from the range.",
                Line(gen), Column(gen));
        }
    }

    /// <summary>
    /// <c>decimals=</c> only describes a draw that HAS a fractional part.
    /// </summary>
    /// <remarks>
    /// Two shapes reached the generator and were dropped there:
    /// <c>&lt;gen type="number" length="4" decimals="2"/&gt;</c> emitted 4566, and
    /// <c>&lt;gen type="number" value="1..9" length="3" decimals="2"/&gt;</c> emitted 3.78. The
    /// first has no range, so the generator produces a digit STRING — an identifier — and
    /// there is nothing to round. The second has one, so decimals wins and length is discarded
    /// instead: a fractional value has no integer width to pad to.
    /// </remarks>
    private void CheckDecimalsReachSomething(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        string decimals = (attrs.GetValueOrDefault("decimals") ?? "").Trimmed();
        if (decimals.Length == 0 || decimals == "0")
        {
            return;
        }

        string range = (attrs.GetValueOrDefault("value") ?? "").Trimmed();
        if (range.Length == 0)
        {
            (int line, int column) = At(gen, "decimals");
            Error(
                "TDC277",
                $"decimals=\"{decimals}\" has nothing to round — without value= this generator "
                + "produces a digit string",
                "Give it a range to draw from: value=\"0..100\" decimals=\"2\". A number with "
                + "only length= is an identifier of that many digits, and an identifier has no "
                + "decimal places.",
                line, column);
            return;
        }

        // A bit is one of two whole numbers. `decimals=` turned it into the range 0..1 without a
        // word, so a flag column came out holding 0.78 and 0.59.
        if (range == "bit")
        {
            (int line, int column) = At(gen, "decimals");
            Error(
                "TDC277",
                $"decimals=\"{decimals}\" has nothing to round — value=\"bit\" is a 0 or a 1",
                "Drop decimals= to keep the flag. For a fraction between the two, name the range: "
                + "value=\"0..1\" decimals=\"2\".",
                line, column);
            return;
        }

        string length = (attrs.GetValueOrDefault("length") ?? "").Trimmed();
        if (length.Length > 0)
        {
            (int line, int column) = At(gen, "length");
            Error(
                "TDC278",
                $"length=\"{length}\" is not read beside decimals=\"{decimals}\" — a fractional "
                + "value has no integer width to pad",
                "Keep one of them: decimals= for a fractional value over the range, or length= "
                + "for a whole number padded to a fixed width.",
                line, column);
        }
    }

    /// <summary>
    /// <c>first_zero="false"</c> the range can never satisfy.
    /// </summary>
    /// <remarks>
    /// A drawn value is padded to <c>length</c> with zeros, so it avoids a leading one only by
    /// being wide enough on its own. When the range's largest value has fewer digits than the
    /// width, EVERY draw needs padding — and the generator answered by redrawing a hundred
    /// times and emitting the forbidden shape anyway.
    /// </remarks>
    private void CheckFirstZeroIsReachable(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        if ((attrs.GetValueOrDefault("first_zero") ?? "").Trimmed() != "false")
        {
            return;
        }

        string range = (attrs.GetValueOrDefault("value") ?? "").Trimmed();
        string length = (attrs.GetValueOrDefault("length") ?? "").Trimmed();
        if (range.Length == 0 || length.Length == 0)
        {
            return;
        }

        List<int> widths = new();
        string widest;
        try
        {
            foreach (var choice in NumberGen.ParseLengthChoices(length))
            {
                for (int w = choice.Min; w <= choice.Max; w++)
                {
                    widths.Add(w);
                }
            }

            // Every value lies between the bounds, so none is printed wider than one of them. The
            // sign counts, as it does in `length`: -50 fills three characters.
            widest = NumberGen.ParseRanges(range)
                .SelectMany(r => new[] { r.Max, r.Min })
                .Select(n => n.ToString(CultureInfo.InvariantCulture))
                .Aggregate((a, b) => b.Length > a.Length ? b : a);
        }
        catch (Exception)
        {
            return; // a malformed range or length is already reported above
        }

        // A value renders without a leading zero at width W only if it fills W on its own.
        List<int> unreachable = widths.Where(w => w > 1 && widest.Length < w).ToList();
        if (unreachable.Count == 0)
        {
            return;
        }

        int width = unreachable.Min();
        // Written out digit by digit, and only while such a range exists: nineteen nines are past
        // the 64-bit bounds a range may have.
        string wider = width > 18
            ? "Drop"
            : $"Widen the range — value=\"1{new string('0', width - 1)}..{new string('9', width)}\" — or drop";
        (int fzLine, int fzColumn) = At(gen, "first_zero");
        Error(
            "TDC279",
            $"first_zero=\"false\" cannot be honoured — no value in \"{range}\" reaches {width} digits, "
            + "so every draw has to be padded",
            $"The widest value the range offers is {widest}. {wider} length=, or allow the zero.",
            fzLine, fzColumn);
    }

    private void CheckRegexes(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs,
        string? type)
    {
        string? value = attrs.GetValueOrDefault("value");
        if (Whitespace.IsBlank(value))
        {
            return;
        }

        int limit = _documentRegexMaxLength;
        if (type is "regex" or "advanced_regex"
            && attrs.TryGetValue("regex_max_length", out string? own))
        {
            try
            {
                limit = RegexGen.ParseMaxLength(own);
            }
            catch (ArgumentException e)
            {
                (int line, int column) = At(gen, "regex_max_length");
                Error(
                    "TDC096", e.Message, "Use a positive integer, e.g. regex_max_length=\"64\".",
                    line, column);
                return;
            }
        }

        if (type == "regex")
        {
            string? problem = Checks.RegexProblem(value, limit);
            if (problem is not null)
            {
                (int line, int column) = At(gen, "value");
                Error(
                    "TDC097", $"invalid regex generator pattern: {problem}",
                    "Use finite regex: bounded quantifiers such as {n} or {n,m}; unbounded *, +, and {n,} are rejected.",
                    line, column);
            }
        }
        else if (type == "advanced_regex")
        {
            string? problem = Checks.AdvancedRegexProblem(value, limit);
            if (problem is not null)
            {
                (int line, int column) = At(gen, "value");
                Error(
                    "TDC130", $"invalid advanced_regex generator pattern: {problem}",
                    "Use finite advanced regex. Weighted choice syntax is (?%{70:A;30:B}); branch percentages must sum to 100.", line, column);
            }
        }
    }

    private void CheckSymbol(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs,
        string? type)
    {
        if (type != "symbol")
        {
            return;
        }

        string? value = attrs.GetValueOrDefault("value");
        string? alphabet = attrs.GetValueOrDefault("alphabet");
        bool hasValue = !string.IsNullOrEmpty(value);
        bool hasAlphabet = !string.IsNullOrEmpty(alphabet);

        string hint =
            "Inline: value=\"[a-z]\" or value=\"कखगघ\". Named, e.g. "
            + "alphabet=\"cyrillic.ru.letters\". Known: "
            + Candidates(Checks.AlphabetNames(), 8) + ".";

        int before = _diagnostics.Count;
        if (hasValue && hasAlphabet)
        {
            (int line, int column) = At(gen, "value");
            Error(
                "TDC098", "<gen type=\"symbol\"> accepts either \"value\" or \"alphabet\", not both",
                // The SHORT sentence here: the reader has both spellings in front of them and needs to drop one, not a list of the sixteen named sets.
                "Use `value=\"[a-z]\"` for an inline set, or `alphabet=\"cyrillic.ru.letters\"` "
                + "for a named one.",
                line, column);
        }
        else if (!hasValue && !hasAlphabet)
        {
            // Neither an inline set nor a named one: there is nothing to draw a character from, and
            // the generator would produce empty strings for the whole run.
            Error(
                "TDC098",
                "<gen type=\"symbol\"> requires a \"value\" (inline set) or \"alphabet\" (named)",
                hint, Line(gen), Column(gen));
        }
        else if (hasAlphabet && !Checks.IsKnownAlphabet(alphabet!))
        {
            (int line, int column) = At(gen, "alphabet");
            ErrorNear(
                "TDC099", $"unknown alphabet \"{alphabet}\"",
                "Known alphabets: " + Candidates(Checks.AlphabetNames(), 6) + ".",
                line, column, Diagnostic.ClosestMatch(alphabet!, Checks.AlphabetNames()));
        }
        else if (hasValue)
        {
            CheckCharacters(gen, "value", value, "", "abcd");
        }

        CheckCharacters(gen, "include", attrs.GetValueOrDefault("include"), "symbol include: ", "xyz");
        CheckCharacters(gen, "exclude", attrs.GetValueOrDefault("exclude"), "symbol exclude: ", "xyz");

        // What is left to draw from, asked only of a generator nothing above has complained of.
        if (_diagnostics.Count == before)
        {
            try
            {
                SymbolGen.ResolveChars(attrs);
            }
            catch (ArgumentException e)
            {
                Error(
                    "TDC099", e.Message, "Make sure include/exclude do not remove every character.",
                    Line(gen), Column(gen));
            }
        }

        try
        {
            SymbolGen.ParseLength(attrs.GetValueOrDefault("length"));
        }
        catch (ArgumentException e)
        {
            (int line, int column) = At(gen, "length");
            Error(
                "TDC099", e.Message, "Use a positive integer length, e.g. length=\"8\".",
                line, column);
        }
    }

    /// <summary><c>value=</c>, <c>include=</c> and <c>exclude=</c> name characters in one spelling.</summary>
    private void CheckCharacters(
        TDCParser.SelfClosingElementContext gen, string name, string? raw, string label,
        string example)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return;
        }

        (int line, int column) = At(gen, name);
        try
        {
            if (Unicode.CharSet.Parse(raw).Count == 0 && name == "value")
            {
                Error(
                    "TDC099", $"symbol value \"{raw}\" produces an empty character set",
                    "Provide at least one character, e.g. value=\"abc\" or value=\"[a-z]\".",
                    line, column);
            }
        }
        catch (ArgumentException e)
        {
            Error(
                "TDC099", label + e.Message,
                $"Ranges look like \"[a-z]\"; literals are written directly, e.g. \"{example}\".",
                line, column);
        }
    }

    /// <summary>`plus=` on a date that is not measured from anything.</summary>
    /// <remarks>
    /// <c>plus=</c> belongs to the offset and nothing else reads it, so a lone
    /// <c>plus="3d"</c> was dropped in silence and the column came out as ordinary drawn dates.
    /// "Shift this column by three days" is the natural misreading of it — and this generator
    /// already refuses <c>step=</c> and <c>weekdays=</c> on a drawn date for exactly that reason.
    /// </remarks>
    private void CheckDatePlusWithoutOf(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        if (!attrs.ContainsKey("plus"))
        {
            return;
        }

        (int line, int column) = At(gen, "plus");
        Error(
            "TDC264",
            "<gen type=\"date\" plus=\"…\"> does not say what it is measured from",
            "Add of=\"Name\" to measure from another date column — plus= is how far from it, "
            + "and on its own there is nothing to be far from. To move every drawn date, move "
            + "the range.",
            line, column);
    }

    /// <summary><c>step=</c> on a walked date axis: what it may say, and that anything reads it.</summary>
    private void CheckDateStep(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        if (!attrs.TryGetValue("step", out string? rawStep))
        {
            return;
        }

        string raw = rawStep.Trimmed();
        (int line, int column) = At(gen, "step");
        DateStep.Result parsed = DateStep.ParseStep(raw);

        if (!parsed.Ok)
        {
            // The two failures read differently because they ARE different: one is a spelling
            // nobody meant, the other a step whose meaning would depend on which half was applied
            // first.
            bool mixed = parsed.Why == DateStep.Reason.Mixed;
            Error(
                "TDC247",
                mixed
                    ? $"step=\"{raw}\" mixes a calendar unit with a fixed one"
                    : $"step=\"{raw}\" is not a step this engine can walk",
                mixed
                    ? "A month is 28 to 31 days, so \"one month and fifteen days\" depends on "
                      + "which is applied first. Write one or the other: 45d, or 1mo."
                    : $"Write {DateStep.StepSyntax}. A bare number means days, so step=\"2\" is "
                      + "every other day.",
                line, column);
            return;
        }

        if ((attrs.GetValueOrDefault("order") ?? "").Trimmed() != "sequential")
        {
            Error(
                "TDC248",
                $"step=\"{raw}\" has no order=\"sequential\" on the same <gen> — nothing walks "
                + "the range",
                "Add order=\"sequential\" to walk the range one step at a time, or remove step= "
                + "and let the dates be drawn at random.",
                line, column);
        }
    }

    /// <summary><c>weekdays="mon..fri"</c> — which weekdays a walked axis keeps.</summary>
    /// <remarks>
    /// A FILTER, not a step: the spacing stops being even, since Friday to Monday is a three-day
    /// jump. That is why it is a separate attribute — one word for both operations would stop them
    /// being combinable, and "every 15 minutes, but only on working days" is exactly what gets
    /// asked for.
    /// </remarks>
    private void CheckDateWeekdays(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        if (!attrs.TryGetValue("weekdays", out string? rawDays))
        {
            return;
        }

        string raw = rawDays.Trimmed();
        (int line, int column) = At(gen, "weekdays");

        if (DateStep.ParseWeekdays(raw) is null)
        {
            Error(
                "TDC249",
                $"unknown weekday in weekdays=\"{raw}\"",
                $"Names are {string.Join(", ", DateStep.WeekdayNames)} — a span like \"mon..fri\" "
                + "or a list like \"sun,wed\".",
                line, column);
            return;
        }

        if ((attrs.GetValueOrDefault("order") ?? "").Trimmed() != "sequential")
        {
            Error(
                "TDC248",
                $"weekdays=\"{raw}\" has no order=\"sequential\" on the same <gen> — nothing "
                + "walks the range",
                "Add order=\"sequential\" to walk the range and keep only these days, or remove "
                + "weekdays= and let the dates be drawn at random.",
                line, column);
            return;
        }

        DateStep.Result step = DateStep.ParseStep(attrs.GetValueOrDefault("step"));
        if (step.Step is DateStep.Spec spec && DateStep.FixesWeekday(spec))
        {
            // Two different reasons wear one code, and they must not wear one sentence.
            //
            // A whole number of weeks really does land on the same weekday every time, so the
            // filter matches every row or none. Measured on the STEP rather than on its spelling,
            // so `14d` is caught as surely as `2w`.
            //
            // A CALENDAR step does not: 15 January 2026 is a Thursday, 15 February a Sunday,
            // 15 March a Sunday, 15 April a Wednesday. The combination is still refused — a month
            // holds a different number of days each time — but for its own reason.
            string written = (attrs.GetValueOrDefault("step") ?? "").Trimmed();
            bool wholeWeeks = spec.Months == 0;
            Error(
                "TDC250",
                wholeWeeks
                    ? $"weekdays=\"{raw}\" cannot narrow step=\"{written}\" — that step already "
                        + "fixes the weekday"
                    : $"weekdays=\"{raw}\" cannot narrow step=\"{written}\" — a calendar step is "
                        + "not measured in days",
                wholeWeeks
                    ? "A whole number of weeks lands on the same weekday every time, so this "
                        + "would match every row or none. Use a step that is not a multiple of a "
                        + "week, or drop weekdays=."
                    : "A month and a year hold a different number of days each time, so which "
                        + "rows survive the filter follows the calendar rather than anything "
                        + "written here. Use a step measured in days or hours, or drop weekdays=.",
                line, column);
            return;
        }

        if (WalksNoSuchDay(attrs))
        {
            Error("TDC250", DateGen.NoDayKept(raw), DateGen.NoDayKeptHint, line, column);
        }
    }

    /// <summary>
    /// Does the walk, as written, hold none of the days <c>weekdays=</c> keeps?
    /// </summary>
    /// <remarks>
    /// Asked only of dates written out in the config. <c>today</c>, <c>birth</c> and a date with no
    /// range at all depend on the clock, so the run answers for them; a range that does not read or
    /// runs backwards has its own diagnostic.
    /// </remarks>
    private static bool WalksNoSuchDay(IReadOnlyDictionary<string, string> attrs)
    {
        string value = (attrs.GetValueOrDefault("value") ?? "").Trimmed();
        if (value is "today" or "now" or "birth"
            || (value.Length == 0 && !attrs.ContainsKey("from") && !attrs.ContainsKey("range")))
        {
            return false;
        }

        try
        {
            return DateGen.DateAxis(attrs, "en", 0).Size == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary><c>repeat=</c> together with <c>order="sequential"</c>.</summary>
    /// <remarks>
    /// Well defined apart, undefined together — and the engines proved it by disagreeing:
    /// engine 1 gave the row several elements that were all the SAME value and never advanced,
    /// engines 2 and 3 dropped the repeat list and emitted one walking value. <c>check</c> called
    /// that valid, so the author got data that looks plausible and is wrong differently depending
    /// on which engine answered.
    /// </remarks>
    private void CheckSequentialRepeat(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        if (!attrs.TryGetValue("order", out string? order) || order.Trimmed() != "sequential")
        {
            return;
        }
        if (!attrs.TryGetValue("repeat", out string? rawRepeat))
        {
            return;
        }
        string repeat = rawRepeat.Trimmed();
        if (repeat.Length == 0)
        {
            return;
        }

        // Point at `repeat=`: a walked column is what the author asked for and can keep, and it
        // is the repeat that has to become a number.
        (int line, int column) = At(gen, "repeat");
        if (attrs.GetValueOrDefault("type")?.Trimmed() == "date")
        {
            Error(
                "TDC254",
                "repeat=\"" + repeat + "\" cannot be combined with order=\"sequential\" on a date",
                "A walked date carries an instant beside its text, and a row holding several "
                    + "dates has no single one to give of= and plus=. Walk the dates one per row, "
                    + "or repeat a <gen type=\"text\"> list.",
                line,
                column);
            return;
        }

        if (repeat.Contains("..", StringComparison.Ordinal))
        {
            Error(
                "TDC254",
                "repeat=\"" + repeat + "\" cannot be combined with order=\"sequential\"",
                "A walk advances by a fixed number of values per row, and a row whose length "
                    + "comes from the length quota has no such number — row 5 would start "
                    + "wherever rows 0 to 4 happened to leave off. Give repeat= one number for a "
                    + "walked list, or drop order=\"sequential\" for a fan-out of drawn values.",
                line,
                column);
            return;
        }

        // `distinct` draws without replacement, and a walked row draws nothing: its values are
        // decided by its position. Honouring both is not possible, and silently ignoring one is
        // how a config comes to claim something it never had.
        if (attrs.GetValueOrDefault("distinct")?.Trimmed().ToLowerInvariant() == "true")
        {
            (int dl, int dc) = At(gen, "distinct");
            Error(
                "TDC307",
                "distinct=\"true\" cannot be combined with order=\"sequential\"",
                "A walked row draws nothing — its values are decided by its position — so there "
                    + "is no draw for distinct= to make without replacement. Remove distinct=, or "
                    + "remove order=\"sequential\" so the row draws its values.",
                dl,
                dc);
        }
    }

    /// <summary>
    /// <c>decimals=</c> on a <c>number</c> range or a <c>timeseries</c>: a whole number from 0 to 10
    /// (TDC316).
    /// </summary>
    /// <remarks>
    /// Until this check a range's <c>decimals="17"</c> printed the binary tail of a double here —
    /// <c>6.93276863731443882</c> — and a timeseries took any count. <c>formula</c> (TDC294),
    /// <c>stat</c> (TDC262) and a distribution (TDC089) already refused it.
    /// </remarks>
    private void CheckDecimalsAttr(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        string? raw = attrs.GetValueOrDefault("decimals");
        if (Whitespace.IsBlank(raw))
        {
            return;
        }

        string text = raw.Trimmed();
        if (text.Length <= 3 && text.All(c => c is >= '0' and <= '9') && int.Parse(text, CultureInfo.InvariantCulture) <= 10)
        {
            return;
        }

        (int line, int column) = At(gen, "decimals");
        Error(
            "TDC316",
            $"decimals=\"{text}\" is not a whole number from 0 to 10",
            "decimals= is how many digits follow the point. Past ten they are the binary tail of a "
            + "double, not data — and two implementations print that tail differently.",
            line,
            column);
    }

    /// <summary>The seasonal attributes on a <c>&lt;gen type="timeseries"&gt;</c>.</summary>
    /// <remarks>
    /// <para>
    /// A wave is <c>amplitude·cos(2π·(i − peak)/period)</c>, and <c>period</c>, <c>amplitude</c>
    /// and <c>peak_at</c> describe the SAME waves position by position: <c>period="7,365"</c>
    /// with <c>amplitude="120,400"</c> is a weekly wave 120 tall and a yearly one 400 tall.
    /// Lengths that disagree describe no wave anybody can draw, so they are refused rather than
    /// half-honoured.
    /// </para>
    /// <para>
    /// <c>peak_at=</c> is the row the wave is highest on. Without it the peak sits a quarter
    /// period in, which is where a plain sine already peaked — and for a year of daily rows that
    /// is early April, the one season nobody means by "warmer in summer". It is a ROW, not a
    /// shift: 181 of 365 is the first of July, the first row being 0, and
    /// <c>period</c> is already counted in rows.
    /// </para>
    /// </remarks>
    private void CheckTimeseries(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs,
        string? type)
    {
        if (type != "timeseries")
        {
            return;
        }

        IReadOnlyList<string> periods = WaveEntries(attrs.GetValueOrDefault("period"));
        IReadOnlyList<string> amplitudes = WaveEntries(attrs.GetValueOrDefault("amplitude"));
        IReadOnlyList<string> peaks = WaveEntries(attrs.GetValueOrDefault("peak_at"));

        CheckLevels(gen, attrs);
        this.CheckDecimalsAttr(gen, attrs);
        this.CheckNoiseCorrelation(gen, attrs);
        this.CheckWaveLists(gen, periods, amplitudes, peaks);

        if (!attrs.TryGetValue("peak_at", out string? rawPeak))
        {
            return;
        }

        string raw = rawPeak.Trimmed();
        (int line, int column) = At(gen, "peak_at");

        if (peaks.Count == 0 || !AllNumbers(peaks))
        {
            Error(
                "TDC252", $"peak_at=\"{raw}\" is not a number",
                "peak_at is the row the seasonal wave peaks on, in the same rows as period= and "
                + "counted from 0 — peak_at=\"181\" over period=\"365\" puts the peak at the "
                + "first of July. One entry per period=, so period=\"7,365\" takes peak_at=\"5,181\".",
                line, column);
            return;
        }

        // A wave needs a length before it can have a highest point. Without `period` there is no
        // wave at all, so `peak_at` would be read by nobody.
        if (periods.Count == 0 || !AllNumbers(periods) || periods.Any(p => AsNumber(p) <= 0))
        {
            Error(
                "TDC253",
                $"peak_at=\"{raw}\" has no period= on the same <gen> — there is no wave to "
                + "place a peak on",
                "Add period= (the length of one season, in rows), or remove peak_at=.",
                line, column);
        }
    }

    /// <summary>The three seasonal lists have to line up, and every period has to be a length.</summary>
    /// <remarks>
    /// Both used to be accepted and then half-read: <c>period="7,365" amplitude="120"</c> gave the
    /// yearly wave an amplitude of zero — a config asking for two seasons and getting one, with
    /// nothing said. A <c>0</c> among several periods is the same shape: on its own
    /// <c>period="0"</c> means "no wave", which is a sensible thing to write, but in a list it is
    /// a wave with no length beside waves that have one.
    /// </remarks>
    private void CheckWaveLists(
        TDCParser.SelfClosingElementContext gen,
        IReadOnlyList<string> periods,
        IReadOnlyList<string> amplitudes,
        IReadOnlyList<string> peaks)
    {
        if (periods.Count == 0 || !AllNumbers(periods))
        {
            return;
        }

        if (periods.Count > 1 && periods.Any(p => AsNumber(p) <= 0))
        {
            (int line, int column) = At(gen, "period");
            Error(
                "TDC304",
                $"period=\"{string.Join(",", periods)}\" lists a season with no length — every "
                + "period in a list must be above zero",
                "period=\"0\" on its own means \"no seasonal wave\". Among several it is a wave "
                + "nothing can be drawn from: drop the entry, and its amplitude= with it.",
                line, column);
        }

        // One amplitude for several periods is the shorthand for waves of equal height, and is
        // kept: it reads exactly as it looks. Any other mismatch does not.
        foreach (string name in new[] { "amplitude", "peak_at" })
        {
            IReadOnlyList<string> entries = name == "amplitude" ? amplitudes : peaks;
            if (entries.Count == 0
                || (name == "amplitude" && entries.Count == 1)
                || entries.Count == periods.Count)
            {
                continue;
            }

            (int line, int column) = At(gen, name);
            string hint = name == "amplitude"
                ? "One amplitude per period — period=\"7,365\" amplitude=\"120,400\" — or a "
                    + "single amplitude for waves of equal height."
                : "One peak_at per period: period=\"7,365\" peak_at=\"5,181\".";
            Error(
                "TDC304",
                $"{name}=\"{string.Join(",", entries)}\" has {entries.Count} entries and period= "
                + $"has {periods.Count} — they describe the same waves",
                hint, line, column);
        }
    }

    /// <summary><c>noise_correlation=</c> — how much of one row's noise carries into the next.</summary>
    /// <remarks>
    /// At 1 the noise would stop being noise and become a random walk with no level to return to;
    /// at more than 1 it grows without bound. Both are refused rather than clamped, because a
    /// config asking for either meant something else.
    /// </remarks>
    private void CheckNoiseCorrelation(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        if (!attrs.TryGetValue("noise_correlation", out string? rawValue))
        {
            return;
        }

        string raw = rawValue.Trimmed();
        (int line, int column) = At(gen, "noise_correlation");
        double value = AsNumber(raw);
        if (double.IsNaN(value) || Math.Abs(value) >= 1)
        {
            Error(
                "TDC305", $"noise_correlation=\"{raw}\" must be a number between -1 and 1",
                "It is how much of one row’s noise carries into the next: 0 is independent "
                + "noise, 0.8 is strongly correlated. At 1 the series would wander off and never "
                + "come back.",
                line, column);
            return;
        }

        // Correlation of WHAT, when there is nothing to correlate. `noise="0"` and no `noise=` at
        // all both leave this attribute deciding nothing.
        string noise = attrs.GetValueOrDefault("noise", string.Empty).Trimmed();
        bool silent = noise.Length == 0 || AsNumber(noise) == 0;
        if (value != 0 && silent)
        {
            Error(
                "TDC305", "noise_correlation= without noise= — there is no noise to correlate",
                "Add noise=\"p\" (the strength of the jitter), or remove noise_correlation=.",
                line, column);
        }
    }

    /// <summary>The entries of a comma-separated attribute, or empty when absent or blank.</summary>
    private static IReadOnlyList<string> WaveEntries(string? raw)
    {
        string text = (raw ?? string.Empty).Trimmed();
        return text.Length == 0
            ? Array.Empty<string>()
            : text.Split(',').Select(piece => piece.Trimmed()).ToList();
    }

    private static bool AllNumbers(IReadOnlyList<string> entries) =>
        entries.All(piece => double.IsFinite(AsNumber(piece)));


    private void CheckDate(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs,
        string? type)
    {
        if (type != "date")
        {
            return;
        }

        // Every date answers to the run's locale, an offset as much as a draw.
        CheckEnvLocaleHasDates(gen, attrs);

        // `of=` makes this an OFFSET rather than a draw: a different set of attributes configures
        // it, and a different set of mistakes is possible. Its own checks REPLACE the ones below
        // rather than joining them — everything here is about how a draw is bounded, so it would
        // be a second complaint about the same attribute, naming a rule that no longer applies.
        if ((attrs.GetValueOrDefault("of") ?? "").Trimmed().Length != 0)
        {
            CheckDateOffset(gen, attrs);
            return;
        }

        // The reference's order: how the date is written, then how it walks, then its bounds.
        CheckDateCommonAttrs(gen, attrs);
        CheckDatePlusWithoutOf(gen, attrs);
        CheckDateStep(gen, attrs);
        CheckDateWeekdays(gen, attrs);

        // `from=` alone is an OPEN axis when the range is WALKED: the end of such an axis is
        // start + count × step, a consequence rather than an input. On a DRAWN date one end
        // genuinely means nothing, and that is what this refuses — and all it says: every check
        // after it reads the span this one has just called incomplete.
        bool walked = (attrs.GetValueOrDefault("order") ?? "").Trimmed() == "sequential";
        bool openAxis = walked && attrs.ContainsKey("from") && !attrs.ContainsKey("to");
        if (!openAxis && attrs.ContainsKey("from") != attrs.ContainsKey("to"))
        {
            Error(
                "TDC150",
                "<gen type=\"date\"> requires both \"from\" and \"to\" when either is used",
                "Use from=\"2020-01-01\" to=\"2025-12-31\" or value=\"2020-01-01..2025-12-31\".",
                Line(gen), Column(gen));
            return;
        }

        this.CheckOneDateSpelling(gen, attrs);
        if (CheckDateValues(gen, attrs))
        {
            this.CheckDateRangeNotReversed(gen, attrs);
        }
    }

    /// <summary>
    /// <c>&lt;env local="af"&gt;</c> with a date the run will render in ENGLISH.
    /// </summary>
    /// <remarks>
    /// The same value is refused outright on <c>&lt;gen type="date" local="af"&gt;</c> (TDC153)
    /// and was silently downgraded here. Refusing it on <c>&lt;env local=&gt;</c> would be wrong —
    /// a locale can be a perfectly good source of NAMES and still ship no month names, and
    /// refusing would forbid the Afrikaans name pack because Afrikaans dates are missing. So this
    /// warns, and only when the format actually reads the locale: <c>YYYY-MM-DD</c> is the same
    /// in every language, while a missing <c>format=</c> is not, because the default <c>L</c> is
    /// a layout the locale chooses. Bracketed text is stripped first — <c>[LL]</c> is a literal.
    /// </remarks>
    private void CheckEnvLocaleHasDates(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        if (_locale is null || Checks.IsKnownDateLocale(_locale))
        {
            return;
        }

        if (attrs.ContainsKey("local"))
        {
            return; // its own local= is TDC153's business
        }

        string? format = attrs.GetValueOrDefault("format");
        if (!Whitespace.IsBlank(format))
        {
            var outside = new System.Text.StringBuilder();
            bool inside = false;
            foreach (char ch in format)
            {
                if (ch == '[') { inside = true; }
                else if (ch == ']') { inside = false; }
                else if (!inside) { outside.Append(ch); }
            }

            string plain = outside.ToString();
            bool readsLocale = new[] { "MMMM", "MMM", "dddd", "ddd", "L" }
                .Any(t => plain.Contains(t, StringComparison.Ordinal));
            if (!readsLocale)
            {
                return;
            }
        }

        if (DateLocales.FaultOf(_locale) is { } fault)
        {
            Error("TDC170", fault, "", Line(gen), Column(gen));
            return;
        }

        Warn(
            "TDC272",
            $"locale \"{_locale}\" ships no date translations, so this date renders in English",
            $"Built-in date locales: {Candidates(DateLocales.Names, 6)} \u2014 and any locale "
            + "whose data pack ships a DATE_LOCALE.json translates its dates too. Use "
            + "format=\"YYYY-MM-DD\" \u2014 or any format without month or weekday names \u2014 to get the same text "
            + "in every language, or accept the English month names.",
            Line(gen), Column(gen));
    }

    /// <summary>One spelling of the range, not two.</summary>
    /// <remarks>
    /// <c>value=</c>, the <c>from</c>/<c>to</c> pair and <c>range=</c> are three ways to say the
    /// same thing, and the generator reads them in that order and stops. Writing two put one of
    /// them in the file and did nothing with the other, without a word: <c>value="2020-05-05"
    /// from="1990-01-01" to="1990-12-31"</c> produced 1990-05-11.
    /// </remarks>
    private void CheckOneDateSpelling(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        var spellings = new List<string>();
        if (!Whitespace.IsBlank(attrs.GetValueOrDefault("value")))
        {
            spellings.Add("value=");
        }

        if (attrs.ContainsKey("from") || attrs.ContainsKey("to"))
        {
            spellings.Add("from=/to=");
        }

        if (attrs.ContainsKey("range"))
        {
            spellings.Add("range=");
        }

        if (spellings.Count < 2)
        {
            return;
        }

        string listed = string.Join(", ", spellings.Take(spellings.Count - 1))
            + " and " + spellings[^1];
        string count = spellings.Count == 2 ? "two spellings" : "three spellings";
        Error(
            "TDC280",
            $"<gen type=\"date\"> carries {listed} — they are {count} of the same range, and "
            + "only the first is read",
            "Keep one: value=\"2020-01-01..2025-12-31\", or from=\"2020-01-01\" to=\"2025-12-31\", "
                + "or range=\"2020-01-01..2025-12-31\". `value=\"today\"`, `\"now\"` and `\"birth\"` are spellings too, so they cannot carry a from/to either.",
            Line(gen), Column(gen));
    }

    /// <summary>A range whose end is before its start, refused rather than swapped.</summary>
    /// <remarks>
    /// The draw took min and max of the two ends, so <c>from="2020-01-01" to="2010-01-01"</c>
    /// produced perfectly plausible dates from the range the author did NOT write. The date page
    /// already states the rule for <c>plus=</c>: write the smaller bound first, and a typo is
    /// refused rather than quietly swapped.
    /// </remarks>
    private void CheckDateRangeNotReversed(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        var pairs = new List<(string Start, string End, string Where)>
        {
            ((attrs.GetValueOrDefault("from") ?? "").Trimmed(),
             (attrs.GetValueOrDefault("to") ?? "").Trimmed(), "to"),
        };
        string raw = (attrs.GetValueOrDefault("range") ?? attrs.GetValueOrDefault("value") ?? "")
            .Trimmed();
        int dots = raw.IndexOf("..", StringComparison.Ordinal);
        if (dots > 0)
        {
            pairs.Add((raw[..dots], raw[(dots + 2)..],
                attrs.ContainsKey("range") ? "range" : "value"));
        }

        foreach ((string startRaw, string endRaw, string where) in pairs)
        {
            if (startRaw.Length == 0 || endRaw.Length == 0)
            {
                continue;
            }

            DateParse.Parsed start;
            DateParse.Parsed end;
            try
            {
                start = DateParse.DateTime(startRaw);
                end = DateParse.DateTime(endRaw);
            }
            catch (Exception)
            {
                continue; // already reported by the value checks above
            }

            if (Tdcv2.Date.Calendar.ToEpochMillis(start.Value) <= Tdcv2.Date.Calendar.ToEpochMillis(end.Value))
            {
                continue;
            }

            ReversedRange(gen, where, startRaw, endRaw, $"\"{endRaw}\"..\"{startRaw}\"");
        }
    }

    /// <summary>
    /// The one complaint about a range written backwards; <paramref name="turned"/> is the range the
    /// right way round.
    /// </summary>
    private void ReversedRange(
        TDCParser.SelfClosingElementContext gen, string where, string start, string end, string turned)
    {
        (int line, int column) = At(gen, where);
        Error(
            "TDC281",
            $"the range ends before it starts — \"{end}\" is earlier than \"{start}\"",
            $"Write the earlier bound first: {turned}.",
            line, column);
    }

    /// <summary>
    /// The dates themselves parse.
    /// </summary>
    /// <remarks>
    /// Without this a <c>from="notadate"</c> reached the generator and failed there, which is a
    /// crash at render time instead of a diagnostic at validation time — and the reference reports
    /// it here.
    /// </remarks>
    /// <returns>Whether the range parses; one that does not is not then judged for its direction.</returns>
    private bool CheckDateValues(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        try
        {
            bool hasFrom = attrs.TryGetValue("from", out string? from);
            bool hasTo = attrs.TryGetValue("to", out string? to);
            if (hasFrom && hasTo)
            {
                DateParse.DateTime(from!);
                DateParse.DateTime(to!);
            }
            else if (hasFrom && (attrs.GetValueOrDefault("order") ?? "").Trimmed() == "sequential")
            {
                // `from=` alone is an open walk's start, and is read as one. Unread, a year 0 there
                // passed `check` and was refused only by the run. A lone end on a DRAWN date is
                // TDC150's to report, so it is not parsed for a second complaint.
                DateParse.DateTime(from!);
            }

            if (attrs.TryGetValue("range", out string? range))
            {
                DateParse.ParseRange(range);
            }

            string value = attrs.GetValueOrDefault("value", "").Trimmed();
            if (value.Length > 0)
            {
                CheckDateValue(value);
            }

            // On every drawn date, not only value="birth", as the reference checks them: beside
            // a misspelt value= the ages are the one sign of what was meant.
            DateGen.CheckBirthAges(attrs);
            return true;
        }
        catch (ArgumentException e)
        {
            // Whichever attribute the reader would look at first — the complaint is about the span,
            // and pointing at one of its two ends names only half of it.
            (int line, int column) = At(gen, PrimaryDateAttr(attrs));
            Error(
                "TDC151", e.Message,
                "Examples: value=\"2020-01-01..2025-12-31\", value=\"birth\", value=\"today\", "
                + "or value=\"now\".",
                line, column);
            return false;
        }
    }

    /// <summary>A <c>value=</c> that is a date, a range, or one of the words the generator knows.</summary>
    private static void CheckDateValue(string value)
    {
        if (value is "birth" or "today" or "now")
        {
            return;
        }

        if (value.Contains(".."))
        {
            DateParse.ParseRange(value);
            return;
        }

        DateParse.DateTime(value);
    }

    /// <summary>
    /// The <c>format=</c> of a date column, checked the same way wherever a date is printed.
    /// </summary>
    /// <remarks>
    /// A drawn date and a date measured from another (<c>of=</c>/<c>plus=</c>) both print through
    /// <c>format=</c>, and only the drawn one used to have it checked: <c>format="YYY"</c> on an
    /// offset printed <c>25Y</c> on every row and <c>check</c> called the file valid.
    /// </remarks>
    /// <summary>The token to write instead of a refused one, or null. An unclosed <c>[</c> has none.</summary>
    private static string? SuggestedDateToken(string format)
    {
        try
        {
            return DateFormatter.FindUnknownToken(format)?.Instead;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private const string TokensHint =
        "Use Moment-like tokens such as YYYY-MM-DD, DD.MM.YYYY, L, LL, or bracket literals [text].";

    private void CheckDateFormat(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        if (!attrs.TryGetValue("format", out string? format))
        {
            return;
        }

        (int line, int column) = At(gen, "format");
        if (Whitespace.IsBlank(format))
        {
            Error("TDC152", $"format=\"{format}\" prints nothing", TokensHint, line, column);
            return;
        }

        try
        {
            DateFormatter.CheckFormat(format);
        }
        catch (ArgumentException e)
        {
            ErrorNear(
                "TDC152", e.Message, TokensHint,
                line, column, SuggestedDateToken(format));
            return;
        }

        string? minutes = DateFormatter.MinutesWithoutClock(format);
        if (minutes is null)
        {
            return;
        }

        _diagnostics.Add(
            Diagnostic.Warning(
                "TDC310",
                $"\"{minutes}\" in format=\"{format}\" is minutes, and nothing else here is a time "
                + "of day",
                "A date without a time prints minutes as 00 on every row. The month is \"MM\" (or "
                + "\"M\"); if the minutes are meant, put the hour beside them — HH:mm.",
                line, column) with
            {
                Suggestion = $"did you mean \"{minutes.ToUpperInvariant()}\" (the month)?",
            });
    }

    /// <summary>
    /// The attributes every date-shaped generator shares: how it is formatted, and how precise it is.
    /// </summary>
    /// <remarks>
    /// Also reached from the pack templates <c>date.range</c> and <c>person.b_day</c>, which are
    /// dates wearing a different address and would otherwise skip these checks entirely.
    /// </remarks>
    private void CheckDateCommonAttrs(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        CheckDateFormat(gen, attrs);

        string? local = attrs.GetValueOrDefault("local");
        if (local is not null && DateLocales.FaultOf(local) is { } fault)
        {
            (int line, int column) = At(gen, "local");
            Error("TDC170", fault, "", line, column);
        }
        else if (local is not null && !Checks.IsKnownDateLocale(local))
        {
            (int line, int column) = At(gen, "local");
            ErrorNear(
                "TDC153", $"unknown date locale \"{local}\"",
                $"Built-in date locales: {Candidates(DateLocales.Names, 6)} \u2014 and any locale "
                + "whose data pack ships a DATE_LOCALE.json is known once its packs are installed.",
                line, column, Diagnostic.ClosestMatch(local, DateLocales.Names));
        }

        if (attrs.TryGetValue("precision", out string? precision))
        {
            try
            {
                DateGen.ParsePrecision(precision, DateGen.Precision.Day);
            }
            catch (ArgumentException e)
            {
                (int line, int column) = At(gen, "precision");
                Error("TDC154", e.Message, "", line, column);
            }
        }
    }

    /// <summary><c>oldest</c>/<c>youngest</c> on a birth date: whole ages, and in that order.</summary>
    private void CheckBirthAges(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        try
        {
            DateGen.CheckBirthAges(attrs);
        }
        catch (ArgumentException e)
        {
            (int line, int column) = At(gen, PrimaryDateAttr(attrs));
            Error("TDC151", e.Message, "", line, column);
        }
    }

    /// <summary>The attribute a date complaint points at, in the order the reference tries them.</summary>
    private static string PrimaryDateAttr(IReadOnlyDictionary<string, string> attrs)
    {
        foreach (string name in new[] { "value", "range", "from", "to", "oldest", "youngest" })
        {
            if (attrs.ContainsKey(name))
            {
                return name;
            }
        }

        return "value";
    }

    /// <summary>
    /// <c>date.range</c> and <c>person.b_day</c>: pack addresses that are date generators.
    /// </summary>
    /// <remarks>
    /// They take the same attributes and can be wrong in the same ways, so they are checked the same
    /// way rather than passing through as ordinary template lookups.
    /// </remarks>
    private void CheckDateTemplates(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs,
        string? type)
    {
        if (type != "template")
        {
            return;
        }

        string path = attrs.GetValueOrDefault("value", "").Trimmed();
        if (path == "date.range")
        {
            if (!attrs.TryGetValue("range", out string? range))
            {
                Error(
                    "TDC072", "<gen value=\"date.range\"> requires a \"range\" attribute",
                    "Syntax: range=\"YYYY.MM.DD - YYYY.MM.DD\".", Line(gen), Column(gen));
                return;
            }

            try
            {
                DateParse.Range parsed = DateParse.LegacyRange(range);
                CheckDateCommonAttrs(gen, attrs);
                if (Tdcv2.Date.Calendar.ToEpochMillis(parsed.Start.Value)
                    > Tdcv2.Date.Calendar.ToEpochMillis(parsed.End.Value))
                {
                    string[] ends = range.Split('-').Select(end => end.Trimmed()).ToArray();
                    ReversedRange(gen, "range", ends[0], ends[1], $"\"{ends[1]} - {ends[0]}\"");
                }
            }
            catch (ArgumentException e)
            {
                (int line, int column) = At(gen, "range");
                Error(
                    "TDC073", e.Message,
                    "Expected two valid dates in \"YYYY.MM.DD - YYYY.MM.DD\" form.", line, column);
            }

            return;
        }

        if (path == "person.b_day")
        {
            CheckDateCommonAttrs(gen, attrs);
            CheckBirthAges(gen, attrs);
        }
    }

    /// <summary><c>value=</c> and <c>step=</c> on a counter have to be numbers.</summary>
    private void CheckCounter(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs,
        string? type)
    {
        if (type is not ("increment" or "decrement"))
        {
            return;
        }

        // The generator's own reading, so `check` and the run cannot disagree about what a
        // number is. Blank is not one: a start that names nothing used to count 0 1 2.
        foreach (Generators.Counter.Fault fault in Generators.Counter.Faults(
            attrs.GetValueOrDefault("value"), attrs.GetValueOrDefault("step")))
        {
            (int line, int column) = At(gen, fault.Attribute);
            Error(
                "TDC090", fault.Message,
                fault.TooLong
                    ? "A counter counts in units of its last decimal place — the longer of value= "
                      + "and step= — and that number has to fit a signed 64-bit integer: "
                      + "9223372036854775807 for a whole counter, 92233720368547758.07 for one with "
                      + "two decimals."
                    : "",
                line, column);
        }
    }

    /// <summary>
    /// Every column an expression-valued parameter names must be declared ABOVE it.
    /// </summary>
    /// <remarks>
    /// The same rule <c>formula</c>, <c>running</c> and <c>of=</c> follow, and for a sharper
    /// reason than a typo: a FORWARD reference makes the two engines disagree — the streaming
    /// registry answers it and the in-memory one does not — so one config would mean two
    /// datasets. TDC240 is shared with them on purpose; it is the same complaint about the same
    /// thing.
    /// </remarks>
    private void CheckParamNames(
        TDCParser.SelfClosingElementContext gen, string param, string source, string place = "sequence")
    {
        // The little language itself. The name loop below is about which COLUMNS a parameter
        // reads and says nothing about whether the expression is one the evaluator can run.
        (int pl, int pc) = At(gen, param);
        string kind = param == "expr" ? "expression" : "parameter";
        string article = "aeiou".Contains(char.ToLowerInvariant(param[0])) ? "an" : "a";
        CheckIfExpression(source, pl, pc, $"{param}= {kind}", article);

        Expr.Expr parsed;
        try
        {
            parsed = Expr.Expr.Parse(source);
        }
        catch (Exception)
        {
            return; // Not an expression at all — TDC089 reports it.
        }

        if (param == "expr" && !(_sequential || place != "sequence") && CallsPrev(parsed))
        {
            // Inside a branch or a record TDC295 has the whole story, whatever the mode.
            Error("TDC331", Expr.Evaluate.PrevNeedsOrder, "", pl, pc);
        }

        // A column may read its OWN previous row — that is what prev() is for — so its own name
        // is exempt HERE and nowhere else. Everything else still answers to declared-above.
        var prevTargets = new HashSet<string>(StringComparer.Ordinal);
        CollectPrevTargets(parsed, prevTargets);
        string? own = param == "expr"
            && _currentSequence is not null && prevTargets.Contains(_currentSequence)
            ? _currentSequence
            : null;
        var visible = new ExprReads.VisibleNames(_declaredAboveOrder, _valuelessNames, _finiteValues);
        var site = new ExprReads.Site(param, pl, pc);
        // In the order they are written: two names are reported as a reader meets them.
        (List<ExprReads.Read> names, List<ExprReads.Read> words) = ExprReads.In(parsed);
        var reported = new HashSet<string>(StringComparer.Ordinal);
        foreach (ExprReads.Read read in names)
        {
            string name = read.Root;
            if (Checks.IsRowBuiltin(name) || name == own)
            {
                continue;
            }

            bool settled = ExprReads.Settled(read, visible, site, out Diagnostic? complaint);
            if (complaint is not null)
            {
                _diagnostics.Add(complaint);
            }

            if (settled || _declaredAboveOrder.Contains(name, StringComparer.Ordinal) || !reported.Add(name))
            {
                continue;
            }

            // The sentence follows what this attribute IS. `expr=` is the formula itself, and
            // calling it "a parameter" described something else entirely — the note is the half a
            // reader acts on, so it has to be about the thing in front of them.
            ErrorNear(
                "TDC240", $"\"{name}\" in {param}= is not a sequence declared above this one",
                _declaredAboveOrder.Count == 0
                    ? param == "expr"
                        ? "A formula is computed from columns that already exist, so the columns "
                          + "it reads have to come first."
                        : "A parameter reads columns that already exist, so the columns it reads "
                          + "have to come first."
                    : "Declared above: " + Candidates(_declaredAboveOrder, 6) + ".",
                pl, pc, Diagnostic.ClosestMatch(name, _declaredAboveOrder));
        }

        foreach (ExprReads.Read word in words)
        {
            CheckWord(word, visible, site);
        }
    }

    /// <summary>
    /// A word that stands where text may be meant: a record's name or a field it lacks is refused
    /// there too, and a word one slip away from a column is worth a warning.
    /// </summary>
    private void CheckWord(ExprReads.Read word, ExprReads.VisibleNames visible, ExprReads.Site site)
    {
        if (!ExprReads.Settled(word, visible, site, out Diagnostic? complaint))
        {
            complaint = ExprReads.NearColumnWarning(word, visible, site);
        }

        if (complaint is not null)
        {
            _diagnostics.Add(complaint);
        }
    }

    /// <summary>Every column named as the FIRST argument of a <c>prev(...)</c> call.</summary>
    /// <remarks>
    /// Read off the tree rather than the text, so <c>prevention</c> and a quoted "prev(" inside a
    /// string are not mistaken for the form.
    /// </remarks>
    private static void CollectPrevTargets(Expr.Expr root, ISet<string> found)
    {
        foreach (Expr.Expr node in Expr.Chain.EachNode(root))
        {
            if (node is Expr.Expr.Call { Callee: "prev" } c
                && c.Args.Count > 0 && c.Args[0] is Expr.Expr.Name target)
            {
                found.Add(target.Value);
            }
        }
    }

    /// <summary>
    /// Everything a running total cannot do without.
    ///
    /// Two things have to hold before the engine sees it, and neither is discoverable from
    /// the row it stands on: it has to say WHAT to accumulate and HOW, and the column it
    /// reads has to be declared ABOVE it — the same rule <c>parent=</c> follows.
    /// </summary>
    private void CheckRunning(
        TDCParser.SelfClosingElementContext gen,
        IReadOnlyDictionary<string, string> attrs,
        string? type)
    {
        if (type != "running")
        {
            return;
        }

        if ((attrs.GetValueOrDefault("of") ?? "").Trimmed().Length == 0)
        {
            Error(
                "TDC239", "<gen type=\"running\"> does not say what to accumulate",
                "Name the column it adds up: of=\"Delta\". A running total reads another "
                + "sequence — it draws nothing of its own.",
                Line(gen), Column(gen));
        }

        if ((attrs.GetValueOrDefault("accumulate") ?? "").Trimmed().Length == 0)
        {
            Error(
                "TDC239", "<gen type=\"running\"> does not say how to accumulate",
                "Add accumulate=\"…\" — one of: " + string.Join(", ", Accumulate.Ops) + ".",
                Line(gen), Column(gen));
        }

        string opening = attrs.GetValueOrDefault("base") ?? "";
        if (opening.Trimmed().Length != 0 && !Accumulate.IsNumberText(opening))
        {
            (int line, int column) = At(gen, "base");
            Error("TDC090", $"invalid base \"{opening}\" — expected a number", "", line, column);
        }

        // `of=` and `reset=` both read a column, so both take the rule. Reported separately:
        // naming the wrong one would send the reader to the wrong attribute.
        foreach (string name in new[] { "of", "reset" })
        {
            string value = (attrs.GetValueOrDefault(name) ?? "").Trimmed();
            if (value.Length == 0 || _declaredAboveOrder.Contains(value, StringComparer.Ordinal))
            {
                continue;
            }

            (int line, int column) = At(gen, name);
            ErrorNear(
                "TDC240", $"{name}=\"{value}\" is not a sequence declared above this one",
                _declaredAboveOrder.Count == 0
                    ? "A running total is built from a column that already exists, so the "
                      + "column it reads has to come first."
                    : "Declared above: " + Candidates(_declaredAboveOrder, 6) + ".",
                line, column, Diagnostic.ClosestMatch(value, _declaredAboveOrder));
        }
    }

    /// <summary>
    /// <c>${{Name}}</c> written into an attribute that does not read it.
    /// </summary>
    /// <remarks>
    /// Interpolation reaches exactly two places: the TEXT inside a <c>&lt;line&gt;</c>'s
    /// <c>&lt;data&gt;</c>, and
    /// <c>&lt;gen type="template" value=&gt;</c>. Everywhere else the braces are eight literal
    /// characters — and the generator that receives them complains about whatever it happens to
    /// be parsing: an invalid number range, an invalid date, a bad quantifier, an unknown
    /// alphabet — while <c>type="text"</c> said nothing at all and emitted the braces. Five
    /// messages and one silence for one mistake, none of them naming it.
    /// </remarks>
    private bool CheckAttrInterpolation(
        TDCParser.SelfClosingElementContext gen,
        IReadOnlyDictionary<string, string> attrs,
        string? type)
    {
        bool found = false;
        foreach (KeyValuePair<string, string> entry in attrs)
        {
            if (entry.Value is null || !entry.Value.Contains("${{", StringComparison.Ordinal))
            {
                continue;
            }

            // The one place it works: a pack path finished by another column.
            if (entry.Key == "value" && type == "template")
            {
                continue;
            }

            (int line, int column) = At(gen, entry.Key);
            Error(
                "TDC263",
                $"${{{{…}}}} in {entry.Key}= is not expanded — the braces are literal text here",
                "Interpolation reaches the text inside the <data> of a <line>, a <case> or a "
                + "<default>, and <gen type=\"template\" value=>. To make one column depend on "
                + "another, read it in an if= condition, or build the value in a <compute> "
                + "sequence.",
                line, column);
            found = true;
        }

        return found;
    }

    /// <summary>
    /// Everything a statistic cannot do without.
    /// </summary>
    /// <remarks>
    /// The same two things a running total needs, for the same two reasons: it has to say WHAT to
    /// summarise and WHICH statistic, and the column it reads has to be declared ABOVE it. The
    /// declaration-order complaint is TDC240, shared with <c>running</c> on purpose — the same
    /// rule with the same fix.
    /// </remarks>
    private void CheckStat(
        TDCParser.SelfClosingElementContext gen,
        IReadOnlyDictionary<string, string> attrs,
        string? type)
    {
        if (type != "stat")
        {
            return;
        }

        string of = (attrs.GetValueOrDefault("of") ?? "").Trimmed();
        if (of.Length == 0)
        {
            Error(
                "TDC262", "<gen type=\"stat\"> does not say what to summarise",
                "Name the column it reads: of=\"Price\". A statistic reads another sequence — "
                + "it draws nothing of its own.",
                Line(gen), Column(gen));
        }

        string rawOp = (attrs.GetValueOrDefault("op") ?? "").Trimmed();
        if (rawOp.Length == 0)
        {
            Error(
                "TDC262", "<gen type=\"stat\"> does not say which statistic",
                "Add op=\"…\" — one of: " + string.Join(", ", Stat.Ops) + ".",
                Line(gen), Column(gen));
        }
        else
        {
            try
            {
                Stat.ParseOp(attrs);
            }
            catch (StatException e)
            {
                (int line, int column) = At(gen, "op");
                ErrorNear(
                    "TDC262", e.Message, "One of: " + string.Join(", ", Stat.Ops) + ".",
                    line, column,
                    Diagnostic.ClosestMatch(attrs.GetValueOrDefault("op", "").Trimmed(), Stat.Ops));
            }
        }

        try
        {
            Stat.ParseDecimals(attrs);
        }
        catch (StatException e)
        {
            (int line, int column) = At(gen, "decimals");
            Error(
                "TDC262", e.Message,
                "decimals= rounds the answer. A mean, a median and a standard deviation are "
                + "ratios and print in full without it; sum, min and max keep the exact scale of "
                + "the column.",
                line, column);
        }

        if (of.Length != 0 && !_declaredAboveOrder.Contains(of, StringComparer.Ordinal))
        {
            (int line, int column) = At(gen, "of");
            ErrorNear(
                "TDC240", $"of=\"{of}\" is not a sequence declared above this one",
                _declaredAboveOrder.Count == 0
                    ? "A statistic is built from a column that already exists, so the column it "
                      + "reads has to come first."
                    : "Declared above: " + Candidates(_declaredAboveOrder, 6) + ".",
                line, column, Diagnostic.ClosestMatch(of, _declaredAboveOrder));
        }
    }

    /// <summary>Is <paramref name="name"/> a field, declared above, of a pool built inside the rows?</summary>
    private bool IsRowPoolField(string name)
    {
        int dot = name.IndexOf('.');
        return dot >= 0
            && _rowPools.TryGetValue(name[..dot], out RowPoolInfo? info)
            && info.Fields.Contains(name[(dot + 1)..], StringComparer.Ordinal)
            && _declaredAboveOrder.Contains(name, StringComparer.Ordinal);
    }

    /// <summary>
    /// <c>plus="Dur m"</c> reads a column, and the same two rules hold for it as for <c>of=</c>.
    /// </summary>
    /// <remarks>
    /// It has to exist ABOVE this one, since the offset is built in declaration order, and it has to
    /// hold one number per row rather than a <c>repeat=</c> list. Both are TDC240, as for <c>of=</c>.
    /// </remarks>
    private void CheckDistanceColumn(TDCParser.SelfClosingElementContext gen, string column, string plus)
    {
        (int line, int at) = At(gen, "plus");
        if (_listsInReach.Contains(column))
        {
            Error(
                "TDC240",
                $"plus=\"{plus}\" reads \"{column}\", which repeats — each cell holds a LIST of numbers",
                "A distance is one number per row. Drop repeat= on that column, or read another one.",
                line, at);
            return;
        }

        if (IsRowPoolField(column))
        {
            Error(
                "TDC240",
                $"plus=\"{plus}\" reads \"{column}\", a field of a pool the row builds — each cell "
                + "holds a LIST of numbers",
                "A distance is one number per row. Read a column of the row, or measure inside the "
                + "pool, where a member reads one number.",
                line, at);
            return;
        }

        if (_declaredAboveOrder.Contains(column, StringComparer.Ordinal))
        {
            return;
        }

        string hint = "plus= with a name reads how far from that column, row by row, so the column "
            + "has to come first. A number is read as itself: plus=\"20m\"."
            + (_declaredAboveOrder.Count == 0 ? "" : " Declared above: " + Candidates(_declaredAboveOrder, 6) + ".");
        ErrorNear(
            "TDC240",
            $"plus=\"{plus}\" reads \"{column}\", which is not a sequence declared above this one",
            hint,
            line, at, Diagnostic.ClosestMatch(column, _declaredAboveOrder));
    }

    /// <summary>Everything a date offset needs said, and nothing that contradicts it.</summary>
    /// <remarks>
    /// <c>of=</c> is what turns a date generator from a DRAW into an OFFSET, and the two are
    /// configured by different attributes entirely. That makes the mistakes here silent ones by
    /// nature: a <c>from=</c> written beside an <c>of=</c> looks like it bounds the result and does
    /// nothing at all, because the result is wherever the source plus the offset lands.
    /// <para>
    /// The declaration-order complaint is TDC240, shared with <c>running</c> and <c>stat</c> — the
    /// same rule with the same fix.
    /// </para>
    /// </remarks>
    private void CheckDateOffset(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        string of = (attrs.GetValueOrDefault("of") ?? "").Trimmed();
        string plus = (attrs.GetValueOrDefault("plus") ?? "").Trimmed();
        if (plus.Length == 0)
        {
            Error(
                "TDC264", $"<gen type=\"date\" of=\"{of}\"> does not say how far from it",
                $"Add plus=\"…\" — {DateStep.OffsetSyntax}. A range is drawn per row, so "
                + "plus=\"3..10d\" is the length of the stay; a single value is the same distance "
                + "on every row.",
                Line(gen), Column(gen));
        }
        else
        {
            DateStep.OffsetResult parsed = DateStep.ParseOffset(plus);
            DateStep.ColumnOffset? byColumn = parsed.Ok ? null : DateStep.ParseColumnOffset(plus);
            if (byColumn is not null)
            {
                CheckDistanceColumn(gen, byColumn.Column, plus);
            }
            else if (!parsed.Ok)
            {
                (int line, int column) = At(gen, "plus");
                bool order = parsed.Why == DateStep.OffsetReason.Order;
                Error(
                    "TDC264",
                    order
                        ? $"plus=\"{plus}\" counts down, not up — the low bound is above the high one"
                        : $"plus=\"{plus}\" is not an offset",
                    order
                        ? "Write the smaller number first. To measure BACKWARDS, make both "
                          + "negative: plus=\"-10..-3d\"."
                        : $"One of: {DateStep.OffsetSyntax}. A bare number, or a bare column name, "
                          + "means days.",
                    line, column);
            }
        }

        // Attributes that place a date generator's OWN draw, and so say nothing once `of=` has
        // placed it relative to another column. Listed by name because ignoring them is exactly
        // the failure this exists to prevent.
        foreach (string name in new[]
                 {
                     "value", "from", "to", "range", "oldest", "youngest", "precision", "order", "step",
                     "weekdays",
                 })
        {
            if (!attrs.ContainsKey(name))
            {
                continue;
            }

            (int line, int column) = At(gen, name);
            Error(
                "TDC264",
                $"{name}= is not read when the date is measured from of=\"{of}\"",
                $"An offset lands wherever {of} plus the offset lands — {name}= would have to "
                + "contradict that to mean anything. Drop it, or drop of= and bound the draw "
                + "itself.",
                line, column);
        }

        // A repeat= source is a LIST in one cell, and an offset measures from a DATE. The run said
        // so in the worst possible words — it quoted the joined text and blamed the format, sending
        // the reader to look for a format= mistake that was never there. The cause is the
        // repetition, so name it.
        if (of.Length != 0 && _listsInReach.Contains(of))
        {
            (int line, int column) = At(gen, "of");
            Error(
                "TDC240",
                $"of=\"{of}\" repeats, so each cell holds a LIST of dates rather than one date",
                "An offset measures from a single date. Drop repeat= on that column, or measure "
                + "from one that does not repeat.",
                line, column);
        }

        // So is a field of a pool the row builds, with one member as with ten. The run read the
        // first member's TEXT when there was one, and a date printed without its time was measured
        // from midnight.
        if (IsRowPoolField(of))
        {
            (int line, int column) = At(gen, "of");
            Error(
                "TDC240",
                $"of=\"{of}\" is a field of a pool the row builds, so each cell holds a LIST of "
                + "dates rather than one date",
                "Measure it inside the pool, where a member reads one date: "
                + $"<gen type=\"date\" of=\"{of[(of.IndexOf('.') + 1)..]}\" plus=\"…\"/>.",
                line, column);
        }

        if (of.Length != 0 && !_declaredAboveOrder.Contains(of, StringComparer.Ordinal))
        {
            (int line, int column) = At(gen, "of");
            ErrorNear(
                "TDC240", $"of=\"{of}\" is not a sequence declared above this one",
                _declaredAboveOrder.Count == 0
                    ? "A date is measured from a column that already exists, so the column it "
                      + "reads has to come first."
                    : "Declared above: " + Candidates(_declaredAboveOrder, 6) + ".",
                line, column, Diagnostic.ClosestMatch(of, _declaredAboveOrder));
        }

        // An offset prints through format= exactly as a drawn date does, and went unchecked:
        // format="YYY" printed 25Y on every row of a file `check` passed.
        CheckDateFormat(gen, attrs);
    }

    /// <summary><c>accumulate=</c> needs a list, and its op is one of a short closed set.</summary>
    private void CheckAccumulate(
        TDCParser.SelfClosingElementContext gen,
        IReadOnlyDictionary<string, string> attrs,
        bool repeats)
    {
        if (!attrs.ContainsKey("accumulate"))
        {
            return;
        }

        (int line, int column) = At(gen, "accumulate");
        try
        {
            Accumulate.Parse(attrs);
        }
        catch (AccumulateException e)
        {
            Error(
                "TDC238", e.Message,
                "accumulate= keeps a running total across a repeat list. One of: "
                + string.Join(", ", Accumulate.Ops) + ".",
                line, column);
        }

        // `type="running"` accumulates down a COLUMN, so it carries the same word with no
        // list in sight. Only the list flavour needs `repeat`.
        if (!repeats && attrs.GetValueOrDefault("type") != "running")
        {
            Error(
                "TDC237", "\"accumulate\" has no effect without \"repeat\"",
                "accumulate= turns the values of a repeat list into a running total, so there "
                + "has to be a list. Add repeat=\"N\", or drop accumulate=.",
                line, column);
        }
    }

    /// <summary>
    /// <c>repeat=</c> and the attributes that shape the list it makes, as the reference checks
    /// them: <c>accumulate=</c> and <c>distinct=</c> first, then the words that need a list when
    /// there is none, then the count itself, then whether the type can make a list at all.
    /// </summary>
    /// <remarks>
    /// "Has a repeat" means the attribute is WRITTEN, as in the reference: a malformed count is
    /// TDC195, and the attributes beside it are not also told they have no list.
    /// </remarks>
    private void CheckRepeat(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs,
        string? type)
    {
        bool written = attrs.ContainsKey("repeat");
        CheckAccumulate(gen, attrs, written);
        CheckDistinct(gen, attrs, written, type);

        if (!written)
        {
            // A separator or a length table with nothing to shape is a request that silently
            // does nothing.
            foreach ((string name, string message, string hint) in new[]
            {
                ("separator", "\"separator\" has no effect without \"repeat\"",
                    "separator joins the values a repeating gen produces. Add repeat=\"N\" or "
                    + "repeat=\"A..B\"."),
                ("lengths", "\"lengths\" has no effect without \"repeat\"",
                    "lengths gives the share of rows that get each possible length, so it needs a "
                    + "range to shape: repeat=\"0..5\" lengths=\"40,25,15,10,7,3\"."),
            })
            {
                if (attrs.ContainsKey(name))
                {
                    (int line, int column) = At(gen, name);
                    Error("TDC198", message, hint, line, column);
                }
            }

            return;
        }

        try
        {
            Checks.HasRepeat(attrs);
        }
        catch (ArgumentException e)
        {
            (int line, int column) = At(gen, "repeat");
            Error(
                "TDC195", e.Message,
                "Use repeat=\"3\" for a fixed count or repeat=\"1..5\" for a range (0 to 64).",
                line, column);
            return;
        }

        string? reason = Checks.RepeatUnsupportedReason(type);
        if (reason is not null)
        {
            (int line, int column) = At(gen, "repeat");
            Error(
                "TDC204", $"\"repeat\" is not supported on <gen type=\"{type}\"> — {reason}",
                "Only increment, decrement, timeseries and pattern refuse it, and all four for the same reason: their value is decided by the row index, which a list of unknown length leaves undecided. Every other generator repeats, text included.",
                line, column);
        }
    }

    /// <summary><c>distinct="true"</c> — the row's values are drawn without replacement.</summary>
    /// <remarks>
    /// Four refusals, and each one is a proof rather than a guess. They exist because the
    /// alternative in every case is a config that says something and silently gets something
    /// else.
    /// </remarks>
    private void CheckDistinct(
        TDCParser.SelfClosingElementContext gen,
        IReadOnlyDictionary<string, string> attrs,
        bool repeats,
        string? type)
    {
        if (!attrs.TryGetValue("distinct", out string? raw))
        {
            return;
        }

        if (!CheckBooleanAttr(gen.attr(), "distinct", word => word.Trimmed() is "true" or "false")
            || raw.Trimmed() == "false")
        {
            return;
        }

        // One value cannot repeat itself, so the attribute would be read and then do nothing —
        // the accepted-and-ignored failure this project keeps closing.
        if (!repeats)
        {
            (int line, int column) = At(gen, "distinct");
            Error(
                "TDC290", "\"distinct\" has no effect without \"repeat\"",
                "distinct= stops one cell holding the same value twice, so there has to be a "
                + "list. Add repeat=\"N\" or repeat=\"A..B\", or drop distinct=.",
                line, column);
            return;
        }

        // `percent` is an EXACT quota over the whole run; `distinct` is a guarantee inside one
        // row. Holding both would cost either streaming or the randomness of the sample, so the
        // pair is refused.
        if (attrs.ContainsKey("percent"))
        {
            (int line, int column) = At(gen, "percent");
            Error(
                "TDC291", "\"percent\" and \"distinct\" cannot both be on one <gen>",
                "percent= promises exact proportions across the whole run; distinct= trades that "
                + "promise away for a guarantee inside each row, so the two cannot both hold. "
                + "Drop one — or put the proportions on a <mix> or <switch> outside, with "
                + "repeat= on the <gen> inside.",
                line, column);
        }

        // The pool is only knowable up front for the types that carry it in the config. Where it
        // is not — a pack file, a regex — the same refusal fires at run time.
        int? pool = Checks.DistinctPoolSize(type, attrs);
        if (pool is null)
        {
            return;
        }

        int longest;
        try
        {
            if (Repeat.Parse(attrs) is not { } spec)
            {
                return; // repeat="" makes no list to be short of values.
            }

            longest = spec.Max;
        }
        catch (ArgumentException)
        {
            return; // A malformed repeat= is already reported as TDC195.
        }

        if (longest > pool.Value)
        {
            (int line, int column) = At(gen, "repeat");
            Error(
                "TDC292",
                $"\"repeat\" asks for up to {longest} different values, but the list holds only "
                + $"{pool.Value}",
                $"With distinct=\"true\" a value cannot be used twice in one cell, so {longest} "
                + "of them cannot be found. Lower repeat=, or widen value=.",
                line, column);
        }
    }

    /// <summary>
    /// Attributes the closed-tag pass must stay quiet about, because a check of their own
    /// already refuses them with a code that says more. Listed here rather than added to the
    /// tag's attribute set: they are NOT attributes of the tag, they are attributes with a
    /// better complaint.
    /// </summary>
    private static readonly HashSet<string> HasItsOwnRefusal =
        new(StringComparer.Ordinal) { "mix:repeat", "mix:separator" };

    /// <summary>
    /// Every attribute in the document the engine will not read, found in one pass before the
    /// other checks.
    /// </summary>
    /// <remarks>
    /// A single pass rather than a call at each site the walk already visits: the walk has a dozen
    /// entry points, and a tag reached by a path nobody thought to hook keeps its silence. It also
    /// puts these where the reference reports them — first, in document order. <c>&lt;group&gt;</c>
    /// is two tags: lines repeated together in the output, and digits grouped inside a
    /// <c>&lt;compute&gt;</c>, whose <c>size=</c>/<c>sep=</c> the compute check reads. Only the
    /// first is judged here.
    /// </remarks>
    private void CheckAllUnknownAttrs(
        IEnumerable<TDCParser.ElementContext> elements, bool insideCompute)
    {
        foreach (TDCParser.ElementContext element in elements)
        {
            if (element.dataElement() is { } data)
            {
                TDCParser.AttrContext[] attrs = data switch
                {
                    TDCParser.DataWithBodyContext body => body.attr(),
                    TDCParser.DataSelfClosedContext self => self.attr(),
                    _ => Array.Empty<TDCParser.AttrContext>(),
                };
                CheckClosedTagAttrs("data", attrs, data.Start.Line, data.Start.Column);
                continue;
            }

            if (element.mapElement() is { } map)
            {
                TDCParser.AttrContext[] attrs = map switch
                {
                    TDCParser.MapWithBodyContext body => body.attr(),
                    TDCParser.MapSelfClosedContext self => self.attr(),
                    _ => Array.Empty<TDCParser.AttrContext>(),
                };
                CheckClosedTagAttrs("map", attrs, map.Start.Line, map.Start.Column);
                continue;
            }

            if (element.openCloseElement() is { } open)
            {
                string tag = open.name.Text;
                bool compute = insideCompute || tag == "compute";
                if (tag == "gen")
                {
                    TDCParser.SelfClosingElementContext gen = AsSelfClosing(open);
                    IReadOnlyDictionary<string, string> attrs = Attributes(gen.attr());
                    CheckGenAttributes(gen, attrs, attrs.GetValueOrDefault("type"));
                }
                else if (!(compute && tag == "group"))
                {
                    CheckClosedTagAttrs(tag, open.attr(), Line(open), Column(open));
                }

                CheckAllUnknownAttrs(open.content().element(), compute);
                continue;
            }

            if (element.selfClosingElement() is { } closed)
            {
                string tag = closed.name.Text;
                bool compute = insideCompute || tag == "compute";
                if (tag == "gen")
                {
                    IReadOnlyDictionary<string, string> attrs = Attributes(closed.attr());
                    CheckGenAttributes(closed, attrs, attrs.GetValueOrDefault("type"));
                }
                else if (!(compute && tag == "group"))
                {
                    CheckClosedTagAttrs(tag, closed.attr(), Line(closed), Column(closed));
                }
            }
        }
    }

    /// <summary>
    /// A paired <c>&lt;gen …&gt;&lt;/gen&gt;</c> seen as the self-closing <c>&lt;gen …/&gt;</c> it
    /// generates exactly like.
    /// </summary>
    /// <remarks>
    /// Every per-generator check is written against the self-closing form, and the paired one
    /// skipped them all: <c>value="abc"</c> on a number passed <c>check</c> when written with a
    /// closing tag. The view shares the original's tokens and attributes, so every position it
    /// reports is the original's. Its body is not part of it — that is checked on its own.
    /// </remarks>
    private static TDCParser.SelfClosingElementContext AsSelfClosing(
        TDCParser.OpenCloseElementContext open)
    {
        var self = new TDCParser.SelfClosingElementContext(open, open.invokingState)
        {
            name = open.name,
            Start = open.Start,
            Stop = open.Stop,
        };
        foreach (TDCParser.AttrContext attr in open.attr())
        {
            self.AddChild(attr);
        }

        return self;
    }

    /// <summary>Every attribute on a closed tag, checked against what that tag actually reads.</summary>
    private void CheckClosedTagAttrs(
        string tag, TDCParser.AttrContext[] attrs, int line, int column)
    {
        if (!ClosedTagAttributes.TryGetValue(tag, out string[]? known))
        {
            return;
        }

        foreach (KeyValuePair<string, string> attr in Attributes(attrs))
        {
            if (!known.Contains(attr.Key))
            {
                (int l, int c) = At(attrs, attr.Key, line, column);

                // An attribute with a check of its OWN is not also an unknown one. repeat= on a
                // <mix> has TDC196, which says the useful thing -- a mix picks one BRANCH, so
                // there is no list for repeat= to make -- and this pass reported TDC015 ahead of
                // it. Both were emitted; only the first is read, and the first says "typo",
                // sending someone to look for the correct spelling of an attribute a <mix> is
                // never going to have.
                if (HasItsOwnRefusal.Contains(tag + ":" + attr.Key))
                {
                    continue;
                }

                // An attribute written on the wrong TAG has a sentence of its own too, not only one written on a <gen>: `percent=` on a <switch> is not a misspelling, and "Attributes of <switch>: comment, name, on" leaves the reader to work out that shares belong to a <mix>.
                // A sentence of its own also means no near name: offering a spelling beside an
                // explanation of where the attribute belongs is two answers to one question.
                string? why = MisplacedOn(tag, attr.Key);
                ErrorNear(
                    "TDC015", $"<{tag}> has no \"{attr.Key}\" attribute",
                    why ?? $"Attributes of <{tag}>: {Candidates(known)}.",
                    l, c,
                    why is null ? Diagnostic.ClosestMatch(attr.Key, known) : "");
            }
        }
    }

    /// <summary>
    /// <c>if=</c> on a <c>&lt;gen&gt;</c> inside a <c>&lt;case&gt;</c> — accepted by the grammar,
    /// read by nothing.
    /// </summary>
    /// <remarks>
    /// A case body is several parts JOINED into one value, so a condition on one part has no
    /// answer to give: if it were false, the part would have to become something, and there is
    /// no honest candidate. Nor can the branch carry it: a <c>&lt;mix&gt;</c> picks its case by
    /// share and a <c>&lt;switch&gt;</c> by key (TDC128). It used to be accepted and ignored, so
    /// the value appeared on EVERY row.
    /// </remarks>
    private void CheckCaseGenIf(string? condition, (int Line, int Column) at)
    {
        if (condition is null)
        {
            return;
        }

        Error(
            "TDC269",
            "if= is not read on a <gen> inside a <case>: a case body is several parts joined, "
            + "so a condition on one part has no value to fall back to",
            "Move the <gen> into a <sequence> of its own, above this one, where a false "
            + "condition falls through to the next <gen>, and name it in the case: "
            + "<data>${{Name}}</data>.",
            at.Line, at.Column);
    }

    /// <summary>
    /// A <c>&lt;gen&gt;</c> written inside a <c>&lt;case&gt;</c>.
    /// </summary>
    /// <remarks>
    /// <c>anomaly_flag="NAME"</c> mints a ground-truth column beside a sequence's value. A case
    /// body is a CONCATENATION of parts, so a flag written on one part describes that part rather
    /// than the row, and there is no honest column to mint. <c>&lt;mix flag="NAME"&gt;</c> asks
    /// the same question where it has an answer. Until this check the attribute was accepted here
    /// and did nothing, and the only sign was <c>${{NAME}}</c> reaching the data as literal
    /// characters.
    /// </remarks>
    private void CheckCaseGenFlag(string? flag, (int Line, int Column) at)
    {
        if (flag is null)
        {
            return;
        }

        // Declared by CheckAnomalyFlag, which is what calls this.
        Error(
            "TDC246", $"anomaly_flag=\"{flag.Trimmed()}\" is not read on a <gen> inside a <case>",
            "A case body is several parts joined, so a flag on one part does not describe the "
            + "row. Put flag=\"NAME\" on the <mix> instead, or move the <gen> into a <sequence> "
            + "of its own.",
            at.Line, at.Column);
    }

    /// <summary>
    /// A <c>&lt;data&gt;</c> inside a <c>&lt;case&gt;</c> is a piece of the branch's text and reads
    /// no attribute.
    /// </summary>
    /// <remarks>
    /// <c>if=</c> there printed the text on every row, whatever the condition said, and
    /// <c>name=</c> and <c>type=</c> made no column.
    /// </remarks>
    private void CheckCaseDataAttrs(TDCParser.AttrContext[] attrs)
    {
        foreach (string attrName in attrs.Select(attr => attr.attrName.Text))
        {
            if (attrName is not ("if" or "name" or "type"))
            {
                continue;
            }

            (int line, int column) = At(attrs, attrName, 0, 0);
            Error(
                "TDC015",
                $"<data> inside <case> does not read \"{attrName}\" — it is ignored",
                "Inside a <case> a <data> is a piece of the branch's text, printed on every row "
                + "the branch is taken. For a piece that depends on the row, give it a <sequence> "
                + "of its own and name it here: <data>${{Name}}</data>.",
                line, column);
        }
    }

    /// <summary>
    /// What may sit inside a <c>&lt;case&gt;</c>: literal text, one generator, or a nested mix.
    /// </summary>
    /// <remarks>
    /// A nested mix is checked as a nested one — it contributes a value to the column around it and
    /// has nowhere of its own to put a flag.
    /// </remarks>
    private void CheckCaseBody(TDCParser.OpenCloseElementContext caseEl)
    {
        foreach (TDCParser.ElementContext child in caseEl.content().element())
        {
            if (child.mapElement() is { } map)
            {
                // A lookup table is a <switch>'s, and inside a <case> it was skipped in silence.
                Error(
                    "TDC013", "<map> is not allowed directly inside <case>",
                    $"{PlacementHints["map"]} Allowed inside <case>: data, gen, mix, switch.",
                    map.Start.Line, map.Start.Column);
                continue;
            }

            if (child.dataElement() is not null)
            {
                // A `${{Name}}` here reads the row the case is on.
                if (child.dataElement() is TDCParser.DataWithBodyContext data)
                {
                    string text = PairedData.Restore(data.dataContent().GetText());
                    CheckInterpolationFilters(text, data.Start.Line, data.Start.Column);
                    CheckCaseDataAttrs(data.attr());
                    _pendingCaseData.Add((
                        _diagnostics.Count, text, data.Start.Line, data.Start.Column, NamesHere()));
                }
                else if (child.dataElement() is TDCParser.DataSelfClosedContext empty)
                {
                    CheckCaseDataAttrs(empty.attr());
                }

                continue;
            }

            // A <gen> here is judged as it is met, like any other — its anomaly_flag= (TDC246)
            // and if= (TDC269) among its own attributes, in the reference's order.
            TDCParser.SelfClosingElementContext self = child.selfClosingElement();
            if (self is not null && self.name.Text == "gen")
            {
                CheckGen(self, "case");
                continue;
            }

            TDCParser.OpenCloseElementContext open = child.openCloseElement();
            if (open is null)
            {
                // A self-closing tag other than <gen> is as unknown here as a paired one: the
                // same invention used to pass or fail depending on how it was punctuated.
                if (self is not null)
                {
                    UnknownCaseChild(self.name.Text, Line(self), Column(self));
                }

                continue;
            }

            if (open.name.Text == "mix")
            {
                CheckMix(open, false);
                continue;
            }

            if (open.name.Text == "switch")
            {
                // A `<switch>` inside a `<case>` looks its subject up over the rows of that
                // branch. Held to every rule the env-level form is, except that it has no name.
                CheckSwitch(open, false);
                continue;
            }

            if (open.name.Text == "gen")
            {
                CheckGen(CheckPairedGenBody(open), "case");
                continue;
            }

            UnknownCaseChild(open.name.Text, Line(open), Column(open));
        }
    }

    /// <summary>TDC125: a child of <c>&lt;case&gt;</c> that is not one of the four it takes.</summary>
    private void UnknownCaseChild(string name, int line, int column)
    {
        string[] allowed = { "data", "gen", "mix", "switch" };
        ErrorNear(
            "TDC125", $"unknown child of <case>: \"<{name}>\"",
            "Allowed inside <case>: data, gen, mix, switch.", line, column, NearTag(name, allowed));
    }

    /// <summary>
    /// The allowed tag one typo from <paramref name="name"/>, as the reference words it, or ""
    /// when none is near enough.
    /// </summary>
    private static string NearTag(string name, IEnumerable<string> allowed)
    {
        string near = Diagnostic.ClosestMatch(name, allowed);
        return near.Length == 0 ? "" : "<" + near + ">";
    }

    /// <summary>
    /// A percent mask, checked against how many things it is dividing.
    /// </summary>
    /// <remarks>
    /// Three different mistakes get three different codes, because they call for three different
    /// fixes: the wrong number of entries, an entry that is not a share, and shares that do not add
    /// up.
    /// </remarks>
    /// <param name="codes">
    /// The codes for length, number and sum, in that order — <c>&lt;gen&gt;</c>,
    /// <c>&lt;mix&gt;</c> and <c>&lt;switch&gt;</c> each have their own trio.
    /// </param>
    private void CheckPercentMask(
        string? mask, int valueCount, string[] codes, int line, int column, string? hintFor = null)
    {
        if (mask is null)
        {
            return;
        }

        try
        {
            PercentMask.Expand(mask, valueCount);
        }
        catch (MaskException e)
        {
            string code = e.Kind switch
            {
                MaskKind.Length => codes[0],
                MaskKind.Number => codes[1],
                _ => codes[2],
            };
            // The sentence follows the CODE, not the kind of mask error: a `<mix>` percent mask is checked against its <case> children and a number's against its value list, so "filled positions split the remaining percent" answers the second question only.
            string hint = hintFor ?? code switch
            {
                "TDC121" => "The mix percent mask must have no more entries than there are <case> children.",
                "TDC051" => "Percent masks may be shorter than value only when missing positions "
                    + "can be inferred. They may never be longer than value.",
                _ => "Filled positions must be non-negative numbers. Empty positions split the "
                    + "remaining percent equally.",
            };
            Error(code, e.Message, hint, line, column);
        }
        catch (ArgumentException e)
        {
            Error(codes[2], e.Message, "", line, column);
        }
    }

    /// <summary><c>case=</c> and <c>order=</c> take one of a short list, and nothing else.</summary>
    private void CheckCaseAndOrder(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs)
    {
        if (attrs.TryGetValue("case", out string? transform)
            && !Transforms.IsCaseTransform(transform))
        {
            (int line, int column) = At(gen, "case");
            Error(
                "TDC190", $"unknown case \"{transform}\"",
                "Supported: " + string.Join(", ", Transforms.CaseTransforms) + ".", line, column);
        }

        if (attrs.TryGetValue("order", out string? order)
            && order is not ("random" or "sequential"))
        {
            (int line, int column) = At(gen, "order");
            Error(
                "TDC191", $"unknown order \"{order}\"",
                "Supported: random (default), sequential.", line, column);
        }

        if (order == "sequential")
        {
            CheckBooleanAttr(gen.attr(), "cycle", raw => raw is "true" or "false");
        }
    }

    /// <summary>
    /// A <c>&lt;map&gt;</c> body: one <c>KEY:VALUE</c> per row.
    /// </summary>
    /// <remarks>
    /// Entries are separated by commas, and a row with no colon is not a mapping — it would
    /// otherwise become a key with no value, silently absent from the table the switch reads. A
    /// warning rather than an error: the rest of the table still works, and the run is worth
    /// finishing.
    /// </remarks>
    /// <returns>How many entries the table holds — rows with their colon.</returns>
    private int CheckMapRows(
        TDCParser.MapElementContext element, IReadOnlyList<string>? subjectValues)
    {
        if (element is not TDCParser.MapWithBodyContext body)
        {
            return 0;
        }

        int line = body.Start.Line;
        int column = body.Start.Column;
        int entries = 0;
        foreach (string row in body.mapContent().GetText().Split(','))
        {
            string trimmed = row.Trimmed();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (!trimmed.Contains(':'))
            {
                Warn(
                    "TDC136", $"malformed <map> row \"{trimmed}\" — expected KEY:VALUE",
                    "Each entry is KEY:VALUE, entries separated by commas, multi-key via \"|\" "
                    + "(US|CA:USD).",
                    line, column);
                continue;
            }

            entries++;

            // A key the subject never produces — the <map> half of the question <case is="…">
            // answers. Entries split on commas and keys within one on `|`, so `a:1, zzz:2` is
            // two entries and `zzz` the unreachable one.
            if (subjectValues is not { Count: > 0 })
            {
                continue;
            }

            foreach (string key in trimmed[..trimmed.IndexOf(':')].Split('|').Select(k => k.Trimmed()))
            {
                if (key.Length == 0 || subjectValues.Contains(key, StringComparer.Ordinal))
                {
                    continue;
                }

                Warn(
                    "TDC216",
                    $"<map> key \"{key}\" is not a value the subject produces — this entry is never "
                    + "used",
                    $"The subject produces: {Produced(subjectValues)}.",
                    line, column);
            }
        }

        return entries;
    }

    /// <summary>
    /// A <c>&lt;case is="…"&gt;</c> key that the subject can never produce.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only where the subject's values are known from the config — unknown values mean no
    /// opinion, never a guess. A warning, for TDC216's reason: a config may narrow a list on
    /// purpose and keep the branches it will need when the list opens back up.
    /// </para>
    /// <para>
    /// <c>is="7,8"</c> gets words of its own. It is not a typo: every other list in the language
    /// is comma-separated, and the <c>&lt;map&gt;</c> beside it splits its entries on commas too.
    /// The comma is not quietly accepted as a second separator — a case value may contain one —
    /// so it is reported, and when splitting on it WOULD have matched, the message says so.
    /// </para>
    /// </remarks>
    private void CheckCaseKeysReachable(
        TDCParser.OpenCloseElementContext caseEl, string keys,
        IReadOnlyList<string>? subjectValues)
    {
        if (subjectValues is not { Count: > 0 })
        {
            return;
        }

        (int line, int column) = At(caseEl, "is");
        foreach (string key in keys.Split('|').Select(k => k.Trimmed()))
        {
            if (key.Length == 0 || subjectValues.Contains(key, StringComparer.Ordinal))
            {
                continue;
            }

            string[] commaParts = key.Split(',').Select(k => k.Trimmed()).Where(k => k.Length > 0)
                .ToArray();
            bool commaWouldMatch = commaParts.Length > 1
                && commaParts.All(k => subjectValues.Contains(k, StringComparer.Ordinal));
            _diagnostics.Add(
                Diagnostic.Warning(
                    "TDC216",
                    commaWouldMatch
                        ? $"is=\"{key}\" separates its keys with a comma, and <case> separates "
                          + "them with \"|\" — this branch matches no row"
                        : $"is=\"{key}\" is not a value the subject produces — this branch matches "
                          + "no row",
                    $"The subject produces: {Produced(subjectValues)}.",
                    line, column) with
                {
                    Suggestion = commaWouldMatch
                        ? $"did you mean is=\"{string.Join("|", commaParts)}\"?"
                        : "",
                });
        }
    }

    /// <summary>A subject's values as a note lists them: each once, in order.</summary>
    private static string Produced(IEnumerable<string> values) =>
        string.Join(", ", values.Distinct(StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal));

    /// <summary>TDC209's note wherever a condition meets a typed column: on the data or on its line.</summary>
    private const string ConditionalColumnHint =
        "A column has one cell per card, collected whether or not the line was rendered \u2014 the "
        + "condition would be dropped and the typed file would disagree with the text one. Put the "
        + "condition on the sequence instead (<gen if=\"\u2026\">) and declare the column nullable: an "
        + "empty cell in a nullable column is a NULL.";

    /// <summary>
    /// What one <c>&lt;data&gt;</c> can get wrong on its own: the filters in its <c>${{…}}</c>, its
    /// <c>type=</c>, and its <c>if=</c>.
    /// </summary>
    /// <remarks>
    /// The same three checks wherever the tag stands — in a <c>&lt;line&gt;</c>, or in a
    /// <c>&lt;case&gt;</c> where only the names it reads have to wait for the whole walk. A case's
    /// <c>&lt;data type="int65"&gt;</c> or <c>if="X =="</c> used to pass unread. Where the condition is
    /// answered later differs by place, so the caller says.
    /// </remarks>
    private void CheckDataPiece(
        TDCParser.DataWithBodyContext body, string text, int line, int column,
        Action<string, int, int> deferCondition)
    {
        CheckInterpolationFilters(text, body.Start.Line, body.Start.Column);
        CheckDataType(body, line, column);

        IReadOnlyDictionary<string, string> attrs = Attributes(body.attr());
        if (!attrs.TryGetValue("if", out string? condition))
        {
            return;
        }

        (int l, int c) = At(body.attr(), "if", line, column);

        // A named <data> declares a typed output COLUMN, and a column has one cell per card — the
        // columnar writer collects it whether or not the line was rendered, so the condition was
        // dropped and the typed file disagreed with the text one.
        string conditionalColumn = (attrs.GetValueOrDefault("name") ?? string.Empty).Trimmed();
        if (conditionalColumn.Length > 0)
        {
            Error(
                "TDC209",
                $"<data name=\"{conditionalColumn}\"> declares a typed column, so its "
                    + "if= cannot be honoured",
                ConditionalColumnHint, l, c);
        }

        CheckIfExpression(condition, l, c);
        deferCondition(condition, l, c);
    }

    /// <summary>
    /// <c>type=</c> on a <c>&lt;data&gt;</c>: parsable, and on a piece that is actually a column.
    /// </summary>
    /// <remarks>
    /// A type on an unnamed <c>&lt;data&gt;</c> is a request that does nothing — only a named one
    /// becomes a column, so the declaration would be quietly dropped.
    /// </remarks>
    private void CheckDataType(TDCParser.DataWithBodyContext body, int line, int column)
    {
        IReadOnlyDictionary<string, string> attrs = Attributes(body.attr());
        if (!attrs.TryGetValue("type", out string? rawType))
        {
            return;
        }

        (int l, int c) = At(body.attr(), "type", line, column);

        // A type that does not parse is the first thing wrong with it, named or not: the missing
        // name is reported only for a type that would otherwise have been a column.
        try
        {
            ColumnType.ParseOutput(rawType);
        }
        catch (ArgumentException e)
        {
            Error(
                "TDC194", e.Message,
                "Supported: bool, int32, int64, double, string, date, timestamp, decimal(p,s), uuid, json — plus |null, and []T for a list (e.g. []int64, []string|null).",
                l, c);
            return;
        }

        string? name = attrs.GetValueOrDefault("name");
        if (Whitespace.IsBlank(name))
        {
            Error(
                "TDC194",
                $"type=\"{rawType}\" has no name — only a named <data> becomes a column",
                "Add name=\"…\" to export this as a typed column, or drop type=.", l, c);
        }
    }

    /// <summary>How many entries a comma-separated attribute holds.</summary>
    private static int SplitCount(string value) => value.Split(',').Length;

    private void CheckWeight(
        TDCParser.SelfClosingElementContext gen, IReadOnlyDictionary<string, string> attrs,
        string? type)
    {
        if (Whitespace.IsBlank(attrs.GetValueOrDefault("weight")))
        {
            return;
        }

        if (type != "file")
        {
            (int line, int column) = At(gen, "weight");
            Error(
                "TDC211",
                $"\"weight\" applies to <gen type=\"file\">, not type=\"{type ?? ""}\"",
                "For inline values the equivalent is percent=. weight= reads the shares from a CSV column.", line, column);
            return;
        }

        if (Whitespace.IsBlank(attrs.GetValueOrDefault("column")))
        {
            (int line, int column) = At(gen, "weight");
            Error(
                "TDC212", "\"weight\" needs \"column\" — the weights live in a second CSV column",
                "Name both: column=\"name\" weight=\"count\".", line, column);
            return;
        }

        if (!Whitespace.IsBlank(attrs.GetValueOrDefault("order")))
        {
            (int line, int column) = At(gen, "weight");
            Error(
                "TDC213",
                "\"weight\" cannot be combined with \"order\" — that walks rows by position, not "
                + "by share",
                "Drop one of them.", line, column);
        }
    }

    // ── block ────────────────────────────────────────────────────────────────────────────────

    /// <summary>The lines and groups of every fixture, checked as a block's are.</summary>
    /// <remarks>
    /// Nothing did that before, in any of the five. A <c>${{Missing}}</c> in a header was printed
    /// as written, a condition that does not parse passed <c>check</c>, and a name a condition
    /// misspelt read as a word. Run after <c>&lt;env&gt;</c>, so every sequence a fixture may name
    /// is declared.
    /// </remarks>
    private void CheckFixtures(TDCParser.OpenCloseElementContext env)
    {
        foreach (TDCParser.ElementContext child in env.content()?.element() ?? Array.Empty<TDCParser.ElementContext>())
        {
            if (child.openCloseElement() is { } fixture && FixtureTagNames.Contains(fixture.name.Text))
            {
                CheckItems(fixture, fixture.name.Text, OutputScope.InFixture);
            }
        }
    }

    private void CheckBlock(TDCParser.OpenCloseElementContext block) =>
        CheckItems(block, "block", OutputScope.Top);

    /// <summary>What the groups around a line publish: names, the lists they walk, whether any walks.</summary>
    /// <remarks>
    /// A <c>&lt;group each="Depts"&gt;</c> puts its element in scope for every line inside it,
    /// nested groups included, so <c>${{Depts.name}}</c> and
    /// <c>if="Doctors.dept.id == Depts.id"</c> are names there.
    /// </remarks>
    private sealed record OutputScope(
        HashSet<string> Names, IReadOnlyList<string> Walked, bool Each, bool Fixture = false)
    {
        internal static readonly OutputScope Top =
            new(new HashSet<string>(StringComparer.Ordinal), Array.Empty<string>(), false);

        /// <summary>
        /// Inside a fixture. Its structure is checked during the <c>&lt;env&gt;</c> walk; here only
        /// what the lines SAY is checked, once every sequence is declared.
        /// </summary>
        internal static readonly OutputScope InFixture =
            new(new HashSet<string>(StringComparer.Ordinal), Array.Empty<string>(), false, true);
    }

    /// <summary>The <c>&lt;line&gt;</c>s and <c>&lt;group&gt;</c>s of a block or a group; anything else is misplaced.</summary>
    private void CheckItems(TDCParser.OpenCloseElementContext container, string parent, OutputScope scope)
    {
        foreach (TDCParser.ElementContext child in container.content()?.element() ?? Array.Empty<TDCParser.ElementContext>())
        {
            TDCParser.OpenCloseElementContext open = child.openCloseElement();
            if (open is not null && open.name.Text == "line")
            {
                CheckLine(open, scope);
            }
            else if (open is not null && open.name.Text == "group")
            {
                CheckGroup(open, scope);
            }
            else if (!scope.Fixture)
            {
                // These two were missed when the other containers were closed: an invented tag in
                // either passed in silence while the same tag one level up did not. Said where it
                // stands, after the lines above it, as the reference walks them.
                CheckChild(child, parent, NothingAllowed, "TDC013", BlockChildren);
            }
        }
    }

    /// <summary><c>&lt;group each="…" if="…"&gt;</c> — several lines as one unit.</summary>
    /// <remarks>
    /// Its <c>each=</c> is checked as a line's is (TDC206, TDC207). Its <c>if=</c> reads the scope
    /// around it and the element it walks, but not its own positions, which count the elements that
    /// <c>if=</c> keeps. And no typed column may sit anywhere inside: a group repeats its lines or
    /// drops them as a whole, and a column has one cell per record either way (TDC209).
    /// </remarks>
    private void CheckGroup(TDCParser.OpenCloseElementContext group, OutputScope scope)
    {
        IReadOnlyDictionary<string, string> attrs = Attributes(group.attr());
        bool walks = attrs.TryGetValue("each", out string? each);
        string eachName = each?.Trimmed() ?? string.Empty;
        if (walks)
        {
            CheckEachAttr(group, eachName);
        }

        if (attrs.GetValueOrDefault("if") is { } condition)
        {
            (int l, int c) = At(group.attr(), "if", Line(group), Column(group));
            CheckIfExpression(condition, l, c);
            var published = new HashSet<string>(scope.Names, StringComparer.Ordinal);
            published.UnionWith(EachNames(eachName, forIf: true));
            this.DeferLineExpression(
                condition, l, c, scope.Each || walks, published, OwnPositions(eachName, scope));
        }

        if (FirstNamedData(group) is { } column)
        {
            Error(
                "TDC209",
                $"a named <data name=\"{column}\"> cannot sit inside a <group>",
                "A group prints its lines several times or drops them all, and a typed column has one "
                + "cell per record either way. Keep typed columns on lines outside the group.",
                Line(group), Column(group));
        }

        var names = new HashSet<string>(scope.Names, StringComparer.Ordinal);
        names.UnionWith(EachNames(eachName, forIf: false));
        var walked = new List<string>(scope.Walked);
        if (eachName.Length > 0)
        {
            walked.Add(eachName);
        }

        CheckItems(group, "group", new OutputScope(names, walked, scope.Each || walks, scope.Fixture));
    }

    /// <summary>The first <c>&lt;data name="…"&gt;</c> anywhere inside, or null.</summary>
    private static string? FirstNamedData(TDCParser.OpenCloseElementContext container)
    {
        foreach (TDCParser.ElementContext child in container.content()?.element() ?? Array.Empty<TDCParser.ElementContext>())
        {
            if (child.dataElement() is { } data)
            {
                TDCParser.AttrContext[] dataAttrs = data switch
                {
                    TDCParser.DataWithBodyContext body => body.attr(),
                    TDCParser.DataSelfClosedContext self => self.attr(),
                    _ => Array.Empty<TDCParser.AttrContext>(),
                };
                string name = (Attributes(dataAttrs).GetValueOrDefault("name") ?? string.Empty).Trimmed();
                if (name.Length > 0)
                {
                    return name;
                }

                continue;
            }

            if (child.openCloseElement() is { } inner && FirstNamedData(inner) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>The first <c>&lt;data name="…"&gt;</c> directly inside a line, or null.</summary>
    private static string? FirstDirectNamedData(TDCParser.OpenCloseElementContext line)
    {
        foreach (TDCParser.ElementContext child in line.content().element())
        {
            TDCParser.AttrContext[] dataAttrs = child.dataElement() switch
            {
                TDCParser.DataWithBodyContext body => body.attr(),
                TDCParser.DataSelfClosedContext self => self.attr(),
                _ => Array.Empty<TDCParser.AttrContext>(),
            };
            string name = (Attributes(dataAttrs).GetValueOrDefault("name") ?? string.Empty).Trimmed();
            if (name.Length > 0)
            {
                return name;
            }
        }

        return null;
    }

    /// <summary>What to do about a name that holds no list: the reason depends on what it is.</summary>
    private string NotAListHint(string name)
    {
        foreach ((string pool, RowPoolInfo info) in _rowPools)
        {
            if (info.Fields.Any(field => $"{pool}.{field}" == name))
            {
                return $"It is a field of a pool. A line walks the pool itself, each=\"{pool}\", and "
                    + "prints its fields.";
            }
        }

        string? list = _listsInRows.FirstOrDefault(
            field => field.StartsWith(name + ".", StringComparison.Ordinal));
        if (list is not null)
        {
            return $"The list is in one of its fields: each=\"{list}\".";
        }

        return _listsInText.Contains(name)
            ? "Its list stands beside other parts, and together they make one text. Leave the "
                + "<gen> with repeat= alone in its <sequence> or <case>."
            : "Add repeat= to its <gen>, e.g. <gen … repeat=\"1..5\"/>, or drop each=.";
    }

    /// <summary><c>each=</c> on a line or a group: it has to name a list or a pool.</summary>
    private void CheckEachAttr(TDCParser.OpenCloseElementContext element, string eachName)
    {
        (int l, int c) = At(element, "each");
        if (eachName.Length == 0)
        {
            Error(
                "TDC206", "each=\"\" names no sequence",
                "Point it at a repeating sequence, <line each=\"Orders\">, or at a pool, "
                + "<line each=\"Doctors\">.",
                l, c);
        }
        else if (!_declaredNames.Contains(eachName) && !_poolFields.ContainsKey(eachName))
        {
            // Nothing by that name: the line would print nothing at all, and an empty child
            // table is the quietest way a config can be wrong.
            Error(
                "TDC206", $"each=\"{eachName}\" — no sequence or pool with that name",
                "The name must match a repeating <sequence name=\"…\"> declared in <env>, or a "
                + "<pool name=\"…\">.",
                l, c);
        }
        else if (_declaredNames.Contains(eachName) && !_listsInRows.Contains(eachName))
        {
            // Walking a scalar would emit one line and look like it worked, which is the kind of
            // near-miss that survives review.
            Error(
                "TDC207", $"each=\"{eachName}\" — that sequence holds one value, not a list",
                NotAListHint(eachName), l, c);
        }
        else
        {
            // A typed column is collected once per record, and an each= line emits several — a
            // list's elements or a pool's records alike. The two cannot both be true, so the
            // column would silently take whichever came last.
            foreach (TDCParser.ElementContext child in element.content().element())
            {
                TDCParser.AttrContext[]? dataAttrs = child.dataElement() switch
                {
                    TDCParser.DataWithBodyContext body => body.attr(),
                    TDCParser.DataSelfClosedContext self => self.attr(),
                    _ => null,
                };
                if (dataAttrs is null)
                {
                    continue;
                }

                string? columnName = Attributes(dataAttrs).GetValueOrDefault("name");
                if (!Whitespace.IsBlank(columnName))
                {
                    Error(
                        "TDC209",
                        $"a named <data name=\"{columnName}\"> cannot sit inside an each= line",
                        "Typed columns are collected once per card. For columnar output keep the "
                        + "list as a list column (type=\"[]…\"); each= is for text and SQL.",
                        l, c);
                    break;
                }
            }
        }
    }

    /// <summary>
    /// A <c>&lt;line&gt;</c> holds text, and only text.
    /// </summary>
    /// <remarks>
    /// The block describes the shape of the output, not where values come from. A generator placed
    /// here would produce a value nothing else could reference, and a construct like a switch would
    /// be building a column in the middle of a layout.
    /// </remarks>
    private void CheckLine(TDCParser.OpenCloseElementContext line, OutputScope scope)
    {

        // `if=` sits on the <line> as well as on each <data> inside it, and an unparsable one has to
        // be caught in both places or a whole line silently never renders.
        IReadOnlyDictionary<string, string> lineAttrs = Attributes(line.attr());

        // `_item` and `_item_id` exist only while a line walks a list, and both the line's own
        // condition and every <data> inside it may name them.
        bool hasEach = lineAttrs.TryGetValue("each", out string? each);
        bool walksAList = hasEach || scope.Each;
        string eachName = each?.Trimmed() ?? string.Empty;

        // What a walked pool or list publishes: every <data> may read the positions, and the
        // line's own if= may not, because the positions count the lines that if= lets through.
        // The groups around the line add what THEY walk.
        var names = new HashSet<string>(scope.Names, StringComparer.Ordinal);
        names.UnionWith(EachNames(eachName, forIf: false));
        if (walksAList)
        {
            names.Add("_item");
            names.Add("_item_id");
        }

        var walked = new List<string>(scope.Walked);
        if (eachName.Length > 0)
        {
            walked.Add(eachName);
        }

        // What the line walks before when it prints, as in the reference.
        if (hasEach)
        {
            CheckEachAttr(line, eachName);
        }

        string? lineCondition = lineAttrs.GetValueOrDefault("if");
        if (lineCondition is not null)
        {
            (int l, int c) = At(line.attr(), "if", Line(line), Column(line));
            CheckIfExpression(lineCondition, l, c);
            var published = new HashSet<string>(scope.Names, StringComparer.Ordinal);
            published.UnionWith(EachNames(eachName, forIf: true));
            this.DeferLineExpression(
                lineCondition, l, c, walksAList, published, OwnPositions(eachName, scope));

            // The same rule as a <data if=>, one level up: a conditional <line> holding a typed
            // column. The column is collected once per card either way, so the condition is
            // dropped. Said once, for the first such column, before anything inside is judged.
            if (FirstDirectNamedData(line) is { } lineColumn)
            {
                Error(
                    "TDC209",
                    $"<line if=\"\u2026\"> holds the typed column <data name=\"{lineColumn}\">, "
                        + "so the condition cannot be honoured",
                    ConditionalColumnHint, l, c);
            }
        }

        foreach (TDCParser.ElementContext child in line.content().element())
        {
            if (scope.Fixture && child.dataElement() is null)
            {
                continue; // a fixture's structure is checked during the <env> walk
            }

            if (child.dataElement() is TDCParser.DataWithBodyContext body)
            {
                // The <data> element, not the <line> around it: several <data> pieces can share a
                // line, and pointing at the line would name the wrong one whenever they do.
                string text = PairedData.Restore(body.dataContent().GetText());

                // The tag itself first — its filters, its type, its condition — and then the names
                // it reads: the reference's order.
                this.CheckDataPiece(
                    body, text, Line(line), Column(line),
                    (condition, l, c) => this.DeferLineExpression(condition, l, c, walksAList, names));

                foreach ((string message, string hint) in JsonLists.Check(text, _listSeparators, walked))
                {
                    Warn("TDC312", message, hint, body.Start.Line, body.Start.Column);
                }

                _lineNames = names;
                try
                {
                    CheckInterpolationRefs(text, body.Start.Line, body.Start.Column);
                }
                finally
                {
                    _lineNames = new HashSet<string>(StringComparer.Ordinal);
                }

                this.CheckRowPoolListRefs(text, walked, body.Start.Line, body.Start.Column);
                continue;
            }

            if (child.dataElement() is not null)
            {
                continue;
            }

            // Every other child where it stands, after the line's own if=, as the reference walks
            // them — and by its tag, whichever way it is punctuated: a paired <gen></gen> is as much
            // a generator as <gen/>, and a <mix/> as much a mix as <mix></mix>.
            TDCParser.SelfClosingElementContext self = child.selfClosingElement();
            TDCParser.OpenCloseElementContext open = child.openCloseElement();
            string? tag = self?.name.Text ?? open?.name.Text;
            int at = self is not null ? Line(self) : open is not null ? Line(open) : 0;
            int atColumn = self is not null ? Column(self) : open is not null ? Column(open) : 0;
            if (tag == "gen")
            {
                // Generators are not allowed in the output block — it is for formatting only.
                Error(
                    "TDC131",
                    "a <gen> is not allowed inside <line> — the output block is for formatting only",
                    "Declare a named <sequence> in <env> and reference it here with ${{Name}}. "
                    + "See https://nickliapin.github.io/tdcv2/docs/core-concepts/sequences",
                    at, atColumn);
                continue;
            }

            if (tag is "mix" or "switch")
            {
                // A distribution or a lookup produces data: it belongs in <env>.
                Error(
                    "TDC132",
                    $"a <{tag}> is not allowed inside <line> — the output block is for "
                    + "formatting only",
                    "Declare it in <env> and reference it here with ${{Name}}. See https://nickliapin.github.io/tdcv2/docs/constructs/mix",
                    at, atColumn);
                continue;
            }

            // Anything else in a <line> — a <case>, a <map>, an invented tag — is misplaced.
            CheckChild(child, "line", NothingAllowed, "TDC013", LineChildren);
        }
    }

    /// <summary>The names an <c>each</c> line may read besides the run's own.</summary>
    /// <remarks>
    /// The walked name's positions (<c>Doctors._last</c>) and — walking a pool — every field of its
    /// records. The line's own <c>if=</c> gets the fields without the positions, which count the
    /// lines that <c>if=</c> lets through and so cannot be what decides them. <c>_item</c> and
    /// <c>_item_id</c> are not here: the <c>each</c> flag of a deferred condition admits them.
    /// </remarks>
    private HashSet<string> EachNames(string eachName, bool forIf)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (eachName.Length == 0)
        {
            return names;
        }

        if (!forIf)
        {
            names.UnionWith(PositionNames(eachName));
        }

        if (!_declaredNames.Contains(eachName) && _poolFields.TryGetValue(eachName, out List<string>? fields))
        {
            foreach (string field in fields)
            {
                names.Add(eachName + "." + field);
            }
        }

        return names;
    }

    /// <summary>
    /// Every <c>${{…}}</c> in a <c>&lt;data&gt;</c>: the name has to exist.
    /// </summary>
    /// <remarks>
    /// A name nobody declared is printed literally, so a typo reaches the output looking like data.
    /// The filters are <see cref="CheckInterpolationFilters"/>'s.
    /// </remarks>
    private void CheckInterpolationRefs(string text, int line, int column)
    {
        if (_customInject)
        {
            return;
        }

        foreach (Match m in Interpolation.Matches(text))
        {
            string[] parts = m.Groups[1].Value.Split('|');
            string name = parts[0].Trimmed();
            if (_poolReferences.Contains(name))
            {
                // A reference draws a whole MEMBER, so it has no single value to print. Without
                // this it reached the output as literal text: a name that exists, resolves to
                // nothing, and says nothing.
                // In declaration order: the order the pool's members are written in. Every
                // declaration counts, as the reference lists them — a member written twice is
                // listed twice, beside the TDC032 that refuses the second.
                List<string> fields = _declaredOrder
                    .Where(n => n.StartsWith(name + ".", StringComparison.Ordinal))
                    .Select(n => n.Substring(name.Length + 1))
                    .ToList();
                Error(
                    "TDC229",
                    $"\"{name}\" draws a whole member from a pool — it has no value of its own to print",
                    fields.Count == 0
                        ? $"Read one of its fields: ${{{{{name}.field}}}}."
                        : "Read a field: "
                            + string.Join(", ", fields.Select(f => $"${{{{{name}.{f}}}}}")) + ".",
                    line, column);
                continue;
            }

            if (name.Length > 0
                && !_declaredNames.Contains(name)
                && !_lineNames.Contains(name)
                && !Checks.IsRowBuiltin(name))
            {
                // A dot with a KNOWN root is a field mistake, and saying so beats repeating
                // the whole reference back: the reader already knows the sequence exists.
                // Collapsed into "is not a declared sequence", the message sent someone to <env>
                // to declare a `P` that is declared right there — and the field name is the
                // likelier typo of the two, because a sequence name is written once in <env>
                // while field names are invented as you go.
                int dot = name.IndexOf('.', StringComparison.Ordinal);
                string root = dot < 0 ? name : name[..dot];
                if (dot >= 0 && (_declaredNames.Contains(root) || Checks.IsRowBuiltin(root)))
                {
                    string prefix = root + ".";
                    List<string> fields = _declaredFields
                        .Where(_declaredNames.Contains)
                        .Concat(_lineNames)
                        .Where(n => n.StartsWith(prefix, StringComparison.Ordinal))
                        .Select(n => n[prefix.Length..])
                        .ToList();
                    string nearField = Diagnostic.ClosestMatch(name[(dot + 1)..], fields);
                    ErrorNear(
                        "TDC193",
                        fields.Count == 0
                            ? $"\"{name}\" — \"{root}\" has no fields, so this would be printed literally"
                            : $"\"{name}\" is not a field of \"{root}\" — it would be printed literally",
                        fields.Count == 0
                            ? $"Reference it as ${{{{{root}}}}}. Only a compound or composed <sequence> "
                              + "has fields to address after a dot — a <mix>, a <switch> and a "
                              + "built-in have none."
                            : $"Fields of \"{root}\": {string.Join(", ", fields)}.",
                        line, column, nearField.Length == 0 ? "" : root + "." + nearField);
                }
                else
                {
                    ErrorNear(
                        "TDC193",
                        $"\"{name}\" is not a declared sequence — it would be printed literally",
                        "Declare it in <env>, or set a different inject= pattern if you really "
                        + "want the text ${{…}} in the output.",
                        line, column, Diagnostic.ClosestMatch(root, NearCandidates(_lineNames)));
                }
            }
        }
    }

    /// <summary>
    /// Every filter in every <c>${{…}}</c> of a <c>&lt;data&gt;</c>: a known name, and an argument it
    /// can use.
    /// </summary>
    /// <remarks>
    /// Checked where the <c>&lt;data&gt;</c> is met, before its type and its condition, and the names
    /// it reads after them — the reference's order, which a reader meets as one pass over the tag.
    /// An unknown filter is simply ignored by the renderer, so the value comes out unformatted and
    /// correct enough to pass a glance.
    /// </remarks>
    private void CheckInterpolationFilters(string text, int line, int column)
    {
        if (_customInject)
        {
            return;
        }

        foreach (Match m in Interpolation.Matches(text))
        {
            foreach (string filter in Interpolate.FilterTexts(m.Groups[1].Value))
            {
                int colon = filter.IndexOf(':');
                string kind = (colon < 0 ? filter : filter[..colon]).Trimmed();
                string? arg = colon < 0 ? null : filter[(colon + 1)..];

                // A mask with no pattern has nothing to keep, and the engine answered that
                // literally: it returned the empty string and the column came out blank. Every
                // other bare filter is a whole transform on its own, so this one reads like them
                // and is not.
                if (kind == "mask" && Whitespace.IsBlank(arg))
                {
                    Error(
                        "TDC256",
                        "the \"mask\" filter needs a pattern — ${{X|mask}} empties the column",
                        "Write the pattern after a colon: ${{X|mask:xxx-xx}}. `x` keeps a "
                        + "character, `w` keeps a whole word, `*` hides one — see the masks guide.",
                        line, column);
                    continue;
                }

                // The same parse the mask= attribute gets. Written as a filter it reached the
                // renderer unchecked.
                if (kind == "mask")
                {
                    try
                    {
                        Format.Mask.Check(arg!);
                    }
                    catch (Exception e)
                    {
                        Error(
                            "TDC199", e.Message,
                            "Indices are 0-based; ranges use \"..\", e.g. mask:x[0..3] or "
                            + "mask:w[-1], w[0].",
                            line, column);
                    }

                    continue;
                }

                if (kind.Length > 0 && !Checks.IsKnownFilter(kind))
                {
                    Error(
                        "TDC192", $"unknown interpolation filter \"{kind}\"",
                        "Supported: " + string.Join(", ", Transforms.FilterNames) + ".",
                        line, column);
                    continue;
                }

                // The name is known. Now the part after the colon, which reached the renderer
                // unread until TDC273/TDC274/TDC275.
                CheckFilterArg(kind, arg, line, column);
            }
        }
    }

    /// <summary>Filters whose whole job is the transform; an argument reaches nothing.</summary>
    private static readonly string[] NoArgumentFilters =
        new[] { "trim", "sql", "upper", "lower", "capitalize", "title" };

    /// <summary><c>-3</c>, <c>0</c>, <c>12</c> — nothing else.</summary>
    private static long? WholeNumber(string text)
    {
        string t = text.Trimmed();
        string body = t.StartsWith("-", StringComparison.Ordinal) ? t.Substring(1) : t;
        if (body.Length == 0)
        {
            return null;
        }

        foreach (char ch in body)
        {
            if (ch < '0' || ch > '9')
            {
                return null;
            }
        }

        return long.TryParse(t, out long value) ? value : null;
    }

    /// <summary>The ARGUMENT of an interpolation filter — the part after the colon.</summary>
    /// <remarks>
    /// The filter NAME has been checked since TDC192, and a mask pattern since TDC199/TDC256.
    /// The argument of every other filter reached the renderer unread, and the renderer is
    /// lenient by design: <c>ApplyGroup</c> returns the value untouched when the size is not a
    /// usable number, <c>ApplyCompact</c> when the base is outside 2..36. That leniency is right
    /// at render time — one bad row must not abort a million-row run — but it means the config
    /// says one thing and the output does another, with nothing said anywhere.
    /// <para>
    /// Not refused, deliberately: <c>group</c> and <c>compact</c> with no argument (both have a
    /// documented default), <c>csv:;</c> (the delimiter is accepted and ignored on purpose), and
    /// a negative <c>slice</c> index. Only a from/to pair of the SAME sign can be proven empty;
    /// with mixed signs the answer depends on the value's length, and a refusal has to be a
    /// proof.
    /// </para>
    /// </remarks>
    private void CheckFilterArg(string kind, string? arg, int line, int column)
    {
        // A list is split without its spaces, so `json: ` is as empty as `json:`.
        if (kind == "json" && arg is not null && arg.Trimmed().Length == 0)
        {
            Error(
                "TDC273",
                "the \"json\" filter has a colon and no separator after it",
                "Write ${{X|json}} for one value — a quoted string, or null when empty — and "
                + "${{X|json:;}} for a list joined with \";\", which comes out as a JSON array.",
                line, column);
            return;
        }

        if (Array.IndexOf(NoArgumentFilters, kind) >= 0)
        {
            if (arg != null)
            {
                Error(
                    "TDC274",
                    $"the \"{kind}\" filter takes no argument — \":{arg}\" is read by nothing",
                    $"Write ${{{{X|{kind}}}}}. Chain filters with more pipes instead: "
                    + $"${{{{X|trim|{kind}}}}}.",
                    line, column);
            }

            return;
        }

        if (kind == "replace" && (arg == null || arg.Length == 0 || arg[0] == ','))
        {
            Error(
                "TDC275",
                "the \"replace\" filter needs something to look for — ${{X|replace}} changes "
                + "nothing",
                "Write both parts: ${{X|replace:from,to}}. Leave the second empty to delete: "
                + "${{X|replace:-,}}.",
                line, column);
            return;
        }

        if (kind == "slice")
        {
            if (Whitespace.IsBlank(arg))
            {
                Error(
                    "TDC273",
                    "the \"slice\" filter needs a start index — ${{X|slice}} keeps the whole "
                    + "value",
                    "Write ${{X|slice:0,4}} for the first four characters, or ${{X|slice:-3}} "
                    + "for the last three. Indices are 0-based and the end is exclusive.",
                    line, column);
                return;
            }

            string[] parts = arg!.Split(',');
            long? start = WholeNumber(parts[0]);
            string? rawTo = parts.Length > 1 ? parts[1] : null;
            bool hasTo = rawTo != null && rawTo.Trimmed().Length > 0;
            long? end = hasTo ? WholeNumber(rawTo!) : null;
            if (start == null || (hasTo && end == null))
            {
                Error(
                    "TDC273",
                    $"\"slice:{arg}\" is not a pair of indices — the value comes out unsliced",
                    "Indices are whole numbers, 0-based, end exclusive: ${{X|slice:0,4}}. A "
                    + "negative index counts from the end: ${{X|slice:-3}}.",
                    line, column);
                return;
            }

            // Same sign, so the ORDER is decidable without knowing the value's length.
            if (end != null && (start >= 0) == (end >= 0) && start > end)
            {
                Error(
                    "TDC273",
                    $"\"slice:{arg}\" ends before it starts — the column comes out empty",
                    $"Swap them: ${{{{X|slice:{end},{start}}}}}. The end is exclusive, so 0,4 is "
                    + "four characters.",
                    line, column);
            }

            return;
        }

        if (kind == "group" && !string.IsNullOrEmpty(arg))
        {
            long? size = WholeNumber(arg!.Split(',')[0]);
            if (size == null || size <= 0)
            {
                Error(
                    "TDC273",
                    $"\"group:{arg}\" is not a group size — the value comes out ungrouped",
                    "The size is a whole number above zero, counted from the RIGHT: "
                    + "${{X|group:3}} \u2192 1 234 567. A separator follows it: ${{X|group:4,-}}.",
                    line, column);
            }

            return;
        }

        if (kind == "compact" && !string.IsNullOrEmpty(arg))
        {
            long? logBase = WholeNumber(arg!);
            if (logBase == null || logBase < 2 || logBase > 36)
            {
                Error(
                    "TDC273",
                    $"\"compact:{arg}\" is not a base between 2 and 36 — the number comes out "
                    + "unchanged",
                    "The base is a whole number from 2 to 36; 36 is the default and the "
                    + "shortest. Base 1 has no digits to write with, and there are only 36 "
                    + "letters and digits.",
                    line, column);
            }
        }
    }

    /// <summary>The names an <c>if=</c> expression uses, checked against what exists.</summary>
    /// <remarks>
    /// <para>
    /// An identifier that names no sequence is not an error by itself — it is how a bare word
    /// works: <c>if="Gender == Male"</c> compares against the literal <c>Male</c>, and the
    /// documentation is written that way throughout. What decides is WHERE the identifier sits:
    /// the whole condition and the left of a comparison are names; anything arithmetic is a name;
    /// the right of a comparison is left alone, because <c>A == B</c> is a value comparison when B
    /// is declared and a bare word when it is not, and both are meant.
    /// </para>
    /// <para>
    /// A dot is read the same two ways the engine reads it: <c>Person.FirstName</c> is a field of
    /// a compound, <c>Gender.Male</c> asks whether Gender came out <c>Male</c>. So the root must
    /// always exist, and the tail is checked only where the root is a compound.
    /// </para>
    /// </remarks>
    private void CheckExpressionNames(
        string expression, int line, int column, bool each, string? extra, string attribute)
    {
        Expr.Expr? parsed;
        try
        {
            parsed = Expr.Expr.ParseForNames(expression);
        }
        catch (ArgumentException)
        {
            return; // Already reported as TDC100; there is no tree to walk.
        }

        if (parsed is null)
        {
            return; // Several expressions, or none: TDC100 says so, and they name nothing.
        }

        // What the place itself provides: a line's own names, `_value` in a missing_when.
        var provided = new HashSet<string>(_expressionExtra, StringComparer.Ordinal);
        if (each)
        {
            provided.Add("_item");
            provided.Add("_item_id");
        }

        if (extra is not null)
        {
            provided.Add(extra);
        }

        // Built once and only when a word asks: most conditions compare against a literal.
        var visible = new Lazy<ExprReads.VisibleNames>(() => new ExprReads.VisibleNames(
            NearCandidates(provided), _valuelessNames, _finiteValues));
        var site = new ExprReads.Site(attribute, line, column);
        WalkExpressionNames(
            parsed, line, column, each, asName: true, null,
            (read, listed) =>
            {
                if (provided.Contains(read.Text))
                {
                    return;
                }

                // The name of a record right of `==` is the word, wherever the record stands.
                if (!(read.Matched && _valuelessNames.Contains(read.Root))
                    && NotBuiltYet(read.Root, read.Text, each) is { } missing)
                {
                    SayNotBuilt(missing, listed ? null : read.Text, line, column);
                    return;
                }

                if (!ExprReads.Settled(read, visible.Value, site, out Diagnostic? complaint))
                {
                    complaint = PoolReads.TableRead(read, listed, PoolTables, site)
                        ?? ExprReads.NearColumnWarning(read, visible.Value, site);
                }

                if (complaint is not null)
                {
                    _diagnostics.Add(complaint);
                }
            });
    }

    /// <summary>
    /// <paramref name="asName"/> says whether an identifier here is a reference or a bare word;
    /// <paramref name="checkWord"/> is asked about the words — the right of a comparison, a
    /// function's argument, a ternary's branch — and told whether a function wants a list there.
    /// </summary>
    private void WalkExpressionNames(
        Expr.Expr node, int line, int column, bool each, bool asName, string? beside,
        Action<ExprReads.Read, bool> checkWord)
    {
        void Walk(Expr.Expr inner, bool name, string? next = null) =>
            WalkExpressionNames(inner, line, column, each, name, next, checkWord);

        switch (node)
        {
            case Expr.Expr.Name or Expr.Expr.Member:
            {
                if (!asName)
                {
                    checkWord(ExprReads.Of(node, beside)!, false);
                    return;
                }

                string path = ExprReads.Of(node)!.Text;
                CheckExpressionName(path, line, column, each);
                // A record compared or tested on its own was its own name as text on every row.
                if (node is Expr.Expr.Name && _valuelessNames.Contains(path)
                    && _declaredAbove?.Contains(path) != false)
                {
                    checkWord(ExprReads.Of(node)!, false);
                }

                return;
            }

            case Expr.Expr.Call call:
            {
                int subjects = PoolReads.ListSubjects(call);
                for (int i = 0; i < call.Args.Count; i++)
                {
                    if (i < subjects && ExprReads.Of(call.Args[i]) is { } listed)
                    {
                        checkWord(listed, true);
                    }
                    else
                    {
                        Walk(call.Args[i], false);
                    }
                }

                return;
            }

            case Expr.Expr.Conditional ternary:
            {
                Expr.Expr rest = ternary;
                for (; rest is Expr.Expr.Conditional arm; rest = arm.Alternate)
                {
                    Walk(arm.Test, true);
                    Walk(arm.Consequent, false);
                }

                Walk(rest, false);
                return;
            }

            case Expr.Expr.Unary unary:
                Walk(unary.Operand, asName);
                return;
            case Expr.Expr.Binary binary:
            {
                Expr.Chain chain = Expr.Chain.Of(binary);
                Walk(chain.First, true);
                foreach (Expr.Expr.Binary next in chain.Operators)
                {
                    CheckEqualityValue(next, line, column, each);
                    if (ExprReads.MatchedWord(next) is { } matched)
                    {
                        checkWord(matched, false);
                        continue;
                    }

                    // Each side of && or || is a condition in its own right; arithmetic on a bare
                    // word is meaningless, so both sides are names there; on a comparison the right
                    // side may be the word to match.
                    bool comparison = ExprReads.IsComparison(next.Op);
                    Walk(
                        next.Right, !comparison,
                        comparison ? ExprReads.ComparedColumn(next.Left) : null);
                }

                return;
            }

            default:
                return;
        }
    }

    /// <summary>TDC216: <c>Gender == Male</c> where Gender never produces <c>Male</c>.</summary>
    /// <remarks>
    /// The dotted spelling of the same question — <c>if="Gender.Male"</c> — has warned for a
    /// while; this one did not, and the two are documented as the same reading. Only equality,
    /// and only against a BARE WORD: <c>A == B</c> where B is a declared column compares two
    /// columns and nothing is knowable. And only where the left column says outright what it
    /// produces.
    /// </remarks>
    private void CheckEqualityValue(Expr.Expr.Binary binary, int line, int column, bool each)
    {
        if (binary.Op is not ("==" or "!=" or "===" or "!=="))
        {
            return;
        }

        CheckQuotedValue(binary, line, column);
        if (binary.Left is not Expr.Expr.Name left
            || binary.Right is not Expr.Expr.Name right)
        {
            return;
        }

        string word = right.Value;
        bool declared = _declaredNames.Contains(word)
            || Checks.IsBuiltin(word)
            || _expressionExtra.Contains(word)
            || (each && word is "_item" or "_item_id");
        if (declared
            || !_finiteValues.TryGetValue(left.Value, out List<string>? values)
            || values.Contains(word, StringComparer.Ordinal))
        {
            return;
        }

        bool never = binary.Op is "==" or "===";
        WarnNear(
            "TDC216",
            $"\"{left.Value}\" never produces \"{word}\", so this branch is taken on "
            + (never ? "no" : "every") + " row",
            $"\"{left.Value}\" produces: {string.Join(", ", values)}.",
            line, column, Diagnostic.ClosestMatch(word, values));
    }

    /// <summary>
    /// The values a sequence will actually produce, when the config says so outright.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only one unnamed <c>&lt;gen type="text" value="a,b,c"&gt;</c> qualifies — a text
    /// generator's list is always literal, never a file or a pack, so what is written is what
    /// comes out.
    /// </para>
    /// <para>
    /// Unless something rewrites it. <c>case="upper"</c> turns <c>Male</c> into <c>MALE</c> and
    /// <c>mask="xxxx"</c> turns <c>Female</c> into <c>Fema</c>, so a comparison against the
    /// written word would then be wrong in both directions. <c>repeat=</c> makes the value a list
    /// rather than a word. Any of the three, and the values stop being knowable from here.
    /// </para>
    /// </remarks>
    /// <param name="gen">The generator's attributes.</param>
    /// <param name="drawn">
    /// Ask what the generator draws instead of what the cell prints, which is what <c>parent=</c>
    /// compares: there <c>case=</c> and <c>mask=</c> change nothing.
    /// </param>
    private static List<string>? FiniteTextValues(
        IReadOnlyDictionary<string, string> gen, bool drawn = false)
    {
        if (!gen.TryGetValue("type", out string? type) || type != "text")
        {
            return null;
        }

        if (gen.ContainsKey("repeat")
            || (!drawn && (gen.ContainsKey("case") || gen.ContainsKey("mask"))))
        {
            return null;
        }

        if (!gen.TryGetValue("value", out string? raw) || Whitespace.IsBlank(raw))
        {
            return null;
        }

        return raw.Split(',').Select(v => v.Trimmed()).ToList();
    }

    /// <summary>
    /// What a "did you mean" picks from: every name in scope, in the order the reference declares
    /// them, then the row builtins and <paramref name="extra"/>.
    /// </summary>
    /// <remarks>
    /// The order is the answer when two names are equally near — the first one declared wins, as
    /// in the reference. <see cref="_declaredNames"/> is a set and keeps none worth relying on.
    /// </remarks>
    private List<string> NearCandidates(IEnumerable<string> extra)
    {
        var ordered = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string name in _declaredAboveOrder)
        {
            if (_declaredNames.Contains(name) && seen.Add(name))
            {
                ordered.Add(name);
            }
        }

        foreach (string name in _declaredNames.Concat(Checks.RowBuiltins.OrderBy(
                     b => b, StringComparer.Ordinal)).Concat(extra))
        {
            if (seen.Add(name))
            {
                ordered.Add(name);
            }
        }

        return ordered;
    }

    /// <summary>
    /// A column that is not built yet when the condition is answered: declared below this one, or
    /// this very one. See <see cref="_declaredAbove"/>; null for everything read later.
    /// </summary>
    private string? NotBuiltYet(string root, string path, bool each)
    {
        if (_declaredAbove is null || Checks.RowBuiltins.Contains(root)
            || (each && (root == "_item" || root == "_item_id")))
        {
            return null;
        }

        string? name = new[] { root, path }.FirstOrDefault(
            n => _declaredNames.Contains(n) || _belowPool.Contains(n));
        return name is null || _declaredAbove.Contains(name) ? null : name;
    }

    /// <summary>
    /// TDC308, once per name, however often the condition reads it. <paramref name="word"/> is the
    /// name as it is written where a word may stand too, or null.
    /// </summary>
    private void SayNotBuilt(string name, string? word, int line, int column)
    {
        if (!_toldNotBuilt.Add(name))
        {
            return;
        }

        string hint = !_declaredNames.Contains(name)
            ? ReadAbove.MoveAbovePool(name)
            : _declaredAboveListed!.Count == 0
                ? "A condition decides this column while it is being built, so it can only "
                    + "read columns already built. Move the <sequence> it names above this one."
                : "Declared above: " + Candidates(_declaredAboveListed!, 6) + ".";
        ErrorNear(
            "TDC308",
            "\"" + name + "\" is not declared above this one, and the condition is "
            + "answered before it exists",
            word is null ? hint : $"{hint} For the word itself, write '{word}' in quotes.",
            line,
            column,
            string.Empty);
    }

    private void CheckExpressionName(string path, int line, int column, bool each)
    {
        int dot = path.IndexOf('.', StringComparison.Ordinal);
        string root = dot < 0 ? path : path[..dot];
        string? tail = dot < 0 ? null : path[(dot + 1)..];

        // A whole path the line itself publishes — a pool record's field or a position on an
        // `each` line (`Doctors.dept.id`, `Doctors._last`) — whose root is a pool, not a sequence.
        if (tail is not null && _expressionExtra.Contains(path))
        {
            return;
        }

        if (_expressionWithheld?.Contains(path) == true)
        {
            Error(
                "TDC215",
                $"\"{path}\" cannot be read here — it counts the elements this if= lets through",
                "Read it in the <data> of the line, or in the if= of a <line> inside "
                + $"<group each=\"{root}\">.",
                line, column);
            return;
        }

        if (NotBuiltYet(root, path, each) is { } missing)
        {
            SayNotBuilt(missing, null, line, column);
            return;
        }

        // A whole dotted name the run publishes under a pool's name — a per-row or group pool's
        // `Lines._length`, `Lines.qty`, `OnDuty._renewed`. The pool itself is no sequence, so its
        // root is not declared; the name is.
        if (tail is not null && !_declaredNames.Contains(root) && _declaredNames.Contains(path))
        {
            return;
        }

        bool known = _declaredNames.Contains(root)
            || Checks.RowBuiltins.Contains(root)
            || (each && (root == "_item" || root == "_item_id"));
        if (!known)
        {
            string hint = tail is null
                ? "A condition that is a bare word is always true. Name a sequence declared in "
                    + "<env>, or compare against the word: Gender == Male."
                : "Name a sequence declared in <env>. A word on the RIGHT of a comparison is a "
                    + "literal and needs no declaration.";
            ErrorNear(
                "TDC215",
                "\"" + path + "\" is not a declared sequence — the condition reads it as the "
                + "literal text \"" + path + "\"",
                hint,
                line,
                column,
                Diagnostic.ClosestMatch(
                    root,
                    NearCandidates(
                        each ? _expressionExtra.Append("_item").Append("_item_id") : _expressionExtra)));
            return;
        }

        if (tail is null)
        {
            return;
        }

        // On a plain sequence the tail is a VALUE — Gender.Male asks whether Gender came out Male
        // — and where the config says outright what it produces, a value that is not among them
        // makes a branch nothing can take.
        if (!_valuelessNames.Contains(root))
        {
            if (!_finiteValues.TryGetValue(root, out List<string>? values)
                || values.Contains(tail, StringComparer.Ordinal))
            {
                return;
            }

            string nearValue = Diagnostic.ClosestMatch(tail, values);
            WarnNear(
                "TDC216",
                "\"" + path + "\" — \"" + root + "\" never produces \"" + tail
                + "\", so this branch can never be taken",
                "\"" + root + "\" produces: " + string.Join(", ", values) + ".",
                line,
                column,
                nearValue.Length == 0 ? "" : root + "." + nearValue);
            return;
        }

        // The WHOLE tail is the field: a record drawn from a pool that holds another pool's
        // record publishes D.room.dept.dep_id, and asking for the first link alone (D.room) refused
        // every path through a nested record while a formula read the same path without complaint.
        if (_declaredNames.Contains(root + "." + tail))
        {
            return;
        }

        // In declaration order, and every declaration: a pool member written twice is listed
        // twice, as the reference lists it.
        List<string> fields = _declaredFields
            .Where(n => n.StartsWith(root + ".", StringComparison.Ordinal) && _declaredNames.Contains(n))
            .Select(n => n[(root.Length + 1)..])
            .ToList();
        string nearField = Diagnostic.ClosestMatch(tail, fields);
        ErrorNear(
            "TDC215",
            "\"" + path + "\" is not a field of \"" + root + "\" — the condition can never be true",
            fields.Count == 0
                ? "\"" + root + "\" has no fields."
                : "Fields of \"" + root + "\": " + string.Join(", ", fields) + ".",
            line,
            column,
            nearField.Length == 0 ? "" : root + "." + nearField);
    }

    /// <summary>
    /// The XML entities somebody writes in an expression, and what they meant. The config LOOKS
    /// like XML, so <c>filter="price &amp;lt;= Budget"</c> is what a careful person writes. TDC
    /// does not expand entities, so the parser sees nine characters where a <c>&lt;</c> was meant
    /// and reports the character it tripped over, which tells the reader nothing about what to
    /// change.
    /// </summary>
    private static readonly (string Found, string Means)[] XmlEntities =
    {
        ("&lt;", "<"), ("&gt;", ">"), ("&amp;", "&"), ("&quot;", "\""), ("&apos;", "'"),
    };

    /// <summary>
    /// The hint for a condition joined by a word, as Python and SQL join theirs.
    /// </summary>
    /// <remarks>
    /// <c>A != 1 and B != 2</c> reads as three expressions side by side, so without this the author
    /// is told to write one condition while looking at what they believe is one. Asked only once
    /// the expression has failed to be a single one, and never inside quotes, so
    /// <c>A == "salt and pepper"</c> and a sequence called <c>and</c> are left alone.
    /// </remarks>
    private static string? WordOperatorHint(string expression)
    {
        string unquoted = Regex.Replace(expression, "\"[^\"]*\"|'[^']*'", " ");
        var words = new HashSet<string>(
            Regex.Split(unquoted, "[^A-Za-z0-9_$.]+"), StringComparer.OrdinalIgnoreCase);
        var advice = new List<string>();
        if (words.Contains("and"))
        {
            advice.Add("&& instead of \"and\"");
        }

        if (words.Contains("or"))
        {
            advice.Add("|| instead of \"or\"");
        }

        return advice.Count == 0 ? null : "Write " + string.Join(", and ", advice) + ".";
    }

    private static (string Found, string Means)? XmlEntity(string expression)
    {
        foreach (var pair in XmlEntities)
        {
            if (expression.Contains(pair.Found, StringComparison.Ordinal))
            {
                return pair;
            }
        }

        return null;
    }

    /// <summary>
    /// <c>&lt;assert that="…" says="…"/&gt;</c> — the two attributes it cannot do without.
    /// </summary>
    /// <remarks>
    /// An assertion is the one construct whose whole worth is that it FAILS, so a half-written one
    /// is worse than none: the config carries a check, the reader believes the run was verified, and
    /// nothing was ever compared. The expression is not re-checked here — both <c>that=</c> and
    /// <c>each=</c> are the <c>if=</c> language, so a typo in a column name is reported exactly as
    /// it is there.
    /// <para>
    /// The two cannot be written together: <c>that=</c> is read ONCE over whole-run values,
    /// <c>each=</c> is answered on every row, and a tag carrying both would leave a reader to guess
    /// which the sentence in <c>says=</c> describes.
    /// </para>
    /// </remarks>
    private void CheckAssert(TDCParser.AttrContext[] written, int line, int column)
    {
        IReadOnlyDictionary<string, string> attrs = Attributes(written);
        string that = (attrs.GetValueOrDefault("that") ?? "").Trimmed();
        string each = (attrs.GetValueOrDefault("each") ?? "").Trimmed();
        string says = (attrs.GetValueOrDefault("says") ?? "").Trimmed();
        if (that.Length != 0 && each.Length != 0)
        {
            (int l, int c) = At(written, "each", line, column);
            this.Error(
                "TDC306",
                "<assert> has both that= and each= — they answer different questions",
                "that= is read ONCE, over whole-run values; each= is answered on every row. "
                + "Write two assertions, each with its own says=, so a failure says which one "
                + "broke.",
                l,
                c);
            return;
        }

        if (that.Length == 0 && each.Length == 0)
        {
            // Point at whichever of the two was actually written. A blank each= is the
            // commonest way to reach here, and a caret on the tag would leave a reader
            // looking for an attribute that is right there.
            (int fl, int fc) = At(written, "each", line, column);
            (int l, int c) = At(written, "that", fl, fc);
            this.Error(
                "TDC265",
                "<assert> has no condition — that= or each= is required",
                "that= states a property of the whole run, over <gen type=\"stat\"> columns: "
                + "<assert that=\"Rows == 700\" says=\"…\"/>. each= states one every row "
                + "must have: <assert each=\"Amount > 0\" says=\"…\"/>.",
                l,
                c);
            return;
        }

        string attrName = that.Length == 0 ? "each" : "that";
        string expression = that.Length == 0 ? each : that;
        if (says.Length == 0)
        {
            (int l, int c) = At(written, "says", line, column);
            this.Error(
                "TDC266",
                $"<assert {attrName}=\"{expression}\"> has no message — says= is required",
                "When this fails, says= is what the reader is told. An expression alone leaves "
                + "them to work out what it was for, months later, in a CI log.",
                l,
                c);
        }

        (int tl, int tc) = At(written, attrName, line, column);
        this.CheckIfExpression(expression, tl, tc);
        this.DeferExpression(expression, tl, tc, false, attrName);
    }

    /// <summary>The little language, wherever it is written.</summary>
    /// <remarks>
    /// <c>if=</c> is the oldest home and its wording is quoted in the docs, so it keeps the
    /// default. <c>expr=</c>, <c>filter=</c> and a distribution parameter reach the same
    /// evaluator and so have to be refused by the same list — until they were wired in here, a
    /// misspelled function passed <c>check</c> and killed the run with a bare
    /// <c>unknown function</c>.
    /// </remarks>
    private void CheckIfExpression(
        string expression, int line, int column,
        string label = "if expression", string article = "an")
    {
        Expr.Expr parsed;
        try
        {
            parsed = Expr.Expr.Parse(expression);
        }
        catch (ArgumentException e)
        {
            var entity = XmlEntity(expression);
            if (entity is null)
            {
                // The reference checks the NESTING before it parses, so the two have separate notes: a condition nested past the ceiling is a generated one, and a condition that will not parse wants the operator table. Here both arrive as one parser error, so they are told apart by what the parser said.
                // An expression that is complete and then continues gets one sentence for the
                // shape, in all five — see NotOneExpression beside the parser.
                string note;
                if (e.Message == Tdcv2.Expr.Expr.NotOneExpression)
                {
                    note = WordOperatorHint(expression)
                        ?? "Write ONE condition. Two expressions side by side, or a stray \";\" "
                        + "or \",\" left after one, is not something TDC reads.";
                }
                else if (e.Message.Contains("nests deeper than", StringComparison.Ordinal))
                {
                    note = "A real condition nests a handful of parentheses; this looks generated.";
                }
                else
                {
                    note = "See the operator table: https://nickliapin.github.io/tdcv2/docs/core-concepts/output-formatting";
                }

                Error(
                    "TDC100", $"invalid {label} \"{Clip(expression)}\": {e.Message}",
                    note, line, column);
            }
            else
            {
                Error(
                    "TDC100",
                    $"invalid {label} \"{Clip(expression)}\": nothing is expanded here, "
                        + $"so \"{entity.Value.Found}\" is {entity.Value.Found.Length} literal characters, "
                        + $"not \"{entity.Value.Means}\"",
                    $"write {entity.Value.Means} directly — TDC reads the characters as typed, "
                        + "and the raw character is what the expression parser reads",
                    line, column);
            }
            return;
        }

        string? noPrev = label.EndsWith("parameter", StringComparison.Ordinal)
            ? Expr.Evaluate.PrevNotInParameter
            : label.StartsWith("expr=", StringComparison.Ordinal)
                ? null
                : Expr.Evaluate.PrevNotInCondition;
        CheckExprNode(parsed, line, column, new ExprSite(label, article, noPrev));
    }

    /// <summary>
    /// Every operator in a parsed condition, checked against the ones the engine implements.
    /// </summary>
    /// <remarks>
    /// A parser that is more permissive than the evaluator is a trap: the config is accepted, and
    /// the operator it asked for is quietly not the operator it gets.
    /// </remarks>
    private void CheckExprNode(Expr.Expr node, int line, int column, ExprSite site)
    {
        switch (node)
        {
            case Expr.Expr.Arr array:
                // Reached only when nothing marked it as an `in` right-hand side: the Binary
                // arm checks its own right operand before recursing.
                Error(
                    "TDC259", "a [list] is only allowed on the right of \"in\"",
                    "Write Country in [US, CA, MX]. A list has no meaning on its own.",
                    line, column);
                foreach (Expr.Expr item in array.Items)
                {
                    CheckExprNode(item, line, column, site);
                }

                return;

            case Expr.Expr.Conditional ternary:
            {
                Expr.Expr rest = ternary;
                for (; rest is Expr.Expr.Conditional arm; rest = arm.Alternate)
                {
                    CheckExprNode(arm.Test, line, column, site);
                    CheckExprNode(arm.Consequent, line, column, site);
                }

                CheckExprNode(rest, line, column, site);
                return;
            }

            case Expr.Expr.Binary binary:
            {
                Expr.Chain chain = Expr.Chain.Of(binary);
                foreach (Expr.Expr.Binary next in chain.Operators.Reverse())
                {
                    CheckOperator(next, line, column, site);
                }

                CheckExprNode(chain.First, line, column, site);
                foreach (Expr.Expr.Binary next in chain.Operators)
                {
                    if (next.Op != "in" || next.Right is not Expr.Expr.Arr members)
                    {
                        CheckExprNode(next.Right, line, column, site);
                        continue;
                    }

                    // The one place a list belongs: check its items, not the list.
                    foreach (Expr.Expr item in members.Items)
                    {
                        CheckExprNode(item, line, column, site);
                    }
                }

                return;
            }

            case Expr.Expr.Call call:
                (string Name, int Low, int High)? spec =
                    ExprFunctions.Cast<(string Name, int Low, int High)?>()
                        .FirstOrDefault(f => f!.Value.Name == call.Callee);
                if (spec is null)
                {
                    bool planned = PlannedExprFunctions.Contains(call.Callee);
                    Error(
                        "TDC257",
                        planned
                            ? $"{call.Callee}() is not available yet in {site.Article} {site.Label}"
                            : $"unknown function \"{call.Callee}\" in {site.Article} {site.Label}",
                        planned
                            ? "TDC computes its own mathematics rather than calling each "
                              + "language's, because the libms disagree in the last bit and a "
                              + $"comparison turns that bit into a different row. So {call.Callee} "
                              + "arrives once it has been built and pinned to its bits in all five "
                              + "implementations, not before. Available today: "
                              + string.Join(", ", ExprFunctionNames.OrderBy(n => n, StringComparer.Ordinal)) + "."
                            : "Available: " + string.Join(", ", ExprFunctionNames.OrderBy(n => n, StringComparer.Ordinal)) + ".",
                        line, column);
                    if (!planned)
                    {
                        // Not available, and not a typo either: someone writing `airy(x)` knows
                        // what they meant, and "did you mean abs?" is worse than saying nothing.
                        Diagnostic last = _diagnostics[^1];
                        _diagnostics[^1] = last with
                        {
                            Suggestion = Diagnostic.DidYouMean(
                                Diagnostic.ClosestMatch(call.Callee, ExprFunctionNames)),
                        };
                    }

                    return;
                }

                int given = call.Args.Count;
                if (given < spec.Value.Low || given > spec.Value.High)
                {
                    string wants = spec.Value.High == int.MaxValue
                        ? $"at least {spec.Value.Low}"
                        : spec.Value.Low == spec.Value.High
                            ? $"exactly {spec.Value.Low}"
                            : $"{spec.Value.Low} to {spec.Value.High}";
                    Error(
                        "TDC258",
                        $"{call.Callee}() takes {wants} argument{(spec.Value.High == 1 ? "" : "s")}, "
                        + $"got {given}",
                        string.Empty, line, column);
                }

                if (ListReturningFunctions.Contains(call.Callee) && !site.ListPlaces.Contains(call))
                {
                    Error(
                        "TDC259", $"{call.Callee}() makes a list, and a single value is read here",
                        "Take one part with at(split(Items, \",\"), 0), count them with "
                        + "count(split(Items, \",\")), or write them back as text with "
                        + "join(split(Items, \",\"), \" \"). On the right of \"in\" it is the "
                        + "list to look in.",
                        line, column);
                }

                if (call.Callee == "prev" && site.NoPrev is not null)
                {
                    Error("TDC331", site.NoPrev, "", line, column);
                }

                if (call.Callee == "at")
                {
                    CheckAtCall(call, line, column);
                }

                foreach (Expr.Expr subject in call.Args.Take(PoolReads.ListSubjects(call)))
                {
                    MarkListPlace(subject, site.ListPlaces);
                }

                foreach (Expr.Expr arg in call.Args)
                {
                    CheckExprNode(arg, line, column, site);
                }

                return;

            case Expr.Expr.Computed:
                Error(
                // The message is BUILT from the site, like every other complaint in this walk:
                // `article` and `label` are the caller's ("an if expression", "a mean=
                // parameter"). Written as a literal it printed the two braces themselves --
                // "not supported in {article} {label}" -- reaching the user as the template
                // rather than the sentence.
                    "TDC103", $"computed member access is not supported in {site.Article} {site.Label}",
                    "Use plain dotted access like Gender.Male or Person.FirstName.", line, column);
                return;

            case Expr.Expr.Unary unary:
                if (!SupportedUnaryOperators.Contains(unary.Op))
                {
                    Error(
                        "TDC102", $"unsupported unary operator \"{unary.Op}\" in {site.Article} {site.Label}",
                        "Supported unary operators: "
                        + string.Join(" ", SupportedUnaryOperators) + ".",
                        line, column);
                }

                CheckExprNode(unary.Operand, line, column, site);
                return;
        }
    }

    /// <summary>One operator on its own; what stands on its sides is checked after it.</summary>
    private void CheckOperator(Expr.Expr.Binary binary, int line, int column, ExprSite site)
    {
        if (binary.Op == "in")
        {
            MarkListPlace(binary.Right, site.ListPlaces);
        }

        if (!SupportedBinaryOperators.Contains(binary.Op))
        {
            string nearOp = Diagnostic.ClosestMatch(binary.Op, SupportedBinaryOperators);
            ErrorNear(
                "TDC101", $"unsupported operator \"{binary.Op}\" in {site.Article} {site.Label}",
                "Supported binary operators: "
                + string.Join(" ", SupportedBinaryOperators)
                + ". Functions: " + string.Join(", ", ExprFunctionNames.OrderBy(n => n, StringComparer.Ordinal))
                + ". Anything an expression cannot say, a <compute> sequence can — it has "
                + "integer division, remainders, string surgery and checksums — and the "
                + "sequence it produces is what if= then compares.",
                line, column, nearOp == binary.Op ? "" : nearOp);
        }

        CheckOrdering(binary, line, column);
    }

    /// <summary>Where an expression stands, and what may stand where inside it.</summary>
    /// <param name="NoPrev">Why <c>prev()</c> cannot be read here, when it cannot. A formula answers for itself.</param>
    private sealed record ExprSite(string Label, string Article, string? NoPrev)
    {
        /// <summary>The nodes a list MADE by a function may stand at — see <see cref="MarkListPlace"/>.</summary>
        internal HashSet<Expr.Expr> ListPlaces { get; } = new(ReferenceEqualityComparer.Instance);
    }

    /// <summary><paramref name="node"/> may be a list — and, when it is a ternary, so may either branch.</summary>
    private static void MarkListPlace(Expr.Expr node, HashSet<Expr.Expr> places)
    {
        Expr.Expr rest = node;
        for (; rest is Expr.Expr.Conditional arm; rest = arm.Alternate)
        {
            places.Add(arm);
            MarkListPlace(arm.Consequent, places);
        }

        places.Add(rest);
    }

    /// <summary>
    /// <c>at(subject, index)</c>, checked before the run rather than during it.
    /// </summary>
    /// <remarks>
    /// Both halves are provable from the text alone. A name that no <c>repeat=</c> stands behind is
    /// one STRING on every row, so <c>at(Items, 1)</c> can only ever answer with nothing, and that
    /// nothing is indistinguishable from a legitimately short row. An index written out as
    /// <c>-1</c>, <c>1.5</c> or <c>"one"</c> is the same kind of mistake one level down. The engine
    /// refuses both at run time as well; this is the earlier, better-placed half of the same rule,
    /// because <c>check</c> points at the character.
    /// </remarks>
    private void CheckAtCall(Expr.Expr.Call call, int line, int column)
    {
        if (call.Args.Count > 0 && ProvablyNotAList(call.Args[0]))
        {
            Error(
                "TDC260", "at() needs a list, and this argument is a single value",
                "Only what repeat= makes is a list. Cut a single value into one first: "
                + "at(split(Items, \",\"), 1).",
                line, column);
        }

        if (call.Args.Count > 1 && BadIndexLiteral(call.Args[1]) is string bad)
        {
            Error(
                "TDC261", $"at() index must be a whole number of zero or more, not {bad}",
                "Elements count from zero: at(list, 0) is the first. Past the end is empty text "
                + "— ask count(list) first.",
                line, column);
        }
    }

    private void CheckOrdering(Expr.Expr.Binary comparison, int line, int column)
    {
        if (_ordering.Complaint(comparison) is not { } said)
        {
            return;
        }

        Diagnostic found = Diagnostic.Error("TDC344", said.Message, said.Hint, line, column);
        if (!_diagnostics.Contains(found))
        {
            _diagnostics.Add(found);
        }
    }

    /// <summary>
    /// Whether a subexpression can be shown, from the text alone, never to be a list. A name is one
    /// unless some row of it can hold a list (see <see cref="ListNames"/>), which hands the list
    /// functions its elements.
    /// </summary>
    private bool ProvablyNotAList(Expr.Expr node) => node switch
    {
        Expr.Expr.Name name => !_listColumns.Contains(name.Value),
        Expr.Expr.Member member => !_listColumns.Contains(member.Dotted),
        Expr.Expr.Num or Expr.Expr.Int
            or Expr.Expr.Str or Expr.Expr.Bool or Expr.Expr.Null => true,
        Expr.Expr.Call call => !ListReturningFunctions.Contains(call.Callee),
        _ => false,
    };

    /// <summary>A written-out index that is not one, as it should read back in the message.</summary>
    private static string? BadIndexLiteral(Expr.Expr node) => node switch
    {
        Expr.Expr.Str s => $"\"{s.Value}\"",
        Expr.Expr.Int n => n.Value < 0 ? n.Value.ToString(CultureInfo.InvariantCulture) : null,
        Expr.Expr.Num d => d.Value != Math.Floor(d.Value) || d.Value < 0
            ? LiteralText(d.Value)
            : null,
        // A parser that does not fold a sign into the literal leaves a minus in front of it;
        // this one folds, so the branch is a belt to the braces.
        Expr.Expr.Unary unary when unary.Op == "-" => unary.Operand switch
        {
            Expr.Expr.Int n => "-" + n.Value.ToString(CultureInfo.InvariantCulture),
            Expr.Expr.Num d => "-" + LiteralText(d.Value),
            _ => null,
        },
        _ => null,
    };

    /// <summary>A double as a person wrote it: whole numbers without a point, as JavaScript prints.</summary>
    private static string LiteralText(double value) =>
        Stats.Numbers.ToText(value);

    // ── placement ────────────────────────────────────────────────────────────────────────────

    private void CheckChildren(
        TDCParser.ContentContext? content, string parent, IReadOnlySet<string> allowed) =>
        CheckChildren(content, parent, allowed, "TDC010", allowed);

    /// <summary>Report every child not on <paramref name="allowed"/>.</summary>
    /// <remarks>
    /// <paramref name="allowed"/> is what PASSES; <paramref name="shown"/> is what the note
    /// lists. They differ for <c>&lt;pool&gt;</c>, where several tags are refused by a
    /// diagnostic of their own (TDC230) and so must not be reported here — but must not be
    /// offered as allowed either.
    ///
    /// <paramref name="placement"/> false is a container that names every stray child the same
    /// way, as an unknown child (TDC010), even a construct that has a home elsewhere: the body of
    /// a <c>&lt;distinct&gt;</c> or <c>&lt;uniq&gt;</c> wrapper, as in the reference.
    /// </remarks>
    private void CheckChildren(
        TDCParser.ContentContext? content, string parent, IReadOnlySet<string> allowed,
        string code, IReadOnlySet<string> shown, bool placement = true)
    {
        if (content is null)
        {
            return;
        }

        foreach (TDCParser.ElementContext child in content.element())
        {
            CheckChild(child, parent, allowed, code, shown, placement);
        }
    }

    /// <summary>One child of <see cref="CheckChildren"/>, for a walk that meets them one by one.</summary>
    private void CheckChild(
        TDCParser.ElementContext child, string parent, IReadOnlySet<string> allowed,
        string code, IReadOnlySet<string> shown, bool placement = true)
    {
        string listed = Candidates(shown);
        string? name = null;
        int line = 0;
        int column = 0;
        TDCParser.OpenCloseElementContext open = child.openCloseElement();
        TDCParser.SelfClosingElementContext self = child.selfClosingElement();
        if (open is not null)
        {
            name = open.name.Text;
            line = Line(open);
            column = Column(open);
        }
        else if (self is not null)
        {
            name = self.name.Text;
            line = Line(self);
            column = Column(self);
        }
        else if (child.mapElement() is { } map)
        {
            name = "map";
            line = map.Start.Line;
            column = map.Start.Column;
        }
        else if (child.dataElement() is not null)
        {
            // `<data>` is its own node in the grammar, so this walk used to step over it in
            // silence — which is how `<before><data>x</data></before>` came to validate and
            // render nothing at all. Parents that take a `<data>` have it on `allowed` and
            // pass the check below; the fixtures do not, and now say so.
            TDCParser.DataElementContext data = child.dataElement();
            name = "data";
            line = data.Start.Line;
            column = data.Start.Column;
        }

        if (name is null || allowed.Contains(name))
        {
            return;
        }

        // Two different mistakes, and two different fixes. A construct this language knows is in
        // the wrong place and needs moving; a tag nobody has heard of is a typo and needs
        // correcting. One code for both would tell the author neither.
        if (placement && PlacementHints.TryGetValue(name, out string? hint))
        {
            Error(
                "TDC013", $"<{name}> is not allowed directly inside <{parent}>",
                $"{hint} Allowed inside <{parent}>: {listed}.", line, column);
        }
        else if (code == "TDC013")
        {
            // TDC013 means "a tag this language knows, in the wrong place" and TDC010
            // "a tag nobody has heard of", so the sentence follows the code.
            Error(
                "TDC013", $"<{name}> is not allowed directly inside <{parent}>",
                $"Allowed inside <{parent}>: {listed}.", line, column);
        }
        else
        {
            ErrorNear(
                // The note is what a reader acts on, so every container says it alike — and
                // a tag one typo from an allowed one names it.
                code, $"unknown child of <{parent}>: \"<{name}>\"",
                $"Allowed inside <{parent}>: {listed}.", line, column,
                NearTag(name, shown.OrderBy(a => a, StringComparer.Ordinal)));
        }
    }

    // ── helpers ──────────────────────────────────────────────────────────────────────────────

    private void Error(string code, string message, string hint, int line, int column) =>
        _diagnostics.Add(Diagnostic.Error(code, message, hint, line, column));

    /// <summary>The same complaint, carrying the near name on its own <c>help:</c> line.</summary>
    private void ErrorNear(
        string code, string message, string hint, int line, int column, string? near) =>
        _diagnostics.Add(
            Diagnostic.Error(code, message, hint, line, column) with
            {
                Suggestion = Diagnostic.DidYouMean(near),
            });

    /// <summary>A value that is declared and can never be drawn.</summary>
    /// <remarks>
    /// A warning rather than a refusal: the run is well defined and somebody may want exactly
    /// this. What is not acceptable is saying it in silence.
    /// </remarks>
    private void WarnInferredZeros(string mask, string value, int line, int column)
    {
        string[] values = value.Split(',').Select(v => v.Trimmed()).ToArray();
        IReadOnlyList<int> zeros = PercentMask.InferredZeros(mask, values.Length);
        if (zeros.Count == 0)
        {
            return;
        }

        string named = string.Join(", ", zeros.Select(i => $"\"{values[i]}\""));
        string plural = zeros.Count == 1 ? "a value that is" : "values that are";
        Warn(
            "TDC301",
            $"percent leaves {named} at 0% — {plural} declared and never drawn",
            "A percent shorter than the list is fine: what is left over goes to the positions "
            + "you did not write. Here the ones you did write already total 100, so there is "
            + "nothing left. Give it the share you meant, drop it from value=, or write the 0 "
            + "yourself to say you meant it.",
            line, column);
    }

    /// <summary>Worth saying, not worth stopping for: the run still produces usable data.</summary>
    private void Warn(string code, string message, string hint, int line, int column) =>
        _diagnostics.Add(Diagnostic.Warning(code, message, hint, line, column));

    /// <summary>The same warning, carrying the near name on its own <c>help:</c> line.</summary>
    private void WarnNear(
        string code, string message, string hint, int line, int column, string near) =>
        _diagnostics.Add(
            Diagnostic.Warning(code, message, hint, line, column) with
            {
                Suggestion = Diagnostic.DidYouMean(near),
            });

    /// <summary><c>uniq="true"</c> on a composed value that joins two or more DRAWN parts.</summary>
    /// <remarks>
    /// One drawn part plus constants is fine and honoured: appending a constant cannot make two
    /// different draws collide. Two drawn parts have no fixed widths, so a unique set of parts is
    /// not a unique join — <c>9</c> + <c>15</c> and <c>91</c> + <c>5</c> are the same three
    /// characters.
    /// </remarks>
    private void UniqOnComposed(
        TDCParser.OpenCloseElementContext open, string? name,
        List<IReadOnlyDictionary<string, string>> gens)
    {
        string? uniq = Attributes(open.attr()).GetValueOrDefault("uniq");
        if (uniq is null || !string.Equals(uniq.Trimmed(), "true", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        int drawn = gens.Count(g => !g.ContainsKey("name"));
        if (drawn < 2)
        {
            return;
        }

        (int line, int column) = At(open, "uniq");
        Error(
            "TDC220",
            $"uniq=\"true\" cannot be honoured on <sequence name=\"{name ?? "?"}\">: its value "
                + $"joins {drawn} drawn parts, and a unique set of parts is not a unique join when "
                + "the parts have no fixed width",
            "Give each part its own <sequence> and wrap them in <uniq>\u2026</uniq>, with a fixed "
                + "width per part (length= plus first_zero=\"true\" on a number). Then the join "
                + "can be split back one way only, so a unique combination is a unique result.",
            line, column);
    }

    /// <summary>
    /// Attributes that reach the value AFTER it is drawn, and so cannot survive a draw without
    /// replacement. Each can make two distinct draws print the same text.
    /// </summary>
    private static readonly string[] DroppedByUniq =
    {
        "mask", "case", "missing", "missing_as", "missing_when", "repeat", "separator", "distinct", "anomaly",
        "anomaly_flag",
    };

    /// <summary>
    /// <c>uniq="true"</c> on a simple sequence whose <c>&lt;gen&gt;</c> also asks for formatting.
    /// </summary>
    /// <remarks>
    /// The uniq path produces the column directly and never reaches the pipeline that applies
    /// these attributes, so they used to vanish in silence. Applying them instead would break the
    /// promise the other way round: a mask maps two distinct draws onto the same characters. So
    /// the combination is refused and the attribute is named. <c>increment</c> and
    /// <c>decrement</c> are exempt — unique by construction, they keep their ordinary build.
    /// </remarks>
    private void UniqDropsGenAttrs(
        TDCParser.OpenCloseElementContext open, string? name,
        List<IReadOnlyDictionary<string, string>> gens, bool hasLiteral)
    {
        string? uniq = Attributes(open.attr()).GetValueOrDefault("uniq");
        if (uniq is null || !string.Equals(uniq.Trimmed(), "true", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Every <gen> the uniq construction replaces: the ONE unnamed gen of a simple sequence,
        // or ALL the fields of a compound one. Looking only at the simple shape missed the case
        // that mattered — a compound carrying missing="0.4" produced ZERO blanks over twelve rows.
        // With a literal beside it the one gen is a part of a composed value, not the value.
        bool simple = gens.Count == 1 && !hasLiteral && !gens[0].ContainsKey("name");
        List<IReadOnlyDictionary<string, string>> members = simple
            ? new List<IReadOnlyDictionary<string, string>> { gens[0] }
            : gens.Where(g => g.ContainsKey("name")).ToList();
        if (members.Count == 0)
        {
            return;
        }

        var askedList = new List<string>();
        foreach (IReadOnlyDictionary<string, string> gen in members)
        {
            string kind = gen.GetValueOrDefault("type") ?? string.Empty;
            if (kind is "increment" or "decrement")
            {
                continue;
            }

            foreach (string a in DroppedByUniq.Where(gen.ContainsKey))
            {
                if (!askedList.Contains(a))
                {
                    askedList.Add(a);
                }
            }
        }

        string[] asked = askedList.ToArray();
        if (asked.Length == 0)
        {
            return;
        }

        string listed = string.Join(", ", asked.Select(a => a + "="));
        (int line, int column) = At(open, "uniq");
        Error(
            "TDC267",
            $"uniq=\"true\" on <sequence name=\"{name ?? "?"}\"> cannot be combined with "
                + $"{listed} on its <gen>: a draw without replacement produces the values "
                + "directly, so nothing that rewrites them afterwards runs",
            "Two ways out. Drop the attribute if the uniqueness is what you wanted \u2014 or drop "
                + "uniq= and keep the formatting, since a masked, blanked or repeated column "
                + "cannot be unique as text anyway: a mask maps different values onto the same "
                + "characters.",
            line, column);
    }

    /// <summary><c>&lt;distinct&gt;</c> inside a <c>uniq="true"</c> sequence.</summary>
    /// <remarks>
    /// Documented as independent and they are not: <c>&lt;distinct&gt;</c> repairs a row so its
    /// fields differ, and <c>uniq</c> afterwards rearranges the whole columns without knowing
    /// which pairings the repair ruled out. Measured on twelve rows over exactly twelve legal
    /// distinct pairs, the run still produced <c>s,s</c> and <c>q,q</c>.
    /// </remarks>
    private void UniqWithDistinct(TDCParser.OpenCloseElementContext open, string? name)
    {
        string? uniq = Attributes(open.attr()).GetValueOrDefault("uniq");
        if (uniq is null || !string.Equals(uniq.Trimmed(), "true", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        bool hasDistinct = open.content().element()
            .Any(c => c.openCloseElement()?.name.Text == "distinct");
        if (!hasDistinct)
        {
            return;
        }

        (int line, int column) = At(open, "uniq");
        Error(
            "TDC267",
            $"uniq=\"true\" on <sequence name=\"{name ?? "?"}\"> cannot be combined with "
                + "<distinct>: the uniq arrangement rearranges the finished columns and does not "
                + "know which pairings <distinct> ruled out, so the repair is undone",
            "Keep one of the two. <distinct> is about a single record (its fields differ); uniq= "
                + "is about the whole column (no record repeats). For both at once, give each "
                + "field its own <sequence>, wrap them in <uniq>\u2026</uniq>, and put the "
                + "<distinct> at env level.",
            line, column);
    }

    /// <summary>TDC343: a <c>&lt;distinct&gt;</c> in a sequence whose <c>&lt;gen&gt;</c>s have no names.</summary>
    /// <remarks>
    /// The repair finds the values of a row by the names of their fields. Without names there was
    /// nothing to compare, and <c>&lt;distinct&gt;&lt;gen/&gt;&lt;gen/&gt;&lt;/distinct&gt;</c>
    /// printed <c>11</c> and <c>22</c> in silence. Around <c>&lt;gen if="…"&gt;</c> branches there
    /// is nothing to compare either: one branch writes a row.
    /// </remarks>
    private void DistinctNames(TDCParser.OpenCloseElementContext open, bool branches)
    {
        foreach (TDCParser.ElementContext child in open.content().element())
        {
            if (child.openCloseElement() is not { } group || group.name.Text != "distinct")
            {
                continue;
            }

            GenNode? unnamed = group.content().element()
                .Select(GenNodeOf)
                .FirstOrDefault(
                    gen => gen is not null
                        && string.IsNullOrEmpty(Attributes(gen.Attrs).GetValueOrDefault("name")));
            if (unnamed is null)
            {
                continue;
            }

            Error(
                "TDC343",
                branches
                    ? "<distinct> around <gen if=\"…\"> branches has nothing to compare: one branch "
                        + "writes the value of a row"
                    : "a <gen> without a name= inside <distinct> is compared with nothing: "
                        + "<distinct> finds the values of a row by the names of their fields",
                branches
                    ? "Take the <distinct> away. To keep two values of a row apart, give each its "
                        + "own <sequence> and wrap the two in a <distinct> in <env>."
                    : "Name every <gen> in the <distinct> and print the fields where they belong: "
                        + "${{Seq.first}} ${{Seq.second}}.",
                branches ? Line(group) : unnamed.Line,
                branches ? Column(group) : unnamed.Column);
        }
    }

    /// <summary>The way out for a <c>uniq="true"</c> value that has no list to draw from.</summary>
    private const string CounterHint =
        "A counter never repeats, so build the value around one instead of asking for uniq=: "
        + "<sequence name=\"Email\"><data>user</data><gen type=\"increment\"/><data>"
        + "@example.test</data></sequence>. Or draw from something that lists its values \u2014 a "
        + "text list, a value-list pack, a file column, a plain integer range, a regex.";

    /// <summary>
    /// <c>uniq="true"</c> where the value IS drawn, from something with no list to draw from.
    /// </summary>
    /// <remarks>
    /// <c>check</c> called these valid and the run refused them, so a tool that validates and then
    /// runs learnt only at the second step. The commonest is the first thing anybody asks of test
    /// data: a unique email over <c>common.internet.email</c>, a pack that composes each address.
    /// The reason is asked of the same function the run asks. Judged only where the run takes
    /// that path — exactly one drawn (unnamed) part; a compound's fields are rearranged instead.
    /// </remarks>
    private void UniqDraw(
        TDCParser.OpenCloseElementContext open,
        string? name,
        IReadOnlyList<IReadOnlyDictionary<string, string>> gens)
    {
        string? uniq = Attributes(open.attr()).GetValueOrDefault("uniq");
        if (uniq is null || !string.Equals(uniq.Trimmed(), "true", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // On an http column alone uniq is a CHECK of the answers (Engine/HttpUniq). Beside a
        // literal it would be a draw again, and in a compound it rearranges the fields between rows
        // — and a service's answer can be neither drawn nor moved.
        if (gens.Any(g => g.GetValueOrDefault("type") == "http"))
        {
            // Only a <data> that adds something counts: a constant field, or text. An empty
            // <data/> adds nothing, as everywhere else, and leaves the http column alone.
            bool literal = open.content().element().Any(
                e => e.dataElement() is { } data
                    && (ConfigBuilder.ConstantFieldName(data) is not null
                        || (data is TDCParser.DataWithBodyContext body
                            && PairedData.Restore(body.dataContent().GetText()).Length > 0)));
            if (gens.Count != 1 || literal)
            {
                UniqUnsupported(
                    open,
                    name,
                    "it holds a service's answer (type=\"http\"), which can be neither drawn again nor "
                    + "moved to another row",
                    "Write uniq=\"true\" on an http sequence of its own \u2014 the run then checks every "
                    + "answer and stops at the first repeat \u2014 and build the composed value from it.");
            }

            return;
        }

        var drawn = gens.Where(g => !g.ContainsKey("name")).ToList();

        if (drawn.Count != 1)
        {
            return;
        }

        IReadOnlyDictionary<string, string> gen = drawn[0];

        // Inside a pool a reference takes a member for each MEMBER of this pool, and uniq= makes
        // those different from one another: an order whose lines never repeat a product. The draw
        // is without replacement over the referenced pool's members, so there is something to
        // draw. A filter would narrow that per member, and is not combined with it.
        if (gen.GetValueOrDefault("type") == "pool" && this.poolMemberNodes.Contains(open))
        {
            if ((gen.GetValueOrDefault("filter") ?? "").Trimmed().Length > 0)
            {
                UniqUnsupported(
                    open,
                    name,
                    "it draws without replacement from the whole pool, and filter= would narrow "
                    + "each draw to different members");
            }

            return;
        }

        var spec = new Model.Gen(gen.GetValueOrDefault("type", ""), gen);
        if (Engine.UniqShape.IsCounter(spec)
            && Stats.Numbers.Parse(gen.GetValueOrDefault("step", "1")) == 0)
        {
            UniqUnsupported(
                open,
                name,
                "a counter with step=\"0\" gives every row the same number",
                "Give the counter a step other than zero, or drop uniq=.");
            return;
        }

        string? reason = Engine.UniqSimple.Unsupported(spec);
        if (reason is null && NamesItsPackPerRow(gen))
        {
            UniqUnsupported(open, name, DynamicAddress, DynamicAddressHint);
            return;
        }

        if (reason is null && spec.Type == "template")
        {
            string path = gen.GetValueOrDefault("value", "").Trimmed();
            string genLocale = gen.GetValueOrDefault("local") ?? _locale;
            bool generator = Engine.UniqSimple.IsGeneratorTemplate(path)
                || (_packs is not null
                    && _packs.Find(_packs.Resolve(path, genLocale))?.IsGenerator == true);
            if (generator)
            {
                reason = $"template \"{path}\" is a generator \u2014 it composes each value when "
                    + "asked instead of listing them, so there are no values to draw without "
                    + "replacement";
            }
        }

        if (reason is not null)
        {
            UniqUnsupported(open, name, reason, CounterHint);
        }
    }

    private const string DynamicAddress =
        "the pack it draws from is named by another column, so the rows draw from different lists "
        + "and there is no one list to draw without replacement";

    private const string DynamicAddressHint =
        "Wrap the sequences whose combination must not repeat in <uniq>…</uniq>: the group keeps "
        + "each value on a row that names its pack.";

    private static bool NamesItsPackPerRow(IReadOnlyDictionary<string, string> gen) =>
        gen.GetValueOrDefault("type") == "template"
        && (gen.GetValueOrDefault("value") ?? "").Contains("${{");

    /// <summary><c>uniq="true"</c> where the value is not DRAWN, so there is no pool to take from.</summary>
    /// <remarks>
    /// Uniqueness is a property of a draw — without replacement on a simple sequence, a
    /// rearrangement of the columns on a compound one. A computed result and a conditional pick
    /// are neither, so the attribute could only be ignored, and it used to be in silence: the
    /// config claimed the column was unique and the data disagreed without a word.
    /// </remarks>
    private void UniqUnsupported(TDCParser.OpenCloseElementContext open, string? name, string why) =>
        UniqUnsupported(
            open,
            name,
            why,
            "Put uniq= on the sequences this one reads, or wrap them in <uniq>…</uniq> so their "
                + "combination is unique across records. When the parts have fixed widths, a "
                + "unique combination means a unique result.");

    private void UniqUnsupported(
        TDCParser.OpenCloseElementContext open, string? name, string why, string hint)
    {
        string? uniq = Attributes(open.attr()).GetValueOrDefault("uniq");
        if (uniq is null || !string.Equals(uniq.Trimmed(), "true", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        (int line, int column) = At(open, "uniq");
        Error(
            "TDC218",
            $"uniq=\"true\" is not allowed on <sequence name=\"{name ?? "?"}\">: {why}",
            hint,
            line, column);
    }

    /// <summary>
    /// Where an attribute's value sits, for a complaint that is about that value.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An editor underlines what a diagnostic points at, and a whole tag is not what is wrong when
    /// one attribute is. The position is the first character INSIDE the quotes, which is where the
    /// value the message is quoting actually begins.
    /// </para>
    /// <para>
    /// Falls back to the element when the attribute is absent — a complaint about a missing
    /// attribute has nowhere better to point.
    /// </para>
    /// </remarks>
    private static (int Line, int Column) At(
        TDCParser.AttrContext[] attrs, string name, int line, int column)
    {
        foreach (TDCParser.AttrContext attr in attrs)
        {
            if (attr.attrName is not null && attr.attrName.Text == name && attr.attrValue is not null)
            {
                string text = attr.attrValue.Text;
                bool quoted = Parser.AttrQuote.IsQuoted(text);
                return (attr.attrValue.Line, attr.attrValue.Column + (quoted ? 1 : 0));
            }
        }

        return (line, column);
    }

    private static (int Line, int Column) At(
        TDCParser.SelfClosingElementContext el, string name) =>
        At(el.attr(), name, Line(el), Column(el));

    private static (int Line, int Column) At(
        TDCParser.OpenCloseElementContext el, string name) =>
        At(el.attr(), name, Line(el), Column(el));

    internal static IReadOnlyDictionary<string, string> Attributes(TDCParser.AttrContext[] attrs)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (TDCParser.AttrContext attr in attrs)
        {
            string raw = attr.attrValue.Text;
            result[attr.attrName.Text] = raw.Substring(1, raw.Length - 2);
        }

        return result;
    }

    private static int Line(TDCParser.OpenCloseElementContext el) => el.Start.Line;

    private static int Column(TDCParser.OpenCloseElementContext el) => el.Start.Column;

    private static int Line(TDCParser.SelfClosingElementContext el) => el.Start.Line;

    private static int Column(TDCParser.SelfClosingElementContext el) => el.Start.Column;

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

    private static IReadOnlySet<string> Set(params string[] values) =>
        new HashSet<string>(values, StringComparer.Ordinal);

    /// <summary>A list whose order matters — where a near name is searched first.</summary>
    private static string[] Of(params string[] values) => values;

    /// <summary>
    /// The most of an attribute value a message will quote. The full text is in the config the
    /// position already points at; a message quoting 100 KB of it buries every other diagnostic
    /// in the report. The same limit lives in the other four implementations; change them
    /// together.
    /// </summary>
    private const int MessageEchoLimit = 120;

    /// <summary>An attribute value, cut to fit inside a one-line message.</summary>
    private static string Clip(string value)
    {
        if (value.Length <= MessageEchoLimit)
        {
            return value;
        }
        int hidden = value.Length - MessageEchoLimit;
        return value[..MessageEchoLimit] + "\u2026 (" + hidden + " more chars)";
    }

    /// <summary>A <c>&lt;gen&gt;</c>'s attributes and where it starts, whichever way it was punctuated.</summary>
    private sealed record GenNode(TDCParser.AttrContext[] Attrs, int Line, int Column);

    /// <summary>
    /// The <c>&lt;gen&gt;</c> in this child, self-closing or open/close alike.
    /// </summary>
    /// <remarks>
    /// Matching only the self-closing form left <c>&lt;gen …&gt;&lt;/gen&gt;</c> unseen, and the
    /// sequence was then blamed for having no generator while one stood in plain sight.
    /// </remarks>
    private GenNode? GenNodeOf(TDCParser.ElementContext child)
    {
        TDCParser.SelfClosingElementContext self = child.selfClosingElement();
        if (self is not null && self.name.Text == "gen")
        {
            return new GenNode(self.attr(), Line(self), Column(self));
        }

        TDCParser.OpenCloseElementContext open = child.openCloseElement();
        if (open is not null && open.name.Text == "gen")
        {
            return new GenNode(open.attr(), Line(open), Column(open));
        }

        return null;
    }


    /// <summary>What may sit directly inside <c>&lt;sequence&gt;</c>.</summary>
    private static readonly IReadOnlySet<string> SequenceChildren =
        new HashSet<string> { "gen", "data", "distinct", "compute" };

    /// <summary>
    /// <c>&lt;distinct&gt;</c>/<c>&lt;uniq&gt;</c> mean two different things by position: inside
    /// a <c>&lt;sequence&gt;</c> the FIELDS of one record, at <c>&lt;env&gt;</c> level whole
    /// COLUMNS. One list for both refuses working configs.
    /// </summary>
    private static readonly IReadOnlySet<string> DistinctChildren = new HashSet<string> { "gen" };

    /// <summary>What the open/close form of <c>&lt;gen&gt;</c> may hold.</summary>
    private static readonly IReadOnlySet<string> GenChildren = new HashSet<string> { "data" };

    /// <summary>Deliberately generous: too short a list refuses configs that work today.</summary>
    // No "data". A pool publishes NAMED fields — ${{Ref.a}} — and a bare <data> has no name, so
    // nothing can address it. The composed form works one level in, inside the member's
    // own <sequence>.
    private static readonly IReadOnlySet<string> PoolChildren = new HashSet<string>
    {
        "sequence", "mix", "switch", "uniq", "distinct",
    };

    /// <summary>The lines of a fixture, or of a <c>&lt;group&gt;</c> inside one — the same rules at every depth.</summary>
    private void CheckFixtureItems(TDCParser.OpenCloseElementContext container, string tag)
    {
        CheckFixtureData(container, tag);
        var passes = new HashSet<string>(FixtureChildren, StringComparer.Ordinal)
        {
            "data",
        };
        CheckChildren(container.content(), tag, passes, "TDC131", FixtureChildren);
        foreach (TDCParser.ElementContext child in container.content()?.element() ?? Array.Empty<TDCParser.ElementContext>())
        {
            if (child.openCloseElement() is not { } item)
            {
                continue;
            }

            if (item.name.Text == "group")
            {
                CheckFixtureItems(item, tag);
                continue;
            }

            if (item.name.Text != "line")
            {
                continue;
            }

            // A generator does not run in a fixture — interpolation does. Accepted in silence, one
            // emitted a CONSTANT that looked like a drawn value.
            foreach (TDCParser.ElementContext inner in item.content()?.element() ?? Array.Empty<TDCParser.ElementContext>())
            {
                TDCParser.SelfClosingElementContext? self = inner.selfClosingElement();
                TDCParser.OpenCloseElementContext? open = inner.openCloseElement();
                string name = self?.name.Text ?? open?.name.Text ?? string.Empty;
                if (name is not ("gen" or "mix" or "switch"))
                {
                    continue;
                }

                int innerLine = self is not null ? Line(self) : Line(open!);
                int innerColumn = self is not null ? Column(self) : Column(open!);
                Error(
                    "TDC131",
                    $"a <{name}> is not allowed inside <{tag}> — fixtures are literal text",
                    "Generators do not run in fixtures; this would emit a constant. Declare a "
                    + "<sequence> in <env> if the value must vary, or write the text literally.",
                    innerLine, innerColumn);
            }
        }
    }

    /// <summary>A <c>&lt;data&gt;</c> with no <c>&lt;line&gt;</c> around it, in a fixture.</summary>
    private void CheckFixtureData(TDCParser.OpenCloseElementContext fixture, string tag)
    {
        if (fixture.content() is null)
        {
            return;
        }

        foreach (TDCParser.ElementContext child in fixture.content().element())
        {
            if (child.dataElement() is not { } data)
            {
                continue;
            }

            Error(
                "TDC131", $"<data> directly inside <{tag}> renders nothing",
                $"A fixture body is made of <line>s. Wrap it: <{tag}><line><data>…</data>"
                + $"</line></{tag}>.",
                data.Start.Line, data.Start.Column);
        }
    }

    /// <summary>
    /// A fixture body is made of <c>&lt;line&gt;</c>s and nothing else.
    /// </summary>
    /// <remarks>
    /// <c>data</c> used to be on this list, and every renderer only ever walks <c>&lt;line&gt;</c>
    /// — so <c>&lt;before&gt;&lt;data&gt;x&lt;/data&gt;&lt;/before&gt;</c> validated and emitted
    /// nothing at all. The list is what the "Allowed inside" note prints, so it has to say what
    /// the renderer actually does.
    /// </remarks>
    private static readonly IReadOnlySet<string> FixtureChildren =
        new HashSet<string> { "line", "group" };

    /// <summary>What may sit directly inside <c>&lt;switch&gt;</c>.</summary>
    private static readonly IReadOnlySet<string> SwitchChildren =
        new HashSet<string> { "map", "case", "default" };

    /// <summary>What may sit directly inside <c>&lt;block&gt;</c> and <c>&lt;line&gt;</c>.</summary>
    private static readonly IReadOnlySet<string> BlockChildren =
        new HashSet<string> { "line", "group" };

    private static readonly IReadOnlySet<string> LineChildren =
        new HashSet<string> { "data", "gen", "mix", "switch" };

    /// <summary>For a walk that has already taken every child its parent accepts.</summary>
    private static readonly IReadOnlySet<string> NothingAllowed = new HashSet<string>();

    private static readonly IReadOnlySet<string> FixtureTagNames = new HashSet<string>
    {
        "before", "after", "before_block", "after_block", "delimiter_block", "before_line",
        "after_line", "delimiter_line",
    };

}
