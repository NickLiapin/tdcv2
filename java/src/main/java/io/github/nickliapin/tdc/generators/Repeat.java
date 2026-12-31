package io.github.nickliapin.tdc.generators;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.lib.Numbers;
import io.github.nickliapin.tdc.distribution.Deck;
import io.github.nickliapin.tdc.distribution.Tally;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.prng.Permute;
import io.github.nickliapin.tdc.sequence.DistinctRepair;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import java.util.function.Function;
import java.util.function.Predicate;

/**
 * {@code repeat="N"} or {@code repeat="A..B"} — several values in one cell instead of one.
 *
 * <p>A customer with three orders, a post with a handful of tags. The values are joined by
 * {@code separator} in text output, and {@code each=} on a line walks them.
 *
 * <p>The whole difficulty is that a row has to be computable without computing the rows before
 * it. A variable number of values would mean a variable number of draws, which breaks that. The
 * way out is to decide the <b>lengths first</b>, dealt from a deck: every window of rows then
 * holds a known number of value slots, so nothing is generated and discarded, and a row finds its
 * slice by adding up the lengths of its own window alone — see {@link #deal}.
 *
 * <p>Deciding lengths first also keeps {@code percent=} exact. The obvious alternative — give
 * every row {@code max} slots and throw away the extras — spends quota on the discarded slots,
 * and a declared 50/50 split quietly stops coming out 50/50.
 */
public final class Repeat {

  /** A ceiling, so one careless attribute cannot make a run a thousand times slower. */
  public static final int MAX_REPEAT = 64;

  public static final String DEFAULT_SEPARATOR = ",";

  /** Bounded retries before a {@code distinct} draw admits it cannot find a fresh value. */
  public static final int DISTINCT_MAX_TRIES = 64;

  /**
   * @param distinct {@code distinct=}: the row's values are drawn WITHOUT replacement.
   *     <p>This changes the regime the column is built in, which is why {@code percent} is
   *     refused beside it. Ordinarily a listed column deals its values from a deck, exact in
   *     every window; under {@code distinct} it draws per row instead, because holding an
   *     exact quota AND a per-row guarantee at once costs either streaming or the
   *     randomness of the sample. Frequencies stay approximate, rows stay independent.
   */
  /**
   * @param lengths {@code lengths=}: the share of rows that get each possible length, {@code min}
   *     first, or {@code null} for an even split.
   *     <p>Without it every length is equally likely, and exactly so — the lengths are dealt from
   *     a deck of equal weights, which is the wrong shape for every real one-to-many relationship. The
   *     shares live HERE, in the spec, rather than in a per-row draw: a per-row count would make a
   *     row's draws depend on the rows before it.
   */
  public record Spec(
      int min,
      int max,
      String separator,
      String accumulate,
      boolean distinct,
      double[] lengths) {

    /** The same list with room for {@code most} elements. */
    public Spec upTo(int most) {
      return new Spec(min, most, separator, accumulate, distinct, lengths);
    }
  }

  private Repeat() {}

  /** {@code null} when the generator has no {@code repeat}, which is the ordinary case. */
  public static Spec parse(Map<String, String> attrs) {
    String raw = attrs.get("repeat");
    if (raw == null || Whitespace.trim(raw).isEmpty()) {
      return null;
    }
    String text = Whitespace.trim(raw);
    int dots = text.indexOf("..");
    String minText = dots < 0 ? text : Whitespace.trim(text.substring(0, dots));
    String maxText = dots < 0 ? text : Whitespace.trim(text.substring(dots + 2));

    int min = whole(minText, raw, "minimum");
    int max = whole(maxText, raw, "maximum");
    if (min < 0) {
      throw new IllegalArgumentException("repeat: minimum of \"" + raw + "\" must not be negative");
    }
    if (max < min) {
      throw new IllegalArgumentException(
          "repeat: \"" + raw + "\" has its maximum below its minimum");
    }
    if (max > MAX_REPEAT) {
      throw new IllegalArgumentException(
          "repeat: maximum of \"" + raw + "\" must not exceed " + MAX_REPEAT);
    }
    return new Spec(
        min,
        max,
        attrs.getOrDefault("separator", DEFAULT_SEPARATOR),
        Accumulate.read(attrs),
        readDistinct(attrs),
        parseLengths(attrs.get("lengths"), min, max));
  }

