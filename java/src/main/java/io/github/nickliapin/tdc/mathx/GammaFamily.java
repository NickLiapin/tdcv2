package io.github.nickliapin.tdc.mathx;

import static io.github.nickliapin.tdc.mathx.DoubleDouble.LN_BRISK;
import static io.github.nickliapin.tdc.mathx.DoubleDouble.LN_FULL;
import static io.github.nickliapin.tdc.mathx.DoubleDouble.ONE;
import static io.github.nickliapin.tdc.mathx.DoubleDouble.PI;
import static io.github.nickliapin.tdc.mathx.DoubleDouble.of;
import static io.github.nickliapin.tdc.mathx.DoubleDouble.twoSum;

/**
 * Gamma and the functions built around it: {@code gamma}, {@code lgamma}, {@code digamma}, {@code
 * beta} and {@code zeta}.
 *
 * <p>All five are differences of large things. Gamma ends in an exponential, which turns the
 * absolute error of a logarithm into a relative error of the answer; log Gamma and psi cross zero,
 * where nothing is left of the terms but their rounding; and left of the origin a reflection
 * multiplies something close to zero by something close to infinity. In single doubles that cost ten
 * digits of {@code beta(871431, 0.0000073)}, all of them in {@code zeta(1e-16)}, and three in {@code
 * gamma(-142.1)}. The arithmetic of {@link DoubleDouble} puts the loss below the digits a double can
 * hold, so each of these lands within 2 ulp of the true value.
 *
 * <p>The one exception: between two negative whole numbers {@code lgamma} and {@code digamma} cross
 * zero at points that are not doubles. For the few doubles closest to such a point the answer is
 * smaller than 1e-13 and what holds is the absolute error, below 1e-28.
 *
 * <p>Every line mirrors {@code typescript/src/math/gamma-family.ts} in the same ORDER of operations.
 */
final class GammaFamily {

  private GammaFamily() {}

  private static final DoubleDouble LN_SQRT_2PI =
      new DoubleDouble(0.9189385332046728, -3.8782941580672414e-17);
  private static final DoubleDouble LN_2PI =
      new DoubleDouble(1.8378770664093456, -7.756588316134483e-17);

  /** Below this an argument only ever contributes its reciprocal or its logarithm. */
  private static final double NEXT_TO_ZERO = 1e-20;

  /** Above this only the leading term of Stirling's series is left. */
  private static final double FAR_OUT = 1e17;

  /** Where Stirling's series is good to thirty digits; smaller arguments are lifted here. */
  private static final double LIFT_TO = 20;

  /** B2k/(2k(2k-1)) — Stirling's series for log Gamma, over 1/x^2. */
  private static final DoubleDouble[] STIRLING =
      ratios(
          1, 12, -1, 360, 1, 1260, -1, 1680, 1, 1188, -691, 360360, 1, 156, -3617, 122400, 43867,
          244188, -174611, 125400, 77683, 5796, -236364091, 1506960, 657931, 300, -3392780147.0,
          93960);

  /** -B2k/(2k) — its derivative, for psi. */
  private static final DoubleDouble[] PSI_SERIES =
      ratios(
          -1, 12, 1, 120, -1, 252, 1, 240, -1, 132, 691, 32760, -1, 12, 3617, 8160, -43867, 14364,
          174611, 6600, -77683, 276, 236364091, 65520, -657931, 12, 3392780147.0, 3480);

  /** ln(1 + q)/q over q. */
  private static final DoubleDouble[] LN1P_TERMS = ratios(1, 1, -1, 2, 1, 3, -1, 4, 1, 5);

  /** Numerators and denominators in turn. */
  private static DoubleDouble[] ratios(double... pairs) {
    DoubleDouble[] out = new DoubleDouble[pairs.length / 2];
    for (int i = 0; i < out.length; i += 1) {
      out[i] = of(pairs[2 * i]).over(of(pairs[2 * i + 1]));
    }
    return out;
  }

  /**
   * log Gamma(1+d)/d and log Gamma(2+d)/d over d, for |d| &lt;= 2^-10.
   *
   * <p>log Gamma is zero at 1 and at 2. Any route that sums terms of size 1 has nothing left there
   * but their rounding; expanded about the zero itself, the answer is d times a number that is
   * nowhere near zero.
   */
  private static final double[] LGAMMA_AT_1 = {
    -0.5772156649015329,
    0.8224670334241132,
    -0.40068563438653143,
    0.27058080842778454,
    -0.20738555102867398,
    0.1695571769974082,
  };

