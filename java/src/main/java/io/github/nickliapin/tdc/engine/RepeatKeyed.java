package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.distribution.Deck;
import io.github.nickliapin.tdc.generators.Imperfections;
import io.github.nickliapin.tdc.generators.Repeat;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.prng.Permute;
import io.github.nickliapin.tdc.prng.Prng;
import io.github.nickliapin.tdc.prng.Seekable;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import java.util.function.Function;
import java.util.function.IntFunction;
import java.util.function.LongFunction;
import java.util.function.Supplier;

/**
 * {@code repeat=} built in memory the way the streaming engine builds it.
 *
 * <p>A repeating column has two deals, not one. How MANY values a row keeps is dealt from the
 * lengths deck ({@code #replen}, see {@link Repeat#deal}), by the row's number in its group. What
 * those values ARE then depends on the generator: a list is dealt from a values deck over the slot
 * space and read at the row's slots — and so is a pack whose body keeps a share — while anything
 * drawn takes one seekable sub-stream per element, {@code #e0}, {@code #e1}, and so on, with
 * whatever share it declares dealt over the slots (see {@link RepeatShares}).
 *
 * <p>Both halves are keyed by {@code (seed, streamId)} and mirror the reference's {@code
 * repeat-keyed.ts}. A build with nothing to key by — an inline generator inside a pack body — is
 * handed a key drawn from its PRNG (see {@link PerRow#layoutDraws}) and takes the same road.
 */
final class RepeatKeyed {

  private RepeatKeyed() {}

  /**
   * What one element of a repeating column is built from.
   *
   * @param gen the generator that draws it
   * @param row the row it stands on
   * @param streamId its own stream, and {@code prng} the draws of it
   * @param walk what writes it when it is a pattern with weighted choices, or {@code null}
   * @param flag one slot, for saying that {@code anomaly=} spiked it
   */
  record Element(
      Config.Gen gen,
      int row,
      String streamId,
      Prng.Sfc32 prng,
      Config.ElementWalk walk,
      boolean[] flag) {}

  /** One element of a LISTED row: the row it belongs to, its raw value, and its index in the row. */
  interface Modifier {
    String apply(int row, String value, int k);
  }

  /**
   * A repeating column of DRAWN values.
   *
   * <p>Element k of a row comes off the row's own {@code #e{k}} stream, so the row still resolves
   * alone — which is also what lets a worker render a range of rows without seeing the rest.
   *
   * @param held what each element of the one cell was dealt when the cell is drawn again, or null
   */
  static List<String> buildDraws(
      Repeat.Spec spec,
      Repeat.Deal deal,
      int count,
      PerRow.Stream stream,
      String seed,
      String streamId,
      Config.Gen single,
      List<Config.HeldElement> held,
      int regexMaxLength,
      Function<Element, String> build,
      List<String> flagTextOut) {
    LongFunction<Config.Gen> groupAt = RepeatShares.lengthGroupAt(single, seed, streamId);
    Supplier<Config.ElementWalk> walks =
        RepeatShares.elementWalks(single, regexMaxLength, seed, streamId);
    List<String> out = new ArrayList<>(count);
    for (int i = 0; i < count; i++) {
      int row = stream == null ? i : stream.rowAt(i);
      Repeat.Slots slots = groupAt == null ? new Repeat.Slots(deal.keepAt(i), 0) : deal.at(i);
      int keep = slots.keep();
      List<String> parts = new ArrayList<>(keep);
      List<String> marks = new ArrayList<>(keep);
      for (int k = 0; k < keep; k++) {
        boolean[] flag = new boolean[1];
        final int at = k;
        final int atRow = row;
        Config.HeldElement dealt = held == null ? null : held.get(k);
        Config.Gen drawn;
        Config.ElementWalk walk;
        if (dealt != null) {
          Config.Gen own = dealt.gen() == null ? single : dealt.gen();
          drawn =
              dealt.body() == null
                  ? own
                  : new Config.Gen(own.type(), own.attrs(), List.of(dealt));
          walk = dealt.walk();
        } else {
          drawn = groupAt == null ? single : groupAt.apply(slots.start() + k);
          walk = walks == null ? null : walks.get();
        }
        // A drawn generator has no pool to draw down, so `distinct` is rejection sampling on
        // fresh sub-streams — the same ids the reference uses, so the two agree value for value.
        // The element's stream travels with it, so whatever the element is built from can key
        // off it the way the streaming engine's one-row build does.
        Function<String, String> drawAt =
            suffix -> {
              String elementId = streamId + "#e" + at + suffix;
              return build.apply(
                  new Element(
                      drawn, atRow, elementId, Seekable.generator(seed, elementId, atRow), walk,
                      flag));
            };
        parts.add(
            spec.distinct()
                ? Repeat.redrawUntilFresh(parts, single, drawAt)
                : drawAt.apply(""));
        marks.add(flag[0] ? "true" : "false");
      }
      out.add(Repeat.join(parts, spec));
      // A parallel list of true/false, never a running total — accumulating it would mean nothing
      // — so it joins with the separator alone.
      if (flagTextOut != null) {
        flagTextOut.add(String.join(spec.separator(), marks));
      }
    }
    return out;
  }

