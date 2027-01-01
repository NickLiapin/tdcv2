package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.generators.AdvancedRegexGen;
import io.github.nickliapin.tdc.generators.NumberGen;
import io.github.nickliapin.tdc.generators.Repeat;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.prng.Seekable;
import java.util.ArrayList;
import java.util.List;
import java.util.function.IntFunction;
import java.util.function.IntUnaryOperator;
import java.util.function.LongFunction;
import java.util.function.Supplier;
import java.util.stream.LongStream;

/**
 * What the elements of a cell were dealt, for a cell that is drawn again.
 *
 * <p>Three generators deal a share to each value they draw: a weighted choice in an {@code
 * advanced_regex}, {@code (?%{70:RU;30:US})-[0-9]}, the length groups of a number in a list
 * ({@link RepeatShares}), and a pack whose body keeps a share ({@link PackRedraw}). When a {@code <distinct>} or a {@code <uniq>} finds the text of a cell
 * taken, the digits may be drawn again and the share may not. So the generator that draws the cell
 * again is told what each of its elements was dealt ({@link Config.Gen#held}): the branches, the
 * length group, or the place in the body.
 *
 * <p>{@code anomaly=} and {@code missing=} are shares as well, and deal a spike or a blank to each
 * value of any generator ({@link Modifiers}). The element drawn again keeps those too.
 *
 * <p>It is worked out when a cell is drawn again and not before: most columns never need it. A
 * length group follows from the element's number alone; the branches of a pattern do not, since
 * which rows reach a choice under a repeat is decided by the rows above, and the column is walked
 * once more. The port of the reference's {@code sequence/held-elements.ts}.
 */
final class HeldElements {

  private HeldElements() {}

  /**
   * The column whose cells are drawn again.
   *
   * @param rowAt the row at a place of the column: its places are numbered as its decks number them
   * @param lengths the lengths something wider than the column dealt; null when it deals its own
   */
  record Column(
      String seed,
      String streamId,
      PackGenerator.Run run,
      IntUnaryOperator rowAt,
      Repeat.Deal lengths) {}

  /** What the elements of the cell at a place of a column were dealt. */
  interface HeldAt {

    /**
     * @param eligible whether {@code missing_when=} picked the value of the cell, where the
     *     condition asks about the value: see {@link Config.Fate#eligible}; null anywhere else
     */
    List<Config.HeldElement> at(int place, Boolean eligible);
  }

  /** Does this generator deal a share to its elements? */
  static boolean dealsTo(Config.Gen gen, DistinctShares.Lists known) {
    return Modifiers.dealsFates(gen) || dealsToDraws(gen, known);
  }

  /** Is a share of it decided before the element is drawn? */
  private static boolean dealsToDraws(Config.Gen gen, DistinctShares.Lists known) {
    if ("template".equals(gen.type())) {
      return PackRedraw.laysOutBody(gen, known);
    }
    if ("advanced_regex".equals(gen.type())) {
      return AdvancedRegexGen.hasWeightedChoice(gen.attr("value", ""));
    }
    if (!"number".equals(gen.type()) || Repeat.parse(gen.attrs()) == null) {
      return false;
    }
    List<NumberGen.LengthChoice> lengths = NumberGen.weightedLengthChoices(gen.attrs());
    return lengths != null && lengths.size() > 1;
  }

  /** What the elements of the cell at a place were dealt; null for any other generator. */
  static HeldAt of(Config.Gen gen, Column column) {
    IntFunction<List<Config.HeldElement>> drawnAt = drawnElements(gen, column);
    if (!Modifiers.dealsFates(gen)) {
      return drawnAt == null ? null : (place, eligible) -> drawnAt.apply(place);
    }
    FatesAt fatesAt = fatesOf(gen, column);
    return (place, eligible) -> {
      List<Config.Fate> fates = fatesAt.at(place, eligible);
      if (drawnAt == null) {
        return fates.stream().map(Config.HeldElement::of).toList();
      }
      List<Config.HeldElement> drawn = drawnAt.apply(place);
      List<Config.HeldElement> held = new ArrayList<>(fates.size());
      for (int k = 0; k < fates.size(); k++) {
        held.add(drawn.get(k).with(fates.get(k)));
      }
      return held;
    };
  }

