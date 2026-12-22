using static Tdcv2.Maths.DoubleDouble;

namespace Tdcv2.Maths;

/// <summary>
/// Gamma and the functions built around it: <c>gamma</c>, <c>lgamma</c>, <c>digamma</c>,
/// <c>beta</c> and <c>zeta</c>.
/// </summary>
/// <remarks>
/// <para>
/// All five are differences of large things. Gamma ends in an exponential, which turns the absolute
/// error of a logarithm into a relative error of the answer; log Gamma and psi cross zero, where
/// nothing is left of the terms but their rounding; and left of the origin a reflection multiplies
/// something close to zero by something close to infinity. In single doubles that cost ten digits
/// of <c>beta(871431, 0.0000073)</c>, all of them in <c>zeta(1e-16)</c>, and three in
/// <c>gamma(-142.1)</c>. The arithmetic of <see cref="DoubleDouble"/> puts the loss below the
/// digits a double can hold, so each of these lands within 2 ulp of the true value.
/// </para>
/// <para>
/// The one exception: between two negative whole numbers <c>lgamma</c> and <c>digamma</c> cross
/// zero at points that are not doubles. For the few doubles closest to such a point the answer is
/// smaller than 1e-13 and what holds is the absolute error, below 1e-28.
/// </para>
/// <para>
/// Every line mirrors <c>typescript/src/math/gamma-family.ts</c> in the same ORDER of operations.
/// </para>
/// </remarks>
internal static class GammaFamily
{
    private static readonly DoubleDouble LnSqrt2Pi =
            new DoubleDouble(0.9189385332046728, -3.8782941580672414e-17);
    private static readonly DoubleDouble Ln2Pi =
            new DoubleDouble(1.8378770664093456, -7.756588316134483e-17);

    /// <summary>
    /// Below this an argument only ever contributes its reciprocal or its logarithm.
    /// </summary>
    private const double NextToZero = 1e-20;

    /// <summary>Above this only the leading term of Stirling's series is left.</summary>
    private const double FarOut = 1e17;

    /// <summary>
    /// Where Stirling's series is good to thirty digits; smaller arguments are lifted here.
    /// </summary>
    private const double LiftTo = 20;

    /// <summary>B2k/(2k(2k-1)) — Stirling's series for log Gamma, over 1/x^2.</summary>
    private static readonly DoubleDouble[] Stirling =
            Ratios(
                    1, 12, -1, 360, 1, 1260, -1, 1680, 1, 1188, -691, 360360, 1, 156, -3617, 122400, 43867,
                    244188, -174611, 125400, 77683, 5796, -236364091, 1506960, 657931, 300, -3392780147.0,
                    93960);

    /// <summary>-B2k/(2k) — its derivative, for psi.</summary>
    private static readonly DoubleDouble[] PsiSeries =
            Ratios(
                    -1, 12, 1, 120, -1, 252, 1, 240, -1, 132, 691, 32760, -1, 12, 3617, 8160, -43867, 14364,
                    174611, 6600, -77683, 276, 236364091, 65520, -657931, 12, 3392780147.0, 3480);

    /// <summary>ln(1 + q)/q over q.</summary>
    private static readonly DoubleDouble[] Ln1pTerms = Ratios(1, 1, -1, 2, 1, 3, -1, 4, 1, 5);

    /// <summary>Numerators and denominators in turn.</summary>
    private static DoubleDouble[] Ratios(params double[] pairs)
    {
        DoubleDouble[] result = new DoubleDouble[pairs.Length / 2];
        for (int i = 0; i < result.Length; i += 1)
        {
            result[i] = Of(pairs[2 * i]).Over(Of(pairs[2 * i + 1]));
        }
        return result;
    }

    /// <summary>log Gamma(1+d)/d and log Gamma(2+d)/d over d, for |d| &lt;= 2^-10.</summary>
    /// <remarks>
    /// log Gamma is zero at 1 and at 2. Any route that sums terms of size 1 has nothing left there
    /// but their rounding; expanded about the zero itself, the answer is d times a number that is
    /// nowhere near zero.
    /// </remarks>
    private static readonly double[] LgammaAt1 =
    {
        -0.5772156649015329,
        0.8224670334241132,
        -0.40068563438653143,
        0.27058080842778454,
        -0.20738555102867398,
        0.1695571769974082,
    };

