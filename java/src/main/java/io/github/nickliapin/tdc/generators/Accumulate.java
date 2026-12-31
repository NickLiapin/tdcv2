package io.github.nickliapin.tdc.generators;

import io.github.nickliapin.tdc.format.Whitespace;
import java.math.BigInteger;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * {@code accumulate=} — a running total inside one record's {@code repeat} list.
 *
 * <p>A cell holding {@code 100,150,150} becomes {@code 100,250,400}. That is the shape most "I
 * need a running total" questions actually have: a receipt's subtotal, the elapsed time of a
 * session, the odometer over the legs of a trip. The accumulation lives inside ONE record, which
 * is why it costs nothing — a record is computed whole anyway, so rows stay independent and
 * streaming, parallel workers and {@code getAt} are untouched.
 *
 * <p>The one decision worth defending is the arithmetic. Five implementations have to produce the
 * same bytes, and floating point does not: {@code 0.1 + 0.2} prints differently in JavaScript,
 * Python, Java, C# and Rust. So the sum is done on SCALED INTEGERS — {@link BigInteger} here,
 * matching the reference's arbitrary precision exactly rather than picking a width and hoping.
 *
 * <p>{@code min} and {@code max} are different in a useful way: their result IS one of the inputs,
 * so the winning element's own text is returned unchanged. A value that arrived as {@code 007}
 * stays {@code 007}.
 */
public final class Accumulate {

  /** What a running accumulation can do. Each keeps a value that only ever moves one way. */
  public static final List<String> OPS = List.of("sum", "min", "max");

  private Accumulate() {}

  /** A misspelled op, or an element that is not a number. */
  public static final class AccumulateException extends RuntimeException {

    private static final long serialVersionUID = 1L;

    AccumulateException(String message) {
      super(message);
    }
  }

  /**
   * Read {@code accumulate=} where an unknown op simply means "none".
   *
   * <p>The engine path uses this one. By the time a value is drawn the validator has already
   * refused a misspelled op (TDC238), so throwing here would only turn a reported problem into a
   * crash.
   */
  public static String read(Map<String, String> attrs) {
    String raw = Whitespace.trim(attrs.getOrDefault("accumulate", ""));
    return OPS.contains(raw) ? raw : null;
  }

  /** The same, but strict — the validator's copy, which turns a bad op into a diagnostic. */
  public static String parse(Map<String, String> attrs) {
    String raw = Whitespace.trim(attrs.getOrDefault("accumulate", ""));
    if (raw.isEmpty()) {
      return null;
    }
    if (!OPS.contains(raw)) {
      throw new AccumulateException(
          "accumulate=\"" + raw + "\" is not one of " + String.join(", ", OPS));
    }
    return raw;
  }

  /**
   * A number as a generator or a file writes one: digits, a fraction, {@code .5} and {@code 5.}
   * too, and the exponent the shortest text of a very large or very small number has, {@code
   * 5.551115123125783e-17}. Three digits of exponent hold every number there is.
   */
  private static final Pattern NUMBER =
      Pattern.compile("([+-]?)(?=\\.?[0-9])([0-9]*)(?:\\.([0-9]*))?(?:[eE]([+-]?[0-9]{1,3}))?");

  /** Is this text a number that can be accumulated? {@code stat} asks the same. */
  public static boolean isNumberText(String text) {
    return NUMBER.matcher(Whitespace.trim(text)).matches();
  }

  /** One element, scaled by a power of ten. */
  private record Fixed(BigInteger value, int scale) {}

