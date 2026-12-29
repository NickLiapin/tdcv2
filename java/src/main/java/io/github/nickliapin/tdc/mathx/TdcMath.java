package io.github.nickliapin.tdc.mathx;

/**
 * TdcMath — the transcendental functions, computed by TDC rather than by Java.
 *
 * <p>IEEE-754 pins down {@code +}, {@code -}, {@code *}, {@code /} and {@code sqrt}: each has
 * exactly one legal answer, so every language agrees. It says nothing about {@code sin},
 * {@code cos}, {@code exp}, {@code log} or {@code pow} — every libm picks its own algorithm — and
 * the difference is real. Measured on one machine:
 *
 * <pre>
 * tan(1)      Node 3ff8eb245cbee3a6   Python 3ff8eb245cbee3a5
 * cos(1000)   Node 3fe1ff026793f1bb   Python 3fe1ff026793f1bc
 * </pre>
 *
 * <p>In {@code timeseries} that never shows, because every number is rounded to a decimal string
 * before it becomes output. An {@code if=} has no rounding step, so a comparison turns that bit
 * into a different row and a different file.
 *
 * <p><b>Nothing here may call a transcendental of the host.</b> No {@code Math.sin}, no
 * {@code Math.exp}, no {@code Math.pow}. Only {@code + - * /}, {@code Math.sqrt} (which Java
 * documents as correctly rounded, and which was measured equal across the implementations), and
 * the exact operations {@code Math.abs} and truncation.
 *
 * <p>No {@code strictfp} keyword: since Java 17 every floating-point expression is evaluated
 * strictly, so no JVM may widen an intermediate to a longer register on its way through an
 * expression. On an older JVM this class would need the keyword to hold its promise.
 *
 * <p>Every line mirrors {@code typescript/src/math/tdc-math.ts} in the same ORDER of operations.
 * That order is the contract: float addition is not associative, so regrouping a sum would change
 * the last bit and break the shared case that compares them.
 */
public final class TdcMath {

  public static final double PI = 3.141592653589793;
  public static final double E = 2.718281828459045;

  /** ln 2, split so {@code k * LN2_HI} keeps the low bits a single constant would drop. */
  private static final double LN2_HI = 0.6931471803691238;

  private static final double LN2_LO = 1.9082149292705877e-10;
  private static final double LN2 = 0.6931471805599453;

  private static final double PIO2 = 1.5707963267948966;

  // pi/4 and 3pi/4 — the quadrant answers atan2 returns.
  private static final double PIO4 = 0.7853981633974483;
  private static final double PI3O4 = 2.356194490192345;

  /**
   * Taylor coefficients for (sin(r) - r)/r^3 over r^2, ascending. The count is set by the WORST
   * point of the reduced interval, |r| = pi/4, not by a typical one.
   */
  private static final double[] SIN_COEFF = {
    -1.0 / 6.0,
    1.0 / 120.0,
    -1.0 / 5040.0,
    1.0 / 362880.0,
    -1.0 / 39916800.0,
    1.0 / 6227020800.0,
    -1.0 / 1307674368000.0,
    1.0 / 355687428096000.0,
  };

  /**
   * Taylor coefficients for (cos(r) - 1)/r^2 over r^2, ascending. The last two are not optional:
   * stopping at 1/14! is thirteen ulp out at |r| = pi/4, and sin and tan both inherit that, since
   * a quarter-turn reduction routes half of all arguments through this series.
   */
  private static final double[] COS_COEFF = {
    -1.0 / 2.0,
    1.0 / 24.0,
    -1.0 / 720.0,
    1.0 / 40320.0,
    -1.0 / 3628800.0,
    1.0 / 479001600.0,
    -1.0 / 87178291200.0,
    1.0 / 20922789888000.0,
    -1.0 / 6402373705728000.0,
  };

  /**
   * Taylor coefficients for e^r over r, ascending: 1/n!. Horner rather than a forward recurrence,
   * which rounds twice per term and carries the error forward: 4 ulp against 1 for the same number
   * of terms.
   */
  private static final double[] EXP_COEFF = {
    1.0,
    1.0,
    1.0 / 2.0,
    1.0 / 6.0,
    1.0 / 24.0,
    1.0 / 120.0,
    1.0 / 720.0,
    1.0 / 5040.0,
    1.0 / 40320.0,
    1.0 / 362880.0,
    1.0 / 3628800.0,
    1.0 / 39916800.0,
    1.0 / 479001600.0,
    1.0 / 6227020800.0,
    1.0 / 87178291200.0,
    1.0 / 1307674368000.0,
  };

