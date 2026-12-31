package io.github.nickliapin.tdc.generators;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.distribution.Deck;
import io.github.nickliapin.tdc.distribution.PercentMask;
import io.github.nickliapin.tdc.prng.Prng;
import io.github.nickliapin.tdc.prng.Random;
import io.github.nickliapin.tdc.lib.Numbers;
import java.math.BigInteger;
import java.util.ArrayList;
import java.util.Comparator;
import java.util.List;
import java.util.Map;
import java.util.function.IntFunction;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * {@code <gen type="number" .../>} — the numeric workhorse.
 *
 * <p>Four shapes, and which one runs depends on the attributes present:
 *
 * <ul>
 *   <li>{@code value="MIN..MAX"} — a uniform integer, inclusive at both ends
 *   <li>{@code value="bit"} — 0 or 1
 *   <li>{@code value="[A..B],[C..D]"} — pick a range, then a value inside it
 *   <li>{@code length="N"} with no {@code value} — a digit string, built one digit at a time
 * </ul>
 *
 * <p>The last shape is string-based rather than numeric on purpose: a 40-digit account number
 * has no business being a {@code long}, and building it digit by digit means the width is
 * whatever the config asked for instead of whatever the type allows.
 *
 * <p>Leading zeros come from the way the range was written. {@code value="0000..9999"} pads to
 * four; {@code value="0..9999"} does not. That reads as a formatting accident but it is the
 * documented rule, and it is how an existing config gets zero-padded ids without a second
 * attribute.
 */
public final class NumberGen {

  private static final Pattern RANGE =
      Pattern.compile("^S*(-?\\d+)S*\\.\\.S*(-?\\d+)S*$".replace("S", Whitespace.CLASS));
  private static final Pattern SINGLE = Pattern.compile("^-?\\d+$");
  private static final Pattern INT = Pattern.compile("^-?\\d+$");
  private static final Pattern LENGTH_RANGE = 
      Pattern.compile("^(\\d+)S*-S*(\\d+)$".replace("S", Whitespace.CLASS));

  /**
   * An inclusive integer range; {@code width} is how many DIGITS its bounds were written with when
   * one has a leading zero — {@code 007..012} is 3 — and 0 otherwise.
   */
  public record Range(long min, long max, int width) {}

  private record Interval(long min, long max) {}

  /** One entry of {@code length="2,10-12"}: a fixed width, or a range of them. */
  public record LengthChoice(int min, int max) {}

  private NumberGen() {}

  // The streaming engine reads `value=` again on every row; see TextMemo. Kept unmodifiable, so
  // no row can change the copy the next one gets.
  private static final io.github.nickliapin.tdc.lib.TextMemo<List<Range>> RANGES =
      new io.github.nickliapin.tdc.lib.TextMemo<>(source -> List.copyOf(parseRanges(source)));