  /**
   * Turn a list into its running accumulation.
   *
   * <p>An EMPTY element stays empty and leaves the accumulator alone. That is what {@code missing=}
   * produces, and "no reading that day" should not reset a meter or count as a zero-value
   * transaction.
   */
  public static List<String> apply(List<String> parts, String op) {
    // One pass to learn the widest fraction, so every element is compared and summed at the same
    // scale. Done first because the scale of the total must not depend on which elements happened
    // to come earlier.
    int scale = 0;
    List<Fixed> numbers = new ArrayList<>(parts.size());
    for (String part : parts) {
      if (Whitespace.trim(part).isEmpty()) {
        numbers.add(null);
        continue;
      }
      Fixed number = parseFixed(part);
      numbers.add(number);
      scale = Math.max(scale, number.scale());
    }

    List<String> out = new ArrayList<>(parts.size());
    BigInteger acc = null;
    String accText = "";
    for (int i = 0; i < parts.size(); i++) {
      Fixed number = numbers.get(i);
      if (number == null) {
        out.add(parts.get(i));
        continue;
      }
      BigInteger scaled = number.value().multiply(BigInteger.TEN.pow(scale - number.scale()));
      if (acc == null) {
        acc = scaled;
        accText = parts.get(i);
      } else if ("sum".equals(op)) {
        acc = acc.add(scaled);
      } else if ((scaled.compareTo(acc) < 0) == "min".equals(op)) {
        acc = scaled;
        accText = parts.get(i);
      }
      // min/max return an element that already exists, so its own spelling is kept; sum produces
      // a new number and is formatted at the shared scale.
      out.add("sum".equals(op) ? formatFixed(acc, scale) : accText);
    }
    return out;
  }

  /**
   * The same fold, but down a COLUMN instead of across a list.
   *
   * <p>{@code <gen type="running">} is this: row i's value is the accumulation of every row up to
   * it. Reusing {@link #apply} rather than writing a second fold is deliberate — the arithmetic,
   * the scale rule and the treatment of an empty cell then cannot drift apart between the two
   * features.
   *
   * <p>{@code base} is prepended and its result dropped, which is exactly "start from an opening
   * balance": it joins the scale pool, so an opening {@code 1000.00} widens the whole column to
   * two decimals the way a reader would expect.
   *
   * <p>{@code resetAt} splits the column into segments, each accumulated on its own — one running
   * balance per account rather than one for the file.
   */
  public static String[] applyColumn(
      String[] values, String op, String base, String[] resetAt) {
    String[] out = new String[values.length];
    int start = 0;
    while (start < values.length) {
      int end;
      if (resetAt == null) {
        end = values.length;
      } else {
        end = start + 1;
        while (end < values.length && java.util.Objects.equals(resetAt[end], resetAt[start])) {
          end++;
        }
      }
      List<String> parts = new ArrayList<>();
      if (base != null) {
        parts.add(base);
      }
      for (int i = start; i < end; i++) {
        parts.add(values[i] == null ? "" : values[i]);
      }
      List<String> running = apply(parts, op);
      int offset = base == null ? 0 : 1;
      for (int i = start; i < end; i++) {
        // A row outside a parent filter has no value, and gains none: the accumulator passed
        // over it without counting it.
        out[i] = values[i] == null ? null : running.get(i - start + offset);
      }
      start = end;
    }
    return out;
  }

  /**
   * One element as a value scaled by a power of ten.
   *
   * <p>Deliberately strict. A generator that produces words has no running total, and quietly
   * treating {@code abc} as zero would hand back a column that adds up to something and means
   * nothing.
   */
  private static Fixed parseFixed(String text) {
    Matcher read = NUMBER.matcher(Whitespace.trim(text));
    if (!read.matches()) {
      throw new AccumulateException(
          "accumulate=: \"" + text + "\" is not a number, so there is nothing to accumulate. "
              + "A running total needs numeric elements — accumulate= belongs on a numeric "
              + "generator.");
    }
    String fraction = read.group(3) == null ? "" : read.group(3);
    BigInteger digits = new BigInteger(read.group(2) + fraction);
    BigInteger value = read.group(1).equals("-") ? digits.negate() : digits;
    int exponent = read.group(4) == null ? 0 : Integer.parseInt(read.group(4));
    int scale = fraction.length() - exponent;
    // `1e21` has no fraction to carry: it is the whole number, written out.
    return scale < 0
        ? new Fixed(value.multiply(BigInteger.TEN.pow(-scale)), 0)
        : new Fixed(value, scale);
  }

