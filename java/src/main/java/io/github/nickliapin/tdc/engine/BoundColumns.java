package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.format.Interpolate;
import io.github.nickliapin.tdc.generators.Imperfections;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.stats.DistParams;
import java.util.ArrayList;
import java.util.List;
import java.util.Set;
import java.util.function.Predicate;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * What a cell answers to on its row: move the cell to another row and it no longer fits there.
 *
 * <p>{@code uniq} makes its records unique by trading values between rows. A {@code <switch>}
 * answers the subject of its own row, so it may only trade with rows of the same subject — and so
 * does a {@code <switch>} nested in a {@code <case>}, a {@code <data>} there that prints a column,
 * and every generator that reads one: {@code person.${{Gender}}.firstName} moved to another row is
 * a man's name beside {@code female}, and a number drawn around {@code mean="Base"} is drawn around
 * the Base of a row it no longer stands on.
 *
 * <p>Two things are not answered by the value of a column:
 *
 * <ul>
 *   <li><b>The row itself.</b> A cell of a {@code row=} link is one cell of a line, a walked list
 *       and a time series are a course down the file, and a counter counts the rows. Such a column
 *       answers to itself: it never changes place, and the columns beside it do the moving.
 *   <li><b>A {@code missing_when=}.</b> All that matters is whether the condition holds, so the rows
 *       where it does may trade, whatever the columns it reads say. By their values, {@code Id % 2 ==
 *       0} left every row with nobody to trade with, and a run that has a solution stopped.
 * </ul>
 *
 * <p>A {@code parent=} and an {@code if=} leave a cell blank on its row, and a blank never moves
 * ({@link GroupTies#keys}). Here they only name the fellow member that decided it: that member may
 * not leave the rows where the answer is the same.
 */
final class BoundColumns {

  private final String inject;
  private final Predicate<String> isColumn;
  private final Predicate<String> moves;
  private final List<RowTies> found = new ArrayList<>();

  private BoundColumns(String inject, Predicate<String> isColumn, Predicate<String> moves) {
    this.inject = inject;
    this.isColumn = isColumn;
    this.moves = moves;
  }

  /**
   * What a scalar column answers to, in all the places its value can come from.
   *
   * @param moves names the columns the same uniq rearranges
   */
  static RowTies of(
      Config.SequenceSpec spec,
      String inject,
      Predicate<String> isColumn,
      Predicate<String> moves) {
    BoundColumns walk = new BoundColumns(inject, isColumn, moves);
    if (spec != null) {
      walk.inSwitch(spec.switchSpec());
      walk.inMix(spec.mix());
      walk.inGen(spec.gen());
      if (spec.items() != null) {
        spec.items().forEach(item -> walk.inGen(item.gen()));
      }
      walk.filledBy(spec.parent());
      if (spec.branches() != null) {
        spec.branches().forEach(branch -> walk.inGen(branch.gen()));
        spec.branches().forEach(branch -> walk.filledBy(branch.ifExpr()));
      }
    }
    return RowTies.merged(walk.found);
  }

  /** Does this {@code missing_when=} ask about the very value it may blank? */
  static boolean readsOwnValue(String when) {
    return when != null && !columnsIn(when, Imperfections.MISSING_VALUE_NAME::equals).isEmpty();
  }

  /** What one generator answers to. {@code moves} names the columns the same uniq rearranges. */
  static RowTies ofGen(Config.Gen gen, Predicate<String> isColumn, Predicate<String> moves) {
    List<String> columns = readBy(gen, isColumn);
    boolean own = belongsToItsRow(gen);
    Imperfections.Missing missing = Imperfections.parseMissing(gen.attrs());
    if (missing == null || missing.probability() <= 0 || missing.when() == null) {
      return new RowTies(columns, List.of(), List.of(), own);
    }
    List<String> tested = columnsIn(missing.when(), isColumn);
    // `_value` is the cell itself, so the truth is about the pair of them, and only the same values
    // beside it keep it. A fellow column that moves too keeps the truth by its value, unless it is
    // the only thing the condition reads: then the truth goes with it.
    boolean byValue = readsOwnValue(missing.when());
    if (byValue) {
      columns.addAll(tested);
    } else if (tested.stream().distinct().count() > 1) {
      tested.stream().filter(moves).forEach(columns::add);
    }
    boolean asked = !tested.isEmpty() && !byValue;
    return new RowTies(columns, asked ? List.of(missing.when()) : List.of(), tested, own);
  }

  /** The types {@code order="sequential"} walks. */
  private static final Set<String> WALKED = Set.of("text", "file", "date");

  /** The types that say something about the order of the rows. */
  private static final Set<String> COURSES =
      Set.of("timeseries", "pattern", "increment", "decrement");

  /** Is what this generator makes decided by the row it stands on? */
  static boolean belongsToItsRow(Config.Gen gen) {
    return ("file".equals(gen.type()) && !Whitespace.trim(gen.attr("row", "")).isEmpty())
        || (WALKED.contains(gen.type()) && "sequential".equals(gen.attr("order", "")))
        || COURSES.contains(gen.type());
  }

  /** The attributes that hold an expression over the columns of the row, whatever the type. */
  private static final List<String> EXPRESSIONS = List.of("expr", "filter");

  /** The columns one generator reads on its row, and the flag column that describes its value. */
  private static List<String> readBy(Config.Gen gen, Predicate<String> isColumn) {
    List<String> found = new ArrayList<>();
    if ("template".equals(gen.type())) {
      found.addAll(Interpolate.namesIn(gen.attr("value", ""), null));
    }
    if (gen.attrs().containsKey("distribution")) {
      for (String name : DistParams.expressionParams(gen.attrs())) {
        found.addAll(columnsIn(gen.attr(name, ""), isColumn));
      }
    }
    for (String name : EXPRESSIONS) {
      found.addAll(columnsIn(gen.attr(name, ""), isColumn));
    }
    // `plus="Term days"` names its column first, and `plus="3 days"` names none.
    if (gen.attrs().containsKey("of")) {
      found.addAll(columnsIn(gen.attr("of", ""), isColumn));
      found.addAll(columnsIn(gen.attr("plus", ""), isColumn));
    }
    found.add(Whitespace.trim(gen.attr("anomaly_flag", "")));
    found.removeIf(isColumn.negate());
    return found;
  }

  private static final Pattern QUOTED = Pattern.compile("\"[^\"]*\"|'[^']*'");
  private static final Pattern NAME =
      Pattern.compile("[\\p{L}_][\\p{L}\\p{N}_]*(?:\\.[\\p{L}_][\\p{L}\\p{N}_]*)*");

  /** The columns an expression names: {@code Doctor.dept}, and {@code Gender} of a {@code Gender.Male}. */
  private static List<String> columnsIn(String expression, Predicate<String> isColumn) {
    List<String> found = new ArrayList<>();
    Matcher names = NAME.matcher(QUOTED.matcher(expression).replaceAll(" "));
    while (names.find()) {
      String name = names.group();
      while (!isColumn.test(name) && name.indexOf('.') >= 0) {
        name = name.substring(0, name.lastIndexOf('.'));
      }
      if (isColumn.test(name)) {
        found.add(name);
      }
    }
    return found;
  }

  private void read(List<String> names) {
    found.add(
        new RowTies(names.stream().filter(isColumn).toList(), List.of(), List.of(), false));
  }

  /** What {@code parent=} or {@code if=} asks before the cell gets a value. */
  private void filledBy(String condition) {
    List<String> tested = columnsIn(condition == null ? "" : condition, isColumn);
    List<String> fellows = tested.stream().filter(moves).toList();
    // One name answers with the truth, as in `ofGen`; beside another it keeps its value.
    boolean byValue = tested.stream().distinct().count() > 1;
    found.add(new RowTies(byValue ? fellows : List.of(), List.of(), fellows, false));
  }

  private void inGen(Config.Gen gen) {
    if (gen != null) {
      found.add(ofGen(gen, isColumn, moves));
    }
  }

  private void inMix(Config.Mix mix) {
    if (mix != null) {
      // The flag says which case the row took, so the case stays beside it.
      read(List.of(mix.flag() == null ? "" : Whitespace.trim(mix.flag())));
      mix.cases().forEach(this::inCase);
    }
  }

  private void inSwitch(Config.Switch sw) {
    if (sw != null) {
      read(List.of(sw.on()));
      sw.entries().forEach(entry -> inCase(entry.value()));
      inCase(sw.fallback());
    }
  }

  private void inCase(Config.Case body) {
    if (body == null) {
      return;
    }
    for (Config.CasePart part : body.parts()) {
      inGen(part.gen());
      inMix(part.mix());
      inSwitch(part.switchSpec());
      if (part.text() != null) {
        read(new ArrayList<>(Interpolate.namesIn(part.text(), inject)));
      }
    }
  }
}
