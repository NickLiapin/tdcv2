package io.github.nickliapin.tdc.output;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.compute.ComputeBlanks;
import io.github.nickliapin.tdc.date.DateStep;
import io.github.nickliapin.tdc.expr.BlankExpr;
import io.github.nickliapin.tdc.format.Interpolate;
import io.github.nickliapin.tdc.format.Transforms;
import io.github.nickliapin.tdc.generators.AdvancedRegexGen;
import io.github.nickliapin.tdc.generators.Imperfections;
import io.github.nickliapin.tdc.generators.NumberGen;
import io.github.nickliapin.tdc.generators.RegexGen;
import io.github.nickliapin.tdc.generators.Repeat;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.model.Config.SequenceSpec;
import io.github.nickliapin.tdc.parser.generated.TDCParser;
import io.github.nickliapin.tdc.sequence.ListItems;
import io.github.nickliapin.tdc.sequence.RowPool;
import io.github.nickliapin.tdc.stats.DistParams;
import java.util.Collections;
import java.util.HashSet;
import java.util.IdentityHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;

/**
 * Which columns can be empty on some row — asked of the config, before a row exists.
 *
 * <p>A typed column is required or nullable, and that is written in the file's header, so it cannot
 * wait for the first blank to turn up. A blank travels: it starts where a value goes missing, a
 * {@code parent=} leaves a row out or a list holds an empty item, and passes through every column
 * computed from that one — a formula, a running total, a date measured from it, a branch of a
 * {@code <mix>}. Each construct's rule below is the one its engine follows.
 *
 * <p>A column that only MAY be blank as far as the config can tell counts as one that can.
 */
final class BlankCells {

  /** What is being asked about now: a column that reads itself ({@code prev}) adds no blank of its own. */
  private final Set<Object> asking = Collections.newSetFromMap(new IdentityHashMap<>());

  private final List<Config.PoolSpec> pools;
  private final String inject;

  BlankCells(List<Config.PoolSpec> pools, String inject) {
    this.pools = pools;
    this.inject = inject;
  }

  List<Config.PoolSpec> pools() {
    return pools;
  }

  /** Can a {@code <data>} text print nothing at all on some row? */
  boolean template(String text, List<SequenceSpec> specs) {
    return Interpolate.canPrintNothing(text, inject, name -> column(name, specs));
  }

  /** Can {@code ${{name}}} be empty on some row? */
  boolean column(String name, List<SequenceSpec> specs) {
    ColumnSource source = ColumnSource.resolve(name, specs, pools);
    return source != null
        && (source.via().stream().anyMatch(this::withoutRecord) || value(source));
  }

  /** The same with the way there taken as open: can ONE element of a per-row pool's list be? */
  boolean value(ColumnSource source) {
    if (source.made() != null) {
      return false;
    }
    SequenceSpec spec = source.spec();
    if (spec != null) {
      return sequence(spec, source.specs());
    }
    SequenceSpec owner = ColumnSource.flagOwner(source.name(), source.specs());
    return owner != null && flag(source.name(), owner);
  }

  /** A flag is written for every row its column has, a row whose value went missing included. */
  private static boolean flag(String name, SequenceSpec owner) {
    if (owner.parent() != null) {
      return true;
    }
    if (owner.branches() == null) {
      return labelsNothing(owner.gen(), name);
    }
    return owner.branches().stream().allMatch(branch -> branch.ifExpr() != null)
        || owner.branches().stream().anyMatch(branch -> labelsNothing(branch.gen(), name));
  }

  /** {@code repeat="0..2"} may make no element at all, and then there is nothing to label. */
  private static boolean labelsNothing(Config.Gen gen, String name) {
    if (!ColumnSource.writesFlag(gen, name)) {
      return false;
    }
    Repeat.Spec repeat = Repeat.parse(gen.attrs());
    return repeat != null && repeat.min() == 0;
  }