    private static readonly double[] LgammaAt2 =
    {
        0.42278433509846713,
        0.3224670334241132,
        -0.0673523010531981,
        0.020580808427784546,
        -0.007385551028673986,
        0.0028905103307415234,
    };

    /// <summary>The positive zero of psi in two pieces, and psi(zero + d)/d over d.</summary>
    private const double PsiZero = 1.4616321449683622;

    private const double PsiZeroLow = 9.549995429965697e-17;
    private static readonly double[] PsiAtZero =
    {
        0.9676722454476212,
        -0.4427631689835921,
        0.258499760955651,
        -0.16394270544240652,
        0.10782405069126237,
        -0.07219956125645471,
    };

    private const double NearAZero = 1.0 / 1024;

    private static double Horner(double[] coeff, double z)
    {
        double sum = 0;
        for (int i = coeff.Length - 1; i >= 0; i -= 1)
        {
            sum = sum * z + coeff[i];
        }
        return sum;
    }

    /// <summary>Stirling's correction to log Gamma(y), for y &gt;= 20.</summary>
    private static DoubleDouble StirlingTail(DoubleDouble y)
    {
        DoubleDouble f = One.Over(y);
        return f.Times(DoubleDouble.Horner(Stirling, f.Times(f), Stirling.Length));
    }

    /// <summary>Gamma(y) = e^log / over, for y above zero.</summary>
    private readonly record struct GammaParts(DoubleDouble Log, DoubleDouble Over);

    /// <summary>Gamma for y &gt; 0, left as a logarithm and a divisor.</summary>
    /// <remarks>
    /// A small argument is lifted by Gamma(y) = Gamma(y+1)/y until Stirling's series is good, and
    /// the product of what it was divided by stays outside the logarithm: Gamma itself then never
    /// pays for taking its logarithm and undoing it.
    /// </remarks>
    private static GammaParts GammaPartsOf(DoubleDouble y)
    {
        DoubleDouble at = y;
        DoubleDouble over = One;
        while (at.Hi < LiftTo)
        {
            over = over.Times(at);
            at = at.Plus(One);
        }
        DoubleDouble lead = at.Plus(Of(-0.5)).Times(at.Ln(LnFull));
        return new GammaParts(
                lead.Plus(at.Negated()).Plus(LnSqrt2Pi).Plus(StirlingTail(at)), over);
    }

    /// <summary>log Gamma(y) for y &gt; 0, away from its zeros.</summary>
    private static DoubleDouble LnGamma(DoubleDouble y)
    {
        GammaParts parts = GammaPartsOf(y);
        return parts.Over.Hi == 1
                ? parts.Log
                : parts.Log.Plus(parts.Over.Ln(LnFull).Negated());
    }

    /// <summary>Is x one of 0, -1, -2, …, where Gamma has a pole?</summary>
    private static bool IsPole(double x)
    {
        return x <= 0 && x == System.Math.Truncate(x);
    }

    public static double Lgamma(double x)
    {
        if (double.IsNaN(x))
        {
            return double.NaN;
        }
        if (double.IsInfinity(x) || IsPole(x))
        {
            return double.PositiveInfinity;
        }
        if (System.Math.Abs(x) < NextToZero)
        {
            return -Of(System.Math.Abs(x)).Ln(LnBrisk).Hi;
        }
        if (x == 1)
        {
            return 0; // the series would give it a minus sign
        }
        if (System.Math.Abs(x - 1) <= NearAZero)
        {
            return (x - 1) * Horner(LgammaAt1, x - 1);
        }
        if (System.Math.Abs(x - 2) <= NearAZero)
        {
            return (x - 2) * Horner(LgammaAt2, x - 2);
        }
        if (x > FarOut)
        {
            return x * Of(x).Ln(LnBrisk).Plus(Of(-1)).Hi;
        }
        if (x >= 0.5)
        {
            return LnGamma(Of(x)).Hi;
        }
        DoubleDouble sin = Of(x).SinCosPi().Sin;
        DoubleDouble reflected = Pi.Over(sin.Hi < 0 ? sin.Negated() : sin).Ln(LnFull);
        return reflected.Plus(LnGamma(TwoSum(1, -x)).Negated()).Hi;
    }

