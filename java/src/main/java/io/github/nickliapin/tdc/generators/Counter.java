package io.github.nickliapin.tdc.generators;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.lib.Numbers;
import io.github.nickliapin.tdc.lib.TextMemo;
import java.math.BigInteger;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * {@code <gen type="increment"/>} and {@code <gen type="decrement"/>}.
 *
 * <p>Position, not chance: row {@code i} holds {@code value ± i * step} whatever the seed is, and
 * no draw is taken. That is what makes a counter safe to add to an existing config — every column
 * declared after it keeps the values it had. Every engine and the inline form read a counter
 * through here.
 *
 * <p>A counter counts in WHOLE steps of its last decimal place. {@code value="9.99" step="0.50"} is
 * 999 and 50, row 17 is 999 − 17 × 50 = 149, and the point goes back in when it is printed. Adding
 * doubles gave {@code 1.4900000000000002} there, and dropped the zeros of {@code 1.50 2.00 2.50}.
 * The count of decimals is the one the config was written with, the longer of the two attributes,
 * so a price column stays a price column.
 */
public final class Counter {

  /**
   * What is wrong with one of a counter's attributes. {@code tooLong}: the text is a number, only
   * one with more digits than a counter holds.
   */
  public record Fault(String attribute, String message, boolean tooLong) {}

  /** The digits of a written decimal and the power of ten they stand on: 9.99 is 999 × 10^-2. */
  private record Written(BigInteger digits, BigInteger exponent) {}

  /** Either the counter or what is wrong with it. */
  private record Reading(Counter counter, List<Fault> faults) {}

  /** Digits with an optional point and exponent — a number as a config writes one. */
  private static final Pattern DECIMAL =
      Pattern.compile("([+-]?)([0-9]+(?:\\.[0-9]*)?|\\.[0-9]+)(?:[eE]([+-]?[0-9]+))?");

  /** The widest a signed 64-bit integer gets, and so the most decimals a counter can carry. */
  private static final int MOST_DIGITS = 19;

  // The streaming engine asks for one row at a time, and the attributes are the same on each.
  private static final TextMemo<Counter> COUNTERS =
      new TextMemo<>(
          key -> {
            String[] parts = key.split("\0", -1);
            return build("+".equals(parts[0]), parts[1], parts[2]);
          });

  private final long start;
  private final long step;
  private final boolean ascending;
  private final int decimals;

  private Counter(long start, long step, boolean ascending, int decimals) {
    this.start = start;
    this.step = step;
    this.ascending = ascending;
    this.decimals = decimals;
  }

  public static List<String> generate(Map<String, String> attrs, int count, boolean ascending) {
    Counter counter = of(attrs, ascending);
    List<String> out = new ArrayList<>(count);
    for (int i = 0; i < count; i++) {
      out.add(counter.textAt(i));
    }
    return out;
  }

  /** One row's value, for the engines that build a counter a row at a time. */
  public static String valueAt(Map<String, String> attrs, long index, boolean ascending) {
    return of(attrs, ascending).textAt(index);
  }

  /** The counter these attributes describe. Throws where the validator refuses. */
  public static Counter of(Map<String, String> attrs, boolean ascending) {
    String value = attrs.get("value");
    String step = attrs.get("step");
    return COUNTERS.get(
        (ascending ? "+" : "-") + "\0" + (value == null ? "0" : value) + "\0" + (step == null ? "1" : step));
  }

  /** Everything wrong with {@code value=} and {@code step=} — the validator's TDC090. */
  public static List<Fault> faults(String value, String step) {
    return read(true, value == null ? "0" : value, step == null ? "1" : step).faults();
  }

  /** How many digits stand after the point of every value. */
  public int decimals() {
    return decimals;
  }

  /** Row {@code index}, counted from zero, as it is printed. */
  public String textAt(long index) {
    try {
      long travelled = Math.multiplyExact(index, step);
      long units = ascending ? Math.addExact(start, travelled) : Math.subtractExact(start, travelled);
      return Numbers.withPoint(Long.toString(units), decimals);
    } catch (ArithmeticException e) {
      // The way there may leave 64 bits and the value still be inside them, so it is asked again in
      // wide arithmetic before anything is refused.
      BigInteger travelled = BigInteger.valueOf(index).multiply(BigInteger.valueOf(step));
      BigInteger from = BigInteger.valueOf(start);
      BigInteger units = ascending ? from.add(travelled) : from.subtract(travelled);
      String text = Numbers.withPoint(units.toString(), decimals);
      if (units.bitLength() < Long.SIZE) {
        return text;
      }
      throw new IllegalArgumentException(
          "a counter cannot reach " + text + ": it is outside the signed 64-bit range");
    }
  }

  private static Counter build(boolean ascending, String value, String step) {
    Reading reading = read(ascending, value, step);
    if (!reading.faults().isEmpty()) {
      throw new IllegalArgumentException(
          (ascending ? "increment" : "decrement") + ": " + reading.faults().get(0).message());
    }
    return reading.counter();
  }

  private static Reading read(boolean ascending, String value, String step) {
    List<Fault> faults = new ArrayList<>();
    Written from = parse(value);
    Written by = parse(step);
    if (from == null) {
      faults.add(unread("value", value));
    }
    if (by == null) {
      faults.add(unread("step", step));
    }
    if (from == null || by == null) {
      return new Reading(null, faults);
    }

    BigInteger places = BigInteger.ZERO.max(from.exponent().negate()).max(by.exponent().negate());
    boolean fits = places.compareTo(BigInteger.valueOf(MOST_DIGITS)) <= 0;
    Long units = fits ? scaled(from, places) : null;
    Long each = fits ? scaled(by, places) : null;
    if (units == null) {
      faults.add(tooLong("value", value));
    }
    if (each == null) {
      faults.add(tooLong("step", step));
    }
    return new Reading(
        faults.isEmpty() ? new Counter(units, each, ascending, places.intValue()) : null, faults);
  }

  private static Fault unread(String attribute, String raw) {
    return new Fault(attribute, "invalid " + attribute + " \"" + raw + "\" — expected a number", false);
  }

  private static Fault tooLong(String attribute, String raw) {
    return new Fault(attribute, attribute + " \"" + raw + "\" has more digits than a counter can hold", true);
  }

  private static Written parse(String raw) {
    Matcher m = DECIMAL.matcher(Whitespace.trim(raw));
    if (!m.matches()) {
      return null;
    }
    String[] parts = m.group(2).split("\\.", -1);
    String fraction = parts.length > 1 ? parts[1] : "";
    BigInteger digits = new BigInteger(parts[0] + fraction);
    BigInteger exponent = m.group(3) == null ? BigInteger.ZERO : new BigInteger(m.group(3));
    return new Written(
        "-".equals(m.group(1)) ? digits.negate() : digits,
        exponent.subtract(BigInteger.valueOf(fraction.length())));
  }

  /** The decimal in units of 10^-places, or null when that leaves the 64-bit domain. */
  private static Long scaled(Written number, BigInteger places) {
    if (number.digits().signum() == 0) {
      return 0L;
    }
    // Asked before the multiplication: 1e999999999 would build a billion digits to refuse them.
    BigInteger power = number.exponent().add(places);
    if (power.compareTo(BigInteger.valueOf(MOST_DIGITS)) > 0) {
      return null;
    }
    BigInteger value = number.digits().multiply(BigInteger.TEN.pow(power.intValue()));
    return value.bitLength() < Long.SIZE ? value.longValue() : null;
  }
}