  public static List<String> generate(Map<String, String> attrs, int count, Prng.Sfc32 prng) {
    String rangeSpec = Whitespace.trim(attrs.getOrDefault("value", ""));
    List<Range> ranges = rangeSpec.isEmpty() ? List.of() : RANGES.get(rangeSpec);

    boolean hasExplicitLength = attrs.get("length") != null;
    List<LengthChoice> lengthChoices =
        hasExplicitLength
            ? parseLengthChoices(attrs.get("length"))
            : ranges.isEmpty() ? List.of(new LengthChoice(1, 1)) : List.<LengthChoice>of();

    String firstZero = attrs.get("first_zero");
    boolean allowLeadingZero =
        firstZero != null ? Boolean.parseBoolean(Whitespace.trim(firstZero)) : !ranges.isEmpty() || !hasExplicitLength;

    String percent = attrs.get("percent");
    if (percent != null && lengthChoices.size() <= 1) {
      // Validates the mask and reports the same complaint the reference does. It cannot select
      // anything with one choice, but a mask that is wrong should still say so.
      PercentMask.expand(percent, lengthChoices.size());
    }

    String include = attrs.get("include");
    String exclude = attrs.get("exclude");
    boolean hasModifiers =
        (include != null && !Whitespace.trim(include).isEmpty()) || (exclude != null && !Whitespace.trim(exclude).isEmpty());
    List<Interval> allowed = null;
    int allowedWidth = 0;
    if (hasModifiers) {
      if (ranges.isEmpty()) {
        throw new IllegalArgumentException(
            "number generator: include/exclude require a numeric range in \"value\", e.g. value=\"0..9\"");
      }
      allowed = computeAllowed(ranges, include, exclude);
      allowedWidth = ranges.stream().mapToInt(Range::width).filter(w -> w > 0).findFirst().orElse(0);
    }

    int decimals = parseDecimals(attrs.get("decimals"));
    if (decimals > 0 && !ranges.isEmpty() && allowed == null) {
      IntRange grid = decimalGrid(ranges, decimals);
      List<String> out = new ArrayList<>(count);
      for (int i = 0; i < count; i++) {
        out.add(Numbers.withPoint(grid.draw(prng), decimals));
      }
      return out;
    }

    // Every number that is left is as likely as any other: `value="0..9" exclude="3"` is uniform
    // over the nine, so the intervals are drawn from as one set.
    IntRange left =
        allowed == null
            ? null
            : new IntRange(allowed.stream().map(iv -> IntRange.Span.of(iv.min(), iv.max())).toList());
    List<IntRange> spans =
        left == null ? ranges.stream().map(r -> IntRange.of(r.min(), r.max())).toList() : List.of();
    int widthLeft = allowedWidth;
    IntFunction<String> drawNumber =
        width -> {
          if (left != null) {
            return padded(left.draw(prng), width, widthLeft);
          }
          int picked = spans.size() == 1 ? 0 : Random.nextInt(prng, 0, spans.size());
          return padded(spans.get(picked).draw(prng), width, ranges.get(picked).width());
        };

    int[] widths = materializeWidths(count, lengthChoices, percent, prng);
    List<String> out = new ArrayList<>(count);
    for (int i = 0; i < count; i++) {
      int width = widths[i];
      if (ranges.isEmpty()) {
        out.add(digitString(width, allowLeadingZero, prng));
        continue;
      }
      // Bounded: a range like 0..0 with leading zeros forbidden has no answer, and looping forever
      // on an impossible config helps nobody.
      String text = drawNumber.apply(width);
      for (int guard = 0; !allowLeadingZero && leadsWithZero(text) && guard < 100; guard++) {
        text = drawNumber.apply(width);
      }
      out.add(text);
    }
    return out;
  }

  // ── what a typed column asks before the run ──────────────────────────────────────────────

  /**
   * Can this column print a zero in front of a value — {@code 007}, a width the config asked for?
   *
   * <p>An integer column would drop that zero, so a typed output keeps such a column as text. The
   * answer follows {@link #generate}: which width a value is padded to, and when none is.
   */
  public static boolean keepsLeadingZeros(Map<String, String> attrs) {
    if (!Whitespace.trim(attrs.getOrDefault("distribution", "")).isEmpty()) {
      return false;
    }
    String length = attrs.get("length");
    int asked =
        length == null
            ? 0
            : parseLengthChoices(length).stream().mapToInt(LengthChoice::max).max().orElse(0);
    String firstZero = attrs.get("first_zero");
    String value = Whitespace.trim(attrs.getOrDefault("value", ""));
    if (value.isEmpty()) {
      return asked > 1 && firstZero != null && !firstZero.equals("false");
    }

    List<Range> ranges = RANGES.get(value);
    String include = attrs.get("include");
    String exclude = attrs.get("exclude");
    boolean modified =
        (include != null && !Whitespace.trim(include).isEmpty()) || (exclude != null && !Whitespace.trim(exclude).isEmpty());
    if (!modified && parseDecimals(attrs.get("decimals")) > 0) {
      return false;
    }
    List<Range> spans = ranges;
    if (modified) {
      int shared = ranges.stream().mapToInt(Range::width).filter(w -> w > 0).findFirst().orElse(0);
      spans =
          computeAllowed(ranges, include, exclude).stream()
              .map(iv -> new Range(iv.min(), iv.max(), shared))
              .toList();
    }
    return spans.stream().anyMatch(span -> padsWithZeros(span, asked, firstZero));
  }