    /// <summary>A whole number up to 23 is multiplied out, which is exact and quicker.</summary>
    public static double Gamma(double x)
    {
        if (double.IsNaN(x))
        {
            return double.NaN;
        }
        if (x == double.PositiveInfinity)
        {
            return double.PositiveInfinity;
        }
        if (x == double.NegativeInfinity || IsPole(x))
        {
            return double.NaN;
        }
        if (System.Math.Abs(x) < NextToZero)
        {
            return 1 / x;
        }
        // Past these ends the answer is larger than any double, or smaller than any.
        if (x > 172)
        {
            return double.PositiveInfinity;
        }
        if (x < -190)
        {
            return 0;
        }
        if (x == System.Math.Truncate(x) && x <= 23)
        {
            double result = 1;
            for (double k = 2; k < x; k += 1)
            {
                result *= k;
            }
            return result;
        }
        if (x >= 0.5)
        {
            GammaParts parts = GammaPartsOf(Of(x));
            DoubleDouble.Power e = parts.Log.Exp();
            return e.M.Over(parts.Over).ToDouble(e.K);
        }
        GammaParts mirrored = GammaPartsOf(TwoSum(1, -x));
        DoubleDouble.Power inverse = mirrored.Log.Negated().Exp();
        DoubleDouble front = Pi.Times(mirrored.Over).Over(Of(x).SinCosPi().Sin);
        return front.Times(inverse.M).ToDouble(inverse.K);
    }

    /// <summary>psi(y) for y &gt; 0, away from its zero.</summary>
    private static DoubleDouble Psi(DoubleDouble y)
    {
        DoubleDouble at = y;
        DoubleDouble lifted = DoubleDouble.Zero;
        while (at.Hi < LiftTo)
        {
            lifted = lifted.Plus(One.Over(at));
            at = at.Plus(One);
        }
        DoubleDouble f = One.Over(at);
        DoubleDouble f2 = f.Times(f);
        DoubleDouble tail = f2.Times(DoubleDouble.Horner(PsiSeries, f2, PsiSeries.Length));
        DoubleDouble lead = at.Ln(LnFull).Plus(f.Scaled(-0.5));
        return lead.Plus(tail).Plus(lifted.Negated());
    }

    public static double Digamma(double x)
    {
        if (double.IsNaN(x))
        {
            return double.NaN;
        }
        if (x == double.PositiveInfinity)
        {
            return double.PositiveInfinity;
        }
        if (x == double.NegativeInfinity || IsPole(x))
        {
            return double.NaN;
        }
        if (System.Math.Abs(x) < NextToZero)
        {
            return -1 / x;
        }
        if (x > FarOut)
        {
            return Of(x).Ln(LnBrisk).Hi;
        }
        double d = x - PsiZero - PsiZeroLow;
        if (System.Math.Abs(d) <= NearAZero)
        {
            return d * Horner(PsiAtZero, d);
        }
        if (x >= 0.5)
        {
            return Psi(Of(x)).Hi;
        }
        DoubleDouble.Wave wave = Of(x).SinCosPi();
        return Psi(TwoSum(1, -x)).Plus(Pi.Times(wave.Cos.Over(wave.Sin)).Negated()).Hi;
    }

    /// <summary>
    /// ln(1 + q) for q &gt;= 0, keeping the digits of a small q that 1 + q would lose.
    /// </summary>
    private static DoubleDouble Ln1p(DoubleDouble q)
    {
        if (q.Hi >= 1e-6)
        {
            return One.Plus(q).Ln(LnFull);
        }
        return q.Times(DoubleDouble.Horner(Ln1pTerms, q, Ln1pTerms.Length));
    }

    /// <summary>B(p, q) = e^log * times, for p and q above zero.</summary>
    private readonly record struct BetaParts(DoubleDouble Log, DoubleDouble Times);

    /// <summary>Beta for two positive arguments.</summary>
    /// <remarks>
    /// Gamma(p)/Gamma(p+q) is written as one difference rather than taken from two logarithms: for
    /// p = 871431 and q = 0.0000073 those agree to eleven digits, and what the answer needs is
    /// precisely what they do not agree on.
    /// </remarks>
    private static BetaParts BetaPartsOf(DoubleDouble p, DoubleDouble q)
    {
        DoubleDouble small = p.Hi < q.Hi ? p : q;
        DoubleDouble large = p.Hi < q.Hi ? q : p;
        // Both lifted together: Gamma(a)/Gamma(a+b) = Gamma(a+1)/Gamma(a+b+1) * (a+b)/a.
        DoubleDouble times = One;
        while (large.Hi < LiftTo)
        {
            times = times.Times(large.Plus(small).Over(large));
            large = large.Plus(One);
        }
        GammaParts b = GammaPartsOf(small);
        DoubleDouble whole = large.Plus(small);
        // log Gamma(a) - log Gamma(a+b) = b - (a-1/2) ln(1+b/a) - b ln(a+b) + the two corrections.
        DoubleDouble spread = large.Plus(Of(-0.5)).Times(Ln1p(small.Over(large)));
        DoubleDouble slope = small.Times(whole.Ln(LnFull));
        DoubleDouble corrections = StirlingTail(large).Plus(StirlingTail(whole).Negated());
        DoubleDouble between =
                small.Plus(spread.Negated()).Plus(corrections.Plus(slope.Negated()));
        return new BetaParts(b.Log.Plus(between), times.Over(b.Over));
    }

