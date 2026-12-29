package io.github.nickliapin.tdc.output;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.generators.Accumulate;
import io.github.nickliapin.tdc.generators.Counter;
import io.github.nickliapin.tdc.generators.Imperfections;
import io.github.nickliapin.tdc.generators.NumberGen;
import io.github.nickliapin.tdc.model.Config;
import java.util.ArrayList;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Set;

/**
 * The typed columns a {@code <block>} declares, and the types they carry.
 *
 * <p>A {@code <data>} with a {@code name} is a column; one without is decorative text and
 * columnar output ignores it. Which {@code <line>} it sits on does not matter — the columns are
 * every named {@code <data>} in document order. That keeps the text block and the schema the same
 * construct, so a config gains typed output without learning a second way to describe itself.
 *
 * <p>A column's type is resolved in one order, and the order is the point: an explicit
 * {@code type=} wins; failing that, the generator feeding the column is asked; failing that, it
 * is text. Nothing is ever guessed from the rendered values, because that is exactly how
 * {@code 007} turns into {@code 7}.
 */
public final class Columns {

  /** One declared column: its name, the text it renders from, and its type if it declared one. */
  public record Declared(String name, String template, ColumnType type) {}

  private Columns() {}

  /**
   * The type of a {@code <data>} column that declared none.
   *
   * <p>Asked of the generator that feeds it, and text when that does not say: we never guess from
   * values, and a string never corrupts data. The column is nullable when the config can leave its
   * cell empty — such a row is a NULL, not a reason to stop, because nobody declared the column
   * required.
   *
   * <p>A generator that repeats, and a field of a per-row pool, put several values in one cell: that
   * is a LIST of whatever a single value would have been, its elements text when they cannot be
   * told. A list has no NULL of its own, an empty cell being an empty list; its ELEMENTS are
   * nullable where one of them can be empty.
   */
  static ColumnType infer(
      String template, String inject, List<Config.SequenceSpec> specs, BlankCells blanks) {
    String sole = soleReference(template, inject);
    ColumnSource source = sole == null ? null : ColumnSource.resolve(sole, specs, blanks.pools());
    if (source == null) {
      return scalar("string", blanks.template(template, specs));
    }
    String kind = source.made() != null ? source.made() : kindOf(source.name(), source.specs(), true);
    if (kind == null) {
      kind = "string";
    }
    boolean repeats =
        separatorOf(source.name(), source.specs()) != null
            || holdsFlagList(source.name(), source.specs());
    if (source.list()) {
      // A member that holds a list of its own is one element here, its values joined.
      return listOf(repeats ? "string" : kind, blanks.value(source));
    }
    return repeats
        ? listOf(kind, blanks.element(source))
        : scalar(kind, blanks.template(template, specs));
  }

  private static ColumnType scalar(String kind, boolean nullable) {
    return ColumnType.parse(nullable ? kind + "|null" : kind);
  }

  private static ColumnType listOf(String element, boolean nullable) {
    return ColumnType.parseOutput("[]" + element + (nullable ? "|null" : ""));
  }

  /**
   * The single sequence a template refers to, when it is exactly one substitution and nothing
   * else ({@code ${{Id}}}).
   *
   * <p>Composite text has no single source type: {@code ${{First}} ${{Last}}} is a sentence, not
   * a number that happens to be spelled with a space in it.
   */
  public static String soleReference(String template, String inject) {
    int marker = inject.indexOf('%');
    if (marker < 0) {
      return null;
    }
    String prefix = inject.substring(0, marker);
    String suffix = inject.substring(marker + 1);
    String text = Whitespace.trim(template);
    if (!text.startsWith(prefix) || !text.endsWith(suffix)) {
      return null;
    }
    String inner = text.substring(prefix.length(), text.length() - suffix.length());
    // A second marker means more than one substitution, or literal text between them.
    if (inner.isEmpty() || inner.contains(prefix) || inner.contains("|")) {
      return null;
    }
    return Whitespace.trim(inner);
  }

  /**
   * A column's type from the generator that feeds it, or {@code null} when it cannot be told.
   *
   * <p>The reliable middle step: a column that came from {@code type="number"} with no decimals is an
   * int64, which is knowledge rather than inference. Everything uncertain returns nothing and becomes
   * text. Whether the column can be blank is {@link BlankCells}' question, not this one's.
   *
   * @param keepZeros off for a sum: {@code 007} is text in a column of its own, and still the number
   *     7 when it is added up
   */
  private static String kindOf(String name, List<Config.SequenceSpec> specs, boolean keepZeros) {
    Config.SequenceSpec spec = ColumnSource.specNamed(name, specs);
    if (spec == null) {
      // A ground-truth flag column is minted by a gen's anomaly_flag or a <mix flag=>, and is never
      // declared as a <sequence> of its own.
      return flagKind(name, specs);
    }
    if (spec.isMix()) {
      return mixKind(spec.mix(), specs, keepZeros);
    }
    if (spec.branches() != null) {
      return agreed(spec.branches().stream().map(Config.Branch::gen).toList(), specs, keepZeros);
    }
    return spec.gen() == null ? null : genKind(spec.gen(), specs, keepZeros);
  }

