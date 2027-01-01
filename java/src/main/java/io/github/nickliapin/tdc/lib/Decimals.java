package io.github.nickliapin.tdc.lib;

import io.github.nickliapin.tdc.mathx.TdcMath;
import java.math.BigDecimal;
import java.math.BigInteger;
import java.math.MathContext;
import java.math.RoundingMode;

/**
 * Arithmetic on the numbers as they are written: 0.1 + 0.2 is 0.3.
 *
 * <p>A double holds 0.1 as the nearest sum of powers of two, and an operation on two such stand-ins
 * answers about them: 0.1 + 0.2 came out 0.30000000000000004, 747 * 0.075 rounded to cents came out
 * a cent short, and 100 * 1.1 was greater than 110. Every number in a config and in a column is
 * written in tens, though, and a double still knows which one it stands for while that has no more
 * than fifteen digits. So each operator works on the written numbers, as whole numbers of some
 * 1/10ⁿ, and answers with the double nearest to the exact result.
 *
 * <p>A number with more digits than that (1/3, sqrt(2)) stands for itself, and the operation on it
 * is the double's own.
 */
public final class Decimals {

  private Decimals() {}

  /** {@code units} / 10^{@code scale}, the sign on the units; fewer than sixteen digits. */
  static final class Written {
    final double units;
    final int scale;

    Written(double units, int scale) {
      this.units = units;
      this.scale = scale;
    }

    private BigInteger at(int wanted) {
      return BigInteger.valueOf((long) units).multiply(BigInteger.TEN.pow(wanted - scale));
    }

    BigDecimal exactly() {
      return BigDecimal.valueOf((long) units, scale);
    }
  }

  /** The widest run of digits a double always gives back, as the first number past it. */
  private static final double PAST_FIFTEEN_DIGITS = 1e15;

  /** The last whole number before doubles start skipping. */
  private static final double MOST_EXACT = 9007199254740991.0;

  /** The powers of ten a double holds exactly: a whole number over one of them is rounded once. */
  private static final double[] TENS = {
    1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11, 1e12, 1e13, 1e14, 1e15, 1e16,
    1e17, 1e18, 1e19, 1e20, 1e21, 1e22
  };

  private static final int WIDEST_SCALE = TENS.length - 1;

  /** The units of {@code size} at {@code scale}, or -1 when it takes more places than that. */
  private static double unitsAt(double size, int scale) {
    double units = Math.floor(size * TENS[scale] + 0.5);
    return units / TENS[scale] == size ? units : -1;
  }

  /** The written number {@code x} stands for, or null when it takes more than fifteen digits. */
  static Written written(double x) {
    double size = Math.abs(x);
    // Written this way round, NaN leaves here too.
    if (!(size < PAST_FIFTEEN_DIGITS)) {
      return null;
    }
    // At the widest scale that fifteen digits reach, every number of no more digits shows itself:
    // most of those that are drawn or computed have more, and are told by this one look.
    int widest = size < 1 ? WIDEST_SCALE : 14;
    while (size * TENS[widest] >= PAST_FIFTEEN_DIGITS) {
      widest--;
    }
    if (unitsAt(size, widest) < 0) {
      return null;
    }
    for (int scale = 0; scale <= widest; scale++) {
      double units = unitsAt(size, scale);
      if (units >= 0) {
        return new Written(x < 0 ? -units : units, scale);
      }
    }
    return null;
  }

  private static boolean exact(double n) {
    return Math.abs(n) <= MOST_EXACT;
  }

  /** The double nearest to {@code units} / 10^{@code scale}. */
  private static double nearest(BigInteger units, int scale) {
    return Double.parseDouble(units + "e" + -scale);
  }

  private static double over(double units, int scale) {
    if (units == 0) {
      return 0; // and never the zero with a minus
    }
    return scale <= WIDEST_SCALE
        ? units / TENS[scale]
        : nearest(BigInteger.valueOf((long) units), scale);
  }

  public static double plus(double a, double b) {
    Written x = written(a);
    Written y = x == null ? null : written(b);
    if (y == null) {
      return a + b;
    }
    int scale = Math.max(x.scale, y.scale);
    double m = x.units * TENS[scale - x.scale];
    double n = y.units * TENS[scale - y.scale];
    return exact(m) && exact(n) && exact(m + n)
        ? over(m + n, scale)
        : nearest(x.at(scale).add(y.at(scale)), scale);
  }