  /**
   * A repeating column of LISTED values.
   *
   * <p>The values deck is dealt over the slot space — every element of every row — and a row reads
   * the slots its length deal gave it. Both decks are read by the row's number in its group, so a
   * longer run deals the same slots to the same rows.
   */
  static List<String> buildLayout(
      Repeat.Spec spec,
      Repeat.Deal deal,
      List<String> values,
      long[] weights,
      int count,
      PerRow.Stream stream,
      String seed,
      String streamId,
      Modifier modify,
      ElementFlag flag,
      List<String> flagTextOut) {
    Deck deck = Deck.of(weights, Permute.key(seed, streamId));
    // `distinct` leaves the deck behind: a row that must not repeat itself has to CHOOSE from the
    // pool, and a choice cannot be read off a dealt slot. One uniform per pick off the row's own
    // stream, budgeted at the maximum length, so the row still resolves alone.
    ElementDraw distinctAt = spec.distinct() ? elementUniforms(seed, streamId, "#dist", spec.max()) : null;
    double[] distinctWeights = spec.distinct() ? asDoubles(weights) : null;

    return laidOut(
        spec,
        count,
        stream,
        i -> {
          int row = stream == null ? i : stream.rowAt(i);
          if (distinctAt != null) {
            int[] at = {0};
            return Repeat.drawDistinct(
                values,
                distinctWeights,
                deal.keepAt(i),
                () -> distinctAt.at(row, at[0]++),
                "the value list");
          }
          Repeat.Slots slots = deal.at(i);
          List<String> raws = new ArrayList<>(slots.keep());
          for (int k = 0; k < slots.keep(); k++) {
            int v = deck.categoryAt(slots.start() + k);
            raws.add(v < values.size() ? values.get(v) : "");
          }
          return raws;
        },
        modify,
        flag,
        flagTextOut);
  }

  /**
   * A repeating column over a pack whose BODY keeps a share of its own.
   *
   * <p>{@code overSlots} builds the body over the slots, one cell per element, and a row reads the
   * slots its length deal gave it. Built an element at a time, the share came down to chance.
   */
  static List<String> buildBody(
      Repeat.Spec spec,
      Repeat.Deal deal,
      int count,
      PerRow.Stream stream,
      IntFunction<List<String>> overSlots,
      Modifier modify,
      ElementFlag flag,
      List<String> flagTextOut) {
    Repeat.Slots end = count > 0 ? deal.at(count - 1) : new Repeat.Slots(0, 0);
    int slots = Math.toIntExact(end.start() + end.keep());
    List<String> cells = slots == 0 ? List.of() : overSlots.apply(slots);
    return laidOut(
        spec,
        count,
        stream,
        i -> {
          Repeat.Slots own = deal.at(i);
          int from = Math.toIntExact(own.start());
          return cells.subList(from, from + own.keep());
        },
        modify,
        flag,
        flagTextOut);
  }

  /**
   * A repeating column whose elements were LAID OUT over the slot space rather than drawn.
   *
   * <p>{@code rawsAt} answers with the elements of the row at a position, and every modifier takes
   * them one by one. {@code flagTextOut} receives one label per element, parallel to the values,
   * exactly as a drawn repeat labels its own. This path used to leave the flag column empty.
   */
  private static List<String> laidOut(
      Repeat.Spec spec,
      int count,
      PerRow.Stream stream,
      IntFunction<List<String>> rawsAt,
      Modifier modify,
      ElementFlag flag,
      List<String> flagTextOut) {
    List<String> out = new ArrayList<>(count);
    for (int i = 0; i < count; i++) {
      int row = stream == null ? i : stream.rowAt(i);
      List<String> raws = rawsAt.apply(i);
      out.add(Repeat.join(modified(raws, row, modify), spec));
      if (flag != null && flagTextOut != null) {
        flagTextOut.add(marks(raws, row, flag, spec));
      }
    }
    return out;
  }

