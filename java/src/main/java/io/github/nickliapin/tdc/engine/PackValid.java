package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.compute.Compute;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.packs.BodyWalk;
import io.github.nickliapin.tdc.packs.DataPacks;
import io.github.nickliapin.tdc.packs.PackBody;
import io.github.nickliapin.tdc.parser.generated.TDCParser;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.IntFunction;
import java.util.function.IntPredicate;
import java.util.function.Predicate;
import java.util.stream.Collectors;
import java.util.stream.IntStream;

/**
 * Reject-and-retry for a pack's {@code <valid>} guard.
 *
 * <p>Some identifiers have combinations that were never issued — a region code that does not exist, a
 * date inside a national ID that never happened. A pack states the rule as a predicate and the engine
 * draws again until it passes.
 *
 * <p>What is drawn again is chosen so that a share the pack declares survives. A guard on a check
 * digit has nothing to say about a 60/40 split written beside it, and drawing the split again for the
 * rejected rows took it off its hundred: 597 rows of 1000 where 600 were asked for. So a sequence the
 * guard does not read is left alone; of those it reads, the ones that declare no share go first; and
 * only when those cannot answer the guard are the shares dealt again, over the rejected rows as a
 * column of their own. {@code C} of a 60/30/10 list that the guard never accepts then leaves its rows
 * to {@code A} and {@code B} at two to one, which is their share of what passes.
 *
 * <p>Every shape a body may hold is drawn again the way it was drawn: by the same builder.
 */
final class PackValid {

  /** How many redraws a guard gets before the pack is called impossible. */
  private static final int FUSE = 100;

  /** Attempts that leave a declared share where it is, before the shares are dealt again too. */
  private static final int KEEP_SHARES_FOR = 50;

  private final List<Config.SequenceSpec> specs;
  private final MemoryEngine.RunColumns columns;
  private final PackGenerator.Build build;
  private final int count;
  private final PackGenerator.Run run;

  private PackValid(
      List<Config.SequenceSpec> specs,
      MemoryEngine.RunColumns columns,
      PackGenerator.Build build,
      int count,
      PackGenerator.Run run) {
    this.specs = specs;
    this.columns = columns;
    this.build = build;
    this.count = count;
    this.run = run;
  }

  /**
   * Draw again, for every row whose predicate is false, what the predicate reads.
   *
   * <p>Each attempt has a stream of its own, so the result is a function of the seed and the row. A
   * sequence the caller pinned with a parameter is never drawn again.
   */
  static void enforce(
      PackBody body,
      PackGenerator.Pinned pinned,
      MemoryEngine.RunColumns columns,
      PackGenerator.Build build,
      int count,
      PackGenerator.Run run) {
    TDCParser.OpenCloseElementContext guard = body.validate();
    if (guard == null) {
      return;
    }
    IntPredicate holds =
        row ->
            Compute.evaluatePredicate(
                guard,
                name -> {
                  String[] column = columns.get(name);
                  return column == null ? null : column[row];
                });
    List<Integer> rejected = rowsWhere(count, row -> !holds.test(row));
    if (!rejected.isEmpty()) {
      new PackValid(pinned.specs(), columns, build, count, run).run(guard, pinned, rejected, holds);
    }
  }

  private static List<Integer> rowsWhere(int count, IntPredicate test) {
    return IntStream.range(0, count).filter(test).boxed().toList();
  }

  private void run(
      TDCParser.OpenCloseElementContext guard,
      PackGenerator.Pinned pinned,
      List<Integer> rejected,
      IntPredicate holds) {
    Predicate<Config.SequenceSpec> drawn = spec -> !pinned.values().containsKey(spec.name());
    Set<Config.SequenceSpec> read = BodyReads.readBy(BodyReads.fieldNamesIn(guard), specs);
    // What decides the answer: everything the guard reads but a value worked out from the rest, and a
    // parameter the caller pinned.
    List<Config.SequenceSpec> deciding =
        those(s -> read.contains(s) && !s.isComputed() && drawn.test(s));
    if (deciding.isEmpty()) {
      throw nothingToRedraw(pinned);
    }
    Set<Config.SequenceSpec> followers = BodyReads.readersOf(deciding, specs);
    List<Config.SequenceSpec> free =
        deciding.stream().filter(s -> !followers.contains(s) && !keepsShare(s)).toList();
    Set<Config.SequenceSpec> moved = BodyReads.readersOf(free, specs);
    List<Config.SequenceSpec> movedAndRead =
        those(s -> read.contains(s) && moved.contains(s) && drawn.test(s));
    List<Config.SequenceSpec> computedAndRead =
        those(s -> read.contains(s) && s.isComputed() && drawn.test(s));

    for (int attempt = 1; attempt <= FUSE; attempt++) {
      if (attempt <= KEEP_SHARES_FOR && !free.isEmpty()) {
        drawAgain(free, rejected, attempt);
        follow(movedAndRead, rejected);
      } else {
        drawAgain(deciding, rejected, attempt);
        follow(computedAndRead, rejected);
      }
      rejected = rejected.stream().filter(row -> !holds.test(row)).toList();
      if (rejected.isEmpty()) {
        // And whatever else in the body reads a value that has changed.
        follow(
            those(s -> followers.contains(s) && !read.contains(s) && drawn.test(s)),
            rowsWhere(count, row -> true));
        return;
      }
    }
    throw new IllegalStateException(
        "pack generator <valid> constraint could not be satisfied for row "
            + rejected.get(0)
            + " after "
            + FUSE
            + " attempts — the base cannot produce a valid value");
  }

