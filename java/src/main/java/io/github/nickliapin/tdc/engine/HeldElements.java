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

/**
 * What the elements of a cell were dealt, for a cell that is drawn again.
 *
 * <p>Two generators deal a share to each value they draw: a weighted choice in an {@code
 * advanced_regex}, {@code (?%{70:RU;30:US})-[0-9]}, and the length groups of a number in a list
 * ({@link RepeatShares}). When a {@code <distinct>} or a {@code <uniq>} finds the text of a cell
 * taken, the digits may be drawn again and the share may not. So the generator that draws the cell
 * again is told what each of its elements was dealt ({@link Config.Gen#held}): the branches, or the
 * length group.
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
      int regexMaxLength,
      IntUnaryOperator rowAt,
      Repeat.Deal lengths) {}

  /** Does this generator deal a share to its elements? */
  static boolean dealsTo(Config.Gen gen) {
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
  static IntFunction<List<Config.HeldElement>> of(Config.Gen gen, Column column) {
    if (!dealsTo(gen)) {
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
    LongFunction<Config.Gen> groupAt = RepeatShares.lengthGroupAt(single, seed, streamId);
    if (groupAt != null) {
      return place -> {
        Repeat.Slots slots = deal.at(place);
        List<Config.HeldElement> held = new ArrayList<>(slots.keep());
        for (int k = 0; k < slots.keep(); k++) {
          Config.Gen group = groupAt.apply(slots.start() + k);
          held.add(new Config.HeldElement(group, null, group.attr("length", "")));
        }
        return held;
      };
    }
    Supplier<Config.ElementWalk> walks =
        RepeatShares.elementWalks(single, column.regexMaxLength(), seed, streamId);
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
            held.add(new Config.HeldElement(null, walk, walk.path()));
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