  /** Can one element of the list a {@code repeat=} makes be empty? */
  boolean element(ColumnSource source) {
    SequenceSpec spec = source.spec();
    return spec != null && spec.gen() != null && drawn(spec.gen(), source.specs());
  }

  /** Can this row have no record at the step: outside {@code parent=}, or a pool with no members? */
  private boolean withoutRecord(ColumnSource.Step step) {
    return step.spec().parent() != null
        || (step.pool() != null && noMembers(step.pool(), step.specs()));
  }

  private boolean noMembers(Config.RowPoolSpec pool, List<SequenceSpec> specs) {
    // `per="Day"` on a row whose Day is blank is no group at all.
    if (pool.lifetime() instanceof Config.GroupLifetime.Per per && column(per.column(), specs)) {
      return true;
    }
    RowPool.Count count = RowPool.parseCount(pool.count());
    if (count instanceof RowPool.Fixed fixed) {
      return fixed.n() < 1;
    }
    if (count instanceof RowPool.Range range) {
      return range.lo() < 1;
    }
    return !(count instanceof RowPool.Column named)
        || column(named.column(), specs)
        || !atLeastOne(named.column(), specs);
  }

  private boolean sequence(SequenceSpec spec, List<SequenceSpec> specs) {
    Object key = spec.gen() != null ? spec.gen() : spec;
    if (!asking.add(key)) {
      return false;
    }
    boolean blank = spec.parent() != null || body(spec, specs);
    asking.remove(key);
    return blank;
  }

  private boolean body(SequenceSpec spec, List<SequenceSpec> specs) {
    if (spec.gen() != null) {
      return gen(spec.gen(), specs);
    }
    if (spec.branches() != null) {
      return spec.branches().stream().allMatch(branch -> branch.ifExpr() != null)
          || spec.branches().stream().anyMatch(branch -> gen(branch.gen(), specs));
    }
    if (spec.mix() != null) {
      return mix(spec.mix(), specs);
    }
    if (spec.switchSpec() != null) {
      return table(spec.switchSpec(), specs);
    }
    if (spec.compute() instanceof TDCParser.OpenCloseElementContext compute) {
      return ComputeBlanks.canBeBlank(compute, name -> column(name, specs));
    }
    // Parts written one after another are empty only when every one of them is.
    return spec.items() != null && spec.items().stream().allMatch(item -> itemPrintsNothing(item, specs));
  }

  private boolean itemPrintsNothing(Config.Item item, List<SequenceSpec> specs) {
    if (item.field() != null || item.constantName() != null) {
      return true;
    }
    return item.gen() != null ? gen(item.gen(), specs) : item.text().isEmpty();
  }

  private boolean mix(Config.Mix mix, List<SequenceSpec> specs) {
    return mix.cases().stream().anyMatch(body -> branch(body, specs));
  }

  private boolean branch(Config.Case body, List<SequenceSpec> specs) {
    for (Config.CasePart part : body.parts()) {
      boolean blank =
          part.gen() != null
              ? gen(part.gen(), specs)
              : part.mix() != null
                  ? mix(part.mix(), specs)
                  : part.switchSpec() != null
                      ? table(part.switchSpec(), specs)
                      : template(part.text() == null ? "" : part.text(), specs);
      if (!blank) {
        return false;
      }
    }
    return true;
  }

  private boolean table(Config.Switch table, List<SequenceSpec> specs) {
    boolean unmatched =
        table.fallback() != null
            ? branch(table.fallback(), specs)
            : !answersEverything(table, specs) || column(table.on(), specs);
    return unmatched || table.entries().stream().anyMatch(entry -> branch(entry.value(), specs));
  }

  private boolean gen(Config.Gen gen, List<SequenceSpec> specs) {
    Repeat.Spec repeat = Repeat.parse(gen.attrs());
    return (repeat != null && repeat.min() == 0) || drawn(gen, specs);
  }