  private static final double[] LGAMMA_AT_2 = {
    0.42278433509846713,
    0.3224670334241132,
    -0.0673523010531981,
    0.020580808427784546,
    -0.007385551028673986,
    0.0028905103307415234,
  };

  /** The positive zero of psi in two pieces, and psi(zero + d)/d over d. */
  private static final double PSI_ZERO = 1.4616321449683622;

  private static final double PSI_ZERO_LOW = 9.549995429965697e-17;
  private static final double[] PSI_AT_ZERO = {
    0.9676722454476212,
    -0.4427631689835921,
    0.258499760955651,
    -0.16394270544240652,
    0.10782405069126237,
    -0.07219956125645471,
  };

  private static final double NEAR_A_ZERO = 1.0 / 1024;

  private static double horner(double[] coeff, double z) {
    double sum = 0;
    for (int i = coeff.length - 1; i >= 0; i -= 1) {
      sum = sum * z + coeff[i];
    }
    return sum;
  }

  /** Stirling's correction to log Gamma(y), for y &gt;= 20. */
  private static DoubleDouble stirlingTail(DoubleDouble y) {
    DoubleDouble f = ONE.over(y);
    return f.times(DoubleDouble.horner(STIRLING, f.times(f), STIRLING.length));
  }

  /** Gamma(y) = e^log / over, for y above zero. */
  private record GammaParts(DoubleDouble log, DoubleDouble over) {}

  /**
   * Gamma for y &gt; 0, left as a logarithm and a divisor.
   *
   * <p>A small argument is lifted by Gamma(y) = Gamma(y+1)/y until Stirling's series is good, and
   * the product of what it was divided by stays outside the logarithm: Gamma itself then never pays
   * for taking its logarithm and undoing it.
   */
  private static GammaParts gammaParts(DoubleDouble y) {
    DoubleDouble at = y;
    DoubleDouble over = ONE;
    while (at.hi() < LIFT_TO) {
      over = over.times(at);
      at = at.plus(ONE);
    }
    DoubleDouble lead = at.plus(of(-0.5)).times(at.ln(LN_FULL));
    return new GammaParts(
        lead.plus(at.negated()).plus(LN_SQRT_2PI).plus(stirlingTail(at)), over);
  }

  /** log Gamma(y) for y &gt; 0, away from its zeros. */
  private static DoubleDouble lnGamma(DoubleDouble y) {
    GammaParts parts = gammaParts(y);
    return parts.over.hi() == 1
        ? parts.log
        : parts.log.plus(parts.over.ln(LN_FULL).negated());
  }

  /** Is x one of 0, -1, -2, …, where Gamma has a pole? */
  private static boolean isPole(double x) {
    return x <= 0 && x == Math.rint(x);
  }

  static double lgamma(double x) {
    if (Double.isNaN(x)) {
      return Double.NaN;
    }
    if (Double.isInfinite(x) || isPole(x)) {
      return Double.POSITIVE_INFINITY;
    }
    if (Math.abs(x) < NEXT_TO_ZERO) {
      return -of(Math.abs(x)).ln(LN_BRISK).hi();
    }
    if (x == 1) {
      return 0; // the series would give it a minus sign
    }
    if (Math.abs(x - 1) <= NEAR_A_ZERO) {
      return (x - 1) * horner(LGAMMA_AT_1, x - 1);
    }
    if (Math.abs(x - 2) <= NEAR_A_ZERO) {
      return (x - 2) * horner(LGAMMA_AT_2, x - 2);
    }
    if (x > FAR_OUT) {
      return x * of(x).ln(LN_BRISK).plus(of(-1)).hi();
    }
    if (x >= 0.5) {
      return lnGamma(of(x)).hi();
    }
    DoubleDouble sin = of(x).sinCosPi().sin();
    DoubleDouble reflected = PI.over(sin.hi() < 0 ? sin.negated() : sin).ln(LN_FULL);
    return reflected.plus(lnGamma(twoSum(1, -x)).negated()).hi();
  }