  private static boolean padsWithZeros(Range span, int asked, String firstZero) {
    // The two widths of `padded`: `length` counts the minus, a written range does not.
    int digits = asked > 0 ? asked : span.width();
    if (digits < 2) {
      return false;
    }
    BigInteger min = BigInteger.valueOf(span.min());
    BigInteger max = BigInteger.valueOf(span.max());
    BigInteger full =
        countFrom(min, max, BigInteger.TEN.pow(digits - 1))
            .add(
                countFrom(
                    max.negate(),
                    min.negate(),
                    BigInteger.TEN.pow(asked > 0 ? digits - 2 : digits - 1)));
    BigInteger shorter = max.subtract(min).add(BigInteger.ONE).subtract(full);
    // `first_zero="false"` draws again while the text starts with a zero, a hundred times at most:
    // enough unless most values are short, and never enough when all of them are.
    return "false".equals(firstZero) ? shorter.compareTo(full) > 0 : shorter.signum() > 0;
  }

  /** How many of the numbers min..max are {@code floor} or above. */
  private static BigInteger countFrom(BigInteger min, BigInteger max, BigInteger floor) {
    BigInteger from = min.max(floor);
    return max.compareTo(from) < 0 ? BigInteger.ZERO : max.subtract(from).add(BigInteger.ONE);
  }

  /** Is every value this column can draw above {@code floor}? */
  public static boolean everyValueAbove(Map<String, String> attrs, long floor) {
    String value = Whitespace.trim(attrs.getOrDefault("value", ""));
    return !value.isEmpty()
        && computeAllowed(RANGES.get(value), attrs.get("include"), attrs.get("exclude")).stream()
            .allMatch(interval -> interval.min() > floor);
  }

  // ── parsing ──────────────────────────────────────────────────────────────────────────────

  /**
   * The length groups {@code percent=} apportions between, or {@code null} when there is no
   * such split.
   *
   * <p>Which group a row lands in is an exact quota over the whole column, so the streaming
   * engine has to plan it rather than draw it — with one row to apportion, the largest share
   * takes everything and an 85/15 split silently becomes 100/0.
   */
  public static List<LengthChoice> weightedLengthChoices(Map<String, String> attrs) {
    String length = attrs.get("length");
    String percent = attrs.get("percent");
    if (length == null || percent == null || Whitespace.trim(percent).isEmpty()) {
      return null;
    }
    try {
      List<LengthChoice> choices = parseLengthChoices(length);
      return choices.size() > 1 ? choices : null;
    } catch (RuntimeException e) {
      // Not a length spec this engine can split on; the ordinary path will report it.
      return null;
    }
  }

  /**
   * What a value is TURNED INTO after it is drawn: spiked, blanked, re-spelled. A length group's
   * column applies these once, over the column, on the keyed {@code #anom}/{@code #miss} streams.
   */
  private static final java.util.Set<String> VALUE_MODIFIERS =
      java.util.Set.of(
          "anomaly", "anomaly_factor", "missing", "missing_as", "missing_when", "mask", "case");

  /**
   * The same attributes pinned to one length group, with {@code percent} dropped so the per-row
   * build cannot re-run the split it has already lost the context for.
   *
   * <p>The modifiers are dropped too. The column applies them to the digits this build returns,
   * and a build that applied them as well blanked and spiked twice: the streaming engine did, off
   * two different streams — a mask printed its separator twice, {@code 32--42}, and {@code
   * missing=} blanked about half the rows instead of the share asked for.
   */
  public static Map<String, String> pinLength(Map<String, String> attrs, LengthChoice group) {
    return withoutModifiers(withLength(attrs, group));
  }

  /** The same attributes, the value left as it is drawn. */
  public static Map<String, String> withoutModifiers(Map<String, String> attrs) {
    Map<String, String> out = new java.util.LinkedHashMap<>(attrs);
    out.keySet().removeAll(VALUE_MODIFIERS);
    return out;
  }

  /** The same attributes, which leave no cell blank. */
  public static Map<String, String> withoutMissing(Map<String, String> attrs) {
    Map<String, String> out = new java.util.LinkedHashMap<>(attrs);
    out.keySet().removeAll(List.of("missing", "missing_as", "missing_when"));
    return out;
  }

  /** The attributes held to ONE length group, modifiers and all: an element of a list takes its own. */
  public static Map<String, String> withLength(Map<String, String> attrs, LengthChoice group) {
    Map<String, String> out = new java.util.LinkedHashMap<>(attrs);
    out.remove("percent");
    out.put(
        "length",
        group.min() == group.max()
            ? String.valueOf(group.min())
            : group.min() + "-" + group.max());
    return out;
  }

