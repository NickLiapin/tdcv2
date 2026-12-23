package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.format.Interpolate;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.stats.DistParams;
import java.util.ArrayList;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Set;
import java.util.function.Predicate;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * The columns a cell answers to: move the cell to another row and it no longer fits there.
 *
 * <p>{@code uniq} makes its records unique by trading values between rows. A {@code <switch>}
 * answers the subject of its own row, so it may only trade with rows of the same subject — and so
 * does a {@code <switch>} nested in a {@code <case>}, a {@code <data>} there that prints a column,
 * and every generator that reads one: {@code person.${{Gender}}.firstName} moved to another row is
 * a man's name beside {@code female}, and a number drawn around {@code mean="Base"} is drawn around
 * the Base of a row it no longer stands on.
 *
 * <p>The conditions of {@code if=} are not here: a branch tests its row, and a group takes only the
 * rows where the branch gave a value.
 */
final class BoundColumns {

  private BoundColumns() {}

  /** The names, in the order the spec reads them, without repeats. */
  static Set<String> of(Config.SequenceSpec spec, String inject, Predicate<String> isColumn) {
    Set<String> found = new LinkedHashSet<>();
    if (spec == null) {
      return found;
    }
    inSwitch(spec.switchSpec(), inject, isColumn, found);
    inMix(spec.mix(), inject, isColumn, found);
    inGen(spec.gen(), isColumn, found);
    if (spec.items() != null) {
      spec.items().forEach(item -> inGen(item.gen(), isColumn, found));
    }
    if (spec.branches() != null) {
      spec.branches().forEach(branch -> inGen(branch.gen(), isColumn, found));
    }
    found.removeIf(isColumn.negate());
    return found;
  }

  /** The attributes that hold an expression over the columns of the row, whatever the type. */
  private static final List<String> EXPRESSIONS = List.of("expr", "filter", "missing_when");

  /** The columns one generator reads on its row, and the flag column that describes its value. */
  static List<String> readBy(Config.Gen gen, Predicate<String> isColumn) {
    List<String> found = new ArrayList<>();
    if ("template".equals(gen.type())) {
      found.addAll(Interpolate.namesIn(gen.attr("value", ""), null));
    }
    if (gen.attrs().containsKey("distribution")) {
      for (String name : DistParams.expressionParams(gen.attrs())) {
        columnsIn(gen.attr(name, ""), isColumn, found);
      }
    }
    for (String name : EXPRESSIONS) {
      columnsIn(gen.attr(name, ""), isColumn, found);
    }
    // `plus="Term days"` names its column first, and `plus="3 days"` names none.
    if (gen.attrs().containsKey("of")) {
      columnsIn(gen.attr("of", ""), isColumn, found);
      columnsIn(gen.attr("plus", ""), isColumn, found);
    }
    found.add(gen.attr("anomaly_flag", "").trim());
    found.removeIf(isColumn.negate());
    return found;
  }

  private static final Pattern QUOTED = Pattern.compile("\"[^\"]*\"|'[^']*'");
  private static final Pattern NAME =
      Pattern.compile("[\\p{L}_][\\p{L}\\p{N}_]*(?:\\.[\\p{L}_][\\p{L}\\p{N}_]*)*");

  /** The columns an expression names: {@code Doctor.dept}, and {@code Gender} of a {@code Gender.Male}. */
  private static void columnsIn(
      String expression, Predicate<String> isColumn, List<String> found) {
    Matcher names = NAME.matcher(QUOTED.matcher(expression).replaceAll(" "));
    while (names.find()) {
      String name = names.group();
      while (!isColumn.test(name) && name.indexOf('.') >= 0) {
        name = name.substring(0, name.lastIndexOf('.'));
      }
      found.add(name);
    }
  }

  private static void inGen(Config.Gen gen, Predicate<String> isColumn, Set<String> found) {
    if (gen != null) {
      found.addAll(readBy(gen, isColumn));
    }
  }

  private static void inMix(
      Config.Mix mix, String inject, Predicate<String> isColumn, Set<String> found) {
    if (mix != null) {
      // The flag says which case the row took, so the case stays beside it.
      found.add(mix.flag() == null ? "" : mix.flag().trim());
      mix.cases().forEach(body -> inCase(body, inject, isColumn, found));
    }
  }

  private static void inSwitch(
      Config.Switch sw, String inject, Predicate<String> isColumn, Set<String> found) {
    if (sw != null) {
      found.add(sw.on());
      sw.entries().forEach(entry -> inCase(entry.value(), inject, isColumn, found));
      inCase(sw.fallback(), inject, isColumn, found);
    }
  }

  private static void inCase(
      Config.Case body, String inject, Predicate<String> isColumn, Set<String> found) {
    if (body == null) {
      return;
    }
    for (Config.CasePart part : body.parts()) {
      inGen(part.gen(), isColumn, found);
      inMix(part.mix(), inject, isColumn, found);
      inSwitch(part.switchSpec(), inject, isColumn, found);
      if (part.text() != null) {
        found.addAll(Interpolate.namesIn(part.text(), inject));
      }
    }
  }
}