  /** A whole number up to 23 is multiplied out, which is exact and quicker. */
  static double gamma(double x) {
    if (Double.isNaN(x)) {
      return Double.NaN;
    }
    if (x == Double.POSITIVE_INFINITY) {
      return Double.POSITIVE_INFINITY;
    }
    if (x == Double.NEGATIVE_INFINITY || isPole(x)) {
      return Double.NaN;
    }
    if (Math.abs(x) < NEXT_TO_ZERO) {
      return 1 / x;
    }
    // Past these ends the answer is larger than any double, or smaller than any.
    if (x > 172) {
      return Double.POSITIVE_INFINITY;
    }
    if (x < -190) {
      return 0;
    }
    if (x == Math.rint(x) && x <= 23) {
      double result = 1;
      for (double k = 2; k < x; k += 1) {
        result *= k;
      }
      return result;
    }
    if (x >= 0.5) {
      GammaParts parts = gammaParts(of(x));
      DoubleDouble.Scaled e = parts.log.exp();
      return e.m().over(parts.over).toDouble(e.k());
    }
    GammaParts parts = gammaParts(twoSum(1, -x));
    DoubleDouble.Scaled e = parts.log.negated().exp();
    DoubleDouble front = PI.times(parts.over).over(of(x).sinCosPi().sin());
    return front.times(e.m()).toDouble(e.k());
  }

  /** psi(y) for y &gt; 0, away from its zero. */
  private static DoubleDouble psi(DoubleDouble y) {
    DoubleDouble at = y;
    DoubleDouble lifted = DoubleDouble.ZERO;
    while (at.hi() < LIFT_TO) {
      lifted = lifted.plus(ONE.over(at));
      at = at.plus(ONE);
    }
    DoubleDouble f = ONE.over(at);
    DoubleDouble f2 = f.times(f);
    DoubleDouble tail = f2.times(DoubleDouble.horner(PSI_SERIES, f2, PSI_SERIES.length));
    DoubleDouble lead = at.ln(LN_FULL).plus(f.scaled(-0.5));
    return lead.plus(tail).plus(lifted.negated());
  }

  static double digamma(double x) {
    if (Double.isNaN(x)) {
      return Double.NaN;
    }
    if (x == Double.POSITIVE_INFINITY) {
      return Double.POSITIVE_INFINITY;
    }
    if (x == Double.NEGATIVE_INFINITY || isPole(x)) {
      return Double.NaN;
    }
    if (Math.abs(x) < NEXT_TO_ZERO) {
      return -1 / x;
    }
    if (x > FAR_OUT) {
      return of(x).ln(LN_BRISK).hi();
    }
    double d = x - PSI_ZERO - PSI_ZERO_LOW;
    if (Math.abs(d) <= NEAR_A_ZERO) {
      return d * horner(PSI_AT_ZERO, d);
    }
    if (x >= 0.5) {
      return psi(of(x)).hi();
    }
    DoubleDouble.Wave wave = of(x).sinCosPi();
    return psi(twoSum(1, -x)).plus(PI.times(wave.cos().over(wave.sin())).negated()).hi();
  }

  /** ln(1 + q) for q &gt;= 0, keeping the digits of a small q that 1 + q would lose. */
  private static DoubleDouble ln1p(DoubleDouble q) {
    if (q.hi() >= 1e-6) {
      return ONE.plus(q).ln(LN_FULL);
    }
    return q.times(DoubleDouble.horner(LN1P_TERMS, q, LN1P_TERMS.length));
  }

  /** B(p, q) = e^log * times, for p and q above zero. */
  private record BetaParts(DoubleDouble log, DoubleDouble times) {}

