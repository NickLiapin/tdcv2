package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.distribution.Deck;
import io.github.nickliapin.tdc.generators.AdvancedRegexGen;
import io.github.nickliapin.tdc.generators.NumberGen;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.prng.Permute;
import io.github.nickliapin.tdc.prng.Prng;
import java.util.List;
import java.util.function.Function;
import java.util.function.LongFunction;
import java.util.function.Supplier;

/**
 * The shares a repeating column deals over its ELEMENTS.
 *
 * <p>A declared share is exact on every hundred of whatever is numbered. Without {@code repeat=}
 * that is the rows of the column; with it, the elements, counted down the file: a row's first
 * element stands at the number of elements the rows above it keep (see {@link
 * io.github.nickliapin.tdc.generators.Repeat#deal}). A {@code text} list and a weighted pack have
 * always been dealt so. Three shares are not lists and used to be decided for one element at a
 * time, off the element's own draws, so 70/30 over 2,000 elements came out 1429/571: the length
 * groups of a number, a weighted choice in an advanced_regex, and a share kept inside a pack's own
 * body.
 *
 * <p>What an element DRAWS — the digits, the characters of a class — still comes off its own
 * {@code #e{k}} stream; only the share moves to the slot. Under {@code distinct="true"} a pack's
 * body stays with the element: a cell that may not repeat a value has to choose, as it does over a
 * list.
 */
final class RepeatShares {

  private RepeatShares() {}

  /**
   * The generator that draws the element at a slot: the number, held to the length group the slot
   * was dealt. Null when the lengths are no share.
   *
   * <p>The deck is the one a column without {@code repeat=} reads at its rows.
   */
  static LongFunction<Config.Gen> lengthGroupAt(Config.Gen gen, String seed, String streamId) {
    List<NumberGen.LengthChoice> lengths =
        "number".equals(gen.type()) ? NumberGen.weightedLengthChoices(gen.attrs()) : null;
    if (lengths == null || lengths.size() < 2) {
      return null;
    }
    Deck deck =
        Deck.of(
            Deck.percentWeights(gen.attrs().get("percent"), lengths.size()),
            Permute.key(seed, streamId + "#lenpct"));
    List<Config.Gen> held =
        lengths.stream()
            .map(group -> new Config.Gen(gen.type(), NumberGen.withLength(gen.attrs(), group)))
            .toList();
    return slot -> held.get(deck.categoryAt(slot));
  }

  /**
   * One walk per element of a repeating pattern that holds a weighted choice — see {@link
   * AdvancedRegexGen#elementWalks}. Null for any other generator.
   */
  static Supplier<Function<Prng.Sfc32, String>> elementWalks(
      Config.Gen gen, int documentMaxLength, String seed, String streamId) {
    return "advanced_regex".equals(gen.type())
        ? AdvancedRegexGen.elementWalks(gen.attrs(), documentMaxLength, seed, streamId)
        : null;
  }
}