  /**
   * Taylor coefficients for atan(t)/t over t^2, ascending. Twenty-four, because the reduction
   * halves the argument ONCE and no more: measured, one halving with this many terms lands at
   * 2 ulp, two halvings with sixteen at 3, three with twelve at 4. Series terms are cheaper than
   * reduction steps here, which is the opposite of the usual advice.
   */
  private static final double[] ATAN_COEFF = {
    1.0,
    -1.0 / 3.0,
    1.0 / 5.0,
    -1.0 / 7.0,
    1.0 / 9.0,
    -1.0 / 11.0,
    1.0 / 13.0,
    -1.0 / 15.0,
    1.0 / 17.0,
    -1.0 / 19.0,
    1.0 / 21.0,
    -1.0 / 23.0,
    1.0 / 25.0,
    -1.0 / 27.0,
    1.0 / 29.0,
    -1.0 / 31.0,
    1.0 / 33.0,
    -1.0 / 35.0,
    1.0 / 37.0,
    -1.0 / 39.0,
    1.0 / 41.0,
    -1.0 / 43.0,
    1.0 / 45.0,
    -1.0 / 47.0,
  };

  /** Taylor coefficients for sinh(x)/x over x^2, ascending: 1/(2n+1)!. */
  private static final double[] SINH_COEFF = {
    1.0,
    1.0 / 6.0,
    1.0 / 120.0,
    1.0 / 5040.0,
    1.0 / 362880.0,
    1.0 / 39916800.0,
    1.0 / 6227020800.0,
    1.0 / 1307674368000.0,
  };

  /** Taylor coefficients for (e^x - 1)/x over x, ascending: 1/(n+1)!. */
  private static final double[] EXPM1_COEFF = {
    1.0,
    1.0 / 2.0,
    1.0 / 6.0,
    1.0 / 24.0,
    1.0 / 120.0,
    1.0 / 720.0,
    1.0 / 5040.0,
    1.0 / 40320.0,
    1.0 / 362880.0,
    1.0 / 3628800.0,
    1.0 / 39916800.0,
    1.0 / 479001600.0,
    1.0 / 6227020800.0,
    1.0 / 87178291200.0,
    1.0 / 1307674368000.0,
    1.0 / 20922789888000.0,
  };

  /** Taylor coefficients for cosh(x) over x^2, ascending: 1/(2n)!. */
  private static final double[] COSH_COEFF = {
    1.0,
    1.0 / 2.0,
    1.0 / 24.0,
    1.0 / 720.0,
    1.0 / 40320.0,
    1.0 / 3628800.0,
    1.0 / 479001600.0,
    1.0 / 87178291200.0,
  };

  private static final double EXP_OVERFLOW = 709.782712893384;
  private static final double EXP_UNDERFLOW = -745.1332191019411;

  private TdcMath() {}

  /** Horner over z, ascending coefficients — the shape every series here uses. */
  private static double horner(double[] coeff, double z) {
    double total = 0;
    for (int i = coeff.length - 1; i >= 0; i -= 1) {
      total = total * z + coeff[i];
    }
    return total;
  }

  /**
   * Delegated: IEEE-754 requires square root to be correctly rounded, so there is one legal answer
   * and every implementation must give it.
   */
  public static double sqrt(double x) {
    if (Double.isNaN(x) || x < 0) {
      return Double.NaN;
    }
    return Math.sqrt(x);
  }

  /** Truncation toward zero, written out because Java has no {@code Math.trunc}. */
  private static double trunc(double x) {
    return x < 0 ? Math.ceil(x) : Math.floor(x);
  }

  /** {@code exp(x)} — range-reduced to 2^k * e^r with |r| &lt;= ln2/2, then Taylor. */
  public static double exp(double x) {
    if (Double.isNaN(x)) {
      return Double.NaN;
    }
    if (x > EXP_OVERFLOW) {
      return Double.POSITIVE_INFINITY;
    }
    if (x < EXP_UNDERFLOW) {
      return 0;
    }
    double k = trunc(x / LN2 + (x >= 0 ? 0.5 : -0.5));
    double r = x - k * LN2_HI - k * LN2_LO;
    return DoubleDouble.scaleByPowerOfTwo(horner(EXP_COEFF, r), (long) k);
  }

  /** {@code log(x)} — x = m * 2^e by exact halving, then 2*atanh((m-1)/(m+1)). */
  public static double log(double x) {
    if (Double.isNaN(x) || x < 0) {
      return Double.NaN;
    }
    if (x == 0) {
      return Double.NEGATIVE_INFINITY;
    }
    if (x == Double.POSITIVE_INFINITY) {
      return Double.POSITIVE_INFINITY;
    }
    double m = x;
    double e = 0;
    while (m >= 1.4142135623730951) {
      m /= 2;
      e += 1;
    }
    while (m < 0.7071067811865476) {
      m *= 2;
      e -= 1;
    }
    double s = (m - 1) / (m + 1);
    return 2 * s * atanhSeries(s * s, 25) + e * LN2_HI + e * LN2_LO;
  }