  /** The elements of a row, each through the column's modifier. */
  static List<String> modified(List<String> raws, int row, Modifier modify) {
    if (modify == null) {
      return raws;
    }
    List<String> parts = new ArrayList<>(raws.size());
    for (int k = 0; k < raws.size(); k++) {
      parts.add(modify.apply(row, raws.get(k), k));
    }
    return parts;
  }

  /**
   * The label of each element of a row. A parallel list of true/false, never a running total, so
   * it joins with the separator alone.
   */
  static String marks(List<String> raws, int row, ElementFlag flag, Repeat.Spec spec) {
    List<String> marks = new ArrayList<>(raws.size());
    for (int k = 0; k < raws.size(); k++) {
      marks.add(String.valueOf(flag.at(row, raws.get(k), k)));
    }
    return String.join(spec.separator(), marks);
  }

  /** Whether element {@code k} of {@code row}, dealt {@code raw}, was spiked and kept. */
  interface ElementFlag {
    boolean at(int row, String raw, int k);
  }

  /**
   * The {@code anomaly_flag} label of ONE element of a repeating listed column, or {@code null}
   * when the generator asks for no flag.
   *
   * <p>Element k reads {@code true} when that element was really spiked (its printed value moved,
   * which a 0 or a factor of 1 never does) and then not blanked — off the very {@code #anom} and
   * {@code #miss} draws the element modifier makes, so the label and the value never disagree.
   * Shared by both engines, which is the point: a listed repeat used to print no label at all on
   * the in-memory engine and a single {@code false} on the streaming one, even beside a spiked
   * element.
   */
  static ElementFlag elementFlag(
      Map<String, String> attrs, Repeat.Spec spec, String seed, String streamId) {
    String name = attrs.get("anomaly_flag");
    Imperfections.Anomaly anomaly = Imperfections.parseAnomaly(attrs);
    if (name == null || Whitespace.trim(name).isEmpty() || anomaly == null) {
      return null;
    }
    Imperfections.Missing missing = Imperfections.parseMissing(attrs);
    ElementDraw anomalyAt = elementUniforms(seed, streamId, "#anom", spec.max());
    ElementDraw missingAt =
        missing != null && missing.probability() > 0
            ? elementUniforms(seed, streamId, "#miss", spec.max())
            : null;
    return (row, raw, k) ->
        anomaly.probability() > 0
            && anomalyAt.at(row, k) < anomaly.probability()
            && Imperfections.spikeOf(raw, anomaly.factor()) != null
            && !(missingAt != null && missingAt.at(row, k) < missing.probability());
  }

  /** Integer deck weights as the doubles a weighted pick without replacement reads. */
  static double[] asDoubles(long[] weights) {
    double[] out = new double[weights.length];
    for (int i = 0; i < weights.length; i++) {
      out[i] = weights[i];
    }
    return out;
  }

  /**
   * The {@code anomaly=}/{@code missing=} draw for one element of a repeating LISTED column.
   *
   * <p>One draw per element, pulled a whole row at a time — the budget is the row's maximum length,
   * so which uniform element k gets does not depend on how long its row turned out. The row and its
   * draws are one record swapped whole, so a reader on another thread sees both or draws its own.
   */
  static ElementDraw elementUniforms(String seed, String streamId, String purpose, int budget) {
    String id = streamId + purpose;
    return new ElementDraw() {
      private volatile RowUniforms last;

      @Override
      public double at(int row, int k) {
        RowUniforms drawn = last;
        if (drawn == null || drawn.row() != row) {
          drawn = new RowUniforms(row, Seekable.uniforms(seed, id, row, budget));
          last = drawn;
        }
        return k < drawn.values().length ? drawn.values()[k] : 1.0;
      }
    };
  }

  /** What the elements of one row were given. */
  private record RowUniforms(int row, double[] values) {}

  /** The uniform element {@code k} of {@code row} gets. */
  interface ElementDraw {
    double at(int row, int k);
  }
}