  /** The number at {@code places} decimals: a half goes away from zero. */
  private static String formatAt(Fixed n, int places) {
    if (n.scale() <= places) {
      return formatFixed(n.value().multiply(BigInteger.TEN.pow(places - n.scale())), places);
    }
    BigInteger unit = BigInteger.TEN.pow(n.scale() - places);
    BigInteger kept = n.value().abs().add(unit.shiftRight(1)).divide(unit);
    return formatFixed(n.value().signum() < 0 ? kept.negate() : kept, places);
  }

  /**
   * A number's text rounded to {@code places} decimals, exactly.
   *
   * <p>Rounding the parsed double rounds the double nearest to the text instead: {@code 1.005}
   * lost its half and came out {@code 1.00}, and 9007199254740993 came out as its even neighbour.
   */
  static String roundText(String text, int places) {
    return formatAt(parseFixed(text), places);
  }

  /**
   * {@code value} over {@code by}, to {@code places} decimals. The digits past the first one
   * dropped are only cut off: that one alone says whether the number goes up.
   */
  private static String divideAt(BigInteger value, int scale, int by, int places) {
    int wide = Math.max(scale, places + 1);
    BigInteger widened = value.multiply(BigInteger.TEN.pow(wide - scale));
    return formatAt(new Fixed(widened.divide(BigInteger.valueOf(by)), wide), places);
  }

  /** Numbers' texts as whole numbers of one unit, the smallest any of them has. */
  private static List<Fixed> atOneScale(List<String> texts) {
    List<Fixed> numbers = new ArrayList<>(texts.size());
    int widest = 0;
    for (String text : texts) {
      Fixed number = parseFixed(text);
      numbers.add(number);
      widest = Math.max(widest, number.scale());
    }
    int scale = widest;
    numbers.replaceAll(
        n -> new Fixed(n.value().multiply(BigInteger.TEN.pow(scale - n.scale())), scale));
    return numbers;
  }

  private static String meanOf(List<Fixed> numbers, int places) {
    BigInteger total = BigInteger.ZERO;
    for (Fixed number : numbers) {
      total = total.add(number.value());
    }
    return divideAt(total, numbers.get(0).scale(), numbers.size(), places);
  }

  /** The mean of numbers' texts, rounded once, to {@code places} decimals. */
  static String meanText(List<String> texts, int places) {
    return meanOf(atOneScale(texts), places);
  }

  /** Their median: the middle one, or half the sum of the two in the middle. */
  static String medianText(List<String> texts, int places) {
    List<Fixed> numbers = atOneScale(texts);
    numbers.sort(java.util.Comparator.comparing(Fixed::value));
    return meanOf(numbers.subList((numbers.size() - 1) / 2, numbers.size() / 2 + 1), places);
  }

  /** The product of two numbers' texts, rounded once, to {@code places} decimals. */
  static String multiplyText(String text, String by, int places) {
    Fixed a = parseFixed(text);
    Fixed b = parseFixed(by);
    return formatAt(new Fixed(a.value().multiply(b.value()), a.scale() + b.scale()), places);
  }

  /** Back to text at {@code scale} decimal places, with no float in the path. */
  private static String formatFixed(BigInteger value, int scale) {
    if (scale == 0) {
      return value.toString();
    }
    boolean negative = value.signum() < 0;
    StringBuilder digits = new StringBuilder(value.abs().toString());
    while (digits.length() < scale + 1) {
      digits.insert(0, '0');
    }
    int split = digits.length() - scale;
    return (negative ? "-" : "") + digits.substring(0, split) + "." + digits.substring(split);
  }
}