  /**
   * The series for atanh(s)/s over s^2, shared by {@code log} and {@code log1p}.
   *
   * <p>The two callers reduce to different intervals, so each names how far to go: {@code log}
   * halves its argument until |s| &lt;= 0.1716 and thirteen terms suffice, while {@code log1p}
   * cannot halve — it must not form 1 + x at all — and reaches |s| &lt;= 1/3, where thirteen terms
   * are 63 ulp out and twenty are 2.
   */
  private static double atanhSeries(double s2, int highestOddPower) {
    double sum = 0;
    for (int i = highestOddPower; i >= 1; i -= 2) {
      sum = sum * s2 + 1.0 / i;
    }
    return sum;
  }

  /**
   * The largest k for which 10^k and 10^-k are both exactly doubles. Past 10^22 a power of ten is
   * no longer representable, so beyond here "exact" has nothing to mean.
   */
  private static final double EXACT_POWER_OF_TEN = 22;

  /**
   * {@code log10(x)}.
   *
   * <p>A power of ten is the argument someone passes to log10, and log(x)/ln10 gets it wrong: it
   * returned 2.9999999999999996 for 1000. There is no exponent to separate here the way log2
   * separates a power of two — a double is binary — so the whole answer is checked instead: if
   * raising ten back to it returns the argument unchanged, it was exact.
   */
  public static double log10(double x) {
    double r = log(x) / 2.302585092994046;
    double whole = r >= 0 ? Math.floor(r + 0.5) : Math.ceil(r - 0.5);
    if (Math.abs(whole) <= EXACT_POWER_OF_TEN) {
      // A NEGATIVE power has to be built from the positive one and inverted.
      // pow(10, -2) squares 1/10, and a tenth is not exact in binary, so the
      // square misses 0.01; 1 / pow(10, 2) is one rounding of an exact 100.
      double p =
          whole >= 0
              ? repeatedSquaring(10, (long) whole)
              : 1 / repeatedSquaring(10, (long) -whole);
      if (p == x) {
        return whole;
      }
    }
    return r;
  }

  private static double sinCore(double r) {
    double z = r * r;
    return r + r * z * horner(SIN_COEFF, z);
  }

  private static double cosCore(double r) {
    double z = r * r;
    return 1 + z * horner(COS_COEFF, z);
  }

  public static double sin(double x) {
    if (Double.isNaN(x) || Double.isInfinite(x)) {
      return Double.NaN;
    }
    QuarterTurn turned = QuarterTurn.of(x);
    int quadrant = turned.quadrant();
    double remainder = turned.remainder();
    if (quadrant == 0) {
      return sinCore(remainder);
    }
    if (quadrant == 1) {
      return cosCore(remainder);
    }
    if (quadrant == 2) {
      return -sinCore(remainder);
    }
    return -cosCore(remainder);
  }

  public static double cos(double x) {
    if (Double.isNaN(x) || Double.isInfinite(x)) {
      return Double.NaN;
    }
    QuarterTurn turned = QuarterTurn.of(x);
    int quadrant = turned.quadrant();
    double remainder = turned.remainder();
    if (quadrant == 0) {
      return cosCore(remainder);
    }
    if (quadrant == 1) {
      return -sinCore(remainder);
    }
    if (quadrant == 2) {
      return -cosCore(remainder);
    }
    return sinCore(remainder);
  }

  /**
   * One reduction shared by both halves, so numerator and denominator can never come from
   * different quadrants.
   */
  public static double tan(double x) {
    if (Double.isNaN(x) || Double.isInfinite(x)) {
      return Double.NaN;
    }
    QuarterTurn turned = QuarterTurn.of(x);
    int quadrant = turned.quadrant();
    double remainder = turned.remainder();
    double s = sinCore(remainder);
    double c = cosCore(remainder);
    return quadrant % 2 == 0 ? s / c : -c / s;
  }

  /** The whole exponents where multiplying out costs under three ulp. */
  private static final double MULTIPLIED_OUT = 3;

  /** Past these the answer is larger, or smaller, than every double. */
  private static final double POW_OVERFLOW = 750;

  private static final double POW_UNDERFLOW = -760;

