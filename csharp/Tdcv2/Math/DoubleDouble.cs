namespace Tdcv2.Maths;

/// <summary>
/// Double-double arithmetic — a number carried as the sum of two doubles, <c>hi + lo</c>, with
/// <c>lo</c> at most half an ulp of <c>hi</c>.
/// </summary>
/// <remarks>
/// <para>
/// Some functions cannot be good to a few ulp when every step is one double wide. <c>exp</c> turns
/// the ABSOLUTE error of its argument into a RELATIVE error of its answer, so <c>exp(y * log x)</c>
/// with |y * log x| = 300 loses three hundred times what the logarithm lost; and next to a zero or
/// a pole the answer is what is left of two large numbers after they cancel. <c>pow</c>, Gamma, log
/// Gamma, psi, beta and zeta all go through one or both. Carried in two doubles — about 32
/// significant digits — the loss happens far below the digits that are printed.
/// </para>
/// <para>
/// Only <c>+ - * /</c>, which IEEE-754 gives exactly one legal answer, in the ORDER of
/// <c>typescript/src/math/double-double.ts</c>. No fused multiply-add anywhere: not every language
/// has one, and one that slipped in would change the low half.
/// </para>
/// </remarks>
internal readonly record struct DoubleDouble(double Hi, double Lo)
{
    /// <summary>2^27 + 1 — Dekker's splitting constant.</summary>
    private const double Split = 134217729;

    /// <summary>ln 2, pi and pi/2 to thirty-two digits.</summary>
    public static readonly DoubleDouble Ln2 = new DoubleDouble(0.6931471805599453, 2.3190468138462996e-17);

    public static readonly DoubleDouble Pi = new DoubleDouble(3.141592653589793, 1.2246467991473532e-16);
    public static readonly DoubleDouble PiOver2 =
        new DoubleDouble(1.5707963267948966, 6.123233995736766e-17);

    public static readonly DoubleDouble Zero = new DoubleDouble(0, 0);
    public static readonly DoubleDouble One = new DoubleDouble(1, 0);

    public static DoubleDouble Of(double x)
    {
        return new DoubleDouble(x, 0);
    }

    /// <summary><c>a + b</c> and exactly what the rounding threw away.</summary>
    public static DoubleDouble TwoSum(double a, double b)
    {
        double s = a + b;
        double t = s - a;
        return new DoubleDouble(s, a - (s - t) + (b - t));
    }

    /// <summary>The same, for |a| &gt;= |b|.</summary>
    private static DoubleDouble QuickTwoSum(double a, double b)
    {
        double s = a + b;
        return new DoubleDouble(s, b - (s - a));
    }

    /// <summary>
    /// <c>a * b</c> and exactly what the rounding threw away. Both sides below 2^996.
    /// </summary>
    public static DoubleDouble TwoProd(double a, double b)
    {
        double p = a * b;
        double s = Split * a;
        double ah = s - (s - a);
        double al = a - ah;
        double t = Split * b;
        double bh = t - (t - b);
        double bl = b - bh;
        return new DoubleDouble(p, ah * bh - p + ah * bl + al * bh + al * bl);
    }

    public DoubleDouble Plus(DoubleDouble b)
    {
        DoubleDouble s = TwoSum(Hi, b.Hi);
        DoubleDouble t = TwoSum(Lo, b.Lo);
        DoubleDouble u = QuickTwoSum(s.Hi, s.Lo + t.Hi);
        return QuickTwoSum(u.Hi, u.Lo + t.Lo);
    }

    public DoubleDouble Times(DoubleDouble b)
    {
        DoubleDouble p = TwoProd(Hi, b.Hi);
        return QuickTwoSum(p.Hi, p.Lo + (Hi * b.Lo + Lo * b.Hi));
    }

    public DoubleDouble Over(DoubleDouble b)
    {
        double q1 = Hi / b.Hi;
        DoubleDouble r1 = Plus(Of(-q1).Times(b));
        double q2 = r1.Hi / b.Hi;
        DoubleDouble r2 = r1.Plus(Of(-q2).Times(b));
        double q3 = r2.Hi / b.Hi;
        DoubleDouble q = QuickTwoSum(q1, q2);
        return QuickTwoSum(q.Hi, q.Lo + q3);
    }

    public DoubleDouble Negated()
    {
        return new DoubleDouble(-Hi, -Lo);
    }

    /// <summary>Both halves by a power of two, which is exact.</summary>
    public DoubleDouble Scaled(double powerOfTwo)
    {
        return new DoubleDouble(Hi * powerOfTwo, Lo * powerOfTwo);
    }

    /// <summary>How many terms of the series for <c>ln</c> and of 1/n! are kept.</summary>
    private const int LnTerms = 21;

    private const int FactorialTerms = 30;

    /// <summary>1/(2k+1), for the atanh series behind <c>ln</c>.</summary>
    private static readonly DoubleDouble[] InverseOdd = OddReciprocals();

    /// <summary>1/n! — one table for the exponential, the sine and the cosine.</summary>
    private static readonly DoubleDouble[] InverseFactorial = FactorialReciprocals();

    private static readonly DoubleDouble[] ExpTerms = InverseFactorial[..19];

    /// <summary>
    /// 1/(2k+1)! and 1/(2k)! with alternating signs — sin(t)/t and cos(t) over t^2.
    /// </summary>
    private static readonly DoubleDouble[] SinTerms = Alternating(1);

    private static readonly DoubleDouble[] CosTerms = Alternating(0);

    private static DoubleDouble[] OddReciprocals()
    {
        DoubleDouble[] result = new DoubleDouble[LnTerms];
        for (int k = 0; k < LnTerms; k += 1)
        {
            result[k] = One.Over(Of(2 * k + 1));
        }
        return result;
    }

    private static DoubleDouble[] FactorialReciprocals()
    {
        DoubleDouble[] result = new DoubleDouble[FactorialTerms];
        result[0] = One;
        for (int n = 1; n < FactorialTerms; n += 1)
        {
            result[n] = result[n - 1].Over(Of(n));
        }
        return result;
    }

    private static DoubleDouble[] Alternating(int first)
    {
        DoubleDouble[] result = new DoubleDouble[(FactorialTerms - first + 1) / 2];
        for (int k = 0; k < result.Length; k += 1)
        {
            DoubleDouble c = InverseFactorial[first + 2 * k];
            result[k] = k % 2 == 0 ? c : c.Negated();
        }
        return result;
    }

    /// <summary>
    /// A polynomial in <c>z</c>, ascending coefficients, the first <c>wide</c> of them carried in
    /// two doubles and the rest in one.
    /// </summary>
    /// <remarks>
    /// The high terms are small, so an ordinary rounding there lands far below the low half of the
    /// sum — and an ordinary step is a tenth of the price.
    /// </remarks>
    public static DoubleDouble Horner(DoubleDouble[] coeff, DoubleDouble z, int wide)
    {
        double tail = 0;
        for (int i = coeff.Length - 1; i >= wide; i -= 1)
        {
            tail = tail * z.Hi + coeff[i].Hi;
        }
        DoubleDouble sum = Of(tail);
        for (int i = wide - 1; i >= 0; i -= 1)
        {
            sum = sum.Times(z).Plus(coeff[i]);
        }
        return sum;
    }

    /// <summary>Enough wide terms for an answer that is only going to be rounded.</summary>
    public const int LnBrisk = 4;

    /// <summary>
    /// Every term wide, for an answer that will still have something subtracted from it.
    /// </summary>
    public const int LnFull = LnTerms;

    /// <summary>
    /// <c>ln x</c> for a finite x above zero, by the route <c>TdcMath.log</c> takes. <c>m - 1</c>
    /// is exact, so the answer keeps its digits next to x = 1, where it approaches zero.
    /// </summary>
    public DoubleDouble Ln(int wide)
    {
        double m = Hi;
        double l = Lo;
        double e = 0;
        while (m >= 1.4142135623730951)
        {
            m /= 2;
            l /= 2;
            e += 1;
        }
        while (m < 0.7071067811865476)
        {
            m *= 2;
            l *= 2;
            e -= 1;
        }
        DoubleDouble x = new DoubleDouble(m, l);
        DoubleDouble s = x.Plus(Of(-1)).Over(x.Plus(One));
        DoubleDouble series = s.Times(Horner(InverseOdd, s.Times(s), wide));
        return Of(e).Times(Ln2).Plus(series.Scaled(2));
    }

    /// <summary>
    /// A value <c>m * 2^k</c>: what an exponential is before anybody decides it fits.
    /// </summary>
    public readonly record struct Power(DoubleDouble M, long K);

    /// <summary><c>e^x</c>, good to about 2^-70, for |x| below 10^9.</summary>
    public Power Exp()
    {
        double shifted = Hi / Ln2.Hi + (Hi >= 0 ? 0.5 : -0.5);
        double k = shifted < 0 ? System.Math.Ceiling(shifted) : System.Math.Floor(shifted);
        DoubleDouble r = Plus(Of(-k).Times(Ln2));
        return new Power(Horner(ExpTerms, r, 6), (long)k);
    }

    /// <summary>
    /// The largest exponent of a double, and one no rounding brings back from zero.
    /// </summary>
    private const long MaxExponent = 1023;

    private const long MinExponent = -1080;

    /// <summary>
    /// <c>this * 2^k</c> as the nearest double, rounding once even where it is subnormal.
    /// </summary>
    public double ToDouble(long k)
    {
        double v = Hi;
        if (v == 0)
        {
            return 0;
        }
        if (double.IsNaN(v) || double.IsInfinity(v))
        {
            return v;
        }
        long e = k;
        while (System.Math.Abs(v) >= 2)
        {
            v /= 2;
            e += 1;
        }
        while (System.Math.Abs(v) < 1)
        {
            v *= 2;
            e -= 1;
        }
        if (e > MaxExponent)
        {
            return v > 0 ? double.PositiveInfinity : double.NegativeInfinity;
        }
        if (e < MinExponent)
        {
            return 0;
        }
        return ScaleByPowerOfTwo(v, e);
    }

    /// <summary>The most halvings that keep a value near 1 inside the normal range.</summary>
    private const long DeepestNormalHalving = 1021;

    /// <summary>
    /// Halve <c>value</c> exactly <c>count</c> times. Exact while the result stays normal.
    /// </summary>
    private static double HalveTimes(double value, long count)
    {
        double result = value;
        for (long i = 0; i < count; i += 1)
        {
            result /= 2;
        }
        return result;
    }

    /// <summary><c>value * 2^n</c> for a value near 1.</summary>
    /// <remarks>
    /// <para>
    /// Stepping one power at a time is exact — while the numbers stay normal. Below 2^-1022 they
    /// are not: a subnormal has fewer bits than it started with, and every further halving rounds
    /// again. Halving all the way down that way threw away most of the answer — <c>exp(-730)</c>
    /// came back 9.22631e-318 against a true 9.226315e-318, and <c>exp(-745)</c> came back 0
    /// against 5e-324.
    /// </para>
    /// <para>
    /// So a deep scaling is split: down to the edge of the normal range in exact steps, then ONE
    /// multiplication by a small power of two — itself exact, being no smaller than 2^-59.
    /// </para>
    /// </remarks>
    public static double ScaleByPowerOfTwo(double value, long n)
    {
        if (n >= -DeepestNormalHalving)
        {
            double result = value;
            long k = n;
            while (k > 0)
            {
                result *= 2;
                k -= 1;
            }
            return HalveTimes(result, -k);
        }
        double atTheEdge = HalveTimes(value, DeepestNormalHalving);
        double remainder = HalveTimes(1, -(n + DeepestNormalHalving));
        return atTheEdge * remainder;
    }

    /// <summary><c>sin</c> and <c>cos</c> of one angle.</summary>
    public readonly record struct Wave(DoubleDouble Sin, DoubleDouble Cos);

    /// <summary><c>sin(pi r)</c> and <c>cos(pi r)</c> for |r| &lt;= 1/4.</summary>
    private static Wave QuarterWave(DoubleDouble r)
    {
        DoubleDouble t = Pi.Times(r);
        DoubleDouble z = t.Times(t);
        return new Wave(
                t.Times(Horner(SinTerms, z, SinTerms.Length)), Horner(CosTerms, z, CosTerms.Length));
    }

    /// <summary>
    /// <c>sin(pi x)</c> and <c>cos(pi x)</c>, taken from the distance to the nearest whole number.
    /// </summary>
    /// <remarks>
    /// The reflections of Gamma, psi and zeta need these next to the integers, where the sine
    /// approaches zero. The whole part comes off exactly BEFORE pi is brought in, so the answer
    /// keeps all its digits however close the zero is.
    /// </remarks>
    public Wave SinCosPi()
    {
        double n = System.Math.Floor(Hi + 0.5);
        DoubleDouble r = TwoSum(Hi - n, Lo);
        DoubleDouble sin;
        DoubleDouble cos;
        if (System.Math.Abs(r.Hi) <= 0.25)
        {
            Wave wave = QuarterWave(r);
            sin = wave.Sin;
            cos = wave.Cos;
        }
        else
        {
            // Past an eighth of a turn the two trade places: sin(pi r) = cos(pi(1/2 - r)).
            bool right = r.Hi > 0;
            Wave other = QuarterWave(Of(0.5).Plus(right ? r.Negated() : r));
            sin = right ? other.Cos : other.Cos.Negated();
            cos = other.Sin;
        }
        return n % 2 == 0 ? new Wave(sin, cos) : new Wave(sin.Negated(), cos.Negated());
    }
}
