package io.github.nickliapin.tdc.lib;

import io.github.nickliapin.tdc.format.Whitespace;
import java.math.BigDecimal;
import java.math.MathContext;
import java.math.RoundingMode;

/**
 * How a number becomes text when nothing asked for a particular shape.
 *
 * <p>The rule is ECMAScript's {@code Number.prototype.toString}, the same in all five
 * implementations: the fewest digits that read back as the same double, an exponent only from 1e21
 * up and below 1e-6. Every place a double is printed goes through here — a formula, a statistic, a
 * distribution parameter, a message — and {@code number-vectors.json} holds the table all five are
 * checked against.
 */
public final class Numbers {

  /** Above it a double no longer holds every whole number, and the shortest digits are not all of them. */
  private static final double MAX_SAFE = 9007199254740991.0;

  /**
   * Two different decimals of this many digits are never the same double, so one that reads back
   * is the shortest there is. Does not hold below {@link Double#MIN_NORMAL}.
   */
  private static final int ALWAYS_SHORTEST = 15;

  private Numbers() {}

  private static final java.util.regex.Pattern PLAIN =
      java.util.regex.Pattern.compile("[+-]?(?:[0-9]+(?:\\.[0-9]*)?|\\.[0-9]+)(?:[eE][+-]?[0-9]+)?");

  private static final java.util.regex.Pattern WHOLE =
      java.util.regex.Pattern.compile("[+-]?[0-9]+");

  /**
   * A number as a data file writes it: digits, one point, an exponent. NaN for anything else.
   *
   * <p>{@link Double#parseDouble} also reads {@code 1d} and hexadecimal. A column of someone
   * else's export has to be accepted or refused the same way in all five.
   */
  public static double plain(String text) {
    return PLAIN.matcher(text).matches() ? Double.parseDouble(text) : Double.NaN;
  }

  /** A plain number, spaces around it aside; {@link NumberFormatException} for anything else. */
  public static double decimal(String raw) {
    String text = Whitespace.trim(raw);
    if (!PLAIN.matcher(text).matches()) {
      throw new NumberFormatException(raw);
    }
    return Double.parseDouble(text);
  }

  /**
   * The same for an attribute that counts: {@code 5} and {@code +5}. {@link Integer#parseInt} also
   * reads the digits of other scripts.
   */
  public static int whole(String raw) {
    long value = wholeLong(raw);
    if (value != (int) value) {
      throw new NumberFormatException(raw);
    }
    return (int) value;
  }

  public static long wholeLong(String raw) {
    String text = Whitespace.trim(raw);
    if (!WHOLE.matcher(text).matches()) {
      throw new NumberFormatException(raw);
    }
    return Long.parseLong(text);
  }

  /** A double as JavaScript prints it. */
  public static String toText(double value) {
    if (Double.isNaN(value) || Double.isInfinite(value)) {
      return Double.toString(value);
    }
    if (value == Math.rint(value) && Math.abs(value) <= MAX_SAFE) {
      return Long.toString((long) value); // also what turns -0.0 into "0"
    }
    BigDecimal shortest = shortest(Math.abs(value));
    String digits = shortest.unscaledValue().toString();
    // The value is 0.DIGITS × 10^point.
    int point = digits.length() - shortest.scale();
    String sign = value < 0 ? "-" : "";
    if (point > 21 || point <= -6) {
      String fraction = digits.length() > 1 ? "." + digits.substring(1) : "";
      int exponent = point - 1;
      return sign + digits.charAt(0) + fraction + "e" + (exponent < 0 ? "-" : "+") + Math.abs(exponent);
    }
    if (point >= digits.length()) {
      return sign + digits + "0".repeat(point - digits.length());
    }
    if (point > 0) {
      return sign + digits.substring(0, point) + "." + digits.substring(point);
    }
    return sign + "0." + "0".repeat(-point) + digits;
  }

  /**
   * The shortest decimal that reads back as {@code value}, and the closest one of that length.
   *
   * <p>{@link Double#toString} promises that only since JDK 19 — before it, {@code 2.0E-3} came out
   * right and {@code 2.2E-322} or a sixteen-digit sum with a digit too many — and it prints
   * {@code 4.9E-324} for what is shortest as {@code 5e-324} to this day. A config must print the
   * same on 17 and on 21, so its answer is where the search starts, not where it ends.
   */
  private static BigDecimal shortest(double value) {
    BigDecimal best = new BigDecimal(Double.toString(value)).stripTrailingZeros();
    if (best.precision() <= ALWAYS_SHORTEST && value >= Double.MIN_NORMAL) {
      return best;
    }
    BigDecimal exact = new BigDecimal(value);
    for (int digits = best.precision(); digits > 0; digits--) {
      BigDecimal found = readsBack(exact, digits, value);
      if (found == null) {
        break;
      }
      best = found;
    }
    return best.stripTrailingZeros();
  }

  /** The closest decimal of that many digits which is still {@code value}, or null. */
  private static BigDecimal readsBack(BigDecimal exact, int digits, double value) {
    // At a power of two the doubles below lie closer together than those above, so the closest
    // decimal may belong to a neighbour while the next one the other way does not.
    for (RoundingMode mode :
        new RoundingMode[] {RoundingMode.HALF_EVEN, RoundingMode.CEILING, RoundingMode.FLOOR}) {
      BigDecimal candidate = exact.round(new MathContext(digits, mode));
      if (candidate.doubleValue() == value) {
        return candidate;
      }
    }
    return null;
  }

  /**
   * A whole number of units of the last decimal place, with the point put back: {@code 149} at two
   * decimals is {@code 1.49}. Exact, where {@code 149 / 100} printed is only as good as the
   * division.
   */
  public static String withPoint(String units, int decimals) {
    if (decimals == 0) {
      return units;
    }
    boolean negative = units.startsWith("-");
    String digits = negative ? units.substring(1) : units;
    if (digits.length() <= decimals) {
      digits = "0".repeat(decimals + 1 - digits.length()) + digits;
    }
    int point = digits.length() - decimals;
    return (negative ? "-" : "") + digits.substring(0, point) + "." + digits.substring(point);
  }
}