  public static List<Range> parseRanges(String source) {
    String spec = Whitespace.trim(source);
    if (spec.isEmpty()) {
      throw new IllegalArgumentException("number generator: range is empty");
    }
    if ("bit".equals(spec)) {
      return List.of(new Range(0, 1, 0));
    }
    // Split, then parse each piece with an anchored pattern — never one regex over
    // the whole string. `^\\[\\s*([^\\]]+?)\\s*]` once said what the bracket form means,
    // but `\\s*` and `[^\\]]+?` can both match a space, so an unclosed bracket made the
    // engine try every way to divide the run between them: `value="["` followed by
    // four thousand spaces took a minute. A generator hanging on its own config is
    // not a slow path, it is a stopped program. Splitting on a comma is linear.
    List<Range> ranges = new ArrayList<>();
    for (String piece : spec.split(",", -1)) {
      ranges.add(parseRangeItem(piece, source));
    }
    return ranges;
  }

  /** One comma-separated piece: {@code 45}, {@code 34..89}, or either in brackets. */
  private static Range parseRangeItem(String piece, String source) {
    String item = Whitespace.trim(piece);
    if (item.startsWith("[")) {
      if (!item.endsWith("]")) {
        throw new IllegalArgumentException("number generator: invalid range list \"" + source + "\"");
      }
      item = Whitespace.trim(item.substring(1, item.length() - 1));
    }
    // A bracket left INSIDE a piece means the list itself is malformed — a missing
    // comma, as in `[1..9] [2..3]`. Saying "invalid range list" there is the useful
    // answer; falling through to the range parser names the symptom, not the cause.
    if (item.contains("[") || item.contains("]") || item.isEmpty()) {
      throw new IllegalArgumentException("number generator: invalid range list \"" + source + "\"");
    }
    // A bare number is the range of one point, so the drawing code, the uniq capacity
    // check and include/exclude all keep working on it unchanged.
    if (SINGLE.matcher(item).matches()) {
      return makeRange(item, item, item);
    }
    return parseRange(item);
  }

  private static Range parseRange(String range) {
    Matcher m = RANGE.matcher(range);
    if (!m.matches()) {
      throw new IllegalArgumentException(
          "number generator: invalid range \"" + range + "\" (expected MIN..MAX)");
    }
    return makeRange(m.group(1), m.group(2), range);
  }

  private static Range makeRange(String minText, String maxText, String source) {
    Long min = wholeNumber(minText);
    Long max = wholeNumber(maxText);
    if (min == null || max == null || min > max) {
      throw new IllegalArgumentException("number generator: invalid numeric range \"" + source + "\"");
    }
    return new Range(min, max, inferWidth(minText, maxText));
  }

  /** A whole number as the config wrote it, or null when it leaves the signed 64-bit domain. */
  private static Long wholeNumber(String text) {
    try {
      return Long.parseLong(text);
    } catch (NumberFormatException e) {
      return null;
    }
  }

  /** Zero-padding is implied by the way the bounds were written, never by their magnitude. */
  private static int inferWidth(String minText, String maxText) {
    // The minus is not a digit: `-05..05` is two digits wide on both sides of zero.
    String min = minText.startsWith("-") ? minText.substring(1) : minText;
    String max = maxText.startsWith("-") ? maxText.substring(1) : maxText;
    boolean hasLeadingZeros =
        (min.length() > 1 && min.startsWith("0")) || (max.length() > 1 && max.startsWith("0"));
    return hasLeadingZeros ? Math.max(min.length(), max.length()) : 0;
  }

  public static List<LengthChoice> parseLengthChoices(String source) {
    String spec = Whitespace.trim(source);
    if (spec.isEmpty()) {
      throw new IllegalArgumentException("number generator: length is empty");
    }
    List<LengthChoice> out = new ArrayList<>();
    for (String raw : spec.split(",", -1)) {
      String part = Whitespace.trim(raw);
      if (part.matches("^\\d+$")) {
        int n = Integer.parseInt(part);
        out.add(toLengthChoice(n, n, source));
        continue;
      }
      Matcher m = LENGTH_RANGE.matcher(part);
      if (m.matches()) {
        out.add(toLengthChoice(Integer.parseInt(m.group(1)), Integer.parseInt(m.group(2)), source));
        continue;
      }
      throw new IllegalArgumentException("number generator: invalid length \"" + source + "\"");
    }
    return out;
  }