  /**
   * Beta for two positive arguments.
   *
   * <p>Gamma(p)/Gamma(p+q) is written as one difference rather than taken from two logarithms: for
   * p = 871431 and q = 0.0000073 those agree to eleven digits, and what the answer needs is
   * precisely what they do not agree on.
   */
  private static BetaParts betaParts(DoubleDouble p, DoubleDouble q) {
    DoubleDouble small = p.hi() < q.hi() ? p : q;
    DoubleDouble large = p.hi() < q.hi() ? q : p;
    // Both lifted together: Gamma(a)/Gamma(a+b) = Gamma(a+1)/Gamma(a+b+1) * (a+b)/a.
    DoubleDouble times = ONE;
    while (large.hi() < LIFT_TO) {
      times = times.times(large.plus(small).over(large));
      large = large.plus(ONE);
    }
    GammaParts b = gammaParts(small);
    DoubleDouble whole = large.plus(small);
    // log Gamma(a) - log Gamma(a+b) = b - (a-1/2) ln(1+b/a) - b ln(a+b) + the two corrections.
    DoubleDouble spread = large.plus(of(-0.5)).times(ln1p(small.over(large)));
    DoubleDouble slope = small.times(whole.ln(LN_FULL));
    DoubleDouble corrections = stirlingTail(large).plus(stirlingTail(whole).negated());
    DoubleDouble between =
        small.plus(spread.negated()).plus(corrections.plus(slope.negated()));
    return new BetaParts(b.log.plus(between), times.over(b.over));
  }

  /** Past this the smaller argument alone puts beta below the smallest double. */
  private static final double BETA_VANISHES = 1e6;

  /** Past this Gamma(a)/Gamma(a+b) is a^-b to every digit. */
  private static final double BETA_FAR = 1e30;

  private static final double BETA_NEXT_TO_ZERO = 1e-36;

  private static double betaPositive(
      DoubleDouble p, DoubleDouble q, DoubleDouble front, boolean invert) {
    DoubleDouble small = p.hi() < q.hi() ? p : q;
    DoubleDouble large = p.hi() < q.hi() ? q : p;
    if (small.hi() > BETA_VANISHES) {
      if (!invert || front.hi() == 0) {
        return 0;
      }
      return front.hi() > 0 ? Double.POSITIVE_INFINITY : Double.NEGATIVE_INFINITY;
    }
    BetaParts parts;
    if (large.hi() > BETA_FAR) {
      GammaParts b = gammaParts(small);
      DoubleDouble slope = small.times(large.ln(LN_FULL));
      parts = new BetaParts(b.log.plus(slope.negated()), ONE.over(b.over));
    } else {
      parts = betaParts(p, q);
    }
    DoubleDouble.Scaled e = (invert ? parts.log.negated() : parts.log).exp();
    DoubleDouble outside = invert ? front.over(parts.times) : front.times(parts.times);
    return outside.times(e.m()).toDouble(e.k());
  }

  /**
   * A negative argument is reflected to positive ones, where the three gammas can be taken as one
   * expression; which reflection depends on the signs.
   */
  static double beta(double a, double b) {
    if (Double.isNaN(a) || Double.isNaN(b) || isPole(a) || isPole(b)) {
      return Double.NaN;
    }
    if (Double.isInfinite(a) || Double.isInfinite(b)) {
      return a > 0 && b > 0 ? 0 : Double.NaN;
    }
    double small = Math.abs(a) < Math.abs(b) ? a : b;
    double large = Math.abs(a) < Math.abs(b) ? b : a;
    if (Math.abs(small) < BETA_NEXT_TO_ZERO) {
      return 1 / small - digamma(large);
    }
    if (small > 0 && large > 0) {
      return betaPositive(of(a), of(b), ONE, false);
    }

    DoubleDouble sum = twoSum(a, b);
    DoubleDouble rest = ONE.plus(sum.negated());
    DoubleDouble sinSum = sum.sinCosPi().sin();
    if (a < 0 && b < 0) {
      // pi sin pi(a+b) / (sin pi a sin pi b) / ((1-a-b) B(1-a, 1-b))
      DoubleDouble front =
          PI.times(sinSum)
              .over(of(a).sinCosPi().sin())
              .over(of(b).sinCosPi().sin().times(rest));
      return betaPositive(twoSum(1, -a), twoSum(1, -b), front, true);
    }
    double below = a < 0 ? a : b;
    double above = a < 0 ? b : a;
    DoubleDouble sinBelow = of(below).sinCosPi().sin();
    if (rest.hi() > 0) {
      // B(b, 1-a-b) sin pi(a+b) / sin pi a
      return betaPositive(of(above), rest, sinSum.over(sinBelow), false);
    }
    // pi / (b sin pi a) / B(1-a, a+b)
    return betaPositive(twoSum(1, -below), sum, PI.over(sinBelow.times(of(above))), true);
  }