  /** The rules for one generator, shared between a plain sequence and a mix's cases. */
  private static String genKind(
      Config.Gen gen, List<Config.SequenceSpec> specs, boolean keepZeros) {
    // Output formatting rewrites the text, so the value is no longer of its raw type.
    if (gen.attrs().get("mask") != null || gen.attrs().get("case") != null) {
      return null;
    }
    // `missing_as="NULL"` prints a WORD where the value went missing, so the column holds text —
    // calling it int64 killed the run on the first missing row.
    Imperfections.Missing missing = Imperfections.parseMissing(gen.attrs());
    if (missing != null && missing.probability() > 0 && !missing.token().isEmpty()) {
      return null;
    }

    switch (gen.type()) {
      case "number":
        // `0000..9999` and `length="6"` ask for a width, and a number has none: `0970` would be
        // written as 970. The zeros are what the config asked for, so the column is text.
        return keepZeros && NumberGen.keepsLeadingZeros(gen.attrs()) ? null : whole(gen);
      case "increment":
      case "decrement": {
        // A counter is whole until the config says otherwise. `value="9.99"` or `step="0.50"` —
        // the fractional steps the counters page teaches — make every cell fractional, and
        // calling that an int64 does not merely mislabel it: the Parquet writer refuses the first
        // row and the run dies, on a config that prints perfectly well as text.
        return Counter.of(gen.attrs(), "increment".equals(gen.type())).decimals() > 0
            ? "double"
            : "int64";
      }
      case "timeseries":
      // A pattern draws a NUMBER from a shape — `y_range="1..30"` is a range of numbers whatever
      // the curve looks like — so it types exactly like a timeseries.
      case "pattern":
        return whole(gen);
      case "running":
        // A running total is the arithmetic of the column it reads, so its type is that column's
        // — recursively, since `of=` may name another derived one. `decimals=` on the running gen
        // itself makes it fractional whatever the source was.
        return decimals(gen) > 0
            ? "double"
            : numericKind(gen, specs, keepZeros && !"sum".equals(Accumulate.read(gen.attrs())));
      case "stat": {
        // A statistic's type follows the OPERATION, which is declared. Counting is whole by
        // definition; a mean, a median and a standard deviation are not, whatever they are
        // computed from; a sum, a minimum and a maximum keep the source column's type.
        if (decimals(gen) > 0) {
          return "double";
        }
        String op = Whitespace.trim(gen.attrs().getOrDefault("op", ""));
        if ("count".equals(op)) {
          return "int64";
        }
        if ("mean".equals(op) || "median".equals(op) || "stddev".equals(op)) {
          return "double";
        }
        if ("sum".equals(op) || "min".equals(op) || "max".equals(op)) {
          return numericKind(gen, specs, keepZeros && !"sum".equals(op));
        }
        return null;
      }
      case "formula": {
        // A formula's type is knowable exactly when the config declared how many digits it wants,
        // and not otherwise: `expr="A + 1"` is a whole number, `expr="A / 2"` is not, and
        // `expr="A > 5 ? over : under"` is a WORD. So `decimals=` is the one honest signal, and
        // without it the column stays text.
        Integer places = declaredDecimals(gen);
        return places == null ? null : places > 0 ? "double" : "int64";
      }
      case "file": {
        // A file is a bag of whatever the file holds, so an ordinary read stays text.
        // `read="quantile"` is the exception, and not by inspection of the values: the file MUST
        // be numeric or the run refuses, so the column is a number by construction.
        //
        // Which number is decided by the config alone, because this layer never opens the file.
        // `decimals="0"` is the one declaration that promises whole values; without it the
        // precision comes from the source and may be fractional, so the safe answer is a double.
        if (!"quantile".equals(Whitespace.trim(gen.attrs().getOrDefault("read", "")))) {
          return null;
        }
        Integer places = declaredDecimals(gen);
        return places != null && places == 0 ? "int64" : "double";
      }
      case "date":
        // The default rendering is locale-shaped (05/25/1996), not ISO, so a date column is only
        // safe to infer when the config asked for ISO. Otherwise it stays text, and the author
        // can still say type="date" if they mean it.
        return "YYYY-MM-DD".equals(gen.attrs().get("format")) ? "date" : null;
      case "template":
        return gen.attrs().getOrDefault("value", "").endsWith(".uuid") ? "uuid" : null;
      default:
        return null;
    }
  }