  /**
   * {@code lengths="40,25,15,10,7,3"} — one share per possible length, {@code min} first.
   *
   * <p>One share per length and a sum of 100, both refused rather than repaired: a fan-out written
   * with five shares for six lengths is a config whose author is thinking of a different range,
   * and quietly filling the sixth in would hide that.
   */
  public static double[] parseLengths(String raw, int min, int max) {
    String text = raw == null ? "" : Whitespace.trim(raw);
    if (text.isEmpty()) {
      return null;
    }
    List<String> parts = new ArrayList<>();
    for (String piece : text.split(",", -1)) {
      String trimmed = Whitespace.trim(piece);
      if (!trimmed.isEmpty()) {
        parts.add(trimmed);
      }
    }
    int groups = Math.max(1, max - min + 1);
    if (parts.size() != groups) {
      throw new IllegalArgumentException(
          "lengths: "
              + parts.size()
              + " share(s) for "
              + groups
              + " possible length(s) — repeat=\""
              + min
              + ".."
              + max
              + "\" can produce "
              + min
              + " to "
              + max
              + " values, so it needs one share for each");
    }
    double[] values = new double[parts.size()];
    for (int i = 0; i < parts.size(); i++) {
      double value;
      try {
        value = Numbers.decimal(parts.get(i));
      } catch (NumberFormatException e) {
        throw new IllegalArgumentException(
            "lengths: share for length " + (min + i) + " is not a number >= 0");
      }
      if (Double.isNaN(value) || Double.isInfinite(value) || value < 0) {
        throw new IllegalArgumentException(
            "lengths: share for length " + (min + i) + " is not a number >= 0");
      }
      values[i] = value;
    }
    double total = 0;
    for (double value : values) {
      total += value;
    }
    if (Math.abs(total - 100.0) > 1e-9) {
      throw new IllegalArgumentException(
          "lengths: shares sum to " + io.github.nickliapin.tdc.lib.Numbers.toText(total)
              + ", expected 100");
    }
    return values;
  }

  /** How many values a row keeps, and the first value slot it reads. */
  public record Slots(int keep, long start) {}

  /** The shares of the lengths of a repeat, the shortest first, as a deck's integer weights. */
  public static long[] lengthWeights(Spec spec) {
    return spec.lengths() != null
        ? Deck.decimalWeights(spec.lengths())
        : Deck.equalWeights(spec.max() - spec.min() + 1);
  }

  /** The lengths deck of a repeat and the slot arithmetic over it. */
  public interface Deal {
    /** The row at population index {@code p}: how many values it keeps, and its first slot. */
    Slots at(long p);

    /** How many values it keeps, for a reader that has no use for the slots. */
    int keepAt(long p);
  }

  /**
   * Lengths first, then filling — the deal that makes a VARIABLE repeat keep exact percentages.
   *
   * <p>The naive way gives every row {@code max} slots and throws away the ones past {@code N}.
   * The discarded slots already consumed values, so the declared split stops coming out exact.
   * Dealing the lengths first removes the waste: the lengths deck (stream {@code #replen}) gives
   * every window of {@code W} rows exactly {@code q_j} rows of length {@code min + j}, so the
   * window holds a known {@code L_W = Σ q_j · (min + j)} value slots, and the values deck is dealt
   * over those slots.
   *
   * <p>The slots follow the rows of the file: a row's first slot is the number of values the rows
   * above it keep, {@code w · L_W} plus the length of each earlier row of window {@code w}. So the
   * values, read down the file, are the deck's cards in order, and every hundred of them holds each
   * share exactly. The sum never reads a row below, so it is the same in a run of any length.
   */
  public static Deal deal(Spec spec, String seed, String streamId) {
    int lengths = spec.max() - spec.min() + 1;
    Deck deck = Deck.of(lengthWeights(spec), Permute.key(seed, streamId + "#replen"));
    int[] values = new int[lengths];
    for (int j = 0; j < lengths; j++) {
      values[j] = spec.min() + j;
    }
    // One count over every row, to which a row adds the number of values it keeps.
    Tally slots = Tally.of(deck, 1, new int[lengths], values);
    return new Deal() {
      @Override
      public Slots at(long p) {
        return new Slots(keepAt(p), slots.before(p));
      }

      @Override
      public int keepAt(long p) {
        return spec.min() + slots.card(p);
      }
    };
  }