  private List<Config.SequenceSpec> those(Predicate<Config.SequenceSpec> test) {
    return specs.stream().filter(test).toList();
  }

  /**
   * A guard whose every input is pinned has had its answer from the start, and a hundred attempts
   * would be a hundred no-ops ending in an error that named neither the parameter nor the value.
   */
  private static RuntimeException nothingToRedraw(PackGenerator.Pinned pinned) {
    String named =
        pinned.values().isEmpty()
            ? "the pinned parameters"
            : pinned.values().entrySet().stream()
                .map(e -> e.getKey() + "=\"" + e.getValue() + "\"")
                .collect(Collectors.joining(", "));
    return new IllegalStateException(
        "pack generator <valid> rejects the value built from "
            + named
            + ", and every sequence the guard reads is pinned, so there is nothing left to redraw."
            + " Pass a value the pack accepts, or drop the parameter and let the pack draw its own.");
  }

  /** Does this sequence keep a share: one it declares, or one of the weighted list it draws from? */
  private boolean keepsShare(Config.SequenceSpec spec) {
    if (PackBody.declaresAShare(spec)) {
      return true;
    }
    for (Config.Gen gen : BodyWalk.gensOf(spec)) {
      if (!"template".equals(gen.type())) {
        continue;
      }
      String path = gen.attr("value", "");
      String locale = MemoryEngine.packLocale(gen, run.config());
      DataPacks.Entry entry = run.packs().find(run.packs().resolve(path, locale));
      if ((entry != null && entry.weighted())
          || run.packs().needsWholeColumn(path, locale, run.config().locale())) {
        return true;
      }
    }
    return false;
  }

  /** Draw {@code again} for {@code rows}, as a column that holds nothing but those rows. */
  private void drawAgain(List<Config.SequenceSpec> again, List<Integer> rows, int attempt) {
    Built built = build(again, rows, run.config().seed() + "|valid|" + attempt);
    copyRows(again, built, rows, IntStream.range(0, rows.size()).boxed().toList());
  }

  /**
   * Bring the sequences that read a redrawn value up to date, on {@code rows}.
   *
   * <p>A computed one is worked out again from its row. Any other is built as it was the first time,
   * off the same seed, so a {@code <mix>} that prints the redrawn number keeps every row on the branch
   * its share gave it.
   */
  private void follow(List<Config.SequenceSpec> behind, List<Integer> rows) {
    for (Config.SequenceSpec spec : behind) {
      if (spec.isComputed()) {
        for (int row : rows) {
          columns.get(spec.name())[row] = MemoryEngine.computeRow(spec, columns, row);
        }
        continue;
      }
      Built built = build(List.of(spec), rowsWhere(count, row -> true), run.config().seed());
      copyRows(List.of(spec), built, rows, rows);
    }
  }

  private record Built(MemoryEngine.RunColumns columns, Map<String, Long[]> instants) {}

  private Built build(List<Config.SequenceSpec> only, List<Integer> rows, String seed) {
    // Every column but those being built, cut down to the rows: what they may read.
    Predicate<String> kept =
        column -> only.stream().noneMatch(spec -> BodyReads.ownsColumn(spec, column));
    MemoryEngine.RunColumns above = new MemoryEngine.RunColumns();
    columns.forEach(
        (name, values) -> {
          if (kept.test(name)) {
            above.put(name, rows.stream().map(row -> values[row]).toArray(String[]::new));
            IntFunction<List<String>> items = columns.items.get(name);
            if (items != null) {
              above.items.put(name, at -> items.apply(rows.get(at)));
            }
          }
        });
    Map<String, Long[]> aboveInstants = new LinkedHashMap<>();
    build
        .instants()
        .forEach(
            (name, values) -> {
              if (kept.test(name)) {
                aboveInstants.put(name, rows.stream().map(row -> values[row]).toArray(Long[]::new));
              }
            });
    Map<String, Long[]> instants = new LinkedHashMap<>();
    Config config = run.config();
    return new Built(
        MemoryEngine.buildBody(
            run.with(PackGenerator.bodyConfig(config, seed, config.inject(), only)),
            rows.size(),
            new PackGenerator.Build(
                build.prng(), build.oneRow(), build.siblings(), instants, above, aboveInstants,
                build.measured())),
        instants);
  }

  /** Put what was built at {@code from} into the body's own columns, at {@code rows}. */
  private void copyRows(
      List<Config.SequenceSpec> again, Built built, List<Integer> rows, List<Integer> from) {
    built
        .columns()
        .forEach(
            (name, values) -> {
              String[] target = columns.get(name);
              if (target == null
                  || again.stream().noneMatch(spec -> BodyReads.ownsColumn(spec, name))) {
                return;
              }
              Long[] to = build.instants().get(name);
              Long[] instants = built.instants().get(name);
              for (int at = 0; at < rows.size(); at++) {
                target[rows.get(at)] = values[from.get(at)];
                if (to != null) {
                  to[rows.get(at)] = instants == null ? null : instants[from.get(at)];
                }
              }
              // Another `if=` branch may join its list with another separator.
              IntFunction<List<String>> was = columns.items.get(name);
              IntFunction<List<String>> is = built.columns().items.get(name);
              if (was != null && is != null) {
                Map<Integer, Integer> moved = new HashMap<>();
                for (int at = 0; at < rows.size(); at++) {
                  moved.put(rows.get(at), from.get(at));
                }
                columns.items.put(
                    name,
                    row -> {
                      Integer source = moved.get(row);
                      return source == null ? was.apply(row) : is.apply(source);
                    });
              }
            });
  }
}
