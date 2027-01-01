package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.distribution.Deck;
import io.github.nickliapin.tdc.engine.Modifiers.RawList;
import io.github.nickliapin.tdc.generators.Repeat;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.prng.Permute;
import io.github.nickliapin.tdc.prng.Prng;
import io.github.nickliapin.tdc.prng.Seekable;
import java.util.ArrayList;
import java.util.List;
import java.util.function.Function;
import java.util.function.IntFunction;
import java.util.function.LongFunction;
import java.util.function.Supplier;

/**
 * {@code repeat=} built in memory the way the streaming engine builds it.
 *
 * <p>A repeating column has two deals, not one. How MANY values a row keeps is dealt from the
 * lengths deck ({@code #replen}, see {@link Repeat#deal}), by the row's number among the column's
 * rows — its position here. What those values ARE then depends on the generator: a list is dealt
 * from a values deck over the slot space and read at the row's slots — and so is a pack whose body
 * keeps a share — while anything drawn takes one seekable sub-stream per element, {@code #e0},
 * {@code #e1}, and so on, with whatever share it declares dealt over the slots (see {@link
 * RepeatShares}).
 *
 * <p>Both halves are keyed by {@code (seed, streamId)} and mirror the reference's {@code
 * repeat-keyed.ts}. A build with nothing to key by — an inline generator inside a pack body — is
 * handed a key drawn from its PRNG (see {@link PerRow#layoutDraws}) and takes the same road.
 *
 * <p>Every method here answers with the elements as they were drawn, a position at a time and in
 * order. What happens to them afterwards is in {@link Modifiers}.
 */
final class RepeatKeyed {

  private RepeatKeyed() {}

  /**
   * What one element of a repeating column is built from.
   *
   * @param gen the generator that draws it
   * @param row the row it stands on
   * @param streamId its own stream, and {@code prng} the draws of it
   */
  record Element(Config.Gen gen, int row, String streamId, Prng.Sfc32 prng) {}

  /**
   * A repeating column of DRAWN values.
   *
   * <p>Element k of a row comes off the row's own {@code #e{k}} stream, so the row still resolves
   * alone — which is also what lets a worker render a range of rows without seeing the rest.
   */
  static IntFunction<RawList> ofDraws(
      Config.Gen gen,
      Repeat.Deal deal,
      PerRow.Stream stream,
      PerRow.Draws key,
      int regexMaxLength,
      Function<Element, String> build) {
    String seed = key.seed();
    Config.Gen single = new Config.Gen(gen.type(), Repeat.without(gen.attrs()));
    LongFunction<Config.Gen> groupAt = RepeatShares.lengthGroupAt(single, seed, key.id());
    Supplier<Config.ElementWalk> walks =
        RepeatShares.elementWalks(single, regexMaxLength, seed, key.id());
    return position -> {
      int row = stream == null ? position : stream.rowAt(position);
      Repeat.Slots slots =
          groupAt == null ? new Repeat.Slots(deal.keepAt(position), 0) : deal.at(position);
      List<Config.Gen> elements = new ArrayList<>(slots.keep());
      for (int k = 0; k < slots.keep(); k++) {
        Config.HeldElement dealt = gen.held() == null ? null : gen.held().get(k);
        Config.Gen own =
            dealt != null && dealt.gen() != null
                ? dealt.gen()
                : groupAt == null ? single : groupAt.apply(slots.start() + k);
        // A walk is asked for once per element, in the order of the file.
        if (walks != null && (dealt == null || dealt.walk() == null)) {
          dealt = new Config.HeldElement(null, walks.get(), null, null, "");
        }
        elements.add(
            dealt == null ? own : new Config.Gen(own.type(), own.attrs(), List.of(dealt)));
      }
      Modifiers.Again again =
          (k, suffix) -> {
            String id = key.id() + "#e" + k + suffix;
            return build.apply(
                new Element(elements.get(k), row, id, Seekable.generator(seed, id, row)));
          };
      List<String> raws = new ArrayList<>(elements.size());
      for (int k = 0; k < elements.size(); k++) {
        raws.add(again.at(k, ""));
      }
      return new RawList(raws, again);
    };
  }

  /**
   * A repeating column of LISTED values.
   *
   * <p>The values deck is dealt over the slot space — every element of every row — and a row reads
   * the slots its length deal gave it. Both decks are read by the row's number in its group, so a
   * longer run deals the same slots to the same rows.
   */
  static IntFunction<RawList> ofListed(
      List<String> values,
      long[] weights,
      Repeat.Spec spec,
      Repeat.Deal deal,
      PerRow.Stream stream,
      PerRow.Draws key) {
    if (spec.distinct()) {
      return position ->
          new RawList(
              chosen(
                  values, weights, spec, deal.keepAt(position), key,
                  stream == null ? position : stream.rowAt(position)));
    }
    Deck deck = Deck.of(weights, Permute.key(key.seed(), key.id()));
    return position -> new RawList(dealt(values, deck, deal.at(position)));
  }

  /** The values a deck dealt the slots of a row. */
  static List<String> dealt(List<String> values, Deck deck, Repeat.Slots slots) {
    List<String> raws = new ArrayList<>(slots.keep());
    for (int k = 0; k < slots.keep(); k++) {
      int v = deck.categoryAt(slots.start() + k);
      raws.add(v < values.size() ? values.get(v) : "");
    }
    return raws;
  }

  /**
   * The elements of a row under {@code distinct="true"}, for every engine.
   *
   * <p>{@code distinct} leaves the deck behind: a row that must not repeat itself has to CHOOSE from
   * the pool, and a choice cannot be read off a dealt slot. One uniform per pick off the row's own
   * {@code #dist} stream, budgeted at the maximum length, so the row still resolves alone.
   */
  static List<String> chosen(
      List<String> values,
      long[] weights,
      Repeat.Spec spec,
      int keep,
      PerRow.Draws key,
      int row) {
    double[] draws = Seekable.uniforms(key.seed(), key.id() + "#dist", row, spec.max());
    int[] at = {0};
    return Repeat.drawDistinct(
        values,
        asDoubles(weights),
        keep,
        () -> at[0] < draws.length ? draws[at[0]++] : 1.0,
        "the value list");
  }

  /**
   * A repeating column over a pack whose BODY keeps a share of its own.
   *
   * <p>{@code overSlots} builds the body over the slots, one cell per element, and a row reads the
   * slots its length deal gave it. Built an element at a time, the share came down to chance.
   */
  static IntFunction<RawList> ofBody(
      Repeat.Deal deal, int count, IntFunction<List<String>> overSlots) {
    Repeat.Slots end = count > 0 ? deal.at(count - 1) : new Repeat.Slots(0, 0);
    int slots = Math.toIntExact(end.start() + end.keep());
    List<String> cells = slots == 0 ? List.of() : overSlots.apply(slots);
    return position -> {
      Repeat.Slots own = deal.at(position);
      int from = Math.toIntExact(own.start());
      return new RawList(cells.subList(from, from + own.keep()));
    };
  }

  /** Integer deck weights as the doubles a weighted pick without replacement reads. */
  private static double[] asDoubles(long[] weights) {
    double[] out = new double[weights.length];
    for (int i = 0; i < weights.length; i++) {
      out[i] = weights[i];
    }
    return out;
  }
}