    /// <summary>Past this the smaller argument alone puts beta below the smallest double.</summary>
    private const double BetaVanishes = 1e6;

    /// <summary>Past this Gamma(a)/Gamma(a+b) is a^-b to every digit.</summary>
    private const double BetaFar = 1e30;

    private const double BetaNextToZero = 1e-36;

    private static double BetaPositive(
            DoubleDouble p, DoubleDouble q, DoubleDouble front, bool invert)
            {
        DoubleDouble small = p.Hi < q.Hi ? p : q;
        DoubleDouble large = p.Hi < q.Hi ? q : p;
        if (small.Hi > BetaVanishes)
        {
            if (!invert || front.Hi == 0)
            {
                return 0;
            }
            return front.Hi > 0 ? double.PositiveInfinity : double.NegativeInfinity;
        }
        BetaParts parts;
        if (large.Hi > BetaFar)
        {
            GammaParts b = GammaPartsOf(small);
            DoubleDouble slope = small.Times(large.Ln(LnFull));
            parts = new BetaParts(b.Log.Plus(slope.Negated()), One.Over(b.Over));
        }
        else
        {
            parts = BetaPartsOf(p, q);
        }
        DoubleDouble.Power e = (invert ? parts.Log.Negated() : parts.Log).Exp();
        DoubleDouble outside = invert ? front.Over(parts.Times) : front.Times(parts.Times);
        return outside.Times(e.M).ToDouble(e.K);
    }

    /// <summary>
    /// A negative argument is reflected to positive ones, where the three gammas can be taken as
    /// one expression; which reflection depends on the signs.
    /// </summary>
    public static double Beta(double a, double b)
    {
        if (double.IsNaN(a) || double.IsNaN(b) || IsPole(a) || IsPole(b))
        {
            return double.NaN;
        }
        if (double.IsInfinity(a) || double.IsInfinity(b))
        {
            return a > 0 && b > 0 ? 0 : double.NaN;
        }
        double small = System.Math.Abs(a) < System.Math.Abs(b) ? a : b;
        double large = System.Math.Abs(a) < System.Math.Abs(b) ? b : a;
        if (System.Math.Abs(small) < BetaNextToZero)
        {
            return 1 / small - Digamma(large);
        }
        if (small > 0 && large > 0)
        {
            return BetaPositive(Of(a), Of(b), One, false);
        }

        DoubleDouble sum = TwoSum(a, b);
        DoubleDouble rest = One.Plus(sum.Negated());
        DoubleDouble sinSum = sum.SinCosPi().Sin;
        if (a < 0 && b < 0)
        {
            // pi sin pi(a+b) / (sin pi a sin pi b) / ((1-a-b) B(1-a, 1-b))
            DoubleDouble front =
                    Pi.Times(sinSum)
                            .Over(Of(a).SinCosPi().Sin)
                            .Over(Of(b).SinCosPi().Sin.Times(rest));
            return BetaPositive(TwoSum(1, -a), TwoSum(1, -b), front, true);
        }
        double below = a < 0 ? a : b;
        double above = a < 0 ? b : a;
        DoubleDouble sinBelow = Of(below).SinCosPi().Sin;
        if (rest.Hi > 0)
        {
            // B(b, 1-a-b) sin pi(a+b) / sin pi a
            return BetaPositive(Of(above), rest, sinSum.Over(sinBelow), false);
        }
        // pi / (b sin pi a) / B(1-a, a+b)
        return BetaPositive(TwoSum(1, -below), sum, Pi.Over(sinBelow.Times(Of(above))), true);
    }

    /// <summary>Where the direct sum for zeta stops and Euler–Maclaurin takes over.</summary>
    private const int ZetaTerms = 12;