  /**
   * {@code pow(x, y)}.
   *
   * <p>A square, a cube and a square root are what configs write, and they are done directly: at
   * most five roundings, and no logarithm to pay for.
   *
   * <p>Everything else is {@code exp(y * log x)} with the logarithm and the product carried in two
   * doubles. In one, exp turns the ABSOLUTE error of its argument into a RELATIVE error of its
   * answer, so the drift grew with |y * log x| — 457 ulp at 400 — and squaring repeatedly was no way
   * out, because each squaring doubles the error it is handed. Carried wide, the answer is the true
   * one rounded once, and so a whole answer comes out whole.
   */
  public static double pow(double x, double y) {
    if (Double.isNaN(y)) {
      return Double.NaN;
    }
    if (y == 0) {
      return 1;
    }
    if (Double.isNaN(x)) {
      return Double.NaN;
    }
    boolean wholeExponent = y == trunc(y) && !Double.isInfinite(y);
    if (wholeExponent && Math.abs(y) <= MULTIPLIED_OUT) {
      return repeatedSquaring(y < 0 ? 1 / x : x, (long) Math.abs(y));
    }
    // A negative base with a fractional exponent has no real answer, and saying so is better than
    // returning whatever the general route would produce.
    if (x < 0 && !wholeExponent) {
      return Double.NaN;
    }
    if (x == 0) {
      return y > 0 ? 0 : Double.POSITIVE_INFINITY;
    }
    if (y == 0.5) {
      return Math.sqrt(x);
    }
    if (y == -0.5) {
      return 1 / Math.sqrt(x);
    }
    double a = Math.abs(x);
    double sign = x < 0 && y % 2 != 0 ? -1 : 1;
    if (a == 1) {
      return sign;
    }
    // One double is enough to see that there is nothing to compute, and it is what answers for an
    // infinite x or y.
    double size = y * log(a);
    if (size > POW_OVERFLOW) {
      return sign * Double.POSITIVE_INFINITY;
    }
    if (size < POW_UNDERFLOW) {
      return 0;
    }
    DoubleDouble.Scaled e =
        DoubleDouble.of(y).times(DoubleDouble.of(a).ln(DoubleDouble.LN_BRISK)).exp();
    return sign * e.m().toDouble(e.k());
  }

  /** Whole-number power by squaring: exact for as long as the results fit a double. */
  private static double repeatedSquaring(double base, long exponent) {
    double result = 1;
    double b = base;
    long n = exponent;
    while (n > 0) {
      if (n % 2 == 1) {
        result *= b;
      }
      b *= b;
      n /= 2;
    }
    return result;
  }

  // ── The second wave: inverses and hyperbolics ──────────────────────────────
  //
  // Same rule as everything above: + - * /, Math.sqrt, and the functions this
  // class already built. Nothing here calls a transcendental of the host.

  /** Half-angle for the arctangent: atan(t) = 2*atan(h(t)). Built from sqrt alone. */
  private static double atanHalf(double t) {
    return t / (1 + Math.sqrt(1 + t * t));
  }

  /** {@code atan} on [0, 1], halved once so the series runs on |t| &lt;= 0.4143. */
  private static double atanCore(double t) {
    double h = atanHalf(t);
    return 2 * (h * horner(ATAN_COEFF, h * h));
  }

  /** {@code atan(x)} — the arctangent, in radians, over the whole real line. */
  public static double atan(double x) {
    if (Double.isNaN(x)) {
      return Double.NaN;
    }
    if (x == Double.POSITIVE_INFINITY) {
      return PIO2;
    }
    if (x == Double.NEGATIVE_INFINITY) {
      return -PIO2;
    }
    double sign = x < 0 ? -1 : 1;
    double a = Math.abs(x);
    double r = a > 1 ? PIO2 - atanCore(1 / a) : atanCore(a);
    return sign * r;
  }

  /**
   * {@code atan2(y, x)} — the angle of the point (x, y), in radians, over (-pi, pi].
   *
   * <p>The quadrant cannot be recovered from {@code y/x} alone: the ratio is the same in opposite
   * quadrants, which is the whole reason this exists separately from {@code atan}.
   */
  public static double atan2(double y, double x) {
    if (Double.isNaN(y) || Double.isNaN(x)) {
      return Double.NaN;
    }
    if (Double.isInfinite(y) && Double.isInfinite(x)) {
      double magnitude = x > 0 ? PIO4 : PI3O4;
      return y > 0 ? magnitude : -magnitude;
    }
    if (Double.isInfinite(y)) {
      return y > 0 ? PIO2 : -PIO2;
    }
    if (Double.isInfinite(x)) {
      if (x > 0) {
        return 0;
      }
      return y < 0 ? -PI : PI;
    }
    if (x == 0 && y == 0) {
      return 0;
    }
    if (x == 0) {
      return y > 0 ? PIO2 : -PIO2;
    }
    if (y == 0) {
      return x > 0 ? 0 : PI;
    }
    double r = atan(y / x);
    if (x > 0) {
      return r;
    }
    return y > 0 ? r + PI : r - PI;
  }

  /** {@code asin} on [0, 0.5], where 1 - a*a keeps every bit it started with. */
  private static double asinSmall(double a) {
    return atan(a / Math.sqrt(1 - a * a));
  }

  /**
   * {@code asin(x)} — the arcsine, in radians, over [-1, 1].
   *
   * <p>Past a half the direct route would compute 1 - a*a with a and 1 nearly equal, and lose most
   * of its digits before sqrt ever saw them. The half-angle identity moves the subtraction to
   * 1 - a, which is exact in that range.
   */
  public static double asin(double x) {
    if (Double.isNaN(x)) {
      return Double.NaN;
    }
    double sign = x < 0 ? -1 : 1;
    double a = Math.abs(x);
    if (a > 1) {
      return Double.NaN;
    }
    if (a == 1) {
      return sign * PIO2;
    }
    if (a <= 0.5) {
      return sign * asinSmall(a);
    }
    return sign * (PIO2 - 2 * asinSmall(Math.sqrt((1 - a) / 2)));
  }