  /** One value of a generator, after {@code missing=}, {@code mask=} and {@code case=} had their say. */
  private boolean drawn(Config.Gen gen, List<SequenceSpec> specs) {
    Imperfections.Missing missing = Imperfections.parseMissing(gen.attrs());
    if (missing != null && missing.probability() > 0 && missing.token().isEmpty()) {
      return true;
    }
    // The shortest value there is, one character: does the mask leave anything of it?
    return Transforms.formatCell(gen.attrs().get("mask"), gen.attrs().get("case"), "x").isEmpty()
        || generated(gen, specs);
  }

  private boolean generated(Config.Gen gen, List<SequenceSpec> specs) {
    Map<String, String> attrs = gen.attrs();
    BlankExpr.Columns columns =
        new BlankExpr.Columns(name -> column(name, specs), name -> holdsList(name, specs));
    String value = gen.attr("value", "");
    switch (gen.type()) {
      case "text":
        for (String item : value.split(",", -1)) {
          if (Whitespace.trim(item).isEmpty()) {
            return true;
          }
        }
        return false;
      case "regex":
        return RegexGen.canBeEmpty(value);
      case "advanced_regex":
        return AdvancedRegexGen.canBeEmpty(value);
      case "formula":
        return BlankExpr.canBeBlank(gen.attr("expr", ""), columns);
      case "number":
        // A distribution whose parameter reads an empty cell has nothing to draw from.
        return !Whitespace.trim(gen.attr("distribution", "")).isEmpty()
            && DistParams.expressionParams(attrs).stream()
                .anyMatch(name -> BlankExpr.readsBlank(attrs.get(name), columns));
      case "running":
        return reads(attrs.get("of"), specs);
      case "stat":
        // A statistic of no values at all is no value; a count of them is 0.
        return !Whitespace.trim(gen.attr("op", "")).equals("count") && reads(attrs.get("of"), specs);
      case "date": {
        DateStep.ColumnOffset plus = DateStep.parseColumnOffset(attrs.get("plus"));
        return reads(attrs.get("of"), specs) || (plus != null && reads(plus.column(), specs));
      }
      case "file":
        // `row=` reads whatever the CSV line has there; a plain read refuses a blank cell.
        return !Whitespace.trim(gen.attr("row", "")).isEmpty();
      case "http":
        return true; // the service decides what a line holds
      default:
        return false;
    }
  }

  private boolean reads(String name, List<SequenceSpec> specs) {
    return column(name == null ? "" : Whitespace.trim(name), specs);
  }

  private boolean holdsList(String name, List<SequenceSpec> specs) {
    ColumnSource source = ColumnSource.resolve(name, specs, pools);
    return source != null
        && (source.list() || (source.spec() != null && ListItems.specHoldsList(source.spec())));
  }

  /** Is the column a count that is never 0 — a {@code number} whose every value is above it? */
  private static boolean atLeastOne(String name, List<SequenceSpec> specs) {
    SequenceSpec spec = ColumnSource.specNamed(name, specs);
    return spec != null
        && spec.gen() != null
        && spec.gen().type().equals("number")
        && spec.gen().attrs().get("distribution") == null
        && NumberGen.everyValueAbove(spec.gen().attrs(), 0);
  }

  /**
   * Has a {@code <switch>} with no {@code <default>} an entry for every value its subject takes?
   * Known for a plain list; any other subject may hold a value nobody wrote down.
   */
  private static boolean answersEverything(Config.Switch table, List<SequenceSpec> specs) {
    SequenceSpec subject = ColumnSource.specNamed(table.on(), specs);
    Config.Gen gen = subject == null ? null : subject.gen();
    if (gen == null
        || !gen.type().equals("text")
        || gen.attrs().get("mask") != null
        || Transforms.isCaseTransform(gen.attr("case", ""))) {
      return false;
    }
    Set<String> keys = new HashSet<>();
    table.entries().forEach(entry -> keys.addAll(entry.keys()));
    for (String item : gen.attr("value", "").split(",", -1)) {
      if (!keys.contains(Whitespace.trim(item))) {
        return false;
      }
    }
    return true;
  }
}
