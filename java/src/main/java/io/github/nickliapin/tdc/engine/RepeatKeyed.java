package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.distribution.Deck;
import io.github.nickliapin.tdc.generators.Imperfections;
import io.github.nickliapin.tdc.generators.Repeat;
import io.github.nickliapin.tdc.prng.Permute;
import io.github.nickliapin.tdc.prng.Prng;
import io.github.nickliapin.tdc.prng.Seekable;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

/**
 * {@code repeat=} built in memory the way the streaming engine builds it.
 *
 * <p>A repeating column has two deals, not one. How MANY values a row keeps is dealt from the
 * lengths deck ({@code #replen}, see {@link Repeat#deal}), by the row's own population index. What
 * those values ARE then depends on the generator: a list is dealt from a values deck over the slot
 * space and read at the row's slots, while anything drawn takes one seekable sub-stream per
 * element, {@code #e0}, {@code #e1}, and so on.
 *
 * <p>Both halves are keyed by {@code (seed, streamId)} and mirror the reference's {@code
 * repeat-keyed.ts}. A build with nothing to key by — an inline generator inside a pack body — is
 * handed a key drawn from its PRNG (see {@link PerRow#layoutDraws}) and takes the same road.
 */
final class RepeatKeyed {

  private RepeatKeyed() {}

  /**
   * One element of one row: the row, the element's own stream and generator, and a one-slot flag
   * for {@code anomaly=}.
   */
  interface Element {
    String build(int row, String elementId, Prng.Sfc32 prng, boolean[] flag);
  }

  /** One element of a LISTED row: the row it belongs to, its raw value, and its index in the row. */
  interface Modifier {
    String apply(int row, String value, int k);
  }

  /**
   * A repeating column of DRAWN values.
   *
   * <p>Element k of a row comes off the row's own {@code #e{k}} stream, so the row still resolves
   * alone — which is also what lets a worker render a range of rows without seeing the rest.
   */
  static List<String> buildDraws(
      Repeat.Spec spec,
      int count,
      PerRow.Stream stream,
      String seed,
      String streamId,
      String genType,
      Element element,
      List<String> flagTextOut) {
    Repeat.Deal deal = Repeat.deal(spec, seed, streamId);
    List<String> out = new ArrayList<>(count);
    for (int i = 0; i < count; i++) {
      int row = stream == null ? i : stream.rowAt(i);
      int keep = deal.at(stream == null ? i : stream.popAt(i)).keep();
      List<String> parts = new ArrayList<>(keep);
      List<String> marks = new ArrayList<>(keep);
      for (int k = 0; k < keep; k++) {
        boolean[] flag = new boolean[1];
        final int at = k;
        final int atRow = row;
        // A drawn generator has no pool to draw down, so `distinct` is rejection sampling on
        // fresh sub-streams — the same ids the reference uses, so the two agree value for value.
        // The element's stream travels with it, so whatever the element is built from can key
        // off it the way the streaming engine's one-row build does.
        java.util.function.Function<String, String> drawAt =
            suffix -> {
              String elementId = streamId + "#e" + at + suffix;
              return element.build(atRow, elementId, Seekable.generator(seed, elementId, atRow), flag);
            };
        parts.add(
            spec.distinct()
                ? Repeat.redrawUntilFresh(parts, genType, drawAt)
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
   * the slots its length deal gave it. Both decks are read by population index, so a longer run
   * deals the same slots to the same rows.
   */
  static List<String> buildLayout(
      Repeat.Spec spec,
      List<String> values,
      long[] weights,
      int count,
      PerRow.Stream stream,
      String seed,
      String streamId,
      Modifier modify,
      ElementFlag flag,
      List<String> flagTextOut) {
    Repeat.Deal deal = Repeat.deal(spec, seed, streamId);
    Deck deck = Deck.of(weights, Permute.key(seed, streamId));
    // `distinct` leaves the deck behind: a row that must not repeat itself has to CHOOSE from the
    // pool, and a choice cannot be read off a dealt slot. One uniform per pick off the row's own
    // stream, budgeted at the maximum length, so the row still resolves alone.
    ElementDraw distinctAt = spec.distinct() ? elementUniforms(seed, streamId, "#dist", spec.max()) : null;
    double[] distinctWeights = spec.distinct() ? asDoubles(weights) : null;

    List<String> out = new ArrayList<>(count);
    for (int i = 0; i < count; i++) {
      int row = stream == null ? i : stream.rowAt(i);
      Repeat.Slots slots = deal.at(stream == null ? i : stream.popAt(i));
      int keep = slots.keep();
      List<String> raws;
      if (distinctAt != null) {
        int[] at = {0};
        raws =
            Repeat.drawDistinct(
                values,
                distinctWeights,
                keep,
                () -> distinctAt.at(row, at[0]++),
                "the value list");
      } else {
        raws = new ArrayList<>(keep);
        for (int k = 0; k < keep; k++) {
          int v = deck.categoryAt(slots.start() + k);
          raws.add(v < values.size() ? values.get(v) : "");
        }
      }
      List<String> parts = new ArrayList<>(raws.size());
      for (int k = 0; k < raws.size(); k++) {
        parts.add(modify == null ? raws.get(k) : modify.apply(row, raws.get(k), k));
      }
      out.add(Repeat.join(parts, spec));
      // The label of each element, parallel to the values, exactly as a drawn repeat labels its
      // own. This path used to leave the flag column empty.
      if (flag != null && flagTextOut != null) {
        List<String> marks = new ArrayList<>(raws.size());
        for (int k = 0; k < raws.size(); k++) {
          marks.add(String.valueOf(flag.at(row, raws.get(k), k)));
        }
        flagTextOut.add(String.join(spec.separator(), marks));
      }
    }
    return out;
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
    if (name == null || name.trim().isEmpty() || anomaly == null) {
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
   * so which uniform element k gets does not depend on how long its row turned out.
   */
  static ElementDraw elementUniforms(String seed, String streamId, String purpose, int budget) {
    String id = streamId + purpose;
    Map<Integer, double[]> cache = new HashMap<>(1);
    return (row, k) -> {
      double[] drawn = cache.get(row);
      if (drawn == null) {
        drawn = Seekable.uniforms(seed, id, row, budget);
        cache.clear();
        cache.put(row, drawn);
      }
      return k < drawn.length ? drawn[k] : 1.0;
    };
  }

  /** The uniform element {@code k} of {@code row} gets. */
  interface ElementDraw {
    double at(int row, int k);
  }
}