  /**
   * {@code acos(x)} — the arccosine, in radians, over [-1, 1].
   *
   * <p>Not pi/2 - asin(x) everywhere: near x = 1 the answer approaches zero, and that subtraction
   * would compute it as the difference of two numbers that are nearly pi/2, throwing away every
   * digit that matters.
   */
  public static double acos(double x) {
    if (Double.isNaN(x)) {
      return Double.NaN;
    }
    if (x > 1 || x < -1) {
      return Double.NaN;
    }
    if (x == 1) {
      return 0;
    }
    if (x == -1) {
      return PI;
    }
    if (x >= 0.5) {
      return 2 * asinSmall(Math.sqrt((1 - x) / 2));
    }
    if (x <= -0.5) {
      return PI - 2 * asinSmall(Math.sqrt((1 + x) / 2));
    }
    return PIO2 - asinSmall(Math.abs(x)) * (x < 0 ? -1 : 1);
  }

  /** {@code e^a / 2} for an a whose exponential overflows; a/2 is exact. */
  private static double halfExpLarge(double a) {
    double half = exp(a / 2);
    return half / 2 * half;
  }

  /** {@code sinh(x)} — below a half the exponential route would cancel the answer away. */
  public static double sinh(double x) {
    if (Double.isNaN(x) || Double.isInfinite(x)) {
      return x;
    }
    double a = Math.abs(x);
    if (a < 0.5) {
      return x * horner(SINH_COEFF, x * x);
    }
    double sign = x < 0 ? -1 : 1;
    // Past this point e^x overflows but sinh(x) still fits, so it is built from two halves.
    // Folding the half into the exponent instead, as a - ln 2, rounded the argument and cost
    // 494 ulp.
    if (a > 709) {
      return sign * halfExpLarge(a);
    }
    double t = exp(a);
    return sign * (t - 1 / t) / 2;
  }

  /** {@code cosh(x)} — a sum rather than a difference, so nothing cancels. */
  public static double cosh(double x) {
    if (Double.isNaN(x)) {
      return Double.NaN;
    }
    if (Double.isInfinite(x)) {
      return Double.POSITIVE_INFINITY;
    }
    double a = Math.abs(x);
    if (a < 0.5) {
      return horner(COSH_COEFF, x * x);
    }
    if (a > 709) {
      return halfExpLarge(a);
    }
    double t = exp(a);
    return (t + 1 / t) / 2;
  }

  /**
   * {@code tanh(x)} — past 20 the true value is within 1e-17 of 1, closer than the next double, so
   * the answer is 1 and computing e^40 to discover that would be waste.
   */
  public static double tanh(double x) {
    if (Double.isNaN(x)) {
      return Double.NaN;
    }
    double sign = x < 0 ? -1 : 1;
    if (Double.isInfinite(x)) {
      return sign;
    }
    double a = Math.abs(x);
    if (a > 20) {
      return sign;
    }
    if (a < 0.5) {
      double z = x * x;
      return x * horner(SINH_COEFF, z) / horner(COSH_COEFF, z);
    }
    double u = exp(2 * a);
    return sign * (u - 1) / (u + 1);
  }

  /**
   * {@code cbrt(x)} — the cube root, defined for negatives too.
   *
   * <p>{@code pow(x, 1/3)} is not the same function: one third is not a double, and a negative
   * base with a fractional exponent has no real answer at all. So this is its own function,
   * reduced by powers of eight — exact, being powers of two — and then refined by Newton's method.
   */
  public static double cbrt(double x) {
    if (Double.isNaN(x) || Double.isInfinite(x) || x == 0) {
      return x;
    }
    double sign = x < 0 ? -1 : 1;
    double a = Math.abs(x);
    long e = 0;
    while (a >= 8) {
      a /= 8;
      e += 1;
    }
    while (a < 1) {
      a *= 8;
      e -= 1;
    }
    // A straight line through the ends of [1, 8): within 11% everywhere, which
    // six Newton passes take past the last bit.
    double y = 1 + (a - 1) / 7;
    for (int i = 0; i < 6; i += 1) {
      y = (2 * y + a / (y * y)) / 3;
    }
    return sign * DoubleDouble.scaleByPowerOfTwo(y, e);
  }

  // ── The third wave: the shapes that exist to avoid cancellation ────────────
  //
  // expm1 and log1p are not conveniences. Near zero, exp(x) - 1 and log(1 + x)
  // each throw away most of their answer to a subtraction or to a rounding that
  // happens before the function is even called — and these two are what the
  // inverse hyperbolics are built from, which is why they come first.

