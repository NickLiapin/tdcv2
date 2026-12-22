package io.github.nickliapin.tdc.mathx;

/**
 * Double-double arithmetic — a number carried as the sum of two doubles, {@code hi + lo}, with
 * {@code lo} at most half an ulp of {@code hi}.
 *
 * <p>Some functions cannot be good to a few ulp when every step is one double wide. {@code exp}
 * turns the ABSOLUTE error of its argument into a RELATIVE error of its answer, so {@code exp(y *
 * log x)} with |y * log x| = 300 loses three hundred times what the logarithm lost; and next to a
 * zero or a pole the answer is what is left of two large numbers after they cancel. {@code pow},
 * Gamma, log Gamma, psi, beta and zeta all go through one or both. Carried in two doubles — about
 * 32 significant digits — the loss happens far below the digits that are printed.
 *
 * <p>Only {@code + - * /}, which IEEE-754 gives exactly one legal answer, in the ORDER of {@code
 * typescript/src/math/double-double.ts}. No fused multiply-add anywhere: not every language has
 * one, and one that slipped in would change the low half.
 */
record DoubleDouble(double hi, double lo) {

  /** 2^27 + 1 — Dekker's splitting constant. */
  private static final double SPLIT = 134217729;

  /** ln 2, pi and pi/2 to thirty-two digits. */
  static final DoubleDouble LN2 = new DoubleDouble(0.6931471805599453, 2.3190468138462996e-17);

  static final DoubleDouble PI = new DoubleDouble(3.141592653589793, 1.2246467991473532e-16);
  static final DoubleDouble PIO2 = new DoubleDouble(1.5707963267948966, 6.123233995736766e-17);

  static final DoubleDouble ZERO = new DoubleDouble(0, 0);
  static final DoubleDouble ONE = new DoubleDouble(1, 0);

  static DoubleDouble of(double x) {
    return new DoubleDouble(x, 0);
  }

  /** {@code a + b} and exactly what the rounding threw away. */
  static DoubleDouble twoSum(double a, double b) {
    double s = a + b;
    double t = s - a;
    return new DoubleDouble(s, a - (s - t) + (b - t));
  }

  /** The same, for |a| &gt;= |b|. */
  private static DoubleDouble quickTwoSum(double a, double b) {
    double s = a + b;
    return new DoubleDouble(s, b - (s - a));
  }

  /** {@code a * b} and exactly what the rounding threw away. Both sides below 2^996. */
  static DoubleDouble twoProd(double a, double b) {
    double p = a * b;
    double s = SPLIT * a;
    double ah = s - (s - a);
    double al = a - ah;
    double t = SPLIT * b;
    double bh = t - (t - b);
    double bl = b - bh;
    return new DoubleDouble(p, ah * bh - p + ah * bl + al * bh + al * bl);
  }

  DoubleDouble plus(DoubleDouble b) {
    DoubleDouble s = twoSum(hi, b.hi);
    DoubleDouble t = twoSum(lo, b.lo);
    DoubleDouble u = quickTwoSum(s.hi, s.lo + t.hi);
    return quickTwoSum(u.hi, u.lo + t.lo);
  }

  DoubleDouble times(DoubleDouble b) {
    DoubleDouble p = twoProd(hi, b.hi);
    return quickTwoSum(p.hi, p.lo + (hi * b.lo + lo * b.hi));
  }

  DoubleDouble over(DoubleDouble b) {
    double q1 = hi / b.hi;
    DoubleDouble r1 = plus(of(-q1).times(b));
    double q2 = r1.hi / b.hi;
    DoubleDouble r2 = r1.plus(of(-q2).times(b));
    double q3 = r2.hi / b.hi;
    DoubleDouble q = quickTwoSum(q1, q2);
    return quickTwoSum(q.hi, q.lo + q3);
  }

  DoubleDouble negated() {
    return new DoubleDouble(-hi, -lo);
  }

  /** Both halves by a power of two, which is exact. */
  DoubleDouble scaled(double powerOfTwo) {
    return new DoubleDouble(hi * powerOfTwo, lo * powerOfTwo);
  }

  /** How many terms of the series for {@code ln} and of 1/n! are kept. */
  private static final int LN_TERMS = 21;