  /** Where the direct sum for zeta stops and Euler–Maclaurin takes over. */
  private static final int ZETA_TERMS = 12;

  /** ln 2 … ln 12. */
  private static final DoubleDouble[] LN_OF = logarithms();

  private static DoubleDouble[] logarithms() {
    DoubleDouble[] out = new DoubleDouble[ZETA_TERMS + 1];
    for (int n = 2; n <= ZETA_TERMS; n += 1) {
      out[n] = of(n).ln(LN_FULL);
    }
    return out;
  }

  /** B2k/(2k)! for k = 1…8 — the Euler–Maclaurin corrections. */
  private static final double[] ZETA_BERNOULLI = {
    1.0 / 12,
    -1.0 / 720,
    1.0 / 30240,
    -1.0 / 1209600,
    1.0 / 47900160,
    -691.0 / 1307674368000.0,
    1.0 / 74724249600.0,
    -3617.0 / 10670622842880000.0,
  };

  /** Past this zeta(s) - 1 is below half an ulp of 1. */
  private static final double ZETA_IS_ONE = 60;

  /** n^-s in two doubles, for s up to 60. */
  private static DoubleDouble inversePower(int n, DoubleDouble s) {
    DoubleDouble.Scaled e = s.times(LN_OF[n]).negated().exp();
    double scale = 1;
    for (long i = e.k(); i < 0; i += 1) {
      scale /= 2;
    }
    return e.m().scaled(scale);
  }

  /**
   * zeta(s) for s &gt; 0, by Euler–Maclaurin: eleven terms of the sum, and corrections that make
   * them behave like all of them.
   *
   * <p>Below 1 the sum diverges and the corrections do not care: the eleven terms and the integral
   * that replaces the rest nearly cancel, which two doubles can afford.
   */
  private static DoubleDouble zetaPositive(DoubleDouble s) {
    if (s.hi() > ZETA_IS_ONE) {
      return ONE;
    }
    DoubleDouble total = ONE;
    for (int n = 2; n < ZETA_TERMS; n += 1) {
      total = total.plus(inversePower(n, s));
    }
    DoubleDouble last = inversePower(ZETA_TERMS, s);
    total = total.plus(last.scaled(0.5));
    DoubleDouble integral = of(ZETA_TERMS).times(last).over(s.plus(of(-1)));
    // The corrections are small enough for one double: each is a rising factorial over a growing
    // power.
    double corrections = 0;
    double rising = s.hi();
    double power = last.hi() / ZETA_TERMS;
    for (int k = 1; k <= ZETA_BERNOULLI.length; k += 1) {
      corrections += ZETA_BERNOULLI[k - 1] * rising * power;
      rising *= (s.hi() + 2 * k - 1) * (s.hi() + 2 * k);
      power /= ZETA_TERMS * ZETA_TERMS;
    }
    return total.plus(integral).plus(of(corrections));
  }

  /** Below this zeta is out of range of a double between its zeros. */
  private static final double ZETA_OVERFLOWS = -300;

  /** The even whole numbers below zero are zeros and come out exactly zero. */
  static double zeta(double s) {
    if (Double.isNaN(s) || s == Double.NEGATIVE_INFINITY) {
      return Double.NaN;
    }
    if (s == 1) {
      return Double.POSITIVE_INFINITY;
    }
    if (Math.abs(s) < NEXT_TO_ZERO) {
      return -0.5;
    }
    if (s > 0) {
      return zetaPositive(of(s)).hi();
    }
    // zeta(s) = 2 (2 pi)^(s-1) sin(pi s/2) Gamma(1-s) zeta(1-s)
    DoubleDouble sin = of(s / 2).sinCosPi().sin();
    if (sin.hi() == 0) {
      return 0;
    }
    if (s < ZETA_OVERFLOWS) {
      return sin.hi() > 0 ? Double.POSITIVE_INFINITY : Double.NEGATIVE_INFINITY;
    }
    DoubleDouble mirrored = twoSum(1, -s);
    GammaParts parts = gammaParts(mirrored);
    DoubleDouble.Scaled e = parts.log.plus(mirrored.times(LN_2PI).negated()).exp();
    DoubleDouble front = sin.scaled(2).times(zetaPositive(mirrored)).over(parts.over);
    return front.times(e.m()).toDouble(e.k());
  }
}