  private static LengthChoice toLengthChoice(int min, int max, String source) {
    if (min <= 0 || max <= 0 || min > max) {
      throw new IllegalArgumentException("number generator: invalid length \"" + source + "\"");
    }
    return new LengthChoice(min, max);
  }

  private static int parseDecimals(String raw) {
    if (raw == null || Whitespace.trim(raw).isEmpty()) {
      return 0;
    }
    int value;
    try {
      value = Numbers.whole(raw);
    } catch (NumberFormatException e) {
      throw new IllegalArgumentException(
          "number decimals must be an integer 0..10, got \"" + raw + "\"");
    }
    if (value < 0 || value > 10) {
      throw new IllegalArgumentException(
          "number decimals must be an integer 0..10, got \"" + raw + "\"");
    }
    return value;
  }

  private static List<Interval> parseIntervalList(String source, String label) {
    String spec = Whitespace.trim(source);
    if (spec.isEmpty()) {
      throw new IllegalArgumentException("number generator: " + label + " is empty");
    }
    List<Interval> out = new ArrayList<>();
    for (String raw : spec.split(",", -1)) {
      String part = Whitespace.trim(raw);
      Matcher m = RANGE.matcher(part);
      boolean range = m.matches();
      if (range || INT.matcher(part).matches()) {
        Long a = wholeNumber(range ? m.group(1) : part);
        Long b = wholeNumber(range ? m.group(2) : part);
        if (a != null && b != null) {
          if (a > b) {
            throw new IllegalArgumentException(
                "number generator: " + label + " range \"" + part + "\" is reversed");
          }
          out.add(new Interval(a, b));
          continue;
        }
      }
      throw new IllegalArgumentException("number generator: invalid " + label + " \"" + source + "\"");
    }
    return out;
  }

  // ── include / exclude ────────────────────────────────────────────────────────────────────

  /**
   * {@code (base ∪ include) − exclude}, as disjoint intervals.
   *
   * <p>Interval arithmetic rather than enumeration: {@code value="1..1000000000" exclude="7"}
   * has to stay instant, and listing a billion values to remove one of them would not be.
   */
  /**
   * Parses an {@code include=} or {@code exclude=} list and throws what the run would throw, so a
   * validator can say it before the run does.
   */
  public static void checkIntervalList(String source, String label) {
    parseIntervalList(source, label);
  }

  /** Throws what the run would throw when include/exclude leave {@code value=} with nothing. */
  public static void checkAllowed(String value, String include, String exclude) {
    computeAllowed(parseRanges(value), include, exclude);
  }

  static List<Interval> computeAllowed(List<Range> base, String include, String exclude) {
    List<Interval> combined = new ArrayList<>();
    for (Range r : base) {
      combined.add(new Interval(r.min(), r.max()));
    }
    if (include != null && !Whitespace.trim(include).isEmpty()) {
      combined.addAll(parseIntervalList(include, "include"));
    }
    combined = merge(combined);
    if (exclude != null && !Whitespace.trim(exclude).isEmpty()) {
      combined = subtract(combined, parseIntervalList(exclude, "exclude"));
    }
    if (combined.isEmpty()) {
      throw new IllegalArgumentException(
          "number generator: the range is empty after include/exclude");
    }
    return combined;
  }

  private static List<Interval> merge(List<Interval> intervals) {
    List<Interval> sorted = new ArrayList<>(intervals);
    sorted.sort(Comparator.comparingLong(Interval::min).thenComparingLong(Interval::max));
    List<Interval> merged = new ArrayList<>();
    for (Interval iv : sorted) {
      Interval before = merged.isEmpty() ? null : merged.get(merged.size() - 1);
      // Subtracted rather than added: `max + 1` leaves the domain at its very end.
      if (before != null && (iv.min() <= before.max() || iv.min() - 1 == before.max())) {
        Interval last = merged.remove(merged.size() - 1);
        merged.add(new Interval(last.min(), Math.max(last.max(), iv.max())));
      } else {
        merged.add(iv);
      }
    }
    return merged;
  }