  private static final int FACTORIAL_TERMS = 30;

  /** 1/(2k+1), for the atanh series behind {@code ln}. */
  private static final DoubleDouble[] INVERSE_ODD = inverseOdd();

  /** 1/n! — one table for the exponential, the sine and the cosine. */
  private static final DoubleDouble[] INVERSE_FACTORIAL = inverseFactorials();

  private static final DoubleDouble[] EXP_TERMS = java.util.Arrays.copyOf(INVERSE_FACTORIAL, 19);

  /** 1/(2k+1)! and 1/(2k)! with alternating signs — sin(t)/t and cos(t) over t^2. */
  private static final DoubleDouble[] SIN_TERMS = alternating(1);

  private static final DoubleDouble[] COS_TERMS = alternating(0);

  private static DoubleDouble[] inverseOdd() {
    DoubleDouble[] out = new DoubleDouble[LN_TERMS];
    for (int k = 0; k < LN_TERMS; k += 1) {
      out[k] = ONE.over(of(2 * k + 1));
    }
    return out;
  }

  private static DoubleDouble[] inverseFactorials() {
    DoubleDouble[] out = new DoubleDouble[FACTORIAL_TERMS];
    out[0] = ONE;
    for (int n = 1; n < FACTORIAL_TERMS; n += 1) {
      out[n] = out[n - 1].over(of(n));
    }
    return out;
  }

  private static DoubleDouble[] alternating(int first) {
    DoubleDouble[] out = new DoubleDouble[(FACTORIAL_TERMS - first + 1) / 2];
    for (int k = 0; k < out.length; k += 1) {
      DoubleDouble c = INVERSE_FACTORIAL[first + 2 * k];
      out[k] = k % 2 == 0 ? c : c.negated();
    }
    return out;
  }

  /**
   * A polynomial in {@code z}, ascending coefficients, the first {@code wide} of them carried in
   * two doubles and the rest in one.
   *
   * <p>The high terms are small, so an ordinary rounding there lands far below the low half of the
   * sum — and an ordinary step is a tenth of the price.
   */
  static DoubleDouble horner(DoubleDouble[] coeff, DoubleDouble z, int wide) {
    double tail = 0;
    for (int i = coeff.length - 1; i >= wide; i -= 1) {
      tail = tail * z.hi + coeff[i].hi;
    }
    DoubleDouble sum = of(tail);
    for (int i = wide - 1; i >= 0; i -= 1) {
      sum = sum.times(z).plus(coeff[i]);
    }
    return sum;
  }

  /** Enough wide terms for an answer that is only going to be rounded. */
  static final int LN_BRISK = 4;

  /** Every term wide, for an answer that will still have something subtracted from it. */
  static final int LN_FULL = LN_TERMS;

  /**
   * {@code ln x} for a finite x above zero, by the route {@code TdcMath.log} takes. {@code m - 1}
   * is exact, so the answer keeps its digits next to x = 1, where it approaches zero.
   */
  DoubleDouble ln(int wide) {
    double m = hi;
    double l = lo;
    double e = 0;
    while (m >= 1.4142135623730951) {
      m /= 2;
      l /= 2;
      e += 1;
    }
    while (m < 0.7071067811865476) {
      m *= 2;
      l *= 2;
      e -= 1;
    }
    DoubleDouble x = new DoubleDouble(m, l);
    DoubleDouble s = x.plus(of(-1)).over(x.plus(ONE));
    DoubleDouble series = s.times(horner(INVERSE_ODD, s.times(s), wide));
    return of(e).times(LN2).plus(series.scaled(2));
  }

  /** A value {@code m * 2^k}: what an exponential is before anybody decides it fits. */
  record Scaled(DoubleDouble m, long k) {}

  /** {@code e^x}, good to about 2^-70, for |x| below 10^9. */
  Scaled exp() {
    double shifted = hi / LN2.hi + (hi >= 0 ? 0.5 : -0.5);
    double k = shifted < 0 ? Math.ceil(shifted) : Math.floor(shifted);
    DoubleDouble r = plus(of(-k).times(LN2));
    return new Scaled(horner(EXP_TERMS, r, 6), (long) k);
  }

