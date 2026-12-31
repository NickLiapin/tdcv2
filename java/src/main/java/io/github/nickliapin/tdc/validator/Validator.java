package io.github.nickliapin.tdc.validator;

import io.github.nickliapin.tdc.date.DateLocales;
import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.lib.Numbers;
import io.github.nickliapin.tdc.expr.Chain;
import io.github.nickliapin.tdc.expr.MatchKey;
import io.github.nickliapin.tdc.date.DateGen;
import io.github.nickliapin.tdc.date.DateParse;
import io.github.nickliapin.tdc.date.DateStep;
import io.github.nickliapin.tdc.errors.Diagnostic;
import io.github.nickliapin.tdc.format.Interpolate;
import io.github.nickliapin.tdc.distribution.PercentMask;
import io.github.nickliapin.tdc.generators.Imperfections;
import io.github.nickliapin.tdc.generators.Accumulate;
import io.github.nickliapin.tdc.generators.HttpTarget;
import io.github.nickliapin.tdc.generators.RegexGen;
import io.github.nickliapin.tdc.generators.SymbolGen;
import io.github.nickliapin.tdc.unicode.CharSet;
import io.github.nickliapin.tdc.generators.Stat;
import io.github.nickliapin.tdc.generators.Repeat;
import io.github.nickliapin.tdc.packs.PackBody;
import io.github.nickliapin.tdc.packs.TemplatePaths;
import io.github.nickliapin.tdc.parser.ConfigBuilder;
import io.github.nickliapin.tdc.parser.PairedData;
import io.github.nickliapin.tdc.parser.generated.TDCParser;
import io.github.nickliapin.tdc.sequence.Pool;
import io.github.nickliapin.tdc.sequence.RowPool;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.HashSet;
import java.util.Set;
import java.util.function.Supplier;
import java.util.stream.Stream;
import org.antlr.v4.runtime.Token;
import org.antlr.v4.runtime.tree.ParseTree;

/**
 * Checks a config before it runs, and reports what is wrong by stable code.
 *
 * <p>This exists because "the same config produces the same data everywhere" is only half a
 * promise if one implementation accepts what another refuses. A config that runs in Java and
 * fails in TypeScript is a portability bug even when no value was ever wrong.
 *
 * <p>The grammar is deliberately permissive — it lets any element nest anywhere — so every rule
 * about <em>where</em> a tag may live is owned here rather than by the parser. That keeps the
 * grammar shared and small while the rules stay readable.
 *
 * <p>Codes and their meanings come from the reference. Nothing is invented here: a rule that
 * exists in one implementation and not the other is exactly the divergence this file is meant to
 * prevent.
 */
public final class Validator {

  /** What may sit directly inside {@code <tdc>}. */
  /** The generator types in the order the reference lists them — the common ones first. */
  private static final List<String> GEN_TYPE_ORDER =
      List.of(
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
          "formula");

  private static final Set<String> TDC_CHILDREN = Set.of("env", "block");

  /**
   * A set that keeps the order it was written in.
   *
   * <p>The did-you-mean takes the FIRST of two equally near names, so the order a tag's attributes
   * are listed in is part of what it says — the reference's order, not a hash's.
   */
  private static Set<String> ordered(String... names) {
    return java.util.Collections.unmodifiableSet(new LinkedHashSet<>(List.of(names)));
  }

  /**
   * What each closed tag reads.
   *
   * <p>An attribute a tag does not read is a request the config made and silently did not get,
   * which is indistinguishable from a typo — and the data comes out looking fine either way.
   * {@code comment} is accepted everywhere: it is documented as a note that never renders, and
   * refusing it on a tag that happens not to list it would be a pointless trap.
   */
  private static final Map<String, Set<String>> CLOSED_TAG_ATTRIBUTES =
      Map.ofEntries(
          Map.entry("env", ordered("count", "seed", "local", "inject", "mode", "engine", "comment")),
          Map.entry("sequence", ordered("name", "parent", "uniq", "comment")),
          Map.entry("line", ordered("if", "each", "comment")),
          Map.entry("group", ordered("if", "each", "comment")),
          Map.entry("tdc", ordered("version", "v", "regex_max_length", "comment")),
          Map.entry("mix", ordered("name", "percent", "parent", "flag", "comment")),
          // `percent` is NOT here: a <switch> picks its case from `on=`, and <case>
          // requires `is=` (TDC137). The percentage short-form belongs to <mix>.
          Map.entry("switch", ordered("name", "on", "comment")),
          Map.entry("case", ordered("is", "if", "anomaly", "default", "comment")),
          Map.entry("map", ordered("comment")),
          Map.entry("default", ordered("comment")),
          Map.entry("data", ordered("if", "pair", "name", "type", "comment")),
          Map.entry("pool", ordered("name", "count", "per", "renew", "comment")),
          // A group wrapper says what must hold BETWEEN the sequences inside it; it has no
          // settings of its own. uniq="true" is an attribute of <sequence>, not of <uniq> —
          // writing it on the wrapper is a common slip and now says so.
          Map.entry("uniq", ordered("comment")),
          // An assertion is its two attributes and nothing else.
          Map.entry("assert", ordered("that", "each", "says", "comment")),
          Map.entry("distinct", ordered("comment")),
          // A block and the fixtures hold lines and read nothing themselves.
          Map.entry("block", ordered("comment")),
          Map.entry("before", ordered("comment")),
          Map.entry("after", ordered("comment")),
          Map.entry("before_block", ordered("comment")),
          Map.entry("after_block", ordered("comment")),
          Map.entry("delimiter_block", ordered("comment")),
          Map.entry("before_line", ordered("comment")),
          Map.entry("after_line", ordered("comment")),
          Map.entry("delimiter_line", ordered("comment")));

  /** The tags that hold lines and read nothing themselves: a block and the fixtures. */
  private static final Set<String> LINE_HOLDERS =
      Set.of(
          "block",
          "before",
          "after",
          "before_block",
          "after_block",
          "delimiter_block",
          "before_line",
          "after_line",
          "delimiter_line");

  /**
   * Where an attribute written on the wrong tag belongs, or {@code null} for a misspelling.
   */
  private static String misplaced(String tag, String name) {
    if (LINE_HOLDERS.contains(tag)) {
      if ("if".equals(name)) {
        return "if= belongs on a <line>: <line if=\"…\">. This tag only holds the lines.";
      }
      if ("each".equals(name)) {
        return "each= belongs on a <line> or a <group> inside: <line each=\"…\">.";
      }
    }
    return MISPLACED.get(tag + ":" + name);
  }

  /** Where each construct belongs — the "put it in X" half of a placement complaint. */


  /**
   * Which generator types actually read a given attribute.
   *
   * <p>An attribute in {@code GEN_ATTRS} is spelled correctly for SOME generator; this says
   * whether it means anything for THIS one. Without it a {@code min=}/{@code max=} on a number
   * and a {@code range=} on anything but a date pass silently and are dropped.
   */
  /**
   * The output wrappers a generator type does NOT put its value through.
   *
   * <p>{@code running} and {@code stat} are resolved before the formatting layer runs — they
   * read a column that already exists and publish the number as it stands — so these sat on
   * them doing nothing while {@code check} called the config valid. Refused rather than
   * implemented: the interpolation filter runs where the value is PRINTED, so
   * {@code ${{Total|mask:x}}} works today.
   */
  /**
   * The same, for a date measured from another column — keyed on {@code of=}, not on a type.
   *
   * <p>{@code percent=} is here and not in the map below because the other three are numbers
   * and a quota over a derived number is a different argument; a date offset is a DATE, and a
   * quota over "row N plus seven days" would have to invent which rows get the offset and
   * which keep the original. Refused, like the rest.
   */
  private static final java.util.Set<String> OFFSET_WRAPPERS_NOT_READ =
      java.util.Set.of(
          "mask", "case", "missing", "missing_as", "missing_when", "repeat", "anomaly", "anomaly_factor",
          "percent");

  private static final Map<String, java.util.Set<String>> WRAPPERS_NOT_READ =
      Map.of(
          "running", java.util.Set.of("mask", "case", "missing", "missing_as", "missing_when", "repeat", "anomaly", "anomaly_factor"),
          "stat", java.util.Set.of("mask", "case", "missing", "missing_as", "missing_when", "repeat", "anomaly", "anomaly_factor"),
          // A formula is resolved in declaration order, before the formatting layer runs — the
          // position `running` and `stat` hold, so the same list. Each of these left the column
          // byte-identical to the plain run (mask= kept 483 as 483, repeat= produced one value)
          // while `check` called the config valid; the interpolation filter where the value is
          // PRINTED already does the job, so `${{Weight|mask:x}}` is the answer.
          "formula", java.util.Set.of("mask", "case", "missing", "missing_as", "missing_when", "repeat", "anomaly", "anomaly_factor"),
          // A pool reference hands the row a whole MEMBER from a table built before the run,
          // so there is no value of its own for the formatting layer to reach.
          "pool", java.util.Set.of("mask", "case", "missing", "missing_as", "missing_when", "repeat", "anomaly", "anomaly_factor", "percent"));

  private static final Map<String, java.util.Set<String>> ATTRIBUTE_OWNERS =
      Map.ofEntries(
          // A list to walk — or, on a date, a range walked instead of drawn.
          Map.entry("order", java.util.Set.of("text", "file", "date")),
          Map.entry("cycle", java.util.Set.of("text", "file", "date")),
          // How far each row moves. A counter's stride and a walked date range mean the same
          // thing in their own units, which is why they borrow one word.
          Map.entry("step", java.util.Set.of("date", "increment", "decrement")),
          Map.entry("weekdays", java.util.Set.of("date")),
          // The seasonal wave's highest row.
          Map.entry("peak_at", java.util.Set.of("timeseries")),
          // Where the characters come from.
          Map.entry("alphabet", java.util.Set.of("symbol")),
          // Only `pool` takes a filter: everywhere else there are no candidates to narrow, and
          // the row-level question is `if=`.
          Map.entry("filter", java.util.Set.of("pool")),
          // The external source and how to read it. `pattern` is here because a drawn curve is
          // loaded the same way — src="curve.svg", src="curve.png".
          Map.entry("src", java.util.Set.of("file", "http", "pattern")),
          Map.entry("column", java.util.Set.of("file")),
          Map.entry("header", java.util.Set.of("file")),
          Map.entry("delimiter", java.util.Set.of("file")),
          Map.entry("row", java.util.Set.of("file")),
          // The network generator's own knobs.
          Map.entry("in", java.util.Set.of("http")),
          Map.entry("on_error", java.util.Set.of("http")),
          Map.entry("timeout", java.util.Set.of("http")),
          Map.entry("secret", java.util.Set.of("http")),
          Map.entry("batch", java.util.Set.of("http")),
          Map.entry("parallel", java.util.Set.of("http")),
          // The drawn curve.
          Map.entry("points", java.util.Set.of("pattern")),
          Map.entry("upper", java.util.Set.of("pattern")),
          Map.entry("lower", java.util.Set.of("pattern")),
          Map.entry("y_range", java.util.Set.of("pattern")),
          Map.entry("fit", java.util.Set.of("pattern")),
          Map.entry("interp", java.util.Set.of("pattern")),
          Map.entry("spread", java.util.Set.of("pattern")),
          Map.entry("ink_threshold", java.util.Set.of("pattern")),
          // The synthetic series.
          Map.entry("base", java.util.Set.of("timeseries", "running")),
          // On a date, `of=` measures from a sibling instead of drawing, and `plus=` is the
          // distance.
          Map.entry("of", java.util.Set.of("running", "stat", "date")),
          Map.entry("plus", java.util.Set.of("date")),
          Map.entry("op", java.util.Set.of("stat")),
          Map.entry("reset", java.util.Set.of("running")),
          Map.entry("trend", java.util.Set.of("timeseries")),
          Map.entry("period", java.util.Set.of("timeseries")),
          Map.entry("amplitude", java.util.Set.of("timeseries")),
          Map.entry("noise", java.util.Set.of("timeseries")),
          Map.entry("noise_correlation", java.util.Set.of("timeseries")),
          // Zero-padding a numeric range.
          Map.entry("first_zero", java.util.Set.of("number")),
          // ── The date's own vocabulary ───────────────────────────────────────────────
          //
          // from=/to= are the trap that reopened this table. They are the natural words for a
          // numeric range, they are real attributes, and a number generator has never read
          // them: <gen type="number" from="1000" to="9999"/> produced 3 4 4 6 — four-digit ids
          // asked for, single digits produced, check calling the config valid.
          Map.entry("from", java.util.Set.of("date")),
          Map.entry("to", java.util.Set.of("date")),
          Map.entry("format", java.util.Set.of("date")),
          Map.entry("precision", java.util.Set.of("date")),
          // The birth window, read only where a birthday is drawn.
          Map.entry("oldest", java.util.Set.of("date")),
          Map.entry("youngest", java.util.Set.of("date")),
          // The language of month names, and which data packs an address is looked up in. Anywhere
          // else there is no text of the engine's own to translate.
          Map.entry("local", java.util.Set.of("date", "template")),
          // ── The shape of a drawn value ──────────────────────────────────────────────
          //
          // length= on a text or a regex is the second-most natural thing to write and does
          // nothing: a text walks the list you gave it, and a regex is as long as its pattern
          // says.
          Map.entry("length", java.util.Set.of("number", "symbol")),
          Map.entry("include", java.util.Set.of("number", "symbol")),
          Map.entry("exclude", java.util.Set.of("number", "symbol")),
          // How many places the answer is printed to. Four generators produce a number they may
          // have to round; the rest produce text, which has no places.
          Map.entry(
              "decimals",
              java.util.Set.of("number", "timeseries", "pattern", "stat", "formula", "file")),
          // How a file is READ, and how the distribution behind it is sampled.
          Map.entry("read", java.util.Set.of("file")),
          Map.entry("sample", java.util.Set.of("file")),
          // The shape of a repeat's LENGTHS — meaningless without `repeat=`, which the validator
          // checks separately.
          Map.entry(
              "lengths",
              java.util.Set.of(
                  "text", "number", "date", "regex", "advanced_regex", "symbol", "template",
                  "file", "formula")),
          // The expression a formula evaluates. Only `formula` — `if=` and `filter=` hold one
          // too, but those are wrappers every type takes, not this one's own parameter.
          Map.entry("expr", java.util.Set.of("formula")),
          Map.entry("distribution", java.util.Set.of("number")),
          // The ceiling on what an unbounded pattern may expand to.
          Map.entry("regex_max_length", java.util.Set.of("regex", "advanced_regex")),
          // How a drawing is read — as a curve or as a density.
          Map.entry("mode", java.util.Set.of("pattern")),
          // A share of the generator's own list: the values of a text, the lengths of a number.
          // The shares of a <mix> stand on the <mix> itself, so no other type has a use for it.
          Map.entry("percent", java.util.Set.of("number", "text")),
          Map.entry("range", java.util.Set.of("date", "template")));

  /**
   * Parameters of the named distributions. They shape the DRAW, so they mean nothing unless
   * {@code distribution=} asked for one — {@code min="10" max="20"} on a plain number is the trap
   * this catches. Gated on the attribute rather than on the type, because that is how the engine
   * reads them.
   */
  private static final java.util.Set<String> DISTRIBUTION_PARAMS =
      java.util.Set.of(
          "mean", "sd", "meanlog", "sdlog", "rate", "alpha", "xmin", "shape", "scale",
          "min", "max", "lambda", "beta", "s", "n");

  /**
   * The two template paths no pack backs, and the parameters each reads. A pack declares its own
   * parameters and is judged against the registry; these two would otherwise be checked by
   * nobody, and {@code oldst="30"} for {@code oldest} is the same silent failure {@code persent}
   * used to be.
   */
  private static final Map<String, java.util.Set<String>> BUILTIN_TEMPLATE_PARAMS =
      new LinkedHashMap<>();

  static {
    BUILTIN_TEMPLATE_PARAMS.put(
        "person.b_day", ordered("oldest", "youngest", "format", "precision"));
    BUILTIN_TEMPLATE_PARAMS.put("date.range", ordered("range", "format", "precision"));
  }

  /**
   * What any template takes regardless of which path it names — the wrappers the engine applies
   * around the produced value, in the reference's order.
   */
  private static final java.util.Set<String> TEMPLATE_COMMON_ATTRS =
      ordered(
          "name", "type", "value", "if", "comment", "case", "mask", "repeat", "separator",
          "accumulate", "distinct", "missing", "missing_as", "anomaly", "anomaly_factor",
          "anomaly_flag", "flag", "local", "count");

  private static final Map<String, String> PLACEMENT_HINTS =
      Map.of(
          "gen", "A <gen> lives inside a <sequence> (or a <case> of a <mix>/<switch>).",
          "mix",
          "A <mix> is a named env-level construct — declare it directly in <env> and use "
              + "${{Name}}.",
          "switch",
          "A <switch> is a named env-level construct — declare it directly in <env> and use "
              + "${{Name}}.",
          "case", "A <case> belongs inside a <mix> or a <switch>.",
          "map", "A <map> belongs inside a <switch>.",
          "default", "A <default> belongs inside a <switch>.",
          "line", "A <line> belongs inside a <block> (or a before/after fixture).",
          "group",
          "A <group> belongs inside a <block> or a fixture, around the <line>s it repeats.",
          "sequence", "A <sequence> belongs directly inside <env>.",
          // A <data> has no value of its own: it JOINS the value of the thing around it.
          // Written where there is nothing to join — straight into <tdc>, <env>, <block> or
          // <pool> — it rendered nothing and said nothing.
          "data",
          "A <data> joins the value of the <line>, <sequence> or <case> it sits in — on its "
              + "own there is nothing for it to join.");

  /** The four that ask whether a column IS a value — the only ones a list of values can judge. */
  private static final List<String> EQUALITY_OPERATORS = List.of("==", "!=", "===", "!==");

  /** The binary operators the evaluator implements. Anything else is refused, not ignored. */
  private static final List<String> SUPPORTED_BINARY_OPERATORS =
      // `%` is EUCLIDEAN, matching <mod>: -3 % 2 is 1 here and -1 in Java's own %.
      List.of(
          "==", "!=", "===", "!==", "<", ">", "<=", ">=", "&&", "||", "+", "-", "*", "/", "%",
          // Set membership: `Country in [US, CA, MX]`.
          "in");

  /**
   * What an {@code if=} may call: the name, then the smallest and largest argument count
   * ({@code Integer.MAX_VALUE} for variadic).
   *
   * <p>The exact ones are built from comparisons and the arithmetic IEEE-754 pins down. The
   * transcendental ones are computed by TDC itself ({@code mathx.TdcMath}) rather than by the host
   * libm, which is what keeps five implementations on one double.
   */
  private static final Map<String, int[]> EXPR_FUNCTIONS =
      Map.ofEntries(
          Map.entry("abs", new int[] {1, 1}),
          Map.entry("acos", new int[] {1, 1}),
          Map.entry("beta", new int[] {2, 2}),
          Map.entry("degrees", new int[] {1, 1}),
          Map.entry("digamma", new int[] {1, 1}),
          Map.entry("radians", new int[] {1, 1}),
          Map.entry("zeta", new int[] {1, 1}),
          Map.entry("erf", new int[] {1, 1}),
          Map.entry("erfc", new int[] {1, 1}),
          Map.entry("gamma", new int[] {1, 1}),
          Map.entry("lgamma", new int[] {1, 1}),
          Map.entry("acosh", new int[] {1, 1}),
          Map.entry("asinh", new int[] {1, 1}),
          Map.entry("atanh", new int[] {1, 1}),
          Map.entry("expm1", new int[] {1, 1}),
          Map.entry("gauss", new int[] {3, 3}),
          Map.entry("hash", new int[] {2, 2}),
          Map.entry("noise", new int[] {3, 3}),
          Map.entry("clamp", new int[] {3, 3}),
          Map.entry("lerp", new int[] {3, 3}),
          Map.entry("prev", new int[] {2, 2}),
          Map.entry("hypot", new int[] {2, 2}),
          Map.entry("log1p", new int[] {1, 1}),
          Map.entry("log2", new int[] {1, 1}),
          Map.entry("sign", new int[] {1, 1}),
          Map.entry("asin", new int[] {1, 1}),
          Map.entry("atan", new int[] {1, 1}),
          Map.entry("atan2", new int[] {2, 2}),
          Map.entry("cbrt", new int[] {1, 1}),
          Map.entry("ceil", new int[] {1, 1}),
          Map.entry("contains", new int[] {2, 2}),
          Map.entry("cos", new int[] {1, 1}),
          Map.entry("cosh", new int[] {1, 1}),
          Map.entry("ends_with", new int[] {2, 2}),
          Map.entry("exp", new int[] {1, 1}),
          Map.entry("floor", new int[] {1, 1}),
          Map.entry("is_empty", new int[] {1, 1}),
          Map.entry("len", new int[] {1, 1}),
          Map.entry("log", new int[] {1, 1}),
          Map.entry("log10", new int[] {1, 1}),
          Map.entry("lower", new int[] {1, 1}),
          Map.entry("max", new int[] {1, Integer.MAX_VALUE}),
          Map.entry("min", new int[] {1, Integer.MAX_VALUE}),
          Map.entry("pow", new int[] {2, 2}),
          Map.entry("round", new int[] {1, 1}),
          Map.entry("sin", new int[] {1, 1}),
          Map.entry("sinh", new int[] {1, 1}),
          Map.entry("sqrt", new int[] {1, 1}),
          Map.entry("starts_with", new int[] {2, 2}),
          Map.entry("tan", new int[] {1, 1}),
          Map.entry("tanh", new int[] {1, 1}),
          Map.entry("trunc", new int[] {1, 1}),
          Map.entry("upper", new int[] {1, 1}),
          Map.entry("at", new int[] {2, 2}),
          Map.entry("count", new int[] {1, 1}),
          Map.entry("join", new int[] {2, 2}),
          Map.entry("mean", new int[] {1, 1}),
          Map.entry("median", new int[] {1, 1}),
          Map.entry("split", new int[] {2, 2}),
          Map.entry("stddev", new int[] {1, 1}),
          Map.entry("sum", new int[] {1, 1}));

  private static final List<String> EXPR_FUNCTION_NAMES =
      List.of(
          "abs", "acos", "acosh", "asin", "asinh", "at", "atan", "atan2", "atanh", "beta",
          "cbrt", "ceil", "contains", "cos", "cosh", "count", "degrees", "digamma", "ends_with",
          "clamp", "erf", "erfc", "exp", "expm1", "floor", "gamma", "gauss", "hash", "hypot",
          "noise",
          "is_empty",
          "join", "len", "lerp", "prev",
          "lgamma", "log", "log10", "log1p", "log2", "lower", "max", "mean", "median", "min",
          "pow", "radians", "round", "sign", "sin", "sinh", "split", "sqrt", "starts_with",
          "stddev", "sum", "tan", "tanh", "trunc", "upper", "zeta");

  /**
   * Not available, and not typos either. Someone writing {@code besselj(_count)} knows what they
   * meant, and "did you mean beta?" is worse than saying nothing. What is left is the mathematics
   * a data generator has no business carrying.
   *
   * <p>Every name here has to be built and pinned to its bits in five languages before it can be
   * offered, which is the only thing keeping it on this list.
   */
  private static final List<String> PLANNED_EXPR_FUNCTIONS =
      List.of("airy", "besselj", "bessely", "elliptic_e", "elliptic_k", "polygamma");

  /**
   * The functions that hand back a list. {@code at} reads one, and nothing else does today; when a
   * second joins, it goes here and the check stays put.
   */
  private static final List<String> LIST_RETURNING_FUNCTIONS = List.of("split");

  private static final List<String> SUPPORTED_UNARY_OPERATORS = List.of("!", "-", "+");

  /** What may sit directly inside {@code <env>}. */
  private static final Set<String> ENV_CHILDREN =
      ordered(
          "sequence", "mix", "switch", "pool", "uniq", "distinct", "assert", "before", "after",
          "before_block", "after_block", "delimiter_block", "before_line", "after_line",
          "delimiter_line");

  /**
   * What an {@code <env>}-level {@code <uniq>} / {@code <distinct>} may wrap.
   *
   * <p>Inside a {@code <sequence>} those two group the FIELDS of one record; at {@code <env>}
   * level they group whole COLUMNS, so their members are declarations. There was no list here
   * at all, which meant an invented tag inside a group was accepted in silence while the
   * reference refused it — measured with {@code <banana/>}: TDC010 in TypeScript, nothing in
   * the four ports.
   */
  private static final Set<String> ENV_GROUP_CHILDREN = Set.of("sequence", "mix", "switch");

  /** Everything a {@code <gen>} may carry, whatever its type. */
  /**
   * Everything a {@code <gen>} may carry, whatever its type.
   *
   * <p>Eight names are deliberately ABSENT: {@code seed}, {@code engine}, {@code version} and
   * {@code inject} belong to {@code <env>} or {@code <tdc>}, {@code uniq} to {@code <sequence>},
   * {@code is} to {@code <case>}, {@code on} to {@code <switch>}, {@code v} to {@code <tdc>}. This
   * was one flat union of every attribute name in the language, so writing any of them on a
   * {@code <gen>} passed in silence here while the reference refused it.
   */
  /**
   * A list of allowed names, truncated the way the reference truncates every long one.
   *
   * <p>Six then "… (N more)". Printed in full, a fifteen-name list buries the one the reader is
   * scanning for, and each implementation cut it at a different place — or not at all.
   */
  /**
   * The locales that ship this path, sorted — what the refusal offers instead of guessing.
   * "The `en` pack ships it" was true and narrow: a path may live in eighty-six locales, and
   * naming one told a reader to write local="en" when the locale they wanted was there all along.
   */
  private static List<String> localesHaving(
      io.github.nickliapin.tdc.packs.DataPacks packs, String path) {
    if (packs == null) {
      return List.of();
    }
    java.util.TreeSet<String> found = new java.util.TreeSet<>();
    for (String address : packs.addressList()) {
      int dot = address.indexOf('.');
      if (dot > 0 && address.substring(dot + 1).equals(path)) {
        found.add(address.substring(0, dot));
      }
    }
    return new ArrayList<>(found);
  }

  /**
   * Whether a template path is one a config may write: a builtin generator, a canonical shape, a
   * hard pack address, or a soft shape some {@code <locale>.<path>} ships.
   */
  private static boolean templatePathKnown(String path, java.util.Set<String> addresses) {
    if (TemplatePaths.BUILTIN.contains(path) || TemplatePaths.CANONICAL.contains(path)
        || addresses.contains(path)) {
      return true;
    }
    for (String address : addresses) {
      int dot = address.indexOf('.');
      if (dot > 0 && address.substring(dot + 1).equals(path)) {
        return true;
      }
    }
    return false;
  }

  /**
   * Every path a config may legally write, given the packs: the canonical shapes, then each
   * address and its locale-free shape.
   */
  private static List<String> candidateTemplatePaths(java.util.Set<String> addresses) {
    java.util.LinkedHashSet<String> out = new java.util.LinkedHashSet<>(TemplatePaths.CANONICAL);
    for (String address : addresses) {
      out.add(address);
      int dot = address.indexOf('.');
      if (dot > 0) {
        out.add(address.substring(dot + 1));
      }
    }
    return new ArrayList<>(out);
  }

  private static String candidates(java.util.Collection<String> names) {
    return candidates(new java.util.TreeSet<>(names), 6);
  }

  /** The generators that read an attribute, each the way a config writes it. */
  private static String generators(java.util.Collection<String> types) {
    return candidates(types.stream().map(type -> "type=\"" + type + '"').toList());
  }

  /**
   * The same, cut at a caller-chosen length and in the order GIVEN.
   *
   * <p>Sorting is right for a set of tag names and wrong for a list whose order is the answer:
   * the alphabets read general-first, and sorted they would open with {@code arabic.letters} on
   * a list the refusal then cuts at eight.
   */
  private static String candidates(java.util.Collection<String> names, int most) {
    List<String> all = new ArrayList<>(names);
    if (all.size() <= most) {
      return String.join(", ", all);
    }
    return String.join(", ", all.subList(0, most)) + ", … (" + (all.size() - most) + " more)";
  }

  /**
   * Attributes whose refusal has a SENTENCE of its own, keyed {@code tag:attribute}.
   *
   * <p>The generic complaint — check the spelling — is right about a typo and useless about a
   * word written in the wrong place, which is what these are. {@code count=} on a {@code <gen>}
   * is not a misspelling of anything; it is {@code <env count=>} or {@code repeat=}, and saying
   * so is the difference between a reader fixing it and a reader hunting for a spelling that was
   * never wrong.
   */
  private static final Map<String, String> MISPLACED =
      Map.of(
          "gen:parent",
              "parent= selects which rows a whole <sequence> or <mix> builds on; move it there."
                  + " A <gen> inside one is already filtered by it.",
          // Not a misplacement but the same failure: a word readers reach for that the language
          // spells differently. The nearest accepted string to `phase` is `case`, which sends
          // someone shifting a seasonal wave off to look at branching.
          "gen:phase",
              "A seasonal wave is shifted with peak_at=, which names the ROW the wave peaks on,"
                  + " counted from 0, rather than an angle: peak_at=\"181\" over period=\"365\""
                  + " puts the peak at the first of July.",
          // `count` belongs to <env> (rows in the run) and to <pool> (members in the table). On
          // a <gen> nothing reads it, and it looks exactly like a way to ask for several values
          // — which is `repeat=`.
          "gen:count",
              "count= is the size of the run on <env> and the size of the table on <pool>. For"
                  + " several values in ONE row use repeat=.",
          // `flag` names the ground-truth column of a <mix>. The nearest thing on a <gen> is
          // anomaly_flag=, and someone reaching for `flag` there wants it.
          "gen:flag",
              "flag= names the branch-recording column of a <mix>. The <gen> equivalent is"
                  + " anomaly_flag=, which records which rows were made outliers.",
          "switch:percent",
              "percent= splits rows between the branches of a <mix>. A <switch> chooses its case"
                  + " from the value of on=, so there is nothing here to split.");

  /** The generic complaint, for an attribute with no sentence of its own. */
  private static final String UNKNOWN_GEN_ATTR =
      "Check the spelling, or see the attributes reference for what a generator takes.";

  private static final Set<String> GEN_ATTRS =
      ordered(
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
          "alpha", "xmin", "shape", "scale", "min", "max", "lambda", "beta", "s", "n");

  private static final Set<String> GEN_TYPES =
      Set.of(
          "text", "file", "template", "number", "regex", "advanced_regex", "symbol", "date",
          "increment", "decrement", "timeseries", "pattern", "http", "pool", "running",
          "stat", "formula");

  /** The document versions this runtime understands. */
  private static final String SUPPORTED_VERSION = "0.1.0";

  private final List<Diagnostic> diagnostics = new ArrayList<>();
  private final java.nio.file.Path baseDir;
  private final io.github.nickliapin.tdc.packs.DataPacks packs;
  private int documentRegexMaxLength = RegexGen.DEFAULT_MAX_LENGTH;
  private String locale;

  /** The locale the caller asked for, which the config's own does not change. */
  private final String localeOverride;

  /**
   * The run length from {@code <env count="…">}. Needed by checks whose answer depends on SIZE
   * rather than shape — a {@code uniq} column costs nothing at a hundred rows and gigabytes at ten
   * million.
   */
  private long envCount = 0;

  /**
   * {@code --count}, when the caller has one.
   *
   * <p>Several warnings are arithmetic over the count — a share that rounds to less than one
   * record, a {@code uniq} column too wide to hold — and one computed over the declared value
   * while the run uses another is describing a run that is not happening.
   */
  private Long countOverride;
  /** Every sequence name the config declares — what an interpolation may refer to. */
  private final Set<String> declaredNames = new LinkedHashSet<>();
  /** Those of them that produce a list, which is what each= may walk. */
  private final Set<String> repeatingNames = new LinkedHashSet<>();

  /**
   * Every {@code <gen>} carrying a {@code row=}. A link is checked once the
   * whole {@code <env>} has been walked because its members are free to live in different
   * sequences — which is exactly the case a per-sequence check misses.
   */
  private final List<RowLinks.Member> rowLinkGens = new ArrayList<>();

  /**
   * {@code <env inject="…">} names a marker other than <code>${{%}}</code>: a <code>${{…}}</code>
   * in a {@code <data>} is then text to print, and nothing in it is a name to look up.
   */
  private boolean customInject;

  /** Per pool, those of its members that draw a member of another pool. */
  private final Map<String, Set<String>> memberReferences = new java.util.HashMap<>();

  /**
   * Of the declared names, the compounds: every {@code <gen>} named, so the sequence is a group of
   * fields and produces no value of its own — which is what {@code parent=} filters on.
   */
  private final Set<String> valuelessNames = new LinkedHashSet<>();

  /** Sequence names declared at the top level — a pool's members are NOT among them. */
  private final Set<String> envNames = new LinkedHashSet<>();

  /**
   * The names declared BEFORE the one being walked, in the reference's one list: walk order, a
   * compound's fields and flags before its own name, a pool's members as {@code P.m} only. What
   * of=, expr= and a build condition may read, and what every "Declared above" hint prints.
   */
  private List<String> declaredOrder = new ArrayList<>();

  /**
   * The sequence whose gens are being walked, or null outside one.
   *
   * <p>Only {@code prev()} needs it: a column reading its OWN past is the point of the function,
   * and its own name is not "declared above" itself.
   */
  private String currentSequence;

  /** Field names per pool, gathered before the members are walked. */
  private final Map<String, List<String>> poolFields = new LinkedHashMap<>();

  /** Of those fields, the ones whose value list the config writes down — see TDC225. */
  private final Map<String, Map<String, List<String>>> poolFieldValues = new LinkedHashMap<>();

  /** Every pool a {@code <gen type="pool">} names, gathered before the walk — see TDC231. */
  private final Set<String> poolsRead = new LinkedHashSet<>();

  /** The pools a {@code <line each="Pool">} prints, read as surely as a reference reads one. */
  private Set<String> eachPools = Set.of();

  /** Every list by the path {@code ${{…}}} names it with, and its separator — TDC312. */
  private Map<String, String> listSeparators = Map.of();

  /**
   * The names the {@code <line>} being checked publishes — a walked pool's fields and the walked
   * name's positions — and, while a deferred condition is checked, the names its line gave it.
   * Both are whole paths whose root need not be a sequence: {@code Doctors.dept.id}.
   */
  private Set<String> lineNames = Set.of();

  private Set<String> expressionExtra = Set.of();

  /**
   * The pools built inside the run rather than before it — again for every row ({@code
   * per="row"}) or once per group of rows ({@code per="Day"}, {@code renew=}) — by name: every
   * field, and the ones that can be a list on one member — gathered before the walk so every check
   * sees them.
   */
  private final Map<String, RowPoolInfo> rowPools = new LinkedHashMap<>();

  /**
   * A per-row pool as the row sees it: its fields, those that can be a list, and whether a GROUP
   * of rows shares one table ({@code per="Day"}, {@code renew=}) rather than each row having its
   * own. A group pool may be drawn from by a {@code <gen type="pool">} below it, and has {@code
   * _renewed}.
   */
  private record RowPoolInfo(List<String> fields, Set<String> listFields, boolean group) {}

  /**
   * Names that are lists — whatever a {@code repeat=} made whole (see {@link ListNames}), and a
   * per-row pool's fields. The list functions read their elements, so {@code at(Prices, 0)} is a
   * question with an answer rather than TDC260.
   */
  private final Set<String> listColumns = new LinkedHashSet<>();

  /** The columns that print dates, and whether they can be compared (TDC344). */
  private Ordering ordering = new Ordering();

  /**
   * The lists a gen of the rows, or of the pool the walk is inside, can name: a date is measured
   * from one cell, so {@code of=} on any of these is refused.
   */
  private Set<String> listsInReach = Set.of();

  /** For each per-row pool, the row's names declared above it — snapshotted where it stands. */
  private final Map<String, List<String>> rowPoolColumns = new LinkedHashMap<>();

  /** The per-row pool whose members the walk is in, between its two places in the walk. */
  private TDCParser.OpenCloseElementContext openRowPool;

  /** Sequences that draw a whole member: {@code Ref.field} is readable, {@code Ref} is not. */
  private final Set<String> poolReferences = new LinkedHashSet<>();

  /** The member declarations of every pool, by identity — they are scoped to their pool. */
  private final Set<TDCParser.OpenCloseElementContext> poolMemberNodes =
      java.util.Collections.newSetFromMap(new java.util.IdentityHashMap<>());

  /**
   * Sequences whose produced values are plainly the list in their {@code value=}.
   *
   * <p>Which is what lets {@code if="Gender.Mail"} be caught: the dot on a plain sequence asks
   * about a VALUE, and here the values are known. Only recorded where nothing rewrites them — see
   * {@link #finiteTextValues}.
   */
  private final Map<String, List<String>> finiteValues = new LinkedHashMap<>();
  /**
   * The same, for what a sequence DRAWS before {@code case=} or {@code mask=} reshapes the cell.
   * {@code parent="Kind.alpha"} is a question about the draw.
   */
  private final Map<String, List<String>> drawnValues = new LinkedHashMap<>();

  /**
   * What the walk knows of the names so far: which are records, which values they take.
   *
   * <p>It is kept under the name, and a pool's names are its own. Past the pool, {@code color}
   * drawn from "red,blue" inside it refused {@code parent="color.3"} on the run's own {@code
   * color}, a number.
   */
  private record NameFacts(
      Set<String> records,
      Set<String> references,
      Map<String, List<String>> finite,
      Map<String, List<String>> drawn) {
    static final NameFacts NONE = new NameFacts(Set.of(), Set.of(), Map.of(), Map.of());
  }

  private NameFacts knownNames() {
    return new NameFacts(
        new LinkedHashSet<>(valuelessNames),
        new LinkedHashSet<>(poolReferences),
        new LinkedHashMap<>(finiteValues),
        new LinkedHashMap<>(drawnValues));
  }

  /** Puts {@link NameFacts} in force, as a pool begins and when it ends. */
  private void knowNames(NameFacts facts) {
    valuelessNames.clear();
    valuelessNames.addAll(facts.records());
    poolReferences.clear();
    poolReferences.addAll(facts.references());
    finiteValues.clear();
    finiteValues.putAll(facts.finite());
    drawnValues.clear();
    drawnValues.putAll(facts.drawn());
  }

  /**
   * Every {@code if=} seen, where its complaint belongs in the report, and whether the builtins of
   * an {@code each=} line are in scope.
   *
   * <p>The names cannot be checked as the walk passes: an expression may name a sequence declared
   * BELOW it, and the run resolves that happily, so checking mid-walk would invent errors on
   * configs that work.
   */
  private record Pending(
      int at,
      String expression,
      int line,
      int column,
      boolean each,
      List<String> scope,
      String extra,
      List<String> declaredAbove,
      Set<String> published,
      Set<String> withheld,
      String attribute,
      Set<String> records,
      String rowPool) {}

  /**
   * The names a deferred expression may see, where they are NOT the run's.
   *
   * <p>A {@code <pool>} member reads its own pool and nothing else: the table is built before any
   * row exists, so a condition naming an env column is constant-false on every member. Null is
   * every expression outside a pool.
   */
  private List<String> exprScope = null;

  /**
   * The records a pool's members may read, for the expressions put aside inside it; filled when the
   * walk leaves the pool, so that a condition on a member below is told so.
   */
  private Set<String> poolRecords = new LinkedHashSet<>();

  private Set<String> recordsInScope() {
    return exprScope == null ? null : poolRecords;
  }

  /** The pools built in the row that read every column above them, and not the key of a group. */
  private final Set<String> rowReadingPools = new java.util.HashSet<>();

  /** The pool being walked, when it is one of those; null otherwise. */
  private String rowPoolHere() {
    String pool = walkedPool == null ? null : poolNameOf(walkedPool);
    return rowReadingPools.contains(pool) ? pool : null;
  }

  /**
   * The columns of the run a member of a pool built in the row cannot see, as they are declared
   * below the pool: named so, and not as names nobody declared.
   */
  private Set<String> belowPool = Set.of();

  /** Which of the names not built yet the expression being checked was told about: once each. */
  private final Set<String> toldNotBuilt = new java.util.HashSet<>();

  /**
   * The names declared ABOVE the expression being walked, when it is a condition that decides a
   * column while that column is BUILT — {@code <gen if=>} and {@code missing_when=}.
   *
   * <p>Naming a column declared below it was answered differently by the two engines, and both
   * answers were defensible: the in-memory engine has not built that column yet, so the condition
   * is constant-false, while the lazy registry builds it on demand and the condition resolves for
   * real. Measured over five rows from one seed, so the config is refused instead (TDC308) — the
   * rule {@code <switch on=>} has always enforced. Null is a condition read once the row is
   * finished ({@code <data if=>}, {@code <line if=>}, {@code <assert that=>}), where any column
   * may be named.
   */
  private List<String> declaredAbove = null;

  /** The one name the language provides for the expression being checked: {@code _value}. */
  private String expressionBuiltin = null;

  /** Which pool each member belongs to: a filter written on one reads that pool's fields. */
  private final Map<TDCParser.OpenCloseElementContext, String> poolMemberPool =
      new LinkedHashMap<>();

  private final Map<TDCParser.OpenCloseElementContext, List<String>> poolMemberScope =
      new java.util.IdentityHashMap<>();

  /** The same lists by pool: filled when the walk leaves the pool, every name known. */
  private final Map<TDCParser.OpenCloseElementContext, List<String>> poolScopes =
      new java.util.IdentityHashMap<>();

  /** The {@code <pool>} element each member stands in, by identity — where its names end. */
  private final Map<TDCParser.OpenCloseElementContext, TDCParser.OpenCloseElementContext>
      poolMemberOwner = new java.util.IdentityHashMap<>();

  /**
   * The field names already declared for the sequence being walked — a second {@code <gen>} of
   * the same name is TDC111 and is neither checked nor declared again, as in the reference.
   */
  private final Set<String> walkedFields = new java.util.HashSet<>();

  /**
   * The fields of the body being walked, declared once all of them are checked: the fields of one
   * record are built together, so none of them is above another.
   */
  private final List<String> fieldsRead = new ArrayList<>();

  /** Each member's pool size, for what a uniq column INSIDE a pool costs; absent if malformed. */
  private final Map<TDCParser.OpenCloseElementContext, Long> poolMemberSize =
      new java.util.IdentityHashMap<>();

  /**
   * Put an expression aside, together with the names it will be checked against.
   *
   * <p>The scope is taken HERE rather than at the end: by then a pool's members have left the
   * walk, and checking one of their conditions against the run's names got it wrong in both
   * directions — a sibling field read as undeclared, and an env column read as fine.
   */
  private void deferExpression(String expression, int line, int column, String attribute) {
    pendingExpressions.add(
        new Pending(
            diagnostics.size(), expression, line, column, false, exprScope, null, null, Set.of(),
            Set.of(), attribute, recordsInScope(), rowPoolHere()));
  }

  /**
   * The same, for a condition on an {@code each} line, with the names that line publishes and the
   * ones it holds back — see {@link #expressionWithheld}.
   */
  private void deferLineExpression(
      String expression,
      int line,
      int column,
      boolean each,
      Set<String> published,
      Set<String> withheld) {
    pendingExpressions.add(
        new Pending(
            diagnostics.size(), expression, line, column, each, exprScope, null, null, published,
            withheld, "if", recordsInScope(), rowPoolHere()));
  }

  /**
   * The same, for a condition that decides a column while that column is BUILT.
   *
   * <p>It carries the names declared above it, because those are the only ones it can read — see
   * {@link #declaredAbove} for the two answers the engines gave before this existed. Snapshotted
   * rather than read at the end: {@code declaredOrder} keeps growing, and this sequence's own
   * name is not on it yet, which is exactly the line the rule draws.
   *
   * <p>{@code extra} is ONE name the language provides for this expression alone. {@code
   * missing_when=} is the only caller: {@code _value} is the value being hidden, and it is a
   * builtin there and nowhere else. Adding it to the run's names outright would have made {@code
   * if="_value > 5"} pass {@code check} and then read as a bare word at run time.
   */
  private void deferBuildCondition(
      String expression, int line, int column, String extra, String attribute) {
    // The one list, as the walk has it here: in a pool, its own members above this one and the
    // columns of the row it may read.
    List<String> above = new ArrayList<>(declaredOrder);
    pendingExpressions.add(
        new Pending(
            diagnostics.size(),
            expression,
            line,
            column,
            false,
            exprScope,
            extra,
            above,
            Set.of(),
            Set.of(),
            attribute,
            recordsInScope(),
            rowPoolHere()));
  }

  private final List<Pending> pendingExpressions = new ArrayList<>();

  /**
   * Every {@code <data>} written inside a {@code <case>}, held back until every name is known: only
   * then is a name declared BELOW the case told apart from one nobody declared.
   */
  private record PendingData(
      int at, String text, int line, int column, ReadAbove.Scope scope) {}

  private final List<PendingData> pendingCaseData = new ArrayList<>();

  /**
   * A question about a {@code filter=} that waits for the names, and where its complaint belongs in
   * the report.
   *
   * <p>Held back for the same reason an {@code if=} is: which of the names in it are columns, and
   * what those columns draw, is known once the walk is done. {@code decide} answers null when there
   * is nothing to complain about.
   */
  private record PendingFilter(int at, Supplier<Diagnostic> decide) {}

  private final List<PendingFilter> pendingFilters = new ArrayList<>();

  private static final java.util.regex.Pattern INTERPOLATION =
      java.util.regex.Pattern.compile("\\$\\{\\{([^}]+)}}");

  /** {@code Pool.field} in a {@code filter=} — the qualified form that says what it means. */
  private static final java.util.regex.Pattern QUALIFIED_NAME =
      java.util.regex.Pattern.compile("([A-Za-z_][A-Za-z0-9_]*)\\.([A-Za-z_][A-Za-z0-9_]*)");

  private static final java.util.regex.Pattern PLAIN_NAME =
      java.util.regex.Pattern.compile("[A-Za-z_][A-Za-z0-9_]*");

  private Validator(
      java.nio.file.Path baseDir,
      io.github.nickliapin.tdc.packs.DataPacks packs,
      Long countOverride,
      String locale,
      String defaultLocale) {
    this.baseDir = baseDir;
    this.packs = packs;
    this.countOverride = countOverride;
    this.localeOverride = locale;
    this.locale = locale != null ? locale : defaultLocale != null ? defaultLocale : "en";
  }

  public static List<Diagnostic> validate(TDCParser.DocumentContext document) {
    return validate(document, null, null);
  }

  /**
   * @param baseDir where a relative {@code src=} resolves from — the config file's own folder.
   */
  public static List<Diagnostic> validate(
      TDCParser.DocumentContext document,
      java.nio.file.Path baseDir,
      io.github.nickliapin.tdc.packs.DataPacks packs) {
    return validate(document, baseDir, packs, null);
  }

  /**
   * The same, plus the row count the run will ACTUALLY use when {@code --count} overrides the
   * one in {@code <env>}.
   */
  public static List<Diagnostic> validate(
      TDCParser.DocumentContext document,
      java.nio.file.Path baseDir,
      io.github.nickliapin.tdc.packs.DataPacks packs,
      Long count) {
    return validate(document, baseDir, packs, count, null, null);
  }

  /**
   * The same, plus the locale the run will use.
   *
   * @param locale the locale the CALLER asked for — {@code --locale}, or the option of that name —
   *     which the run takes instead of {@code <env local="…">}. Without it a config was checked
   *     against one language and rendered in another: refused for a name list the run would never
   *     open, or passed and then stopped at the first row.
   * @param defaultLocale the project's own, from {@code tdcv2.config.json}, for a config that names
   *     none
   */
  public static List<Diagnostic> validate(
      TDCParser.DocumentContext document,
      java.nio.file.Path baseDir,
      io.github.nickliapin.tdc.packs.DataPacks packs,
      Long count,
      String locale,
      String defaultLocale) {
    Validator v = new Validator(baseDir, packs, count, locale, defaultLocale);
    v.run(document);
    List<Diagnostic> found = new java.util.ArrayList<>(v.diagnostics);
    // What is wrong with the pack folders themselves: a file the scan read and could not place.
    if (packs != null) {
      found.addAll(packs.headerWarnings());
    }
    return List.copyOf(found);
  }


  /** The folders a file source may name. Absent packs mean none were configured. */
  private java.util.List<java.nio.file.Path> dataRoots() {
    return packs == null ? java.util.List.of() : packs.dataRoots();
  }

  private void run(TDCParser.DocumentContext document) {
    TDCParser.OpenCloseElementContext tdc = findElement(document, "tdc");
    if (tdc == null) {
      error("TDC001", "document has no <tdc> root element",
          "Wrap your configuration in a single <tdc>…</tdc> root tag.", 1, 0);
      return;
    }

    checkVersion(tdc);
    checkRegexMaxLength(tdc);
    try {
      documentRegexMaxLength = RegexGen.parseMaxLength(attributes(tdc.attr()).get("regex_max_length"));
    } catch (RuntimeException e) {
      documentRegexMaxLength = RegexGen.DEFAULT_MAX_LENGTH;
    }

    checkOneTdc(document, tdc);
    checkOneEnvOneBlock(tdc);
    TDCParser.OpenCloseElementContext env = findElement(tdc.content(), "env");
    TDCParser.OpenCloseElementContext block = findElement(tdc.content(), "block");
    if (block == null) {
      error("TDC002", "<tdc> has no <block> child — nothing to render",
          "<block> describes the layout of each generated card. Add a <block>…</block> inside <tdc>.",
          line(tdc), column(tdc));
    }

    checkTdcChildren(tdc);
    // One pass over the whole document, before the walk: an attribute the engine never reads is
    // a silent no-op, and a near-miss spelling produces plausible, wrong data. A pass of its own
    // rather than a call at each place the walk visits, because a tag reached by a path nobody
    // thought to hook would keep its silence — and because the reference reports them first.
    checkAllUnknownAttrs(tdc.content().element(), false);
    checkClosedTagAttrs("tdc", tdc.attr(), line(tdc), column(tdc));
    checkEnvEngine(env);
    // Printed anywhere in the output: a lookup table printed once in <before> is read too.
    Set<String> printed = new LinkedHashSet<>(JsonLists.eachPools(block));
    if (env != null && env.content() != null) {
      for (TDCParser.ElementContext child : env.content().element()) {
        TDCParser.OpenCloseElementContext fixture = child.openCloseElement();
        if (fixture != null && FIXTURE_TAG_NAMES.contains(fixture.name.getText())) {
          printed.addAll(JsonLists.eachPools(fixture));
        }
      }
    }
    eachPools = printed;
    listSeparators = JsonLists.separators(env);
    if (env != null) {
      checkEnv(env);
      checkFixtures(env);
    }
    if (block != null) {
      checkBlock(block);
    }

    // Two second passes, pools before expressions. Both splice their complaints back at the
    // position the attribute was found, so the report still reads top to bottom; running the pool
    // pass first is what makes the two independent — an expression's recorded position is
    // relative to the walk, and re-splicing it after another pass has inserted would need that
    // pass's shifts as well.
    runPendingFilters();

    // Now that every name is known, the expressions can be checked — and each complaint goes back
    // where its attribute was, so the report stays in source order.
    List<Pending> pending = new ArrayList<>(pendingExpressions);
    pendingExpressions.clear();
    int shift = 0;
    for (Pending item : pending) {
      int before = diagnostics.size();
      belowPool =
          item.rowPool() == null
              ? Set.of()
              : new java.util.HashSet<>(ReadAbove.columnsBeside(item.rowPool(), declaredOrder));
      if (item.scope() == null) {
        checkDeferred(item);
      } else {
        // A pool member's names are its own, and so are the records among them. What a column of
        // the run produces is a question about the run.
        NameFacts run = knownNames();
        knowNames(new NameFacts(item.records(), Set.of(), Map.of(), Map.of()));
        withNames(
            new ReadAbove.Scope(List.of(), item.scope(), Set.of(), null),
            () -> checkDeferred(item));
        knowNames(run);
      }
      belowPool = Set.of();
      List<Diagnostic> found = new ArrayList<>(diagnostics.subList(before, diagnostics.size()));
      diagnostics.subList(before, diagnostics.size()).clear();
      for (int i = 0; i < found.size(); i++) {
        diagnostics.add(item.at() + shift + i, found.get(i));
      }
      shift += found.size();
    }

    runPendingCaseData();

    // Last, over the whole document in order: an entity prints the same wherever a <data>
    // stands, so the pass does not care where that is.
    checkDataEntities(tdc);

    // Asked of a config that is right in every other way: it reads the columns as the run does.
    if (env != null && !Diagnostic.hasErrors(diagnostics)) {
      checkUniqGroupsFit(document, env);
      String inject =
          attributes(env.attr()).getOrDefault("inject", ConfigBuilder.DEFAULT_INJECT);
      for (DistinctGroups.Problem p : DistinctGroups.check(env, inject)) {
        warn("TDC345", p.message(), p.hint(), line(p.group()), column(p.group()));
      }
    }
  }

  /** One put-aside expression, with the names of its place already in force. */
  private void checkDeferred(Pending item) {
    boolean added = item.extra() != null && declaredNames.add(item.extra());
    // `extra` is provided by the language rather than declared, so it is never "below" — and
    // never listed as declared.
    declaredAbove = item.declaredAbove();
    expressionBuiltin = item.extra();
    // What the line publishes joins the run's names for this one expression.
    List<String> published = new ArrayList<>();
    for (String name : item.published()) {
      if (declaredNames.add(name)) {
        published.add(name);
      }
    }
    expressionExtra = item.published();
    expressionWithheld = item.withheld();
    checkExpressionNames(
        item.expression(),
        item.each(),
        new ExprReads.Site(item.attribute(), item.line(), item.column()));
    expressionExtra = Set.of();
    expressionWithheld = Set.of();
    published.forEach(declaredNames::remove);
    declaredAbove = null;
    expressionBuiltin = null;
    if (added) {
      declaredNames.remove(item.extra());
    }
  }

  /** The code a run takes back — see {@link #checkEnv}; {@code check} is where it is shown. */
  public static final String NO_SEED_CODE = "TDC309";

  private static final java.util.regex.Pattern ENTITY =
      java.util.regex.Pattern.compile("&(?:quot|lt|gt|amp|apos|#[0-9]+|#[xX][0-9a-fA-F]+);");

  /**
   * An XML entity inside {@code <data>}: printed as written, because TDC expands none.
   *
   * <p>{@code <data>} holds raw text — {@code "}, {@code <}, {@code >} and {@code &} all go in as
   * they are — so an entity there is almost always the XML habit of the person writing it, and
   * {@code {&quot;a} is not JSON. A warning and not an error: a config that writes HTML may want
   * {@code &amp;} in its output and get exactly that. Only XML's own five and numeric references
   * are looked for — the ones that habit produces. One warning per {@code <data>}, in document
   * order, wherever it stands.
   */
  private void checkDataEntities(ParseTree node) {
    if (node instanceof TDCParser.DataElementContext data) {
      String text = data instanceof TDCParser.DataWithBodyContext body
          ? PairedData.restore(body.dataContent().getText())
          : "";
      List<String> found = new ArrayList<>();
      java.util.regex.Matcher m = ENTITY.matcher(text);
      while (m.find()) {
        if (!found.contains(m.group())) {
          found.add(m.group());
        }
      }
      if (!found.isEmpty()) {
        warn("TDC311",
            String.join(", ", found)
                + " in <data> reaches the output as written — TDC expands no entities",
            "Write the character itself — <data> takes \" < > & ' as they are, so &quot; is just "
                + "\". If the entity is what the output should hold — HTML, say — leave it and "
                + "ignore this.",
            data.getStart().getLine(), data.getStart().getCharPositionInLine());
      }
    }
    for (int i = 0; i < node.getChildCount(); i++) {
      checkDataEntities(node.getChild(i));
    }
  }

  /**
   * Both containers are read by taking the FIRST of their kind, so a second one is dropped whole
   * — every sequence it declares, every line it lays out — and the run finishes looking healthy
   * while half the config produced nothing. The same silent discard TDC014 refuses for the
   * self-closing spelling, one level up. Reported on the SECOND one: the first is what runs, so
   * the second is the surprise. A pass of its own, ahead of the other complaints about
   * {@code <tdc>}'s children, as the reference makes it.
   */
  private void checkOneEnvOneBlock(TDCParser.OpenCloseElementContext tdc) {
    Map<String, Integer> seen = new java.util.HashMap<>();
    for (TDCParser.ElementContext child : tdc.content().element()) {
      TDCParser.OpenCloseElementContext open = child.openCloseElement();
      TDCParser.SelfClosingElementContext self = child.selfClosingElement();
      if (open == null && self == null) {
        continue;
      }
      String tag = open != null ? open.name.getText() : self.name.getText();
      if (!"env".equals(tag) && !"block".equals(tag)) {
        continue;
      }
      if (seen.merge(tag, 1, Integer::sum) > 1) {
        error("TDC270",
            "<tdc> holds more than one <" + tag + "> — only the first is read, and this one is "
                + "discarded whole",
            "env".equals(tag)
                ? "Every sequence declared here would be missing at render time. Move them "
                    + "into the first <env>."
                : "Every line laid out here would be missing from the output. Move them into "
                    + "the first <block>, or use <line if=\"\u2026\"> to switch layouts per row.",
            open != null ? line(open) : line(self), open != null ? column(open) : column(self));
      }
    }
  }

  /**
   * Every attribute on every element, checked against what that element reads — the closed tags
   * against their own lists, a {@code <gen>} against what its type takes.
   *
   * <p>{@code <group>} is two tags: lines repeated together in the output, and digits grouped
   * inside a {@code <compute>}, whose attributes the compute check reads. Only the first is
   * judged here.
   */
  private void checkAllUnknownAttrs(List<TDCParser.ElementContext> elements, boolean inCompute) {
    for (TDCParser.ElementContext el : elements) {
      TDCParser.DataElementContext data = el.dataElement();
      if (data != null) {
        List<TDCParser.AttrContext> attrs =
            data instanceof TDCParser.DataWithBodyContext body
                ? body.attr()
                : ((TDCParser.DataSelfClosedContext) data).attr();
        checkClosedTagAttrs(
            "data", attrs, data.getStart().getLine(), data.getStart().getCharPositionInLine());
        continue;
      }
      TDCParser.MapElementContext map = el.mapElement();
      if (map != null) {
        List<TDCParser.AttrContext> attrs =
            map instanceof TDCParser.MapWithBodyContext body
                ? body.attr()
                : ((TDCParser.MapSelfClosedContext) map).attr();
        checkClosedTagAttrs(
            "map", attrs, map.getStart().getLine(), map.getStart().getCharPositionInLine());
        continue;
      }
      TDCParser.OpenCloseElementContext open = el.openCloseElement();
      TDCParser.SelfClosingElementContext self = el.selfClosingElement();
      if (open == null && self == null) {
        continue;
      }
      String tag = open != null ? open.name.getText() : self.name.getText();
      boolean compute = inCompute || "compute".equals(tag);
      if ("gen".equals(tag)) {
        TDCParser.SelfClosingElementContext gen = self != null ? self : selfClosingView(open);
        Map<String, String> attrs = attributes(gen.attr());
        checkGenAttributes(gen, attrs, attrs.get("type"));
      } else if (!(compute && "group".equals(tag))) {
        List<TDCParser.AttrContext> attrs = open != null ? open.attr() : self.attr();
        int ln = open != null ? line(open) : line(self);
        int col = open != null ? column(open) : column(self);
        checkClosedTagAttrs(tag, attrs, ln, col);
      }
      if (open != null) {
        checkAllUnknownAttrs(open.content().element(), compute);
      }
    }
  }

  /**
   * {@code <tdc>} holds {@code <env>} and {@code <block>}, and a self-closing spelling of either
   * is refused rather than honoured in part.
   *
   * <p>{@code <env count="3" seed="demo"/>} parses, and then every attribute on it is discarded:
   * the run silently falls back to a default count on a random seed. Half-honouring it is worse
   * than refusing it.
   */
  private void checkTdcChildren(TDCParser.OpenCloseElementContext tdc) {
    for (TDCParser.ElementContext child : tdc.content().element()) {
      TDCParser.SelfClosingElementContext self = child.selfClosingElement();
      if (self != null) {
        String name = self.name.getText();
        if ("env".equals(name) || "block".equals(name)) {
          error("TDC014",
              "<" + name + "/> cannot be self-closing — its attributes and children would be ignored",
              "Write <" + name + "> … </" + name + ">. A self-closing <" + name
                  + "/> silently discards count, seed and everything inside.",
              line(self), column(self));
          continue;
        }
        misplacedAtTdc(name, line(self), column(self));
        continue;
      }
      TDCParser.DataElementContext data = child.dataElement();
      if (data != null) {
        // Its own node in the grammar, so this walk stepped over it in silence and the text was
        // dropped without a word.
        error("TDC013", "<data> is not allowed directly inside <tdc>",
            PLACEMENT_HINTS.get("data") + " Allowed inside <tdc>: " + candidates(TDC_CHILDREN)
                + ".",
            data.getStart().getLine(), data.getStart().getCharPositionInLine());
        continue;
      }
      TDCParser.OpenCloseElementContext open = child.openCloseElement();
      if (open != null && !TDC_CHILDREN.contains(open.name.getText())) {
        misplacedAtTdc(open.name.getText(), line(open), column(open));
      }
    }
  }

  // ── document ─────────────────────────────────────────────────────────────────────────────

  private void checkVersion(TDCParser.OpenCloseElementContext tdc) {
    Map<String, String> attrs = attributes(tdc.attr());
    String versionAttr = attrs.get("version");
    String shortAttr = attrs.get("v");

    if (versionAttr != null && shortAttr != null) {
      error("TDC003", "<tdc> declares both \"version\" and \"v\"",
          "Use one root version attribute. Prefer the canonical form: <tdc version=\"0.1.0\">.", line(tdc), column(tdc));
      return;
    }
    String raw = versionAttr != null ? versionAttr : shortAttr;
    if (raw == null) {
      return;
    }
    // Any dot-separated numeric version: "0.1", "0.1.0", "1.2.3". Insisting on exactly two
    // parts would reject the version this runtime itself declares.
    if (!Whitespace.trim(raw).matches("^\\d+(?:\\.\\d+)*$")) {
      int[] where = at(tdc, versionAttr != null ? "version" : "v");
      error("TDC004", "invalid TDC document version \"" + raw + "\"",
          "Use dot-separated numeric versions, e.g. \"0.1\", \"0.1.0\", or \"1.2.3\".",
          where[0], where[1]);
      return;
    }
    // A document from the future may use tags this runtime has never heard of, and rendering it
    // as best we can would produce data that is quietly missing whatever it did not understand.
    if (compareVersions(Whitespace.trim(raw), SUPPORTED_VERSION) > 0) {
      int[] where = at(tdc, versionAttr != null ? "version" : "v");
      error("TDC005",
          "TDC document version \"" + raw + "\" is newer than this runtime ("
              + SUPPORTED_VERSION + ")",
          "Update TDC before processing this file; newer DSL features may not exist in this"
              + " runtime.",
          where[0], where[1]);
    }
  }

  private static int compareVersions(String a, String b) {
    String[] x = a.split("\\.");
    String[] y = b.split("\\.");
    for (int i = 0; i < Math.max(x.length, y.length); i++) {
      int xi = i < x.length ? Integer.parseInt(x[i]) : 0;
      int yi = i < y.length ? Integer.parseInt(y[i]) : 0;
      if (xi != yi) {
        return Integer.compare(xi, yi);
      }
    }
    return 0;
  }

  private void checkRegexMaxLength(TDCParser.OpenCloseElementContext tdc) {
    String raw = attributes(tdc.attr()).get("regex_max_length");
    if (raw == null) {
      return;
    }
    try {
      if (Numbers.whole(raw) <= 0) {
        throw new NumberFormatException();
      }
    } catch (NumberFormatException e) {
      error("TDC096", "regex_max_length must be a positive integer, got \"" + raw + "\"",
          "Use a positive integer, e.g. regex_max_length=\"64\".", at(tdc, "regex_max_length")[0], at(tdc, "regex_max_length")[1]);
    }
  }

  // ── env ──────────────────────────────────────────────────────────────────────────────────

  // ── a share below one whole row ───────────────────────────────────────────────────────────

  /**
   * A {@code percent} share that asks for less than one whole row.
   *
   * <p>{@code percent} is an exact quota over the rows that reach it, not a chance rolled per
   * row. Ten percent of a five-row subset asks for HALF a record, and half a record cannot be
   * emitted — so the branch produces one or none and the seed alone decides which. The engine
   * rounds and says nothing, which is how a column that came out empty reads as a config that was
   * never written rather than one that rounded away.
   *
   * <p>The denominator is knowable for the shapes people write: {@code count} at the top of
   * {@code <env>}, {@code count} × a parent's share, or {@code count} × the share a
   * {@code <switch>} branch matches. Where the subject writes no shares of its own this stays
   * SILENT — a check that guessed would fire on working configs and be turned off.
   */
  private void checkSmallShares(TDCParser.OpenCloseElementContext env) {
    if (envCount <= 0) {
      return;
    }
    Map<String, Map<String, Double>> shares = new LinkedHashMap<>();

    for (TDCParser.OpenCloseElementContext child : openChildren(env)) {
      switch (child.name.getText()) {
        case "sequence" -> readSequenceShares(child, shares);
        case "mix" -> reportThin(
            child, branchCount(child), rowsOf(attributes(child.attr()).get("parent"), shares));
        case "switch" -> readSwitchShares(child, shares);
        default -> { }
      }
    }
  }

  /** Record what a sequence's values are worth, and check its own share. */
  private void readSequenceShares(
      TDCParser.OpenCloseElementContext seq, Map<String, Map<String, Double>> shares) {
    Map<String, String> seqAttrs = attributes(seq.attr());
    Double rows = rowsOf(seqAttrs.get("parent"), shares);

    // A `<gen …/>` is SELF-CLOSING, and one written as `<gen …></gen>` is not. Both are the
    // sequence's generator, so both are collected: reading only one kind found nothing at all.
    List<org.antlr.v4.runtime.ParserRuleContext> gens = new ArrayList<>();
    List<Map<String, String>> genAttrs = new ArrayList<>();
    if (seq.content() != null) {
      for (TDCParser.ElementContext c : seq.content().element()) {
        TDCParser.SelfClosingElementContext self = c.selfClosingElement();
        TDCParser.OpenCloseElementContext open = c.openCloseElement();
        if (self != null && "gen".equals(self.name.getText())) {
          gens.add(self);
          genAttrs.add(attributes(self.attr()));
        } else if (open != null && "gen".equals(open.name.getText())) {
          gens.add(open);
          genAttrs.add(attributes(open.attr()));
        }
      }
    }
    if (gens.size() != 1) {
      return;
    }
    Map<String, String> attrs = genAttrs.get(0);
    if (!"text".equals(attrs.get("type"))) {
      return;
    }

    List<String> values = new ArrayList<>();
    for (String v : (attrs.getOrDefault("value", "")).split(",", -1)) {
      if (!Whitespace.trim(v).isEmpty()) {
        values.add(Whitespace.trim(v));
      }
    }
    String mask = attrs.get("percent");
    if (values.isEmpty() || mask == null) {
      return;
    }
    double[] percents = safeExpand(mask, values.size());
    if (percents == null) {
      return;
    }

    String name = seqAttrs.get("name");
    if (name != null && !name.isEmpty() && rows != null) {
      Map<String, Double> table = new LinkedHashMap<>();
      for (int i = 0; i < values.size(); i++) {
        table.put(values.get(i), percents[i] / 100);
      }
      shares.put(name, table);
    }

    reportThinAttrs(attrs, gens.get(0), values.size(), rows);
  }

  /** Each {@code <case is="X">}, with the rows that value takes. */
  private void readSwitchShares(
      TDCParser.OpenCloseElementContext switchEl, Map<String, Map<String, Double>> shares) {
    String subject = attributes(switchEl.attr()).get("on");
    Map<String, Double> table = subject == null ? null : shares.get(subject);
    if (table == null) {
      return;
    }

    for (TDCParser.OpenCloseElementContext caseEl : openChildren(switchEl)) {
      if (!"case".equals(caseEl.name.getText())) {
        continue;
      }
      String is = attributes(caseEl.attr()).get("is");
      if (is == null) {
        continue;
      }
      // `is="US|CA"` matches either, so the branch takes both their shares.
      double fraction = 0;
      boolean known = true;
      for (String key : is.split("\\|", -1)) {
        Double share = table.get(Whitespace.trim(key));
        if (share == null) {
          known = false;
        } else {
          fraction += share;
        }
      }
      if (!known) {
        continue;
      }
      for (TDCParser.OpenCloseElementContext inner : openChildren(caseEl)) {
        if ("mix".equals(inner.name.getText())) {
          reportThin(inner, branchCount(inner), envCount * fraction);
        }
      }
    }
  }

  /** How many {@code <case>} branches a {@code <mix>} holds. */
  private static int branchCount(TDCParser.OpenCloseElementContext mix) {
    int n = 0;
    for (TDCParser.OpenCloseElementContext c : openChildren(mix)) {
      if ("case".equals(c.name.getText())) {
        n++;
      }
    }
    return n;
  }

  /** Rows reaching something with this {@code parent}, or null when unresolvable. */
  private Double rowsOf(String parent, Map<String, Map<String, Double>> shares) {
    if (parent == null || Whitespace.trim(parent).isEmpty()) {
      return (double) envCount;
    }
    int at = parent.indexOf('.');
    if (at < 0) {
      return null;
    }
    Map<String, Double> table = shares.get(parent.substring(0, at));
    Double share = table == null ? null : table.get(parent.substring(at + 1));
    return share == null ? null : envCount * share;
  }

  /** The mask, or null when it does not parse — somebody else's diagnostic. */
  private static double[] safeExpand(String mask, int values) {
    try {
      return PercentMask.expand(mask, values);
    } catch (RuntimeException e) {
      return null;
    }
  }

  private void reportThin(
      TDCParser.OpenCloseElementContext el, int branches, Double rows) {
    reportThinAttrs(attributes(el.attr()), el, branches, rows);
  }

  /** Report the smallest share that asks for less than a row, once per element. */
  private void reportThinAttrs(
      Map<String, String> own, org.antlr.v4.runtime.ParserRuleContext el, int branches,
      Double rows) {
    if (rows == null || rows <= 0 || branches <= 0) {
      return;
    }
    String mask = own.get("percent");
    if (mask == null) {
      return;
    }
    // `repeat=` plans the quota over ELEMENTS, not rows: three per row over four rows is twelve
    // draws, and `repeat="1..3"` does not even fix how many. Rows is the wrong denominator here,
    // so say nothing.
    if (!Whitespace.trim(own.getOrDefault("repeat", "")).isEmpty()) {
      return;
    }
    double[] percents = safeExpand(mask, branches);
    if (percents == null) {
      return;
    }

    Double worst = null;
    for (double percent : percents) {
      if (percent <= 0) {
        continue; // a zero share asks for nothing on purpose
      }
      if (percent / 100 * rows >= 1) {
        continue;
      }
      if (worst == null || percent < worst) {
        worst = percent;
      }
    }
    if (worst == null) {
      return;
    }

    warn("TDC251",
        "percent=\"" + twoPlaces(worst) + "\" over " + twoPlaces(rows) + " rows asks for "
            + twoPlaces(worst / 100 * rows)
            + " records — fewer than one, so the seed decides how many appear",
        "Shares are exact in every full window of rows — 100 for whole-number percents — "
            + "and a shorter run is dealt evenly from that window. A share below one row may still "
            + "come out zero times or more than once. Raise the share, or raise count= to a whole "
            + "window.",
        el.getStart().getLine(), el.getStart().getCharPositionInLine());
  }

  /** Every child that is an open-close tag, in source order. */
  private static List<TDCParser.OpenCloseElementContext> openChildren(
      TDCParser.OpenCloseElementContext parent) {
    List<TDCParser.OpenCloseElementContext> out = new ArrayList<>();
    if (parent.content() == null) {
      return out;
    }
    for (TDCParser.ElementContext c : parent.content().element()) {
      TDCParser.OpenCloseElementContext el = c.openCloseElement();
      if (el != null) {
        out.add(el);
      }
    }
    return out;
  }

  /** Two decimals at most, and no trailing zeros — {@code 0.5}, not {@code 0.50}. */
  private static String twoPlaces(double value) {
    double rounded = Math.round(value * 100) / 100.0;
    return rounded == Math.rint(rounded)
        ? String.valueOf((long) rounded)
        : String.valueOf(rounded);
  }

  private void checkEnv(TDCParser.OpenCloseElementContext env) {
    Map<String, String> envAttrs = attributes(env.attr());
    String envLocale = Whitespace.trim(envAttrs.getOrDefault("local", ""));
    if (localeOverride != null) {
      locale = localeOverride;
    } else if (!envLocale.isEmpty()) {
      locale = envLocale;
    }

    // `--count` decides what the run does, so it decides what the arithmetic checks are about.
    // The declared one still has to parse: an override does not excuse `count="x"`.
    String count = envAttrs.get("count");
    Long declaredCount = count == null ? null : readEnvCount(env, count);
    Long asked = countOverride != null ? countOverride : declaredCount;
    envCount = asked == null ? envCount : asked;
    rows = asked == null ? DEFAULT_COUNT : asked;

    // The renderer splits on `(.+)%(.+)`, so the pattern needs a `%` with something on BOTH
    // sides. Counting the `%` alone let "%%" and "%x" through: they have one, they cannot be
    // split, and the renderer quietly stopped interpolating.
    // Several holes is the other half of the same defect: the renderer takes the RIGHTMOST,
    // so the rest survive as a literal `%` in the wrapper and the text would have to carry one
    // to match. inject="[%]-[%]" with <data>[Id]-[Id]</data> came out as [Id]-[Id] in five
    // implementations and was refused by none.
    String inject = envAttrs.get("inject");
    customInject = inject != null && !ConfigBuilder.DEFAULT_INJECT.equals(inject);
    if (customInject) {
      listSeparators = Map.of();
    }
    String injectFault = inject == null ? null : Interpolate.injectFault(inject);
    if (injectFault != null) {
      error("TDC021",
          injectFault,
          injectFault.contains(" holes — ")
              ? "A `%` is the hole where the sequence name goes, and there is one of them. The engine "
                  + "reads the rightmost, so the others stay as a literal `%` in the wrapper and "
                  + "your text would have to contain one to match. Write a single hole — "
                  + "inject=\"[%]\" — and repeat the name in the <data> instead: "
                  + "<data>[Id]-[Id]</data>. inject=\"%{%}%\" is fine, because only its middle `%` "
                  + "has text on both sides."
              : "The `%` is where the sequence name goes, and it needs an opening and a closing part "
                  + "around it: inject=\"${{%}}\", inject=\"[%]\", inject=\"%{%}%\".",
          at(env, "inject")[0], at(env, "inject")[1]);
    }

    // No seed=: a file that will not come out the same twice. A warning, because fresh data
    // every run is sometimes the point; a run with a seed from outside, or one that prints the
    // seed it drew, takes it back (see TDC and the command line).
    // An empty one is no seed either.
    if (envAttrs.getOrDefault("seed", "").isEmpty()) {
      warn(NO_SEED_CODE,
          "<env> has " + (envAttrs.containsKey("seed") ? "an empty" : "no")
              + " seed=, so every run draws a different file",
          "Add seed=\"…\" — any text will do — and this config gives the same bytes on every run, "
              + "in all five implementations. Leave it out only when fresh data each time is the "
              + "point.",
          env.name.getLine(), env.name.getCharPositionInLine());
    }

    // A share below one whole row: its own pass, because the denominator of a <mix> in a
    // switch branch belongs to the switch and not to the walk that follows.
    checkSmallShares(env);

    // Pools first, and only their shape: a reference may stand above the pool it names, and
    // complaining about an unknown field in that case would report the wrong problem.
    collectPoolFields(env);
    collectPoolFieldValues(env);
    collectPoolReferences(env);
    Map<String, List<String>> poolLists = ListNames.inPools(env);
    collectRowPools(env, poolLists);
    collectListColumns(env, poolLists);
    ordering = new Ordering(env, locale);
    poolsRead.addAll(eachPools);
    // Every pool's members are known before the walk: a check on one declaration may ask whether
    // another is a pool's member, wherever that pool stands.
    for (TDCParser.ElementContext child : env.content().element()) {
      TDCParser.OpenCloseElementContext open = child.openCloseElement();
      if (open != null && "pool".equals(open.name.getText())) {
        poolMembers(open);
      }
    }

    // One walk over <env>, in document order, as the reference makes it: every child is checked
    // where it stands — an unknown tag, an assertion, a fixture, a declaration — so the report
    // reads top to bottom.
    declaredOrder = new ArrayList<>();
    walkedPool = null;
    listsInReach = ListNames.inReach(env, poolLists, null, true);
    poolsAbove.clear();
    for (TDCParser.ElementContext child : env.content().element()) {
      checkChild(child, "env", ENV_CHILDREN, "TDC010", ENV_CHILDREN, null);
      TDCParser.SelfClosingElementContext self = child.selfClosingElement();
      if (self != null) {
        String tag = self.name.getText();
        if ("sequence".equals(tag)) {
          selfClosingSequence(self);
        } else if ("assert".equals(tag)) {
          // An assertion is read over the finished run, against the run's own names.
          exprScope = null;
          checkAssert(self.attr(), line(self), column(self));
        }
        continue;
      }
      TDCParser.OpenCloseElementContext open = child.openCloseElement();
      if (open == null) {
        continue;
      }
      String tag = open.name.getText();
      if (isDeclarationTag(tag)) {
        walkDeclaration(open);
      } else if ("pool".equals(tag)) {
        walkPool(open, env, poolLists);
      } else if ("uniq".equals(tag) || "distinct".equals(tag)) {
        walkEnvGroup(open, env);
      } else if (FIXTURE_TAG_NAMES.contains(tag)) {
        // A fixture holds text and <line>s; anything else was ignored in silence.
        checkFixtureItems(open, tag);
      } else if ("assert".equals(tag)) {
        exprScope = null;
        checkAssertBody(open);
        checkAssert(open.attr(), line(open), column(open));
      }
    }
    // Once, at the end: a row= link is free to span sequences, so its members are only all in view
    // now.
    for (RowLinks.Problem p : RowLinks.check(rowLinkGens)) {
      int[] where = at(p.gen(), p.attr());
      error(p.code(), p.message(), p.hint(), where[0], where[1]);
    }
    exprScope = null;
  }

  /** The pool whose members the walk is in, and where its own names start on the one list. */
  private TDCParser.OpenCloseElementContext walkedPool;

  private int poolOrderFrom;

  /** What was declared when the walk entered the pool, given back as it leaves. */
  private List<String> outsideOrder = List.of();

  private Set<String> outsideNames = Set.of();

  /** The row's columns the members of a pool with a lifetime may read; absent for a pool of the run. */
  private final Map<TDCParser.OpenCloseElementContext, List<String>> poolSees =
      new java.util.IdentityHashMap<>();

  /**
   * The pools declared so far, in order: a member may draw from one of those and from nothing
   * else, which is what makes a cycle unwritable.
   */
  private final List<String> poolsAbove = new ArrayList<>();

  /**
   * A {@code <pool>}, as the reference walks one: its own shape, then its body child by child —
   * a tag it does not hold, a member, a group of members — then what can only be said once the
   * members have been walked: a duplicate name, "never drawn from".
   */
  private void walkPool(
      TDCParser.OpenCloseElementContext pool,
      TDCParser.OpenCloseElementContext env,
      Map<String, List<String>> poolLists) {
    NameFacts runFacts = knownNames();
    poolRecords = new LinkedHashSet<>();
    boolean lived = RowPool.declaresLifetime(attributes(pool.attr()));
    if (lived) {
      openRowPool = pool;
      enterRowPool(env, pool);
    } else {
      knowNames(NameFacts.NONE);
    }
    checkPool(pool);
    checkPoolMemberRefs(pool, poolsAbove);

    enterPool(pool);
    Set<String> listsOfRows = listsInReach;
    listsInReach =
        ListNames.inReach(
            env, poolLists, Whitespace.trim(attributes(pool.attr()).getOrDefault("name", "")), lived);
    Set<String> passes = new java.util.HashSet<>(POOL_CHILDREN);
    passes.add("block");
    for (TDCParser.ElementContext child : pool.content().element()) {
      checkChild(child, "pool", passes, "TDC010", POOL_CHILDREN, Set.of("data"));
      TDCParser.SelfClosingElementContext self = child.selfClosingElement();
      if (self != null) {
        if ("sequence".equals(self.name.getText())) {
          selfClosingSequence(self);
        }
        continue;
      }
      TDCParser.OpenCloseElementContext open = child.openCloseElement();
      if (open == null) {
        continue;
      }
      String tag = open.name.getText();
      if (isDeclarationTag(tag)) {
        walkDeclaration(open);
      } else if ("uniq".equals(tag) || "distinct".equals(tag)) {
        checkGroupSize(open, tag, groupMembers(open));
        walkGroupMembers(open, tag);
      }
    }
    leavePool();
    poolRecords.addAll(valuelessNames);
    knowNames(runFacts);
    listsInReach = listsOfRows;

    String declaredPool = attributes(pool.attr()).get("name");
    if (declaredPool != null && !Whitespace.trim(declaredPool).isEmpty()) {
      if (poolsAbove.contains(declaredPool)) {
        // The second pool quietly replaced the first, and the only sign was a TDC193 in the
        // block about a field that "does not exist".
        error(
            "TDC241",
            "duplicate pool name \"" + declaredPool + "\"",
            "A pool is reached by name, so two of them cannot share one. Rename or remove the second.",
            line(pool), column(pool));
      } else {
        poolsAbove.add(declaredPool);
      }
    }
    if (lived) {
      openRowPool = null;
      leaveRowPool(pool);
    } else {
      checkPoolIsRead(pool);
    }
  }

  /**
   * An env-level {@code <uniq>} or {@code <distinct>}: its own body, the rules on its members as a
   * group, then each member exactly as it would be checked at the top level.
   */
  private void walkEnvGroup(
      TDCParser.OpenCloseElementContext group, TDCParser.OpenCloseElementContext env) {
    String tag = group.name.getText();
    // It groups sequences; anything else in it is a child it does not take (TDC010), a known tag
    // such as <gen> included — the wrapper gives no placement hints.
    checkChildren(group.content(), tag, ENV_GROUP_CHILDREN, "TDC010", ENV_GROUP_CHILDREN, false);
    checkGroupSize(group, tag, groupMembers(group));
    for (TDCParser.ElementContext inner : group.content().element()) {
      TDCParser.OpenCloseElementContext member = inner.openCloseElement();
      if (member != null && "sequence".equals(member.name.getText())) {
        checkGroupDerivedMember(member, tag);
      }
    }
    for (TDCParser.ElementContext inner : group.content().element()) {
      TDCParser.OpenCloseElementContext member = inner.openCloseElement();
      if (member != null && isDeclarationTag(member.name.getText())) {
        checkGroupHttpMember(member, tag);
      }
    }
    checkGroupMembersOnGroupPools(group, tag);
    checkGroupPoolMembers(group, tag, env);
    walkGroupMembers(group, tag);
  }

  /**
   * The members of a group, in order: a self-closing {@code <sequence>} holds no {@code <gen>}
   * (TDC036), a compound cannot be a member (TDC129), and every member is a declaration.
   */
  private void walkGroupMembers(TDCParser.OpenCloseElementContext group, String tag) {
    for (TDCParser.ElementContext inner : group.content().element()) {
      TDCParser.SelfClosingElementContext self = inner.selfClosingElement();
      if (self != null) {
        if ("sequence".equals(self.name.getText())) {
          selfClosingSequence(self);
        }
        continue;
      }
      TDCParser.OpenCloseElementContext member = inner.openCloseElement();
      if (member == null || !isDeclarationTag(member.name.getText())) {
        continue;
      }
      if ("sequence".equals(member.name.getText())) {
        checkEnvGroupMember(member, tag);
      }
      walkDeclaration(member);
    }
  }

  /**
   * How many members a group holds — a self-closing {@code <sequence>} counted too. It is an error
   * of its own (TDC036), and counting it keeps "wraps no sequences" from reading as a lie in front
   * of two {@code <sequence>} tags.
   */
  private static int groupMembers(TDCParser.OpenCloseElementContext group) {
    int members = 0;
    for (TDCParser.ElementContext inner : group.content().element()) {
      String tag =
          inner.openCloseElement() != null
              ? inner.openCloseElement().name.getText()
              : inner.selfClosingElement() != null ? inner.selfClosingElement().name.getText() : "";
      if (isDeclarationTag(tag)) {
        members++;
      }
    }
    return members;
  }

  /**
   * {@code <sequence name="X"/>}: it looks like it declares a column and declares nothing — a
   * self-closing tag cannot hold the {@code <gen>} that says how values are produced.
   */
  private void selfClosingSequence(TDCParser.SelfClosingElementContext node) {
    String name = attributes(node.attr()).get("name");
    error("TDC036", "<sequence name=\"" + (name == null ? "?" : name) + "\"> has no <gen> child",
        "A sequence needs at least one <gen type=\"…\"/> describing how values are produced. For a percentage distribution use a standalone <mix name=\"…\"> in <env>.",
        line(node), column(node));
  }

  /** One {@code <sequence>}, {@code <mix>} or {@code <switch>} declaration, where it stands. */
  private void walkDeclaration(TDCParser.OpenCloseElementContext open) {
    String tag = open.name.getText();
    // Every expression deferred while this declaration is walked is a pool member's or the
    // run's, and the two see different names.
    exprScope = poolMemberScope.get(open);
    Map<String, String> attrs = attributes(open.attr());
    String name = attrs.get("name");
    if (name == null || Whitespace.trim(name).isEmpty()) {
      error("TDC030", "<" + tag + "> is missing a required \"name\" attribute",
          "Every " + tag + " needs a unique name for interpolation, e.g. <" + tag
              + " name=\"Gender\">.", line(open), column(open));
    } else {
      // Taken: every name declared so far — or, inside a pool, the pool's own names only. A
      // pool's members are its own columns, so one may share a name with a column of the run;
      // only another member of the same pool is a duplicate. The duplicate is said first, as
      // the reference says it: it is the harder error, and one complaint per name is enough.
      List<String> taken =
          walkedPool != null ? declaredOrder.subList(poolOrderFrom, declaredOrder.size()) : declaredOrder;
      if (taken.contains(name)) {
        error("TDC032", "duplicate sequence name \"" + name + "\"",
            "Each <sequence>/<mix> must declare a unique name; rename or remove the duplicate.",
            at(open, "name")[0], at(open, "name")[1]);
      } else if (Checks.isBuiltin(name)) {
        error("TDC033", "sequence name \"" + name + "\" collides with a builtin",
            "Builtins: " + String.join(", ", new java.util.TreeSet<>(Checks.BUILTINS))
                + ". Pick a different name.",
            at(open, "name")[0], at(open, "name")[1]);
      } else if (name.startsWith("_")) {
        // The leading underscore is the engine's namespace. Letting a config into it means a
        // future builtin would silently shadow somebody's column.
        error("TDC031", "sequence name \"" + name + "\" starts with \"_\" — reserved for builtins",
            "Builtin names: _count, _first, _item, _item_id, _last, _total. User sequences should avoid the leading underscore.", at(open, "name")[0], at(open, "name")[1]);
      }
    }

    // Declaration order decides who can filter whom: a parent must already exist, because the
    // rows it selects are what the child is built over.
    // Read as written, as the reference reads it: parent="" names nothing (TDC034) and a padded
    // or blank name is not a declared one (TDC035), so no engine is left to guess at either.
    String parent = attrs.get("parent");
    if (parent != null) {
      String parentName = parent.contains(".") ? parent.substring(0, parent.indexOf('.')) : parent;
      // `parent="Gender."` asks for a row whose Gender is nothing at all, which no row is: the
      // column came out blank from top to bottom. A dot promises a value.
      boolean promised = parent.length() == parentName.length() + 1;
      if (parentName.isEmpty() || promised) {
        error("TDC034", "invalid parent reference \"" + parent + "\"",
            "Syntax: parent=\"ParentName\" or parent=\"ParentName.Value\".",
            at(open, "parent")[0], at(open, "parent")[1]);
      } else if (!declaredOrder.contains(parentName) && !Checks.isRowBuiltin(parentName)) {
        // A row builtin (_count, _first, _last, _total) is a declared name too: it has a value
        // on every row, so a child may be built over it. The near name is looked for among the
        // declared ones first, then the builtins — the order the reference searches them in.
        List<String> known = new ArrayList<>(declaredOrder);
        known.addAll(List.of("_count", "_first", "_last", "_total"));
        errorNear("TDC035", "parent sequence \"" + parentName + "\" is not declared before this sequence",
            "Parent sequences must be declared earlier in the same <env>. Forward references and cycles are not supported.",
            at(open, "parent")[0], at(open, "parent")[1],
            Diagnostic.closestMatch(parentName, known));
      } else {
        // parent="Gender.Male" where Gender produces M and F: the child is drawn on no row. The
        // same question if="Gender.Male" asks, warned with the same code. A parent written with
        // case="upper" is compared by what it drew, so the printed spelling lands here too.
        String wanted = parent.contains(".") ? parent.substring(parent.indexOf('.') + 1) : "";
        List<String> parentValues = drawnValues.get(parentName);
        if (!wanted.isEmpty() && parentValues != null && !parentValues.contains(wanted)) {
          warnNear("TDC216",
              "\"" + parentName + "\" never produces \"" + wanted
                  + "\", so this sequence is drawn on no row",
              finiteValues.containsKey(parentName)
                  ? "\"" + parentName + "\" produces: " + String.join(", ", parentValues) + "."
                  : "\"" + parentName + "\" draws: " + String.join(", ", parentValues)
                      + ". parent= compares the value drawn, before case= or mask= changes how it "
                      + "prints.",
              at(open, "parent")[0], at(open, "parent")[1],
              Diagnostic.closestMatch(wanted, parentValues));
        }
        checkParentOnWholeColumn(open, parent);
      }
      if (!parentName.isEmpty()
          && !promised
          && declaredOrder.contains(parentName)
          && valuelessNames.contains(parentName)) {
        // A parent selects rows by the VALUE it produced. A compound is a group of fields and
        // produces none, so no row can ever match — the run used to discover that and report the
        // parent as unknown, sending the reader after a name that is declared right above.
        error("TDC214",
            "compound sequence \"" + parentName + "\" has no value of its own to filter on",
            "A parent is chosen by the value it produced, e.g. parent=\"Gender.Male\". \""
                + parentName + "\" is a group of fields and produces none — name one of its "
                + "fields, or a sequence that has a single value.",
            at(open, "parent")[0], at(open, "parent")[1]);
      }
    }

    if ("switch".equals(tag)) {
      checkSwitch(open, true);
    } else if ("mix".equals(tag)) {
      checkMix(open);
    } else if ("sequence".equals(tag)) {
      checkBooleanAttr(open.attr(), "uniq", Validator::anyCaseBoolean);
      // Size, not shape: what this column will COST at this run length.
      if (!drawsCounter(open)) {
        checkUniqMemory(open, name);
      }
      checkSequenceBody(open, name);
    }
    currentSequence = name;
    walkedFields.clear();
    String shape = "sequence".equals(tag) ? sequenceShape(open) : null;
    if ("sequence".equals(tag)) {
      // A <mix> or a <switch> judged the generators of its branches as it walked them.
      for (TDCParser.ElementContext inner : open.content().element()) {
        checkGensIn(inner, shape);
      }
      fieldsRead.forEach(this::declare);
      fieldsRead.clear();
      checkWalkIsLongEnough(open);
    }
    currentSequence = null;
    if ("conditional".equals(shape)) {
      // After the branches' own gen checks, as the reference orders it: a broken branch is
      // reported before the uniq= refusal, which says nothing about how to fix the branch.
      uniqUnsupported(open, name,
          "its value is picked per row from <gen if=\"…\"> branches rather than drawn as one pool, so it cannot promise uniqueness");
    }

    if (name != null && !Whitespace.trim(name).isEmpty()) {
      // The fields and flags this declaration publishes are on the list already, where their
      // <gen> stands (checkGensIn); a drawing body's constant fields follow them, and its own
      // name comes last — the reference's one list, which every "Declared above" hint prints.
      if ("sequence".equals(tag) && !"conditional".equals(shape) && hasGen(open)) {
        for (String constant : dataFieldNames(open)) {
          declare(name + "." + constant);
        }
      }
      declare(name);
      if (poolMemberNodes.contains(open)) {
        // A reference inside a pool is checked like one at the top level — it was skipped
        // entirely: no TDC224, TDC226, TDC232 or TDC225 inside a pool — and its fields are names
        // the pool's own members may read, such as the subject of a
        // <switch on="payer.payer_no">.
        for (String drawn : checkPoolReferences(open, poolMemberPool.get(open))) {
          // A record, not a value, for as long as the pool is walked: its own members read it by a
          // field.
          valuelessNames.add(name);
          for (String field : poolFields.get(drawn)) {
            declare(name + "." + field);
          }
          valuelessNames.add(name);
          memberReferences
              .computeIfAbsent(poolMemberPool.get(open), k -> new LinkedHashSet<>())
              .add(name);
        }
      }
      if (!poolMemberNodes.contains(open)) {
        envNames.add(name);
        registerPoolReference(open, name);
        // A pool reference draws no column of its own — it hands the row a whole member from a
        // table built before the run — so there is nothing to take without replacement.
        boolean drawsPool = false;
        for (TDCParser.ElementContext child : open.content().element()) {
          GenNode gn = genNodeOf(child);
          if (gn != null && "pool".equals(attributes(gn.attrs()).get("type"))) {
            drawsPool = true;
            break;
          }
        }
        if (drawsPool) {
          uniqUnsupported(open, name,
              "it draws a whole member from a <pool> rather than a column of its own, so there is nothing to draw without replacement \u2014 put uniq= on a <sequence> inside the <pool> to make the members distinct");
        }
      }
      // Which of its fields repeat — what each= may walk.
      collectFieldNames(open, name);
      String flag = attrs.get("flag");
      if (flag != null && !Whitespace.trim(flag).isEmpty()) {
        // A <mix>'s flag is a sequence in its own right, as in the reference: parent=, of= and
        // a formula may name it. It used to be visible to an if= alone (TDC035 / TDC240 here).
        if ("mix".equals(tag)) {
          declare(flag);
        } else {
          declaredNames.add(flag);
        }
      }
      String anomalyFlag = attrs.get("anomaly_flag");
      if (anomalyFlag != null && !Whitespace.trim(anomalyFlag).isEmpty()) {
        declaredNames.add(anomalyFlag);
      }
    }
  }

  /**
   * The walk has left a pool's members, and their names leave with it.
   *
   * <p>While the pool is walked its members see each other — {@code if="Gender.Male"} reads there
   * as it does outside — and afterwards they are the pool's columns, not the run's: {@code m} in
   * {@code <pool name="P"><sequence name="m">} is {@code P.m} to a row, and a bare {@code m} below
   * is no sequence (TDC215, TDC193). The reference drops them from its one list at this point.
   */
  private void leavePool() {
    // All that was declared by the time the walk is through, a name declared twice listed twice: a
    // condition on a member below is told so, not that there is no such name.
    List<String> scope = poolScopes.getOrDefault(walkedPool, new ArrayList<>());
    scope.addAll(declaredOrder);
    declaredNames.stream().filter(name -> !declaredOrder.contains(name)).forEach(scope::add);
    declaredOrder.clear();
    declaredOrder.addAll(outsideOrder);
    declaredNames.clear();
    declaredNames.addAll(outsideNames);
    walkedPool = null;
  }

  /**
   * The walk reaches a pool's members, and what they may not read is put away until it leaves.
   *
   * <p>A formula, a {@code <switch on=>}, an {@code of=}, a {@code parent=} and a {@code <compute>}
   * all ask these lists what is declared, so {@code expr="Price + 1"} naming a column no member can
   * see was a valid config — and the run read the name as a word and printed {@code Price1}. Only
   * {@code if=} was ever told the difference.
   */
  private void enterPool(TDCParser.OpenCloseElementContext pool) {
    outsideOrder = new ArrayList<>(declaredOrder);
    outsideNames = new LinkedHashSet<>(declaredNames);
    List<String> visible = poolSees.getOrDefault(pool, List.of());
    declaredOrder.retainAll(visible);
    declaredNames.retainAll(new java.util.HashSet<>(visible));
    poolOrderFrom = declaredOrder.size();
    walkedPool = pool;
  }

  /**
   * Declare a name, on the reference's one list: in walk order, a compound's fields before its
   * own name, an anomaly flag where its {@code <gen>} stands, a pool's members as {@code P.m}.
   */
  private void declare(String name) {
    declaredNames.add(name);
    declaredOrder.add(name);
  }

  /** Whether a {@code <sequence>} body draws: a {@code <gen>}, directly or in a {@code <distinct>}. */
  private boolean hasGen(TDCParser.OpenCloseElementContext sequence) {
    for (TDCParser.ElementContext child : sequence.content().element()) {
      if (genNodeOf(child) != null) {
        return true;
      }
      TDCParser.OpenCloseElementContext inner = child.openCloseElement();
      if (inner != null && "distinct".equals(inner.name.getText()) && hasGen(inner)) {
        return true;
      }
    }
    return false;
  }

  /** The constant fields of a body — a named {@code <data>}, in a {@code <distinct>} too. */
  private static List<String> dataFieldNames(TDCParser.OpenCloseElementContext sequence) {
    List<String> out = new ArrayList<>();
    for (TDCParser.ElementContext child : sequence.content().element()) {
      if (child.dataElement() != null) {
        String constant = ConfigBuilder.constantFieldName(child.dataElement());
        if (constant != null) {
          out.add(constant);
        }
        continue;
      }
      TDCParser.OpenCloseElementContext inner = child.openCloseElement();
      if (inner != null && "distinct".equals(inner.name.getText())) {
        out.addAll(dataFieldNames(inner));
      }
    }
    return out;
  }

  /** The text of a {@code <data>} as it is written; a self-closing one has none. */
  static String dataText(TDCParser.DataElementContext data) {
    return data instanceof TDCParser.DataWithBodyContext body
        ? PairedData.restore(body.dataContent().getText())
        : "";
  }

  /**
   * Whether a body writes a {@code <data>} with text beside its generators — directly or inside a
   * {@code <distinct>}. A single space counts: it is text the value carries.
   */
  private static boolean hasDataLiteral(TDCParser.OpenCloseElementContext sequence) {
    for (TDCParser.ElementContext child : sequence.content().element()) {
      if (child.dataElement() != null && !dataText(child.dataElement()).isEmpty()) {
        return true;
      }
      TDCParser.OpenCloseElementContext inner = child.openCloseElement();
      if (inner != null && "distinct".equals(inner.name.getText()) && hasDataLiteral(inner)) {
        return true;
      }
    }
    return false;
  }

  /**
   * TDC325: a {@code <uniq>} or {@code <distinct>} member that draws from a group pool.
   *
   * <p>The rows of one group draw from the same table and the rows of another from a different
   * one, so there is no one set of members for the group to compare picks out of.
   */
  private void checkGroupMembersOnGroupPools(
      TDCParser.OpenCloseElementContext wrapper, String tag) {
    for (TDCParser.ElementContext inner : wrapper.content().element()) {
      TDCParser.OpenCloseElementContext member = inner.openCloseElement();
      if (member == null || !"sequence".equals(member.name.getText())) {
        continue;
      }
      String pool = memberPoolRef(member);
      RowPoolInfo info = pool == null ? null : rowPools.get(pool);
      if (info == null || !info.group()) {
        continue;
      }
      String name = attributes(member.attr()).getOrDefault("name", "?");
      error("TDC325",
          "<" + tag + "> holds <sequence name=\"" + name + "\">, which draws from \"" + pool
              + "\", a pool shared by a group of rows",
          "The rows of one group draw from the same table and the rows of another from a"
              + " different one, so there is no one set of members to draw from without"
              + " replacement. To keep a group's members apart, write uniq=\"true\" on a member"
              + " inside the pool.",
          line(member), column(member));
    }
  }

  /**
   * A group whose members draw from a {@code <pool>}.
   *
   * <p>The group's promise is kept by member IDENTITY here — no two of them hand one row the same
   * member — because a record has no value of its own to compare. That works, and these are the
   * three shapes it cannot mean: a reference beside an ordinary sequence (a record and a string
   * have no field to be compared on), references to two DIFFERENT pools (satisfied without doing
   * anything), and more references than the pool has members (no arrangement exists).
   *
   * <p>All three used to be accepted and then do nothing at all.
   */
  private void checkGroupPoolMembers(
      TDCParser.OpenCloseElementContext wrapper, String tag, TDCParser.OpenCloseElementContext env) {
    Map<String, Integer> counts = new java.util.LinkedHashMap<>();
    for (TDCParser.ElementContext child : env.content().element()) {
      TDCParser.OpenCloseElementContext pool = child.openCloseElement();
      if (pool == null || !"pool".equals(pool.name.getText())) {
        continue;
      }
      Map<String, String> attrs = attributes(pool.attr());
      String name = attrs.get("name");
      String raw = attrs.get("count");
      if (name == null || raw == null) {
        continue;
      }
      try {
        int n = Numbers.whole(raw);
        if (n > 0) {
          counts.put(name, n);
        }
      } catch (NumberFormatException ignored) {
        // not a literal count — nothing provable here
      }
    }

    List<String[]> pooled = new ArrayList<>();
    List<TDCParser.OpenCloseElementContext> plain = new ArrayList<>();
    List<String> plainNames = new ArrayList<>();
    for (TDCParser.ElementContext inner : wrapper.content().element()) {
      TDCParser.OpenCloseElementContext member = inner.openCloseElement();
      if (member == null || !"sequence".equals(member.name.getText())) {
        continue;
      }
      String name = attributes(member.attr()).getOrDefault("name", "?");
      List<TDCParser.SelfClosingElementContext> gens = new ArrayList<>();
      for (TDCParser.ElementContext g : member.content().element()) {
        TDCParser.SelfClosingElementContext self = g.selfClosingElement();
        if (self != null && "gen".equals(self.name.getText())) {
          gens.add(self);
        }
      }
      String pool = null;
      if (gens.size() == 1) {
        Map<String, String> genAttrs = attributes(gens.get(0).attr());
        if ("pool".equals(genAttrs.get("type"))) {
          pool = Whitespace.trim(genAttrs.getOrDefault("value", ""));
        }
      }
      if (pool == null) {
        plain.add(member);
        plainNames.add(name);
      } else {
        pooled.add(new String[] {name, pool});
      }
    }
    if (pooled.isEmpty()) {
      return;
    }

    if (!plain.isEmpty()) {
      error(
          "TDC302",
          "<" + tag + "> mixes <sequence name=\"" + plainNames.get(0) + "\">, which draws a value,"
              + " with <sequence name=\"" + pooled.get(0)[0] + "\">, which draws a whole member of"
              + " pool \"" + pooled.get(0)[1] + "\" — there is nothing the two can be compared on",
          "A <" + tag + "> over pool references compares WHICH MEMBER each row took; over ordinary"
              + " sequences it compares the value. One group does one of the two. To keep a value"
              + " away from a member's field, filter instead: <gen type=\"pool\""
              + " filter=\"field != Other\"/>.",
          line(plain.get(0)),
          column(plain.get(0)));
      return;
    }

    List<String> pools = new ArrayList<>();
    for (String[] entry : pooled) {
      if (!pools.contains(entry[1])) {
        pools.add(entry[1]);
      }
    }
    if (pools.size() > 1) {
      error(
          "TDC302",
          "<" + tag + "> holds references to " + pools.size() + " different pools ("
              + String.join(", ", pools) + ") — a member of one is never a member of another, so"
              + " the group would be satisfied without changing anything",
          "Group the references that draw from the SAME pool. Two pools cannot collide.",
          line(wrapper),
          column(wrapper));
      return;
    }

    String pool = pools.get(0);
    Integer available = counts.get(pool);
    if (available != null && available < pooled.size()) {
      error(
          "TDC302",
          "<" + tag + "> puts " + pooled.size() + " references on pool \"" + pool + "\", which has "
              + available + " members — one row cannot give each of them a different one",
          "Raise count= on <pool name=\"" + pool + "\"> to at least " + pooled.size()
              + ", or take a reference out of the group.",
          line(wrapper),
          column(wrapper));
    }
  }

  /** The member declarations of one pool, flattened out of any {@code <uniq>} wrapper. */
  private List<TDCParser.OpenCloseElementContext> poolMembers(
      TDCParser.OpenCloseElementContext pool) {
    // Registered once: the scope a member's if= is read against is filled in as the walk leaves the
    // pool, and registering again would replace it with a fresh one.
    List<TDCParser.OpenCloseElementContext> known = poolMembersOf.get(pool);
    if (known != null) {
      return known;
    }
    List<TDCParser.OpenCloseElementContext> out = new ArrayList<>();
    poolMembersOf.put(pool, out);
    // What a member of THIS pool may name in an `if=`: the pool's own names, filled in as the walk
    // leaves it. A condition naming an env column is not merely out of scope — the pool is built
    // before any row exists, so it is constant-false on every member, and the column it guards
    // came out empty on every row.
    String poolName = attributes(pool.attr()).get("name");
    List<String> scope = new ArrayList<>();
    poolScopes.put(pool, scope);
    Long size = null;
    try {
      long n = Long.parseLong(Whitespace.trim(attributes(pool.attr()).getOrDefault("count", "")));
      size = n > 0 ? n : null;
    } catch (NumberFormatException e) {
      // A malformed count is TDC223's business.
    }
    for (TDCParser.ElementContext member : pool.content().element()) {
      TDCParser.OpenCloseElementContext inner = member.openCloseElement();
      if (inner == null) {
        continue;
      }
      String tag = inner.name.getText();
      if (isDeclarationTag(tag)) {
        poolMemberNodes.add(inner);
        poolMemberOwner.put(inner, pool);
        poolMemberScope.put(inner, scope);
        poolMemberPool.put(inner, poolName == null ? "" : Whitespace.trim(poolName));
        if (size != null) {
          poolMemberSize.put(inner, size);
        }
        out.add(inner);
      } else if ("uniq".equals(tag) || "distinct".equals(tag)) {
        int wrapped = 0;
        for (TDCParser.ElementContext w : inner.content().element()) {
          TDCParser.OpenCloseElementContext node = w.openCloseElement();
          if (node == null || !isDeclarationTag(node.name.getText())) {
            continue;
          }
          wrapped++;
          poolMemberNodes.add(node);
          poolMemberOwner.put(node, pool);
          poolMemberScope.put(node, scope);
          poolMemberPool.put(node, poolName == null ? "" : Whitespace.trim(poolName));
          if (size != null) {
            poolMemberSize.put(node, size);
          }
          out.add(node);
        }
      }
    }
    return out;
  }

  /** The members of each pool, registered once — see poolMembers. */
  private final Map<TDCParser.OpenCloseElementContext, List<TDCParser.OpenCloseElementContext>>
      poolMembersOf = new java.util.IdentityHashMap<>();

  private static boolean isDeclarationTag(String tag) {
    return "sequence".equals(tag) || "mix".equals(tag) || "switch".equals(tag);
  }

  /** Field names per pool, gathered before the members are walked. */
  private void collectPoolFields(TDCParser.OpenCloseElementContext env) {
    for (TDCParser.ElementContext child : env.content().element()) {
      TDCParser.OpenCloseElementContext open = child.openCloseElement();
      if (open == null || !"pool".equals(open.name.getText())) {
        continue;
      }
      String name = attributes(open.attr()).get("name");
      if (name == null || Whitespace.trim(name).isEmpty()) {
        continue;
      }
      List<String> fields = new ArrayList<>();
      for (TDCParser.ElementContext member : open.content().element()) {
        TDCParser.OpenCloseElementContext inner = member.openCloseElement();
        if (inner == null) {
          continue;
        }
        String tag = inner.name.getText();
        if (isDeclarationTag(tag)) {
          addFieldName(fields, inner);
        } else if ("uniq".equals(tag) || "distinct".equals(tag)) {
          for (TDCParser.ElementContext w : inner.content().element()) {
            TDCParser.OpenCloseElementContext wrapped = w.openCloseElement();
            if (wrapped != null) {
              addFieldName(fields, wrapped);
            }
          }
        }
      }
      poolFields.put(name, fields);
    }
  }

  /**
   * The values each pool field can hold, where the config says them outright.
   *
   * <p>A member whose body is one unnamed {@code <gen type="text" value="A,B">} produces nothing
   * but {@code A} and {@code B}, so the set recorded here is a SUPERSET of what the built pool
   * will hold — a pool of two members drawn from three values holds at most two of them. That
   * direction is what TDC225 needs: a value outside the superset can match no member, whatever
   * the draw turns out to be.
   */
  private void collectPoolFieldValues(TDCParser.OpenCloseElementContext env) {
    for (TDCParser.ElementContext child : env.content().element()) {
      TDCParser.OpenCloseElementContext open = child.openCloseElement();
      if (open == null || !"pool".equals(open.name.getText())) {
        continue;
      }
      String name = attributes(open.attr()).get("name");
      if (name == null || Whitespace.trim(name).isEmpty()) {
        continue;
      }
      Map<String, List<String>> fields = new LinkedHashMap<>();
      for (TDCParser.OpenCloseElementContext member : poolMemberNodesOf(open)) {
        String field = attributes(member.attr()).get("name");
        if (field == null || Whitespace.trim(field).isEmpty()) {
          continue;
        }
        List<String> values = literalTextValues(member);
        if (values != null) {
          fields.put(field, values);
        }
      }
      poolFieldValues.put(name, fields);
    }
  }

  /** Every declaration inside a pool, flattened, without recording it as a member node. */
  private List<TDCParser.OpenCloseElementContext> poolMemberNodesOf(
      TDCParser.OpenCloseElementContext pool) {
    List<TDCParser.OpenCloseElementContext> out = new ArrayList<>();
    for (TDCParser.ElementContext member : pool.content().element()) {
      TDCParser.OpenCloseElementContext inner = member.openCloseElement();
      if (inner == null) {
        continue;
      }
      String tag = inner.name.getText();
      if (isDeclarationTag(tag)) {
        out.add(inner);
      } else if ("uniq".equals(tag) || "distinct".equals(tag)) {
        for (TDCParser.ElementContext w : inner.content().element()) {
          TDCParser.OpenCloseElementContext node = w.openCloseElement();
          if (node != null && isDeclarationTag(node.name.getText())) {
            out.add(node);
          }
        }
      }
    }
    return out;
  }

  /** The literal {@code value=} list of a member whose body is a single plain text gen. */
  private static List<String> literalTextValues(TDCParser.OpenCloseElementContext member) {
    List<Map<String, String>> gens = new ArrayList<>();
    for (TDCParser.ElementContext child : member.content().element()) {
      TDCParser.SelfClosingElementContext self = child.selfClosingElement();
      TDCParser.OpenCloseElementContext open = child.openCloseElement();
      String tag = self != null ? self.name.getText() : open == null ? null : open.name.getText();
      if ("gen".equals(tag)) {
        gens.add(self != null ? attributes(self.attr()) : attributes(open.attr()));
      }
    }
    if (gens.size() != 1 || gens.get(0).containsKey("name")) {
      return null;
    }
    return finiteTextValues(gens.get(0));
  }

  /**
   * Every pool named by a {@code <gen type="pool" value="…">}, anywhere under {@code <env>}.
   *
   * <p>Collected in one descent rather than tallied during the walk, because a reference may stand
   * above the pool it names and TDC231 has to know about it by the time that pool is reached.
   */
  private void collectPoolReferences(TDCParser.OpenCloseElementContext node) {
    for (TDCParser.ElementContext child : node.content().element()) {
      TDCParser.SelfClosingElementContext self = child.selfClosingElement();
      TDCParser.OpenCloseElementContext open = child.openCloseElement();
      String tag = self != null ? self.name.getText() : open == null ? null : open.name.getText();
      if (tag == null) {
        continue;
      }
      if ("gen".equals(tag)) {
        Map<String, String> attrs =
            self != null ? attributes(self.attr()) : attributes(open.attr());
        if ("pool".equals(attrs.get("type"))) {
          poolsRead.add(Whitespace.trim(attrs.getOrDefault("value", "")));
        }
        continue;
      }
      if (open != null) {
        collectPoolReferences(open);
      }
    }
  }

  /**
   * A pool nobody draws from.
   *
   * <p>A warning rather than an error, on the same reasoning as TDC234: the config runs, and every
   * row is exactly what it would have been. What it costs is the build — a pool is computed in
   * full before the first row and held in memory for the whole run — so an unread {@code
   * count="50000"} is paid for and thrown away. It is also the shape a rename leaves behind, where
   * the reference points at a new pool and the old one sits there looking deliberate.
   */
  private void checkPoolIsRead(TDCParser.OpenCloseElementContext pool) {
    String name = attributes(pool.attr()).get("name");
    if (name == null || Whitespace.trim(name).isEmpty() || poolsRead.contains(name)) {
      return;
    }
    warn("TDC231",
        "pool \"" + name + "\" is never drawn from",
        "A pool is built in full before the first row and kept in memory for the whole run, so an "
            + "unread one costs its members for nothing. Read it with <gen type=\"pool\" value=\""
            + name + "\"/>, or remove it.",
        line(pool), column(pool));
  }

  /**
   * What one member contributes to its pool's field list.
   *
   * <p>Usually its own name. A member that is itself a reference to another pool contributes that
   * pool's fields under its name instead — {@code at} pointing at {@code Clinics} gives {@code
   * at.city}, and no bare {@code at}, because a record has no value to print. Only pools declared
   * ABOVE are visible, which is exactly what the engine can compute.
   */
  private void addFieldName(List<String> fields, TDCParser.OpenCloseElementContext node) {
    String field = attributes(node.attr()).get("name");
    if (field == null || Whitespace.trim(field).isEmpty()) {
      return;
    }
    String target = memberPoolRef(node);
    List<String> nested = target == null ? null : poolFields.get(target);
    if (nested == null) {
      fields.add(field);
      addNamedGens(fields, field, node);
      return;
    }
    for (String inner : nested) {
      fields.add(field + "." + inner);
    }
  }

  /**
   * A COMPOUND member publishes Name.Field for each of its named gens, the ones in a
   * {@code <distinct>} too, and the pool exposes those under the same dotted name — the engine
   * does it, so the CLI must accept it. ${{Seen.addr.city}} printed Paris on a run and was TDC193
   * on a check.
   */
  private void addNamedGens(
      List<String> fields, String member, TDCParser.OpenCloseElementContext body) {
    for (TDCParser.ElementContext child : body.content().element()) {
      GenNode gen = genNodeOf(child);
      if (gen != null) {
        String sub = Whitespace.trim(attributes(gen.attrs()).getOrDefault("name", ""));
        if (!sub.isEmpty()) {
          fields.add(member + "." + sub);
        }
        continue;
      }
      TDCParser.OpenCloseElementContext inner = child.openCloseElement();
      if (inner != null && "distinct".equals(inner.name.getText())) {
        addNamedGens(fields, member, inner);
      }
    }
  }

  /**
   * A member that draws from another pool may only name a pool declared ABOVE.
   *
   * <p>The engine builds pools in declaration order, so this is not a style rule: a pool named
   * below has no table yet when this one is computed, and a pool naming itself never would. Both
   * used to pass validation and produce a member with no fields, which surfaced far away as "not a
   * field of R" — blaming the line that reads for a mistake made in the declaration.
   *
   * <p>Declaration order is also the entire cycle check: a cycle cannot be written down.
   */
  private void checkPoolMemberRefs(
      TDCParser.OpenCloseElementContext pool, List<String> above) {
    String poolName = attributes(pool.attr()).getOrDefault("name", "");
    for (TDCParser.OpenCloseElementContext member : poolMembers(pool)) {
      String target = memberPoolRef(member);
      if (target == null || above.contains(target)) {
        continue;
      }
      boolean itself = target.equals(poolName);
      String message =
          itself
              ? "pool \"" + poolName + "\" draws from itself"
              : "pool \"" + poolName + "\" draws from \"" + target
                  + "\", which is not declared above it";
      String hint =
          itself
              ? "A pool is built before its own members exist, so there is nothing to draw. "
              : "Pools are built in declaration order, so a pool can only read the pools above "
                  + "it. Move \"" + target + "\" above \"" + poolName + "\". ";
      error(
          "TDC236",
          message,
          hint + "That order is also why a cycle between pools cannot be written down.",
          line(member),
          column(member));
    }
  }

  /** The pool a member draws from, when the member is a {@code <gen type="pool">}. */
  static String memberPoolRef(TDCParser.OpenCloseElementContext node) {
    for (TDCParser.ElementContext child : node.content().element()) {
      TDCParser.SelfClosingElementContext self = child.selfClosingElement();
      TDCParser.OpenCloseElementContext open = child.openCloseElement();
      String tag = self != null ? self.name.getText() : open == null ? null : open.name.getText();
      if (!"gen".equals(tag)) {
        continue;
      }
      Map<String, String> attrs = self != null ? attributes(self.attr()) : attributes(open.attr());
      if (!"pool".equals(attrs.get("type"))) {
        continue;
      }
      return Whitespace.trim(attrs.getOrDefault("value", ""));
    }
    return null;
  }

  /**
   * A {@code <pool>}'s own attributes and the tags it may hold.
   *
   * <p>What is inside a legal child is NOT checked here — the pool's members go through the same
   * checks the top level gets, which is the whole point of the construct.
   */
  private void checkPool(TDCParser.OpenCloseElementContext node) {
    Map<String, String> attrs = attributes(node.attr());
    int line = line(node);
    int column = column(node);
    String name = attrs.get("name");
    if (name == null || Whitespace.trim(name).isEmpty()) {
      error("TDC222", "<pool> has no name",
          "A pool is read by name: <pool name=\"Doctors\" count=\"30\">, then "
              + "<gen type=\"pool\" value=\"Doctors\"/>.",
          line, column);
    }

    String raw = attrs.get("count");
    if (RowPool.declaresLifetime(attrs)) {
      // per= and count= after the name, as the reference reads them: a per-row pool's count may
      // name a column, and the walk has just told the pool which are declared above it.
      checkRowPoolLifetime(node, visibleRowColumns(attrs, declaredOrder));
    } else if (raw == null || Whitespace.trim(raw).isEmpty()) {
      String shown = name == null || Whitespace.trim(name).isEmpty() ? "" : " name=\"" + name + "\"";
      error("TDC222", "<pool" + shown + "> has no count",
          "count is how many members the table holds — thirty doctors for two thousand "
              + "patients: count=\"30\".",
          line, column);
    } else {
      checkPoolCount(raw, line, column);
    }

    for (TDCParser.ElementContext child : node.content().element()) {
      TDCParser.OpenCloseElementContext inner = child.openCloseElement();
      String reason = inner == null ? null : forbiddenInPool(inner.name.getText());
      if (reason == null) {
        continue;
      }
      error("TDC230", "<" + inner.name.getText() + "> cannot live inside a <pool>", reason + ".",
          line(inner), column(inner));
    }
  }

  /**
   * The per-row pools of an {@code <env>}, by name, with the fields each publishes and the ones
   * that can be a list on one member.
   *
   * <p>Built again for every row and owned by it, a per-row pool is read three ways that differ
   * from a run-wide pool: its members may read the row's columns declared above it, the row
   * reads it back by its fields from everything below, and nothing draws from it (TDC319). A
   * group pool is collected here too: read the same two ways, it may also be drawn from by a row
   * below it, since every row of a group has one table to take a member out of.
   */
  private void collectRowPools(
      TDCParser.OpenCloseElementContext env, Map<String, List<String>> poolLists) {
    for (TDCParser.ElementContext child : env.content().element()) {
      TDCParser.OpenCloseElementContext open = child.openCloseElement();
      if (open == null
          || !"pool".equals(open.name.getText())
          || !RowPool.declaresLifetime(attributes(open.attr()))) {
        continue;
      }
      String raw = attributes(open.attr()).get("name");
      String name = raw == null ? "" : Whitespace.trim(raw);
      if (name.isEmpty()) {
        continue;
      }
      Set<String> listFields = new LinkedHashSet<>(poolLists.getOrDefault(name, List.of()));
      List<String> fields = poolFields.get(raw);
      Map<String, String> attrs = attributes(open.attr());
      String per = Whitespace.trim(attrs.getOrDefault("per", ""));
      boolean group = attrs.containsKey("renew") || (!per.isEmpty() && !"row".equals(per));
      rowPools.put(
          name, new RowPoolInfo(fields == null ? List.of() : fields, listFields, group));
    }
  }

  /**
   * Every name that is a list, and every field of every per-row pool. An expression's list
   * functions read these as elements.
   */
  private void collectListColumns(
      TDCParser.OpenCloseElementContext env, Map<String, List<String>> poolLists) {
    for (Map.Entry<String, RowPoolInfo> pool : rowPools.entrySet()) {
      for (String field : pool.getValue().fields()) {
        listColumns.add(pool.getKey() + "." + field);
      }
    }
    listColumns.addAll(ListNames.inColumns(env, poolLists));
  }

  /**
   * The declarations of a pool or of an {@code <env>}, a level of {@code <uniq>}/{@code <distinct>}
   * looked through.
   */
  static List<TDCParser.OpenCloseElementContext> memberNodes(
      TDCParser.OpenCloseElementContext pool) {
    List<TDCParser.OpenCloseElementContext> out = new ArrayList<>();
    for (TDCParser.ElementContext child : pool.content().element()) {
      TDCParser.OpenCloseElementContext open = child.openCloseElement();
      if (open == null) {
        continue;
      }
      String tag = open.name.getText();
      if (isDeclarationTag(tag)) {
        out.add(open);
      } else if ("uniq".equals(tag) || "distinct".equals(tag)) {
        for (TDCParser.ElementContext inner : open.content().element()) {
          TDCParser.OpenCloseElementContext wrapped = inner.openCloseElement();
          if (wrapped != null) {
            out.add(wrapped);
          }
        }
      }
    }
    return out;
  }

  /**
   * The walk reaches a per-row pool, before its members: what needs the row's columns declared
   * above it is checked here, and its members are told they may read them.
   */
  private void enterRowPool(
      TDCParser.OpenCloseElementContext env, TDCParser.OpenCloseElementContext pool) {
    Map<String, String> poolAttrs = attributes(pool.attr());
    List<String> rowColumns = visibleRowColumns(poolAttrs, declaredOrder);
    readKeyAsPrinted(groupColumn(poolAttrs));
    String poolName = poolAttrs.getOrDefault("name", "");
    // A renew= condition decides which table a row gets, so it may read only what is built before
    // the pool — the rule <gen if=> follows, with the same code for a name below. Read against the
    // run's names: the walk may still hold the scope of a pool member walked last.
    String renew = poolAttrs.get("renew");
    if (renew != null && !Whitespace.trim(renew).isEmpty()) {
      int[] where = at(pool, "renew");
      List<String> scope = exprScope;
      exprScope = null;
      checkExpressionAt(Whitespace.trim(renew), where[0], where[1], "renew= expression", "a");
      deferBuildCondition(Whitespace.trim(renew), where[0], where[1], null, "renew");
      exprScope = scope;
    }
    checkRowPoolFieldNames(pool, poolName, rowColumns);
    checkMeasuredKey(env, pool);
    rowPoolColumns.put(Whitespace.trim(poolName), rowColumns);
    if (groupColumn(poolAttrs) == null) {
      rowReadingPools.add(Whitespace.trim(poolName));
    }
    poolSees.put(pool, rowColumns);
  }

  /** The walk is past a per-row pool's members: the row reads it, by its fields, from here on. */
  private void leaveRowPool(TDCParser.OpenCloseElementContext pool) {
    String poolName = Whitespace.trim(attributes(pool.attr()).getOrDefault("name", ""));
    RowPoolInfo info = rowPools.get(poolName);
    if (info == null) {
      return;
    }
    List<String> names = new ArrayList<>();
    for (String field : info.fields()) {
      names.add(poolName + "." + field);
    }
    names.add(poolName + "._length");
    if (info.group()) {
      names.add(poolName + "._renewed");
    }
    for (String name : names) {
      declaredNames.add(name);
      declaredOrder.add(name);
    }
  }

  /**
   * The row's columns a pool with a lifetime may read: every column declared above it, except
   * under {@code per="Day"}, where a table is shared by rows that differ in everything but Day —
   * so its members see Day alone. A Day that is not declared above leaves nothing; TDC317 says
   * why.
   */
  private static List<String> visibleRowColumns(
      Map<String, String> attrs, java.util.Collection<String> declared) {
    String per = groupColumn(attrs);
    if (per != null) {
      return declared.contains(per) ? new ArrayList<>(List.of(per)) : new ArrayList<>();
    }
    return new ArrayList<>(declared);
  }

  /**
   * The column a {@code per="Day"} pool shares its table by; {@code null} for {@code per="row"} and
   * {@code renew=}.
   */
  private static String groupColumn(Map<String, String> attrs) {
    String per = Whitespace.trim(attrs.getOrDefault("per", ""));
    return attrs.containsKey("renew") || per.isEmpty() || "row".equals(per) ? null : per;
  }

  /**
   * Inside a {@code per="Day"} pool {@code parent="Day.…"} is asked about the Day the rows share,
   * which is the one they print, so TDC216 looks at the printed values there. What Day drew comes
   * back when the walk leaves the pool.
   */
  private void readKeyAsPrinted(String per) {
    if (per == null || drawnValues.remove(per) == null) {
      return;
    }
    List<String> printed = finiteValues.get(per);
    if (printed != null) {
      drawnValues.put(per, printed);
    }
  }

  /**
   * TDC240: a member of a {@code per="Day"} pool measures a date from a Day that prints no whole
   * date.
   *
   * <p>The rows of one Day share the table because they print the same Day, so the members measure
   * from what it prints. {@code DD.MM} prints alike on the same day of two years, and there is no
   * one date behind it.
   */
  private void checkMeasuredKey(
      TDCParser.OpenCloseElementContext env, TDCParser.OpenCloseElementContext pool) {
    String per = groupColumn(attributes(pool.attr()));
    String format = per == null ? null : halfPrintedDate(env, per);
    if (format == null) {
      return;
    }
    List<GenNode> gens = new ArrayList<>();
    memberNodes(pool).forEach(member -> gensWithin(member, gens));
    for (GenNode gen : gens) {
      Map<String, String> attrs = attributes(gen.attrs());
      if (!"date".equals(attrs.get("type")) || !per.equals(Whitespace.trim(attrs.getOrDefault("of", "")))) {
        continue;
      }
      int[] at = at(gen.attrs(), "of", gen.line(), gen.column());
      error("TDC240",
          "of=\"" + per + "\" measures from a date that format=\"" + format
              + "\" does not print whole",
          "Every row that prints the same " + per + " shares this pool's table, so a member"
              + " measures from what " + per + " prints. Print the year in four digits, the month"
              + " and the day: format=\"YYYY-MM-DD\".",
          at[0], at[1]);
    }
  }

  /**
   * The {@code format=} of the date column {@code name}, when it leaves out the year or a part of
   * the date; null otherwise.
   */
  private String halfPrintedDate(TDCParser.OpenCloseElementContext env, String name) {
    for (TDCParser.ElementContext child : env.content().element()) {
      TDCParser.OpenCloseElementContext sequence = child.openCloseElement();
      if (sequence == null
          || !"sequence".equals(sequence.name.getText())
          || !name.equals(Whitespace.trim(attributes(sequence.attr()).getOrDefault("name", "")))) {
        continue;
      }
      // A value put together from several parts is text, and is read as text.
      List<GenNode> gens = new ArrayList<>();
      gensWithin(sequence, gens);
      if (gens.size() != 1 || hasDataLiteral(sequence)) {
        return null;
      }
      Map<String, String> attrs = attributes(gens.get(0).attrs());
      String format = Whitespace.trim(attrs.getOrDefault("format", ""));
      boolean half =
          "date".equals(attrs.get("type"))
              && !format.isEmpty()
              && io.github.nickliapin.tdc.date.DateFormatter.printedParts(format) == 0;
      return half ? format : null;
    }
    return null;
  }

  /** Every {@code <gen>} inside an element, at any depth. */
  private void gensWithin(TDCParser.OpenCloseElementContext element, List<GenNode> out) {
    for (TDCParser.ElementContext child : element.content().element()) {
      GenNode gen = genNodeOf(child);
      if (gen != null) {
        out.add(gen);
      }
      if (child.openCloseElement() != null) {
        gensWithin(child.openCloseElement(), out);
      }
    }
  }

  /**
   * TDC320: a member named like a row column declared above the pool.
   *
   * <p>Inside the pool both are readable, so {@code Id} would be the member's field in one
   * expression and the row's column in the reader's head. Refused rather than resolved by a
   * precedence rule nobody reads.
   */
  private void checkRowPoolFieldNames(
      TDCParser.OpenCloseElementContext pool, String poolName, List<String> rowColumns) {
    for (TDCParser.OpenCloseElementContext member : memberNodes(pool)) {
      String field = Whitespace.trim(attributes(member.attr()).getOrDefault("name", ""));
      if (field.isEmpty() || !rowColumns.contains(field)) {
        continue;
      }
      int[] at = at(member, "name");
      error("TDC320",
          "\"" + field + "\" in per-row pool \"" + poolName + "\" is also a column of the row",
          "Inside the pool a name that is not one of its fields reads the row's column, so \""
              + field + "\" would mean two things. Rename the field.",
          at[0], at[1]);
    }
  }

  /**
   * {@code per=} and {@code count=} of a pool that lives per row.
   *
   * <p>A run-wide pool's count is "how big is the table"; a per-row pool's is "how many members
   * does THIS row get", so it reads differently: zero is allowed, a range draws per row, and a
   * column declared above can say it row by row. Anything else is TDC318 — a count that cannot be
   * read is a pool that cannot be built.
   */
  private void checkRowPoolLifetime(
      TDCParser.OpenCloseElementContext pool, List<String> rowColumns) {
    Map<String, String> attrs = attributes(pool.attr());
    String per = attrs.get("per");
    String renew = attrs.get("renew");
    if (per != null && renew != null) {
      int[] at = at(pool, "renew");
      error("TDC322", "per= and renew= give one pool two lifetimes",
          "per=\"Day\" shares one table among the rows that hold the same Day; renew=\"…\" starts"
              + " a new table on every row where the condition holds. Keep the one you mean.",
          at[0], at[1]);
      return;
    }
    if (renew != null && Whitespace.trim(renew).isEmpty()) {
      int[] at = at(pool, "renew");
      error("TDC323", "renew= has no condition",
          "renew= takes a condition, as if= does: renew=\"Event == 'restock'\" starts a new table"
              + " on every row where it holds, and the first row always starts one.",
          at[0], at[1]);
      return;
    }
    String key = per == null ? "" : Whitespace.trim(per);
    if (per != null && !"row".equals(key) && !rowColumns.contains(key)) {
      int[] at = at(pool, "per");
      error("TDC317",
          key.isEmpty() || !key.matches("[A-Za-z_][A-Za-z0-9_]*")
              ? "per=\"" + key + "\" is not how long a pool can live"
              : "per=\"" + key + "\" names no column declared above the pool",
          "Without per= a pool is built once for the whole run. per=\"row\" builds it again for"
              + " every row; per=\"Day\", with Day a column declared above, builds one table for"
              + " every value of Day and shares it among the rows that hold it.",
          at[0], at[1]);
      return;
    }
    String raw = attrs.getOrDefault("count", "");
    RowPool.Count count = RowPool.parseCount(raw);
    // A table shared by every row with the same Day has no one row to read its size from.
    if (per != null && !"row".equals(key) && count instanceof RowPool.Column column) {
      int[] at = at(pool, "count");
      error("TDC318",
          "count=\"" + raw + "\" reads a column, and a pool per value of " + key
              + " has no one row to read it on",
          "Every row holding the same " + key + " shares the table, and they need not agree on "
              + column.column() + ". Give the size as a number, count=\"3\", or a range drawn per"
              + " value, count=\"1..4\".",
          at[0], at[1]);
      return;
    }
    if (count != null
        && (!(count instanceof RowPool.Column column) || rowColumns.contains(column.column()))) {
      return;
    }
    int[] at = at(pool, "count");
    error("TDC318",
        count instanceof RowPool.Column
            ? "count=\"" + raw + "\" names no column declared above the pool"
            : "count=\"" + raw + "\" is not a number of members for one row",
        "A per-row pool takes count=\"3\", count=\"1..4\" (the smaller bound first) or the name of"
            + " a column declared above it, whose whole number sizes each row — from 0 to "
            + grouped(RowPool.MAX_MEMBERS) + ".",
        at[0], at[1]);
  }

  /**
   * TDC321: a list field of a per-row pool read outside an {@code each} over that pool.
   *
   * <p>{@code Lines.qty} outside {@code each} is the list of every member's qty. When {@code tags}
   * is itself a list on a member, {@code Lines.tags} would be a list of lists, and a line has no
   * way to print one. Inside {@code each="Lines"} it is one member's list, which prints like any
   * other.
   */
  private void checkRowPoolListRefs(String text, List<String> walked, int line, int column) {
    if (rowPools.isEmpty()) {
      return;
    }
    java.util.regex.Matcher m = INTERPOLATION.matcher(text);
    while (m.find()) {
      String ref = Whitespace.trim(m.group(1).split("\\|", -1)[0]);
      int dot = ref.indexOf('.');
      if (dot < 0) {
        continue;
      }
      String pool = ref.substring(0, dot);
      String field = ref.substring(dot + 1);
      RowPoolInfo info = rowPools.get(pool);
      if (info == null || !info.listFields().contains(field) || walked.contains(pool)) {
        continue;
      }
      error("TDC321",
          "${{" + ref + "}} can be a list on one member of \"" + pool
              + "\", so outside an each over the pool it is a list of lists",
          "Print it inside <line each=\"" + pool + "\">, where it is one member's list.",
          line, column);
    }
  }

  /** A pool that is far too big is a typo for the ROW count often enough to be worth saying. */
  private void checkPoolCount(String raw, int line, int column) {
    long count;
    try {
      count = Numbers.wholeLong(raw);
    } catch (NumberFormatException e) {
      count = 0;
    }
    if (count < 1) {
      error("TDC223", "<pool> count \"" + raw + "\" is not a whole number of members",
          "Use a whole number of at least 1 — a pool of nothing has no member to hand out.",
          line, column);
    } else if (count > Pool.MAX_MEMBERS) {
      error("TDC235",
          "<pool> holds " + grouped(count) + " members — more than the "
              + grouped(Pool.MAX_MEMBERS) + " a pool may hold",
          "A pool is kept in memory for the whole run (measured: ~320 bytes a member with four "
              + "fields), so this would cost hundreds of megabytes before the first row. If you "
              + "meant the number of ROWS, that is count on <env>.",
          line, column);
    } else if (count > Pool.WARN_MEMBERS) {
      warn("TDC234",
          "<pool> holds " + grouped(count) + " members and stays in memory for the whole run",
          "Measured at ~320 bytes a member with four fields — 100,000 members cost about 29 MB. "
              + "It works; it is worth being deliberate about. If you meant the number of ROWS, "
              + "that is count on <env>.",
          line, column);
    }
  }

  private static String grouped(long value) {
    return String.format(java.util.Locale.ROOT, "%,d", value);
  }

  private static String forbiddenInPool(String tag) {
    return switch (tag) {
      case "block" -> "a pool has no output of its own — it is a table other columns read";
      case "before", "after", "before_block", "after_block", "delimiter_block", "before_line",
          "after_line", "delimiter_line" ->
          "fixtures describe a file, and a pool is not written to one";
      case "pool" -> "a pool stays a flat table — point one pool at another instead of nesting them";
      default -> null;
    };
  }

  /**
   * TDC319 for a reference to a per-row pool. Not "unknown pool": it is declared, and saying
   * otherwise would send the reader looking for a typo. It is the row's own list, with no single
   * member for a reference to take.
   */
  private void perRowPoolDrawn(String poolName, int line, int column) {
    error("TDC319",
        "<gen type=\"pool\"> draws from \"" + poolName + "\", which is built per row",
        "A per-row pool belongs to its row whole. Read its fields as ${{" + poolName
            + ".field}}, count its members with ${{" + poolName + "._length}}, or print them"
            + " one per line with <line each=\"" + poolName + "\">.",
        line, column);
  }

  /** Publish {@code Ref.field} for a {@code <gen type="pool">}. */
  private void registerPoolReference(TDCParser.OpenCloseElementContext sequence, String name) {
    for (String poolName : checkPoolReferences(sequence, null)) {
      for (String field : poolFields.get(poolName)) {
        // Declared above whatever follows, like the reference itself: of="ADay.ddate" measures
        // from a field of a record drawn a few columns up.
        declare(name + "." + field);
      }
      // The reference itself is a record, not a value: nothing to print.
      valuelessNames.add(name);
      poolReferences.add(name);
    }
  }

  /**
   * Is this a name something declared above can be read by: a column, {@code Name.field} of a record
   * or of a pool with {@code per=}, a flag column, or a built-in such as {@code _count}?
   */
  private boolean known(String name) {
    return declaredNames.contains(name) || Checks.isRowBuiltin(name);
  }

  /**
   * What each {@code <gen type="pool">} of a sequence names: the pool, and its filter. Returns the
   * declared pools it draws from. {@code enclosing} is the pool the sequence is a member of, whose
   * fields are what a filter written there reads; null at the top level.
   */
  private List<String> checkPoolReferences(
      TDCParser.OpenCloseElementContext sequence, String enclosing) {
    List<String> drawn = new ArrayList<>();
    for (TDCParser.ElementContext child : sequence.content().element()) {
      TDCParser.SelfClosingElementContext self = child.selfClosingElement();
      TDCParser.OpenCloseElementContext open = child.openCloseElement();
      String tag = self != null ? self.name.getText() : open == null ? null : open.name.getText();
      if (!"gen".equals(tag)) {
        continue;
      }
      Map<String, String> attrs =
          self != null ? attributes(self.attr()) : attributes(open.attr());
      if (!"pool".equals(attrs.get("type"))) {
        continue;
      }
      int line = self != null ? line(self) : line(open);
      int column = self != null ? column(self) : column(open);
      String poolName = Whitespace.trim(attrs.getOrDefault("value", ""));
      RowPoolInfo lived = rowPools.get(poolName);
      if (lived != null && lived.group() && enclosing != null) {
        // A pool's members are drawn before the rows they would read a group from exist, or —
        // inside another pool with a lifetime — from tables of their own; there is no group here.
        // Said member by member, where each one is walked, as the reference says it.
        error("TDC319",
            "<gen type=\"pool\"> inside a pool draws from \"" + poolName
                + "\", which is shared by a group of rows",
            "A group pool's table belongs to the rows of a group, and a pool's members are not"
                + " rows. Draw from \"" + poolName + "\" in a <sequence> of the row, declared"
                + " below it.",
            line, column);
        continue;
      }
      if (lived != null && lived.group() && !declaredOrder.contains(poolName + "._length")) {
        error("TDC324",
            "<gen type=\"pool\"> draws from \"" + poolName + "\", which is declared below it",
            "A pool shared by a group of rows is built inside the run, row by row, so a column"
                + " reads it only after it: move <pool name=\"" + poolName + "\"> above this"
                + " sequence.",
            line, column);
        continue;
      }
      if (lived != null && !lived.group()) {
        perRowPoolDrawn(poolName, line, column);
        continue;
      }
      List<String> fields = poolFields.get(poolName);
      if (fields == null) {
        // Listed in declaration order, as the reference lists them.
        errorNear("TDC224",
            "<gen type=\"pool\"> draws from \"" + poolName + "\", which is not a declared pool",
            poolFields.isEmpty()
                ? "Declare it first: <pool name=\"…\" count=\"…\"> inside the same <env>."
                : "Declared pools: " + String.join(", ", poolFields.keySet()) + ".",
            line, column,
            Diagnostic.closestMatch(poolName, poolFields.keySet()));
        continue;
      }
      checkPoolFilter(
          attrs, poolName, fields, line, column,
          self != null ? self.attr() : open.attr(), attributes(sequence.attr()).get("name"),
          enclosing);
      drawn.add(poolName);
    }
    return drawn;
  }

  /**
   * What {@code filter=} may name.
   *
   * <p>A qualified {@code Pool.field} says exactly what it means, so a field the pool has not got
   * is a certain mistake. An UNQUALIFIED unknown name is left alone: the expression language reads
   * a bare word as a string literal, which is how {@code filter="c == North"} says "northern only".
   */
  private void checkPoolFilter(
      Map<String, String> attrs,
      String poolName,
      List<String> fields,
      int line,
      int column,
      List<TDCParser.AttrContext> attrNodes,
      String owner,
      String enclosing) {
    String expression = attrs.get("filter");
    if (expression == null || Whitespace.trim(expression).isEmpty()) {
      return;
    }

    // The little language itself. The name checks below are about THIS pool's fields and say
    // nothing about whether the expression is runnable at all.
    int[] site = at(attrNodes, "filter", line, column);
    checkExpressionAt(expression, site[0], site[1], "filter= expression", "a");

    java.util.regex.Matcher dotted = QUALIFIED_NAME.matcher(expression);
    while (dotted.find()) {
      if (!dotted.group(1).equals(poolName) || fields.contains(dotted.group(2))) {
        continue;
      }
      error("TDC226",
          "filter= reads \"" + dotted.group() + "\", but pool \"" + poolName
              + "\" has no field \"" + dotted.group(2) + "\"",
          fields.isEmpty()
              ? "Pool \"" + poolName + "\" declares no fields."
              : "Fields of \"" + poolName + "\": " + String.join(", ", fields) + ".",
          line, column);
    }

    // The columns a filter can also mean: the run's, or — written inside a pool — that pool's own
    // fields, the only names its members read.
    Set<String> visible =
        enclosing == null
            ? envNames
            : new HashSet<>(poolFields.getOrDefault(enclosing, List.of()));
    if (enclosing != null) {
      // A per-row pool's members read the row's columns too.
      visible.addAll(rowPoolColumns.getOrDefault(enclosing, List.of()));
    }
    Set<String> seen = new LinkedHashSet<>();
    java.util.regex.Matcher plain = PLAIN_NAME.matcher(expression);
    while (plain.find()) {
      String word = plain.group();
      if (!seen.add(word) || !fields.contains(word) || !visible.contains(word)) {
        continue;
      }
      error("TDC232",
          "\"" + word + "\" in filter= is both a field of pool \"" + poolName
              + "\" and a sequence — which one is meant is not decidable",
          "Rename one of them. Qualifying one side (\"" + poolName + "." + word
              + "\") does not help: the other \"" + word + "\" still reads as the member's field, "
              + "so the test would compare a value with itself.",
          line, column);
    }

    // The reference's own name is not above itself: a filter reading the member it is choosing has
    // no answer.
    ReadAbove.Scope here = namesHere(owner);
    Set<String> records = new LinkedHashSet<>(valuelessNames);
    ExprReads.Site where = new ExprReads.Site("filter", site[0], site[1]);
    for (ReadAbove.FilterRead read : ReadAbove.filterReads(expression, poolName, fields)) {
      pendingFilters.add(
          new PendingFilter(diagnostics.size(), () -> filterRead(read, here, records, where)));
    }

    // `field == Something` — the one filter shape a check can decide, recognised the same way the
    // engine's fast path recognises it, by looking at the text rather than a parsed tree, so what
    // the reader sees and what is checked are the same thing.
    String[] sides = expression.split("==", -1);
    if (sides.length != 2) {
      return;
    }
    String left = Whitespace.trim(sides[0]);
    String right = Whitespace.trim(sides[1]);
    // `dept == 'North'` is `dept == North` with the word marked as one. Only the bare spelling was
    // read here, so a filter that could never match passed the check and stopped the run.
    String word = fields.contains(left) ? quotedText(right) : null;
    String subject = left;
    if (word == null && fields.contains(right)) {
      word = quotedText(left);
      subject = right;
    }
    if (word != null) {
      String field = subject;
      String literal = word;
      pendingFilters.add(
          new PendingFilter(
              diagnostics.size(),
              () ->
                  neverMatches(
                      Whitespace.trim(expression), poolName, field, literal, line, column, enclosing, true)));
      return;
    }
    if (!PLAIN_NAME.matcher(left).matches() || !PLAIN_NAME.matcher(right).matches()) {
      return;
    }
    boolean leftIsField = fields.contains(left);
    boolean rightIsField = fields.contains(right);
    // Both sides a field compares the candidate with itself, which is a different mistake.
    if (leftIsField == rightIsField) {
      return;
    }
    pendingFilters.add(
        new PendingFilter(
            diagnostics.size(),
            () ->
                neverMatches(
                    Whitespace.trim(expression), poolName, leftIsField ? left : right,
                    leftIsField ? right : left, line, column, enclosing, false)));
  }

  /** The complaint about one put-aside read of a {@code filter=}, or null. */
  private Diagnostic filterRead(
      ReadAbove.FilterRead read, ReadAbove.Scope here, Set<String> records, ExprReads.Site site) {
    String below = ReadAbove.declaredBelow(read.name(), here, declaredOrder);
    if (below != null) {
      return notDeclaredAbove(below, "filter=", here, site.line(), site.column());
    }
    ExprReads.Read word = new ExprReads.Read(read.name(), null, false);
    if (word.text().equals(word.root()) && !read.listed()) {
      return null; // a bare word may be meant as text
    }
    ExprReads.Outcome outcome =
        ExprReads.settle(word, new ExprReads.VisibleNames(here.above(), records, Map.of()), site);
    return outcome.settled()
        ? outcome.complaint()
        : PoolReads.tableRead(word, read.listed(), poolTables(), site);
  }

  /** The pools built once for the run: tables, of which no row has a column. */
  private List<String> poolTables() {
    return poolFields.keySet().stream().filter(name -> !rowPools.containsKey(name)).toList();
  }

  /** The names readable where the walk stands — see {@link #namesHere(String)}. */
  private ReadAbove.Scope namesHere() {
    return namesHere(null);
  }

  /**
   * The names readable where the walk stands: in a pool its own members above this one, and — in a
   * pool with a lifetime — the row's columns above the pool; otherwise the run's. {@code except} is
   * a sequence to leave out with its fields, or null.
   */
  private ReadAbove.Scope namesHere(String except) {
    java.util.function.Predicate<String> kept =
        name -> except == null || !(name.equals(except) || name.startsWith(except + "."));
    if (walkedPool == null) {
      return new ReadAbove.Scope(
          declaredOrder.stream().filter(kept).toList(), null, List.of(), null);
    }
    String pool = poolNameOf(walkedPool);
    List<String> row = rowPoolColumns.getOrDefault(pool, List.of());
    List<String> above = new ArrayList<>(row);
    above.addAll(declaredOrder.subList(poolOrderFrom, declaredOrder.size()));
    above.removeIf(kept.negate());
    List<String> all = new ArrayList<>(row);
    all.addAll(poolFields.getOrDefault(pool, List.of()));
    return new ReadAbove.Scope(
        above,
        all,
        memberReferences.computeIfAbsent(pool, k -> new LinkedHashSet<>()),
        rowPoolHere());
  }

  private static String poolNameOf(TDCParser.OpenCloseElementContext pool) {
    return Whitespace.trim(attributes(pool.attr()).getOrDefault("name", ""));
  }

  /** TDC240 for a name read at {@code where} before it is built. */
  private static Diagnostic notDeclaredAbove(
      String name, String where, ReadAbove.Scope scope, int line, int column) {
    return Diagnostic.error(
        "TDC240",
        "\"" + name + "\" in " + where + " is not a sequence declared above this one",
        ReadAbove.isBelowPool(name, scope)
            ? ReadAbove.moveAbovePool(name)
            : scope.above().isEmpty()
                ? "It is read while this column is being built, so the column it names has to come "
                    + "first."
                : "Declared above: " + candidates(scope.above(), 6) + ".",
        line,
        column);
  }

  /**
   * The <code>${{…}}</code> of every {@code <data>} inside a {@code <case>}, spliced back where the
   * tag stood, so a reader gets them in the order the file reads.
   *
   * <p>A case is built with its column, so a name declared below it is refused as surely as one
   * nobody declared: the in-memory engine printed the braces. Inside a {@code <pool>} the names are
   * the pool's own.
   */
  private void runPendingCaseData() {
    int shift = 0;
    for (PendingData item : pendingCaseData) {
      ReadAbove.Scope scope = item.scope();
      int before = diagnostics.size();
      List<String> around = ReadAbove.namesAround(scope, declaredOrder);
      withNames(
          new ReadAbove.Scope(
              scope.above(), scope.all() == null ? null : around, scope.poolReferences(), null),
          () -> checkInterpolationNames(item.text(), item.line(), item.column()));
      Set<String> names = customInject ? Set.of() : ReadAbove.addressColumns(item.text());
      for (String name : names) {
        String below =
            around.contains(name)
                ? ReadAbove.declaredBelow(name, scope, declaredOrder)
                : null;
        if (below != null) {
          diagnostics.add(
              notDeclaredAbove(below, "<data>", scope, item.line(), item.column()));
        }
      }
      List<Diagnostic> tail = diagnostics.subList(before, diagnostics.size());
      List<Diagnostic> found = new ArrayList<>(tail);
      tail.clear();
      diagnostics.addAll(item.at() + shift, found);
      shift += found.size();
    }
    pendingCaseData.clear();
  }

  /** Run {@code check} with a pool's names in place of the run's, where it stands in one. */
  private void withNames(ReadAbove.Scope scope, Runnable check) {
    if (scope.all() == null) {
      check.run();
      return;
    }
    List<String> order = declaredOrder;
    Set<String> declared = new LinkedHashSet<>(declaredNames);
    Set<String> references = new LinkedHashSet<>(poolReferences);
    declaredOrder = scope.all();
    refill(declaredNames, scope.all());
    refill(poolReferences, scope.poolReferences());
    check.run();
    declaredOrder = order;
    refill(declaredNames, declared);
    refill(poolReferences, references);
  }

  private static void refill(Set<String> names, java.util.Collection<String> with) {
    List<String> next = new ArrayList<>(with);
    names.clear();
    names.addAll(next);
  }

  /** The put-aside filters, decided now that every column is known. */
  private void runPendingFilters() {
    int shift = 0;
    for (PendingFilter item : pendingFilters) {
      Diagnostic problem = item.decide().get();
      if (problem != null) {
        diagnostics.add(item.at() + shift, problem);
        shift++;
      }
    }
    pendingFilters.clear();
  }

  /**
   * TDC225: a {@code field == other} filter no member can pass, or null.
   *
   * <p>What can be said before a single value exists: the member's field and the other side of the
   * {@code ==} each draw from a set the config writes down, and when those two sets do not overlap
   * the filter can never match — not on some row, on every row. The run already refuses that, on
   * row one, after building the pool; saying it at check time costs nothing and names both lists.
   *
   * <p>Only DISJOINT sets are reported. A value that is merely rare is a refusal waiting for the
   * row that draws it, and reporting it here would also refuse {@code percent="100,0"}, which
   * never draws that value at all.
   *
   * @param enclosing the pool the filter is written inside, whose fields are the only names it
   *     reads there; null at the top level
   */
  private Diagnostic neverMatches(
      String expression,
      String pool,
      String field,
      String other,
      int line,
      int column,
      String enclosing,
      boolean quoted) {
    Map<String, List<String>> byField = poolFieldValues.get(pool);
    List<String> fieldValues = byField == null ? null : byField.get(field);
    if (fieldValues == null || fieldValues.isEmpty()) {
      return null;
    }
    // A name no sequence has is a bare word, and the expression language reads a bare word as its
    // own text — that is how filter="clinic == North" says "northern only". So it is a set of
    // exactly one value.
    //
    // Inside a pool the names are the pool's own; at the top level they are the run's, which a
    // pool's fields are not. Read among every name, a field of a pool was a column wherever the
    // filter stood.
    boolean isColumn;
    List<String> columnValues;
    if (enclosing != null && rowPoolColumns.getOrDefault(enclosing, List.of()).contains(other)) {
      // A member of a pool with a lifetime reads a column of its row like any filter at the top.
      isColumn = true;
      columnValues = finiteValues.get(other);
    } else if (enclosing != null) {
      isColumn = poolFields.getOrDefault(enclosing, List.of()).contains(other);
      if (!isColumn
          && !quoted
          && rowReadingPools.contains(enclosing)
          && declaredOrder.contains(other)) {
        return null; // declared below the pool, and TDC240 says so
      }
      Map<String, List<String>> own = poolFieldValues.get(enclosing);
      columnValues = own == null ? null : own.get(other);
    } else {
      boolean poolOnly = poolFields.values().stream().anyMatch(names -> names.contains(other));
      isColumn = envNames.contains(other) || (declaredNames.contains(other) && !poolOnly);
      columnValues = finiteValues.get(other);
    }
    // In quotes it is a word whatever the columns are called.
    isColumn &= !quoted;
    List<String> otherValues = isColumn ? columnValues : List.of(other);
    if (otherValues == null || otherValues.isEmpty()) {
      return null;
    }
    // Compared the way `==` compares two texts, so the check cannot refuse a config the run would
    // have answered. Raw text refused `code == Want` where the members hold 01,02,03 and the
    // column produces 1,2,3 — the same question written with one extra term matched every row.
    Set<String> fieldKeys = new HashSet<>();
    for (String value : fieldValues) {
      fieldKeys.add(MatchKey.of(value));
    }
    if (otherValues.stream().anyMatch(value -> fieldKeys.contains(MatchKey.of(value)))) {
      return null;
    }
    String message =
        isColumn
            ? "filter=\"" + expression + "\" can never match — no value \"" + other
                + "\" produces is a \"" + field + "\" any member of pool \"" + pool
                + "\" could hold"
            : "filter=\"" + expression + "\" can never match — no member of pool \"" + pool
                + "\" holds \"" + field + "\" = \"" + other + "\"";
    String hint =
        "\"" + field + "\" is drawn from: " + String.join(", ", fieldValues) + ". "
            + (isColumn
                ? "\"" + other + "\" produces: " + String.join(", ", otherValues) + ". "
                : "")
            + "A filter narrows the members a row may draw from, and every row would be left with "
            + "none.";
    return Diagnostic.error("TDC225", message, hint, line, column);
  }

  /**
   * A group of fewer than two sequences constrains nothing.
   *
   * <p>It used to be dropped in silence: check called the config valid and the run drew repeats
   * anyway. A warning rather than an error — the config still runs, it just does not do what it
   * was written for.
   */
  private void checkGroupSize(
      TDCParser.OpenCloseElementContext wrapper, String tag, int members) {
    if (members >= 2) {
      return;
    }
    String counted = members == 0 ? "no sequences" : "one sequence";
    String hint =
        "uniq".equals(tag)
            ? "Put at least two <sequence> members in it, or drop the wrapper and write "
                + "uniq=\"true\" on the one sequence — that draws without replacement."
            : "Put at least two <sequence> members in it, or drop the wrapper: there is nothing "
                + "for a single value to differ from.";
    warn(
        "TDC221",
        "<"
            + tag
            + "> wraps "
            + counted
            + " — a group constrains its members against each other, so it does nothing here",
        hint,
        wrapper.getStart().getLine(),
        wrapper.getStart().getCharPositionInLine());
  }

  /**
   * A member of an env-level group has to produce one value per row.
   *
   * <p>The constraint is stated between sequences, so a compound has no single value to compare
   * or to make unique. Refusing is the only honest answer: silently using its first field would
   * enforce something the config did not ask for.
   */
  private void checkEnvGroupMember(TDCParser.OpenCloseElementContext sequence, String tag) {
    int named = 0;
    int total = 0;
    for (TDCParser.ElementContext child : sequence.content().element()) {
      TDCParser.SelfClosingElementContext self = child.selfClosingElement();
      if (self != null && "gen".equals(self.name.getText())) {
        total++;
        if (attributes(self.attr()).get("name") != null) {
          named++;
        }
      }
    }
    if (named > 0 || total > 1) {
      String name = attributes(sequence.attr()).get("name");
      error(
          "TDC129",
          "<sequence name=\"" + (name == null ? "?" : name) + "\"> inside a config-level <" + tag
              + "> must produce a single value",
          "A <" + tag + "> around sequences uses one value per sequence. Use a simple <gen> or a "
              + "<switch> sequence, not a compound (multi-field) one.",
          line(sequence), column(sequence));
    }
  }

  /**
   * A DERIVED column inside a {@code <uniq>} or {@code <distinct>} group.
   *
   * <p>A group is a rearrangement: it keeps every member's multiset of values and permutes the
   * columns until each record is unique. Sound for drawn columns — a draw means the same wherever
   * it lands — and destructive for a derived one, whose value is a statement ABOUT the row it was
   * computed for. Measured on the reference, {@code <uniq>} over {@code A} (1..5) and
   * {@code F = A * 10} gave {@code 2|20  3|20  3|30  2|30  5|50}: two rows of five saying that ten
   * times three is twenty, with {@code check} calling the config valid.
   *
   * <p>A {@code <compute>} is the same case from the other side — {@code f(x)} is {@code f(x)}, so
   * it has no pool to draw from and no column of its own to rearrange.
   */
  /**
   * A {@code <uniq>} or {@code <distinct>} member that calls a web service — TDC314.
   *
   * <p>{@code <uniq>} MOVES values between rows, and a service's answer belongs to the row it was
   * asked for: measured on the reference, 197 of 200 hashes beside their password column landed on
   * another row. {@code <distinct>} asks for another value, and a service answers each row once, so
   * every retry was the same request again. Anywhere inside the member counts.
   */
  private void checkGroupHttpMember(TDCParser.OpenCloseElementContext member, String tag) {
    org.antlr.v4.runtime.ParserRuleContext gen = firstHttpGen(member);
    if (gen == null) {
      return;
    }
    String declaredName = attributes(member.attr()).get("name");
    String name = declaredName == null ? "?" : declaredName;
    String why =
        "uniq".equals(tag)
            ? "the group moves values between rows, and an answer belongs to the row it was asked"
                + " for"
            : "the group asks for another value, and a service answers each row once";
    error(
        "TDC314",
        "<" + member.name.getText() + " name=\"" + name + "\"> calls a web service"
            + " (type=\"http\"), which cannot be a member of <" + tag + ">: " + why,
        "Put the <" + tag + "> around the columns the service reads (in=) and leave the http"
            + " column outside it \u2014 it follows its inputs. To require the answers themselves to"
            + " differ, write uniq=\"true\" on the http sequence: the run checks them and stops at"
            + " the first repeat.",
        gen.getStart().getLine(),
        gen.getStart().getCharPositionInLine());
  }

  /** The first {@code <gen type="http">} anywhere under {@code node}, or null. */
  /**
   * {@code parent=} on a column built for the whole run — {@code running}, {@code stat}, or a
   * formula that reads {@code prev()} (TDC315).
   *
   * <p>The four derived columns used to skip the parent filter altogether: the column came out on
   * every row and {@code check} called the config valid. A plain formula and a date offset read
   * only their own row, so they now follow the parent. These three read the rows around this one,
   * and "only the rows the parent picked" could mean two different columns — so it is refused
   * rather than guessed, with the form that says which.
   */
  private void checkParentOnWholeColumn(TDCParser.OpenCloseElementContext open, String parent) {
    List<Map<String, String>> gens = new ArrayList<>();
    for (TDCParser.ElementContext child : open.content().element()) {
      TDCParser.SelfClosingElementContext self = child.selfClosingElement();
      if (self != null && "gen".equals(self.name.getText())) {
        gens.add(attributes(self.attr()));
      }
      TDCParser.OpenCloseElementContext inner = child.openCloseElement();
      if (inner != null && "gen".equals(inner.name.getText())) {
        gens.add(attributes(inner.attr()));
      }
    }
    // Only the whole-sequence form: a branch or a part already meets TDC295.
    if (gens.size() != 1) {
      return;
    }
    Map<String, String> gen = gens.get(0);
    if (gen.containsKey("if") || gen.containsKey("name")) {
      return;
    }
    String type = gen.getOrDefault("type", "");
    boolean prev = "formula".equals(type) && callsPrev(gen.getOrDefault("expr", ""));
    if (!"running".equals(type) && !"stat".equals(type) && !prev) {
      return;
    }
    String what = prev ? "a formula that reads prev()" : "a type=\"" + type + "\" column";
    String reads = "stat".equals(type) ? "every row of the run" : "the rows before this one";
    String hint =
        prev
            ? "Write the condition into the expression instead: expr=\"Status == 'paid' ? "
                + "prev(Total, 0) + Amount : prev(Total, 0)\" carries the total over the rows it "
                + "skips."
            : "Put parent=\"" + parent + "\" on the column it reads (of=) instead: a "
                + ("stat".equals(type) ? "statistic" : "running total")
                + " skips an empty cell, so it then covers exactly the rows the parent picked.";
    error(
        "TDC315",
        "parent=\"" + parent + "\" cannot filter " + what + ": it reads " + reads + ", not one row",
        hint,
        at(open, "parent")[0],
        at(open, "parent")[1]);
  }

  private static org.antlr.v4.runtime.ParserRuleContext firstHttpGen(TDCParser.OpenCloseElementContext node) {
    for (TDCParser.ElementContext child : node.content().element()) {
      TDCParser.SelfClosingElementContext self = child.selfClosingElement();
      if (self != null
          && "gen".equals(self.name.getText())
          && "http".equals(attributes(self.attr()).get("type"))) {
        return self;
      }
      TDCParser.OpenCloseElementContext open = child.openCloseElement();
      if (open == null) {
        continue;
      }
      if ("gen".equals(open.name.getText())
          && "http".equals(attributes(open.attr()).get("type"))) {
        return open;
      }
      org.antlr.v4.runtime.ParserRuleContext inner = firstHttpGen(open);
      if (inner != null) {
        return inner;
      }
    }
    return null;
  }

  private void checkGroupDerivedMember(TDCParser.OpenCloseElementContext sequence, String tag) {
    String declaredName = attributes(sequence.attr()).get("name");
    String name = declaredName == null ? "?" : declaredName;
    for (TDCParser.ElementContext child : sequence.content().element()) {
      TDCParser.OpenCloseElementContext open = child.openCloseElement();
      if (open != null && "compute".equals(open.name.getText())) {
        error(
            "TDC296",
            "<sequence name=\"" + name + "\"> holds a <compute>, which cannot be a member of <"
                + tag + ">: it derives its value from other columns, so it has nothing of its own "
                + "to rearrange and cannot keep the group's promise",
            "Put the <" + tag + "> around the <gen> sequences the <compute> READS. Its value "
                + "follows them, so arranging the inputs arranges the result.",
            line(open), column(open));
        return;
      }
      TDCParser.SelfClosingElementContext gen = child.selfClosingElement();
      if (gen == null || !"gen".equals(gen.name.getText())) {
        continue;
      }
      Map<String, String> attrs = attributes(gen.attr());
      String type = attrs.get("type");
      if (!isDerived(type, attrs)) {
        continue;
      }
      String described =
          "date".equals(type)
              ? "a date measured from another column (of=)"
              : "a type=\"" + type + "\" column";
      error(
          "TDC296",
          "<sequence name=\"" + name + "\"> holds " + described + ", which cannot be a member of <"
              + tag + ">: the group rearranges finished columns, and a computed value moved to "
              + "another row no longer describes that row",
          "Put the " + tag + " group around the columns this one READS, and leave the computed "
              + "column outside it. It follows whatever the group arranges, so it stays true row "
              + "by row.",
          line(gen), column(gen));
      return;
    }
  }

  /**
   * A {@code <gen>} whose whole COLUMN is read from other columns rather than drawn.
   *
   * <p>A date is on the list only when {@code of=} makes it one: without it a date draws like
   * anything else.
   */
  private static boolean isDerived(String type, Map<String, String> attrs) {
    if (type == null) {
      return false;
    }
    if ("formula".equals(type) || "running".equals(type) || "stat".equals(type)) {
      return true;
    }
    return "date".equals(type) && !Whitespace.trim(attrs.getOrDefault("of", "")).isEmpty();
  }

  /**
   * Every column an expression-valued parameter names must be declared ABOVE it.
   *
   * <p>The same rule {@code formula}, {@code running} and {@code of=} follow, and for a sharper
   * reason than a typo: a FORWARD reference makes the two engines disagree — the streaming
   * registry answers it and the in-memory one does not — so one config would mean two datasets.
   */
  private void checkParamNames(
      TDCParser.SelfClosingElementContext gen, String param, String source, String place) {
    // The little language itself. The name loop below is about which COLUMNS a parameter reads
    // and says nothing about whether the expression is one the evaluator can run.
    int[] site = at(gen, param);
    String kind = "expr".equals(param) ? "expression" : "parameter";
    String article = "aeiou".indexOf(Character.toLowerCase(param.charAt(0))) >= 0 ? "an" : "a";
    checkExpressionAt(source, site[0], site[1], param + "= " + kind, article);

    io.github.nickliapin.tdc.expr.Expr parsed;
    try {
      parsed = io.github.nickliapin.tdc.expr.Expr.parse(source);
    } catch (RuntimeException e) {
      return; // Not an expression at all — TDC089 reports it.
    }
    if ("expr".equals(param) && !sequentialMode && "sequence".equals(place) && callsPrev(parsed)) {
      // Inside a branch or a record TDC295 has the whole story, whatever the mode.
      error("TDC331", io.github.nickliapin.tdc.expr.Evaluate.PREV_NEEDS_ORDER, "", site[0], site[1]);
    }
    // A column may read its OWN previous row — that is what prev() is for — so its own name is
    // exempt HERE and nowhere else. Everything else still answers to the declared-above rule.
    java.util.Set<String> prevTargets = new java.util.HashSet<>();
    collectPrevTargets(parsed, prevTargets);
    String own =
        currentSequence != null && prevTargets.contains(currentSequence) ? currentSequence : null;
    ExprReads.VisibleNames visible =
        new ExprReads.VisibleNames(declaredOrder, valuelessNames, finiteValues);
    ExprReads.Site where = new ExprReads.Site(param, site[0], site[1]);
    // In the order they are written, as the reference reports them.
    ExprReads.Reads reads = ExprReads.in(parsed);
    Set<String> reported = new java.util.HashSet<>();
    for (ExprReads.Read read : reads.names()) {
      String name = read.root();
      if (Checks.isRowBuiltin(name) || name.equals(own)) {
        continue;
      }
      ExprReads.Outcome outcome = ExprReads.settle(read, visible, where);
      if (outcome.complaint() != null) {
        diagnostics.add(outcome.complaint());
      }
      if (outcome.settled() || declaredOrder.contains(name) || !reported.add(name)) {
        continue;
      }
      // The sentence follows what this attribute IS. `expr=` is the formula itself, and calling
      // it "a parameter" described something else entirely — the note is the half a reader acts
      // on, so it has to be about the thing in front of them.
      errorNear(
          "TDC240",
          "\"" + name + "\" in " + param + "= is not a sequence declared above this one",
          declaredOrder.isEmpty()
              ? ("expr".equals(param)
                  ? "A formula is computed from columns that already exist, so the columns it "
                      + "reads have to come first."
                  : "A parameter reads columns that already exist, so the columns it reads have "
                      + "to come first.")
              : "Declared above: " + candidates(declaredOrder, 6) + ".",
          site[0], site[1], Diagnostic.closestMatch(name, declaredOrder));
    }
    for (ExprReads.Read word : reads.words()) {
      checkWord(word, visible, where);
    }
  }

  /**
   * A word that stands where text may be meant: a record's name or a field it lacks is refused
   * there too, and a word one slip away from a column is worth a warning.
   */
  private void checkWord(ExprReads.Read word, ExprReads.VisibleNames visible, ExprReads.Site site) {
    ExprReads.Outcome outcome = ExprReads.settle(word, visible, site);
    Diagnostic complaint =
        outcome.settled()
            ? outcome.complaint()
            : ExprReads.nearColumnWarning(word, visible, site);
    if (complaint != null) {
      diagnostics.add(complaint);
    }
  }

  /**
   * Every column named as the FIRST argument of a {@code prev(...)} call.
   *
   * <p>Read off the tree rather than the text, so {@code prevention} and a quoted "prev(" inside
   * a string are not mistaken for the form.
   */
  private static void collectPrevTargets(
      io.github.nickliapin.tdc.expr.Expr root, java.util.Set<String> found) {
    Chain.eachNode(
        root,
        node -> {
          if (node instanceof io.github.nickliapin.tdc.expr.Expr.Call c
              && "prev".equals(c.callee())
              && !c.args().isEmpty()
              && c.args().get(0) instanceof io.github.nickliapin.tdc.expr.Expr.Name target) {
            found.add(target.value());
          }
        });
  }

  /** {@code expr=} is what a formula IS, and every name in it must be declared above. */
  private void checkFormula(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String type, String place) {
    if (!"formula".equals(type)) {
      return;
    }
    String source = Whitespace.trim(attrs.getOrDefault("expr", ""));
    if (source.isEmpty()) {
      // An ABSENT attribute has no value to underline, so the tag is the target — as for
      // every other missing-attribute refusal. Pointing at type= put the caret on the one
      // thing written correctly.
      int[] at = {line(gen), column(gen)};
      error(
          "TDC294", "<gen type=\"formula\"> does not say what to compute",
          "Add expr=\"…\" — the arithmetic this column is, written the way an if= condition is written: expr=\"0.75 * Height - 58\".",
          at[0], at[1]);
      return;
    }
    int[] site = at(gen, "expr");
    // Before the parser gets a chance to blame the "&": a config is XML-SHAPED and not XML, so
    // `&amp;&amp;` is five literal characters, and the sentence says so rather than pointing at a
    // character the author never typed.
    String[] entity = xmlEntity(source);
    if (entity != null) {
      error("TDC294",
          "expr=\"" + source + "\": nothing is expanded here, so \"" + entity[0] + "\" is "
              + entity[0].length() + " literal characters, not \"" + entity[1] + "\"",
          "Write " + entity[1] + " directly — TDC reads the characters as typed, and the raw "
              + "character is what the expression parser reads.",
          site[0], site[1]);
      return;
    }
    // Text the parser cannot read at all is the formula's own refusal. Two expressions side by
    // side, or one nested past the ceiling, do read — the reference's parser takes both — and are
    // left to the little language's own check below, which has a sentence for each.
    try {
      io.github.nickliapin.tdc.expr.Expr.parse(source);
    } catch (RuntimeException e) {
      String why = e.getMessage() == null ? "" : e.getMessage();
      if (!io.github.nickliapin.tdc.expr.Expr.NOT_ONE_EXPRESSION.equals(why)
          && !why.contains("nests deeper than")) {
        error("TDC294", "expr=\"" + source + "\" is not an expression: " + why,
            "The same little language as if= — see the expressions reference.",
            site[0], site[1]);
        return;
      }
    }
    String decimals = Whitespace.trim(attrs.getOrDefault("decimals", ""));
    if (!decimals.isEmpty() && !wholeFromZeroToTen(decimals)) {
      int[] where = at(gen, "decimals");
      error("TDC294", "decimals=\"" + decimals + "\" is not a whole number from 0 to 10",
          "decimals= rounds the answer. Without it the value prints in full.",
          where[0], where[1]);
    }
    checkParamNames(gen, "expr", source, place);
  }

  /** {@code 0} to {@code 10}, written as a number — what a formula's decimals= may be. */
  private static boolean wholeFromZeroToTen(String raw) {
    try {
      int value = Numbers.whole(raw);
      return value >= 0 && value <= 10;
    } catch (NumberFormatException e) {
      return false;
    }
  }

  /**
   * A derived column in a place it cannot mean anything.
   *
   * <p>{@code running}, {@code stat} and a formula that reads {@code prev()} are WHOLE columns —
   * the rows before this one, or all of them — so they must be a {@code <sequence>} of their own.
   * A plain formula and a date offset read only their own row, so a branch (a {@code <case>}, an
   * {@code if=} branch) can hold them. None of the four is a part or a field of a record: a
   * record's parts are drawn and rearranged together, and a computed value moved to another row
   * no longer describes it.
   */
  private void checkDerivedPlace(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String type,
      String place) {
    if ("sequence".equals(place)) {
      return;
    }
    if (!isDerived(type, attrs)) {
      return;
    }
    boolean wholeRun =
        "running".equals(type)
            || "stat".equals(type)
            || ("formula".equals(type) && callsPrev(attrs.getOrDefault("expr", "")));
    boolean inRecord = "part".equals(place) || "field".equals(place);
    if (!wholeRun && !inRecord) {
      return;
    }
    boolean carriesIf = attrs.containsKey("if");
    int[] at = at(gen, "branch".equals(place) && carriesIf ? "if" : "type");
    String what =
        "date".equals(type)
            ? "a date measured from another column (of=)"
            : "formula".equals(type) && wholeRun
                ? "a type=\"formula\" column that reads prev()"
                : "a type=\"" + type + "\" column";
    String where = "branch".equals(place) && carriesIf ? "carry if=" : placeWhere(place);
    String message;
    String hint;
    if (wholeRun) {
      message = what + " is built for the whole run, so it cannot " + where;
      hint =
          "branch".equals(place) && carriesIf
              ? "It reads other columns in declaration order and produces one column, not a "
                  + "value chosen per row. Put the condition where the value is USED \u2014 "
                  + "`<data if=\"\u2026\">` \u2014 or compute the column unconditionally and "
                  + "branch on it afterwards."
              : "It reads other columns in declaration order and produces one column. Declare it "
                  + "as a <sequence> of its own, above this one, and use it here by name \u2014 "
                  + "${{Total}} in a <data>, or Total inside a formula.";
    } else {
      message = what + " is computed from other columns, so it cannot " + where;
      hint =
          "Declare it as a <sequence> of its own and put it into the record where the record is "
              + "printed: <data>ID-${{Total}}</data>.";
    }
    error("TDC295", message, hint, at[0], at[1]);
  }

  /** Does this expression call {@code prev()} at all? Unparseable text answers no (TDC294). */
  private static boolean callsPrev(String source) {
    try {
      return callsPrev(io.github.nickliapin.tdc.expr.Expr.parse(source));
    } catch (RuntimeException e) {
      return false;
    }
  }

  private static boolean callsPrev(io.github.nickliapin.tdc.expr.Expr root) {
    List<io.github.nickliapin.tdc.expr.Expr.Call> calls = new ArrayList<>();
    Chain.eachNode(
        root,
        node -> {
          if (node instanceof io.github.nickliapin.tdc.expr.Expr.Call c && "prev".equals(c.callee())) {
            calls.add(c);
          }
        });
    return !calls.isEmpty();
  }

  /**
   * {@code read="quantile"} — the file as a sorted sample rather than a bag of values.
   *
   * <p>Everything refused here asks for TWO readings of one file at once. {@code weight=} says the
   * shares live in a second column; {@code read="quantile"} says the values ARE the distribution.
   * {@code row=} links several columns to one LINE, and a quantile answer is a point between two
   * of them. {@code order="sequential"} walks the list in order, which a distribution has no
   * notion of.
   */
  private void checkQuantileRead(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String type) {
    if (!"file".equals(type)) {
      return;
    }
    String read = Whitespace.trim(attrs.getOrDefault("read", ""));
    String sample = Whitespace.trim(attrs.getOrDefault("sample", ""));

    if (attrs.containsKey("read") && !"quantile".equals(read)) {
      int[] at = at(gen, "read");
      error(
          "TDC297",
          "read=\"" + read + "\" is not a way of reading a file \u2014 the only one is "
              + "\"quantile\"",
          "Leave read= off to pick one of the file's values at random, or write read=\"quantile\" "
              + "to read the file as a sorted sample and land anywhere on it.",
          at[0], at[1]);
      return;
    }

    if (attrs.containsKey("sample") && !"exact".equals(sample)) {
      int[] at = at(gen, "sample");
      error(
          "TDC297",
          "sample=\"" + sample + "\" is not a sampling mode \u2014 the only one is \"exact\"",
          "Leave sample= off to draw from the distribution row by row, or write sample=\"exact\" "
              + "to sweep it evenly so the run reproduces the sample with no sampling noise.",
          at[0], at[1]);
    }

    if (attrs.containsKey("sample") && !"quantile".equals(read)) {
      int[] at = at(gen, "sample");
      error(
          "TDC297", "sample= only means something beside read=\"quantile\"",
          "It chooses between drawing from the distribution and sweeping it evenly, and a file "
              + "read as a plain list of values has no distribution to sweep.",
          at[0], at[1]);
    }

    if (!"quantile".equals(read)) {
      return;
    }

    checkDecimalsAttr(gen, attrs);

    String[][] pairs = {
      {
        "weight",
        "weight= puts the shares in a COLUMN beside the values, and read=\"quantile\" says the "
            + "values are the distribution themselves \u2014 how often one appears in the file IS "
            + "its share",
        "Keep one of the two readings. A countable value — a city, a status, a number of orders — wants weight= and its exact quota; a "
            + "measured one wants the quantile read, which also fills in the values between the "
            + "observations."
      },
      {
        "row",
        "row= links several columns to one LINE of the file, and a quantile answer is not a line: "
            + "it is a point between two of them",
        "To keep a record together, read the file as lines with row= and leave read= off."
      }
    };
    for (String[] pair : pairs) {
      if (Whitespace.trim(attrs.getOrDefault(pair[0], "")).isEmpty()) {
        continue;
      }
      int[] at = at(gen, pair[0]);
      error(
          "TDC297",
          pair[0] + "= cannot be combined with read=\"quantile\": " + pair[1],
          pair[2],
          at[0], at[1]);
    }

    if ("sequential".equals(Whitespace.trim(attrs.getOrDefault("order", "")))) {
      int[] at = at(gen, "order");
      error(
          "TDC297", "order=\"sequential\" cannot be combined with read=\"quantile\"",
          "Walking a list in order and sampling a distribution are different jobs: one hands out "
              + "the file's lines one after another, the other says where on the sorted sample a "
              + "row lands.",
          at[0], at[1]);
    }
  }

  /**
   * TDC328: {@code repeat=} beside a reading of the file that hands each row exactly ONE value.
   *
   * <p>{@code read="quantile" sample="exact"} deals each row one stratum of the distribution,
   * which is how the column comes to cover it evenly; {@code row="K"} gives each row one line of
   * the file, and every field on the link reads that same line. A repeating cell asks for several
   * values, and neither reading has a second one to give. Left to the engines, the in-memory one
   * repeated the single answer (or stopped on a link with an internal error) while the streaming
   * one dropped {@code repeat=} — different columns from one config. Pointing at {@code repeat=}
   * because the reading is the part the author chose the file for; the drawn quantile and an
   * unlinked file both repeat.
   */
  private void checkOneValueReadingRepeat(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String type) {
    if (!"file".equals(type)) {
      return;
    }
    String repeat = Whitespace.trim(attrs.getOrDefault("repeat", ""));
    if (repeat.isEmpty() || !attrs.containsKey("repeat")) {
      return;
    }
    int[] at = at(gen, "repeat");
    boolean exact =
        "quantile".equals(Whitespace.trim(attrs.getOrDefault("read", "")))
            && "exact".equals(Whitespace.trim(attrs.getOrDefault("sample", "")));
    if (exact) {
      error(
          "TDC328",
          "repeat=\"" + repeat + "\" cannot be combined with read=\"quantile\" sample=\"exact\"",
          "sample=\"exact\" deals each row one stratum of the distribution, so the column covers it "
              + "evenly; a row holding several values has no stratum of its own for each. Drop "
              + "sample=\"exact\" to draw every value from the distribution, or drop repeat=.",
          at[0], at[1]);
    }
    if (!Whitespace.trim(attrs.getOrDefault("row", "")).isEmpty()) {
      error(
          "TDC328",
          "repeat=\"" + repeat + "\" cannot be combined with row=",
          "row= gives each row one line of the file, and every field on the link reads that same "
              + "line; a cell holding several values has no single line to share. Drop repeat= to "
              + "keep the record together, or drop row= to repeat this column on its own.",
          at[0], at[1]);
    }
  }

  /**
   * A {@code <compute>} sequence's tree, checked against everything declared so far.
   *
   * <p>Its {@code <field>} references can only name a sequence that already exists — the value
   * is derived from the row, and a row is built in declaration order.
   */
  private void checkComputeBody(TDCParser.OpenCloseElementContext sequence) {
    for (TDCParser.ElementContext child : sequence.content().element()) {
      TDCParser.OpenCloseElementContext open = child.openCloseElement();
      if (open == null || !"compute".equals(open.name.getText())) {
        continue;
      }
      Set<String> knownFields = new LinkedHashSet<>(declaredNames);
      knownFields.addAll(Checks.ROW_BUILTINS);
      new ComputeCheck(diagnostics).check(open, knownFields);
    }
  }

  /**
   * Record whether a declaration's {@code <gen>} repeats — the only kind {@code each=} can walk —
   * wherever in the body it sits, in either punctuation. Its names are declared where the reference
   * declares them: fields and flags as each {@code <gen>} is checked, constants and the name after.
   */
  private void collectFieldNames(TDCParser.OpenCloseElementContext element, String name) {
    for (TDCParser.ElementContext child : element.content().element()) {
      GenNode gen = genNodeOf(child);
      if (gen != null) {
        // Written is enough, as the reference has it: a malformed repeat= is reported for its
        // value (TDC195), and an each= over the column is not refused on top of that.
        if (!Whitespace.trim(attributes(gen.attrs()).getOrDefault("repeat", "")).isEmpty()) {
          repeatingNames.add(name);
        }
        continue;
      }
      TDCParser.OpenCloseElementContext inner = child.openCloseElement();
      if (inner != null && "distinct".equals(inner.name.getText())) {
        collectFieldNames(inner, name);
      }
    }
  }

  /** A sequence must actually produce something, and a compound must name its fields. */
  /** Bytes a value costs while {@code uniq} holds the column — MEASURED, see the TS reference. */
  private static final long UNIQ_BYTES_PER_VALUE = 250;

  /** Where to start talking, matching {@code <pool>}'s TDC234 threshold. */
  private static final long UNIQ_WARN_ROWS = 100_000;

  /**
   * {@code uniq} over many rows holds the whole column in memory — say so before the run.
   *
   * <p>A {@code <pool>} has warned since TDC234; {@code uniq} does the same thing and said nothing.
   * 250 bytes a value is measured — peak RSS against row count, the slope over an eight-fold range;
   * the table is in {@code typescript/src/validator/uniq-memory.ts}.
   */
  private void checkUniqMemory(TDCParser.OpenCloseElementContext open, String name) {
    Map<String, String> attrs = attributes(open.attr());
    if (!"true".equals(Whitespace.trim(attrs.getOrDefault("uniq", "")).toLowerCase(java.util.Locale.ROOT))) {
      return;
    }
    // Inside a <pool> the column is the pool's, built once before the run: it holds the pool's
    // count of values, whatever the run's count is.
    boolean inPool = poolMemberNodes.contains(open);
    Long count = inPool ? poolMemberSize.get(open) : Long.valueOf(envCount);
    // A compound of text lists is laid out on disk and holds no column, so it is worth a word only
    // when <env> asks for the in-memory engine by name.
    boolean onDisk = !inPool && laidOutOnDisk(open);
    if (count == null || count < UNIQ_WARN_ROWS || (onDisk && !inMemory)) {
      return;
    }
    double mb = count * (double) UNIQ_BYTES_PER_VALUE / 1024 / 1024;
    String size = mb >= 1024
        ? String.format(java.util.Locale.ROOT, "%.1f GB", mb / 1024)
        : grouped((long) Math.round(mb)) + " MB";
    warn("TDC299",
        "uniq on \"" + (name == null ? "?" : name) + "\" costs about " + size + " at "
            + grouped(count) + (inPool
                ? " pool members — memory that follows the pool's count"
                : " rows — memory that follows the row count"),
        whyHeld(inPool, onDisk),
        line(open), column(open));
  }

  /**
   * The body of a {@code <sequence>}, in the reference's order. Only a body read as drawn parts —
   * a simple, compound or composed sequence — has the {@code <data>} beside those parts checked;
   * an empty, a conditional or a compute-only body does not, and gets no TDC326 there either.
   */
  private void checkSequenceBody(TDCParser.OpenCloseElementContext open, String name) {
    List<Map<String, String>> gens = new ArrayList<>();
    // Attributes and a position, rather than the typed node: a <gen> reaches here in
    // either punctuation, and the only thing wanted of it later is where to point.
    List<GenNode> genNodes = new ArrayList<>();
    boolean hasCompute = false;
    TDCParser.OpenCloseElementContext computeEl = null;
    for (TDCParser.ElementContext child : open.content().element()) {
      GenNode self = genNodeOf(child);
      if (self != null) {
        gens.add(attributes(self.attrs()));
        genNodes.add(self);
        continue;
      }
      TDCParser.OpenCloseElementContext inner = child.openCloseElement();
      if (inner == null) {
        continue;
      }
      if ("compute".equals(inner.name.getText())) {
        if (computeEl == null) {
          computeEl = inner;
        }
        hasCompute = true;
      } else if ("distinct".equals(inner.name.getText())) {
        for (TDCParser.ElementContext g : inner.content().element()) {
          GenNode gen = genNodeOf(g);
          if (gen != null) {
            gens.add(attributes(gen.attrs()));
            genNodes.add(gen);
          }
        }
      }
    }

    if (hasCompute && !gens.isEmpty()) {
      // One <sequence>, two producers. The engine cannot honour both, and the five
      // implementations did not even agree on which one to drop — same config, different
      // data. Refuse instead.
      error("TDC219",
          "<compute> cannot sit beside a <gen> in <sequence name=\"" + (name == null ? "?" : name)
              + "\"> \u2014 one of the two would be dropped",
          "A sequence either DERIVES its value with <compute> or DRAWS it with <gen>. Move the "
              + "<compute> into its own <sequence> and read the drawn one from it with "
              + "<field name=\"\u2026\"/>.",
          line(computeEl), column(computeEl));
    }

    if (hasCompute && gens.isEmpty()) {
      // A sequence that DERIVES its value is judged by its compute tree and nothing else, as the
      // reference judges it: the body's own errors first, then the uniq= refusal.
      checkComputeBody(open);
      uniqUnsupported(open, name, "<compute> processes the values it reads rather than drawing any of its own, so it cannot promise uniqueness");
      return;
    }

    // A <sequence> holds only <gen> (optionally wrapped in <distinct>). A construct that belongs
    // elsewhere is a placement mistake (TDC013), and an invented tag is TDC010 — it used to pass
    // in SILENCE, the run going ahead as if the tag had done something. One walk in document
    // order, as the reference makes it; either keeps the "no <gen>" note (TDC036) quiet, because
    // it names a symptom rather than the cause.
    int misplaced = 0;
    for (TDCParser.ElementContext child : open.content().element()) {
      String tag = null;
      org.antlr.v4.runtime.ParserRuleContext node = null;
      if (child.mapElement() != null) {
        tag = "map";
        node = child.mapElement();
      } else if (child.dataElement() != null) {
        tag = "data";
        node = child.dataElement();
      } else if (child.openCloseElement() != null) {
        tag = child.openCloseElement().name.getText();
        node = child.openCloseElement();
      } else if (child.selfClosingElement() != null) {
        tag = child.selfClosingElement().name.getText();
        node = child.selfClosingElement();
      }
      if (tag == null) {
        continue;
      }
      if ("distinct".equals(tag) || "uniq".equals(tag)) {
        // The wrapper is allowed here, but its own body was never looked at. It groups gens, so
        // anything else in it is a child it does not take (TDC010) — a known tag included, as in
        // the reference, which gives the wrapper no placement hints.
        TDCParser.OpenCloseElementContext w = child.openCloseElement();
        if (w != null) {
          checkChildren(w.content(), tag, DISTINCT_CHILDREN, "TDC010", DISTINCT_CHILDREN, false);
        }
        continue;
      }
      if (SEQUENCE_CHILDREN.contains(tag)) {
        continue;
      }
      int ln = node.getStart().getLine();
      int col = node.getStart().getCharPositionInLine();
      String hint = PLACEMENT_HINTS.get(tag);
      if (hint != null) {
        error("TDC013", "<" + tag + "> is not allowed directly inside <sequence>",
            hint + " Allowed inside <sequence>: " + candidates(SEQUENCE_CHILDREN) + ".",
            ln, col);
      } else {
        errorNear("TDC010", "unknown child of <sequence>: \"<" + tag + ">\"",
            "Allowed inside <sequence>: " + candidates(SEQUENCE_CHILDREN) + ".",
            ln, col, nearTag(tag, new java.util.TreeSet<>(SEQUENCE_CHILDREN)));
      }
      misplaced++;
    }

    if (gens.isEmpty()) {
      if (misplaced == 0) {
        error("TDC036", "<sequence name=\"" + (name == null ? "?" : name) + "\"> has no <gen> child",
            "A sequence needs at least one <gen type=\"…\"/> describing how values are produced. For a percentage distribution use a standalone <mix name=\"…\"> in <env>.",
            line(open), column(open));
      }
      return;
    }

    // Conditional first, exactly as the reference orders it: gens carrying `if` are branches,
    // and a branch has no need of a name.
    boolean conditional = gens.stream().anyMatch(g -> g.containsKey("if"));
    if (conditional) {
      // Before the branches' own gen checks, which run after this body check returns.
      checkConditionalSequenceData(open);
      checkBranchNames(genNodes);
      distinctNames(open, true);
      // A named <data> beside the branches is a constant field, as in any body, registered by
      // the engines under its trimmed name — so that is the name a reference or a condition reads.
      if (name != null && !Whitespace.trim(name).isEmpty()) {
        for (TDCParser.ElementContext child : open.content().element()) {
          String constant =
              child.dataElement() == null
                  ? null
                  : ConfigBuilder.constantFieldName(child.dataElement());
          if (constant != null) {
            declare(name + "." + constant);
          }
        }
      }
      // uniq= is refused by the caller, once the branches' own gens have been checked.
      return;
    }

    // As in the reference: only a sequence that draws has its <data> checked as part of the
    // value — a conditional one's <data> is refused whole (TDC327), not its attributes on top —
    // and before the uniq= checks, so the body's own mistakes are reported first.
    if (!gens.isEmpty()) {
      checkSequenceDataAttrs(open);
      checkSequenceDataInterpolation(open);
    }
    uniqOnComposed(open, name, gens);
    uniqDraw(open, name, gens);
    uniqDropsGenAttrs(open, name, gens);
    uniqWithDistinct(open, name);
    distinctNames(open, false);

    // Three readings, and the body says which: every gen named is a compound (several columns, no
    // value of its own), one unnamed gen alone is a simple sequence, and anything else COMPOSES —
    // the unnamed gens and the literals concatenate into the sequence's own value while the named
    // ones stay fields beside it. None of the three is an error, so the only thing left to check
    // is that two fields do not share a name.
    // (A duplicate field name is TDC111, said where the duplicate stands by checkGensIn.)
    Set<String> fieldNames = new LinkedHashSet<>();
    for (Map<String, String> gen : gens) {
      String fieldName = gen.get("name");
      if (fieldName != null && !Whitespace.trim(fieldName).isEmpty()) {
        fieldNames.add(fieldName);
      }
    }

    // Compound: every gen named, and no literal to compose with — a literal beside named fields
    // is the sequence's value, so it composes. Any text counts, a single space included. Recorded
    // so a later parent= naming this sequence can be refused before the run rather than during it.
    boolean composes = hasDataLiteral(open);
    if (!gens.isEmpty() && fieldNames.size() == gens.size() && !composes && name != null) {
      valuelessNames.add(name);
    }

    // A simple body — one unnamed gen and nothing else — may say outright what it produces.
    if (gens.size() == 1 && fieldNames.isEmpty() && !composes && name != null) {
      List<String> values = finiteTextValues(gens.get(0));
      if (values != null) {
        finiteValues.put(name, values);
      }
      List<String> drawn = insideGroup(open) ? values : drawnTextValues(gens.get(0));
      if (drawn != null) {
        drawnValues.put(name, drawn);
      }
    }
  }

  /**
   * A {@code <data>} inside a {@code <sequence>} reads {@code name} and nothing else.
   *
   * <p>It is a literal, or — with a name — a constant field. An output type belongs on the
   * {@code <data>} in the {@code <line>}, where the column is actually emitted; dropping one here
   * is the silent loss this whole reading was introduced to end.
   */
  private void checkSequenceDataAttrs(TDCParser.OpenCloseElementContext open) {
    for (TDCParser.ElementContext child : open.content().element()) {
      checkDataAttrs(child.dataElement(), open);
    }
  }

  /** TDC015 for one {@code <data>} of a sequence body; {@code open} is the fallback position. */
  private void checkDataAttrs(
      TDCParser.DataElementContext data, TDCParser.OpenCloseElementContext open) {
    // Both forms: `<data type="int"/>` in a sequence reads its type no more than the paired form
    // does.
    List<TDCParser.AttrContext> attrs;
    if (data instanceof TDCParser.DataWithBodyContext body) {
      attrs = body.attr();
    } else if (data instanceof TDCParser.DataSelfClosedContext self) {
      attrs = self.attr();
    } else {
      return;
    }
    for (TDCParser.AttrContext attr : attrs) {
      String attrName = attr.attrName.getText();
      if ("name".equals(attrName) || "comment".equals(attrName)) {
        continue;
      }
      int[] where = at(attrs, attrName, line(open), column(open));
      error("TDC015",
          "<data> inside <sequence> does not read \"" + attrName + "\" — it is ignored",
          "Inside a <sequence> a <data> is a literal or, with name=\"…\", a constant field. "
              + "Output types belong on the <data> in the <line>.",
          where[0], where[1]);
    }
  }

  /**
   * TDC326: {@code ${{…}}} in a {@code <data>} inside a {@code <sequence>}.
   *
   * <p>The same tag reads two ways. In a {@code <line>} its text is output, and
   * {@code ${{Name}}} is filled in with the row's value. In a {@code <sequence>} it is part of the
   * value — the space between a first name and a last name, or a constant field — and every
   * character of it is text, the braces included. Moving {@code <data>${{FirstName}}.</data>}
   * from a line into a sequence to build an email puts {@code ${{FirstName}}.42@mail.com} in the
   * data, and {@code check} used to call that valid. A warning, not an error: the run does what
   * the config says; it is the config that does not say what was meant.
   */
  private void checkSequenceDataInterpolation(TDCParser.OpenCloseElementContext open) {
    for (TDCParser.ElementContext child : open.content().element()) {
      checkDataInterpolation(child.dataElement());
    }
  }

  /** TDC326 for one {@code <data>} of a sequence body. */
  private void checkDataInterpolation(TDCParser.DataElementContext data) {
    // A self-closed <data/> has no text, so nothing in it can look like interpolation.
    if (!(data instanceof TDCParser.DataWithBodyContext body)
        || !PairedData.restore(body.dataContent().getText()).contains("${{")) {
      return;
    }
    warn("TDC326",
        "${{…}} in a <data> inside a <sequence> is not filled in — it is printed as written",
        "Inside a <sequence>, <data> is fixed text that becomes part of the value, and all of "
            + "it is text: the braces too. ${{Name}} is filled in in the <data> of a <line> or "
            + "of a <case>, not here. To build a value from another column, use a <compute> "
            + "sequence, or write the parts side by side in the <line>: "
            + "<data>${{FirstName}}.${{N}}@mail.com</data>.",
        data.getStart().getLine(), data.getStart().getCharPositionInLine());
  }

  /**
   * TDC327: a {@code <data>} literal beside {@code <gen if="…">} branches.
   *
   * <p>A sequence with {@code if=} branches picks ONE branch per row, and its value is what that
   * branch draws. Text written beside the branches belongs to none of them: the engines dropped
   * it and {@code check} said nothing, so {@code <data>X-</data>} in front of the branches simply
   * never appeared. No config writes it, so it is refused rather than given a meaning nobody
   * asked for. Every unnamed {@code <data>} counts, self-closed included, as in the reference.
   *
   * <p>A NAMED {@code <data>} is not text beside the branches: it is a constant field of the
   * sequence, as in any other body, and is checked as one.
   */
  private void checkConditionalSequenceData(TDCParser.OpenCloseElementContext open) {
    for (TDCParser.ElementContext child : open.content().element()) {
      TDCParser.DataElementContext data = child.dataElement();
      if (data == null) {
        continue;
      }
      // A named <data> is a constant field, of this body as of any other: it is read as
      // ${{Name.field}} and never was part of the value. It answers to the rules every constant
      // field does. Self-closed or paired, as the builder reads it.
      if (ConfigBuilder.constantFieldName(data) != null) {
        checkDataAttrs(data, open);
        checkDataInterpolation(data);
        continue;
      }
      error("TDC327",
          "<data> cannot stand beside <gen if=\"…\"> branches — it belongs to none of them",
          "A sequence with if= branches picks one branch per row, and its value is what that "
              + "branch draws, so text beside the branches would never appear. Put the text in the "
              + "<line> that prints the value (<data>X-${{Name}}</data>), build the value in a "
              + "<compute> sequence, or give each branch its own text with a <mix> or a <switch>. "
              + "A <data name=\"…\"> may stand here: it is a constant field, read as "
              + "${{Name.field}}.",
          data.getStart().getLine(), data.getStart().getCharPositionInLine());
    }
  }

  /**
   * TDC015: a {@code name=} on a {@code <gen>} in a sequence with {@code <gen if="…">} branches.
   *
   * <p>Such a sequence has one value — what the branch that fired drew — and no field per branch,
   * so the name did nothing: {@code check} called the config valid, and {@code ${{Seq.name}}} was
   * then refused as a field the sequence does not have. Reported as the attribute it is, one the
   * generator does not read here.
   */
  private void checkBranchNames(List<GenNode> gens) {
    for (GenNode gen : gens) {
      if (!attributes(gen.attrs()).containsKey("name")) {
        continue;
      }
      int[] where = at(gen.attrs(), "name", gen.line(), gen.column());
      error("TDC015",
          "a <gen> beside if= branches takes no name — the sequence has one value, not fields",
          "A sequence with if= branches picks one branch per row, and its value is what that "
              + "branch draws: read it as ${{Name}}. Remove name=. For several columns per row, "
              + "use one conditional sequence per column, or a <data name=\"…\"> beside the "
              + "branches for a constant one.",
          where[0], where[1]);
    }
  }

  /** A mix needs branches, and only branches. */
  /**
   * {@code if=} or {@code default=} on a {@code <case>} reads as a condition, and nothing reads it.
   *
   * <p>{@code <case if="Age < 18">} looks like if/elif/else and silently hands out cases by share
   * (a {@code <mix>}) or by key (a {@code <switch>}) — wrong data that looks plausible. The
   * reference has refused both since the trap was found; this port accepted them until 0.3.7.
   */
  private void checkCaseCondition(TDCParser.OpenCloseElementContext caseEl, boolean inSwitch) {
    Map<String, String> attrs = attributes(caseEl.attr());
    for (String bad : List.of("if", "default")) {
      if (!attrs.containsKey(bad)) {
        continue;
      }
      int[] pos = at(caseEl, bad);
      if (inSwitch) {
        error("TDC128",
            "\"" + bad + "\" on <case> is not supported — <switch> selects by the \"is\" key, not "
                + "by condition",
            "Match keys go in `is` (e.g. is=\"US|CA\"). For condition-driven values use "
                + "<gen if=\"…\"> in a <sequence>.",
            pos[0], pos[1]);
      } else {
        error("TDC128",
            "\"" + bad + "\" on <case> is not supported — <mix> picks cases by percentage, not by "
                + "condition",
            "Case selection is random (Hamilton distribution over `percent`), not conditional. "
                + "For condition-driven values use a <sequence> with <gen if=\"…\"> branches. "
                + "See the <mix> page in the documentation.",
            pos[0], pos[1]);
      }
    }
  }

  private void checkMix(TDCParser.OpenCloseElementContext open) {
    checkMix(open, true);
  }

  /**
   * @param named whether this mix sits at env level and can therefore own a flag column. A
   *     nested one contributes a value to somebody else's column and has nowhere to put a flag.
   */
  private void checkMix(TDCParser.OpenCloseElementContext open, boolean named) {
    // The reference's order: what the mix holds, its percent mask and its flag wiring, then each
    // branch in turn — its own attributes and its body, generators included.
    List<TDCParser.OpenCloseElementContext> cases = new ArrayList<>();
    for (TDCParser.ElementContext child : open.content().element()) {
      if (child.mapElement() != null) {
        // A known construct in the wrong place: it belongs to a <switch>.
        TDCParser.MapElementContext map = child.mapElement();
        error("TDC013", "<map> is not allowed directly inside <mix>",
            PLACEMENT_HINTS.get("map") + " Allowed inside <mix>: case.",
            map.getStart().getLine(), map.getStart().getCharPositionInLine());
        continue;
      }
      TDCParser.OpenCloseElementContext inner = child.openCloseElement();
      TDCParser.SelfClosingElementContext self = child.selfClosingElement();
      TDCParser.DataElementContext data = child.dataElement();
      org.antlr.v4.runtime.ParserRuleContext node =
          inner != null ? inner : self != null ? self : data;
      if (node == null) {
        continue;
      }
      String tag =
          inner != null ? inner.name.getText() : self != null ? self.name.getText() : "data";
      if ("case".equals(tag) && inner != null) {
        cases.add(inner);
        continue;
      }
      // A self-closing <case/> holds no value, and a <data> has no branch to join.
      errorNear("TDC124", "unknown child of <mix>: \"<" + tag + ">\"", "Allowed inside <mix>: case.",
          node.getStart().getLine(), node.getStart().getCharPositionInLine(),
          nearTag(tag, List.of("case")));
    }
    if (cases.isEmpty()) {
      error("TDC120", "<mix> has no <case> children",
          "Add at least one <case>...</case> inside <mix>.", line(open), column(open));
    } else {
      checkPercentMask(attributes(open.attr()).get("percent"), cases.size(),
          new String[] {"TDC121", "TDC122", "TDC123"},
          at(open, "percent")[0], at(open, "percent")[1]);
    }

    checkMixFlag(open, cases, named);
    for (String listy : new String[] {"repeat", "separator"}) {
      if (attributes(open.attr()).get(listy) != null) {
        error("TDC196",
            "\"" + listy + "\" is not supported on <mix> — it picks one branch, it does not produce a list",
            "Put repeat= on the <gen> inside a <case>, or on a plain <sequence>.",
            at(open, listy)[0], at(open, listy)[1]);
      }
    }

    for (TDCParser.OpenCloseElementContext branch : cases) {
      checkCaseCondition(branch, false);
      checkCaseBody(branch);
    }
  }

  /**
   * The {@code <mix flag="NAME">} / {@code <case anomaly="true">} pair: either half alone is
   * silently useless — the config reads as if it labels outliers while the run does nothing.
   *
   * @param named whether this mix sits at env level and can therefore own a flag column. A
   *     nested one contributes a value to somebody else's column and has nowhere to put a flag.
   */
  private void checkMixFlag(
      TDCParser.OpenCloseElementContext open,
      List<TDCParser.OpenCloseElementContext> cases,
      boolean named) {
    // A word that is neither says nothing about which branch was meant, so the wiring waits for
    // it.
    boolean readable = true;
    for (TDCParser.OpenCloseElementContext branch : cases) {
      readable &= checkBooleanAttr(branch.attr(), "anomaly", Validator::anyCaseBoolean);
    }
    if (!readable) {
      return;
    }
    String flag = attributes(open.attr()).get("flag");
    TDCParser.OpenCloseElementContext firstMarked = null;
    for (TDCParser.OpenCloseElementContext branch : cases) {
      String mark = attributes(branch.attr()).getOrDefault("anomaly", "");
      if ("true".equals(Whitespace.trim(mark).toLowerCase(java.util.Locale.ROOT))) {
        firstMarked = branch;
        break;
      }
    }
    if (flag != null && !named) {
      // One complaint per mix: whether its branches are marked is beside the point once the
      // flag itself cannot exist.
      error("TDC203",
          "\"flag\" on a nested <mix> is not supported — only a named env-level <mix> can declare one",
          "A flag becomes its own sequence, so it needs a <mix name=\"…\"> at env level.",
          at(open, "flag")[0], at(open, "flag")[1]);
      return;
    }
    if (flag != null && firstMarked == null) {
      // A label that is false on every row is not a label. It reads as ground truth and
      // teaches whatever consumes it that nothing is ever anomalous.
      error("TDC202",
          "flag=\"…\" but no <case> is marked anomaly=\"true\" — the column would be all \"false\"",
          "Mark the outlier branch: <case anomaly=\"true\">…</case>.",
          at(open, "flag")[0], at(open, "flag")[1]);
    }
    if (flag == null && firstMarked != null) {
      // A branch marked as the outlier, and nothing recording which rows took it. The label is
      // the only reason to mark it, so the complaint points at the branch.
      int[] where = at(firstMarked, "anomaly");
      error("TDC203",
          "anomaly=\"true\" on <case> does nothing — the enclosing <mix> declares no flag=\"…\"",
          "Name the ground-truth column: <mix name=\"…\" flag=\"IsAnomaly\">.",
          where[0], where[1]);
    }
  }

  /**
   * {@code named} is false for the form written inside a {@code <case>}: it contributes a value
   * to that branch rather than a column of its own, so it has no name to declare and nothing can
   * interpolate it. Every other rule is the same, from this one method.
   */
  private void checkSwitch(TDCParser.OpenCloseElementContext open, boolean named) {
    Map<String, String> attrs = attributes(open.attr());
    if (!named && attrs.get("name") != null) {
      error("TDC245",
          "\"name\" on a nested <switch> is not supported — only an env-level <switch> becomes a"
              + " column",
          "A nested <switch> contributes its value to the <case> around it. Nothing can"
              + " interpolate it, so a name would name nothing. Move it to <env> if you want"
              + " ${{Name}}.",
          at(open, "name")[0], at(open, "name")[1]);
    }
    String on = attrs.get("on");
    if (on == null || Whitespace.trim(on).isEmpty()) {
      error("TDC133", "<switch> is missing a required \"on\" attribute",
          "Name the subject sequence to look up, e.g. <switch name=\"Currency\" on=\"Country\">.", line(open), column(open));
    } else if (!known(on)) {
      // A dot with a KNOWN root is a field mistake. Reported as an unknown sequence it sent the
      // reader off to check a name that is declared right above.
      int dot = on.indexOf('.');
      String root = dot < 0 ? on : on.substring(0, dot);
      boolean fieldMistake = dot >= 0 && known(root);
      if (fieldMistake) {
        String prefix = root + ".";
        List<String> fields = new ArrayList<>();
        for (String name : declaredNames) {
          if (name.startsWith(prefix)) {
            fields.add(name.substring(prefix.length()));
          }
        }
        String leaf = on.substring(dot + 1);
        String near = Diagnostic.closestMatch(leaf, fields);
        errorNear("TDC134",
            "<switch on=\"" + on + "\"> refers to \"" + leaf + "\", which is not a field of \""
                + root + "\"",
            fields.isEmpty()
                ? "\"" + root + "\" has no fields — switch on it directly, or on a sequence that"
                    + " has some."
                : "Fields of \"" + root + "\": " + String.join(", ", fields) + ".",
            at(open, "on")[0], at(open, "on")[1], near.isEmpty() ? "" : root + "." + near);
      } else {
        errorNear("TDC134", "<switch on=\"" + on + "\"> refers to an unknown sequence",
            "The `on` subject must be a sequence declared earlier in the same <env>.",
            at(open, "on")[0], at(open, "on")[1],
            Diagnostic.closestMatch(
                on, Stream.concat(declaredNames.stream(), Checks.ROW_BUILTIN_ORDER.stream()).toList()));
      }
    }

    // The body, in document order: <map> rows and <case is="…"> entries count, a <default> is the
    // fallback and no entry of its own, and anything else is a child a switch does not take — a
    // self-closing <case/> included, since it can hold no value. A <data> is passed over.
    int entries = 0;
    List<String> subject = on == null ? null : finiteValues.get(on);
    for (TDCParser.ElementContext child : open.content().element()) {
      if (child.mapElement() != null) {
        entries += checkMapRows(child.mapElement(), subject);
        continue;
      }
      TDCParser.OpenCloseElementContext inner = child.openCloseElement();
      TDCParser.SelfClosingElementContext self = child.selfClosingElement();
      String tag = inner != null ? inner.name.getText() : self != null ? self.name.getText() : null;
      if (tag == null) {
        continue;
      }
      if ("case".equals(tag) && inner != null) {
        entries++;
        String is = attributes(inner.attr()).get("is");
        // An empty key matches nothing: a row whose subject is blank goes to <default>.
        if (is != null && !Whitespace.trim(is).isEmpty()) {
          caseKeysReachable(is, subject, at(inner, "is"));
        } else {
          error("TDC137", "<case> inside <switch> is missing a required \"is\" attribute",
              "Give the match key(s): <case is=\"US\"> or multi-key <case is=\"US|CA|MX\">.",
              line(inner), column(inner));
        }
        checkCaseCondition(inner, true);
        checkCaseBody(inner);
      } else if ("default".equals(tag) && inner != null) {
        checkCaseBody(inner);
      } else {
        org.antlr.v4.runtime.ParserRuleContext node = inner != null ? inner : self;
        errorNear("TDC124", "unknown child of <switch>: \"<" + tag + ">\"",
            "Allowed inside <switch>: " + candidates(SWITCH_CHILDREN) + ".",
            node.getStart().getLine(), node.getStart().getCharPositionInLine(),
            nearTag(tag, new java.util.TreeSet<>(SWITCH_CHILDREN)));
      }
    }
    if (entries == 0) {
      error("TDC135", "<switch> has no entries",
          "Add a <map>KEY:VALUE, …</map> table and/or <case is=\"…\">…</case> entries.", line(open), column(open));
    }
  }

  /**
   * Walk into a sequence body so a {@code <gen>} inside a {@code <distinct>} is checked too.
   *
   * <p>{@code shape} is what the enclosing {@code <sequence>} is — see {@link #sequenceShape} — or
   * {@code case} once the walk is inside a {@code <case>} or {@code <default>}. It decides the
   * gen's PLACE, which is what the placement rules (TDC295, TDC268) read.
   */
  private void checkGensIn(TDCParser.ElementContext element, String shape) {
    TDCParser.SelfClosingElementContext self = element.selfClosingElement();
    TDCParser.OpenCloseElementContext open = element.openCloseElement();
    // A <gen> in either punctuation: <gen …></gen> is the same generator as <gen …/>, checked
    // and declared the same way. Its body takes a <data> and nothing else.
    TDCParser.SelfClosingElementContext gen =
        self != null && "gen".equals(self.name.getText())
            ? self
            : open != null && "gen".equals(open.name.getText()) ? selfClosingView(open) : null;
    if (gen != null) {
      if (open != null) {
        checkChildren(open.content(), "gen", GEN_CHILDREN, "TDC010", GEN_CHILDREN, false);
      }
      Map<String, String> attrs = attributes(gen.attr());
      String place = genPlace(shape, attrs);
      String field = "field".equals(place) ? attrs.get("name") : null;
      if (field != null && !walkedFields.add(field)) {
        // Reported where the duplicate stands, after the errors of the fields before it, as the
        // reference walks it; a second field of one name is not checked twice.
        int[] where = at(gen, "name");
        error("TDC111",
            "duplicate field name \"" + field + "\" inside compound <sequence name=\""
                + (currentSequence == null ? "?" : currentSequence) + "\">",
            "Each <gen name=\"…\"> within a compound sequence must have a unique name.",
            where[0], where[1]);
        return;
      }
      checkGen(gen, place);
      if (field != null && currentSequence != null && !Whitespace.trim(currentSequence).isEmpty()) {
        fieldsRead.add(currentSequence + "." + field);
      }
      return;
    }
    if (open != null) {
      String tag = open.name.getText();
      String innerShape = "case".equals(tag) || "default".equals(tag) ? "case" : shape;
      for (TDCParser.ElementContext inner : open.content().element()) {
        checkGensIn(inner, innerShape);
      }
    }
  }

  /**
   * What a {@code <sequence>} is, for the placement rules: conditional, simple, or a record.
   *
   * <p>The reference's reading: any {@code if=} makes it conditional; every gen named makes it
   * compound; more than one gen, or a {@code <data>} with text beside them, composed; one unnamed
   * gen alone, simple.
   */
  private static String sequenceShape(TDCParser.OpenCloseElementContext seq) {
    List<Map<String, String>> gens = new ArrayList<>();
    boolean literal = false;
    for (TDCParser.ElementContext child : seq.content().element()) {
      literal |= shapePart(child, gens);
      TDCParser.OpenCloseElementContext inner = child.openCloseElement();
      if (inner != null && "distinct".equals(inner.name.getText())) {
        for (TDCParser.ElementContext wrapped : inner.content().element()) {
          literal |= shapePart(wrapped, gens);
        }
      }
    }
    if (gens.stream().anyMatch(g -> g.containsKey("if"))) {
      return "conditional";
    }
    long named = gens.stream().filter(g -> g.containsKey("name")).count();
    // Every <gen> named and a literal beside them is composed: the literal is the value, as the
    // builder has always built it, so it is no compound without one.
    if (named == gens.size() && !literal) {
      return "compound";
    }
    return gens.size() > 1 || literal ? "composed" : "simple";
  }

  /** Collect a {@code <gen>}'s attributes, or say whether this is a {@code <data>} with text. */
  private static boolean shapePart(TDCParser.ElementContext child, List<Map<String, String>> gens) {
    TDCParser.SelfClosingElementContext self = child.selfClosingElement();
    if (self != null && "gen".equals(self.name.getText())) {
      gens.add(attributes(self.attr()));
      return false;
    }
    TDCParser.OpenCloseElementContext open = child.openCloseElement();
    if (open != null && "gen".equals(open.name.getText())) {
      gens.add(attributes(open.attr()));
      return false;
    }
    return child.dataElement() instanceof TDCParser.DataWithBodyContext body
        && !PairedData.restore(body.dataContent().getText()).isEmpty();
  }

  /** The run's builtin sequences in the reference's order — what a did-you-mean may offer. */
  private static final List<String> BUILTIN_ORDER = List.of("_count", "_first", "_last", "_total");

  /** What a {@code <gen>}'s own body may hold. */
  private static final Set<String> GEN_CHILDREN = Set.of("data");

  /**
   * The self-closing reading of a paired {@code <gen …></gen>}: the same name, attributes and
   * position, so every check reads it exactly as it reads {@code <gen …/>}.
   */
  private static TDCParser.SelfClosingElementContext selfClosingView(
      TDCParser.OpenCloseElementContext open) {
    TDCParser.SelfClosingElementContext view =
        new TDCParser.SelfClosingElementContext(open.getParent(), open.invokingState);
    view.start = open.getStart();
    view.stop = open.getStop();
    view.name = open.name;
    for (TDCParser.AttrContext attr : open.attr()) {
      view.addAnyChild(attr);
    }
    return view;
  }

  /** Where one {@code <gen>} stands, given what its enclosing element is. */
  private static String genPlace(String shape, Map<String, String> attrs) {
    if ("case".equals(shape)) {
      return "case";
    }
    if ("conditional".equals(shape)) {
      return "branch";
    }
    if ("composed".equals(shape) || "compound".equals(shape)) {
      return attrs.containsKey("name") ? "field" : "part";
    }
    return "sequence";
  }

  /** The end of a placement sentence, by where the {@code <gen>} stands. */
  private static String placeWhere(String place) {
    switch (place) {
      case "branch":
        return "be the fallback branch of a conditional sequence";
      case "case":
        return "sit inside a <case>";
      case "part":
        return "be one part of a composed <sequence>";
      default:
        return "be a field of a compound <sequence>";
    }
  }

  // ── gen ──────────────────────────────────────────────────────────────────────────────────

  private void checkGen(TDCParser.SelfClosingElementContext gen, String place) {
    Map<String, String> attrs = attributes(gen.attr());
    String type = attrs.get("type");
    if (!Whitespace.trim(attrs.getOrDefault("row", "")).isEmpty()) {
      String pool = walkedPool == null ? null : poolNameOf(walkedPool);
      rowLinkGens.add(new RowLinks.Member(pool, gen, attrs));
    }

    // The reference's order: what applies to every generator first, then the type, then what
    // the type reads, and the gen's own if= condition last.
    checkRepeat(gen, attrs, type);
    checkWeight(gen, attrs, type);
    checkMask(gen, attrs);
    checkImperfections(gen, attrs, type);

    String condition = attrs.get("if");
    if ("pool".equals(type) && condition != null) {
      // A pool reference publishes a whole MEMBER, and a <gen> carrying `if` becomes a
      // conditional branch the pool resolver does not recognise — so no Ref.field column was
      // registered and ${{Ref.name}} reached the output as its own literal text, on every row
      // including the ones the condition selected.
      int[] where = at(gen.attr(), "if", line(gen), column(gen));
      error("TDC268",
          "if= is not supported on <gen type=\"pool\">: the reference publishes a whole MEMBER,"
              + " and a conditional one would register no fields at all",
          "To leave some rows without a member, use parent=\"\u2026\" \u2014 it masks the "
              + "reference the same way it masks any other sequence, and the fields come out "
              + "empty on the rows it excludes.",
          where[0], where[1]);
    } else if ("pool".equals(type) && !"sequence".equals(place)) {
      // Every other place a <gen> can stand has the same hole: the fallback after the if=
      // branches and a part of a composed sequence printed the marker too, and inside a <case>
      // or as a field the run stopped after a clean `check`.
      int[] where = at(gen, "type");
      error("TDC268",
          "<gen type=\"pool\"> publishes a whole MEMBER as Ref.field columns, so it cannot "
              + placeWhere(place),
          "Draw the member in a <sequence> of its own \u2014 <sequence name=\"Doc\"><gen "
              + "type=\"pool\" value=\"Doctors\"/></sequence> \u2014 and read its fields where "
              + "they are needed: ${{Doc.name}}.",
          where[0], where[1]);
    }

    if (type == null || Whitespace.trim(type).isEmpty()) {
      error("TDC040", "<gen> is missing a required \"type\" attribute",
          "Allowed types: text, file, template, number, regex, advanced_regex, … (11 more).", line(gen), column(gen));
    } else if (!GEN_TYPES.contains(type)) {
      errorNear("TDC041", "unknown gen type \"" + type + "\"",
          "Allowed types: " + candidates(GEN_TYPE_ORDER, 6) + ".",
          at(gen, "type")[0], at(gen, "type")[1], Diagnostic.closestMatch(type, GEN_TYPE_ORDER));
      // A generator of no known type is not judged further: every later complaint would be a
      // guess at what it was meant to be, and its if= is not read either.
      return;
    }
    // The ground-truth column is a name from here on, refused or not — so ${{NAME}} does not
    // raise TDC193 on top of the real error — where the reference declares it: after the type,
    // unless the type is unknown.
    String flagColumn = Whitespace.trim(attrs.getOrDefault("anomaly_flag", ""));
    if (!flagColumn.isEmpty()) {
      declare(flagColumn);
    }

    checkCaseAndOrder(gen, attrs);
    checkAnomalyFlag(gen, attrs, place);
    if ("case".equals(place)) {
      checkCaseGenIf(condition, at(gen, "if"));
    }
    checkSequentialRepeat(gen, attrs);

    // Before the per-type checks, and INSTEAD of them when it fires: a value holding
    // ${{…}} is not the value its generator will try to parse, so letting the generator
    // also complain would put a wrong explanation beside the right one.
    if (checkAttrInterpolation(gen, attrs, type)) {
      return;
    }

    // Where the generator stands, before anything about what it lacks or reads.
    checkDerivedPlace(gen, attrs, type, place);
    checkRequiredValue(gen, attrs, type);
    checkNumber(gen, attrs, type);
    checkRegexes(gen, attrs, type);
    checkSymbol(gen, attrs, type);
    checkDate(gen, attrs, type);
    checkTimeseries(gen, attrs, type);

    // Unknown attributes were found by the one pass over the whole file; what is left here is a
    // pack's own parameters, which need the registry and the locale in hand.
    if ("template".equals(type)) {
      checkTemplatePackParams(gen, attrs);
    }

    // Before the source path is resolved: a file read the wrong way is a mistake about the
    // READING, and hearing "no such file" first would send the reader looking in the wrong place.
    checkQuantileRead(gen, attrs, type);
    checkOneValueReadingRepeat(gen, attrs, type);
    checkSource(gen, attrs, type);
    checkHttp(gen, attrs, type);
    checkRunning(gen, attrs, type);
    checkStat(gen, attrs, type);
    checkFormula(gen, attrs, type, place);
    checkPrevInPool(gen, attrs, type, place);
    checkCounter(gen, attrs, type);
    checkDateTemplates(gen, attrs, type);
    // A conditional gen carries `if` as its branch condition, and a plain one may have one too.
    // An expression here is an expression like any other: left unchecked, a branch that can never
    // be taken looks exactly like a branch nobody happened to hit. Judged after the gen's own
    // attributes, as the reference judges it.
    if (condition != null) {
      int[] where = at(gen.attr(), "if", line(gen), column(gen));
      checkIfExpression(condition, where[0], where[1]);
      deferBuildCondition(condition, where[0], where[1], null, "if");
    }

    // missing_when= is a condition like any other — syntax now, names in the deferred pass —
    // whatever its structural checks said of it: without missing= it decides nothing, and a
    // broken or misspelt one is still a mistake worth naming. `_value` is the value being hidden.
    String when = Whitespace.trim(attrs.getOrDefault("missing_when", ""));
    if (!when.isEmpty()) {
      int[] where = at(gen.attr(), "missing_when", line(gen), column(gen));
      checkIfExpression(when, where[0], where[1]);
      deferBuildCondition(
          when, where[0], where[1], Imperfections.MISSING_VALUE_NAME, "missing_when");
    }
  }

  /**
   * {@code percent=} beside {@code order="sequential"}, on a {@code text} or {@code file}
   * generator: accepted, and read by nothing.
   *
   * <p>order="sequential" gives row r element `r mod N` — a rule about POSITION, which leaves no
   * room for a rule about SHARE. The engine ignores the percent outright, and nothing told the
   * user: percent="98,1,1" over a hundred rows came out 34/33/33 from a config check had called
   * valid.
   */
  private void sequentialDropsPercent(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    if ("sequential".equals(Whitespace.trim(attrs.getOrDefault("order", "")))
        && attrs.get("percent") != null) {
      error("TDC271",
          "percent=\"" + attrs.get("percent") + "\" is not read beside order=\"sequential\": "
              + "walking the list in order fixes which value each row gets, so there is no share "
              + "left to apportion",
          "Drop order=\"sequential\" to have the shares apportioned exactly, or drop percent= "
              + "and take the values in the order they are written \u2014 each one as often as "
              + "the others.",
          at(gen, "percent")[0], at(gen, "percent")[1]);
    }
  }

  /**
   * {@code anomaly_flag="NAME"} where it cannot be read.
   *
   * <p>Inside a {@code <case>} it is TDC246. One level out, a
   * sequence mints the ground-truth column only where the flagged gen IS its value: a name= turns
   * the gen into a FIELD and a second part makes it one piece of a joined string, and in both the
   * engine minted nothing while {@code check} called the config valid. Anywhere else the flag
   * needs a name, and an anomaly= beside it to record.
   */
  private void checkAnomalyFlag(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String place) {
    String raw = attrs.get("anomaly_flag");
    if (raw == null) {
      return;
    }
    String flag = Whitespace.trim(raw);
    int[] where = at(gen, "anomaly_flag");
    if ("case".equals(place)) {
      checkCaseGenFlag(raw, where);
      return;
    }
    if ("part".equals(place) || "field".equals(place)) {
      error("TDC283",
          "anomaly_flag=\"" + flag + "\" is not read on a <gen> that is one part of its <sequence>",
          "The flag records which ROWS were made outliers, and a sequence built from several "
              + "parts has no row-level column to put it in. Move this <gen> into a <sequence> "
              + "of its own \u2014 that also gives you the value as its own column.",
          where[0], where[1]);
      return;
    }
    if (flag.isEmpty()) {
      error("TDC193",
          "anomaly_flag must name the ground-truth column, e.g. anomaly_flag=\"IsOutlier\"", "",
          where[0], where[1]);
      return;
    }
    if (Whitespace.trim(attrs.getOrDefault("anomaly", "")).isEmpty()) {
      error("TDC193",
          "anomaly_flag=\"" + flag + "\" has no \"anomaly\" on the same <gen> \u2014 nothing to flag",
          "Add anomaly=\"p\" (a probability 0..1) to inject outliers, or remove anomaly_flag.",
          where[0], where[1]);
    }
  }

  /**
   * The {@code http} generator: everything knowable before the run.
   *
   * <p>A missing endpoint, an address that is not a URL, an {@code in=} naming nothing. The
   * transport failures — the service down, slow or wrong — cannot be known until the run and are
   * reported then; these can, and a run that calls a service is the most expensive kind to
   * discover a typo in.
   */
  private void checkHttp(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String type) {
    if (!"http".equals(type)) {
      return;
    }
    String src = attrs.get("src");
    if (src == null || Whitespace.trim(src).isEmpty()) {
      error("TDC065", "<gen type=\"http\"> requires a \"src\" attribute",
          "Point it at the service, e.g. src=\"http://127.0.0.1:5566/gen\".",
          at(gen, "src")[0], at(gen, "src")[1]);
    } else if (!isHttpUrl(Whitespace.trim(src))) {
      error("TDC066", "invalid http src \"" + Whitespace.trim(src) + "\" — must be an http:// or https:// URL",
          "e.g. src=\"http://127.0.0.1:5566/gen\" or src=\"https://svc.example.com/gen\".",
          at(gen, "src")[0], at(gen, "src")[1]);
    } else {
      // The path is signed, so it must reach the service exactly as TDC signed it — and a `.` or
      // `..` segment does not: some HTTP clients resolve it on the way, others send it as written.
      // See generators/HttpTarget.
      String dot = HttpTarget.dotSegmentOf(Whitespace.trim(src));
      if (dot != null) {
        error("TDC066",
            "invalid http src \"" + Whitespace.trim(src) + "\" — the path has a \"" + dot + "\" segment",
            "Write the path the service sees: \"http://host/a/../b\" is \"http://host/b\". The path"
                + " is signed exactly as written, so it cannot be left to the HTTP client to"
                + " resolve.",
            at(gen, "src")[0], at(gen, "src")[1]);
      }
    }

    String in = attrs.get("in");
    if (in != null && !declaredNames.contains(Whitespace.trim(in))) {
      error("TDC067", "in=\"" + Whitespace.trim(in) + "\" does not name a sequence declared before this one",
          "The value sent per row comes from an earlier <sequence>; declare it above.",
          at(gen, "in")[0], at(gen, "in")[1]);
    }

    String onError = attrs.get("on_error");
    if (onError != null && !"fail".equals(onError) && !"empty".equals(onError)) {
      error("TDC068", "invalid on_error \"" + onError + "\" — expected \"fail\" or \"empty\"",
          "fail (default) stops the run; empty blanks the cell and continues.",
          at(gen, "on_error")[0], at(gen, "on_error")[1]);
    }

    // `timeout=` is SECONDS. Left unchecked, the five implementations disagreed
    // twice: four fell back to the default in silence, Python threw at run time
    // — and Python read it as milliseconds, so `timeout="30"` gave up in 30ms.
    String timeout = attrs.get("timeout");
    if (timeout != null && !isPositiveSeconds(timeout)) {
      error("TDC069",
          "invalid timeout \"" + Whitespace.trim(timeout) + "\" — expected a positive number of seconds",
          "timeout=\"30\" waits thirty seconds for one answer. Omit it for the default of 30.",
          at(gen, "timeout")[0], at(gen, "timeout")[1]);
    }

    // batch / parallel — how the column is cut into requests, and how many may be on the wire at
    // once. Whole numbers above zero: a batch of 2.5 rows or of none is a config asking for
    // something no request can be.
    String[][] counts = {
      {"batch", "batch=\"10000\" sends ten thousand rows per request. Omit it for the default of"
          + " 10000."},
      {"parallel", "parallel=\"4\" lets four requests be on the wire at once. Omit it for one at a"
          + " time."},
    };
    for (String[] knob : counts) {
      String raw = attrs.get(knob[0]);
      if (raw == null) {
        continue;
      }
      String text = Whitespace.trim(raw);
      boolean ok = !text.isEmpty() && text.chars().allMatch(c -> c >= '0' && c <= '9');
      if (ok) {
        // 2^53 - 1: the largest whole number the reference reads exactly.
        java.math.BigInteger n = new java.math.BigInteger(text);
        ok = n.signum() > 0 && n.compareTo(java.math.BigInteger.valueOf(9_007_199_254_740_991L)) <= 0;
      }
      if (!ok) {
        error("TDC313",
            "invalid " + knob[0] + " \"" + text + "\" — expected a whole number above zero",
            knob[1],
            at(gen, knob[0])[0], at(gen, knob[0])[1]);
      }
    }

    // secret — the key a request is signed with. Three spellings, and only the literal is worth
    // saying anything about: a config travels into version control, and the secret would travel
    // with it. A warning rather than an error, because a service on 127.0.0.1 for an afternoon is
    // a real use and refusing it would only teach people to write it somewhere worse.
    String secret = attrs.get("secret");
    if (secret != null) {
      String raw = Whitespace.trim(secret);
      int[] where = at(gen, "secret");
      if (raw.isEmpty()) {
        error("TDC284", "secret=\"\" has no key to sign with",
            "Name where the key lives: secret=\"env:TDC_HTTP_SECRET\" or "
                + "secret=\"file:~/.tdc/service.key\". Remove the attribute to send the request "
                + "unsigned.",
            where[0], where[1]);
      } else if (!raw.startsWith("env:") && !raw.startsWith("file:")) {
        warn("TDC284",
            "secret= is written into the config, so it travels wherever the config does",
            "A config goes into version control and the key goes with it. "
                + "secret=\"env:TDC_HTTP_SECRET\" reads it from the environment, "
                + "secret=\"file:~/.tdc/service.key\" from a file the repository does not hold.",
            where[0], where[1]);
      }
    }
  }

  private static boolean isPositiveSeconds(String raw) {
    double seconds = Numbers.plain(Whitespace.trim(raw));
    return Double.isFinite(seconds) && seconds > 0;
  }

  /**
   * Whether {@code src=} names an http(s) service. Checked on the URL that is actually sent — the
   * path and query rebuilt by {@link HttpTarget} — not on {@code src} as written: a space, a
   * {@code |} or a stray {@code %} in the path is encoded on the way, so it is a sendable address
   * (and the reference accepts it), where {@code java.net.URI} alone would refuse it.
   */
  private static boolean isHttpUrl(String value) {
    try {
      java.net.URI uri = java.net.URI.create(HttpTarget.of(value).url());
      String scheme = uri.getScheme();
      return uri.isAbsolute()
          && ("http".equals(scheme) || "https".equals(scheme))
          && uri.getHost() != null;
    } catch (RuntimeException e) {
      return false;
    }
  }

  /** A {@code mask=} that does not parse. Caught here rather than on the first row. */
  private void checkMask(TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    String mask = attrs.get("mask");
    if (mask == null) {
      return;
    }
    try {
      io.github.nickliapin.tdc.format.Mask.check(mask);
    } catch (RuntimeException e) {
      error("TDC199", e.getMessage(),
          "Indices are 0-based; ranges use \"..\", e.g. mask=\"x[0..3]\" or mask=\"w[-1], w[0]\".",
          at(gen, "mask")[0], at(gen, "mask")[1]);
    }
  }

  /**
   * {@code missing="p"} and {@code anomaly="p"}: a probability, and something to spend it on.
   *
   * <p>Both were parsed only where they are used, deep in the sequence builder, so {@code check}
   * called a config valid and the run then stopped on {@code anomaly="10x"}. A check that passes
   * what the very next command refuses is worse than no check. The generator keeps its own parse
   * as a backstop, for callers who build a gen through the library without validating.
   *
   * <p>The second half is a request that would be honoured and still do nothing. An anomaly
   * multiplies the selected value by {@code anomaly_factor}, so a {@code value=} list with no
   * number anywhere in it has nothing to perturb and ten rows come back ordinary with no sign
   * that 30% of them were meant to be outliers. Only a {@code type="text"} list is judged: it is
   * the only source whose whole candidate set is written in the config.
   */
  /**
   * {@code missing_when="…"} — the condition that turns MCAR into MAR or MNAR.
   *
   * <p>Only the STRUCTURAL mistakes are caught here. The expression itself takes the road every
   * other condition takes: the parser now, the deferred name pass afterwards, which reports a
   * word that looks like a column and is not. A second name rule written here would have been
   * the easy thing and the wrong one — {@code if="Tier == hi"} proves a bare word is a legal
   * literal, and a rule invented here would refuse configs the language accepts elsewhere.
   */
  private void checkMissingWhen(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    String raw = attrs.get("missing_when");
    if (raw == null) {
      return;
    }
    int[] where = at(gen.attr(), "missing_when", line(gen), column(gen));
    if (Whitespace.trim(raw).isEmpty()) {
      error("TDC303",
          "missing_when=\"\" is empty — it decides which rows may go missing",
          "Give it a condition (missing_when=\"Age < 30\"), or drop it: without one every row "
              + "is eligible, which is MCAR.",
          where[0], where[1]);
      return;
    }
    // Only the structural mistakes here; the condition itself is checked at the end of the
    // <gen>'s checks, like every other condition.
    String rate = attrs.get("missing");
    if (rate == null || Whitespace.trim(rate).isEmpty()) {
      error("TDC303",
          "missing_when= without missing= — nothing can go missing, so the condition decides "
              + "nothing",
          "Add the rate the eligible rows go missing at: missing=\"0.4\".",
          where[0], where[1]);
      return;
    }
    // A repeated cell holds SEVERAL values on one row, and the condition asks about one. Both
    // readings are defensible — test each element, or test the row — so the combination is
    // refused rather than guessed at. It used to be accepted and ignored.
    String repeat = attrs.get("repeat");
    if (repeat != null && !Whitespace.trim(repeat).isEmpty()) {
      error("TDC303",
          "missing_when= is not read on a <gen> with repeat= — a repeated cell holds several "
              + "values, and the condition asks about one",
          "Drop repeat=, or drop missing_when= and use plain missing=\"p\", which does apply "
              + "to every element of the cell.",
          where[0], where[1]);
    }
  }

  private void checkImperfections(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String type) {
    checkMissingWhen(gen, attrs);
    for (String key : List.of("anomaly", "missing")) {
      String raw = attrs.get(key);
      if (raw == null || Whitespace.trim(raw).isEmpty() || isProbability(raw)) {
        continue;
      }
      error("TDC242",
          key + "=\"" + raw + "\" is not a probability — it must be a number in [0, 1]",
          "anomaly".equals(key)
              ? "It is the share of values turned into outliers: anomaly=\"0.05\" spikes one "
                  + "value in twenty."
              : "It is the share of values blanked: missing=\"0.1\" empties one value in ten.",
          at(gen, key)[0], at(gen, key)[1]);
    }

    checkFactorOfOne(gen, attrs);

    String raw = attrs.get("anomaly");
    if (raw == null || !isProbability(raw) || Numbers.decimal(raw) == 0.0) {
      return;
    }
    if (Ordering.printsNoNumber(attrs)) {
      error("TDC243",
          "anomaly=\"" + raw + "\" has nothing to perturb — a date printed as \""
              + attrs.getOrDefault("format", "L") + "\" is not a number",
          "An anomaly multiplies a number by anomaly_factor, so a date comes back unchanged. For "
              + "dates far from the others, give a <mix> a second range, or drop anomaly=.",
          at(gen, "anomaly")[0], at(gen, "anomaly")[1]);
      return;
    }
    if (!"text".equals(type)) {
      return;
    }
    String listed = attrs.get("value");
    if (listed == null || Whitespace.trim(listed).isEmpty()) {
      return;
    }
    // The rule the engines spike by — a plain decimal — so a list of 0x10, 1e3 and +7 is as
    // inert here as it is at run time.
    for (String piece : listed.split(",", -1)) {
      if (io.github.nickliapin.tdc.generators.Imperfections.spikeable(Whitespace.trim(piece)) != null) {
        return;
      }
    }
    error("TDC243",
        "anomaly=\"" + raw + "\" has nothing to perturb — no value in \"" + listed
            + "\" is a number",
        "An anomaly multiplies a numeric value by anomaly_factor, so a list of words comes back "
            + "unchanged. Put the anomaly on a numeric generator, or drop it.",
        at(gen, "anomaly")[0], at(gen, "anomaly")[1]);
  }

  /**
   * {@code anomaly_factor="1"} multiplies every spiked value by one, so no value moves and the
   * {@code anomaly_flag} column is {@code false} on every row: a column that looks dirtied and is
   * not. A warning, not an error — the config runs, it just does nothing. Only 1 is named. Zero
   * and a negative factor move every value but 0, so they are real anomalies however odd they
   * look. The factor is read as a plain decimal, the one number shape all five implementations
   * agree on, so {@code 1}, {@code 1.0} and {@code 01} are named and nothing that only one host's
   * parser calls 1 is.
   */
  private void checkFactorOfOne(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    String raw = attrs.get("anomaly_factor");
    if (raw == null) {
      return;
    }
    if (!Whitespace.trim(raw).isEmpty() && !Double.isFinite(asNumber(raw))) {
      error("TDC090", "invalid anomaly_factor \"" + raw + "\" — expected a number", "",
          at(gen, "anomaly_factor")[0], at(gen, "anomaly_factor")[1]);
      return;
    }
    Double factor = io.github.nickliapin.tdc.generators.Imperfections.spikeable(Whitespace.trim(raw));
    if (factor == null || factor != 1.0) {
      return;
    }
    warn("TDC329",
        "anomaly_factor=\"" + raw + "\" leaves every value as it was",
        "A spike multiplies the value by anomaly_factor, so a factor of 1 changes nothing and "
            + "anomaly_flag is false on every row. Use a factor other than 1, or drop anomaly=.",
        at(gen, "anomaly_factor")[0], at(gen, "anomaly_factor")[1]);
  }

  /** True when the text is a finite number — the same test the generators apply. */
  private static boolean isNumber(String raw) {
    if (raw.isEmpty()) {
      return false;
    }
    try {
      return Double.isFinite(Numbers.decimal(raw));
    } catch (NumberFormatException e) {
      return false;
    }
  }

  /** True when the text is a probability the generators will accept. */
  private static boolean isProbability(String raw) {
    if (!isNumber(raw)) {
      return false;
    }
    double p = Numbers.decimal(raw);
    return p >= 0.0 && p <= 1.0;
  }

  /**
   * A {@code src=} that names a file nobody can read.
   *
   * <p>Checked before the run rather than during it: a missing file discovered on row one of a
   * million-row job has already cost whatever the job cost.
   */
  /**
   * {@code fit="low..high"} — where a drawing read from a FILE lands on the value axis.
   *
   * <p>A file carries a shape and nothing else, so its own lowest and highest point are the only
   * two things that can be measured; {@code fit=} says what they become. Typed points already
   * carry a board, so the two spellings cannot both be right about the same drawing.
   */
  private void checkFit(TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    String raw = attrs.get("fit");
    if (raw == null || Whitespace.trim(raw).isEmpty()) {
      return;
    }
    raw = Whitespace.trim(raw);
    int[] at = at(gen, "fit");

    List<String> drawn = new ArrayList<>();
    for (String name : List.of("points", "upper", "lower")) {
      String value = attrs.get(name);
      if (value != null && !Whitespace.trim(value).isEmpty()) {
        drawn.add(name + "=");
      }
    }
    if (!drawn.isEmpty()) {
      error("TDC300",
          "fit= is not read beside " + String.join(" and ", drawn)
              + " — those points already carry a board",
          "A typed point is a percentage of the 0..100 board, so 80 already means 80% of y_range "
              + "and there is nothing left for fit= to place. fit= is for a drawing read from "
              + "src=, whose numbers are in some other tool's units. Drop one of the two.",
          at[0], at[1]);
      return;
    }

    String[] parts = raw.split("\\.\\.", -1);
    double low = 0;
    double high = 0;
    boolean band = parts.length == 2;
    if (band) {
      try {
        low = Numbers.decimal(parts[0]);
        high = Numbers.decimal(parts[1]);
        band = Double.isFinite(low) && Double.isFinite(high);
      } catch (NumberFormatException e) {
        band = false;
      }
    }
    if (!band) {
      error("TDC300",
          "fit=\"" + raw + "\" is not a band",
          "Write fit=\"low..high\" with two numbers — the values the drawing's lowest and "
              + "highest point become. Omit it entirely to have the drawing fill y_range.",
          at[0], at[1]);
      return;
    }
    if (low > high) {
      error("TDC300",
          "fit=\"" + raw + "\" counts down — the low bound is above the high one",
          "Write the smaller number first. Turning the drawing upside down is a different "
              + "request, and it is not what this attribute does.",
          at[0], at[1]);
      return;
    }

    String yRange = trimmed(attrs.get("y_range"));
    double[] axis;
    try {
      axis = io.github.nickliapin.tdc.pattern.PatternGen.yRange(yRange);
    } catch (RuntimeException e) {
      return; // y_range's own fault
    }
    if (low < Math.min(axis[0], axis[1]) || high > Math.max(axis[0], axis[1])) {
      error("TDC300",
          "fit=\"" + raw + "\" goes outside y_range=\"" + yRange + "\"",
          "fit= places the drawing on the value axis, and y_range= is that axis: nothing leaves "
              + "it. Keep both ends of fit= inside y_range, or widen y_range.",
          at[0], at[1]);
    }
  }

  /**
   * Two drawings on one gen.
   *
   * <p>{@code upper=}/{@code lower=} was read before {@code points=}, and {@code points=} before
   * {@code src=}, so the second one was drawn, exported, typed in — and left out without a word.
   */
  private void checkOneDrawing(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    List<String> drawings = new ArrayList<>();
    for (List<String> spelling : List.of(List.of("points"), List.of("upper", "lower"), List.of("src"))) {
      List<String> given = new ArrayList<>();
      for (String name : spelling) {
        if (!trimmed(attrs.get(name)).isEmpty()) {
          given.add(name + "=");
        }
      }
      if (!given.isEmpty()) {
        drawings.add(String.join("/", given));
      }
    }
    if (drawings.size() < 2) {
      return;
    }
    int last = drawings.size() - 1;
    error("TDC244",
        "<gen type=\"pattern\"> carries " + String.join(", ", drawings.subList(0, last)) + " and "
            + drawings.get(last) + " — a pattern reads one drawing",
        "Keep one: points= for a line, upper= with an optional lower= for a band, or src= for a "
            + "drawing in a file.",
        line(gen), column(gen));
  }

  /** {@code spread=} as the run reads it, refused beside a drawing read as a distribution. */
  private static void checkSpreadForMode(Map<String, String> attrs) {
    double spread = io.github.nickliapin.tdc.pattern.PatternGen.spread(attrs);
    if ("density".equals(trimmed(attrs.get("mode")).toLowerCase(java.util.Locale.ROOT))) {
      io.github.nickliapin.tdc.pattern.PatternGen.refuseSpreadInDensity(spread);
    }
  }

  /** What the generator said about one drawing attribute, said by {@code check} in the same words. */
  private void refusedDrawing(
      TDCParser.SelfClosingElementContext gen, String attribute, RuntimeException refusal) {
    int[] at = at(gen, attribute);
    error("TDC285", refusal.getMessage(),
        "Every drawing attribute is checked before the run, so `check` and the run agree.",
        at[0], at[1]);
  }

  private void checkSource(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String type) {
    if (!"file".equals(type) && !"pattern".equals(type)) {
      return;
    }
    int before = diagnostics.size();
    if ("pattern".equals(type)) {
      checkFit(gen, attrs);
      checkOneDrawing(gen, attrs);
    }
    // `y_range=` is the value axis a drawing is brought into, and a drawing has no scale of its
    // own. The generator refuses without it, but a refusal at run time is not enough: a config
    // that passes `check` and then dies is the exact defect this validator exists to close.
    if ("pattern".equals(type)) {
      String axis = attrs.get("y_range");
      if (axis == null || Whitespace.trim(axis).isEmpty()) {
        error("TDC293",
            "<gen type=\"pattern\"> needs y_range — a drawing has no scale of its own",
            "y_range=\"min..max\" is the value axis the picture is brought into: its floor is "
                + "the minimum, its top is the maximum, and nothing leaves the range. Without it "
                + "the drawing would be measured against its own ink, so a flat line halfway up "
                + "would come out at the floor. Write y_range=\"0..100\" for a percentage "
                + "canvas, or the units you actually mean.",
            line(gen), column(gen));
      }
    }
    // `src=` is one of three ways to hand a drawing a shape, so its absence is only a mistake
    // when the other two are absent too — the drawing equivalent of a regex with no pattern,
    // which TDC095 and TDC128 have always caught before the run.
    if ("pattern".equals(type)) {
      boolean drawable = false;
      for (String key : List.of("points", "src", "upper")) {
        String value = attrs.get(key);
        if (value != null && !Whitespace.trim(value).isEmpty()) {
          drawable = true;
          break;
        }
      }
      if (!drawable) {
        error("TDC244",
            "<gen type=\"pattern\"> has nothing to draw from",
            "Give it a shape: points=\"0,0 1,5 2,3\", src=\"curve.svg\" (or a PNG), or "
                + "upper=\"…\" with an optional lower=\"…\" for a band.",
            line(gen), column(gen));
        return;
      }
    }
    // The drawing attributes whose value is a fixed word, a number or a list of points. They used
    // to be read only by the generator, so `check` called mode="banana" valid and the run then
    // refused it with a bare sentence and no code.
    // The GENERATOR's own readers are called here rather than their rules repeated: a second
    // copy is a second thing to keep in step, and drifting apart is the failure being closed.
    if ("pattern".equals(type)) {
      for (String name :
          List.of(
              "points", "upper", "lower", "mode", "interp", "spread", "ink_threshold", "decimals",
              "y_range")) {
        // A blank y_range= is TDC293: the axis is missing, not misspelt.
        if (attrs.get(name) == null || ("y_range".equals(name) && Whitespace.trim(attrs.get(name)).isEmpty())) {
          continue;
        }
        try {
          switch (name) {
            // The three that carry a DRAWING, read by the same code the run uses.
            case "points", "upper", "lower" ->
                io.github.nickliapin.tdc.pattern.Curve.of(
                    io.github.nickliapin.tdc.pattern.PatternGen.points(attrs.get(name)),
                    null, 0, null, io.github.nickliapin.tdc.pattern.Curve.Interp.LINEAR);
            case "mode" -> io.github.nickliapin.tdc.pattern.PatternGen.mode(attrs.get(name));
            case "interp" -> io.github.nickliapin.tdc.pattern.PatternGen.interp(attrs.get(name));
            case "spread" -> checkSpreadForMode(attrs);
            case "ink_threshold" ->
                io.github.nickliapin.tdc.pattern.PatternGen.inkThreshold(attrs);
            case "y_range" -> io.github.nickliapin.tdc.pattern.PatternGen.yRange(attrs.get(name));
            default -> io.github.nickliapin.tdc.pattern.PatternGen.decimals(attrs);
          }
        } catch (RuntimeException e) {
          refusedDrawing(gen, name, e);
        }
      }
    }

    // Read only where the file is, so on a plain list header="maybe" stopped the run alone.
    boolean headerKnown =
        !"file".equals(type)
            || checkBooleanAttr(
                gen.attr(), "header", io.github.nickliapin.tdc.generators.FileGen::isHeaderWord);

    String src = attrs.get("src");
    if (src == null || Whitespace.trim(src).isEmpty()) {
      return;
    }
    // The same resolution the generator itself performs, or the validator would refuse a config
    // the run would have handled — an @data/ source above all.
    java.nio.file.Path path;
    try {
      path = io.github.nickliapin.tdc.generators.FileGen.resolve(src, baseDir, dataRoots());
    } catch (RuntimeException e) {
      // The path cannot be resolved at all — an @data/ source with no data folder to look in.
      // Worded as the reference words it: the source as written, and that nothing was tried.
      // A file:// URL that is not one has no list of attempts to show.
      error("TDC061", "cannot read file \"" + src + "\"",
          Whitespace.trim(src).startsWith("file://")
              ? "Paths are relative to the current data-source base directory."
              : io.github.nickliapin.tdc.generators.FileGen.formatAttempts(List.of()),
          at(gen, "src")[0], at(gen, "src")[1]);
      return;
    }
    if (!java.nio.file.Files.isReadable(path)) {
      error("TDC061", "cannot read file \"" + src + "\"",
          io.github.nickliapin.tdc.generators.FileGen.formatAttempts(
              io.github.nickliapin.tdc.generators.FileGen.attempts(src, baseDir, dataRoots())),
          at(gen, "src")[0], at(gen, "src")[1]);
      return;
    }
    if ("pattern".equals(type)) {
      // Read as the run will read it, once nothing else is wrong with the gen: a picture with no
      // ink and an interlaced PNG are refused only by looking inside.
      if (diagnostics.size() == before) {
        try {
          io.github.nickliapin.tdc.pattern.PatternGen.of(attrs, baseDir, dataRoots());
        } catch (RuntimeException e) {
          refusedDrawing(gen, "src", e);
        }
      }
      return;
    }
    if (attrs.get("column") == null || !headerKnown) {
      return;
    }
    // A column that names nothing in the file: caught by loading it, which is the only way to
    // know, and cheap next to discovering it a million rows in.
    try {
      io.github.nickliapin.tdc.generators.FileGen.load(attrs, baseDir, dataRoots());
    } catch (RuntimeException e) {
      error("TDC062", e.getMessage(),
          "For CSV files, use a header name like column=\"email\" or a 1-based index like "
              + "column=\"2\".",
          at(gen, "column")[0], at(gen, "column")[1]);
    }
  }

  /** Every generator that cannot work without one particular attribute. */
  /**
   * Every attribute is spelled right AND read by this generator.
   *
   * <p>An ignored attribute is a request the config made and silently did not get, which is
   * indistinguishable from a typo — and the data comes out looking fine either way, which is what
   * makes it worth stopping for. All errors, matching the reference.
   */
  /**
   * Why {@code repeat=} cannot sit on a generator that publishes one value per row.
   *
   * <p>Kept apart from the formatting-layer note the other wrappers get: that one ends by pointing
   * at {@code ${{Total|mask:x}}}, which answers {@code mask=} and is no answer to someone asking
   * for a list.
   */
  private static String repeatNote(String type, String value, boolean measuresFrom) {
    if ("pool".equals(type)) {
      String pool = value == null || Whitespace.trim(value).isEmpty() ? "Products" : Whitespace.trim(value);
      return "a type=\"pool\" reference draws one member of \"" + pool + "\" per row — a whole "
          + "record — so there is no list for repeat= to build. A list in one cell is repeat= on "
          + "a generator that draws values, such as type=\"text\" or type=\"regex\"; to print "
          + "every member of the pool, iterate it with <line each=\"" + pool + "\">.";
    }
    if (measuresFrom) {
      return "a date measured from another column with of= has one date per row, measured from "
          + "that row's source, so there is no list for repeat= to build.";
    }
    return "a type=\"" + type + "\" generator publishes one value per row, computed from columns "
        + "that already exist, so there is no list for repeat= to build.";
  }

  private void checkGenAttributes(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String type) {
    if ("template".equals(type)) {
      checkBuiltinTemplateAttrs(gen, attrs);
      // A pack's parameters are open-ended, so the "is this a known name" half cannot run
      // here — but which type reads order= does not depend on the pack, and that half is why
      // order= and parent= sat on a template generator doing nothing.
      for (String name : attrs.keySet()) {
        if (MISPLACED.containsKey("gen:" + name)) {
          ignored(gen, name, MISPLACED.get("gen:" + name));
          continue;
        }
        // A name the pack may claim is the pack's business, and the pack-parameter check
        // judges it with the registry in hand. The line is drawn by what the ENGINE reads
        // before the pack runs; everything else is handed to the pack as an override.
        java.util.Set<String> owns =
            PackBody.ENGINE_ATTRIBUTES.contains(name) ? ATTRIBUTE_OWNERS.get(name) : null;
        if (owns != null && !owns.contains("template")) {
          ignored(gen, name, "\"" + name + "\" belongs to " + generators(owns)
              + " — a type=\"template\" generator ignores it.");
          continue;
        }
        sayUnread(gen, name, type, attrs);
      }
      return;
    }

    String distribution = attrs.get("distribution");
    boolean hasDistribution = distribution != null && !Whitespace.trim(distribution).isEmpty();
    String order = Whitespace.trim(attrs.getOrDefault("order", ""));

    // A misspelled attribute, said below, may be the very one another waits for.
    boolean misspelled = !GEN_ATTRS.containsAll(attrs.keySet());
    for (String name : attrs.keySet()) {
      if (!GEN_ATTRS.contains(name)) {
        ignored(gen, name, MISPLACED.getOrDefault("gen:" + name, UNKNOWN_GEN_ATTR));
        continue;
      }
      // A distribution parameter with no distribution asked for shapes nothing.
      if (DISTRIBUTION_PARAMS.contains(name) && !hasDistribution) {
        ignored(gen, name,
            "\"" + name + "\" is a parameter of a named distribution — add distribution=\"…\" "
                + "for it to mean anything. To bound a plain number, put the range in "
                + "value=\"10..20\".");
        continue;
      }
      // cycle= says what happens when a WALK runs out. Without a walk there is nothing to
      // run out of: the generator draws, and a draw never ends.
      if ("cycle".equals(name) && !"sequential".equals(order)) {
        ignored(gen, name,
            "cycle= says what happens when order=\"sequential\" reaches the end of its source. "
                + "Without order=\"sequential\" the generator draws, and a draw never runs out.");
        continue;
      }
      // A date measured from another column is the fourth member of the derived family, and
      // it was the one nobody added. `running`, `stat` and `formula` are keyed by TYPE below,
      // which a date offset cannot be: it is `type="date"` plus `of=`, and a plain
      // `type="date"` reads every one of these correctly. So it is keyed on `of=` instead.
      //
      // Measured over six rows, each byte-identical to the plain run: mask=, case=, missing=,
      // missing_as=, anomaly= with its factor, repeat= and percent= all did nothing while
      // `check` called the config valid.
      if ("date".equals(type)
          && !Whitespace.trim(attrs.getOrDefault("of", "")).isEmpty()
          && OFFSET_WRAPPERS_NOT_READ.contains(name)) {
        ignored(gen, name,
            "repeat".equals(name)
                ? repeatNote(type, attrs.get("value"), true)
                : "a date measured from another column with of= is built in declaration order, "
                    + "before the formatting layer runs — the same place a running total is "
                    + "built. Apply it where the value is printed instead: ${{Later|mask:x}}, "
                    + "${{Later|upper}}.");
        continue;
      }
      // A wrapper the type never puts its value through. Separate from the ownership table
      // because the name IS a general wrapper — it works on almost every type, and these two
      // resolve before the layer that applies it.
      if (type != null && WRAPPERS_NOT_READ.getOrDefault(type, java.util.Set.of()).contains(name)) {
        // A pool reference is the odd one here: it hands the row a whole MEMBER, not a
        // number. The note said "its number" because the sentence was written for
        // `running` and `stat` and then templated over the type name.
        String held = "pool".equals(type) ? "the member it drew" : "its number";
        ignored(gen, name,
            "repeat".equals(name)
                ? repeatNote(type, attrs.get("value"), false)
                : "a type=\"" + type + "\" generator publishes " + held + " as it stands — the "
                    + "formatting layer does not run for it. Apply it where the value is printed "
                    + "instead: ${{Total|mask:x}}, ${{Total|upper}}.");
        continue;
      }
      java.util.Set<String> owners = ATTRIBUTE_OWNERS.get(name);
      if (owners != null && type != null && !owners.contains(type)) {
        ignored(gen, name,
            "\"" + name + "\" belongs to " + generators(owners) + " — a type=\"" + type
                + "\" generator ignores it.");
        continue;
      }
      if (!misspelled) {
        sayUnread(gen, name, type, attrs);
      }
    }
  }

  /** Report {@code name} when nobody reads it beside the attributes this {@code <gen>} has. */
  private void sayUnread(
      TDCParser.SelfClosingElementContext gen, String name, String type, Map<String, String> attrs) {
    Companions.Unread said = Companions.unread(name, type, attrs);
    if (said != null) {
      int[] where = at(gen, name);
      error("TDC015", said.message(), said.hint(), where[0], where[1]);
    }
  }

  /**
   * The two pack-less template paths, against their own closed parameter sets.
   *
   * <p>A pack declares its own parameters and is judged with the registry in hand; these two are
   * backed by no pack, so nothing else checks them.
   */
  private void checkBuiltinTemplateAttrs(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    String path = attrs.get("value");
    java.util.Set<String> params = path == null ? null : BUILTIN_TEMPLATE_PARAMS.get(path);
    if (params == null) {
      // A pack address: its parameters are judged with the registry in hand, where the <gen>
      // is walked — see checkTemplatePackParams.
      return;
    }
    java.util.Set<String> allowed = new LinkedHashSet<>(params);
    allowed.addAll(TEMPLATE_COMMON_ATTRS);
    for (String name : attrs.keySet()) {
      if (!allowed.contains(name)) {
        ignored(gen, name, "Parameters of \"" + path + "\": " + candidates(params) + ".", allowed);
      }
    }
  }

  /**
   * The parameters of a template whose path names a pack, judged against the pack itself.
   *
   * <p>When nothing is known about the pack, a name no generator takes at all is still refused:
   * it cannot be a parameter of anything this run can see.
   */
  private void checkTemplatePackParams(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    String raw = attrs.get("value");
    if (raw != null && BUILTIN_TEMPLATE_PARAMS.containsKey(raw)) {
      return;
    }
    // A pack that declares no parameters — a value list, an address that does not resolve —
    // has nothing to judge a name against, and the reference says nothing about one: a name
    // outside the engine's own is handed to the pack, and only the pack can refuse it.
    String path = raw == null ? "" : Whitespace.trim(raw);
    checkPackParams(gen, attrs, path);
  }

  /**
   * {@code uniq="true"} where the value is not DRAWN, so there is no pool to take from.
   *
   * <p>Uniqueness is a property of a draw — without replacement on a simple sequence, a
   * rearrangement of the columns on a compound one. A computed result and a conditional pick are
   * neither, so the attribute could only be ignored, and it used to be in silence: the config
   * claimed the column was unique and the data disagreed without a word.
   */
  /**
   * {@code uniq="true"} on a composed value that joins two or more DRAWN parts.
   *
   * <p>One drawn part plus constants is fine and honoured: appending a constant cannot make two
   * different draws collide. Two drawn parts have no fixed widths, so a unique set of parts is not
   * a unique join — {@code 9} + {@code 15} and {@code 91} + {@code 5} are the same three
   * characters.
   */
  /**
   * Attributes that reach the value AFTER it is drawn, and so cannot survive a draw without
   * replacement. Each can make two distinct draws print the same text — a mask hides the digits
   * that told them apart, {@code case} folds {@code ab} and {@code AB} together, {@code missing}
   * writes the same blank on many rows, {@code repeat} turns the cell into a list.
   */
  private static final String[] DROPPED_BY_UNIQ = {
    "mask", "case", "missing", "missing_as", "missing_when", "repeat", "separator", "distinct", "anomaly",
    "anomaly_flag"
  };

  /**
   * {@code uniq="true"} on a simple sequence whose {@code <gen>} also asks for formatting.
   *
   * <p>The uniq path produces the column directly and never reaches the pipeline that applies
   * these attributes, so they used to vanish in silence. Applying them instead would break the
   * promise the other way round: a mask maps two distinct draws onto the same characters. So the
   * combination is refused and the attribute is named. {@code increment} and {@code decrement}
   * are exempt — unique by construction, they keep their ordinary build.
   */
  private void uniqDropsGenAttrs(
      TDCParser.OpenCloseElementContext open,
      String name,
      java.util.List<java.util.Map<String, String>> gens) {
    String uniq = attributes(open.attr()).get("uniq");
    if (uniq == null || !"true".equals(Whitespace.trim(uniq).toLowerCase(java.util.Locale.ROOT))) {
      return;
    }
    // Every <gen> the uniq construction replaces: the ONE unnamed gen of a simple sequence, or
    // ALL the fields of a compound one. Looking only at the simple shape missed the case that
    // mattered — a compound carrying missing="0.4" produced ZERO blanks over twelve rows.
    // A literal beside the one gen makes the body composed, and the composed rules decide: the
    // drawn part is drawn without replacement, and the attribute is refused only on its fields.
    boolean simple =
        gens.size() == 1 && !hasDataLiteral(open) && !gens.get(0).containsKey("name");
    java.util.List<java.util.Map<String, String>> members = new java.util.ArrayList<>();
    if (simple) {
      members.add(gens.get(0));
    } else {
      for (java.util.Map<String, String> g : gens) {
        if (g.containsKey("name")) {
          members.add(g);
        }
      }
    }
    if (members.isEmpty()) {
      return;
    }
    java.util.List<String> asked = new java.util.ArrayList<>();
    for (java.util.Map<String, String> gen : members) {
      String kind = gen.getOrDefault("type", "");
      if ("increment".equals(kind) || "decrement".equals(kind)) {
        continue;
      }
      for (String a : DROPPED_BY_UNIQ) {
        if (gen.containsKey(a) && !asked.contains(a + "=")) {
          asked.add(a + "=");
        }
      }
    }
    if (asked.isEmpty()) {
      return;
    }
    String listed = String.join(", ", asked);
    int[] pos = at(open.attr(), "uniq", line(open), column(open));
    error("TDC267",
        "uniq=\"true\" on <sequence name=\"" + (name == null ? "?" : name) + "\"> cannot be "
            + "combined with " + listed + " on its <gen>: a draw without replacement produces the "
            + "values directly, so nothing that rewrites them afterwards runs",
        "Two ways out. Drop the attribute if the uniqueness is what you wanted \u2014 or drop "
            + "uniq= and keep the formatting, since a masked, blanked or repeated column cannot "
            + "be unique as text anyway: a mask maps different values onto the same characters.",
        pos[0], pos[1]);
  }

  /**
   * {@code <distinct>} inside a {@code uniq="true"} sequence.
   *
   * <p>Documented as independent and they are not: {@code <distinct>} repairs a row so its fields
   * differ, and {@code uniq} afterwards rearranges the whole columns without knowing which
   * pairings the repair ruled out. Measured on twelve rows over exactly twelve legal distinct
   * pairs, the run still produced {@code s,s} and {@code q,q}.
   */
  private void uniqWithDistinct(TDCParser.OpenCloseElementContext open, String name) {
    String uniq = attributes(open.attr()).get("uniq");
    if (uniq == null || !"true".equals(Whitespace.trim(uniq).toLowerCase(java.util.Locale.ROOT))) {
      return;
    }
    boolean hasDistinct = false;
    for (TDCParser.ElementContext child : open.content().element()) {
      TDCParser.OpenCloseElementContext inner = child.openCloseElement();
      if (inner != null && "distinct".equals(inner.name.getText())) {
        hasDistinct = true;
        break;
      }
    }
    if (!hasDistinct) {
      return;
    }
    int[] pos = at(open.attr(), "uniq", line(open), column(open));
    error("TDC267",
        "uniq=\"true\" on <sequence name=\"" + (name == null ? "?" : name) + "\"> cannot be "
            + "combined with <distinct>: the uniq arrangement rearranges the finished columns and "
            + "does not know which pairings <distinct> ruled out, so the repair is undone",
        "Keep one of the two. <distinct> is about a single record (its fields differ); uniq= is "
            + "about the whole column (no record repeats). For both at once, give each field its "
            + "own <sequence>, wrap them in <uniq>\u2026</uniq>, and put the <distinct> at env "
            + "level.",
        pos[0], pos[1]);
  }

  /**
   * TDC343: a {@code <distinct>} in a sequence whose {@code <gen>}s have no names.
   *
   * <p>The repair finds the values of a row by the names of their fields. Without names there was
   * nothing to compare, and {@code <distinct><gen/><gen/></distinct>} printed {@code 11} and
   * {@code 22} in silence. Around {@code <gen if="…">} branches there is nothing to compare
   * either: one branch writes a row.
   */
  private void distinctNames(TDCParser.OpenCloseElementContext open, boolean branches) {
    for (TDCParser.ElementContext child : open.content().element()) {
      TDCParser.OpenCloseElementContext group = child.openCloseElement();
      if (group == null || !"distinct".equals(group.name.getText())) {
        continue;
      }
      GenNode unnamed = null;
      for (TDCParser.ElementContext inner : group.content().element()) {
        GenNode gen = genNodeOf(inner);
        if (gen != null && attributes(gen.attrs()).getOrDefault("name", "").isEmpty()) {
          unnamed = gen;
          break;
        }
      }
      if (unnamed == null) {
        continue;
      }
      if (branches) {
        error("TDC343",
            "<distinct> around <gen if=\"…\"> branches has nothing to compare: one branch writes "
                + "the value of a row",
            "Take the <distinct> away. To keep two values of a row apart, give each its own "
                + "<sequence> and wrap the two in a <distinct> in <env>.",
            line(group), column(group));
      } else {
        error("TDC343",
            "a <gen> without a name= inside <distinct> is compared with nothing: <distinct> finds "
                + "the values of a row by the names of their fields",
            "Name every <gen> in the <distinct> and print the fields where they belong: "
                + "${{Seq.first}} ${{Seq.second}}.",
            unnamed.line(), unnamed.column());
      }
    }
  }

  private void uniqOnComposed(
      TDCParser.OpenCloseElementContext open, String name, List<Map<String, String>> gens) {
    String uniq = attributes(open.attr()).get("uniq");
    if (uniq == null || !"true".equals(Whitespace.trim(uniq).toLowerCase(java.util.Locale.ROOT))) {
      return;
    }
    long drawn = gens.stream().filter(g -> !g.containsKey("name")).count();
    if (drawn < 2) {
      return;
    }
    int[] pos = at(open.attr(), "uniq", line(open), column(open));
    error("TDC220",
        "uniq=\"true\" cannot be honoured on <sequence name=\"" + (name == null ? "?" : name)
            + "\">: its value joins " + drawn + " drawn parts, and a unique set of parts is not a "
            + "unique join when the parts have no fixed width",
        "Give each part its own <sequence> and wrap them in <uniq>\u2026</uniq>, with a fixed "
            + "width per part (length= plus first_zero=\"true\" on a number). Then the join can "
            + "be split back one way only, so a unique combination is a unique result.",
        pos[0], pos[1]);
  }

  /** The way out for a {@code uniq="true"} value that has no list to draw from. */
  private static final String COUNTER_HINT =
      "A counter never repeats, so build the value around one instead of asking for uniq=: "
          + "<sequence name=\"Email\"><data>user</data><gen type=\"increment\"/><data>"
          + "@example.test</data></sequence>. Or draw from something that lists its values \u2014"
          + " a text list, a value-list pack, a file column, a plain integer range, a regex.";

  /**
   * {@code uniq="true"} where the value IS drawn, from something with no list to draw from.
   *
   * <p>{@code check} called these valid and the run refused them, so a tool that validates and
   * then runs learnt only at the second step. The commonest is the first thing anybody asks of
   * test data: a unique email over {@code common.internet.email}, a pack that composes each
   * address. The reason is asked of the same function the run asks. Judged only where the run
   * takes that path — exactly one drawn (unnamed) part; a compound's fields are rearranged
   * instead.
   */
  private void uniqDraw(
      TDCParser.OpenCloseElementContext open, String name, List<Map<String, String>> gens) {
    String uniq = attributes(open.attr()).get("uniq");
    if (uniq == null || !"true".equals(Whitespace.trim(uniq).toLowerCase(java.util.Locale.ROOT))) {
      return;
    }
    // On an http column alone uniq is a CHECK of the answers (engine.HttpUniq). Beside a literal it
    // would be a draw again, and in a compound it rearranges the fields between rows \u2014 and a
    // service's answer can be neither drawn nor moved.
    if (gens.stream().anyMatch(g -> "http".equals(g.get("type")))) {
      // Only a <data> that adds something: a constant field, or text. An empty <data/> adds
      // nothing, as everywhere else.
      boolean literal =
          open.content().element().stream()
              .anyMatch(
                  e ->
                      e.dataElement() != null
                          && (ConfigBuilder.constantFieldName(e.dataElement()) != null
                              || !dataText(e.dataElement()).isEmpty()));
      if (gens.size() != 1 || literal) {
        uniqUnsupported(
            open,
            name,
            "it holds a service's answer (type=\"http\"), which can be neither drawn again nor"
                + " moved to another row",
            "Write uniq=\"true\" on an http sequence of its own \u2014 the run then checks every"
                + " answer and stops at the first repeat \u2014 and build the composed value from"
                + " it.");
      }
      return;
    }
    List<Map<String, String>> drawn = gens.stream().filter(g -> !g.containsKey("name")).toList();
    if (drawn.size() != 1) {
      return;
    }
    Map<String, String> gen = drawn.get(0);
    // Inside a pool a reference takes a member for each MEMBER of this pool, and uniq= makes those
    // different from one another: an order whose lines never repeat a product. The draw is without
    // replacement over the referenced pool's members, so there is something to draw. A filter
    // would narrow that per member, and is not combined with it.
    if ("pool".equals(gen.get("type")) && poolMemberNodes.contains(open)) {
      if (Whitespace.trim(gen.getOrDefault("filter", "")).isEmpty()) {
        return;
      }
      uniqUnsupported(
          open,
          name,
          "it draws without replacement from the whole pool, and filter= would narrow each draw"
              + " to different members");
      return;
    }
    if (isCounterType(gen.get("type")) && stepsByZero(gen)) {
      uniqUnsupported(
          open,
          name,
          "a counter with step=\"0\" gives every row the same number",
          "Give the counter a step other than zero, or drop uniq=.");
      return;
    }
    io.github.nickliapin.tdc.model.Config.Gen spec =
        new io.github.nickliapin.tdc.model.Config.Gen(gen.getOrDefault("type", ""), gen);
    String reason = io.github.nickliapin.tdc.engine.UniqSimple.unsupported(spec);
    if (reason == null && namesItsPackPerRow(gen)) {
      uniqUnsupported(open, name, DYNAMIC_ADDRESS, DYNAMIC_ADDRESS_HINT);
      return;
    }
    if (reason == null && "template".equals(spec.type())) {
      String path = Whitespace.trim(gen.getOrDefault("value", ""));
      String local = Whitespace.trim(gen.getOrDefault("local", ""));
      String genLocale = local.isEmpty() ? locale : local;
      boolean generator =
          io.github.nickliapin.tdc.engine.UniqSimple.isGeneratorTemplate(path)
              || (packs != null
                  && packs.exists(path, genLocale)
                  && packs.find(packs.resolve(path, genLocale)).isGenerator());
      if (generator) {
        reason =
            "template \"" + path + "\" is a generator \u2014 it composes each value when asked "
                + "instead of listing them, so there are no values to draw without replacement";
      }
    }
    if (reason != null) {
      uniqUnsupported(open, name, reason, COUNTER_HINT);
    }
  }

  private static final String DYNAMIC_ADDRESS =
      "the pack it draws from is named by another column, so the rows draw from different lists "
          + "and there is no one list to draw without replacement";

  private static final String DYNAMIC_ADDRESS_HINT =
      "Wrap the sequences whose combination must not repeat in <uniq>…</uniq>: the group keeps "
          + "each value on a row that names its pack.";

  private static boolean namesItsPackPerRow(Map<String, String> gen) {
    return "template".equals(gen.get("type")) && gen.getOrDefault("value", "").contains("${{");
  }

  private static boolean isCounterType(String type) {
    return "increment".equals(type) || "decrement".equals(type);
  }

  /** A blank step= reads as zero here, as it does in the reference. */
  private static boolean stepsByZero(Map<String, String> gen) {
    String step = gen.get("step");
    return step != null && (Whitespace.trim(step).isEmpty() || asNumber(step) == 0);
  }

  /**
   * Is the sequence's own value a counter? It never repeats, so {@code uniq} on it holds no column:
   * no row has to remember what another one printed.
   */
  private static boolean drawsCounter(TDCParser.OpenCloseElementContext sequence) {
    List<String> drawn = new ArrayList<>();
    for (TDCParser.ElementContext child : sequence.content().element()) {
      TDCParser.SelfClosingElementContext self = child.selfClosingElement();
      TDCParser.OpenCloseElementContext open = child.openCloseElement();
      if (self == null && open == null) {
        continue;
      }
      Map<String, String> attrs = attributes(self != null ? self.attr() : open.attr());
      if (!attrs.containsKey("name")) {
        drawn.add(attrs.get("type"));
      }
    }
    return drawn.size() == 1 && isCounterType(drawn.get(0));
  }

  private void uniqUnsupported(
      TDCParser.OpenCloseElementContext open, String name, String why) {
    uniqUnsupported(
        open,
        name,
        why,
        "Put uniq= on the sequences this one reads, or wrap them in <uniq>…</uniq> so their "
            + "combination is unique across records. When the parts have fixed widths, a unique "
            + "combination means a unique result.");
  }

  private void uniqUnsupported(
      TDCParser.OpenCloseElementContext open, String name, String why, String hint) {
    Map<String, String> attrs = attributes(open.attr());
    String uniq = attrs.get("uniq");
    if (uniq == null || !"true".equals(Whitespace.trim(uniq).toLowerCase(java.util.Locale.ROOT))) {
      return;
    }
    int[] pos = at(open.attr(), "uniq", line(open), column(open));
    error("TDC218",
        "uniq=\"true\" is not allowed on <sequence name=\"" + (name == null ? "?" : name)
            + "\">: " + why,
        hint,
        pos[0], pos[1]);
  }

  /**
   * Attributes on a template {@code <gen>} that the target pack CAN act on.
   *
   * <p>A pack whose body declares {@code <sequence name="domain">} accepts {@code domain="…"}
   * from the caller, and the engine replaces that sequence with the constant. So the attribute is
   * neither a typo nor ignored — refusing it, as this used to, made a config that runs in the
   * reference fail here.
   *
   * <p>Returns false — leaving the ordinary check to run — when nothing is known about the pack:
   * an unresolvable address, or no registry at all. Guessing there would produce exactly the
   * false errors this must not create.
   */
  private boolean checkPackParams(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String path) {
    if (packs == null || path.isEmpty()) {
      return false;
    }
    // In the locale the pack is picked in: the <gen>'s own `local=`, or the run's.
    String own = Whitespace.trim(attrs.getOrDefault("local", ""));
    String packLocale = own.isEmpty() ? locale : own;
    java.util.Set<String> declared = packs.parameterNames(path, packLocale);
    if (declared == null) {
      return false;
    }
    judgeParams(gen, attrs, path, declared, packs.parameterWidths(path, packLocale));
    return true;
  }

  /** The same for an address with a column in it, asked of every pack it can name. */
  private void checkDynamicParams(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String path) {
    // Asking a pack for its parameters opens its file, so only for an attribute that has to be one.
    if (packs == null || PackBody.ENGINE_ATTRIBUTES.containsAll(attrs.keySet())) {
      return;
    }
    String own = Whitespace.trim(attrs.getOrDefault("local", ""));
    DynamicParams.Taken taken =
        DynamicParams.taken(packs, path, own.isEmpty() ? locale : own, BUILTIN_TEMPLATE_PARAMS);
    if (taken != null) {
      judgeParams(gen, attrs, path, taken.declared(), taken.widths());
    }
  }

  private void judgeParams(
      TDCParser.SelfClosingElementContext gen,
      Map<String, String> attrs,
      String path,
      Set<String> declared,
      Map<String, Integer> widths) {
    for (Map.Entry<String, String> attr : attrs.entrySet()) {
      // What the ENGINE reads off any template <gen>, or refuses on all of them under a rule of its
      // own, is no parameter of the pack's. Everything else has to be one the pack declares.
      if (PackBody.ENGINE_ATTRIBUTES.contains(attr.getKey())) {
        continue;
      }
      if (declared.contains(attr.getKey())) {
        // A parameter the pack DOES accept, pinned to a value of the wrong width.
        //
        // The packs that carry a check digit compute it over a fixed layout, so a wrong-width
        // value does not shift the layout — it breaks it. Measured on usa.finance.aba_routing,
        // whose own prefix is 2 characters: prefix="12345" aborted the run with "<at>: index 8
        // is out of range", naming no file, line or code, and tail="678" said nothing at all
        // and wrote a six-digit number that is not a routing number. check passed on both.
        // Only reported where the width is a FACT read off the pack's own body.
        Integer want = widths.get(attr.getKey());
        if (want != null && attr.getValue().length() != want) {
          int[] pos = at(gen, attr.getKey());
          error("TDC276",
              "\"" + attr.getKey() + "\" is pinned to " + attr.getValue().length()
                  + " characters, and \"" + path + "\" builds its value around a "
                  + attr.getKey() + "= of exactly " + want,
              "A pinned parameter replaces the pack's own value, and this pack has a fixed "
                  + "layout — a check digit is computed over the whole of it. Use a "
                  + attr.getKey() + "= of " + want + " characters, or drop it and let the pack "
                  + "draw its own.",
              pos[0], pos[1]);
        }
        continue;
      }
      String hint =
          declared.isEmpty()
              ? "This generator takes no parameters — it produces a fixed shape. Value passed: \""
                  + attr.getValue()
                  + "\"."
              // DECLARATION order: the names go into a refusal that lists them, and a pack declaring `user` then `domain` was reported as "domain, user".
              : "Parameters of this generator: " + candidates(declared, 6) + ".";
      errorNear(
          "TDC072",
          "\"" + attr.getKey() + "\" is not a parameter of \"" + path + "\" — it would be ignored",
          hint,
          at(gen, attr.getKey())[0],
          at(gen, attr.getKey())[1],
          Diagnostic.closestMatch(attr.getKey(), declared));
    }
  }

  private void ignored(TDCParser.SelfClosingElementContext gen, String name, String why) {
    ignored(gen, name, why, GEN_ATTRS);
  }

  private void ignored(
      TDCParser.SelfClosingElementContext gen,
      String name,
      String why,
      java.util.Collection<String> candidates) {
    // No near name when the attribute has a sentence of its OWN: `count=` is not a misspelling
    // of anything, and offering `case` beside an explanation of where count= belongs is two
    // answers to one question. The sentence of its own also replaces the generic one.
    String misplaced = MISPLACED.get("gen:" + name);
    // In the reference's order, because two candidates can tie on edit distance and the FIRST
    // one wins: `seed` is two edits from both `sd` and `read`.
    String near = misplaced != null ? "" : Diagnostic.closestMatch(name, candidates);
    errorNear("TDC015", "<gen> has no \"" + name + "\" attribute",
        misplaced != null ? misplaced : why,
        at(gen, name)[0], at(gen, name)[1], near.equals(name) ? "" : near);
  }

  private void checkRequiredValue(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String type) {
    String value = attrs.get("value");
    boolean missing = value == null || Whitespace.trim(value).isEmpty();
    switch (type == null ? "" : type) {
      case "text" -> {
        sequentialDropsPercent(gen, attrs);
        if (missing) {
          error("TDC050", "<gen type=\"text\"> requires a \"value\" attribute",
              "Provide comma-separated values, e.g. value=\"Male,Female\".",
              line(gen), column(gen));
        } else if (attrs.get("percent") != null) {
          // Split exactly as the generator does: on the comma, trimmed, empty options kept.
          int before = diagnostics.size();
          checkPercentMask(attrs.get("percent"), splitCount(value),
              new String[] {"TDC051", "TDC052", "TDC053"},
              at(gen, "percent")[0], at(gen, "percent")[1]);
          if (diagnostics.size() == before) {
            warnInferredZeros(attrs.get("percent"), value,
                at(gen, "percent")[0], at(gen, "percent")[1]);
          }
        }
      }
      case "file" -> {
        sequentialDropsPercent(gen, attrs);
        if (attrs.get("src") == null || Whitespace.trim(attrs.get("src")).isEmpty()) {
          error("TDC060", "<gen type=\"file\"> requires a \"src\" attribute",
              "Provide the path to a UTF-8 text file with one value per line.",
              line(gen), column(gen));
        }
        String row = attrs.get("row");
        if (row != null && !Whitespace.trim(row).isEmpty()
            && (attrs.get("column") == null || Whitespace.trim(attrs.get("column")).isEmpty())) {
          error("TDC064", "row-linked file generators require a CSV \"column\" attribute",
              "Use column=\"name\" or column=\"2\" together with row=\"sharedKey\".",
              at(gen, "row")[0], at(gen, "row")[1]);
        }
      }
      case "template" -> {
        // `local=` on the <gen> picks the pack, so it decides which locale this check asks
        // about. Reading only the env locale validated a DIFFERENT config than the one that
        // would run: `local="zh"` on a path zh does not ship passed `check`, and the run then
        // died with a raw "unknown template path" from inside the pack reader.
        String genLocal = attrs.get("local");
        String tLocale = genLocal == null || Whitespace.trim(genLocal).isEmpty() ? locale : Whitespace.trim(genLocal);
        if (missing) {
          error("TDC070", "<gen type=\"template\"> requires a \"value\" attribute",
              "Use a known template path, e.g. " + candidates(TemplatePaths.CANONICAL, 3) + ".",
              line(gen), column(gen));
        } else if (value.contains("${{")) {
          // An address that names a field is not known until the row is, so there is nothing
          // to look up here but the columns it is made of and what its packs take.
          checkAddressNames(gen, value);
          checkDynamicParams(gen, attrs, value);
          return;
        } else if (!TemplatePaths.BUILTIN.contains(Whitespace.trim(value))
            && packs != null
            && packs.exists(Whitespace.trim(value), tLocale)) {
          // The address resolves; whether the file behind it is usable, and every pack that file
          // draws from, is a separate question, and one worth answering now. A pack a user wrote
          // themselves is exactly the kind that is malformed, and finding out on the first row
          // wastes the run.
          String fault = packs.fault(Whitespace.trim(value), tLocale, locale);
          if (fault != null) {
            error("TDC170", fault, "", at(gen, "value")[0], at(gen, "value")[1]);
          }
        } else if (!TemplatePaths.BUILTIN.contains(Whitespace.trim(value))
            && packs != null
            && !packs.exists(Whitespace.trim(value), tLocale)) {
          String path = Whitespace.trim(value);
          java.util.Set<String> addresses = packs.addressList();
          if (!templatePathKnown(path, addresses)) {
            // Suggested against what is actually loaded, namespace first: a country pack names
            // its own subdivisions, and across every pack the nearest string to
            // usa.geo.province is cuba.geo.province — real, and in the wrong country.
            List<String> known = candidateTemplatePaths(addresses);
            String namespace = path.lastIndexOf('.') > 0
                ? path.substring(0, path.lastIndexOf('.') + 1)
                : null;
            java.util.TreeSet<String> siblings = new java.util.TreeSet<>();
            if (namespace != null) {
              for (String candidate : known) {
                if (!candidate.equals(path) && candidate.startsWith(namespace)) {
                  siblings.add(candidate);
                }
              }
            }
            errorNear("TDC071", "unknown template path \"" + value + "\"",
                siblings.isEmpty()
                    ? "Known paths: " + candidates(TemplatePaths.CANONICAL, 6) + "."
                    : "Beside it: " + candidates(siblings, 6) + ".",
                at(gen, "value")[0], at(gen, "value")[1],
                Diagnostic.closestMatch(path, siblings.isEmpty() ? known : siblings));
          } else {
            // The path is real and only missing DATA for this locale. Said as its own code
            // because "unknown template path" reads as a typo and sends the reader hunting for
            // one that is not there. A variant inherits from its base language at render time.
            List<String> havers = localesHaving(packs, path);
            if (!addresses.contains(path)
                && !havers.isEmpty()
                && io.github.nickliapin.tdc.packs.DataPacks.localeSteps(tLocale).stream()
                    .noneMatch(havers::contains)) {
              error("TDC217",
                  "template path \"" + value + "\" has no data for locale \"" + tLocale + "\"",
                  "It exists in: " + candidates(havers, 6)
                      + ". Set local=\"…\" on this <gen> or on <env>, or choose a path your"
                      + " locale ships.",
                  at(gen, "value")[0], at(gen, "value")[1]);
            }
          }
        }
      }
      case "regex" -> {
        if (missing) {
          error("TDC095", "<gen type=\"regex\"> requires a \"value\" attribute",
              "Provide a finite regex pattern, e.g. value=\"[A-Z]{2}[0-9]{6}\".",
              line(gen), column(gen));
        }
      }
      case "advanced_regex" -> {
        if (missing) {
          error("TDC128", "<gen type=\"advanced_regex\"> requires a \"value\" attribute",
              "Provide a finite advanced regex pattern, e.g. value=\"(?%{70:RU;30:US})-[0-9]{6}\".",
              line(gen), column(gen));
        }
      }
      default -> {
        // Nothing else has a single required attribute.
      }
    }
  }

  /**
   * The number generator's own parsers decide what is valid.
   *
   * <p>A validator with its own idea of a valid range drifts from the generator that reads it,
   * and then a config passes the check and fails at run time — the worst of both.
   */
  private void checkNumber(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String type) {
    if (!"number".equals(type)) {
      return;
    }
    String distribution = attrs.get("distribution");
    if (distribution != null && !Whitespace.trim(distribution).isEmpty()) {
      for (String key : Checks.DISTRIBUTION_CONFLICTS) {
        if (attrs.get(key) != null) {
          error("TDC088",
              "<gen type=\"number\" distribution=\"...\"> cannot be combined with \"" + key + "\"",
              "A distribution replaces the range/percent. Remove \"" + key
                  + "\", or drop \"distribution\" to use a range.",
              at(gen, key)[0], at(gen, key)[1]);
        }
      }
      // rate= beside a normal shapes nothing: it is the exponential's.
      for (String key : attrs.keySet()) {
        if (DISTRIBUTION_PARAMS.contains(key)
            && !io.github.nickliapin.tdc.stats.Distribution.readsParam(distribution, key)) {
          int[] where = at(gen, key);
          error("TDC089",
              "\"" + key + "\" is not a parameter of distribution=\"" + distribution + "\"",
              io.github.nickliapin.tdc.stats.Distribution.hint(distribution), where[0], where[1]);
        }
      }
      // A parameter written as an EXPRESSION is resolved per row against the other columns, so
      // its VALUE is not knowable here. Stand a plausible number in its place and check
      // everything else — the distribution's name, the parameters it requires, the attributes it
      // refuses — so writing `lambda="Traffic * 0.5"` does not buy silence about the rest of the
      // generator.
      //
      // `1` is the stand-in because every parameter of every distribution accepts it: the
      // positive ones are happy, the unbounded ones do not care. A parameter that resolves to
      // something the distribution rejects — a negative `sd` — is caught by the run, where the
      // value finally exists, with this same message.
      List<String> dynamicParams = io.github.nickliapin.tdc.stats.DistParams.expressionParams(attrs);
      for (String param : dynamicParams) {
        checkParamNames(gen, param, attrs.getOrDefault(param, ""), "sequence");
      }
      Map<String, String> forCheck = new java.util.LinkedHashMap<>(attrs);
      for (String param : dynamicParams) {
        forCheck.put(param, "1");
      }

      // The distribution's own parameters: a shape nobody can draw from is an error before the
      // run, not a surprise on the first row.
      try {
        io.github.nickliapin.tdc.stats.Distribution.parse(forCheck);
      } catch (RuntimeException e) {
        error("TDC089", e.getMessage(),
            io.github.nickliapin.tdc.stats.Distribution.hint(attrs.get("distribution")),
            at(gen, "distribution")[0], at(gen, "distribution")[1]);
      }
      return;
    }

    if (attrs.containsKey("value")) {
      checkDecimalsAttr(gen, attrs);
    }

    // In the reference's order, and stopping where it stops: a range nobody can read, or a length
    // nobody can read, leaves nothing for the checks after it to be about.
    // A blank value= is a written attribute, not an absent one. Skipping it here let the
    // generator fall back to its default range and invent numbers for a config that had named
    // none: value="" produced 4 2 8 while the reference refused the same file.
    String value = attrs.get("value");
    if (value != null && Checks.numberRangeProblem(value) != null) {
      error("TDC081", "invalid number range \"" + value + "\"",
          "Expected \"bit\", a single number like \"50\", a list like \"10,20,35\", a range \"MIN..MAX\", or a mix of those: \"0,10..20,99\".",
          at(gen, "value")[0], at(gen, "value")[1]);
      return;
    }

    boolean hasInclude = attrs.get("include") != null && !Whitespace.trim(attrs.get("include")).isEmpty();
    boolean hasExclude = attrs.get("exclude") != null && !Whitespace.trim(attrs.get("exclude")).isEmpty();
    if (hasInclude || hasExclude) {
      // include/exclude turn the draw into a pick from an explicit set of WHOLE numbers, so a
      // fractional value can never be in it: decimals described a draw that is no longer
      // happening. The engine dropped it and emitted integers, and a config asking for 7.71 got
      // 8 without a word.
      String decimals = Whitespace.trim(attrs.getOrDefault("decimals", ""));
      if (attrs.containsKey("decimals") && !decimals.isEmpty() && !"0".equals(decimals)) {
        String which = hasInclude && hasExclude ? "include/exclude" : hasInclude ? "include"
            : "exclude";
        error("TDC255",
            "decimals=\"" + decimals + "\" cannot be combined with " + which,
            "include= and exclude= build a set of whole numbers and pick one uniformly, so there "
                + "are no fractional values to round. Drop decimals=, or bound the range with "
                + "value= instead of a set.",
            at(gen, "decimals")[0], at(gen, "decimals")[1]);
      }
      if (value == null || Whitespace.trim(value).isEmpty()) {
        error("TDC087", "<gen type=\"number\"> include/exclude require a numeric range in \"value\"",
            "Add a range first, e.g. value=\"0..9\" exclude=\"3\".", line(gen), column(gen));
      } else {
        boolean modifiersOk = true;
        for (String label : List.of("include", "exclude")) {
          String list = attrs.get(label);
          if (list == null || Whitespace.trim(list).isEmpty()) {
            continue;
          }
          try {
            io.github.nickliapin.tdc.generators.NumberGen.checkIntervalList(list, label);
          } catch (RuntimeException e) {
            modifiersOk = false;
            error("TDC087", e.getMessage(),
                "Use integers or ranges, e.g. exclude=\"3\" or exclude=\"3,7,40..60\".",
                at(gen, label)[0], at(gen, label)[1]);
          }
        }
        if (modifiersOk) {
          try {
            io.github.nickliapin.tdc.generators.NumberGen.checkAllowed(
                Whitespace.trim(value), attrs.get("include"), attrs.get("exclude"));
          } catch (RuntimeException e) {
            error("TDC087", e.getMessage(),
                "Make sure include/exclude do not remove every value from the range.",
                line(gen), column(gen));
          }
        }
      }
    }

    String firstZero = attrs.get("first_zero");
    if (firstZero != null && !Checks.isBooleanText(firstZero)) {
      error("TDC082", "invalid first_zero \"" + firstZero + "\" — expected \"true\" or \"false\"",
          "",
          at(gen, "first_zero")[0], at(gen, "first_zero")[1]);
    }

    String length = attrs.get("length");
    if (length != null && !Checks.isValidLength(length)) {
      error("TDC083",
          "invalid length \"" + length + "\" — expected a positive integer, range, or comma-separated length groups",
          "Examples: length=\"10\", length=\"2-10\", length=\"2,10-12\".",
          at(gen, "length")[0], at(gen, "length")[1]);
      return;
    }
    checkDecimalsReachSomething(gen, attrs);
    checkFirstZeroIsReachable(gen, attrs);

    // A percent splits the length groups, so without length= there is nothing for it to split.
    String percent = attrs.get("percent");
    if (percent != null) {
      int groups = length == null ? 0 : splitCount(length);
      int[] where = at(gen, "percent");
      int before = diagnostics.size();
      checkPercentMask(percent, groups, new String[] {"TDC084", "TDC085", "TDC086"},
          where[0], where[1]);
      if (groups == 0 && diagnostics.size() > before) {
        Diagnostic said = diagnostics.remove(diagnostics.size() - 1);
        diagnostics.add(Diagnostic.error(said.code(), said.message(),
            "Number percent currently applies to length groups, so provide length=\"A,B-C\" first.",
            said.line(), said.column()));
      }
    }
  }

  /**
   * {@code decimals=} only describes a draw that HAS a fractional part.
   *
   * <p>Two shapes reached the generator and were dropped there: {@code <gen type="number"
   * length="4" decimals="2"/>} emitted 4566, and {@code <gen type="number" value="1..9"
   * length="3" decimals="2"/>} emitted 3.78. The first has no range, so the generator produces
   * a digit STRING — an identifier — and there is nothing to round. The second has one, so
   * decimals wins and length is discarded instead: a fractional value has no integer width to
   * pad to.
   */
  private void checkDecimalsReachSomething(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    String decimals = Whitespace.trim(attrs.getOrDefault("decimals", ""));
    if (decimals.isEmpty() || "0".equals(decimals)) {
      return;
    }
    String range = Whitespace.trim(attrs.getOrDefault("value", ""));
    if (range.isEmpty()) {
      error("TDC277",
          "decimals=\"" + decimals
              + "\" has nothing to round — without value= this generator produces a digit string",
          "Give it a range to draw from: value=\"0..100\" decimals=\"2\". A number with only "
              + "length= is an identifier of that many digits, and an identifier has no decimal "
              + "places.",
          at(gen, "decimals")[0], at(gen, "decimals")[1]);
      return;
    }
    // A bit is one of two whole numbers. `decimals=` turned it into the range 0..1 without a word,
    // so a flag column came out holding 0.78 and 0.59.
    if ("bit".equals(range)) {
      error("TDC277",
          "decimals=\"" + decimals + "\" has nothing to round — value=\"bit\" is a 0 or a 1",
          "Drop decimals= to keep the flag. For a fraction between the two, name the range: "
              + "value=\"0..1\" decimals=\"2\".",
          at(gen, "decimals")[0], at(gen, "decimals")[1]);
      return;
    }
    String length = Whitespace.trim(attrs.getOrDefault("length", ""));
    if (!length.isEmpty()) {
      error("TDC278",
          "length=\"" + length + "\" is not read beside decimals=\"" + decimals
              + "\" — a fractional value has no integer width to pad",
          "Keep one of them: decimals= for a fractional value over the range, or length= for a "
              + "whole number padded to a fixed width.",
          at(gen, "length")[0], at(gen, "length")[1]);
    }
  }

  /**
   * {@code first_zero="false"} the range can never satisfy.
   *
   * <p>A drawn value is padded to {@code length} with zeros, so it avoids a leading one only by
   * being wide enough on its own. When the range's largest value has fewer digits than the
   * width, EVERY draw needs padding — and the generator answered by redrawing a hundred times
   * and emitting the forbidden shape anyway.
   */
  private void checkFirstZeroIsReachable(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    if (!"false".equals(Whitespace.trim(attrs.getOrDefault("first_zero", "")))) {
      return;
    }
    String range = Whitespace.trim(attrs.getOrDefault("value", ""));
    String length = Whitespace.trim(attrs.getOrDefault("length", ""));
    if (range.isEmpty() || length.isEmpty()) {
      return;
    }
    java.util.List<Integer> widths = new java.util.ArrayList<>();
    // Every value lies between the bounds, so none is printed wider than one of them. The sign
    // counts, as it does in `length`: -50 fills three characters.
    String widest = "";
    try {
      for (io.github.nickliapin.tdc.generators.NumberGen.LengthChoice choice : io.github.nickliapin.tdc.generators.NumberGen.parseLengthChoices(length)) {
        for (int w = choice.min(); w <= choice.max(); w++) {
          widths.add(w);
        }
      }
      for (io.github.nickliapin.tdc.generators.NumberGen.Range r : io.github.nickliapin.tdc.generators.NumberGen.parseRanges(range)) {
        for (long bound : new long[] {r.max(), r.min()}) {
          String text = Long.toString(bound);
          if (text.length() > widest.length()) {
            widest = text;
          }
        }
      }
    } catch (RuntimeException e) {
      return; // a malformed range or length is already reported above
    }
    // A value renders without a leading zero at width W only if it fills W on its own.
    int width = 0;
    for (int w : widths) {
      if (w > 1 && widest.length() < w && (width == 0 || w < width)) {
        width = w;
      }
    }
    if (width == 0) {
      return;
    }
    // Written out digit by digit, and only while such a range exists: nineteen nines are past the
    // 64-bit bounds a range may have.
    String wider =
        width > 18
            ? "Drop"
            : "Widen the range — value=\"1" + "0".repeat(width - 1) + ".." + "9".repeat(width)
                + "\" — or drop";
    error("TDC279",
        "first_zero=\"false\" cannot be honoured — no value in \"" + range + "\" reaches "
            + width + " digits, so every draw has to be padded",
        "The widest value the range offers is " + widest + ". " + wider
            + " length=, or allow the zero.",
        at(gen, "first_zero")[0], at(gen, "first_zero")[1]);
  }

  private void checkRegexes(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String type) {
    String value = attrs.get("value");
    if (value == null || Whitespace.trim(value).isEmpty()) {
      return;
    }
    int limit = documentRegexMaxLength;
    String own = attrs.get("regex_max_length");
    if (own != null && ("regex".equals(type) || "advanced_regex".equals(type))) {
      try {
        limit = RegexGen.parseMaxLength(own);
      } catch (IllegalArgumentException e) {
        int[] where = at(gen, "regex_max_length");
        error("TDC096", e.getMessage(), "Use a positive integer, e.g. regex_max_length=\"64\".",
            where[0], where[1]);
        return;
      }
    }

    if ("regex".equals(type)) {
      String problem = Checks.regexProblem(value, limit);
      if (problem != null) {
        error("TDC097", "invalid regex generator pattern: " + problem,
            "Use finite regex: bounded quantifiers such as {n} or {n,m}; unbounded *, +, and {n,} are rejected.",
            at(gen, "value")[0], at(gen, "value")[1]);
      }
    } else if ("advanced_regex".equals(type)) {
      String problem = Checks.advancedRegexProblem(value, limit);
      if (problem != null) {
        error("TDC130", "invalid advanced_regex generator pattern: " + problem,
            "Use finite advanced regex. Weighted choice syntax is (?%{70:A;30:B}); branch percentages must sum to 100.", at(gen, "value")[0], at(gen, "value")[1]);
      }
    }
  }

  private void checkSymbol(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String type) {
    if (!"symbol".equals(type)) {
      return;
    }
    String value = attrs.get("value");
    String alphabet = attrs.get("alphabet");
    boolean hasValue = value != null && !value.isEmpty();
    boolean hasAlphabet = alphabet != null && !alphabet.isEmpty();

    int before = diagnostics.size();
    if (hasValue && hasAlphabet) {
      // The SHORT sentence here: the reader has both spellings in front of them and needs to drop one, not a list of the sixteen named sets.
      error("TDC098", "<gen type=\"symbol\"> accepts either \"value\" or \"alphabet\", not both",
          "Use `value=\"[a-z]\"` for an inline set, or `alphabet=\"cyrillic.ru.letters\"` for a"
              + " named one.",
          at(gen, "value")[0], at(gen, "value")[1]);
    } else if (!hasValue && !hasAlphabet) {
      // Neither an inline set nor a named one: there is nothing to draw a character from, and the
      // generator would produce empty strings for the whole run.
      error("TDC098", "<gen type=\"symbol\"> requires a \"value\" (inline set) or \"alphabet\" (named)",
          "Inline: value=\"[a-z]\" or value=\"कखगघ\". Named, e.g."
              + " alphabet=\"cyrillic.ru.letters\". Known: "
              + candidates(Checks.alphabetNames(), 8) + ".",
          line(gen), column(gen));
    } else if (hasAlphabet && !Checks.isKnownAlphabet(alphabet)) {
      errorNear("TDC099", "unknown alphabet \"" + alphabet + "\"",
          "Known alphabets: " + candidates(Checks.alphabetNames(), 6) + ".",
          at(gen, "alphabet")[0], at(gen, "alphabet")[1],
          Diagnostic.closestMatch(alphabet, Checks.alphabetNames()));
    } else if (hasValue) {
      checkCharacters(gen, "value", value, "", "abcd");
    }
    checkCharacters(gen, "include", attrs.get("include"), "symbol include: ", "xyz");
    checkCharacters(gen, "exclude", attrs.get("exclude"), "symbol exclude: ", "xyz");
    // What is left to draw from, asked only of a generator nothing above has complained of.
    if (diagnostics.size() == before) {
      try {
        SymbolGen.resolveChars(attrs);
      } catch (IllegalArgumentException e) {
        error("TDC099", e.getMessage(), "Make sure include/exclude do not remove every character.",
            line(gen), column(gen));
      }
    }
    try {
      SymbolGen.parseLength(attrs.get("length"));
    } catch (IllegalArgumentException e) {
      int[] where = at(gen, "length");
      error("TDC099", e.getMessage(), "Use a positive integer length, e.g. length=\"8\".",
          where[0], where[1]);
    }
  }

  /** {@code value=}, {@code include=} and {@code exclude=} name characters in one spelling. */
  private void checkCharacters(
      TDCParser.SelfClosingElementContext gen, String name, String raw, String label,
      String example) {
    if (raw == null || raw.isEmpty()) {
      return;
    }
    int[] where = at(gen, name);
    try {
      if (CharSet.parse(raw).isEmpty() && "value".equals(name)) {
        error("TDC099", "symbol value \"" + raw + "\" produces an empty character set",
            "Provide at least one character, e.g. value=\"abc\" or value=\"[a-z]\".",
            where[0], where[1]);
      }
    } catch (IllegalArgumentException e) {
      error("TDC099", label + e.getMessage(),
          "Ranges look like \"[a-z]\"; literals are written directly, e.g. \"" + example + "\".",
          where[0], where[1]);
    }
  }

  private static String trimmed(String value) {
    return value == null ? "" : Whitespace.trim(value);
  }

  /** {@code step=} on a walked date axis: what it may say, and that anything reads it. */
  /**
   * Everything a date offset needs said, and nothing that contradicts it.
   *
   * <p>{@code of=} is what turns a date generator from a DRAW into an OFFSET, and the two are
   * configured by different attributes entirely. That makes the mistakes here silent ones by
   * nature: a {@code from=} written beside an {@code of=} looks like it bounds the result and does
   * nothing at all, because the result is wherever the source plus the offset lands.
   *
   * <p>The declaration-order complaint is TDC240, shared with {@code running} and {@code stat} —
   * the same rule with the same fix.
   */
  private void checkDateOffset(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    String of = trimmed(attrs.get("of"));
    String plus = trimmed(attrs.get("plus"));
    if (plus.isEmpty()) {
      error("TDC264", "<gen type=\"date\" of=\"" + of + "\"> does not say how far from it",
          "Add plus=\"…\" — " + DateStep.OFFSET_SYNTAX + ". A range is drawn per row, so "
              + "plus=\"3..10d\" is the length of the stay; a single value is the same distance on "
              + "every row.",
          line(gen), column(gen));
    } else {
      DateStep.OffsetResult parsed = DateStep.parseOffset(plus);
      DateStep.ColumnOffset byColumn = parsed.ok() ? null : DateStep.parseColumnOffset(plus);
      if (byColumn != null) {
        checkDistanceColumn(gen, byColumn.column(), plus);
      } else if (!parsed.ok()) {
        boolean order = parsed.why() == DateStep.OffsetReason.ORDER;
        error("TDC264",
            order
                ? "plus=\"" + plus + "\" counts down, not up — the low bound is above the high one"
                : "plus=\"" + plus + "\" is not an offset",
            order
                ? "Write the smaller number first. To measure BACKWARDS, make both negative: "
                    + "plus=\"-10..-3d\"."
                : "One of: " + DateStep.OFFSET_SYNTAX
                    + ". A bare number, or a bare column name, means days.",
            at(gen, "plus")[0], at(gen, "plus")[1]);
      }
    }

    // Attributes that place a date generator's OWN draw, and so say nothing once `of=` has placed
    // it relative to another column. Listed by name because ignoring them is exactly the failure
    // this exists to prevent.
    for (String name :
        List.of(
            "value", "from", "to", "range", "oldest", "youngest", "precision", "order", "step",
            "weekdays")) {
      if (attrs.get(name) == null) {
        continue;
      }
      error("TDC264",
          name + "= is not read when the date is measured from of=\"" + of + "\"",
          "An offset lands wherever " + of + " plus the offset lands — " + name + "= would have "
              + "to contradict that to mean anything. Drop it, or drop of= and bound the draw "
              + "itself.",
          at(gen, name)[0], at(gen, name)[1]);
    }

    // A repeat= source is a LIST in one cell, and an offset measures from a DATE. The run said so
    // in the worst possible words — it quoted the joined text and blamed the format, sending the
    // reader to look for a format= mistake that was never there. The cause is the repetition, so
    // name it.
    if (!of.isEmpty() && listsInReach.contains(of)) {
      error("TDC240",
          "of=\"" + of + "\" repeats, so each cell holds a LIST of dates rather than one date",
          "An offset measures from a single date. Drop repeat= on that column, or measure from "
              + "one that does not repeat.",
          at(gen, "of")[0], at(gen, "of")[1]);
    }

    // So is a field of a pool the row builds, with one member as with ten. The run read the first
    // member's TEXT when there was one, and a date printed without its time was measured from
    // midnight.
    if (isRowPoolField(of)) {
      error("TDC240",
          "of=\"" + of + "\" is a field of a pool the row builds, so each cell holds a LIST of "
              + "dates rather than one date",
          "Measure it inside the pool, where a member reads one date: <gen type=\"date\" of=\""
              + of.substring(of.indexOf('.') + 1) + "\" plus=\"…\"/>.",
          at(gen, "of")[0], at(gen, "of")[1]);
    }

    if (!of.isEmpty() && !declaredOrder.contains(of)) {
      errorNear("TDC240", "of=\"" + of + "\" is not a sequence declared above this one",
          declaredOrder.isEmpty()
              ? "A date is measured from a column that already exists, so the column it reads has "
                  + "to come first."
              : "Declared above: " + candidates(declaredOrder, 6) + ".",
          at(gen, "of")[0], at(gen, "of")[1], Diagnostic.closestMatch(of, declaredOrder));
    }

    // An offset prints through format= exactly as a drawn date does, and went unchecked:
    // format="YYY" printed 25Y on every row of a file `check` passed.
    checkDateFormat(gen, attrs);
  }

  /** Is {@code name} a field, declared above, of a pool built inside the rows? */
  private boolean isRowPoolField(String name) {
    int dot = name.indexOf('.');
    RowPoolInfo info = dot < 0 ? null : rowPools.get(name.substring(0, dot));
    return info != null
        && info.fields().contains(name.substring(dot + 1))
        && declaredOrder.contains(name);
  }

  /**
   * {@code plus="Dur m"} reads a column, and the same two rules hold for it as for {@code of=}: it
   * has to exist ABOVE this one, since the offset is built in declaration order, and it has to
   * hold one number per row rather than a {@code repeat=} list. Both are TDC240, as for {@code of=}.
   */
  private void checkDistanceColumn(
      TDCParser.SelfClosingElementContext gen, String column, String plus) {
    int[] where = at(gen, "plus");
    if (listsInReach.contains(column)) {
      error("TDC240",
          "plus=\"" + plus + "\" reads \"" + column + "\", which repeats — each cell holds a LIST "
              + "of numbers",
          "A distance is one number per row. Drop repeat= on that column, or read another one.",
          where[0], where[1]);
      return;
    }
    if (isRowPoolField(column)) {
      error("TDC240",
          "plus=\"" + plus + "\" reads \"" + column + "\", a field of a pool the row builds — "
              + "each cell holds a LIST of numbers",
          "A distance is one number per row. Read a column of the row, or measure inside the "
              + "pool, where a member reads one number.",
          where[0], where[1]);
      return;
    }
    if (declaredOrder.contains(column)) {
      return;
    }
    String hint = "plus= with a name reads how far from that column, row by row, so the column "
        + "has to come first. A number is read as itself: plus=\"20m\"."
        + (declaredOrder.isEmpty() ? "" : " Declared above: " + candidates(declaredOrder, 6)
            + ".");
    errorNear("TDC240",
        "plus=\"" + plus + "\" reads \"" + column + "\", which is not a sequence declared above "
            + "this one",
        hint, where[0], where[1], Diagnostic.closestMatch(column, declaredOrder));
  }

  /**
   * {@code plus=} on a date that is not measured from anything.
   *
   * <p>{@code plus=} belongs to the offset and nothing else reads it, so a lone {@code plus="3d"}
   * was dropped in silence and the column came out as ordinary drawn dates. "Shift this column by
   * three days" is the natural misreading of it — and this generator already refuses {@code step=}
   * and {@code weekdays=} on a drawn date for exactly that reason.
   */
  private void checkDatePlusWithoutOf(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    if (attrs.get("plus") == null) {
      return;
    }
    int[] where = at(gen, "plus");
    error(
        "TDC264",
        "<gen type=\"date\" plus=\"…\"> does not say what it is measured from",
        "Add of=\"Name\" to measure from another date column — plus= is how far from it, and on"
            + " its own there is nothing to be far from. To move every drawn date, move the"
            + " range.",
        where[0],
        where[1]);
  }

  private void checkDateStep(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    if (attrs.get("step") == null) {
      return;
    }
    String raw = trimmed(attrs.get("step"));
    int[] where = at(gen, "step");
    DateStep.Result parsed = DateStep.parseStep(raw);

    if (!parsed.ok()) {
      // The two failures read differently because they ARE different: one is a spelling nobody
      // meant, the other a step whose meaning would depend on which half was applied first.
      boolean mixed = parsed.reason() == DateStep.Reason.MIXED;
      error(
          "TDC247",
          mixed
              ? "step=\"" + raw + "\" mixes a calendar unit with a fixed one"
              : "step=\"" + raw + "\" is not a step this engine can walk",
          mixed
              ? "A month is 28 to 31 days, so \"one month and fifteen days\" depends on which is "
                  + "applied first. Write one or the other: 45d, or 1mo."
              : "Write " + DateStep.STEP_SYNTAX
                  + ". A bare number means days, so step=\"2\" is every other day.",
          where[0], where[1]);
      return;
    }

    if (!"sequential".equals(trimmed(attrs.get("order")))) {
      error(
          "TDC248",
          "step=\"" + raw + "\" has no order=\"sequential\" on the same <gen> — nothing walks "
              + "the range",
          "Add order=\"sequential\" to walk the range one step at a time, or remove step= and let "
              + "the dates be drawn at random.",
          where[0], where[1]);
    }
  }

  /**
   * {@code weekdays="mon..fri"} — which weekdays a walked axis keeps.
   *
   * <p>A FILTER, not a step: the spacing stops being even, since Friday to Monday is a three-day
   * jump. That is why it is a separate attribute — one word for both operations would stop them
   * being combinable, and "every 15 minutes, but only on working days" is exactly what gets asked
   * for.
   */
  private void checkDateWeekdays(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    if (attrs.get("weekdays") == null) {
      return;
    }
    String raw = trimmed(attrs.get("weekdays"));
    int[] where = at(gen, "weekdays");

    if (DateStep.parseWeekdays(raw) == null) {
      error(
          "TDC249",
          "unknown weekday in weekdays=\"" + raw + "\"",
          "Names are " + String.join(", ", DateStep.WEEKDAY_NAMES)
              + " — a span like \"mon..fri\" or a list like \"sun,wed\".",
          where[0], where[1]);
      return;
    }

    if (!"sequential".equals(trimmed(attrs.get("order")))) {
      error(
          "TDC248",
          "weekdays=\"" + raw + "\" has no order=\"sequential\" on the same <gen> — nothing "
              + "walks the range",
          "Add order=\"sequential\" to walk the range and keep only these days, or remove "
              + "weekdays= and let the dates be drawn at random.",
          where[0], where[1]);
      return;
    }

    DateStep.Result step = DateStep.parseStep(attrs.get("step"));
    if (step.ok() && DateStep.fixesWeekday(step.step())) {
      // Two different reasons wear one code, and they must not wear one sentence.
      //
      // A whole number of weeks really does land on the same weekday every time, so the filter
      // matches every row or none. Measured on the STEP rather than on its spelling, so `14d` is
      // caught as surely as `2w`.
      //
      // A CALENDAR step does not: 15 January 2026 is a Thursday, 15 February a Sunday, 15 March a
      // Sunday, 15 April a Wednesday. The combination is still refused — a month holds a different
      // number of days each time — but for its own reason.
      boolean wholeWeeks = step.step().months() == 0;
      error(
          "TDC250",
          wholeWeeks
              ? "weekdays=\"" + raw + "\" cannot narrow step=\"" + trimmed(attrs.get("step"))
                  + "\" — that step already fixes the weekday"
              : "weekdays=\"" + raw + "\" cannot narrow step=\"" + trimmed(attrs.get("step"))
                  + "\" — a calendar step is not measured in days",
          wholeWeeks
              ? "A whole number of weeks lands on the same weekday every time, so this would match "
                  + "every row or none. Use a step that is not a multiple of a week, or drop "
                  + "weekdays=."
              : "A month and a year hold a different number of days each time, so which rows "
                  + "survive the filter follows the calendar rather than anything written here. "
                  + "Use a step measured in days or hours, or drop weekdays=.",
          where[0], where[1]);
      return;
    }

    if (walksNoSuchDay(attrs)) {
      error("TDC250", DateGen.noDayKept(raw), DateGen.NO_DAY_KEPT_HINT, where[0], where[1]);
    }
  }

  /**
   * Does the walk, as written, hold none of the days {@code weekdays=} keeps?
   *
   * <p>Asked only of dates written out in the config. {@code today}, {@code birth} and a date with
   * no range at all depend on the clock, so the run answers for them; a range that does not read or
   * runs backwards has its own diagnostic.
   */
  private static boolean walksNoSuchDay(Map<String, String> attrs) {
    String value = trimmed(attrs.get("value"));
    if (Set.of("today", "now", "birth").contains(value)
        || (value.isEmpty() && attrs.get("from") == null && attrs.get("range") == null)) {
      return false;
    }
    try {
      Long size = DateGen.dateAxis(attrs, "en", 0).size();
      return size != null && size == 0;
    } catch (RuntimeException e) {
      return false;
    }
  }

  /**
   * {@code peak_at=} — which row the seasonal wave is highest on.
   *
   * <p>Without it the peak sits a quarter period in, which is where a plain sine already
   * peaked — and for a year of daily rows that is early April, the one season nobody means by
   * "warmer in summer". It is a ROW, not a shift: 181 of 365 is the first of July, the
   * first row being 0, and {@code period} is already counted in rows.
   */
  /**
   * {@code repeat=} together with {@code order="sequential"}.
   *
   * <p>Well defined apart, undefined together — and the engines proved it by disagreeing:
   * engine 1 gave the row several elements that were all the SAME value and never advanced,
   * engines 2 and 3 dropped the repeat list and emitted one walking value. {@code check}
   * called that valid, so the author got data that looks plausible and is wrong differently
   * depending on which engine answered.
   */
  private void checkSequentialRepeat(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    if (!"sequential".equals(Whitespace.trim(attrs.getOrDefault("order", "")))) {
      return;
    }
    String repeat = Whitespace.trim(attrs.getOrDefault("repeat", ""));
    if (repeat.isEmpty()) {
      return;
    }
    // Point at `repeat=`: a walked column is what the author asked for and can keep, and it is
    // the repeat that has to become a number.
    int[] where = at(gen, "repeat");
    if ("date".equals(Whitespace.trim(attrs.getOrDefault("type", "")))) {
      error("TDC254",
          "repeat=\"" + repeat + "\" cannot be combined with order=\"sequential\" on a date",
          "A walked date carries an instant beside its text, and a row holding several dates has "
              + "no single one to give of= and plus=. Walk the dates one per row, or repeat a "
              + "<gen type=\"text\"> list.",
          where[0], where[1]);
      return;
    }
    if (repeat.contains("..")) {
      error("TDC254",
          "repeat=\"" + repeat + "\" cannot be combined with order=\"sequential\"",
          "A walk advances by a fixed number of values per row, and a row whose length comes "
              + "from the length quota has no such number — row 5 would start wherever rows 0 to "
              + "4 happened to leave off. Give repeat= one number for a walked list, or drop "
              + "order=\"sequential\" for a fan-out of drawn values.",
          where[0], where[1]);
      return;
    }
    // `distinct` draws without replacement, and a walked row draws nothing: its values are
    // decided by its position. Honouring both is not possible, and silently ignoring one is how
    // a config comes to claim something it never had.
    if ("true".equals(Whitespace.trim(attrs.getOrDefault("distinct", "")).toLowerCase(java.util.Locale.ROOT))) {
      int[] atDistinct = at(gen, "distinct");
      error("TDC307",
          "distinct=\"true\" cannot be combined with order=\"sequential\"",
          "A walked row draws nothing — its values are decided by its position — so there is no "
              + "draw for distinct= to make without replacement. Remove distinct=, or remove "
              + "order=\"sequential\" so the row draws its values.",
          atDistinct[0], atDistinct[1]);
    }
  }

  /**
   * The seasonal attributes on a {@code <gen type="timeseries">}.
   *
   * <p>A wave is {@code amplitude·cos(2π·(i − peak)/period)}, and {@code period},
   * {@code amplitude} and {@code peak_at} describe the SAME waves position by position:
   * {@code period="7,365"} with {@code amplitude="120,400"} is a weekly wave 120 tall and a
   * yearly one 400 tall. Lengths that disagree describe no wave anybody can draw, so they are
   * refused rather than half-honoured.
   */
  /**
   * {@code decimals=} on a {@code number} range or a {@code timeseries}: a whole number from 0 to
   * 10 (TDC316). Until this check a range's {@code decimals="17"} printed the binary tail of a
   * double in two implementations, and a timeseries took any count. {@code formula} (TDC294),
   * {@code stat} (TDC262) and a distribution (TDC089) already refused it.
   */
  private void checkDecimalsAttr(TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    String raw = attrs.get("decimals");
    if (raw == null || Whitespace.trim(raw).isEmpty()) {
      return;
    }
    String text = Whitespace.trim(raw);
    if (text.matches("[0-9]+") && text.length() <= 3 && Integer.parseInt(text) <= 10) {
      return;
    }
    error(
        "TDC316",
        "decimals=\"" + text + "\" is not a whole number from 0 to 10",
        "decimals= is how many digits follow the point. Past ten they are the binary tail of a "
            + "double, not data — and two implementations print that tail differently.",
        at(gen, "decimals")[0],
        at(gen, "decimals")[1]);
  }

  private void checkTimeseries(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String type) {
    if (!"timeseries".equals(type)) {
      return;
    }
    List<String> periods = waveEntries(attrs.get("period"));
    List<String> amplitudes = waveEntries(attrs.get("amplitude"));
    List<String> peaks = waveEntries(attrs.get("peak_at"));

    checkLevels(gen, attrs);
    checkDecimalsAttr(gen, attrs);
    checkNoiseCorrelation(gen, attrs);
    checkWaveLists(gen, periods, amplitudes, peaks);

    if (attrs.get("peak_at") == null) {
      return;
    }
    String raw = Whitespace.trim(attrs.get("peak_at"));
    int[] where = at(gen, "peak_at");

    if (peaks.isEmpty() || !allNumbers(peaks)) {
      error("TDC252", "peak_at=\"" + raw + "\" is not a number",
          "peak_at is the row the seasonal wave peaks on, in the same rows as period= and "
              + "counted from 0 — peak_at=\"181\" over period=\"365\" puts the peak at the "
              + "first of July. One entry per period=, so period=\"7,365\" takes "
              + "peak_at=\"5,181\".",
          where[0], where[1]);
      return;
    }

    // A wave needs a length before it can have a highest point. Without `period` there is no
    // wave at all, so `peak_at` would be read by nobody.
    if (periods.isEmpty() || !allNumbers(periods) || periods.stream().anyMatch(p -> asNumber(p) <= 0)) {
      error("TDC253",
          "peak_at=\"" + raw + "\" has no period= on the same <gen> — there is no wave to "
              + "place a peak on",
          "Add period= (the length of one season, in rows), or remove peak_at=.",
          where[0], where[1]);
    }
  }

  /**
   * The three seasonal lists have to line up, and every period has to be a length.
   *
   * <p>Both used to be accepted and then half-read: {@code period="7,365" amplitude="120"} gave
   * the yearly wave an amplitude of zero — a config asking for two seasons and getting one, with
   * nothing said. A {@code 0} among several periods is the same shape: on its own
   * {@code period="0"} means "no wave", which is a sensible thing to write, but in a list it is a
   * wave with no length beside waves that have one.
   */
  private void checkWaveLists(
      TDCParser.SelfClosingElementContext gen,
      List<String> periods,
      List<String> amplitudes,
      List<String> peaks) {
    if (periods.isEmpty() || !allNumbers(periods)) {
      return;
    }

    if (periods.size() > 1 && periods.stream().anyMatch(p -> asNumber(p) <= 0)) {
      int[] where = at(gen, "period");
      error("TDC304",
          "period=\"" + String.join(",", periods) + "\" lists a season with no length — every "
              + "period in a list must be above zero",
          "period=\"0\" on its own means \"no seasonal wave\". Among several it is a wave "
              + "nothing can be drawn from: drop the entry, and its amplitude= with it.",
          where[0], where[1]);
    }

    // One amplitude for several periods is the shorthand for waves of equal height, and is kept:
    // it reads exactly as it looks. Any other mismatch does not.
    for (String name : List.of("amplitude", "peak_at")) {
      List<String> entries = "amplitude".equals(name) ? amplitudes : peaks;
      if (entries.isEmpty()
          || ("amplitude".equals(name) && entries.size() == 1)
          || entries.size() == periods.size()) {
        continue;
      }
      int[] where = at(gen, name);
      String hint =
          "amplitude".equals(name)
              ? "One amplitude per period — period=\"7,365\" amplitude=\"120,400\" — or a single "
                  + "amplitude for waves of equal height."
              : "One peak_at per period: period=\"7,365\" peak_at=\"5,181\".";
      error("TDC304",
          name + "=\"" + String.join(",", entries) + "\" has " + entries.size()
              + " entries and period= has " + periods.size() + " — they describe the same waves",
          hint, where[0], where[1]);
    }
  }

  /**
   * {@code noise_correlation=} — how much of one row's noise carries into the next.
   *
   * <p>At 1 the noise would stop being noise and become a random walk with no level to return to;
   * at more than 1 it grows without bound. Both are refused rather than clamped, because a config
   * asking for either meant something else.
   */
  private void checkNoiseCorrelation(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    if (attrs.get("noise_correlation") == null) {
      return;
    }
    String raw = Whitespace.trim(attrs.get("noise_correlation"));
    int[] where = at(gen, "noise_correlation");
    double value;
    try {
      value = Numbers.decimal(raw);
    } catch (NumberFormatException e) {
      value = Double.NaN;
    }
    if (Double.isNaN(value) || Math.abs(value) >= 1) {
      error("TDC305", "noise_correlation=\"" + raw + "\" must be a number between -1 and 1",
          "It is how much of one row’s noise carries into the next: 0 is independent noise, "
              + "0.8 is strongly correlated. At 1 the series would wander off and never come "
              + "back.",
          where[0], where[1]);
      return;
    }

    // Correlation of WHAT, when there is nothing to correlate. `noise="0"` and no `noise=` at all
    // both leave this attribute deciding nothing.
    String noise = Whitespace.trim(attrs.getOrDefault("noise", ""));
    boolean silent = noise.isEmpty() || asNumber(noise) == 0;
    if (value != 0 && silent) {
      error("TDC305", "noise_correlation= without noise= — there is no noise to correlate",
          "Add noise=\"p\" (the strength of the jitter), or remove noise_correlation=.",
          where[0], where[1]);
    }
  }

  /** The entries of a comma-separated attribute, or empty when it is absent or blank. */
  private static List<String> waveEntries(String raw) {
    String text = raw == null ? "" : Whitespace.trim(raw);
    if (text.isEmpty()) {
      return List.of();
    }
    List<String> out = new ArrayList<>();
    for (String piece : text.split(",", -1)) {
      out.add(Whitespace.trim(piece));
    }
    return out;
  }

  private static boolean allNumbers(List<String> entries) {
    for (String piece : entries) {
      double n = asNumber(piece);
      if (Double.isNaN(n) || Double.isInfinite(n)) {
        return false;
      }
    }
    return true;
  }

  private static double asNumber(String raw) {
    try {
      return Numbers.decimal(raw);
    } catch (NumberFormatException | NullPointerException e) {
      return Double.NaN;
    }
  }

  private void checkDate(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String type) {
    if (!"date".equals(type)) {
      return;
    }
    // The order below is the reference's, and a config with two mistakes shows it: what the run's
    // locale does to the printed date first, for a draw and an offset alike; then the attributes
    // every date shares, then the ones about walking a range, then the range itself.
    checkEnvLocaleHasDates(gen, attrs);
    // `of=` makes this an OFFSET rather than a draw: a different set of attributes configures it,
    // and a different set of mistakes is possible. Its own checks REPLACE the ones below rather
    // than joining them — everything here is about how a draw is bounded, so it would be a second
    // complaint about the same attribute, naming a rule that no longer applies to it.
    if (!trimmed(attrs.get("of")).isEmpty()) {
      checkDateOffset(gen, attrs);
      return;
    }
    checkDateCommonAttrs(gen, attrs);
    checkDatePlusWithoutOf(gen, attrs);
    checkDateStep(gen, attrs);
    checkDateWeekdays(gen, attrs);
    boolean from = attrs.get("from") != null;
    boolean to = attrs.get("to") != null;
    // `from=` alone is an OPEN axis when the range is WALKED: the end of such an axis is
    // start + count × step, a consequence rather than an input. On a DRAWN date one end genuinely
    // means nothing, and that is what this refuses.
    boolean walked = "sequential".equals(trimmed(attrs.get("order")));
    boolean openAxis = walked && from && !to;
    if (!openAxis && from != to) {
      error("TDC150", "<gen type=\"date\"> requires both \"from\" and \"to\" when either is used",
          "Use from=\"2020-01-01\" to=\"2025-12-31\" or value=\"2020-01-01..2025-12-31\".",
          line(gen), column(gen));
      return; // every check below reads the range, and half of one is not a range
    }
    checkOneDateSpelling(gen, attrs);
    if (checkDateValues(gen, attrs)) {
      checkDateRangeNotReversed(gen, attrs);
    }
  }

  /**
   * {@code <env local="af">} with a date the run will render in ENGLISH.
   *
   * <p>The same value is refused outright on {@code <gen type="date" local="af">} (TDC153) and
   * was silently downgraded here. Refusing it on {@code <env local=>} would be wrong — a locale
   * can be a perfectly good source of NAMES and still ship no month names, and refusing would
   * forbid the Afrikaans name pack because Afrikaans dates are missing. So this warns, and only
   * when the format actually reads the locale: {@code YYYY-MM-DD} is the same in every language,
   * while a missing {@code format=} is not, because the default {@code L} is a layout the locale
   * chooses. Bracketed text is stripped first — {@code [LL]} is a literal.
   */
  private void checkEnvLocaleHasDates(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    if (locale == null || locale.isEmpty() || Checks.isKnownDateLocale(locale)) {
      return;
    }
    if (attrs.containsKey("local")) {
      return; // its own local= is TDC153's business
    }
    String format = attrs.get("format");
    if (format != null && !Whitespace.trim(format).isEmpty()) {
      StringBuilder outside = new StringBuilder();
      boolean inside = false;
      for (char ch : format.toCharArray()) {
        if (ch == '[') {
          inside = true;
        } else if (ch == ']') {
          inside = false;
        } else if (!inside) {
          outside.append(ch);
        }
      }
      String plain = outside.toString();
      boolean readsLocale = false;
      for (String token : new String[] {"MMMM", "MMM", "dddd", "ddd", "L"}) {
        if (plain.contains(token)) {
          readsLocale = true;
          break;
        }
      }
      if (!readsLocale) {
        return;
      }
    }
    String fault = DateLocales.faultOf(locale);
    if (fault != null) {
      error("TDC170", fault, "", line(gen), column(gen));
      return;
    }
    warn("TDC272",
        "locale \"" + locale + "\" ships no date translations, so this date renders in English",
        "Built-in date locales: "
            + candidates(DateLocales.NAMES, 6)
            + " \u2014 and any locale whose data pack ships a DATE_LOCALE.json translates its "
            + "dates too. Use format=\"YYYY-MM-DD\" "
            + "\u2014 or any format without month or weekday names \u2014 to get the same text "
            + "in every language, or accept the English month names.",
        line(gen), column(gen));
  }

  /**
   * The dates themselves parse.
   *
   * <p>Without this a {@code from="notadate"} reached the generator and failed there, which is a
   * crash at render time instead of a diagnostic at validation time — and the reference reports
   * it here.
   */
  /**
   * One spelling of the range, not two.
   *
   * <p>{@code value=}, the {@code from}/{@code to} pair and {@code range=} are three ways to say
   * the same thing, and the generator reads them in that order and stops. Writing two put one of
   * them in the file and did nothing with the other, without a word: {@code value="2020-05-05"
   * from="1990-01-01" to="1990-12-31"} produced 1990-05-11.
   */
  private void checkOneDateSpelling(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    List<String> spellings = new ArrayList<>();
    String value = attrs.get("value");
    if (value != null && !Whitespace.trim(value).isEmpty()) {
      spellings.add("value=");
    }
    if (attrs.containsKey("from") || attrs.containsKey("to")) {
      spellings.add("from=/to=");
    }
    if (attrs.containsKey("range")) {
      spellings.add("range=");
    }
    if (spellings.size() < 2) {
      return;
    }
    String listed = String.join(", ", spellings.subList(0, spellings.size() - 1))
        + " and " + spellings.get(spellings.size() - 1);
    String count = spellings.size() == 2 ? "two spellings" : "three spellings";
    error("TDC280",
        "<gen type=\"date\"> carries " + listed + " — they are " + count
            + " of the same range, and only the first is read",
        "Keep one: value=\"2020-01-01..2025-12-31\", or from=\"2020-01-01\" to=\"2025-12-31\", "
            + "or range=\"2020-01-01..2025-12-31\". `value=\"today\"`, `\"now\"` and `\"birth\"` are spellings too, so they cannot carry a from/to either.",
        line(gen), column(gen));
  }

  /**
   * A range whose end is before its start, refused rather than swapped.
   *
   * <p>The draw took min and max of the two ends, so {@code from="2020-01-01" to="2010-01-01"}
   * produced perfectly plausible dates from the range the author did NOT write. The date page
   * already states the rule for {@code plus=}: write the smaller bound first, and a typo is
   * refused rather than quietly swapped.
   */
  private void checkDateRangeNotReversed(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    List<String[]> pairs = new ArrayList<>();
    pairs.add(new String[] {
        Whitespace.trim(attrs.getOrDefault("from", "")), Whitespace.trim(attrs.getOrDefault("to", "")), "to"});
    String raw = attrs.get("range") != null
        ? Whitespace.trim(attrs.get("range"))
        : Whitespace.trim(attrs.getOrDefault("value", ""));
    int dots = raw.indexOf("..");
    if (dots > 0) {
      pairs.add(new String[] {
          raw.substring(0, dots), raw.substring(dots + 2),
          attrs.get("range") != null ? "range" : "value"});
    }
    for (String[] pair : pairs) {
      if (pair[0].isEmpty() || pair[1].isEmpty()) {
        continue;
      }
      long start;
      long end;
      try {
        start = io.github.nickliapin.tdc.date.Calendar.toEpochMillis(
            io.github.nickliapin.tdc.date.DateParse.dateTime(pair[0]).value());
        end = io.github.nickliapin.tdc.date.Calendar.toEpochMillis(
            io.github.nickliapin.tdc.date.DateParse.dateTime(pair[1]).value());
      } catch (RuntimeException e) {
        continue; // already reported by the value checks above
      }
      if (start <= end) {
        continue;
      }
      reversedRange(
          gen, pair[2], pair[0], pair[1], "\"" + pair[1] + "\"..\"" + pair[0] + "\"");
    }
  }

  /**
   * The one complaint about a range written backwards; {@code turned} is the range the right way
   * round.
   */
  private void reversedRange(
      TDCParser.SelfClosingElementContext gen,
      String attribute,
      String start,
      String end,
      String turned) {
    int[] where = at(gen, attribute);
    error("TDC281",
        "the range ends before it starts — \"" + end + "\" is earlier than \"" + start + "\"",
        "Write the earlier bound first: " + turned + ".",
        where[0], where[1]);
  }

  /** Whether the range parses; one that does not is not then judged for its direction. */
  private boolean checkDateValues(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    boolean from = attrs.get("from") != null;
    boolean to = attrs.get("to") != null;
    // An open walk's lone from= is a bound like any other, not half of a pair: skipping it here
    // let check call 2026-13-01 valid and left the run to stop with no code and no position. A
    // lone bound on a DRAWN date is TDC150's to report, so it is still not parsed twice over.
    boolean openAxis = "sequential".equals(trimmed(attrs.get("order"))) && from && !to;
    try {
      if (from && (to || openAxis)) {
        DateParse.dateTime(attrs.get("from"));
      }
      if (from && to) {
        DateParse.dateTime(attrs.get("to"));
      }
      if (attrs.get("range") != null) {
        DateParse.range(attrs.get("range"));
      }
      String value = attrs.get("value") == null ? "" : Whitespace.trim(attrs.get("value"));
      if (!value.isEmpty()) {
        checkDateValue(value);
      }
      // Whatever the value: oldest= and youngest= are read as ages wherever they are written, as
      // the reference reads them.
      io.github.nickliapin.tdc.date.DateGen.checkBirthAges(attrs);
      return true;
    } catch (RuntimeException e) {
      // Whichever attribute the reader would look at first — the complaint is about the span, and
      // pointing at one of its two ends names only half of it.
      int[] where = at(gen, primaryDateAttr(attrs));
      error("TDC151", e.getMessage(),
          "Examples: value=\"2020-01-01..2025-12-31\", value=\"birth\", value=\"today\", "
              + "or value=\"now\".",
          where[0], where[1]);
      return false;
    }
  }

  /** A {@code value=} that is a date, a range, or one of the words the generator knows. */
  private static void checkDateValue(String value) {
    if ("birth".equals(value) || "today".equals(value) || "now".equals(value)) {
      return;
    }
    if (value.contains("..")) {
      DateParse.range(value);
      return;
    }
    DateParse.dateTime(value);
  }

  /**
   * The attributes every date-shaped generator shares: how it is formatted, and how precise it is.
   *
   * <p>Also reached from the pack templates {@code date.range} and {@code person.b_day}, which
   * are dates wearing a different address and would otherwise skip these checks entirely.
   */
  private void checkDateFormat(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    // A drawn date and a date measured from another (of=/plus=) both print through format=, and
    // only the drawn one used to have it checked: format="YYY" on an offset printed 25Y on every
    // row and `check` called the file valid.
    String format = attrs.get("format");
    if (format == null) {
      return;
    }
    int[] at = at(gen, "format");
    if (Whitespace.trim(format).isEmpty()) {
      error("TDC152", "format=\"" + format + "\" prints nothing", TOKENS_HINT, at[0], at[1]);
      return;
    }
    try {
      io.github.nickliapin.tdc.date.DateFormatter.checkFormat(format);
    } catch (RuntimeException e) {
      errorNear("TDC152", e.getMessage(), TOKENS_HINT,
          at[0], at[1], suggestedDateToken(format));
      return;
    }
    String minutes = io.github.nickliapin.tdc.date.DateFormatter.minutesWithoutClock(format);
    if (minutes == null) {
      return;
    }
    diagnostics.add(
        Diagnostic.warning("TDC310",
                "\"" + minutes + "\" in format=\"" + format
                    + "\" is minutes, and nothing else here is a time of day",
                "A date without a time prints minutes as 00 on every row. The month is \"MM\" (or "
                    + "\"M\"); if the minutes are meant, put the hour beside them — HH:mm.",
                at[0], at[1])
            .suggesting("did you mean \"" + minutes.toUpperCase(java.util.Locale.ROOT)
                + "\" (the month)?"));
  }

  /** The token to write instead of a refused one, or null. An unclosed {@code [} has none. */
  private static String suggestedDateToken(String format) {
    try {
      var unknown = io.github.nickliapin.tdc.date.DateFormatter.unknownToken(format);
      return unknown == null ? null : unknown.instead();
    } catch (RuntimeException e) {
      return null;
    }
  }

  private void checkDateCommonAttrs(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    checkDateFormat(gen, attrs);
    String local = attrs.get("local");
    String fault = local == null ? null : DateLocales.faultOf(local);
    if (fault != null) {
      error("TDC170", fault, "", at(gen, "local")[0], at(gen, "local")[1]);
    } else if (local != null && !Checks.isKnownDateLocale(local)) {
      errorNear("TDC153", "unknown date locale \"" + local + "\"",
          "Built-in date locales: "
              + candidates(DateLocales.NAMES, 6)
              + " \u2014 and any locale whose data pack ships a DATE_LOCALE.json is known once "
              + "its packs are installed.",
          at(gen, "local")[0], at(gen, "local")[1],
          Diagnostic.closestMatch(local, DateLocales.NAMES));
    }
    if (attrs.get("precision") != null) {
      try {
        io.github.nickliapin.tdc.date.DateGen.precision(
            attrs.get("precision"), io.github.nickliapin.tdc.date.DateGen.Precision.DAY);
      } catch (RuntimeException e) {
        error("TDC154", e.getMessage(), "",
            at(gen, "precision")[0], at(gen, "precision")[1]);
      }
    }
  }

  /** {@code oldest}/{@code youngest} on a birth date: whole ages, and in that order. */
  private void checkBirthAges(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    try {
      io.github.nickliapin.tdc.date.DateGen.checkBirthAges(attrs);
    } catch (RuntimeException e) {
      // Whichever attribute the reader would look at first — the complaint is about the span,
      // and pointing at one of its two ends names only half of it.
      int[] where = at(gen, primaryDateAttr(attrs));
      error("TDC151", e.getMessage(), "", where[0], where[1]);
    }
  }

  /** The attribute a date complaint points at, in the order the reference tries them. */
  private static String primaryDateAttr(Map<String, String> attrs) {
    for (String name : new String[] {"value", "range", "from", "to", "oldest", "youngest"}) {
      if (attrs.get(name) != null) {
        return name;
      }
    }
    return "value";
  }

  /**
   * {@code date.range} and {@code person.b_day}: pack addresses that are date generators.
   *
   * <p>They take the same attributes and can be wrong in the same ways, so they are checked the
   * same way rather than passing through as ordinary template lookups.
   */
  private void checkDateTemplates(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String type) {
    if (!"template".equals(type)) {
      return;
    }
    String path = Whitespace.trim(attrs.getOrDefault("value", ""));
    if ("date.range".equals(path)) {
      String range = attrs.get("range");
      if (range == null) {
        error("TDC072", "<gen value=\"date.range\"> requires a \"range\" attribute",
            "Syntax: range=\"YYYY.MM.DD - YYYY.MM.DD\".", line(gen), column(gen));
        return;
      }
      try {
        io.github.nickliapin.tdc.date.DateParse.Range parsed =
            io.github.nickliapin.tdc.date.DateParse.legacyRange(range);
        checkDateCommonAttrs(gen, attrs);
        if (io.github.nickliapin.tdc.date.Calendar.toEpochMillis(parsed.start().value())
            > io.github.nickliapin.tdc.date.Calendar.toEpochMillis(parsed.end().value())) {
          String[] ends = range.split("-", -1);
          String first = Whitespace.trim(ends[0]);
          String last = Whitespace.trim(ends[1]);
          reversedRange(gen, "range", first, last, "\"" + last + " - " + first + "\"");
        }
      } catch (RuntimeException e) {
        error("TDC073", e.getMessage(),
            "Expected two valid dates in \"YYYY.MM.DD - YYYY.MM.DD\" form.",
            at(gen, "range")[0], at(gen, "range")[1]);
      }
      return;
    }
    if ("person.b_day".equals(path)) {
      checkDateCommonAttrs(gen, attrs);
      checkBirthAges(gen, attrs);
    }
  }

  /** {@code value=} and {@code step=} on a counter have to be numbers. */
  private void checkCounter(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String type) {
    if (!"increment".equals(type) && !"decrement".equals(type)) {
      return;
    }
    // The generator's own reading, so `check` and the run cannot disagree about what a number is.
    // Blank is not one: a start that names nothing used to count 0 1 2.
    for (io.github.nickliapin.tdc.generators.Counter.Fault fault :
        io.github.nickliapin.tdc.generators.Counter.faults(attrs.get("value"), attrs.get("step"))) {
      error("TDC090", fault.message(),
          fault.tooLong()
              ? "A counter counts in units of its last decimal place — the longer of value= and "
                  + "step= — and that number has to fit a signed 64-bit integer: "
                  + "9223372036854775807 for a whole counter, 92233720368547758.07 for one with "
                  + "two decimals."
              : "",
          at(gen, fault.attribute())[0], at(gen, fault.attribute())[1]);
    }
  }

  /**
   * Everything a running total cannot do without.
   *
   * <p>Two things have to hold before the engine sees it, and neither is discoverable from the row
   * it stands on: it has to say WHAT to accumulate and HOW, and the column it reads has to be
   * declared ABOVE it — the same rule {@code parent=} follows, and for the same reason.
   */
  private void checkRunning(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String type) {
    if (!"running".equals(type)) {
      return;
    }
    if (Whitespace.trim(attrs.getOrDefault("of", "")).isEmpty()) {
      error("TDC239", "<gen type=\"running\"> does not say what to accumulate",
          "Name the column it adds up: of=\"Delta\". A running total reads another sequence — "
              + "it draws nothing of its own.",
          line(gen), column(gen));
    }
    if (Whitespace.trim(attrs.getOrDefault("accumulate", "")).isEmpty()) {
      error("TDC239", "<gen type=\"running\"> does not say how to accumulate",
          "Add accumulate=\"…\" — one of: " + String.join(", ", Accumulate.OPS) + ".",
          line(gen), column(gen));
    }
    String base = attrs.getOrDefault("base", "");
    if (!Whitespace.trim(base).isEmpty() && !Accumulate.isNumberText(base)) {
      error("TDC090", "invalid base \"" + base + "\" — expected a number", "",
          at(gen, "base")[0], at(gen, "base")[1]);
    }
    // `of=` and `reset=` both read a column, so both take the rule. Reported separately: naming
    // the wrong one would send the reader to the wrong attribute.
    for (String name : new String[] {"of", "reset"}) {
      String value = Whitespace.trim(attrs.getOrDefault(name, ""));
      if (value.isEmpty() || declaredOrder.contains(value)) {
        continue;
      }
      errorNear("TDC240", name + "=\"" + value + "\" is not a sequence declared above this one",
          declaredOrder.isEmpty()
              ? "A running total is built from a column that already exists, so the column it "
                  + "reads has to come first."
              : "Declared above: " + candidates(declaredOrder, 6) + ".",
          at(gen, name)[0], at(gen, name)[1], Diagnostic.closestMatch(value, declaredOrder));
    }
  }

  /**
   * Everything a statistic cannot do without.
   *
   * <p>The same two things a running total needs, for the same two reasons: it has to say WHAT to
   * summarise and WHICH statistic, and the column it reads has to be declared ABOVE it. The
   * declaration-order complaint is TDC240, shared with {@code running} on purpose — the same rule
   * with the same fix.
   */
  /**
   * {@code ${{Name}}} written into an attribute that does not read it.
   *
   * <p>Interpolation reaches exactly two places: the TEXT inside a {@code <line>}'s
   * {@code <data>}, and {@code <gen type="template" value=>}. Everywhere else the braces are eight
   * literal characters — and the generator that receives them complains about whatever it happens
   * to be parsing: an invalid number range, an invalid date, a bad quantifier, an unknown alphabet —
   * while {@code type="text"} said nothing at all and emitted the braces. Five messages and one
   * silence for one mistake, none of them naming it.
   */
  private boolean checkAttrInterpolation(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String type) {
    boolean found = false;
    for (Map.Entry<String, String> entry : attrs.entrySet()) {
      String value = entry.getValue();
      if (value == null || !value.contains("${{")) {
        continue;
      }
      // The one place it works: a pack path finished by another column.
      if ("value".equals(entry.getKey()) && "template".equals(type)) {
        continue;
      }
      error("TDC263",
          "${{…}} in " + entry.getKey() + "= is not expanded — the braces are literal text here",
          "Interpolation reaches the text inside the <data> of a <line>, a <case> or a <default>, "
              + "and <gen type=\"template\" value=>. To make one column depend on another, read it "
              + "in an if= condition, or build the value in a <compute> sequence.",
          at(gen, entry.getKey())[0], at(gen, entry.getKey())[1]);
      found = true;
    }
    return found;
  }

  private void checkStat(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String type) {
    if (!"stat".equals(type)) {
      return;
    }
    String of = Whitespace.trim(attrs.getOrDefault("of", ""));
    if (of.isEmpty()) {
      error("TDC262", "<gen type=\"stat\"> does not say what to summarise",
          "Name the column it reads: of=\"Price\". A statistic reads another sequence — it "
              + "draws nothing of its own.",
          line(gen), column(gen));
    }
    String rawOp = Whitespace.trim(attrs.getOrDefault("op", ""));
    if (rawOp.isEmpty()) {
      error("TDC262", "<gen type=\"stat\"> does not say which statistic",
          "Add op=\"…\" — one of: " + String.join(", ", Stat.OPS) + ".",
          line(gen), column(gen));
    } else {
      try {
        Stat.parse(attrs);
      } catch (Stat.StatError e) {
        errorNear("TDC262", e.getMessage(), "One of: " + String.join(", ", Stat.OPS) + ".",
            at(gen, "op")[0], at(gen, "op")[1],
            Diagnostic.closestMatch(Whitespace.trim(attrs.getOrDefault("op", "")), Stat.OPS));
      }
    }
    try {
      Stat.parseDecimals(attrs);
    } catch (Stat.StatError e) {
      error("TDC262", e.getMessage(),
          "decimals= rounds the answer. A mean, a median and a standard deviation are ratios and "
              + "print in full without it; sum, min and max keep the exact scale of the column.",
          at(gen, "decimals")[0], at(gen, "decimals")[1]);
    }
    if (!of.isEmpty() && !declaredOrder.contains(of)) {
      errorNear("TDC240", "of=\"" + of + "\" is not a sequence declared above this one",
          declaredOrder.isEmpty()
              ? "A statistic is built from a column that already exists, so the column it reads "
                  + "has to come first."
              : "Declared above: " + candidates(declaredOrder, 6) + ".",
          at(gen, "of")[0], at(gen, "of")[1], Diagnostic.closestMatch(of, declaredOrder));
    }
  }

  /** {@code accumulate=} needs a list, and its op is one of a short closed set. */
  private void checkAccumulate(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, boolean repeats) {
    if (!attrs.containsKey("accumulate")) {
      return;
    }
    int line = at(gen, "accumulate")[0];
    int column = at(gen, "accumulate")[1];
    try {
      Accumulate.parse(attrs);
    } catch (Accumulate.AccumulateException e) {
      error("TDC238", e.getMessage(),
          "accumulate= keeps a running total across a repeat list. One of: "
              + String.join(", ", Accumulate.OPS) + ".",
          line, column);
    }
    // `type="running"` accumulates down a COLUMN, so it carries the same word with no list in
    // sight. Only the list flavour needs `repeat`.
    if (!repeats && !"running".equals(attrs.get("type"))) {
      error("TDC237", "\"accumulate\" has no effect without \"repeat\"",
          "accumulate= turns the values of a repeat list into a running total, so there has to "
              + "be a list. Add repeat=\"N\", or drop accumulate=.",
          line, column);
    }
  }

  private void checkRepeat(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String type) {
    // In the reference's order. What leans on repeat= — accumulate=, distinct=, separator=,
    // lengths= — is judged by whether repeat= is WRITTEN; whether it parses is its own complaint,
    // said after them, so a malformed repeat does not hide what else is wrong beside it.
    boolean written = attrs.containsKey("repeat");
    checkAccumulate(gen, attrs, written);
    checkDistinct(gen, attrs, written, type);
    if (!written) {
      // A separator with nothing to separate is a request that silently does nothing.
      if (attrs.get("separator") != null) {
        error("TDC198", "\"separator\" has no effect without \"repeat\"",
            "separator joins the values a repeating gen produces. Add repeat=\"N\" or repeat=\"A..B\".",
            at(gen, "separator")[0], at(gen, "separator")[1]);
      }
      // The same about lengths=: it shapes how many values a row gets, and without a repeat every
      // row gets one.
      if (attrs.get("lengths") != null) {
        error("TDC198", "\"lengths\" has no effect without \"repeat\"",
            "lengths gives the share of rows that get each possible length, so it needs a range "
                + "to shape: repeat=\"0..5\" lengths=\"40,25,15,10,7,3\".",
            at(gen, "lengths")[0], at(gen, "lengths")[1]);
      }
      return;
    }
    try {
      Checks.hasRepeat(attrs);
    } catch (RuntimeException e) {
      error("TDC195", e.getMessage(),
          "Use repeat=\"3\" for a fixed count or repeat=\"1..5\" for a range (0 to 64).",
          at(gen, "repeat")[0], at(gen, "repeat")[1]);
      return;
    }
    String reason = Checks.repeatUnsupportedReason(type);
    if (reason != null) {
      error("TDC204", "\"repeat\" is not supported on <gen type=\"" + type + "\"> — " + reason,
          "Only increment, decrement, timeseries and pattern refuse it, and all four for the same reason: their value is decided by the row index, which a list of unknown length leaves undecided. Every other generator repeats, text included.",
          at(gen, "repeat")[0], at(gen, "repeat")[1]);
    }
  }

  /**
   * {@code distinct="true"} — the row's values are drawn without replacement.
   *
   * <p>Four refusals, and each one is a proof rather than a guess. They exist because the
   * alternative in every case is a config that says something and silently gets something else.
   */
  private void checkDistinct(
      TDCParser.SelfClosingElementContext gen,
      Map<String, String> attrs,
      boolean repeats,
      String type) {
    String raw = attrs.get("distinct");
    if (raw == null) {
      return;
    }
    if (!checkBooleanAttr(gen.attr(), "distinct", word -> isBooleanWord(Whitespace.trim(word)))
        || "false".equals(Whitespace.trim(raw))) {
      return;
    }

    // One value cannot repeat itself, so the attribute would be read and then do nothing — the
    // accepted-and-ignored failure this project keeps closing.
    if (!repeats) {
      error("TDC290", "\"distinct\" has no effect without \"repeat\"",
          "distinct= stops one cell holding the same value twice, so there has to be a list. "
              + "Add repeat=\"N\" or repeat=\"A..B\", or drop distinct=.",
          at(gen, "distinct")[0], at(gen, "distinct")[1]);
      return;
    }

    // `percent` is an EXACT quota over the whole run; `distinct` is a guarantee inside one row.
    // Holding both would cost either streaming or the randomness of the sample, so the pair is
    // refused.
    if (attrs.get("percent") != null) {
      error("TDC291", "\"percent\" and \"distinct\" cannot both be on one <gen>",
          "percent= promises exact proportions across the whole run; distinct= trades that "
              + "promise away for a guarantee inside each row, so the two cannot both hold. Drop "
              + "one — or put the proportions on a <mix> or <switch> outside, with repeat= on the "
              + "<gen> inside.",
          at(gen, "percent")[0], at(gen, "percent")[1]);
    }

    // The pool is only knowable up front for the types that carry it in the config. Where it is
    // not — a pack file, a regex — the same refusal fires at run time.
    Integer pool = Checks.distinctPoolSize(type, attrs);
    if (pool == null) {
      return;
    }
    int longest;
    try {
      longest = Repeat.parse(attrs).max();
    } catch (RuntimeException e) {
      return; // A malformed repeat= is already reported as TDC195.
    }
    if (longest > pool) {
      error("TDC292",
          "\"repeat\" asks for up to " + longest + " different values, but the list holds only "
              + pool,
          "With distinct=\"true\" a value cannot be used twice in one cell, so " + longest
              + " of them cannot be found. Lower repeat=, or widen value=.",
          at(gen, "repeat")[0], at(gen, "repeat")[1]);
    }
  }

  /**
   * What may sit inside a {@code <case>}: literal text, one generator, or a nested mix.
   *
   * <p>A nested mix is checked as a nested one — it contributes a value to the column around it
   * and has nowhere of its own to put a flag.
   */
  /** Every attribute on a closed tag, checked against what that tag actually reads. */
  /**
   * Attributes the closed-tag pass must stay quiet about, because a check of their own already
   * refuses them with a code that says more. Listed here rather than added to the tag's
   * attribute set: they are NOT attributes of the tag, they are attributes with a better
   * complaint.
   */
  private static final Set<String> HAS_ITS_OWN_REFUSAL =
      Set.of("mix:repeat", "mix:separator");

  private void checkClosedTagAttrs(
      String tag, List<TDCParser.AttrContext> attrs, int line, int column) {
    Set<String> known = CLOSED_TAG_ATTRIBUTES.get(tag);
    if (known == null) {
      return;
    }
    for (Map.Entry<String, String> attr : attributes(attrs).entrySet()) {
      if (!known.contains(attr.getKey())) {
        int[] where = at(attrs, attr.getKey(), line, column);
        // An attribute with a check of its OWN is not also an unknown one. repeat= on a <mix> has
        // TDC196, which says the useful thing -- a mix picks one BRANCH, so there is no list for
        // repeat= to make -- and this pass reported TDC015 ahead of it. Both were emitted; only
        // the first is read, and the first says "typo", sending someone to look for the correct
        // spelling of an attribute a <mix> is never going to have.
        if (HAS_ITS_OWN_REFUSAL.contains(tag + ":" + attr.getKey())) {
          continue;
        }
        // An attribute written on the wrong TAG has a sentence of its own too, not only one written on a <gen>: `percent=` on a <switch> is not a misspelling, and "Attributes of <switch>: comment, name, on" leaves the reader to work out that shares belong to a <mix>.
        String misplaced = misplaced(tag, attr.getKey());
        errorNear("TDC015", "<" + tag + "> has no \"" + attr.getKey() + "\" attribute",
            misplaced != null
                ? misplaced
                : "Attributes of <" + tag + ">: " + candidates(known) + ".",
            where[0], where[1],
            misplaced != null ? "" : Diagnostic.closestMatch(attr.getKey(), known));
      }
    }
  }

  /**
   * {@code if=} on a {@code <gen>} inside a {@code <case>} — accepted by the grammar, read by
   * nothing.
   *
   * <p>A case body is several parts JOINED into one value, so a condition on one part has no
   * answer to give: if it were false, the part would have to become something, and there is no
   * honest candidate. Nor can the branch carry it: a {@code <mix>} picks its case by share and a
   * {@code <switch>} by key (TDC128). It used to be accepted and ignored, so the value appeared on
   * EVERY row.
   */
  private void checkCaseGenIf(String condition, int[] pos) {
    if (condition == null) {
      return;
    }
    error("TDC269",
        "if= is not read on a <gen> inside a <case>: a case body is several parts joined, so a "
            + "condition on one part has no value to fall back to",
        "Move the <gen> into a <sequence> of its own, above this one, where a false condition "
            + "falls through to the next <gen>, and name it in the case: <data>${{Name}}</data>.",
        pos[0], pos[1]);
  }

  /**
   * A `<gen>` written inside a `<case>`.
   *
   * <p>`anomaly_flag="NAME"` mints a ground-truth column beside a sequence's value. A case body
   * is a CONCATENATION of parts, so a flag written on one part describes that part rather than
   * the row, and there is no honest column to mint. `<mix flag="NAME">` asks the same question
   * where it has an answer. Until this check the attribute was accepted here and did nothing,
   * and the only sign was `${{NAME}}` reaching the data as literal characters.
   */
  private void checkCaseGenFlag(String flag, int[] pos) {
    if (flag == null) {
      return;
    }
    error("TDC246", "anomaly_flag=\"" + Whitespace.trim(flag) + "\" is not read on a <gen> inside a <case>",
        "A case body is several parts joined, so a flag on one part does not describe the row. "
            + "Put flag=\"NAME\" on the <mix> instead, or move the <gen> into a <sequence> of "
            + "its own.",
        pos[0], pos[1]);
  }

  /** What a {@code <case>} holds, in the reference's order — the did-you-mean takes the first. */
  private static final List<String> CASE_CHILDREN = List.of("data", "gen", "mix", "switch");

  /**
   * A {@code <data>} inside a {@code <case>} is a piece of the branch's text and reads no attribute.
   *
   * <p>{@code if=} there printed the text on every row, whatever the condition said, and {@code
   * name=} and {@code type=} made no column.
   */
  private void checkCaseDataAttrs(List<TDCParser.AttrContext> attrs) {
    for (TDCParser.AttrContext attr : attrs) {
      String attrName = attr.attrName.getText();
      if (!List.of("if", "name", "type").contains(attrName)) {
        continue;
      }
      int[] where = at(attrs, attrName, 0, 0);
      error("TDC015",
          "<data> inside <case> does not read \"" + attrName + "\" — it is ignored",
          "Inside a <case> a <data> is a piece of the branch's text, printed on every row the "
              + "branch is taken. For a piece that depends on the row, give it a <sequence> of its "
              + "own and name it here: <data>${{Name}}</data>.",
          where[0], where[1]);
    }
  }

  private void checkCaseBody(TDCParser.OpenCloseElementContext caseEl) {
    for (TDCParser.ElementContext child : caseEl.content().element()) {
      if (child.mapElement() != null) {
        // A known construct in the wrong place: it belongs to the <switch> around the case.
        TDCParser.MapElementContext map = child.mapElement();
        error("TDC013", "<map> is not allowed directly inside <case>",
            PLACEMENT_HINTS.get("map") + " Allowed inside <case>: " + candidates(CASE_CHILDREN)
                + ".",
            map.getStart().getLine(), map.getStart().getCharPositionInLine());
        continue;
      }
      if (child.dataElement() != null) {
        // A `${{Name}}` here reads the row the case is on.
        if (child.dataElement() instanceof TDCParser.DataWithBodyContext data) {
          // Its filters are judged now, as any <data>'s are; only the names wait.
          checkInterpolationFilters(PairedData.restore(data.dataContent().getText()),
              data.getStart().getLine(), data.getStart().getCharPositionInLine());
          checkCaseDataAttrs(data.attr());
          pendingCaseData.add(
              new PendingData(
                  diagnostics.size(),
                  PairedData.restore(data.dataContent().getText()),
                  data.getStart().getLine(),
                  data.getStart().getCharPositionInLine(),
                  namesHere()));
        } else if (child.dataElement() instanceof TDCParser.DataSelfClosedContext empty) {
          checkCaseDataAttrs(empty.attr());
        }
        continue;
      }
      TDCParser.SelfClosingElementContext self = child.selfClosingElement();
      if (self != null && "gen".equals(self.name.getText())) {
        // Judged where it stands, as the reference judges it: a broken generator is reported
        // before anything said about the branches after it.
        checkGen(self, "case");
        continue;
      }
      if (self != null) {
        // A self-closing tag other than <gen> holds nothing a case can use — a <mix/> or a
        // <switch/> has no branches — so it is a child the case does not take.
        errorNear("TDC125", "unknown child of <case>: \"<" + self.name.getText() + ">\"",
            "Allowed inside <case>: " + candidates(CASE_CHILDREN) + ".", line(self), column(self),
            nearTag(self.name.getText(), CASE_CHILDREN));
        continue;
      }
      TDCParser.OpenCloseElementContext open = child.openCloseElement();
      if (open == null) {
        continue;
      }
      if ("mix".equals(open.name.getText())) {
        checkMix(open, false);
        continue;
      }
      if ("switch".equals(open.name.getText())) {
        // A `<switch>` inside a `<case>` looks its subject up over the rows of that branch. Held
        // to every rule the env-level form is, except that it has no name.
        checkSwitch(open, false);
        continue;
      }
      if ("gen".equals(open.name.getText())) {
        // The same generator in the other punctuation; its body takes a <data> and nothing else.
        checkChildren(open.content(), "gen", GEN_CHILDREN, "TDC010", GEN_CHILDREN, false);
        checkGen(selfClosingView(open), "case");
        continue;
      }
      errorNear("TDC125", "unknown child of <case>: \"<" + open.name.getText() + ">\"",
          "Allowed inside <case>: " + candidates(CASE_CHILDREN) + ".", line(open), column(open),
          nearTag(open.name.getText(), CASE_CHILDREN));
    }
  }

  /**
   * A percent mask, checked against how many things it is dividing.
   *
   * <p>Three different mistakes get three different codes, because they call for three different
   * fixes: the wrong number of entries, an entry that is not a share, and shares that do not add
   * up.
   *
   * @param codes the codes for length, number and sum, in that order — {@code <gen>},
   *     {@code <mix>} and {@code <switch>} each have their own trio.
   */
  private void checkPercentMask(
      String mask, int valueCount, String[] codes, int line, int column) {
    if (mask == null) {
      return;
    }
    try {
      PercentMask.expand(mask, valueCount);
    } catch (PercentMask.MaskException e) {
      String code =
          switch (e.kind()) {
            case LENGTH -> codes[0];
            case NUMBER -> codes[1];
            case SUM -> codes[2];
          };
      // The sentence follows the CODE, not the kind of mask error: a `<mix>` percent mask is checked against its <case> children and a number's against its value list, so "filled positions split the remaining percent" answers the second question only.
      String hint =
          "TDC121".equals(code)
              ? "The mix percent mask must have no more entries than there are <case> children."
              : "TDC051".equals(code)
                  ? "Percent masks may be shorter than value only when missing positions can be"
                      + " inferred. They may never be longer than value."
                  : "Filled positions must be non-negative numbers. Empty positions split the "
                      + "remaining percent equally.";
      error(code, e.getMessage(), hint, line, column);
    } catch (RuntimeException e) {
      error(codes[2], e.getMessage(), "", line, column);
    }
  }

  /** {@code case=} and {@code order=} take one of a short list, and nothing else. */
  private void checkCaseAndOrder(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    String transform = attrs.get("case");
    if (transform != null
        && !io.github.nickliapin.tdc.format.Transforms.isCaseTransform(transform)) {
      error("TDC190", "unknown case \"" + transform + "\"",
          "Supported: "
              + String.join(", ", io.github.nickliapin.tdc.format.Transforms.CASE_TRANSFORMS)
              + ".",
          at(gen, "case")[0], at(gen, "case")[1]);
    }
    String order = attrs.get("order");
    if (order != null && !"random".equals(order) && !"sequential".equals(order)) {
      error("TDC191", "unknown order \"" + order + "\"",
          "Supported: random (default), sequential.",
          at(gen, "order")[0], at(gen, "order")[1]);
    }
    if ("sequential".equals(order)) {
      checkBooleanAttr(gen.attr(), "cycle", Validator::isBooleanWord);
    }
  }

  /**
   * A {@code <map>} body: one {@code KEY:VALUE} per row.
   *
   * <p>Entries are separated by commas, and a row with no colon is not a mapping — it would
   * otherwise become a key with no value, silently absent from the table the switch reads. A
   * warning rather than an error: the rest of the table still works, and the run is worth
   * finishing.
   */
  /**
   * A {@code <map>} body: {@code KEY:VALUE} rows separated by commas. Returns how many rows parsed.
   *
   * <p>A key the subject never produces is the {@code <map>} half of the question
   * {@code <case is="…">} answers: that entry is never used.
   */
  private int checkMapRows(TDCParser.MapElementContext element, List<String> subjectValues) {
    if (!(element instanceof TDCParser.MapWithBodyContext body)) {
      return 0;
    }
    int line = body.getStart().getLine();
    int column = body.getStart().getCharPositionInLine();
    int entries = 0;
    for (String row : body.mapContent().getText().split(",", -1)) {
      String trimmed = Whitespace.trim(row);
      if (trimmed.isEmpty()) {
        continue;
      }
      if (!trimmed.contains(":")) {
        warn("TDC136", "malformed <map> row \"" + trimmed + "\" — expected KEY:VALUE",
            "Each entry is KEY:VALUE, entries separated by commas, multi-key via \"|\" "
                + "(US|CA:USD).",
            line, column);
        continue;
      }
      entries++;
      if (subjectValues == null || subjectValues.isEmpty()) {
        continue;
      }
      for (String key : trimmed.substring(0, trimmed.indexOf(':')).split("\\|", -1)) {
        String k = Whitespace.trim(key);
        if (k.isEmpty() || subjectValues.contains(k)) {
          continue;
        }
        warn("TDC216",
            "<map> key \"" + k + "\" is not a value the subject produces — this entry is never used",
            "The subject produces: " + String.join(", ", new java.util.TreeSet<>(subjectValues))
                + ".",
            line, column);
      }
    }
    return entries;
  }

  /**
   * A {@code <case is="…">} key the subject never produces — a warning, since a config may narrow
   * a list on purpose. A comma where the separator is {@code |} gets words of its own: every other
   * list in the language is comma-separated, so the guess is a reasonable one and every row falls
   * through to {@code <default>} in silence.
   */
  private void caseKeysReachable(String raw, List<String> subjectValues, int[] where) {
    if (subjectValues == null || subjectValues.isEmpty()) {
      return;
    }
    String sorted = String.join(", ", new java.util.TreeSet<>(subjectValues));
    for (String piece : raw.split("\\|", -1)) {
      String key = Whitespace.trim(piece);
      if (key.isEmpty() || subjectValues.contains(key)) {
        continue;
      }
      List<String> commaParts = new ArrayList<>();
      for (String part : key.split(",", -1)) {
        if (!Whitespace.trim(part).isEmpty()) {
          commaParts.add(Whitespace.trim(part));
        }
      }
      boolean commaWouldMatch = commaParts.size() > 1 && subjectValues.containsAll(commaParts);
      String message = commaWouldMatch
          ? "is=\"" + key + "\" separates its keys with a comma, and <case> separates them with "
              + "\"|\" — this branch matches no row"
          : "is=\"" + key + "\" is not a value the subject produces — this branch matches no row";
      diagnostics.add(
          Diagnostic.warning("TDC216", message, "The subject produces: " + sorted + ".",
                  where[0], where[1])
              .suggesting(commaWouldMatch
                  ? "did you mean is=\"" + String.join("|", commaParts) + "\"?"
                  : ""));
    }
  }


  /**
   * {@code type=} on a {@code <data>}: parsable, and on a piece that is actually a column.
   *
   * <p>A type on an unnamed {@code <data>} is a request that does nothing — only a named one
   * becomes a column, so the declaration would be quietly dropped.
   */
  private void checkDataType(TDCParser.DataWithBodyContext body, int line, int column) {
    Map<String, String> attrs = attributes(body.attr());
    String rawType = attrs.get("type");
    if (rawType == null) {
      return;
    }
    int[] where = at(body.attr(), "type", line, column);
    // The type itself first, as the reference reads it: a type nothing can parse is the harder
    // mistake, and it is one whether or not the <data> has a name.
    try {
      io.github.nickliapin.tdc.output.ColumnType.parseOutput(rawType);
    } catch (RuntimeException e) {
      error("TDC194", e.getMessage(),
          "Supported: bool, int32, int64, double, string, date, timestamp, decimal(p,s), uuid, json — plus |null, and []T for a list (e.g. []int64, []string|null).",
          where[0], where[1]);
      return;
    }
    String name = attrs.get("name");
    if (name == null || Whitespace.trim(name).isEmpty()) {
      error("TDC194", "type=\"" + rawType + "\" has no name — only a named <data> becomes a column",
          "Add name=\"…\" to export this as a typed column, or drop type=.", where[0], where[1]);
    }
  }

  /** How many entries a comma-separated attribute holds. */
  private static int splitCount(String value) {
    return value.split(",", -1).length;
  }

  private void checkWeight(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String type) {
    String weight = attrs.get("weight");
    if (weight == null || Whitespace.trim(weight).isEmpty()) {
      return;
    }
    if (!"file".equals(type)) {
      error("TDC211", "\"weight\" applies to <gen type=\"file\">, not type=\"" + (type == null ? "" : type) + "\"",
          "For inline values the equivalent is percent=. weight= reads the shares from a CSV column.", at(gen, "weight")[0], at(gen, "weight")[1]);
      return;
    }
    if (attrs.get("column") == null || Whitespace.trim(attrs.get("column")).isEmpty()) {
      error("TDC212", "\"weight\" needs \"column\" — the weights live in a second CSV column",
          "Name both: column=\"name\" weight=\"count\".", at(gen, "weight")[0], at(gen, "weight")[1]);
    }
    if (attrs.get("order") != null) {
      error("TDC213", "\"weight\" cannot be combined with \"order\" — that walks rows by position, not by share",
          "Drop one of them.", at(gen, "weight")[0], at(gen, "weight")[1]);
    }
  }

  // ── block ────────────────────────────────────────────────────────────────────────────────

  /**
   * The lines and groups of every fixture, checked as a block's are.
   *
   * <p>Nothing did that before, in any of the five. A {@code ${{Missing}}} in a header was printed
   * as written, a condition that does not parse passed {@code check}, and a name a condition
   * misspelt read as a word. Run after {@code <env>}, so every sequence a fixture may name is
   * declared.
   */
  private void checkFixtures(TDCParser.OpenCloseElementContext env) {
    if (env.content() == null) {
      return;
    }
    for (TDCParser.ElementContext child : env.content().element()) {
      TDCParser.OpenCloseElementContext fixture = child.openCloseElement();
      if (fixture != null && FIXTURE_TAG_NAMES.contains(fixture.name.getText())) {
        checkItems(fixture, fixture.name.getText(), OutputScope.FIXTURE);
      }
    }
  }

  private void checkBlock(TDCParser.OpenCloseElementContext block) {
    checkItems(block, "block", OutputScope.TOP);
  }

  /**
   * What the groups around a line publish: names, the lists they walk, and whether any walks.
   *
   * <p>A {@code <group each="Depts">} puts its element in scope for every line inside it, nested
   * groups included, so {@code ${{Depts.name}}} and {@code if="Doctors.dept.id == Depts.id"} are
   * names there.
   */
  private record OutputScope(
      Set<String> names, List<String> walked, boolean each, boolean fixture) {
    static final OutputScope TOP = new OutputScope(Set.of(), List.of(), false, false);

    /**
     * Inside a fixture. Its structure is checked during the {@code <env>} walk; here only what the
     * lines SAY is checked, once every sequence is declared.
     */
    static final OutputScope FIXTURE = new OutputScope(Set.of(), List.of(), false, true);
  }

  /** The {@code <line>}s and {@code <group>}s of a block or a group; anything else is misplaced. */
  private void checkItems(
      TDCParser.OpenCloseElementContext container, String parent, OutputScope scope) {
    // These two were missed when the other containers were closed: an invented tag in
    // either passed in silence while the same tag one level up did not.
    if (!scope.fixture()) {
      checkChildren(container.content(), parent, BLOCK_CHILDREN, "TDC013", BLOCK_CHILDREN);
    }
    if (container.content() == null) {
      return;
    }
    for (TDCParser.ElementContext child : container.content().element()) {
      TDCParser.OpenCloseElementContext open = child.openCloseElement();
      if (open != null && "line".equals(open.name.getText())) {
        // A line's children are judged one by one inside checkLine, after its own each= and if=,
        // in the order they are written — as the reference walks them.
        checkLine(open, scope);
      } else if (open != null && "group".equals(open.name.getText())) {
        checkGroup(open, scope);
      }
    }
  }

  /**
   * {@code <group each="…" if="…">} — several lines as one unit.
   *
   * <p>Its {@code each=} is checked as a line's is (TDC206, TDC207). Its {@code if=} reads the
   * scope around it and the element it walks, but not its own positions, which count the elements
   * that {@code if=} keeps. And no typed column may sit anywhere inside: a group repeats its lines
   * or drops them as a whole, and a column has one cell per record either way (TDC209).
   */
  private void checkGroup(TDCParser.OpenCloseElementContext group, OutputScope scope) {
    String each = attributes(group.attr()).get("each");
    String eachName = each == null ? "" : Whitespace.trim(each);
    if (each != null) {
      checkEachAttr(group, eachName);
    }
    String condition = attributes(group.attr()).get("if");
    if (condition != null) {
      int[] where = at(group.attr(), "if", line(group), column(group));
      checkIfExpression(condition, where[0], where[1]);
      Set<String> published = new LinkedHashSet<>(scope.names());
      published.addAll(eachNames(eachName, true));
      deferLineExpression(
          condition, where[0], where[1], scope.each() || each != null, published,
          ownPositions(eachName, scope));
    }
    String column = firstNamedData(group);
    if (column != null) {
      error("TDC209", "a named <data name=\"" + column + "\"> cannot sit inside a <group>",
          "A group prints its lines several times or drops them all, and a typed column has one "
              + "cell per record either way. Keep typed columns on lines outside the group.",
          line(group), column(group));
    }
    Set<String> names = new LinkedHashSet<>(scope.names());
    names.addAll(eachNames(eachName, false));
    List<String> walked = new ArrayList<>(scope.walked());
    if (!eachName.isEmpty()) {
      walked.add(eachName);
    }
    checkItems(
        group, "group", new OutputScope(names, walked, scope.each() || each != null, scope.fixture()));
  }

  /** The first {@code <data name="…">} anywhere inside, or null. */
  private static String firstNamedData(TDCParser.OpenCloseElementContext container) {
    if (container.content() == null) {
      return null;
    }
    for (TDCParser.ElementContext child : container.content().element()) {
      TDCParser.DataElementContext data = child.dataElement();
      if (data instanceof TDCParser.DataWithBodyContext body) {
        String name = Whitespace.trim(attributes(body.attr()).getOrDefault("name", ""));
        if (!name.isEmpty()) {
          return name;
        }
        continue;
      }
      if (data instanceof TDCParser.DataSelfClosedContext self) {
        String name = Whitespace.trim(attributes(self.attr()).getOrDefault("name", ""));
        if (!name.isEmpty()) {
          return name;
        }
        continue;
      }
      TDCParser.OpenCloseElementContext inner = child.openCloseElement();
      if (inner != null) {
        String found = firstNamedData(inner);
        if (found != null) {
          return found;
        }
      }
    }
    return null;
  }

  /**
   * A {@code <line>} holds text, and only text.
   *
   * <p>The block describes the shape of the output, not where values come from. A generator
   * placed here would produce a value nothing else could reference, and a construct like a
   * switch would be building a column in the middle of a layout.
   */
  /** {@code each=} on a line or a group: it has to name a list or a pool. */
  private void checkEachAttr(TDCParser.OpenCloseElementContext element, String eachName) {
    int[] eachAt = at(element, "each");
    if (eachName.isEmpty()) {
      error("TDC206", "each=\"\" names no sequence",
          "Point it at a repeating sequence, <line each=\"Orders\">, or at a pool, "
              + "<line each=\"Doctors\">.",
          eachAt[0], eachAt[1]);
    } else if (!declaredNames.contains(eachName) && !poolFields.containsKey(eachName)) {
      // Nothing by that name: the line would print nothing at all, and an empty child table is
      // the quietest way a config can be wrong.
      error("TDC206", "each=\"" + eachName + "\" — no sequence or pool with that name",
          "The name must match a repeating <sequence name=\"…\"> declared in <env>, or a "
              + "<pool name=\"…\">.",
          eachAt[0], eachAt[1]);
    } else if (declaredNames.contains(eachName) && !repeatingNames.contains(eachName)) {
      // Walking a scalar would emit one line and look like it worked, which is the kind of
      // near-miss that survives review.
      error("TDC207", "each=\"" + eachName + "\" — that sequence holds one value, not a list",
          "Add repeat= to its <gen>, e.g. <gen … repeat=\"1..5\"/>, or drop each=.",
          eachAt[0], eachAt[1]);
    } else {
      // A typed column is collected once per record, and an each= line emits several — a
      // list's elements or a pool's records alike. The two cannot both be true, so the column
      // would silently take whichever came last.
      for (TDCParser.ElementContext child : element.content().element()) {
        TDCParser.DataElementContext data = child.dataElement();
        if (!(data instanceof TDCParser.DataWithBodyContext body)) {
          continue;
        }
        String columnName = attributes(body.attr()).get("name");
        if (columnName != null && !Whitespace.trim(columnName).isEmpty()) {
          error("TDC209",
              "a named <data name=\"" + columnName + "\"> cannot sit inside an each= line",
              "Typed columns are collected once per card. For columnar output keep the list as "
                  + "a list column (type=\"[]…\"); each= is for text and SQL.",
              eachAt[0], eachAt[1]);
          break;
        }
      }
    }
  }

  private void checkLine(TDCParser.OpenCloseElementContext line, OutputScope scope) {
    // `if=` sits on the <line> as well as on each <data> inside it, and an unparsable one has to
    // be caught in both places or a whole line silently never renders.
    // `_item` and `_item_id` exist only while a line walks a list, and both the line's own
    // condition and every <data> inside it may name them.
    String each = attributes(line.attr()).get("each");
    String eachName = each == null ? "" : Whitespace.trim(each);
    boolean walksAList = each != null || scope.each();
    // What a walked pool or list publishes: every <data> may read the positions, and the line's
    // own if= may not, because the positions count the lines that if= lets through. The groups
    // around the line add what THEY walk.
    Set<String> names = new LinkedHashSet<>(scope.names());
    names.addAll(eachNames(eachName, false));
    if (walksAList) {
      names.add("_item");
      names.add("_item_id");
    }
    List<String> walked = new ArrayList<>(scope.walked());
    if (!eachName.isEmpty()) {
      walked.add(eachName);
    }
    // The reference's order: the line's each=, its if=, then its children as they are written.
    if (each != null) {
      checkEachAttr(line, eachName);
    }
    String lineCondition = attributes(line.attr()).get("if");
    if (lineCondition != null) {
      int[] where = at(line.attr(), "if", line(line), column(line));
      checkIfExpression(lineCondition, where[0], where[1]);
      Set<String> published = new LinkedHashSet<>(scope.names());
      published.addAll(eachNames(eachName, true));
      deferLineExpression(
          lineCondition, where[0], where[1], walksAList, published, ownPositions(eachName, scope));
      // The same rule one level up: a conditional <line> holding a typed column. The column is
      // collected once per card either way, so the condition is dropped. Said once, for the
      // first such column.
      String lineColumn = firstLineColumn(line);
      if (lineColumn != null) {
        error("TDC209",
            "<line if=\"\u2026\"> holds the typed column <data name=\"" + lineColumn
                + "\">, so the condition cannot be honoured",
            "A column has one cell per card, collected whether or not the line was rendered "
                + "\u2014 the condition would be dropped and the typed file would "
                + "disagree with the text one. Put the condition on the sequence "
                + "instead (<gen if=\u2026>) and declare the column nullable: an empty "
                + "cell in a nullable column is a NULL.",
            where[0], where[1]);
      }
    }

    for (TDCParser.ElementContext child : line.content().element()) {
      if (scope.fixture() && child.dataElement() == null) {
        continue; // a fixture's structure is checked during the <env> walk
      }
      if (child.dataElement() == null) {
        lineChild(child);
        continue;
      }
      TDCParser.DataElementContext data = child.dataElement();
      if (data instanceof TDCParser.DataWithBodyContext body) {
        // In the reference's order: what the text's filters say, then the data's own
        // attributes, then the names it prints.
        // The <data> element, not the <line> around it: several <data> pieces can share a
        // line, and pointing at the line would name the wrong one whenever they do.
        String text = PairedData.restore(body.dataContent().getText());
        int dataLine = body.getStart().getLine();
        int dataColumn = body.getStart().getCharPositionInLine();
        checkInterpolationFilters(text, dataLine, dataColumn);
        checkDataType(body, line(line), column(line));
        String condition = attributes(body.attr()).get("if");
        if (condition != null) {
          int[] where = at(body.attr(), "if", line(line), column(line));
          // A named <data> declares a typed output COLUMN, and a column has one cell per card —
          // the columnar writer collects it whether or not the line was rendered, so the
          // condition was dropped and the typed file disagreed with the text rendering.
          String columnName = Whitespace.trim(attributes(body.attr()).getOrDefault("name", ""));
          if (!columnName.isEmpty()) {
            error("TDC209",
                "<data name=\"" + columnName + "\"> declares a typed column, so its if= cannot "
                    + "be honoured",
                "A column has one cell per card, collected whether or not the line was rendered "
                  + "\u2014 the condition would be dropped and the typed file would "
                  + "disagree with the text one. Put the condition on the sequence "
                  + "instead (<gen if=\u2026>) and declare the column nullable: an empty "
                  + "cell in a nullable column is a NULL.",
                where[0], where[1]);
          }
          checkIfExpression(condition, where[0], where[1]);
          deferLineExpression(condition, where[0], where[1], walksAList, names, Set.of());
        }
        for (String[] found : JsonLists.check(text, listSeparators, walked)) {
          warn("TDC312", found[0], found[1], dataLine, dataColumn);
        }
        lineNames = names;
        try {
          checkInterpolationNames(text, dataLine, dataColumn);
        } finally {
          lineNames = Set.of();
        }
        checkRowPoolListRefs(text, walked, dataLine, dataColumn);
      }
    }
  }

  /**
   * One child of a {@code <line>} that is not a {@code <data>}: a generator or a data-producing
   * construct belongs in {@code <env>}, and anything else is misplaced — however it is punctuated.
   */
  private void lineChild(TDCParser.ElementContext child) {
    TDCParser.SelfClosingElementContext self = child.selfClosingElement();
    TDCParser.OpenCloseElementContext open = child.openCloseElement();
    org.antlr.v4.runtime.ParserRuleContext node = self != null ? self : open;
    String tag = self != null ? self.name.getText() : open != null ? open.name.getText() : null;
    if ("gen".equals(tag)) {
      error("TDC131", "a <gen> is not allowed inside <line> — the output block is for formatting only",
          "Declare a named <sequence> in <env> and reference it here with ${{Name}}. See"
              + " https://nickliapin.github.io/tdcv2/docs/core-concepts/sequences",
          node.getStart().getLine(), node.getStart().getCharPositionInLine());
    } else if ("mix".equals(tag) || "switch".equals(tag)) {
      // Distribution (<mix>) and lookup (<switch>) produce data: they belong in <env>.
      error("TDC132",
          "a <" + tag + "> is not allowed inside <line> — the output block is for formatting only",
          "Declare it in <env> and reference it here with ${{Name}}. See https://nickliapin.github.io/tdcv2/docs/constructs/mix",
          node.getStart().getLine(), node.getStart().getCharPositionInLine());
    } else {
      // <case>, <map>, <default> or an invented tag: misplaced.
      checkChild(child, "line", Set.of(), "TDC013", LINE_CHILDREN, null);
    }
  }

  /** The name of the first {@code <data name="…">} directly inside a line, or null. */
  private static String firstLineColumn(TDCParser.OpenCloseElementContext line) {
    for (TDCParser.ElementContext child : line.content().element()) {
      TDCParser.DataElementContext data = child.dataElement();
      List<TDCParser.AttrContext> attrs =
          data instanceof TDCParser.DataWithBodyContext body
              ? body.attr()
              : data instanceof TDCParser.DataSelfClosedContext closed ? closed.attr() : null;
      if (attrs == null) {
        continue;
      }
      String name = Whitespace.trim(attributes(attrs).getOrDefault("name", ""));
      if (!name.isEmpty()) {
        return name;
      }
    }
    return null;
  }

  /**
   * The names an {@code each} line may read besides the run's own.
   *
   * <p>The walked name's positions ({@code Doctors._last}) and — walking a pool — every field of
   * its records. The line's own {@code if=} gets the fields without the positions, which count
   * the lines that {@code if=} lets through and so cannot be what decides them. {@code _item} and
   * {@code _item_id} are not here: the {@code each} flag of a deferred condition admits them.
   */
  private Set<String> eachNames(String eachName, boolean forIf) {
    Set<String> names = new LinkedHashSet<>();
    if (eachName.isEmpty()) {
      return names;
    }
    if (!forIf) {
      names.addAll(positionNames(eachName));
    }
    if (!declaredNames.contains(eachName)) {
      for (String field : poolFields.getOrDefault(eachName, List.of())) {
        names.add(eachName + "." + field);
      }
    }
    return names;
  }

  /**
   * The names {@code ${{…}}} prints, each checked against what exists — the second half of a
   * {@code <data>}'s check, after its filters, as the reference orders the two.
   *
   * <p>A name nobody declared is printed literally, so a typo reaches the output looking like
   * data.
   */
  private void checkInterpolationNames(String text, int line, int column) {
    if (customInject) {
      return;
    }
    java.util.regex.Matcher m = INTERPOLATION.matcher(text);
    while (m.find()) {
      String[] parts = m.group(1).split("\\|", -1);
      String name = Whitespace.trim(parts[0]);
      if (poolReferences.contains(name)) {
        // A reference draws a whole MEMBER, so it has no single value to print. Without this it
        // reached the output as literal text: a name that exists, resolves to nothing, and says
        // nothing.
        // In declaration order, as the reference lists them.
        List<String> fields = fieldsOf(name, List.of());
        List<String> shown = new ArrayList<>();
        for (String field : fields) {
          shown.add("${{" + name + "." + field + "}}");
        }
        error("TDC229",
            "\"" + name + "\" draws a whole member from a pool — it has no value of its own to print",
            fields.isEmpty()
                ? "Read one of its fields: ${{" + name + ".field}}."
                : "Read a field: " + String.join(", ", shown) + ".",
            line, column);
        continue;
      }
      if (!name.isEmpty()
          && !declaredNames.contains(name)
          && !lineNames.contains(name)
          && !Checks.isRowBuiltin(name)) {
        // A dot with a KNOWN root is a field mistake, and saying so beats repeating the whole
        // reference back: the reader already knows the sequence exists. Collapsed into "is not a
        // declared sequence", the message sent someone to <env> to declare a `P` that is declared
        // right there — and the field name is the likelier typo of the two, because a sequence
        // name is written once in <env> while field names are invented as you go.
        //
        // `declaredNames` is a LinkedHashSet, so the fields come out in DECLARATION order, the
        // way the config writes them and the way the reference lists them.
        int dot = name.indexOf('.');
        String root = dot < 0 ? name : name.substring(0, dot);
        if (dot >= 0 && (declaredNames.contains(root) || Checks.isRowBuiltin(root))) {
          String prefix = root + ".";
          List<String> fields = new ArrayList<>();
          for (String declared : declaredNames) {
            if (declared.startsWith(prefix)) {
              fields.add(declared.substring(prefix.length()));
            }
          }
          if (fields.isEmpty()) {
            error("TDC193",
                "\"" + name + "\" — \"" + root + "\" has no fields, so this would be printed"
                    + " literally",
                "Reference it as ${{" + root + "}}. Only a compound or composed <sequence> has"
                    + " fields to address after a dot — a <mix>, a <switch> and a built-in have"
                    + " none.",
                line, column);
          } else {
            String nearField = Diagnostic.closestMatch(name.substring(dot + 1), fields);
            errorNear("TDC193",
                "\"" + name + "\" is not a field of \"" + root + "\" — it would be printed"
                    + " literally",
                "Fields of \"" + root + "\": " + String.join(", ", fields) + ".",
                line, column, nearField.isEmpty() ? "" : root + "." + nearField);
          }
        } else {
          // The name nearest the ROOT, among everything this line may print.
          List<String> known = new ArrayList<>(declaredNames);
          known.addAll(BUILTIN_ORDER);
          known.addAll(lineNames);
          errorNear("TDC193",
              "\"" + name + "\" is not a declared sequence — it would be printed literally",
              "Declare it in <env>, or set a different inject= pattern if you really want the"
                  + " text ${{…}} in the output.",
              line, column, Diagnostic.closestMatch(root, known));
        }
      }
    }
  }

  /**
   * The filters of every {@code ${{name | filter | …}}} in a text, in order. An unknown filter is
   * simply ignored by the renderer, so the value comes out unformatted and correct enough to pass
   * a glance.
   */
  private void checkInterpolationFilters(String text, int line, int column) {
    if (customInject) {
      return;
    }
    java.util.regex.Matcher m = INTERPOLATION.matcher(text);
    while (m.find()) {
      for (String filter : io.github.nickliapin.tdc.format.Interpolate.filterTexts(m.group(1))) {
        int colon = filter.indexOf(':');
        String kind = (colon < 0 ? filter : filter.substring(0, colon)).trim();
        String arg = colon < 0 ? null : filter.substring(colon + 1);

        // A mask with no pattern has nothing to keep, and the engine answered that literally:
        // it returned the empty string and the column came out blank. Every other bare filter
        // is a whole transform on its own, so this one reads like them and is not.
        if ("mask".equals(kind) && (arg == null || Whitespace.trim(arg).isEmpty())) {
          error("TDC256", "the \"mask\" filter needs a pattern — ${{X|mask}} empties the column",
              "Write the pattern after a colon: ${{X|mask:xxx-xx}}. `x` keeps a character, `w` "
                  + "keeps a whole word, `*` hides one — see the masks guide.",
              line, column);
          continue;
        }
        // The same parse the mask= attribute gets. Written as a filter it reached the renderer
        // unchecked.
        if ("mask".equals(kind)) {
          try {
            io.github.nickliapin.tdc.format.Mask.check(arg);
          } catch (RuntimeException e) {
            error("TDC199", e.getMessage(),
                "Indices are 0-based; ranges use \"..\", e.g. mask:x[0..3] or mask:w[-1], w[0].",
                line, column);
          }
          continue;
        }
        if (!kind.isEmpty() && !Checks.isKnownFilter(kind)) {
          error("TDC192", "unknown interpolation filter \"" + kind + "\"",
              "Supported: " + String.join(", ", io.github.nickliapin.tdc.format.Transforms.FILTER_NAMES) + ".",
              line, column);
          continue;
        }
        // The name is known. Now the part after the colon, which reached the renderer unread
        // until TDC273/TDC274/TDC275.
        checkFilterArg(kind, arg, line, column);
      }
    }
  }

  /** Filters whose whole job is the transform; an argument reaches nothing. */
  private static final String[] NO_ARGUMENT_FILTERS =
      {"trim", "sql", "upper", "lower", "capitalize", "title"};

  /** {@code -3}, {@code 0}, {@code 12} — nothing else. */
  private static Long wholeNumber(String text) {
    String t = Whitespace.trim(text);
    String body = t.startsWith("-") ? t.substring(1) : t;
    if (body.isEmpty()) {
      return null;
    }
    for (int i = 0; i < body.length(); i++) {
      char ch = body.charAt(i);
      if (ch < '0' || ch > '9') {
        return null;
      }
    }
    try {
      return Long.valueOf(t);
    } catch (NumberFormatException e) {
      return null;
    }
  }

  /**
   * The ARGUMENT of an interpolation filter — the part after the colon.
   *
   * <p>The filter NAME has been checked since TDC192, and a mask pattern since TDC199/TDC256.
   * The argument of every other filter reached the renderer unread, and the renderer is lenient
   * by design: {@code applyGroup} returns the value untouched when the size is not a usable
   * number, {@code applyCompact} when the base is outside 2..36. That leniency is right at
   * render time — one bad row must not abort a million-row run — but it means the config says
   * one thing and the output does another, with nothing said anywhere.
   *
   * <p>Not refused, deliberately: {@code group} and {@code compact} with no argument (both have
   * a documented default), {@code csv:;} (the delimiter is accepted and ignored on purpose), and
   * a negative {@code slice} index. Only a from/to pair of the SAME sign can be proven empty;
   * with mixed signs the answer depends on the value's length, and a refusal has to be a proof.
   */
  private void checkFilterArg(String kind, String arg, int line, int column) {
    // A list is split without its spaces, so `json: ` is as empty as `json:`.
    if ("json".equals(kind) && arg != null && Whitespace.trim(arg).isEmpty()) {
      error("TDC273", "the \"json\" filter has a colon and no separator after it",
          "Write ${{X|json}} for one value — a quoted string, or null when empty — and "
              + "${{X|json:;}} for a list joined with \";\", which comes out as a JSON array.",
          line, column);
      return;
    }
    for (String name : NO_ARGUMENT_FILTERS) {
      if (name.equals(kind)) {
        if (arg != null) {
          error("TDC274",
              "the \"" + kind + "\" filter takes no argument — \":" + arg
                  + "\" is read by nothing",
              "Write ${{X|" + kind + "}}. Chain filters with more pipes instead: ${{X|trim|"
                  + kind + "}}.",
              line, column);
        }
        return;
      }
    }
    if ("replace".equals(kind) && (arg == null || arg.isEmpty() || arg.charAt(0) == ',')) {
      error("TDC275",
          "the \"replace\" filter needs something to look for — ${{X|replace}} changes nothing",
          "Write both parts: ${{X|replace:from,to}}. Leave the second empty to delete: "
              + "${{X|replace:-,}}.",
          line, column);
      return;
    }
    if ("slice".equals(kind)) {
      if (arg == null || Whitespace.trim(arg).isEmpty()) {
        error("TDC273",
            "the \"slice\" filter needs a start index — ${{X|slice}} keeps the whole value",
            "Write ${{X|slice:0,4}} for the first four characters, or ${{X|slice:-3}} for the "
                + "last three. Indices are 0-based and the end is exclusive.",
            line, column);
        return;
      }
      String[] parts = arg.split(",", -1);
      Long start = wholeNumber(parts[0]);
      String rawTo = parts.length > 1 ? parts[1] : null;
      boolean hasTo = rawTo != null && !Whitespace.trim(rawTo).isEmpty();
      Long end = hasTo ? wholeNumber(rawTo) : null;
      if (start == null || (hasTo && end == null)) {
        error("TDC273",
            "\"slice:" + arg + "\" is not a pair of indices — the value comes out unsliced",
            "Indices are whole numbers, 0-based, end exclusive: ${{X|slice:0,4}}. A negative "
                + "index counts from the end: ${{X|slice:-3}}.",
            line, column);
        return;
      }
      // Same sign, so the ORDER is decidable without knowing the value's length.
      if (end != null && (start >= 0) == (end >= 0) && start > end) {
        error("TDC273",
            "\"slice:" + arg + "\" ends before it starts — the column comes out empty",
            "Swap them: ${{X|slice:" + end + "," + start + "}}. The end is exclusive, so 0,4 is "
                + "four characters.",
            line, column);
      }
      return;
    }
    if ("group".equals(kind) && arg != null && !arg.isEmpty()) {
      Long size = wholeNumber(arg.split(",", -1)[0]);
      if (size == null || size <= 0) {
        error("TDC273",
            "\"group:" + arg + "\" is not a group size — the value comes out ungrouped",
            "The size is a whole number above zero, counted from the RIGHT: ${{X|group:3}} "
                + "\u2192 1 234 567. A separator follows it: ${{X|group:4,-}}.",
            line, column);
      }
      return;
    }
    if ("compact".equals(kind) && arg != null && !arg.isEmpty()) {
      Long radix = wholeNumber(arg);
      if (radix == null || radix < 2 || radix > 36) {
        error("TDC273",
            "\"compact:" + arg + "\" is not a base between 2 and 36 — the number comes out "
                + "unchanged",
            "The base is a whole number from 2 to 36; 36 is the default and the shortest. "
                + "Base 1 has no digits to write with, and there are only 36 letters and digits.",
            line, column);
      }
    }
  }

  /**
   * The names an {@code if=} expression uses, checked against what exists.
   *
   * <p>An identifier that names no sequence is not an error by itself — it is how a bare word
   * works: {@code if="Gender == Male"} compares against the literal {@code Male}, and the
   * documentation is written that way throughout. What decides is WHERE the identifier sits:
   *
   * <ul>
   *   <li>the whole condition ({@code if="Ready"}, {@code if="!Ready"}) — a name. An unknown one
   *       is its own name as a string, which is never empty, so the branch fires on every row.
   *   <li>the left of a comparison, and anything arithmetic — a name. An unknown one equals
   *       nothing, so the branch fires on no row.
   *   <li>the right of a comparison — left alone. {@code A == B} is a value comparison when B is
   *       declared and a bare word when it is not, and both are meant.
   * </ul>
   *
   * <p>A dot is read the same two ways the engine reads it: {@code Person.FirstName} is a field of
   * a compound, {@code Gender.Male} asks whether Gender came out {@code Male}. So the root must
   * always exist, and the tail is checked only where the root is a compound.
   */
  private void checkExpressionNames(String expression, boolean each, ExprReads.Site site) {
    io.github.nickliapin.tdc.expr.Expr parsed;
    try {
      parsed = io.github.nickliapin.tdc.expr.Expr.parse(expression);
    } catch (RuntimeException e) {
      return; // Already reported as TDC100; there is no tree to walk.
    }
    toldNotBuilt.clear();
    // What the place itself provides: a line's own names, `_value` in a missing_when.
    Set<String> provided = new LinkedHashSet<>(expressionExtra);
    if (each) {
      provided.addAll(List.of("_item", "_item_id"));
    }
    if (expressionBuiltin != null) {
      provided.add(expressionBuiltin);
    }
    walkExpressionNames(parsed, new ConditionSite(each, provided, site), true, null);
  }

  /** A condition being read: where its complaints go, and the names its place gives it. */
  private record ConditionSite(boolean each, Set<String> provided, ExprReads.Site site) {}

  /**
   * {@code asName} says whether an identifier here is a reference or a bare word; {@code beside} is
   * the column a word is compared with.
   */
  private void walkExpressionNames(
      io.github.nickliapin.tdc.expr.Expr node, ConditionSite place, boolean asName, String beside) {
    ExprReads.Read read = ExprReads.of(node, beside);
    if (read != null) {
      if (!asName) {
        checkConditionWord(read, false, place);
        return;
      }
      String path = read.text();
      checkExpressionName(path, place.site().line(), place.site().column(), place.each());
      // A record compared or tested on its own was its own name as text on every row.
      if (valuelessNames.contains(path)
          && (declaredAbove == null || declaredAbove.contains(path))) {
        checkConditionWord(read, false, place);
      }
      return;
    }
    if (node instanceof io.github.nickliapin.tdc.expr.Expr.Call call) {
      int subjects = PoolReads.listSubjects(call).size();
      for (int i = 0; i < call.args().size(); i++) {
        io.github.nickliapin.tdc.expr.Expr arg = call.args().get(i);
        ExprReads.Read listed = i < subjects ? ExprReads.of(arg, null) : null;
        if (listed != null) {
          checkConditionWord(listed, true, place);
        } else {
          walkExpressionNames(arg, place, false, null);
        }
      }
      return;
    }
    if (node instanceof io.github.nickliapin.tdc.expr.Expr.Conditional ternary) {
      io.github.nickliapin.tdc.expr.Expr rest = ternary;
      while (rest instanceof io.github.nickliapin.tdc.expr.Expr.Conditional arm) {
        walkExpressionNames(arm.test(), place, true, null);
        walkExpressionNames(arm.consequent(), place, false, null);
        rest = arm.alternate();
      }
      walkExpressionNames(rest, place, false, null);
      return;
    }
    if (node instanceof io.github.nickliapin.tdc.expr.Expr.Unary unary) {
      walkExpressionNames(unary.operand(), place, asName, null);
      return;
    }
    if (node instanceof io.github.nickliapin.tdc.expr.Expr.Binary binary) {
      Chain chain = Chain.of(binary);
      walkExpressionNames(chain.first(), place, true, null);
      for (io.github.nickliapin.tdc.expr.Expr.Binary next : chain.operators()) {
        walkRightSide(next, place);
      }
    }
  }

  /**
   * Each side of {@code &&} or {@code ||} is a condition in its own right; arithmetic on a bare
   * word is meaningless, so both sides are names there; on a comparison the right side may be the
   * word to match.
   */
  private void walkRightSide(
      io.github.nickliapin.tdc.expr.Expr.Binary binary, ConditionSite place) {
    checkEqualityValue(binary, place.site().line(), place.site().column(), place.each());
    ExprReads.Read matched = ExprReads.matchedWord(binary);
    if (matched != null) {
      checkConditionWord(matched, false, place);
      return;
    }
    boolean comparison = ExprReads.isComparison(binary.op());
    walkExpressionNames(
        binary.right(),
        place,
        !comparison,
        comparison ? ExprReads.comparedColumn(binary.left()) : null);
  }

  /**
   * The right of a comparison, a function's argument, a ternary's branch: see checkWord. {@code
   * listed} says that a function wants a list there: {@code count(Doctor)}.
   */
  private void checkConditionWord(ExprReads.Read read, boolean listed, ConditionSite place) {
    if (place.provided().contains(read.text())) {
      return;
    }
    // The name of a record right of `==` is the word, wherever the record stands.
    if (!(read.matched() && valuelessNames.contains(read.root()))) {
      String missing = notBuiltYet(read.root(), read.text(), place.each());
      if (missing != null) {
        sayNotBuilt(missing, listed ? null : read.text(), place.site().line(),
            place.site().column());
        return;
      }
    }
    // In the order declared: the first of two equally near names is the one offered.
    Set<String> known = new LinkedHashSet<>(declaredOrder);
    known.retainAll(declaredNames);
    known.addAll(declaredNames);
    known.addAll(BUILTIN_ORDER);
    known.addAll(place.provided());
    ExprReads.VisibleNames visible =
        new ExprReads.VisibleNames(new ArrayList<>(known), valuelessNames, finiteValues);
    ExprReads.Outcome outcome = ExprReads.settle(read, visible, place.site());
    Diagnostic complaint = outcome.complaint();
    if (!outcome.settled()) {
      complaint = PoolReads.tableRead(read, listed, poolTables(), place.site());
      if (complaint == null) {
        complaint = ExprReads.nearColumnWarning(read, visible, place.site());
      }
    }
    if (complaint != null) {
      diagnostics.add(complaint);
    }
  }

  /**
   * {@code Gender == Male} where Gender never produces {@code Male} — the twin of
   * {@code Gender.Male}, which the documentation calls the same reading.
   *
   * <p>Only equality, and only against a BARE WORD: {@code A == B} where B is a declared column
   * compares two columns, and {@code A > Male} is a different mistake. And only where the left
   * column says outright what it produces.
   */
  private void checkEqualityValue(
      io.github.nickliapin.tdc.expr.Expr.Binary binary, int line, int column, boolean each) {
    if (!EQUALITY_OPERATORS.contains(binary.op())) {
      return;
    }
    checkQuotedValue(binary, line, column);
    if (!(binary.left() instanceof io.github.nickliapin.tdc.expr.Expr.Name left)
        || !(binary.right() instanceof io.github.nickliapin.tdc.expr.Expr.Name right)) {
      return;
    }
    String subject = left.value();
    String word = right.value();
    boolean declared = declaredNames.contains(word)
        || Checks.ROW_BUILTINS.contains(word)
        || (each && ("_item".equals(word) || "_item_id".equals(word)));
    if (declared) {
      return; // a column, not a word — nothing to say
    }
    List<String> values = finiteValues.get(subject);
    if (values == null || values.contains(word)) {
      return;
    }
    boolean never = "==".equals(binary.op()) || "===".equals(binary.op());
    warnNear("TDC216",
        "\"" + subject + "\" never produces \"" + word + "\", so this branch is taken on "
            + (never ? "no" : "every") + " row",
        "\"" + subject + "\" produces: " + String.join(", ", values) + ".",
        line, column, Diagnostic.closestMatch(word, values));
  }

  /**
   * The names declared so far that are fields of {@code root}, in the reference's one list —
   * a name declared twice is listed twice, as it is there.
   */
  private List<String> fieldsOf(String root, java.util.Collection<String> extra) {
    List<String> fields = new ArrayList<>();
    String prefix = root + ".";
    for (String name : declaredOrder) {
      if (name.startsWith(prefix)) {
        fields.add(name.substring(prefix.length()));
      }
    }
    for (String name : extra) {
      if (name.startsWith(prefix)) {
        fields.add(name.substring(prefix.length()));
      }
    }
    return fields;
  }

  /**
   * The values a sequence will actually produce, when the config says so outright.
   *
   * <p>Only one unnamed {@code <gen type="text" value="a,b,c">} qualifies — a text generator's
   * list is always literal, never a file or a pack, so what is written is what comes out.
   *
   * <p>Unless something rewrites it. {@code case="upper"} turns {@code Male} into {@code MALE} and
   * {@code mask="xxxx"} turns {@code Female} into {@code Fema}, so a comparison against the
   * written word would then be wrong in both directions — flagging a config that works and
   * accepting one that never matches. {@code repeat=} makes the value a list rather than a word.
   * Any of the three, and the values stop being knowable from here.
   */
  private static List<String> finiteTextValues(Map<String, String> gen) {
    return gen.containsKey("case") || gen.containsKey("mask") ? null : drawnTextValues(gen);
  }

  /**
   * The same for what the generator DRAWS, which is what {@code parent=} compares: there {@code
   * case=} and {@code mask=} change nothing.
   */
  private static List<String> drawnTextValues(Map<String, String> gen) {
    if (!"text".equals(gen.get("type")) || gen.containsKey("repeat")) {
      return null;
    }
    String raw = gen.get("value");
    if (raw == null || Whitespace.trim(raw).isEmpty()) {
      return null;
    }
    List<String> values = new ArrayList<>();
    for (String piece : raw.split(",", -1)) {
      values.add(Whitespace.trim(piece));
    }
    return values;
  }

  /**
   * Is this sequence written inside a {@code <distinct>} or {@code <uniq>}? The group rearranges its
   * members' finished cells, so a child of one compares what the cell prints, not what was drawn.
   */
  private static boolean insideGroup(TDCParser.OpenCloseElementContext open) {
    org.antlr.v4.runtime.RuleContext up = open.getParent();
    while (up != null && !(up instanceof TDCParser.OpenCloseElementContext)) {
      up = up.getParent();
    }
    if (!(up instanceof TDCParser.OpenCloseElementContext around)) {
      return false;
    }
    String tag = around.name.getText();
    return "distinct".equals(tag) || "uniq".equals(tag);
  }

  /**
   * A column that is not built yet when the condition is answered: declared below this one, or this
   * very one. See {@link #declaredAbove}; null for everything read later.
   */
  private String notBuiltYet(String root, String path, boolean each) {
    if (declaredAbove == null
        || Checks.ROW_BUILTINS.contains(root)
        || root.equals(expressionBuiltin)
        || (each && ("_item".equals(root) || "_item_id".equals(root)))) {
      return null;
    }
    for (String name : List.of(root, path)) {
      if (declaredNames.contains(name) || belowPool.contains(name)) {
        return declaredAbove.contains(name) ? null : name;
      }
    }
    return null;
  }

  /**
   * TDC308, once per name, however often the condition reads it. {@code word} is the name as it is
   * written where a word may stand too, or null.
   */
  private void sayNotBuilt(String name, String word, int line, int column) {
    if (!toldNotBuilt.add(name)) {
      return;
    }
    String hint =
        !declaredNames.contains(name)
            ? ReadAbove.moveAbovePool(name)
            : declaredAbove.isEmpty()
                ? "A condition decides this column while it is being built, so it can only read "
                    + "columns already built. Move the <sequence> it names above this one."
                : "Declared above: " + candidates(declaredAbove, 6) + ".";
    errorNear("TDC308",
        "\"" + name + "\" is not declared above this one, and the condition is answered "
            + "before it exists",
        word == null ? hint : hint + " For the word itself, write '" + word + "' in quotes.",
        line, column, "");
  }

  private void checkExpressionName(String path, int line, int column, boolean each) {
    int dot = path.indexOf('.');
    String root = dot < 0 ? path : path.substring(0, dot);
    String tail = dot < 0 ? null : path.substring(dot + 1);
    // A whole path the line itself publishes — a pool record's field or a position on an `each`
    // line (`Doctors.dept.id`, `Doctors._last`) — whose root is a pool, not a sequence.
    if (tail != null && expressionExtra.contains(path)) {
      return;
    }
    if (expressionWithheld.contains(path)) {
      error("TDC215",
          "\"" + path + "\" cannot be read here — it counts the elements this if= lets through",
          "Read it in the <data> of the line, or in the if= of a <line> inside <group each=\""
              + root + "\">.",
          line, column);
      return;
    }

    boolean known = declaredNames.contains(root)
        || Checks.ROW_BUILTINS.contains(root)
        || (each && ("_item".equals(root) || "_item_id".equals(root)));
    String missing = notBuiltYet(root, path, each);
    if (missing != null) {
      sayNotBuilt(missing, null, line, column);
      return;
    }
    // A whole dotted name the run publishes under a pool's name — a per-row or group pool's
    // `Lines._length`, `Lines.qty`, `OnDuty._renewed`. The pool itself is no sequence, so its root
    // is not declared; the name is.
    if (tail != null && !known && declaredNames.contains(path)) {
      return;
    }
    if (!known) {
      String hint = tail == null
          ? "A condition that is a bare word is always true. Name a sequence declared in <env>, "
              + "or compare against the word: Gender == Male."
          : "Name a sequence declared in <env>. A word on the RIGHT of a comparison is a literal "
              + "and needs no declaration.";
      // The name nearest the ROOT, among everything this expression may read.
      List<String> everything = new ArrayList<>(declaredNames);
      everything.addAll(BUILTIN_ORDER);
      if (each) {
        everything.addAll(List.of("_item", "_item_id"));
      }
      errorNear("TDC215",
          "\"" + path + "\" is not a declared sequence — the condition reads it as the literal "
              + "text \"" + path + "\"",
          hint, line, column, Diagnostic.closestMatch(root, everything));
      return;
    }

    if (tail == null) {
      return;
    }

    // On a plain sequence the tail is a VALUE — Gender.Male asks whether Gender came out Male —
    // and where the config says outright what it produces, a value that is not among them makes a
    // branch nothing can take.
    if (!valuelessNames.contains(root)) {
      List<String> values = finiteValues.get(root);
      if (values == null || values.contains(tail)) {
        return;
      }
      String nearValue = Diagnostic.closestMatch(tail, values);
      warnNear("TDC216",
          "\"" + path + "\" — \"" + root + "\" never produces \"" + tail
              + "\", so this branch can never be taken",
          "\"" + root + "\" produces: " + String.join(", ", values) + ".",
          line, column, nearValue.isEmpty() ? "" : root + "." + nearValue);
      return;
    }
    // The WHOLE tail is the field: a record drawn from a pool that holds another pool's record
    // publishes D.room.dept.dep_id, and asking for the first link alone (D.room) refused every
    // path through a nested record while a formula read the same path without complaint.
    if (declaredNames.contains(root + "." + tail)) {
      return;
    }
    List<String> fields = fieldsOf(root, expressionExtra);
    String nearField = Diagnostic.closestMatch(tail, fields);
    errorNear("TDC215",
        "\"" + path + "\" is not a field of \"" + root + "\" — the condition can never be true",
        fields.isEmpty()
            ? "\"" + root + "\" has no fields."
            : "Fields of \"" + root + "\": " + String.join(", ", fields) + ".",
        line, column, nearField.isEmpty() ? "" : root + "." + nearField);
  }

  /**
   * The XML entities somebody writes in an expression, and what they meant.
   *
   * <p>The config LOOKS like XML, so {@code filter="price &amp;lt;= Budget"} is what a careful
   * person writes. TDC does not expand entities, so the parser sees nine characters where a
   * {@code <} was meant and reports the character it tripped over, which tells the reader nothing
   * about what to change.
   */
  private static final String[][] XML_ENTITIES = {
    {"&lt;", "<"}, {"&gt;", ">"}, {"&amp;", "&"}, {"&quot;", "\""}, {"&apos;", "'"}
  };

  /**
   * The hint for a condition joined by a word, as Python and SQL join theirs, or null.
   *
   * <p>{@code A != 1 and B != 2} reads as three expressions side by side, so without this the
   * author is told to write one condition while looking at what they believe is one. Asked only
   * once the expression has failed to be a single one, and never inside quotes, so {@code A ==
   * "salt and pepper"} and a sequence called {@code and} are left alone.
   */
  private static String wordOperatorHint(String expression) {
    Set<String> words = new java.util.HashSet<>();
    String unquoted = expression.replaceAll("\"[^\"]*\"|'[^']*'", " ");
    for (String word : unquoted.split("[^A-Za-z0-9_$.]+")) {
      words.add(word.toLowerCase(java.util.Locale.ROOT));
    }
    List<String> advice = new ArrayList<>();
    if (words.contains("and")) {
      advice.add("&& instead of \"and\"");
    }
    if (words.contains("or")) {
      advice.add("|| instead of \"or\"");
    }
    return advice.isEmpty() ? null : "Write " + String.join(", and ", advice) + ".";
  }

  private static String[] xmlEntity(String expression) {
    for (String[] pair : XML_ENTITIES) {
      if (expression.contains(pair[0])) {
        return pair;
      }
    }
    return null;
  }

  /**
   * The little language, wherever it is written.
   *
   * <p>{@code if=} is the oldest home and its wording is quoted in the docs, so it keeps the
   * default. {@code expr=}, {@code filter=} and a distribution parameter reach the same
   * evaluator and so have to be refused by the same list — until they were wired in here, a
   * misspelled function passed {@code check} and killed the run with a bare
   * {@code unknown function}.
   */
  private void checkIfExpression(String expression, int line, int column) {
    checkExpressionAt(expression, line, column, "if expression", "an");
  }

  private void checkExpressionAt(
      String expression, int line, int column, String label, String article) {
    io.github.nickliapin.tdc.expr.Expr parsed;
    try {
      parsed = io.github.nickliapin.tdc.expr.Expr.parse(expression);
    } catch (RuntimeException e) {
      String[] entity = xmlEntity(expression);
      if (entity == null) {
        // The reference checks the NESTING before it parses, so the two have separate notes: a condition nested past the ceiling is a generated one, and a condition that will not parse wants the operator table. Here both arrive as one parser error, so they are told apart by what the parser said.
        // An expression that is complete and then continues gets one sentence for the shape,
        // in all five — see NOT_ONE_EXPRESSION beside the parser.
        String note;
        if (io.github.nickliapin.tdc.expr.Expr.NOT_ONE_EXPRESSION.equals(e.getMessage())) {
          String word = wordOperatorHint(expression);
          note = word != null
              ? word
              : "Write ONE condition. Two expressions side by side, or a stray \";\" or \",\""
                  + " left after one, is not something TDC reads.";
        } else if (e.getMessage() != null && e.getMessage().contains("nests deeper than")) {
          note = "A real condition nests a handful of parentheses; this looks generated.";
        } else {
          note = "See the operator table: https://nickliapin.github.io/tdcv2/docs/core-concepts/output-formatting";
        }
        error("TDC100", "invalid " + label + " \"" + clip(expression) + "\": " + e.getMessage(),
            note, line, column);
      } else {
        error("TDC100",
            "invalid " + label + " \"" + clip(expression) + "\": nothing is expanded here,"
                + " so \"" + entity[0] + "\" is " + entity[0].length()
                + " literal characters, not \"" + entity[1] + "\"",
            "write " + entity[1] + " directly — TDC reads the characters as typed,"
                + " and the raw character is what the expression parser reads",
            line, column);
      }
      return;
    }
    String noPrev =
        label.endsWith("parameter")
            ? io.github.nickliapin.tdc.expr.Evaluate.PREV_NOT_IN_PARAMETER
            : label.startsWith("expr=")
                ? null
                : io.github.nickliapin.tdc.expr.Evaluate.PREV_NOT_IN_CONDITION;
    checkExprNode(
        parsed,
        line,
        column,
        new ExprSite(
            label,
            article,
            noPrev,
            java.util.Collections.newSetFromMap(new java.util.IdentityHashMap<>())));
  }

  /**
   * Every operator in a parsed condition, checked against the ones the engine implements.
   *
   * <p>A parser that is more permissive than the evaluator is a trap: the config is accepted, and
   * the operator it asked for is quietly not the operator it gets.
   */
  private void checkExprNode(
      io.github.nickliapin.tdc.expr.Expr node, int line, int column, ExprSite site) {
    String label = site.label();
    String article = site.article();
    if (node instanceof io.github.nickliapin.tdc.expr.Expr.Arr array) {
      // Reached only when nothing marked it as an `in` right-hand side: the Binary branch
      // checks its own right operand before recursing.
      error("TDC259", "a [list] is only allowed on the right of \"in\"",
          "Write Country in [US, CA, MX]. A list has no meaning on its own.", line, column);
      for (io.github.nickliapin.tdc.expr.Expr item : array.items()) {
        checkExprNode(item, line, column, site);
      }
      return;
    }
    if (node instanceof io.github.nickliapin.tdc.expr.Expr.Conditional ternary) {
      io.github.nickliapin.tdc.expr.Expr rest = ternary;
      while (rest instanceof io.github.nickliapin.tdc.expr.Expr.Conditional arm) {
        checkExprNode(arm.test(), line, column, site);
        checkExprNode(arm.consequent(), line, column, site);
        rest = arm.alternate();
      }
      checkExprNode(rest, line, column, site);
      return;
    }
    if (node instanceof io.github.nickliapin.tdc.expr.Expr.Binary binary) {
      Chain chain = Chain.of(binary);
      List<io.github.nickliapin.tdc.expr.Expr.Binary> operators = chain.operators();
      for (int i = operators.size() - 1; i >= 0; i--) {
        checkOperator(operators.get(i), line, column, site);
      }
      checkExprNode(chain.first(), line, column, site);
      for (io.github.nickliapin.tdc.expr.Expr.Binary next : operators) {
        if (next.op().equals("in")
            && next.right() instanceof io.github.nickliapin.tdc.expr.Expr.Arr members) {
          // The one place a list belongs: check its items, not the list itself.
          for (io.github.nickliapin.tdc.expr.Expr item : members.items()) {
            checkExprNode(item, line, column, site);
          }
        } else {
          checkExprNode(next.right(), line, column, site);
        }
      }
      return;
    }
    if (node instanceof io.github.nickliapin.tdc.expr.Expr.Call call) {
      int[] spec = EXPR_FUNCTIONS.get(call.callee());
      if (spec == null) {
        boolean planned = PLANNED_EXPR_FUNCTIONS.contains(call.callee());
        error("TDC257",
            planned
                ? call.callee() + "() is not available yet in " + article + " " + label
                : "unknown function \"" + call.callee() + "\" in " + article + " " + label,
            planned
                ? "TDC computes its own mathematics rather than calling each language's, because "
                    + "the libms disagree in the last bit and a comparison turns that bit into a "
                    + "different row. So " + call.callee() + " arrives once it has been built and "
                    + "pinned to its bits in all five implementations, not before. Available "
                    + "today: " + String.join(", ", new java.util.TreeSet<>(EXPR_FUNCTION_NAMES)) + "."
                : "Available: " + String.join(", ", new java.util.TreeSet<>(EXPR_FUNCTION_NAMES)) + ".",
            line, column);
        if (!planned) {
          // Not available, and not a typo either: someone writing `airy(x)` knows what they
          // meant, and "did you mean abs?" is worse than saying nothing.
          Diagnostic last = diagnostics.remove(diagnostics.size() - 1);
          diagnostics.add(
              last.suggesting(
                  Diagnostic.didYouMean(
                      Diagnostic.closestMatch(call.callee(), EXPR_FUNCTION_NAMES))));
        }
        return;
      }
      int given = call.args().size();
      if (given < spec[0] || given > spec[1]) {
        String wants =
            spec[1] == Integer.MAX_VALUE
                ? "at least " + spec[0]
                : spec[0] == spec[1] ? "exactly " + spec[0] : spec[0] + " to " + spec[1];
        error("TDC258",
            call.callee() + "() takes " + wants + " argument" + (spec[1] == 1 ? "" : "s")
                + ", got " + given,
            "", line, column);
      }
      if (LIST_RETURNING_FUNCTIONS.contains(call.callee()) && !site.listPlaces().contains(call)) {
        error("TDC259", call.callee() + "() makes a list, and a single value is read here",
            "Take one part with at(split(Items, \",\"), 0), count them with "
                + "count(split(Items, \",\")), or write them back as text with "
                + "join(split(Items, \",\"), \" \"). On the right of \"in\" it is the list to look "
                + "in.",
            line, column);
      }
      if ("prev".equals(call.callee()) && site.noPrev() != null) {
        error("TDC331", site.noPrev(), "", line, column);
      }
      if ("at".equals(call.callee())) {
        checkAtCall(call, line, column);
      }
      for (io.github.nickliapin.tdc.expr.Expr subject : PoolReads.listSubjects(call)) {
        markListPlace(subject, site.listPlaces());
      }
      for (io.github.nickliapin.tdc.expr.Expr arg : call.args()) {
        checkExprNode(arg, line, column, site);
      }
      return;
    }
    if (node instanceof io.github.nickliapin.tdc.expr.Expr.Computed) {
      error("TDC103", "computed member access is not supported in " + article + " " + label,
          "Use plain dotted access like Gender.Male or Person.FirstName.", line, column);
      return;
    }
    if (node instanceof io.github.nickliapin.tdc.expr.Expr.Unary unary) {
      if (!SUPPORTED_UNARY_OPERATORS.contains(unary.op())) {
        error("TDC102", "unsupported unary operator \"" + unary.op() + "\" in " + article + " " + label,
            "Supported unary operators: " + String.join(" ", SUPPORTED_UNARY_OPERATORS) + ".",
            line, column);
      }
      checkExprNode(unary.operand(), line, column, site);
    }
  }

  /** One operator on its own; what stands on its sides is checked after it. */
  private void checkOperator(
      io.github.nickliapin.tdc.expr.Expr.Binary binary, int line, int column, ExprSite site) {
    if (binary.op().equals("in")) {
      markListPlace(binary.right(), site.listPlaces());
    }
    if (!SUPPORTED_BINARY_OPERATORS.contains(binary.op())) {
      String nearOp = Diagnostic.closestMatch(binary.op(), SUPPORTED_BINARY_OPERATORS);
      errorNear("TDC101",
          "unsupported operator \"" + binary.op() + "\" in " + site.article() + " " + site.label(),
          "Supported binary operators: " + String.join(" ", SUPPORTED_BINARY_OPERATORS)
              + ". Functions: " + String.join(", ", new java.util.TreeSet<>(EXPR_FUNCTION_NAMES))
              + ". Anything an expression cannot say, a <compute> sequence can — it has integer "
              + "division, remainders, string surgery and checksums — and the sequence it "
              + "produces is what if= then compares.",
          line, column, nearOp.equals(binary.op()) ? "" : nearOp);
    }
    checkOrdering(binary, line, column);
  }

  /**
   * Where an expression stands, and what may stand where inside it.
   *
   * @param noPrev why {@code prev()} cannot be read here, when it cannot. A formula answers for
   *     itself.
   * @param listPlaces the nodes, by identity, a list MADE by a function may stand at — see {@link
   *     #markListPlace}
   */
  private record ExprSite(
      String label,
      String article,
      String noPrev,
      Set<io.github.nickliapin.tdc.expr.Expr> listPlaces) {}

  /** {@code node} may be a list — and, when it is a ternary, so may either of its branches. */
  private static void markListPlace(
      io.github.nickliapin.tdc.expr.Expr node, Set<io.github.nickliapin.tdc.expr.Expr> places) {
    io.github.nickliapin.tdc.expr.Expr rest = node;
    while (rest instanceof io.github.nickliapin.tdc.expr.Expr.Conditional arm) {
      places.add(arm);
      markListPlace(arm.consequent(), places);
      rest = arm.alternate();
    }
    places.add(rest);
  }

  /**
   * {@code at(subject, index)}, checked before the run rather than during it.
   *
   * <p>Both halves are provable from the text alone. A name that no {@code repeat=} stands behind
   * is one STRING on every row, so {@code at(Items, 1)} can only ever answer with nothing, and that
   * nothing is indistinguishable from a legitimately short row. An index written out as {@code -1},
   * {@code 1.5} or {@code "one"} is the same kind of mistake one level down.
   *
   * <p>The engine refuses both at run time as well; this is the earlier, better-placed half of the
   * same rule, because {@code check} points at the character.
   */
  private void checkAtCall(
      io.github.nickliapin.tdc.expr.Expr.Call call, int line, int column) {
    if (!call.args().isEmpty() && provablyNotAList(call.args().get(0))) {
      error("TDC260", "at() needs a list, and this argument is a single value",
          "Only what repeat= makes is a list. Cut a single value into one first: "
              + "at(split(Items, \",\"), 1).",
          line, column);
    }
    if (call.args().size() > 1) {
      String bad = badIndexLiteral(call.args().get(1));
      if (bad != null) {
        error("TDC261", "at() index must be a whole number of zero or more, not " + bad,
            "Elements count from zero: at(list, 0) is the first. Past the end is empty text "
                + "— ask count(list) first.",
            line, column);
      }
    }
  }

  private void checkOrdering(
      io.github.nickliapin.tdc.expr.Expr.Binary comparison, int line, int column) {
    Ordering.Complaint said = ordering.complaint(comparison);
    if (said == null) {
      return;
    }
    Diagnostic found = Diagnostic.error("TDC344", said.message(), said.hint(), line, column);
    if (!diagnostics.contains(found)) {
      diagnostics.add(found);
    }
  }

  /**
   * Whether a subexpression can be shown, from the text alone, never to be a list. A name is one
   * unless it names a list column (see {@link #listColumns}), which hands the list functions its
   * elements.
   */
  private boolean provablyNotAList(io.github.nickliapin.tdc.expr.Expr node) {
    if (node instanceof io.github.nickliapin.tdc.expr.Expr.Call call) {
      return !LIST_RETURNING_FUNCTIONS.contains(call.callee());
    }
    if (node instanceof io.github.nickliapin.tdc.expr.Expr.Name n) {
      return !listColumns.contains(n.value());
    }
    if (node instanceof io.github.nickliapin.tdc.expr.Expr.Member m) {
      return !listColumns.contains(m.dotted());
    }
    return node instanceof io.github.nickliapin.tdc.expr.Expr.Num
        || node instanceof io.github.nickliapin.tdc.expr.Expr.Int
        || node instanceof io.github.nickliapin.tdc.expr.Expr.Str
        || node instanceof io.github.nickliapin.tdc.expr.Expr.Bool
        || node instanceof io.github.nickliapin.tdc.expr.Expr.Null;
  }

  /** A written-out index that is not one, as it should read back in the message. */
  private static String badIndexLiteral(io.github.nickliapin.tdc.expr.Expr node) {
    if (node instanceof io.github.nickliapin.tdc.expr.Expr.Str s) {
      return "\"" + s.value() + "\"";
    }
    if (node instanceof io.github.nickliapin.tdc.expr.Expr.Int n) {
      return n.value() < 0 ? String.valueOf(n.value()) : null;
    }
    if (node instanceof io.github.nickliapin.tdc.expr.Expr.Num d) {
      return d.value() != Math.floor(d.value()) || d.value() < 0 ? literalText(d.value()) : null;
    }
    // A parser that does not fold a sign into the literal leaves a minus in front of it; this one
    // folds, so the branch is a belt to the braces.
    if (node instanceof io.github.nickliapin.tdc.expr.Expr.Unary unary && "-".equals(unary.op())) {
      if (unary.operand() instanceof io.github.nickliapin.tdc.expr.Expr.Int n) {
        return "-" + n.value();
      }
      if (unary.operand() instanceof io.github.nickliapin.tdc.expr.Expr.Num d) {
        return "-" + literalText(d.value());
      }
    }
    return null;
  }

  /** A double as a person wrote it: whole numbers without a point, as JavaScript prints. */
  private static String literalText(double value) {
    return io.github.nickliapin.tdc.lib.Numbers.toText(value);
  }

  // ── placement ────────────────────────────────────────────────────────────────────────────

  private void checkChildren(TDCParser.ContentContext content, String parent, Set<String> allowed) {
    checkChildren(content, parent, allowed, "TDC010", allowed);
  }

  /**
   * Report every child not on {@code allowed}.
   *
   * <p>{@code allowed} is what PASSES; {@code shown} is what the note lists. They differ for
   * {@code <pool>}, where several tags are refused by a diagnostic of their own (TDC230) and so
   * must not be reported here — but must not be offered as allowed either.
   */
  private void checkChildren(TDCParser.ContentContext content, String parent, Set<String> allowed,
      String code, Set<String> shown) {
    checkChildren(content, parent, allowed, code, shown, true);
  }

  /**
   * The same, saying whether a construct known elsewhere gets its placement hint (TDC013). A
   * container that takes one kind of child only — a {@code <distinct>} wrapper — calls everything
   * else unknown.
   */
  private void checkChildren(TDCParser.ContentContext content, String parent, Set<String> allowed,
      String code, Set<String> shown, boolean placementHints) {
    checkChildren(content, parent, allowed, code, shown, placementHints ? null : Set.of());
  }

  /**
   * The same, giving the placement hint (TDC013) to the tags in {@code hinted} only — every known
   * construct when it is null. A {@code <pool>} names a loose {@code <data>} as misplaced and
   * calls everything else it does not hold unknown, as the reference does.
   */
  private void checkChildren(TDCParser.ContentContext content, String parent, Set<String> allowed,
      String code, Set<String> shown, Set<String> hinted) {
    if (content == null) {
      return;
    }
    for (TDCParser.ElementContext child : content.element()) {
      checkChild(child, parent, allowed, code, shown, hinted);
    }
  }

  /** One child of {@code parent}, reported when it is not on {@code allowed} — see above. */
  private void checkChild(TDCParser.ElementContext child, String parent, Set<String> allowed,
      String code, Set<String> shown, Set<String> hinted) {
    {
      String name = null;
      int line = 0;
      int column = 0;
      TDCParser.OpenCloseElementContext open = child.openCloseElement();
      TDCParser.SelfClosingElementContext self = child.selfClosingElement();
      if (open != null) {
        name = open.name.getText();
        line = line(open);
        column = column(open);
      } else if (self != null) {
        name = self.name.getText();
        line = line(self);
        column = column(self);
      } else if (child.mapElement() != null) {
        name = "map";
        line = child.mapElement().getStart().getLine();
        column = child.mapElement().getStart().getCharPositionInLine();
      } else if (child.dataElement() != null) {
        // `<data>` is its own node in the grammar, so this walk used to step over it in silence —
        // which is how `<before><data>x</data></before>` came to validate and render nothing at
        // all. Parents that take a `<data>` have it on `allowed` and pass the check below; the
        // fixtures do not, and now say so.
        TDCParser.DataElementContext data = child.dataElement();
        name = "data";
        line = data.getStart().getLine();
        column = data.getStart().getCharPositionInLine();
      }
      if (name == null || allowed.contains(name)) {
        return;
      }
      // Two different mistakes, and two different fixes. A construct this language knows is in
      // the wrong place and needs moving; a tag nobody has heard of is a typo and needs
      // correcting. One code for both would tell the author neither.
      String hint = hinted == null || hinted.contains(name) ? PLACEMENT_HINTS.get(name) : null;
      if (hint != null) {
        error("TDC013", "<" + name + "> is not allowed directly inside <" + parent + ">",
            hint + " Allowed inside <" + parent + ">: "
                + candidates(shown) + ".",
            line, column);
      } else if ("TDC013".equals(code)) {
        // TDC013 means "a tag this language knows, in the wrong place" and TDC010 "a tag
        // nobody has heard of", so the sentence follows the code rather than the call site.
        error("TDC013", "<" + name + "> is not allowed directly inside <" + parent + ">",
            "Allowed inside <" + parent + ">: "
                + candidates(shown) + ".",
            line, column);
      } else {
        // The note is what a reader acts on, so every container says it the same way — with the
        // allowed tag nearest a typo, from the same sorted list the note prints. Except under
        // <env>, where the reference looks in the order the children are declared, so two
        // equally near tags resolve the same way.
        errorNear(code, "unknown child of <" + parent + ">: \"<" + name + ">\"",
            "Allowed inside <" + parent + ">: "
                + candidates(shown) + ".",
            line, column,
            nearTag(name, "env".equals(parent) ? shown : new java.util.TreeSet<>(shown)));
      }
    }
  }

  /** The allowed tag nearest a mistyped one, as {@code <gen>}, or "" when none is near. */
  private static String nearTag(String name, java.util.Collection<String> allowed) {
    String near = Diagnostic.closestMatch(name, allowed);
    return near.isEmpty() ? "" : "<" + near + ">";
  }

  // ── helpers ──────────────────────────────────────────────────────────────────────────────

  /**
   * {@code <assert that="…" says="…"/>} — the two attributes it cannot do without.
   *
   * <p>An assertion is the one construct whose whole worth is that it FAILS, so a half-written one
   * is worse than none: the config carries a check, the reader believes the run was verified, and
   * nothing was ever compared.
   *
   * <p>The expression is not re-checked here. Both {@code that=} and {@code each=} are the
   * {@code if=} language, so each takes the same syntax pass now and the same put-aside name pass
   * once every sequence is known — a typo in a column name is reported exactly as it is in
   * {@code if=}, because it IS that mistake.
   *
   * <p>The two cannot be written together: {@code that=} is read ONCE over whole-run values,
   * {@code each=} is answered on every row, and a tag carrying both would leave a reader to guess
   * which the sentence in {@code says=} describes.
   */
  private void checkAssert(List<TDCParser.AttrContext> tag, int line, int column) {
    {
      Map<String, String> attrs = attributes(tag);
      String that = Whitespace.trim(attrs.getOrDefault("that", ""));
      String each = Whitespace.trim(attrs.getOrDefault("each", ""));
      String says = Whitespace.trim(attrs.getOrDefault("says", ""));
      if (!that.isEmpty() && !each.isEmpty()) {
        int[] where = at(tag, "each", line, column);
        error(
            "TDC306",
            "<assert> has both that= and each= — they answer different questions",
            "that= is read ONCE, over whole-run values; each= is answered on every row. Write two "
                + "assertions, each with its own says=, so a failure says which one broke.",
            where[0],
            where[1]);
        return;
      }
      if (that.isEmpty() && each.isEmpty()) {
        // Point at whichever of the two was actually written. A blank each= is the commonest way
        // to reach here, and a caret on the tag would leave a reader looking for an attribute
        // that is right there.
        int[] fallback = at(tag, "each", line, column);
        int[] where = at(tag, "that", fallback[0], fallback[1]);
        error(
            "TDC265",
            "<assert> has no condition — that= or each= is required",
            "that= states a property of the whole run, over <gen type=\"stat\"> columns: "
                + "<assert that=\"Rows == 700\" says=\"…\"/>. each= states one every row must "
                + "have: <assert each=\"Amount > 0\" says=\"…\"/>.",
            where[0],
            where[1]);
        return;
      }
      String attrName = that.isEmpty() ? "each" : "that";
      String written = that.isEmpty() ? each : that;
      if (says.isEmpty()) {
        int[] where = at(tag, "says", line, column);
        error(
            "TDC266",
            "<assert " + attrName + "=\"" + written + "\"> has no message — says= is required",
            "When this fails, says= is what the reader is told. An expression alone leaves them to "
                + "work out what it was for, months later, in a CI log.",
            where[0],
            where[1]);
      }
      int[] where = at(tag, attrName, line, column);
      checkIfExpression(written, where[0], where[1]);
      deferExpression(written, where[0], where[1], attrName);
    }
  }

  // ── what the run cannot use, said before it ──────────────────────────────────────────────

  private static final Set<String> ENGINE_WORDS = Set.of("1", "2", "3");

  private static final Set<String> MODE_WORDS = Set.of("memory", "disk", "sequential", "stream");

  /** How many rows a config without {@code count=} makes. */
  private static final long DEFAULT_COUNT = 10;

  /** Digits, with spaces around them if the author left some: no other script's, no sign but +. */
  private static final java.util.regex.Pattern WHOLE_COUNT =
      java.util.regex.Pattern.compile("S*\\+?[0-9]+S*".replace("S", Whitespace.CLASS));

  /** What to write instead of a word that is neither true nor false, by attribute. */
  private static final String TOKENS_HINT =
      "Use Moment-like tokens such as YYYY-MM-DD, DD.MM.YYYY, L, LL, or bracket literals [text].";

  private static final Map<String, String> BOOLEAN_HINTS =
      Map.of(
          "distinct",
          "distinct=\"true\" draws a repeat list without replacement. Omit it, or write "
              + "distinct=\"false\".",
          "uniq",
          "uniq=\"true\" gives every row a value no other row has. Omit it, or write "
              + "uniq=\"false\".",
          "cycle",
          "cycle=\"false\" stops the run when an order=\"sequential\" list has no value left; "
              + "cycle=\"true\", which is also what leaving it out means, starts the list again.",
          "header",
          "header=\"true\" skips the first row of the file. Omit it, or write "
              + "header=\"false\", when the first row is a value like the others.",
          "anomaly",
          "anomaly=\"true\" on a <case> marks its rows in the column flag= names. Omit it, or "
              + "write anomaly=\"false\".");

  private static final java.util.regex.Pattern QUOTED =
      java.util.regex.Pattern.compile("'([^'\\\\]+)'|\"([^\"\\\\]+)\"");

  /** How many rows the run makes, whoever says so: --count, {@code <env count=>} or neither. */
  private long rows = DEFAULT_COUNT;

  /** {@code <env mode="sequential">} — the one mode {@code prev()} works in. */
  private boolean sequentialMode;

  /** {@code <env>} names the in-memory engine, by mode or by number. */
  private boolean inMemory;

  /**
   * The positions the condition being checked may not read — {@code Orders._last} in the {@code
   * if=} of {@code <line each="Orders">}.
   *
   * <p>They count the elements the condition keeps, so they are not there yet when it is asked. For
   * a pool nothing of that name was declared and the condition was refused; a list IS a sequence,
   * so {@code Orders._last} read as "is this order the word _last", which is never true, and the
   * line vanished without a word.
   */
  private Set<String> expressionWithheld = Set.of();

  /** {@code <env count=>}, or null — said as TDC020 — when it is not a whole number. */
  private Long readEnvCount(TDCParser.OpenCloseElementContext env, String raw) {
    boolean whole = WHOLE_COUNT.matcher(Whitespace.trim(raw)).matches();
    if (whole) {
      try {
        return (long) Integer.parseInt(Whitespace.trim(raw));
      } catch (NumberFormatException e) {
        // Past what a run can count to: said below.
      }
    }
    error("TDC020",
        whole
            ? "count \"" + Whitespace.trim(raw) + "\" is more rows than a run can have — the most is "
                + Integer.MAX_VALUE
            : "invalid count \"" + raw + "\" — expected a non-negative integer",
        "",
        at(env, "count")[0], at(env, "count")[1]);
    return null;
  }

  /**
   * TDC338 for a word neither attribute knows, and for two attributes that contradict each other.
   *
   * <p>{@code engine=} and {@code mode=} used to be read by the run alone, so {@code engine="4"}
   * and {@code mode="fast"} were valid configs that stopped with a sentence carrying no code and no
   * line. The run keeps its own check, for callers who render without validating.
   */
  private void checkEnvEngine(TDCParser.OpenCloseElementContext env) {
    if (env == null) {
      return;
    }
    Map<String, String> attrs = attributes(env.attr());
    String engine = attrs.getOrDefault("engine", "");
    String mode = attrs.getOrDefault("mode", "");
    // Blank is the same as not written, to the run as well.
    if (!mode.isEmpty() && !MODE_WORDS.contains(mode)) {
      error("TDC338",
          "invalid mode \"" + mode + "\" — expected \"memory\", \"disk\" or \"sequential\"",
          "disk is the default and picks an engine from the config. memory holds the whole run at "
              + "once; sequential computes rows strictly in order, which is what prev() needs.",
          at(env, "mode")[0], at(env, "mode")[1]);
    }
    if (!engine.isEmpty() && !ENGINE_WORDS.contains(engine)) {
      error("TDC338",
          "invalid engine \"" + engine + "\" — expected \"1\" (in-memory), \"2\" (streaming), or "
              + "\"3\" (exact-on-disk)",
          "Leave engine= out and the run picks one from the config.",
          at(env, "engine")[0], at(env, "engine")[1]);
    } else if (!engine.isEmpty() && "sequential".equals(mode) && !"1".equals(engine)) {
      error("TDC338",
          "engine=\"" + engine + "\" contradicts mode=\"sequential\"",
          "Rows must be computed in order, and only engine 1 does that. Drop one of the two.",
          at(env, "engine")[0], at(env, "engine")[1]);
    }
    sequentialMode = "sequential".equals(mode);
    // `engine=` is read before `mode=`, as the run reads it.
    inMemory =
        engine.isEmpty() ? "memory".equals(mode) || "sequential".equals(mode) : "1".equals(engine);
  }

  /** The TDC342 of a named engine that cannot build the config, at the attribute that named it. */
  public static Diagnostic namedEngineRefuses(TDCParser.DocumentContext document, String message) {
    TDCParser.OpenCloseElementContext tdc = findElement(document, "tdc");
    TDCParser.OpenCloseElementContext env = findElement(tdc.content(), "env");
    TDCParser.OpenCloseElementContext named = env == null ? tdc : env;
    String by = attributes(named.attr()).getOrDefault("engine", "").isEmpty() ? "mode" : "engine";
    int[] where = at(named, by);
    return Diagnostic.error("TDC342", message,
        "Leave " + by + "= out, and the run picks an engine that can build every column.",
        where[0], where[1]);
  }

  /**
   * Anything beside the one {@code <tdc>} a file holds.
   *
   * <p>The run takes one {@code <tdc>} and looks no further, so a second one — two configs pasted
   * into one file — was dropped whole, and so was an {@code <env>} left outside the tag, both from
   * a file {@code check} called valid.
   */
  private void checkOneTdc(
      TDCParser.DocumentContext document, TDCParser.OpenCloseElementContext tdc) {
    for (TDCParser.ElementContext child : document.element()) {
      String name = childName(child);
      if (name == null || child.openCloseElement() == tdc) {
        continue;
      }
      // Where the tag starts: an <element> may begin with the blank before it.
      org.antlr.v4.runtime.Token start =
          ((org.antlr.v4.runtime.ParserRuleContext) childNode(child)).getStart();
      int line = start.getLine();
      int column = start.getCharPositionInLine();
      if ("tdc".equals(name)) {
        error("TDC270",
            "the file holds more than one <tdc> — only one is read, and this one is discarded "
                + "whole",
            "Put it in a file of its own, or move its columns and lines into the other <tdc>.",
            line, column);
      } else {
        error("TDC013",
            "<" + name + "> stands outside <tdc>, where nothing reads it",
            "A file holds one <tdc>, with everything inside it. Move <" + name + "> into it.",
            line, column);
      }
    }
  }

  private static ParseTree childNode(TDCParser.ElementContext child) {
    if (child.openCloseElement() != null) {
      return child.openCloseElement();
    }
    if (child.selfClosingElement() != null) {
      return child.selfClosingElement();
    }
    return child.dataElement() != null ? child.dataElement() : child.mapElement();
  }

  /** The tag a child is, or null for the blank between two tags. */
  private static String childName(TDCParser.ElementContext child) {
    ParseTree node = childNode(child);
    if (node instanceof TDCParser.OpenCloseElementContext open) {
      return open.name.getText();
    }
    if (node instanceof TDCParser.SelfClosingElementContext self) {
      return self.name.getText();
    }
    return node == null ? null : node == child.dataElement() ? "data" : "map";
  }

  /** The words {@code uniq=} and a case's {@code anomaly=} are read by: any case, blanks around. */
  private static boolean anyCaseBoolean(String raw) {
    return isBooleanWord(Whitespace.trim(raw).toLowerCase(java.util.Locale.ROOT));
  }

  private static boolean isBooleanWord(String raw) {
    return "true".equals(raw) || "false".equals(raw);
  }

  /**
   * TDC289 when the attribute is written and its value is not one the run knows.
   *
   * <p>{@code uniq="yes"} used to pass {@code check} and do nothing: the run looks for {@code true},
   * found another word and printed a column full of repeats, from a config that asked for none.
   * {@code cycle="no"} was the mirror of it.
   */
  private boolean checkBooleanAttr(
      List<TDCParser.AttrContext> attrs, String name, java.util.function.Predicate<String> known) {
    String raw = attributes(attrs).get(name);
    if (raw == null || known.test(raw)) {
      return true;
    }
    int[] where = at(attrs, name, 0, 0);
    error("TDC289", "\"" + name + "\" takes true or false, not \"" + Whitespace.trim(raw) + "\"",
        BOOLEAN_HINTS.get(name), where[0], where[1]);
    return false;
  }

  /**
   * A compound whose drawn fields are all {@code type="text"} and that has no {@code parent=}: the
   * one {@code uniq} the disk engine lays out from the lists alone, in memory that does not follow
   * the row count. The router's own rule, read from the tags.
   */
  private boolean laidOutOnDisk(TDCParser.OpenCloseElementContext sequence) {
    if (attributes(sequence.attr()).containsKey("parent")) {
      return false;
    }
    boolean draws = false;
    for (TDCParser.ElementContext child : sequence.content().element()) {
      List<TDCParser.AttrContext> written =
          child.openCloseElement() != null
              ? child.openCloseElement().attr()
              : child.selfClosingElement() != null ? child.selfClosingElement().attr() : null;
      if (written == null) {
        continue;
      }
      Map<String, String> attrs = attributes(written);
      if (!attrs.containsKey("name") || !"text".equals(attrs.get("type"))) {
        return false;
      }
      draws = true;
    }
    return draws;
  }

  /** Why the column is held, for the shape at hand — and the shape that is not. */
  private static String whyHeld(boolean inPool, boolean onDisk) {
    String measured = "About 250 bytes a value, measured; a compound measures higher.";
    if (inPool) {
      return "A pool is built in memory before the first row, and a uniq column in it is held "
          + "whole. " + measured;
    }
    return onDisk
        ? "The in-memory engine was asked for, and it holds the whole column. " + measured
            + " Without mode= and engine= this compound is laid out on disk, in memory that does "
            + "not follow the row count."
        : "Never repeating a value means remembering every one taken, so this sequence runs in "
            + "memory whatever mode= asks for. " + measured + " A compound whose fields are all "
            + "type=\"text\" is the exception: it is laid out on disk.";
  }

  /**
   * {@code base}, {@code trend}, {@code noise}, {@code period} and {@code amplitude} are numbers,
   * the last two one per wave.
   *
   * <p>Read only where the series is drawn, so {@code base="x"} was a valid config that stopped the
   * run with a sentence carrying no line. Blank is left alone: every one of them has a default, and
   * the run reads an empty attribute as an absent one.
   */
  private void checkLevels(TDCParser.SelfClosingElementContext gen, Map<String, String> attrs) {
    for (String name : List.of("base", "trend", "noise", "period", "amplitude")) {
      String raw = attrs.getOrDefault(name, "");
      if (Whitespace.trim(raw).isEmpty()) {
        continue;
      }
      List<String> values =
          "period".equals(name) || "amplitude".equals(name) ? waveEntries(raw) : List.of(raw);
      boolean negative =
          ("noise".equals(name) || "period".equals(name))
              && values.stream().anyMatch(v -> asNumber(v) < 0);
      if (allNumbers(values) && !negative) {
        continue;
      }
      error("TDC090",
          "invalid " + name + " \"" + raw + "\" — expected "
              + (values.size() > 1 ? "numbers separated by commas" : "a number")
              + (negative ? ", zero or more" : ""),
          "", at(gen, name)[0], at(gen, name)[1]);
    }
  }

  /**
   * The columns named inside an address: declared above, as a formula's are.
   *
   * <p>A name that is no column used to pass, and then the run looked for a pack called {@code
   * common.vehicle.model.${{Brand}}}. A column declared below had two answers: the streaming engine
   * found it and the in-memory one did not.
   */
  private void checkAddressNames(TDCParser.SelfClosingElementContext gen, String address) {
    for (String name : ReadAbove.addressColumns(address)) {
      boolean isAbove = declaredOrder.contains(name);
      if (isAbove && valuelessNames.contains(name)) {
        List<String> fields =
            declaredOrder.stream()
                .filter(n -> n.startsWith(name + "."))
                .map(n -> "${{" + n + "}}")
                .toList();
        error("TDC229",
            "\"" + name + "\" in value= is a record of several fields — it has no value of its own"
                + " to put in an address",
            "Name one of its fields: " + String.join(", ", fields) + ".",
            at(gen, "value")[0], at(gen, "value")[1]);
        continue;
      }
      if (isAbove || Checks.isRowBuiltin(name)) {
        continue;
      }
      errorNear("TDC240", "\"" + name + "\" in value= is not a sequence declared above this one",
          declaredOrder.isEmpty()
              ? "An address is looked up with the values of columns that already exist, so the "
                  + "columns it reads have to come first."
              : "Declared above: " + candidates(declaredOrder, 6) + ".",
          at(gen, "value")[0], at(gen, "value")[1],
          Diagnostic.closestMatch(name, declaredOrder));
    }
  }

  /**
   * {@code prev()} in a formula inside a {@code <pool>}.
   *
   * <p>It reads a column one row back, and a member of a pool is not a row: the pool is a table of
   * its own, filled before the rows or inside one. The run said {@code add mode="sequential" to
   * <env>} — to a config that had it, because no mode gives a member a row before it. Asked only
   * where the mode IS sequential: without it the ordinary answer is already the right one, and one
   * mistake is worth one message. Inside a branch or a record TDC295 has the whole story.
   */
  private void checkPrevInPool(
      TDCParser.SelfClosingElementContext gen, Map<String, String> attrs, String type,
      String place) {
    if (!"formula".equals(type)
        || !"sequence".equals(place)
        || !sequentialMode
        || exprScope == null
        || !callsPrev(attrs.getOrDefault("expr", ""))) {
      return;
    }
    error("TDC331",
        "prev() cannot be read inside a <pool> — a member of a pool has no row before it",
        "Compute the lookback in a <sequence> of <env>, outside the pool, where "
            + "mode=\"sequential\" gives every row the one before it.",
        at(gen, "expr")[0], at(gen, "expr")[1]);
  }

  /** Nothing goes inside an {@code <assert>}: the condition and the message are attributes. */
  private void checkAssertBody(TDCParser.OpenCloseElementContext assertion) {
    for (TDCParser.ElementContext child : assertion.content().element()) {
      String name = childName(child);
      if (name == null) {
        continue;
      }
      error("TDC010", "unknown child of <assert>: \"<" + name + ">\"",
          "<assert> holds nothing: its condition goes in that= or each=, its message in says=.",
          child.getStart().getLine(), child.getStart().getCharPositionInLine());
    }
  }

  /** What a walked name publishes about the walk: which element this is, first, last. */
  private static List<String> positionNames(String eachName) {
    return List.of(eachName + "._item", eachName + "._first", eachName + "._last");
  }

  /**
   * The positions a condition on the walking tag itself may not read — unless a group around it
   * walks the same name, whose positions are settled by then.
   */
  private static Set<String> ownPositions(String eachName, OutputScope outer) {
    if (eachName.isEmpty()) {
      return Set.of();
    }
    Set<String> own = new LinkedHashSet<>(positionNames(eachName));
    own.removeAll(outer.names());
    return own;
  }

  /**
   * {@code Gender == 'Mal'} — TDC216 with the word in quotes, on either side.
   *
   * <p>Quotes settle that a word is meant and not a column, so nothing has to be declared or not:
   * only the values are asked. They are compared as the operator compares them — {@code ==} reads
   * {@code '01'} and {@code 1} as one number, {@code ===} does not. An empty pair of quotes asks
   * whether the cell is blank, which {@code missing=} may make it.
   */
  private void checkQuotedValue(
      io.github.nickliapin.tdc.expr.Expr.Binary binary, int line, int column) {
    boolean nameFirst = binary.left() instanceof io.github.nickliapin.tdc.expr.Expr.Name;
    var named = nameFirst ? binary.left() : binary.right();
    var literal = nameFirst ? binary.right() : binary.left();
    if (!(named instanceof io.github.nickliapin.tdc.expr.Expr.Name name)
        || !(literal instanceof io.github.nickliapin.tdc.expr.Expr.Str text)
        || text.value().isEmpty()) {
      return;
    }
    List<String> values = finiteValues.get(name.value());
    if (values == null) {
      return;
    }
    boolean exact = binary.op().length() == 3;
    String word = exact ? text.value() : MatchKey.of(text.value());
    for (String value : values) {
      if ((exact ? value : MatchKey.of(value)).equals(word)) {
        return;
      }
    }
    boolean never = "==".equals(binary.op()) || "===".equals(binary.op());
    warnNear("TDC216",
        "\"" + name.value() + "\" never produces \"" + text.value()
            + "\", so this branch is taken on " + (never ? "no" : "every") + " row",
        "\"" + name.value() + "\" produces: " + String.join(", ", values) + ".",
        line, column, Diagnostic.closestMatch(text.value(), values));
  }

  /**
   * The text of {@code 'North'} or {@code "North"} — null for a name, an empty pair of quotes or an
   * escape.
   */
  private static String quotedText(String text) {
    java.util.regex.Matcher m = QUOTED.matcher(text);
    return !m.matches() ? null : m.group(1) != null ? m.group(1) : m.group(2);
  }

  // More rows than there are values, where nothing may come twice. Two constructs promise that and
  // can be counted before the run: a list walked with cycle="false", and a <uniq> group. A count
  // past what they hold stopped the run — after three rows of two hundred thousand, or before the
  // first — from a config `check` had called valid. Both are asked here with the engine's own
  // arithmetic, and only where the answer is certain: a file, a pack or a branch taken on some rows
  // is left to the run.

  /** TDC340: {@code order="sequential" cycle="false"} over fewer values than the column has rows. */
  private void checkWalkIsLongEnough(TDCParser.OpenCloseElementContext sequence) {
    // A parent or a condition gives the column some of the rows, and which ones is the run's to say.
    if (attributes(sequence.attr()).containsKey("parent")) {
      return;
    }
    List<GenNode> gens = new ArrayList<>();
    drawnGens(sequence, gens);
    for (GenNode gen : gens) {
      if (attributes(gen.attrs()).containsKey("if")) {
        return;
      }
    }
    // The run's rows, or the members of the pool the sequence stands in.
    boolean member = poolMemberNodes.contains(sequence);
    long count = member ? poolMemberSize.getOrDefault(sequence, 0L) : rows;
    for (GenNode gen : gens) {
      Map<String, String> attrs = attributes(gen.attrs());
      if (!"sequential".equals(attrs.get("order")) || !"false".equals(attrs.get("cycle"))) {
        continue;
      }
      Long values = walkLength(attrs);
      Integer each = perRow(attrs);
      if (values == null || each == null || values >= count * each) {
        continue;
      }
      long whole = values / each;
      int[] where = at(gen.attrs(), "cycle", gen.line(), gen.column());
      error("TDC340",
          "cycle=\"false\" ends the walk after " + values + (values == 1 ? " value" : " values")
              + ", so " + (member ? "member" : "row") + " " + (whole + 1) + " of " + count
              + " has none",
          "Ask for " + whole + " with count=, lengthen the "
              + ("date".equals(attrs.get("type")) ? "range" : "list")
              + ", or drop cycle=\"false\" and the walk starts again from the first value.",
          where[0], where[1]);
    }
  }

  /** Every {@code <gen>} a {@code <sequence>} draws with, a {@code <distinct>} looked through. */
  private void drawnGens(TDCParser.OpenCloseElementContext holder, List<GenNode> out) {
    for (TDCParser.ElementContext child : holder.content().element()) {
      GenNode gen = genNodeOf(child);
      TDCParser.OpenCloseElementContext inner = child.openCloseElement();
      if (gen != null) {
        out.add(gen);
      } else if (inner != null && "distinct".equals(inner.name.getText())) {
        drawnGens(inner, out);
      }
    }
  }

  /** The number of values the walk holds, or null where only the run can tell. */
  private Long walkLength(Map<String, String> attrs) {
    String type = attrs.get("type");
    if ("text".equals(type)) {
      String list = attrs.getOrDefault("value", "");
      return Whitespace.trim(list).isEmpty() ? null : Long.valueOf(list.split(",", -1).length);
    }
    if (!"date".equals(type)) {
      return null;
    }
    try {
      return io.github.nickliapin.tdc.date.DateGen.dateAxis(
              attrs, locale, System.currentTimeMillis())
          .size();
    } catch (RuntimeException e) {
      return null; // a range that does not read is another check's to report
    }
  }

  /** Values one row takes: {@code repeat=}, or one. Null when it is not one number. */
  private static Integer perRow(Map<String, String> attrs) {
    try {
      Repeat.Spec repeat = Repeat.parse(attrs);
      if (repeat == null) {
        return 1;
      }
      return repeat.min() == repeat.max() && repeat.min() > 0 ? repeat.min() : null;
    } catch (RuntimeException e) {
      return null;
    }
  }

  /**
   * TDC341: a {@code <uniq>} group whose members cannot make {@code count} different rows between
   * them.
   */
  private void checkUniqGroupsFit(
      TDCParser.DocumentContext document, TDCParser.OpenCloseElementContext env) {
    List<TDCParser.OpenCloseElementContext> groups = new ArrayList<>();
    for (TDCParser.OpenCloseElementContext open : openChildren(env)) {
      if ("uniq".equals(open.name.getText())) {
        groups.add(open);
      }
    }
    if (groups.isEmpty()) {
      return;
    }
    io.github.nickliapin.tdc.model.Config config = ConfigBuilder.build(document);
    for (TDCParser.OpenCloseElementContext group : groups) {
      List<String> members = new ArrayList<>();
      for (TDCParser.OpenCloseElementContext member : openChildren(group)) {
        String name = attributes(member.attr()).getOrDefault("name", "");
        if (isDeclarationTag(member.name.getText()) && !name.isEmpty()) {
          members.add(name);
        }
      }
      String message =
          io.github.nickliapin.tdc.engine.MemoryEngine.uniqGroupShortfall(config, members, rows);
      if (message != null) {
        error("TDC341", message, "", line(group), column(group));
      }
    }
  }

  private void error(String code, String message, String hint, int line, int column) {
    diagnostics.add(Diagnostic.error(code, message, hint, line, column));
  }

  /** The same complaint, carrying the near name on its own {@code help:} line. */
  private void errorNear(
      String code, String message, String hint, int line, int column, String near) {
    diagnostics.add(
        Diagnostic.error(code, message, hint, line, column)
            .suggesting(Diagnostic.didYouMean(near)));
  }

  /** Worth saying, not worth stopping for: the run still produces usable data. */
  /**
   * A value that is declared and can never be drawn.
   *
   * <p>A warning rather than a refusal: the run is well defined and somebody may want exactly
   * this. What is not acceptable is saying it in silence.
   */
  private void warnInferredZeros(String mask, String value, int line, int column) {
    String[] values = value.split(",", -1);
    for (int i = 0; i < values.length; i++) {
      values[i] = Whitespace.trim(values[i]);
    }
    List<Integer> zeros = PercentMask.inferredZeros(mask, values.length);
    if (zeros.isEmpty()) {
      return;
    }

    StringBuilder named = new StringBuilder();
    for (int i = 0; i < zeros.size(); i++) {
      if (i > 0) {
        named.append(", ");
      }
      named.append('"').append(values[zeros.get(i)]).append('"');
    }
    String plural = zeros.size() == 1 ? "a value that is" : "values that are";
    warn("TDC301",
        "percent leaves " + named + " at 0% — " + plural + " declared and never drawn",
        "A percent shorter than the list is fine: what is left over goes to the positions you "
            + "did not write. Here the ones you did write already total 100, so there is nothing "
            + "left. Give it the share you meant, drop it from value=, or write the 0 yourself "
            + "to say you meant it.",
        line, column);
  }

  private void warn(String code, String message, String hint, int line, int column) {
    diagnostics.add(Diagnostic.warning(code, message, hint, line, column));
  }

  /** The same warning, carrying the near name on its own {@code help:} line. */
  private void warnNear(
      String code, String message, String hint, int line, int column, String near) {
    diagnostics.add(
        Diagnostic.warning(code, message, hint, line, column)
            .suggesting(Diagnostic.didYouMean(near)));
  }

  /**
   * Where an attribute's value sits, for a complaint that is about that value.
   *
   * <p>An editor underlines what a diagnostic points at, and a whole tag is not what is wrong
   * when one attribute is. The position is the first character INSIDE the quotes, which is where
   * the value the message is quoting actually begins.
   *
   * <p>Falls back to the element when the attribute is absent — a complaint about a missing
   * attribute has nowhere better to point.
   */
  private static int[] at(List<TDCParser.AttrContext> attrs, String name, int line, int column) {
    for (TDCParser.AttrContext attr : attrs) {
      if (attr.attrName != null && name.equals(attr.attrName.getText()) && attr.attrValue != null) {
        String text = attr.attrValue.getText();
        boolean quoted = io.github.nickliapin.tdc.parser.AttrQuote.isQuoted(text);
        return new int[] {
          attr.attrValue.getLine(),
          attr.attrValue.getCharPositionInLine() + (quoted ? 1 : 0)
        };
      }
    }
    return new int[] {line, column};
  }

  private static int[] at(TDCParser.SelfClosingElementContext el, String name) {
    return at(el.attr(), name, line(el), column(el));
  }

  private static int[] at(TDCParser.OpenCloseElementContext el, String name) {
    return at(el.attr(), name, line(el), column(el));
  }

  static Map<String, String> attributes(List<TDCParser.AttrContext> attrs) {
    Map<String, String> out = new LinkedHashMap<>();
    for (TDCParser.AttrContext attr : attrs) {
      String raw = attr.attrValue.getText();
      out.put(attr.attrName.getText(), raw.substring(1, raw.length() - 1));
    }
    return out;
  }

  private static int line(TDCParser.OpenCloseElementContext el) {
    return el.getStart().getLine();
  }

  private static int column(TDCParser.OpenCloseElementContext el) {
    return el.getStart().getCharPositionInLine();
  }

  private static int line(TDCParser.SelfClosingElementContext el) {
    return el.getStart().getLine();
  }

  private static int column(TDCParser.SelfClosingElementContext el) {
    return el.getStart().getCharPositionInLine();
  }

  private static TDCParser.OpenCloseElementContext findElement(ParseTree parent, String name) {
    if (parent == null) {
      return null;
    }
    for (int i = 0; i < parent.getChildCount(); i++) {
      ParseTree child = parent.getChild(i);
      TDCParser.OpenCloseElementContext open = null;
      if (child instanceof TDCParser.ElementContext element) {
        open = element.openCloseElement();
      } else if (child instanceof TDCParser.OpenCloseElementContext direct) {
        open = direct;
      }
      if (open != null && name.equals(open.name.getText())) {
        return open;
      }
    }
    return null;
  }

  /**
   * The most of an attribute value a message will quote. The full text is in the config the
   * position already points at; a message quoting 100 KB of it buries every other diagnostic in
   * the report. The same limit lives in the other four implementations; change them together.
   */
  private static final int MESSAGE_ECHO_LIMIT = 120;

  /** An attribute value, cut to fit inside a one-line message. */
  private static String clip(String value) {
    if (value.length() <= MESSAGE_ECHO_LIMIT) {
      return value;
    }
    int hidden = value.length() - MESSAGE_ECHO_LIMIT;
    return value.substring(0, MESSAGE_ECHO_LIMIT) + "\u2026 (" + hidden + " more chars)";
  }

  /** A {@code <gen>}'s attributes and where it starts, whichever way it was punctuated. */
  private record GenNode(List<TDCParser.AttrContext> attrs, int line, int column) {}

  /**
   * The {@code <gen>} in this child, self-closing or open/close alike.
   *
   * <p>Matching only the self-closing form left {@code <gen …></gen>} unseen, and the sequence
   * was then blamed for having no generator while one stood in plain sight.
   */
  private GenNode genNodeOf(TDCParser.ElementContext child) {
    TDCParser.SelfClosingElementContext self = child.selfClosingElement();
    if (self != null && "gen".equals(self.name.getText())) {
      return new GenNode(self.attr(), line(self), column(self));
    }
    TDCParser.OpenCloseElementContext open = child.openCloseElement();
    if (open != null && "gen".equals(open.name.getText())) {
      return new GenNode(open.attr(), line(open), column(open));
    }
    return null;
  }


  /** What may sit directly inside {@code <sequence>}. */
  private static final Set<String> SEQUENCE_CHILDREN =
      Set.of("gen", "data", "distinct", "compute");

  /**
   * {@code <distinct>}/{@code <uniq>} mean two different things by position, and so hold two
   * different sets: inside a {@code <sequence>} the FIELDS of one record, at {@code <env>} level
   * whole COLUMNS. One list for both refuses working configs.
   */
  private static final Set<String> DISTINCT_CHILDREN = Set.of("gen");

  /**
   * Deliberately generous: too short a list refuses configs that work today.
   *
   * <p>No {@code data}. A pool publishes NAMED fields — {@code ${{Ref.a}}} — and a bare
   * {@code <data>} has no name, so nothing can address it. The composed form works one level in,
   * inside the member's own {@code <sequence>}.
   */
  private static final Set<String> POOL_CHILDREN =
      Set.of("sequence", "mix", "switch", "uniq", "distinct");

  /** A fixture holds literal text and {@code <line>}s. */
  /**
   * A fixture body is made of {@code <line>}s and nothing else.
   *
   * <p>{@code data} used to be on this list, and every renderer only ever walks {@code <line>} —
   * so {@code <before><data>x</data></before>} validated and emitted nothing at all. The list is
   * what the "Allowed inside" note prints, so it has to say what the renderer actually does.
   */
  private static final Set<String> FIXTURE_CHILDREN = Set.of("line", "group");

  /** A {@code <data>} with no {@code <line>} around it, inside a fixture body. */
  /**
   * A stray tag at document level.
   *
   * <p>Two different mistakes, two different fixes — the same split every other container makes.
   * A construct this language KNOWS is in the wrong place and needs moving (TDC013, with where it
   * belongs); a tag nobody has heard of is a typo (TDC010). This walk used to call both unknown,
   * so a {@code <sequence>} written at document level was reported as a tag that does not exist.
   */
  private void misplacedAtTdc(String name, int line, int column) {
    String takes = "Allowed inside <tdc>: " + candidates(TDC_CHILDREN) + ".";
    String hint = PLACEMENT_HINTS.get(name);
    if (hint != null) {
      error("TDC013", "<" + name + "> is not allowed directly inside <tdc>", hint + " " + takes,
          line, column);
    } else {
      errorNear("TDC010", "unknown child of <tdc>: \"<" + name + ">\"", takes, line, column,
          nearTag(name, List.of("env", "block")));
    }
  }

  /** The lines of a fixture, or of a {@code <group>} inside one — the same rules at every depth. */
  private void checkFixtureItems(TDCParser.OpenCloseElementContext container, String tag) {
    checkFixtureData(container, tag);
    Set<String> passes = new java.util.HashSet<>(FIXTURE_CHILDREN);
    passes.add("data");
    checkChildren(container.content(), tag, passes, "TDC131", FIXTURE_CHILDREN);
    if (container.content() == null) {
      return;
    }
    for (TDCParser.ElementContext child : container.content().element()) {
      TDCParser.OpenCloseElementContext item = child.openCloseElement();
      if (item != null && "group".equals(item.name.getText())) {
        checkFixtureItems(item, tag);
      } else if (item != null && "line".equals(item.name.getText()) && item.content() != null) {
        // A generator does not run in a fixture — interpolation does. Accepted in silence, one
        // emitted a CONSTANT that looked like a drawn value.
        for (TDCParser.ElementContext inner : item.content().element()) {
          TDCParser.SelfClosingElementContext self = inner.selfClosingElement();
          TDCParser.OpenCloseElementContext open = inner.openCloseElement();
          String name = self != null ? self.name.getText() : open != null ? open.name.getText() : "";
          if (!"gen".equals(name) && !"mix".equals(name) && !"switch".equals(name)) {
            continue;
          }
          int innerLine = self != null ? line(self) : line(open);
          int innerColumn = self != null ? column(self) : column(open);
          error("TDC131",
              "a <" + name + "> is not allowed inside <" + tag + "> — fixtures are literal text",
              "Generators do not run in fixtures; this would emit a constant. Declare a <sequence> "
                  + "in <env> if the value must vary, or write the text literally.",
              innerLine, innerColumn);
        }
      }
    }
  }

  private void checkFixtureData(TDCParser.OpenCloseElementContext fixture, String tag) {
    if (fixture.content() == null) {
      return;
    }
    for (TDCParser.ElementContext child : fixture.content().element()) {
      TDCParser.DataElementContext data = child.dataElement();
      if (data == null) {
        continue;
      }
      error("TDC131", "<data> directly inside <" + tag + "> renders nothing",
          "A fixture body is made of <line>s. Wrap it: <" + tag + "><line><data>…</data></line></"
              + tag + ">.",
          data.getStart().getLine(), data.getStart().getCharPositionInLine());
    }
  }

  /** What may sit directly inside {@code <switch>}. */
  private static final Set<String> SWITCH_CHILDREN = Set.of("map", "case", "default");

  /** What may sit directly inside {@code <block>} and {@code <line>}. */
  private static final Set<String> BLOCK_CHILDREN = Set.of("line", "group");

  private static final Set<String> LINE_CHILDREN = Set.of("data", "gen", "mix", "switch");

  private static final Set<String> FIXTURE_TAG_NAMES = Set.of("before", "after", "before_block",
      "after_block", "delimiter_block", "before_line", "after_line", "delimiter_line");

}