  public static double minus(double a, double b) {
    return plus(a, -b);
  }

  public static double times(double a, double b) {
    Written x = written(a);
    Written y = x == null ? null : written(b);
    if (y == null) {
      return a * b;
    }
    double units = x.units * y.units;
    int scale = x.scale + y.scale;
    return exact(units) ? over(units, scale) : nearest(x.at(x.scale).multiply(y.at(y.scale)), scale);
  }

  /** Digits enough for the quotient of two fifteen-digit numbers to fall on its side of any half. */
  private static final int QUOTIENT_DIGITS = 72;

  public static double dividedBy(double a, double b) {
    Written x = written(a);
    Written y = x == null ? null : written(b);
    if (y == null || y.units == 0) {
      return a / b;
    }
    double top = x.units * TENS[Math.max(0, y.scale - x.scale)];
    double bottom = y.units * TENS[Math.max(0, x.scale - y.scale)];
    if (exact(top) && exact(bottom)) {
      return top == 0 ? 0 : top / bottom;
    }
    BigDecimal cut =
        x.exactly().divide(y.exactly(), new MathContext(QUOTIENT_DIGITS, RoundingMode.DOWN));
    // What is left over is told by one digit more: it only has to be there.
    int rest = x.exactly().subtract(cut.multiply(y.exactly())).signum() == 0 ? 0 : cut.signum();
    return nearest(
        cut.unscaledValue().multiply(BigInteger.TEN).add(BigInteger.valueOf(rest)),
        cut.scale() + 1);
  }

  /** The Euclidean remainder, in {@code [0, |b|)}. {@code b} is not zero. */
  public static double remainder(double a, double b) {
    Written x = written(a);
    Written y = x == null ? null : written(b);
    if (y == null) {
      double size = Math.abs(b);
      double r = a % size;
      return r < 0 ? r + size : r;
    }
    int scale = Math.max(x.scale, y.scale);
    double m = x.units * TENS[scale - x.scale];
    double n = Math.abs(y.units) * TENS[scale - y.scale];
    if (exact(m) && exact(n)) {
      double r = m % n;
      return over(r < 0 ? r + n : r, scale);
    }
    return nearest(x.at(scale).mod(y.at(scale).abs()), scale);
  }

  /** {@code base} multiplied out, or NaN once that takes more digits than a double gives back. */
  private static double multipliedOut(double base, double factors) {
    Written x = written(base);
    if (x == null || x.units == 0 || x.scale * factors > WIDEST_SCALE) {
      return Double.NaN;
    }
    // One and minus one never grow, and only their sign is a question.
    double count = Math.abs(x.units) == 1 ? 2 - factors % 2 : factors;
    double units = 1;
    for (int n = 0; n < count; n++) {
      units *= x.units;
      if (Math.abs(units) >= PAST_FIFTEEN_DIGITS) {
        return Double.NaN;
      }
    }
    return over(units, (int) (x.scale * factors));
  }

  /** A power with a whole exponent is a product, and as exact as one: 1.05² is 1.1025. */
  public static double power(double base, double exponent) {
    boolean whole =
        !Double.isInfinite(exponent) && exponent == Math.floor(exponent) && exponent != 0;
    double product = whole ? multipliedOut(base, Math.abs(exponent)) : Double.NaN;
    if (Double.isNaN(product)) {
      return TdcMath.pow(base, exponent);
    }
    return exponent < 0 ? dividedBy(1, product) : product;
  }

  public static double total(double[] values) {
    double sum = 0;
    for (double value : values) {
      sum = plus(sum, value);
    }
    return sum;
  }

  public static double average(double... values) {
    return dividedBy(total(values), values.length);
  }

  /** The POPULATION standard deviation: divided by n. */
  public static double standardDeviation(double[] values) {
    double middle = average(values);
    double[] squares = new double[values.length];
    for (int i = 0; i < values.length; i++) {
      double off = minus(values[i], middle);
      squares[i] = times(off, off);
    }
    return TdcMath.sqrt(average(squares));
  }
}