  /**
   * {@code expm1(x)} — e^x - 1, computed so that small x keeps its digits.
   *
   * <p>{@code exp(0.0000001) - 1} in plain arithmetic is a subtraction of two numbers that agree
   * to seven places, and most of the answer dies in it.
   */
  public static double expm1(double x) {
    if (Double.isNaN(x)) {
      return Double.NaN;
    }
    if (Math.abs(x) < 0.5) {
      return x * horner(EXPM1_COEFF, x);
    }
    return exp(x) - 1;
  }

  /**
   * {@code log1p(x)} — log(1 + x), computed so that small x keeps its digits.
   *
   * <p>The loss here happens before the logarithm is reached: {@code 1 + 1e-20} IS 1 as a double,
   * so {@code log(1 + x)} returns zero for every x under 1e-16. Reducing instead to
   * 2*atanh(x/(2+x)) never forms 1 + x at all.
   */
  public static double log1p(double x) {
    if (Double.isNaN(x) || x < -1) {
      return Double.NaN;
    }
    if (x == -1) {
      return Double.NEGATIVE_INFINITY;
    }
    if (x == Double.POSITIVE_INFINITY) {
      return Double.POSITIVE_INFINITY;
    }
    // Past a half, 1 + x has nothing left to lose and the direct route is both
    // shorter and better conditioned.
    if (Math.abs(x) >= 0.5) {
      return log(1 + x);
    }
    double s = x / (2 + x);
    return 2 * s * atanhSeries(s * s, 39);
  }

  /**
   * {@code log2(x)}.
   *
   * <p>Not {@code log(x) / ln2}: that would make {@code log2(8)} come out 2.9999999999999996, and
   * a power of two is precisely the argument someone passes to log2. The exponent is separated
   * first.
   */
  public static double log2(double x) {
    if (Double.isNaN(x) || x < 0) {
      return Double.NaN;
    }
    if (x == 0) {
      return Double.NEGATIVE_INFINITY;
    }
    if (x == Double.POSITIVE_INFINITY) {
      return Double.POSITIVE_INFINITY;
    }
    double m = x;
    double e = 0;
    while (m >= 1.4142135623730951) {
      m /= 2;
      e += 1;
    }
    while (m < 0.7071067811865476) {
      m *= 2;
      e -= 1;
    }
    if (m == 1) {
      return e;
    }
    return e + log(m) / LN2;
  }

  /**
   * {@code hypot(x, y)} — the length of the vector, without an intermediate that overflows.
   *
   * <p>{@code sqrt(x*x + y*y)} is the definition and the wrong implementation: for x = 1e200 the
   * square overflows to infinity and the answer comes back infinite, though it is perfectly
   * representable. Factoring the larger side out first keeps every intermediate near 1.
   */
  public static double hypot(double x, double y) {
    // An infinite side wins even against a NaN on the other, which is what
    // IEEE-754 recommends: the length is infinite whatever the other side is.
    if (Double.isInfinite(x) || Double.isInfinite(y)) {
      return Double.POSITIVE_INFINITY;
    }
    if (Double.isNaN(x) || Double.isNaN(y)) {
      return Double.NaN;
    }
    double a = Math.abs(x);
    double b = Math.abs(y);
    if (a < b) {
      double swap = a;
      a = b;
      b = swap;
    }
    if (a == 0) {
      return 0;
    }
    double ratio = b / a;
    return a * Math.sqrt(1 + ratio * ratio);
  }

  /** {@code sign(x)} — -1, 0 or 1. Exact: there is nothing here to round. */
  public static double sign(double x) {
    if (Double.isNaN(x)) {
      return Double.NaN;
    }
    if (x > 0) {
      return 1;
    }
    if (x < 0) {
      return -1;
    }
    return 0;
  }

  /**
   * {@code asinh(x)} — the inverse hyperbolic sine, over the whole real line.
   *
   * <p>log(x + sqrt(x*x + 1)) is the textbook form and cancels for small x. Rewriting the argument
   * as x + x*x/(1 + sqrt(1 + x*x)) leaves log1p a number near x rather than a number near 1.
   */
  public static double asinh(double x) {
    if (Double.isNaN(x) || Double.isInfinite(x)) {
      return x;
    }
    double sign = x < 0 ? -1 : 1;
    double a = Math.abs(x);
    // Past this, a*a would overflow while asinh(a) is still a small number; up
    // there sqrt(1 + a*a) is a to every bit, so the answer is log(2a).
    if (a > 1e150) {
      return sign * (log(a) + LN2);
    }
    return sign * log1p(a + (a * a) / (1 + Math.sqrt(1 + a * a)));
  }

  /**
   * {@code acosh(x)} — the inverse hyperbolic cosine, defined for x &gt;= 1.
   *
   * <p>Written around t = x - 1, which is exact for the x near 1 where the answer approaches zero
   * and the textbook form loses it.
   */
  public static double acosh(double x) {
    if (Double.isNaN(x)) {
      return Double.NaN;
    }
    if (x < 1) {
      return Double.NaN;
    }
    if (x == 1) {
      return 0;
    }
    if (x == Double.POSITIVE_INFINITY) {
      return Double.POSITIVE_INFINITY;
    }
    if (x > 1e150) {
      return log(x) + LN2;
    }
    double t = x - 1;
    return log1p(t + Math.sqrt(2 * t + t * t));
  }