  /**
   * A {@code <mix>} column's type, when every branch agrees on one.
   *
   * <p>Deliberately strict: each case must be exactly one generator, and all of them must derive
   * to the same type. A mix of a number and a word is text, and any doubt falls back to text —
   * the rule that keeps a leading zero from being optimised away.
   */
  private static String mixKind(
      Config.Mix mix, List<Config.SequenceSpec> specs, boolean keepZeros) {
    List<Config.Gen> gens = new ArrayList<>();
    for (Config.Case caseSpec : mix.cases()) {
      if (caseSpec.parts().size() != 1 || caseSpec.parts().get(0).gen() == null) {
        return null;
      }
      gens.add(caseSpec.parts().get(0).gen());
    }
    return agreed(gens, specs, keepZeros);
  }

  /**
   * The one type every gen derives to, or {@code null} when one cannot be typed or two disagree. A
   * {@code <mix>}'s cases and an {@code if=} sequence's branches are both "one of these gens per
   * row", so both are typed by this rule. That one branch can be blank and another cannot is no
   * disagreement: the column is nullable.
   */
  private static String agreed(
      List<Config.Gen> gens, List<Config.SequenceSpec> specs, boolean keepZeros) {
    Set<String> kinds = new LinkedHashSet<>();
    // A branch that repeats puts a list in the cell, and `3,1` is no number.
    gens.forEach(
        gen -> kinds.add(repeats(gen) ? null : genKind(gen, specs, keepZeros)));
    return kinds.size() == 1 ? kinds.iterator().next() : null;
  }

  /**
   * The separator of the generator feeding {@code name}, or {@code null} when it does not repeat.
   *
   * <p>A list column splits its rendered text on exactly this, so the text view and the typed
   * view can never disagree about where one value ends and the next begins.
   */
  static String separatorOf(String name, List<Config.SequenceSpec> specs) {
    Config.SequenceSpec spec = ColumnSource.specNamed(name, specs);
    Config.Gen gen = spec == null ? null : spec.gen();
    return repeats(gen) ? gen.attrs().getOrDefault("separator", ",") : null;
  }

  /**
   * Is {@code name} the {@code anomaly_flag} of a generator that repeats? Its cell holds a flag per
   * element of the value beside it.
   */
  static boolean holdsFlagList(String name, List<Config.SequenceSpec> specs) {
    if (ColumnSource.specNamed(name, specs) != null) {
      return false;
    }
    Config.SequenceSpec owner = ColumnSource.flagOwner(name, specs);
    return owner != null && repeats(owner.gen());
  }

  /** A flag is true or false; one a branch writes per element is a list on some rows, so text. */
  private static String flagKind(String name, List<Config.SequenceSpec> specs) {
    Config.SequenceSpec owner = ColumnSource.flagOwner(name, specs);
    if (owner == null) {
      return null;
    }
    boolean lists =
        owner.branches() != null
            && owner.branches().stream()
                .anyMatch(b -> ColumnSource.writesFlag(b.gen(), name) && repeats(b.gen()));
    return lists ? null : "bool";
  }

  private static boolean repeats(Config.Gen gen) {
    return gen != null && !Whitespace.trim(gen.attr("repeat", "")).isEmpty();
  }

  /** Refuse a duplicate name before anything is written — two columns cannot share one. */
  public static void checkUnique(List<Declared> columns) {
    Set<String> seen = new LinkedHashSet<>();
    for (Declared column : columns) {
      if (!seen.add(column.name())) {
        throw new IllegalArgumentException("duplicate column name \"" + column.name() + "\"");
      }
    }
  }

  /**
   * {@code decimals=} as the config WROTE it — {@code null} when it said nothing at all.
   *
   * <p>Different from {@link #decimals}, which reads an absent attribute as zero. Two generators
   * need the difference: a formula is typed only when the config declared one, and a quantile read
   * is whole only when it declared zero.
   */
  private static Integer declaredDecimals(Config.Gen gen) {
    String raw = Whitespace.trim(gen.attrs().getOrDefault("decimals", ""));
    if (raw.isEmpty()) {
      return null;
    }
    try {
      return (int) Double.parseDouble(raw);
    } catch (NumberFormatException e) {
      return null;
    }
  }

  /** The type of a total or a statistic that keeps its source's own: a number, or not told. */
  private static String numericKind(
      Config.Gen gen, List<Config.SequenceSpec> specs, boolean keepZeros) {
    String source = Whitespace.trim(gen.attrs().getOrDefault("of", ""));
    String kind = source.isEmpty() ? null : kindOf(source, specs, keepZeros);
    return "int64".equals(kind) || "double".equals(kind) ? kind : null;
  }

  private static String whole(Config.Gen gen) {
    return decimals(gen) > 0 ? "double" : "int64";
  }

  private static int decimals(Config.Gen gen) {
    try {
      return (int) Double.parseDouble(gen.attrs().getOrDefault("decimals", "0"));
    } catch (NumberFormatException e) {
      return 0;
    }
  }
}