    /// <summary>ln 2 … ln 12.</summary>
    private static readonly DoubleDouble[] LnOf = Logarithms();

    private static DoubleDouble[] Logarithms()
    {
        DoubleDouble[] result = new DoubleDouble[ZetaTerms + 1];
        for (int n = 2; n <= ZetaTerms; n += 1)
        {
            result[n] = Of(n).Ln(LnFull);
        }
        return result;
    }

    /// <summary>B2k/(2k)! for k = 1…8 — the Euler–Maclaurin corrections.</summary>
    private static readonly double[] ZetaBernoulli =
    {
        1.0 / 12,
        -1.0 / 720,
        1.0 / 30240,
        -1.0 / 1209600,
        1.0 / 47900160,
        -691.0 / 1307674368000.0,
        1.0 / 74724249600.0,
        -3617.0 / 10670622842880000.0,
    };

    /// <summary>Past this zeta(s) - 1 is below half an ulp of 1.</summary>
    private const double ZetaIsOne = 60;

    /// <summary>n^-s in two doubles, for s up to 60.</summary>
    private static DoubleDouble InversePower(int n, DoubleDouble s)
    {
        DoubleDouble.Power e = s.Times(LnOf[n]).Negated().Exp();
        double scale = 1;
        for (long i = e.K; i < 0; i += 1)
        {
            scale /= 2;
        }
        return e.M.Scaled(scale);
    }

    /// <summary>
    /// zeta(s) for s &gt; 0, by Euler–Maclaurin: eleven terms of the sum, and corrections that make
    /// them behave like all of them.
    /// </summary>
    /// <remarks>
    /// Below 1 the sum diverges and the corrections do not care: the eleven terms and the integral
    /// that replaces the rest nearly cancel, which two doubles can afford.
    /// </remarks>
    private static DoubleDouble ZetaPositive(DoubleDouble s)
    {
        if (s.Hi > ZetaIsOne)
        {
            return One;
        }
        DoubleDouble total = One;
        for (int n = 2; n < ZetaTerms; n += 1)
        {
            total = total.Plus(InversePower(n, s));
        }
        DoubleDouble last = InversePower(ZetaTerms, s);
        total = total.Plus(last.Scaled(0.5));
        DoubleDouble integral = Of(ZetaTerms).Times(last).Over(s.Plus(Of(-1)));
        // The corrections are small enough for one double: each is a rising factorial over a growing
        // power.
        double corrections = 0;
        double rising = s.Hi;
        double power = last.Hi / ZetaTerms;
        for (int k = 1; k <= ZetaBernoulli.Length; k += 1)
        {
            corrections += ZetaBernoulli[k - 1] * rising * power;
            rising *= (s.Hi + 2 * k - 1) * (s.Hi + 2 * k);
            power /= ZetaTerms * ZetaTerms;
        }
        return total.Plus(integral).Plus(Of(corrections));
    }

    /// <summary>Below this zeta is out of range of a double between its zeros.</summary>
    private const double ZetaOverflows = -300;

    /// <summary>The even whole numbers below zero are zeros and come out exactly zero.</summary>
    public static double Zeta(double s)
    {
        if (double.IsNaN(s) || s == double.NegativeInfinity)
        {
            return double.NaN;
        }
        if (s == 1)
        {
            return double.PositiveInfinity;
        }
        if (System.Math.Abs(s) < NextToZero)
        {
            return -0.5;
        }
        if (s > 0)
        {
            return ZetaPositive(Of(s)).Hi;
        }
        // zeta(s) = 2 (2 pi)^(s-1) sin(pi s/2) Gamma(1-s) zeta(1-s)
        DoubleDouble sin = Of(s / 2).SinCosPi().Sin;
        if (sin.Hi == 0)
        {
            return 0;
        }
        if (s < ZetaOverflows)
        {
            return sin.Hi > 0 ? double.PositiveInfinity : double.NegativeInfinity;
        }
        DoubleDouble mirrored = TwoSum(1, -s);
        GammaParts parts = GammaPartsOf(mirrored);
        DoubleDouble.Power e = parts.Log.Plus(mirrored.Times(Ln2Pi).Negated()).Exp();
        DoubleDouble front = sin.Scaled(2).Times(ZetaPositive(mirrored)).Over(parts.Over);
        return front.Times(e.M).ToDouble(e.K);
    }
}