  private static List<Interval> subtract(List<Interval> ranges, List<Interval> excludes) {
    List<Interval> result = new ArrayList<>(ranges);
    for (Interval ex : excludes) {
      List<Interval> next = new ArrayList<>();
      for (Interval r : result) {
        if (ex.max() < r.min() || ex.min() > r.max()) {
          next.add(r);
          continue;
        }
        if (ex.min() > r.min()) {
          next.add(new Interval(r.min(), ex.min() - 1));
        }
        if (ex.max() < r.max()) {
          next.add(new Interval(ex.max() + 1, r.max()));
        }
      }
      result = next;
    }
    return result;
  }

  // ── drawing ──────────────────────────────────────────────────────────────────────────────

  private static int[] materializeWidths(
      int count, List<LengthChoice> choices, String percent, Prng.Sfc32 prng) {
    int[] widths = new int[count];
    if (choices.isEmpty()) {
      return widths;
    }

    List<LengthChoice> selected;
    if (percent == null) {
      selected = randomLengthChoices(count, choices, prng);
    } else {
      // With `percent`, the length groups are dealt from a deck keyed by one draw — the shape a
      // column with no name of its own gets; a named column deals them on its own `#lenpct`
      // stream before it ever gets here. An sfc32 draw is a 32-bit integer over 2^32, so the key
      // is that integer exactly.
      Deck deck =
          Deck.of(
              Deck.maskWeights(percent, choices.size()),
              (int) (long) Math.floor(prng.next() * 4294967296.0));
      selected = new ArrayList<>(count);
      for (int i = 0; i < count; i++) {
        selected.add(choices.get(deck.categoryAt(i)));
      }
    }
    for (int i = 0; i < count; i++) {
      LengthChoice c = selected.get(i);
      widths[i] = c.min() == c.max() ? c.min() : Random.nextInt(prng, c.min(), c.max() + 1);
    }
    return widths;
  }

  private static List<LengthChoice> randomLengthChoices(
      int count, List<LengthChoice> choices, Prng.Sfc32 prng) {
    List<LengthChoice> out = new ArrayList<>(count);
    if (choices.size() == 1) {
      // No draw at all with a single choice — which is why `length="4"` leaves the stream
      // untouched and a config can add it without shifting every later column.
      for (int i = 0; i < count; i++) {
        out.add(choices.get(0));
      }
      return out;
    }
    for (int i = 0; i < count; i++) {
      out.add(choices.get(Random.nextInt(prng, 0, choices.size())));
    }
    return out;
  }

  private static String digitString(int width, boolean allowLeadingZero, Prng.Sfc32 prng) {
    StringBuilder out = new StringBuilder(width);
    for (int i = 0; i < width; i++) {
      int min = i == 0 && !allowLeadingZero ? 1 : 0;
      out.append(Random.nextInt(prng, min, 10));
    }
    return out.toString();
  }

  /**
   * The decimal grid of the ranges, to draw from uniformly.
   *
   * <p>Scaling by a power of ten and drawing one integer costs the same single draw an integer
   * range costs. Drawing the whole part and the fraction separately would cost two and would
   * over-represent the endpoints. The integer is printed with the point put back, so the last
   * decimal is as exact as the first however large the range.
   */
  private static IntRange decimalGrid(List<Range> ranges, int decimals) {
    BigInteger scale = BigInteger.TEN.pow(decimals);
    return new IntRange(
        ranges.stream()
            .map(
                r ->
                    new IntRange.Span(
                        BigInteger.valueOf(r.min()).multiply(scale),
                        BigInteger.valueOf(r.max()).multiply(scale)))
            .toList());
  }

  /** The first DIGIT is a zero — the sign is not one. */
  private static boolean leadsWithZero(String text) {
    return text.startsWith("0") || text.startsWith("-0");
  }

  /**
   * A drawn number at its width, the zeros between the sign and the digits: {@code -045}, never
   * {@code 0-45}.
   *
   * <p>{@code length} is a display width, so it counts characters: at {@code length="4"} both
   * {@code 0045} and {@code -045} are four wide and the column lines up. The width a range was
   * WRITTEN with counts digits, so {@code -05..05} prints {@code -03} and {@code 03}, the way its
   * own bounds are spelled.
   */
  private static String padded(String text, int length, int digits) {
    String sign = text.startsWith("-") ? "-" : "";
    int width = length > 0 ? length - sign.length() : digits;
    String body = text.substring(sign.length());
    return sign + "0".repeat(Math.max(0, width - body.length())) + body;
  }
}
