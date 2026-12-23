package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.format.Interpolate;
import io.github.nickliapin.tdc.model.Config;
import java.util.ArrayList;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.Predicate;

/**
 * The columns a cell answers to: move the cell to another row and it no longer fits there.
 *
 * <p>A config-level {@code <uniq>} makes its records unique by trading values between rows. A
 * {@code <switch>} answers the subject of its own row, so it may only trade with rows of the same
 * subject — and so does a {@code <switch>} nested in a {@code <case>}, a {@code <data>} there that
 * prints a column, and a pack address that names one: {@code person.${{Gender}}.firstName} moved to
 * another row is a man's name beside {@code female}. Only the first of the four used to be asked
 * about.
 */
final class BoundColumns {

  private BoundColumns() {}

  /** The names, in the order the spec reads them, without repeats. */
  static Set<String> of(Config.SequenceSpec spec, String inject) {
    Set<String> found = new LinkedHashSet<>();
    if (spec == null) {
      return found;
    }
    inSwitch(spec.switchSpec(), inject, found);
    inMix(spec.mix(), inject, found);
    inGen(spec.gen(), found);
    if (spec.items() != null) {
      spec.items().forEach(item -> inGen(item.gen(), found));
    }
    if (spec.branches() != null) {
      spec.branches().forEach(branch -> inGen(branch.gen(), found));
    }
    return found;
  }

  /**
   * The columns a {@code <uniq>} group's members answer to. Empty when every member is a plain
   * draw, and then every row may trade with every other.
   */
  static List<String> ofGroup(
      List<String> members,
      Map<String, Config.SequenceSpec> byName,
      Predicate<String> isColumn,
      String inject) {
    Set<String> found = new LinkedHashSet<>();
    for (String name : members) {
      found.addAll(of(byName.get(name), inject));
    }
    found.removeIf(isColumn.negate());
    return new ArrayList<>(found);
  }

  private static void inGen(Config.Gen gen, Set<String> found) {
    if (gen != null && "template".equals(gen.type())) {
      found.addAll(Interpolate.namesIn(gen.attr("value", ""), null));
    }
  }

  private static void inMix(Config.Mix mix, String inject, Set<String> found) {
    if (mix != null) {
      mix.cases().forEach(body -> inCase(body, inject, found));
    }
  }

  private static void inSwitch(Config.Switch sw, String inject, Set<String> found) {
    if (sw != null) {
      found.add(sw.on());
      sw.entries().forEach(entry -> inCase(entry.value(), inject, found));
      inCase(sw.fallback(), inject, found);
    }
  }

  private static void inCase(Config.Case body, String inject, Set<String> found) {
    if (body == null) {
      return;
    }
    for (Config.CasePart part : body.parts()) {
      inGen(part.gen(), found);
      inMix(part.mix(), inject, found);
      inSwitch(part.switchSpec(), inject, found);
      if (part.text() != null) {
        found.addAll(Interpolate.namesIn(part.text(), inject));
      }
    }
  }
}