  /** The largest exponent of a double, and one no rounding brings back from zero. */
  private static final long MAX_EXPONENT = 1023;

  private static final long MIN_EXPONENT = -1080;

  /** {@code this * 2^k} as the nearest double, rounding once even where it is subnormal. */
  double toDouble(long k) {
    double v = hi;
    if (v == 0) {
      return 0;
    }
    if (Double.isNaN(v) || Double.isInfinite(v)) {
      return v;
    }
    long e = k;
    while (Math.abs(v) >= 2) {
      v /= 2;
      e += 1;
    }
    while (Math.abs(v) < 1) {
      v *= 2;
      e -= 1;
    }
    if (e > MAX_EXPONENT) {
      return v > 0 ? Double.POSITIVE_INFINITY : Double.NEGATIVE_INFINITY;
    }
    if (e < MIN_EXPONENT) {
      return 0;
    }
    return scaleByPowerOfTwo(v, e);
  }

  /** The most halvings that keep a value near 1 inside the normal range. */
  private static final long DEEPEST_NORMAL_HALVING = 1021;

  /** Halve {@code value} exactly {@code count} times. Exact while the result stays normal. */
  private static double halveTimes(double value, long count) {
    double out = value;
    for (long i = 0; i < count; i += 1) {
      out /= 2;
    }
    return out;
  }

  /**
   * {@code value * 2^n} for a value near 1.
   *
   * <p>Stepping one power at a time is exact — while the numbers stay normal. Below 2^-1022 they
   * are not: a subnormal has fewer bits than it started with, and every further halving rounds
   * again. Halving all the way down that way threw away most of the answer — {@code exp(-730)}
   * came back 9.22631e-318 against a true 9.226315e-318, and {@code exp(-745)} came back 0 against
   * 5e-324.
   *
   * <p>So a deep scaling is split: down to the edge of the normal range in exact steps, then ONE
   * multiplication by a small power of two — itself exact, being no smaller than 2^-59.
   */
  static double scaleByPowerOfTwo(double value, long n) {
    if (n >= -DEEPEST_NORMAL_HALVING) {
      double out = value;
      long k = n;
      while (k > 0) {
        out *= 2;
        k -= 1;
      }
      return halveTimes(out, -k);
    }
    double atTheEdge = halveTimes(value, DEEPEST_NORMAL_HALVING);
    double remainder = halveTimes(1, -(n + DEEPEST_NORMAL_HALVING));
    return atTheEdge * remainder;
  }

  /** {@code sin} and {@code cos} of one angle. */
  record Wave(DoubleDouble sin, DoubleDouble cos) {}

  /** {@code sin(pi r)} and {@code cos(pi r)} for |r| &lt;= 1/4. */
  private static Wave quarterWave(DoubleDouble r) {
    DoubleDouble t = PI.times(r);
    DoubleDouble z = t.times(t);
    return new Wave(
        t.times(horner(SIN_TERMS, z, SIN_TERMS.length)), horner(COS_TERMS, z, COS_TERMS.length));
  }

  /**
   * {@code sin(pi x)} and {@code cos(pi x)}, taken from the distance to the nearest whole number.
   *
   * <p>The reflections of Gamma, psi and zeta need these next to the integers, where the sine
   * approaches zero. The whole part comes off exactly BEFORE pi is brought in, so the answer keeps
   * all its digits however close the zero is.
   */
  Wave sinCosPi() {
    double n = Math.floor(hi + 0.5);
    DoubleDouble r = twoSum(hi - n, lo);
    DoubleDouble sin;
    DoubleDouble cos;
    if (Math.abs(r.hi) <= 0.25) {
      Wave wave = quarterWave(r);
      sin = wave.sin;
      cos = wave.cos;
    } else {
      // Past an eighth of a turn the two trade places: sin(pi r) = cos(pi(1/2 - r)).
      boolean right = r.hi > 0;
      Wave other = quarterWave(of(0.5).plus(right ? r.negated() : r));
      sin = right ? other.cos : other.cos.negated();
      cos = other.sin;
    }
    return n % 2 == 0 ? new Wave(sin, cos) : new Wave(sin.negated(), cos.negated());
  }
}