  /**
   * {@code atanh(x)} — the inverse hyperbolic tangent, over (-1, 1).
   *
   * <p>0.5*log((1+x)/(1-x)) forms a ratio near 1 for small x and loses it. The same ratio written
   * as 1 + 2x/(1-x) hands log1p the small part directly.
   */
  public static double atanh(double x) {
    if (Double.isNaN(x)) {
      return Double.NaN;
    }
    if (x > 1 || x < -1) {
      return Double.NaN;
    }
    if (x == 1) {
      return Double.POSITIVE_INFINITY;
    }
    if (x == -1) {
      return Double.NEGATIVE_INFINITY;
    }
    // The identity is only well-conditioned on the positive side. Fed
    // x = -0.999999 directly it hands log1p an argument of -0.9999995, which is
    // the very cancellation log1p exists to avoid — and the answer came back
    // 37618 ulp wrong. Folding to |x| first keeps that argument positive.
    double sign = x < 0 ? -1 : 1;
    double a = Math.abs(x);
    return sign * 0.5 * log1p((2 * a) / (1 - a));
  }

  // ── The fourth wave: statistics ────────────────────────────────────────────
  //
  // erf, erfc and the bell gauss. Gamma and what is built on it live in GammaFamily.

  private static final double TWO_OVER_SQRT_PI = 1.1283791670955126;
  private static final DoubleDouble TWO_OVER_SQRT_PI_DD =
      new DoubleDouble(1.1283791670955126, 1.533545961316588e-17);
  private static final double ONE_OVER_SQRT_PI = 0.5641895835477563;

  /** 2^27 + 1 — Dekker's splitting constant. */
  private static final double SPLIT = 134217729;

  /** ±n!(2n+1): erf(x)*sqrt(pi)/2 is x times the sum of x^2n over these. */
  private static final double[] ERF_DENOMINATOR = {
    1.0, -3.0, 10.0, -42.0, 216.0, -1320.0, 9360.0, -75600.0, 685440.0, -6894720.0, 76204800.0,
    -918086400.0, 11975040000.0, -168129561600.0, 2528170444800.0, -40537905408000.0,
    690452066304000.0, -12449059983360000.0,
  };

  /** The first six coefficients are carried to thirty-two digits, for 1 - erf. */
  private static final int ERF_WIDE = 6;

  private static final double[] ERF_COEFF = new double[ERF_DENOMINATOR.length];
  private static final DoubleDouble[] ERF_COEFF_DD = new DoubleDouble[ERF_DENOMINATOR.length];

  static {
    for (int n = 0; n < ERF_DENOMINATOR.length; n += 1) {
      ERF_COEFF[n] = 1 / ERF_DENOMINATOR[n];
      ERF_COEFF_DD[n] =
          n < ERF_WIDE
              ? DoubleDouble.ONE.over(DoubleDouble.of(ERF_DENOMINATOR[n]))
              : DoubleDouble.of(ERF_COEFF[n]);
    }
  }

  /** How deep the continued fraction for erfc runs. */
  private static final int ERFC_DEPTH = 160;

  /**
   * {@code e^(-(x + dx)^2)}, computed so the rounding of the square never reaches the exponent.
   * {@code dx} is what x lost when it was rounded, or zero.
   *
   * <p>This is the whole accuracy story for erfc and gauss. Squaring x rounds by about x^2 * 2^-53;
   * exp then turns that ABSOLUTE error in its argument into a RELATIVE error in its answer, so at x
   * = 23 the result drifts by about 6e-14 — four hundred ulp. The high part keeps 26 significant
   * bits, so its square needs 52 and is exact.
   */
  private static double expNegSquare(double x, double dx) {
    // A number near the end of the range cannot be split: the product overflows. Its square is
    // past everything `exp` can answer, so it needs no splitting either.
    if (!(Math.abs(x) < BELL_ENDS)) {
      return exp(-(x * x));
    }
    double s = SPLIT * x;
    double hi = s - (s - x);
    double lo = x - hi;
    return exp(-hi * hi) * (1 + expm1(-(2 * hi * lo + lo * lo + 2 * x * dx)));
  }

  /** Past this {@code e^(-t*t)} is below the smallest double. */
  private static final double BELL_ENDS = 28;