  /** The same attributes without {@code repeat}, for building one element at a time. */
  public static Map<String, String> without(Map<String, String> attrs) {
    Map<String, String> out = new java.util.LinkedHashMap<>(attrs);
    out.remove("repeat");
    return out;
  }

  /**
   * Split a cell back into the elements {@code each=} walks.
   *
   * <p>An empty cell is an empty list, not a list holding one blank. Splitting {@code ""} would
   * invent a phantom element and emit an order row for a customer who placed none.
   */
  /**
   * The last step every repeat list goes through: accumulate, then join.
   *
   * <p>One method rather than three copies because there are three places a list becomes a cell —
   * one in the in-memory engine and two in the streaming one — and a running total that appeared
   * on one engine and not the other is the failure this shape prevents.
   */
  public static String join(List<String> parts, Spec spec) {
    List<String> running =
        spec.accumulate() == null ? parts : Accumulate.apply(parts, spec.accumulate());
    return String.join(spec.separator(), running);
  }

  /**
   * A cell back into its elements — a literal split, since a separator is data.
   *
   * <p>An empty cell is an EMPTY LIST, not a list holding one blank. A list joined with nothing is
   * cut into its characters, no other seam being left: whole CODE POINTS, the unit {@code len}
   * counts and {@code split(X, '')} cuts by, so an emoji stays in one piece.
   */
  public static List<String> split(String cell, String separator) {
    if (cell == null || cell.isEmpty()) {
      return List.of();
    }
    if (separator.isEmpty()) {
      return cell.codePoints().mapToObj(Character::toString).toList();
    }
    return List.of(cell.split(java.util.regex.Pattern.quote(separator), -1));
  }

  /**
   * The key for one element: card {@code card} (1-based), position {@code position} (1-based).
   *
   * <p>Each card owns a block of {@code stride} keys and each list owns a lane inside it. Both
   * parts are needed — a config with two repeating sequences writes both into the same child
   * table, and one shared counter would make their keys collide.
   *
   * <p>Derived from the card index alone, so a row still resolves without knowing anything about
   * the rows before it. That leaves gaps when a card holds fewer elements than its list allows,
   * which is the deliberate trade: keys that increase down the file read better in a dump than
   * gapless keys that jump around.
   */
  public static long itemKey(int card, int position, int lane, int stride) {
    return (long) (card - 1) * stride + lane + position;
  }

  private static int whole(String text, String raw, String label) {
    try {
      return Numbers.whole(text);
    } catch (NumberFormatException e) {
      throw new IllegalArgumentException(
          "repeat: " + label + " of \"" + raw + "\" must be a whole number");
    }
  }

  /** {@code distinct="true"}. Anything but the two words is refused by the validator. */
  public static boolean readDistinct(Map<String, String> attrs) {
    return "true".equals(Whitespace.trim(attrs.getOrDefault("distinct", "")));
  }