  /** What {@code anomaly=} and {@code missing=} dealt the elements of the cell at a place. */
  private interface FatesAt {
    List<Config.Fate> at(int place, Boolean eligible);
  }

  /**
   * A cell that holds one value and is drawn again was not left blank; an element of a list may have
   * been, and stays so.
   */
  private static FatesAt fatesOf(Config.Gen gen, Column column) {
    Modifiers.FateDecks decks =
        Modifiers.of(gen).fateDecks(() -> new PerRow.Draws(column.seed(), column.streamId()));
    Repeat.Spec repeat = Repeat.parse(gen.attrs());
    if (repeat == null) {
      return (place, eligible) ->
          List.of(new Config.Fate(decks.spiked().test(place), false, eligible));
    }
    Repeat.Deal deal =
        column.lengths() != null
            ? column.lengths()
            : Repeat.deal(repeat, column.seed(), column.streamId());
    return (place, eligible) -> {
      Repeat.Slots slots = deal.at(place);
      return LongStream.range(slots.start(), slots.start() + slots.keep())
          .mapToObj(decks::fate)
          .toList();
    };
  }

  /** The part of it that says how the element is drawn. */
  private static IntFunction<List<Config.HeldElement>> drawnElements(
      Config.Gen gen, Column column) {
    PackGenerator.Run run = column.run();
    if (!dealsToDraws(gen, new DistinctShares.Lists(run.packs(), run.config(), run.baseDir()))) {
      return null;
    }
    String seed = column.seed();
    String streamId = column.streamId();
    Repeat.Spec repeat = Repeat.parse(gen.attrs());
    Config.Gen single =
        repeat == null ? gen : new Config.Gen(gen.type(), Repeat.without(gen.attrs()));
    Repeat.Deal deal =
        repeat == null || column.lengths() != null
            ? column.lengths()
            : Repeat.deal(repeat, seed, streamId);
    if ("template".equals(gen.type())) {
      PackRedraw.Redraw redraw = PackRedraw.redrawsOfBody(single, seed, streamId, run);
      if (redraw == null) {
        return null;
      }
      return place -> {
        Repeat.Slots slots = deal == null ? new Repeat.Slots(1, place) : deal.at(place);
        List<Config.HeldElement> held = new ArrayList<>(slots.keep());
        for (int k = 0; k < slots.keep(); k++) {
          int slot = Math.toIntExact(slots.start() + k);
          held.add(
              new Config.HeldElement(
                  null, null, stream -> redraw.at(slot, stream), null, String.valueOf(slot)));
        }
        return held;
      };
    }
    LongFunction<Config.Gen> groupAt = RepeatShares.lengthGroupAt(single, seed, streamId);
    if (groupAt != null) {
      return place -> {
        Repeat.Slots slots = deal.at(place);
        List<Config.HeldElement> held = new ArrayList<>(slots.keep());
        for (int k = 0; k < slots.keep(); k++) {
          Config.Gen group = groupAt.apply(slots.start() + k);
          held.add(new Config.HeldElement(group, null, null, null, group.attr("length", "")));
        }
        return held;
      };
    }
    Supplier<Config.ElementWalk> walks =
        RepeatShares.elementWalks(single, run.config().regexMaxLength(), seed, streamId);
    if (walks == null) {
      return null;
    }
    List<List<Config.HeldElement>> known = new ArrayList<>();
    return place -> {
      synchronized (known) {
        while (known.size() <= place) {
          int row = column.rowAt().applyAsInt(known.size());
          int keep = repeat == null ? 1 : deal.keepAt(known.size());
          List<Config.HeldElement> held = new ArrayList<>(keep);
          for (int k = 0; k < keep; k++) {
            Config.ElementWalk walk = walks.get();
            String stream = repeat == null ? streamId : streamId + "#e" + k;
            walk.draw(Seekable.generator(seed, stream, row));
            held.add(new Config.HeldElement(null, walk, null, null, walk.path()));
          }
          known.add(held);
        }
        return known.get(place);
      }
    };
  }

  /** The same for cells alike in what their elements were dealt. */
  static List<String> keyOf(List<Config.HeldElement> held) {
    return held == null ? List.of() : held.stream().map(Config.HeldElement::key).toList();
  }
}