  /**
   * {@code gauss(x, c, w)} = e^(-((x - c)/w)^2) — the bell centred on c.
   *
   * <p>The exponential multiplies the relative error of (x - c)/w by twice its square, so what the
   * subtraction and the division rounded away is carried along rather than dropped: seven widths out
   * it would cost a hundred ulp.
   */
  public static double gauss(double x, double c, double w) {
    DoubleDouble d = DoubleDouble.twoSum(x, -c);
    double t = d.hi() / w;
    if (!(Math.abs(t) < BELL_ENDS)) {
      return exp(-(t * t));
    }
    DoubleDouble p = DoubleDouble.twoProd(t, w);
    double dt = (d.hi() - p.hi() - p.lo() + d.lo()) / w;
    // A width too large to split has a quotient too small to matter.
    return expNegSquare(t, Math.abs(dt) < 1 ? dt : 0);
  }

  /** erf on [0, 1] — no exponential involved, so nothing amplifies. */
  private static double erfSmall(double x) {
    return TWO_OVER_SQRT_PI * x * horner(ERF_COEFF, x * x);
  }

  /**
   * {@code 1 - erf(x)} on [0, 1]. At x = 1 erf is 0.84 and what is left is 0.16, so the subtraction
   * multiplies the error of erf by ten. Carried in two doubles it has none to multiply.
   */
  private static double erfcSmall(double x) {
    DoubleDouble series =
        DoubleDouble.horner(ERF_COEFF_DD, DoubleDouble.twoProd(x, x), ERF_WIDE);
    DoubleDouble erf = TWO_OVER_SQRT_PI_DD.times(DoubleDouble.of(x)).times(series);
    return DoubleDouble.ONE.plus(erf.negated()).hi();
  }

  /**
   * erfc for x &gt; 1, by continued fraction. A FIXED number of levels rather than a convergence
   * test is one less thing for five implementations to agree about. It starts from the value the
   * fraction settles towards, f = k/2 / (x + f) solved for f, instead of from zero: at the slowest
   * point, just above x = 1, two hundred levels from zero still left five ulp.
   */
  private static double erfcLarge(double x) {
    double f = (Math.sqrt(x * x + 2 * ERFC_DEPTH) - x) / 2;
    for (int k = ERFC_DEPTH; k >= 1; k -= 1) {
      f = k / 2.0 / (x + f);
    }
    return ONE_OVER_SQRT_PI * expNegSquare(x, 0) / (x + f);
  }

  /**
   * {@code erf(x)} — the error function. Below 1 the series is used directly; above it,
   * {@code 1 - erfc(x)}, because there erfc is the small quantity.
   */
  public static double erf(double x) {
    if (Double.isNaN(x)) {
      return Double.NaN;
    }
    double sign = x < 0 ? -1 : 1;
    double a = Math.abs(x);
    if (Double.isInfinite(a)) {
      return sign;
    }
    if (a <= 1) {
      return sign * erfSmall(a);
    }
    return sign * (1 - erfcLarge(a));
  }

  /**
   * {@code erfc(x)} — the complement, and not computed as 1 - erf past 1. At x = 5 the true value
   * is 1.5e-12 and the subtraction keeps only six of its twelve digits; by x = 6 erf has rounded to
   * 1 and the answer is gone entirely.
   */
  public static double erfc(double x) {
    if (Double.isNaN(x)) {
      return Double.NaN;
    }
    if (x == Double.POSITIVE_INFINITY) {
      return 0;
    }
    if (x == Double.NEGATIVE_INFINITY) {
      return 2;
    }
    if (x < 0) {
      return 2 - erfc(-x);
    }
    if (x <= 1) {
      return erfcSmall(x);
    }
    return erfcLarge(x);
  }

  /**
   * {@code lgamma(x)} — the natural logarithm of |gamma(x)|. Both of its positive zeros come out
   * exactly zero, and what is next to them keeps its digits.
   */
  public static double lgamma(double x) {
    return GammaFamily.lgamma(x);
  }

  /** {@code gamma(x)} — the factorial extended to the reals. */
  public static double gamma(double x) {
    return GammaFamily.gamma(x);
  }

  /** {@code beta(a, b)} — the Euler beta function, gamma(a)*gamma(b)/gamma(a+b). */
  public static double beta(double a, double b) {
    return GammaFamily.beta(a, b);
  }

  /** {@code digamma(x)} — psi(x), the derivative of log gamma(x). */
  public static double digamma(double x) {
    return GammaFamily.digamma(x);
  }

  /** {@code zeta(s)} — the Riemann zeta function, for real s. */
  public static double zeta(double s) {
    return GammaFamily.zeta(s);
  }

  // ── The fifth wave: two conversions ────────────────────────────────────────

  private static final double DEGREES_PER_RADIAN = 57.29577951308232;
  private static final double RADIANS_PER_DEGREE = 0.017453292519943295;

  /**
   * {@code degrees(x)} — one multiplication, so all five agree trivially. It exists because every
   * circular function here takes radians and says so.
   */
  public static double degrees(double x) {
    return x * DEGREES_PER_RADIAN;
  }

  /** {@code radians(x)} — the other direction, same single rounding. */
  public static double radians(double x) {
    return x * RADIANS_PER_DEGREE;
  }
}