  /**
   * Draw {@code keep} DIFFERENT values from a weighted list, one uniform per pick.
   *
   * <p>Weights survive — a frequent name is still likelier to be picked first — but the exact
   * whole-run quota does not, which is the documented price of {@code distinct} and the reason
   * {@code percent} may not appear beside it.
   *
   * <p>Running out throws rather than returning a short list: a cell quietly shorter than
   * {@code repeat} asked for is the silent-and-wrong outcome the feature exists to prevent.
   */
  public static List<String> drawDistinct(
      List<String> values,
      double[] weights,
      int keep,
      java.util.function.DoubleSupplier nextUniform,
      String describePool) {
    if (keep > values.size()) {
      throw new IllegalArgumentException(
          "repeat with distinct=\"true\" asks for "
              + keep
              + " different values, but "
              + describePool
              + " holds only "
              + values.size());
    }

    // Weighted draw without replacement: pick against the remaining weight, then swap the
    // winner out with the last live candidate. What remains is a pure function of the picks
    // already made, so the draw stays deterministic.
    List<String> pool = new ArrayList<>(values);
    double[] w = new double[values.size()];
    for (int i = 0; i < w.length; i++) {
      w[i] = weights != null && weights.length == values.size() ? weights[i] : 1.0;
    }
    double total = 0;
    for (double x : w) {
      if (x > 0) {
        total += x;
      }
    }

    List<String> out = new ArrayList<>(keep);
    for (int picked = 0; picked < keep; picked++) {
      int size = pool.size() - picked;
      int index = size - 1;
      if (total > 0) {
        double target = nextUniform.getAsDouble() * total;
        for (int i = 0; i < size; i++) {
          target -= Math.max(0, w[i]);
          if (target < 0) {
            index = i;
            break;
          }
        }
      } else {
        index = Math.min(size - 1, (int) (nextUniform.getAsDouble() * size));
      }
      String chosen = pool.get(index);
      out.add(chosen);
      total -= Math.max(0, w[index]);
      int last = size - 1;
      pool.set(index, pool.get(last));
      w[index] = w[last];
      pool.set(last, chosen);
    }
    return out;
  }

  /**
   * Ask {@code draw} for a value that is not already in {@code seen}.
   *
   * <p>A drawn generator has no pool to draw down, so {@code distinct} is rejection sampling.
   * {@code draw} receives the sub-stream suffix: empty for the first attempt (so a config
   * WITHOUT {@code distinct} reads the very same stream), then {@code r1}, {@code r2} and so on.
   *
   * <p>An element {@code missing=} blanked is not a value: it repeats freely, and is no answer to a
   * collision.
   *
   * <p>Exhausting the tries throws rather than returning a duplicate or a short list.
   * {@code regex="[01]"} under {@code repeat="5"} cannot be satisfied by anything, and saying so
   * is the entire point of the attribute.
   */
  public static String redrawUntilFresh(
      List<String> seen, Config.Gen gen, Function<String, String> draw) {
    return redrawUntilFreshAt(seen, gen, draw)[0];
  }

  /**
   * The same loop, reporting WHICH sub-stream won, as {@code [value, suffix]}.
   *
   * <p>The anomaly flag needs this. A flag is resolved by re-running the element's draw and
   * asking whether it spiked — and under {@code distinct} the value that survived may have come
   * from {@code r3} rather than the first attempt. Resolving the flag on the first attempt would
   * describe a value that was thrown away: the list would say {@code false} beside a number that
   * plainly spiked, which is worse than no flag at all.
   */
  public static String[] redrawUntilFreshAt(
      List<String> seen, Config.Gen gen, Function<String, String> draw) {
    Predicate<String> missed = DistinctRepair.missingTextOf(List.of(gen));
    String first = draw.apply("");
    if (missed.test(first) || !seen.contains(first)) {
      return new String[] {first, ""};
    }
    DistinctRepair.Fresh<Element> fresh =
        DistinctRepair.redrawFresh(
            seen::contains,
            missed,
            DISTINCT_MAX_TRIES,
            attempt -> new Element(draw.apply("r" + attempt)));
    if (fresh.drawn() == null) {
      throw new IllegalArgumentException(
          "repeat with distinct=\"true\" could not find "
              + (seen.stream().filter(missed.negate()).count() + 1)
              + " different values for <gen type=\""
              + gen.type()
              + "\"> after "
              + fresh.attempt()
              + " tries — the generator does not produce that many");
    }
    return new String[] {fresh.drawn().value(), "r" + fresh.attempt()};
  }

  /** An element of a list, drawn again. */
  private record Element(String value) implements DistinctRepair.HasValue {}
}
