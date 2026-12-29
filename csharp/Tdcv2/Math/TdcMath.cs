namespace Tdcv2.Maths;

/// <summary>
/// TdcMath — the transcendental functions, computed by TDC rather than by .NET.
///
/// <para>IEEE-754 pins down <c>+</c>, <c>-</c>, <c>*</c>, <c>/</c> and <c>sqrt</c>: each has
/// exactly one legal answer, so every language agrees. It says nothing about <c>sin</c>,
/// <c>cos</c>, <c>exp</c>, <c>log</c> or <c>pow</c> — every libm picks its own algorithm — and
/// the difference is real. Measured on one machine:</para>
///
/// <code>
/// tan(1)      Node 3ff8eb245cbee3a6   Python 3ff8eb245cbee3a5
/// cos(1000)   Node 3fe1ff026793f1bb   Python 3fe1ff026793f1bc
/// </code>
///
/// <para>In <c>timeseries</c> that never shows, because every number is rounded to a decimal
/// string before it becomes output. An <c>if=</c> has no rounding step, so a comparison turns
/// that bit into a different row and a different file.</para>
///
/// <para><b>Nothing here may call a transcendental of the host.</b> No <c>Math.Sin</c>, no
/// <c>Math.Exp</c>, no <c>Math.Pow</c>. Only <c>+ - * /</c>, <c>Math.Sqrt</c> (correctly rounded
/// by the standard, verified equal across the implementations), and the exact operations
/// <c>Math.Abs</c> and <c>Math.Truncate</c>.</para>
///
/// <para>Every line mirrors <c>typescript/src/math/tdc-math.ts</c> in the same ORDER of
/// operations. That order is the contract: float addition is not associative, so regrouping a
/// sum would change the last bit and break the shared case that compares them.</para>
/// </summary>
internal static class TdcMath
{
    public const double Pi = 3.141592653589793;
    public const double E = 2.718281828459045;

    // ln 2, split so `k * Ln2Hi` keeps the low bits a single constant would drop.
    // The constant carries 21 zero low bits, so any k this reduction produces
    // multiplies without rounding.
    private const double Ln2Hi = 0.6931471803691238;
    private const double Ln2Lo = 1.9082149292705877e-10;
    private const double Ln2 = 0.6931471805599453;

    private const double PiOver2 = 1.5707963267948966;

    // pi/4 and 3pi/4 — the quadrant answers Atan2 returns.
    private const double PiOver4 = 0.7853981633974483;
    private const double ThreePiOver4 = 2.356194490192345;

    /// <summary>
    /// Taylor coefficients for (sin(r) − r)/r³ over r², ascending. The count is set by the WORST
    /// point of the reduced interval, |r| = π/4, not by a typical one.
    /// </summary>
    private static readonly double[] SinCoeff =
    {
        -1.0 / 6.0,
        1.0 / 120.0,
        -1.0 / 5040.0,
        1.0 / 362880.0,
        -1.0 / 39916800.0,
        1.0 / 6227020800.0,
        -1.0 / 1307674368000.0,
        1.0 / 355687428096000.0,
    };

    /// <summary>
    /// Taylor coefficients for (cos(r) − 1)/r² over r², ascending. The last two are not optional:
    /// stopping at 1/14! is thirteen ulp out at |r| = π/4, and Sin and Tan both inherit that,
    /// since a quarter-turn reduction routes half of all arguments through this series.
    /// </summary>
    private static readonly double[] CosCoeff =
    {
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

    /// <summary>
    /// Taylor coefficients for eʳ over r, ascending: 1/n!. Horner rather than a forward
    /// recurrence, which rounds twice per term and carries the error forward: 4 ulp against 1 for
    /// the same number of terms.
    /// </summary>
    private static readonly double[] ExpCoeff =
    {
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

    /// <summary>
    /// Taylor coefficients for atan(t)/t over t², ascending. Twenty-four, because the reduction
    /// halves the argument ONCE and no more: measured, one halving with this many terms lands at
    /// 2 ulp, two halvings with sixteen at 3, three with twelve at 4. Series terms are cheaper
    /// than reduction steps here, which is the opposite of the usual advice.
    /// </summary>
    private static readonly double[] AtanCoeff =
    {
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

    /// <summary>Taylor coefficients for sinh(x)/x over x², ascending: 1/(2n+1)!.</summary>
    private static readonly double[] SinhCoeff =
    {
        1.0,
        1.0 / 6.0,
        1.0 / 120.0,
        1.0 / 5040.0,
        1.0 / 362880.0,
        1.0 / 39916800.0,
        1.0 / 6227020800.0,
        1.0 / 1307674368000.0,
    };

    /// <summary>Taylor coefficients for cosh(x) over x², ascending: 1/(2n)!.</summary>
    private static readonly double[] CoshCoeff =
    {
        1.0,
        1.0 / 2.0,
        1.0 / 24.0,
        1.0 / 720.0,
        1.0 / 40320.0,
        1.0 / 3628800.0,
        1.0 / 479001600.0,
        1.0 / 87178291200.0,
    };

    private const double ExpOverflow = 709.782712893384;
    private const double ExpUnderflow = -745.1332191019411;

    /// <summary>Taylor coefficients for (eˣ − 1)/x over x, ascending: 1/(n+1)!.</summary>
    private static readonly double[] Expm1Coeff =
    {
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

    /// <summary>Horner over z, ascending coefficients — the shape every series here uses.</summary>
    private static double Horner(double[] coeff, double z)
    {
        double total = 0;
        for (int i = coeff.Length - 1; i >= 0; i -= 1)
        {
            total = (total * z) + coeff[i];
        }
        return total;
    }

    /// <summary>
    /// Delegated: IEEE-754 requires square root to be correctly rounded, so there is one legal
    /// answer and every implementation must give it.
    /// </summary>
    public static double Sqrt(double x)
    {
        if (double.IsNaN(x) || x < 0) return double.NaN;
        return System.Math.Sqrt(x);
    }

    /// <summary><c>exp(x)</c> — range-reduced to 2^k · e^r with |r| &lt;= ln2/2, then Taylor.</summary>
    public static double Exp(double x)
    {
        if (double.IsNaN(x)) return double.NaN;
        if (x > ExpOverflow) return double.PositiveInfinity;
        if (x < ExpUnderflow) return 0;
        double k = System.Math.Truncate((x / Ln2) + (x >= 0 ? 0.5 : -0.5));
        double r = x - (k * Ln2Hi) - (k * Ln2Lo);
        return DoubleDouble.ScaleByPowerOfTwo(Horner(ExpCoeff, r), (long)k);
    }

    /// <summary><c>log(x)</c> — x = m · 2^e by exact halving, then 2·atanh((m−1)/(m+1)).</summary>
    public static double Log(double x)
    {
        if (double.IsNaN(x) || x < 0) return double.NaN;
        if (x == 0) return double.NegativeInfinity;
        if (double.IsPositiveInfinity(x)) return double.PositiveInfinity;
        double m = x;
        double e = 0;
        while (m >= 1.4142135623730951)
        {
            m /= 2;
            e += 1;
        }
        while (m < 0.7071067811865476)
        {
            m *= 2;
            e -= 1;
        }
        double s = (m - 1) / (m + 1);
        return (2 * s * AtanhSeries(s * s, 25)) + (e * Ln2Hi) + (e * Ln2Lo);
    }

    /// <summary>
    /// The series for atanh(s)/s over s², shared by Log and Log1p.
    ///
    /// <para>The two callers reduce to different intervals, so each names how far to go: Log
    /// halves its argument until |s| &lt;= 0.1716 and thirteen terms suffice, while Log1p cannot
    /// halve — it must not form 1 + x at all — and reaches |s| &lt;= 1/3, where thirteen terms are
    /// 63 ulp out and twenty are 2.</para>
    /// </summary>
    private static double AtanhSeries(double s2, int highestOddPower)
    {
        double sum = 0;
        for (int i = highestOddPower; i >= 1; i -= 2)
        {
            sum = (sum * s2) + (1.0 / i);
        }
        return sum;
    }

    /// <summary>
    /// The largest k for which 10^k and 10^-k are both exactly doubles. Past 10²² a power of ten
    /// is no longer representable, so beyond here "exact" has nothing to mean.
    /// </summary>
    private const double ExactPowerOfTen = 22;

    /// <summary>
    /// <c>log10(x)</c>.
    ///
    /// <para>A power of ten is the argument someone passes to Log10, and Log(x)/ln10 gets it
    /// wrong: it returned 2.9999999999999996 for 1000. There is no exponent to separate here the
    /// way Log2 separates a power of two — a double is binary — so the whole answer is checked
    /// instead: if raising ten back to it returns the argument unchanged, it was exact.</para>
    /// </summary>
    public static double Log10(double x)
    {
        double r = Log(x) / 2.302585092994046;
        double whole = r >= 0
            ? System.Math.Floor(r + 0.5)
            : System.Math.Ceiling(r - 0.5);
        if (System.Math.Abs(whole) <= ExactPowerOfTen)
        {
            // A NEGATIVE power has to be built from the positive one and inverted.
            // Pow(10, -2) squares 1/10, and a tenth is not exact in binary, so the
            // square misses 0.01; 1 / Pow(10, 2) is one rounding of an exact 100.
            double p = whole >= 0
                ? RepeatedSquaring(10, (long)whole)
                : 1 / RepeatedSquaring(10, (long)-whole);
            if (p == x) return whole;
        }
        return r;
    }

    private static double SinCore(double r)
    {
        double z = r * r;
        return r + (r * z * Horner(SinCoeff, z));
    }

    private static double CosCore(double r)
    {
        double z = r * r;
        return 1 + (z * Horner(CosCoeff, z));
    }

    public static double Sin(double x)
    {
        if (double.IsNaN(x) || double.IsInfinity(x)) return double.NaN;
        var (quadrant, remainder) = QuarterTurn.Of(x);
        if (quadrant == 0) return SinCore(remainder);
        if (quadrant == 1) return CosCore(remainder);
        if (quadrant == 2) return -SinCore(remainder);
        return -CosCore(remainder);
    }

    public static double Cos(double x)
    {
        if (double.IsNaN(x) || double.IsInfinity(x)) return double.NaN;
        var (quadrant, remainder) = QuarterTurn.Of(x);
        if (quadrant == 0) return CosCore(remainder);
        if (quadrant == 1) return -SinCore(remainder);
        if (quadrant == 2) return -CosCore(remainder);
        return SinCore(remainder);
    }

    /// <summary>
    /// One reduction shared by both halves, so numerator and denominator can never come from
    /// different quadrants.
    /// </summary>
    public static double Tan(double x)
    {
        if (double.IsNaN(x) || double.IsInfinity(x)) return double.NaN;
        var (quadrant, remainder) = QuarterTurn.Of(x);
        double s = SinCore(remainder);
        double c = CosCore(remainder);
        return quadrant % 2 == 0 ? s / c : -c / s;
    }

    /// <summary>Whole-number power by squaring: exact for as long as the results fit a double.</summary>
    private static double RepeatedSquaring(double baseValue, long exponent)
    {
        double result = 1;
        double b = baseValue;
        long n = exponent;
        while (n > 0)
        {
            if (n % 2 == 1) result *= b;
            b *= b;
            n /= 2;
        }
        return result;
    }

    /// <summary>The whole exponents where multiplying out costs under three ulp.</summary>
    private const double MultipliedOut = 3;

    /// <summary>Past these the answer is larger, or smaller, than every double.</summary>
    private const double PowOverflow = 750;
    private const double PowUnderflow = -760;

    /// <summary>
    /// <c>pow(x, y)</c>.
    ///
    /// <para>A square, a cube and a square root are what configs write, and they are done
    /// directly: at most five roundings, and no logarithm to pay for.</para>
    ///
    /// <para>Everything else is <c>exp(y · log x)</c> with the logarithm and the product carried
    /// in two doubles. In one, Exp turns the ABSOLUTE error of its argument into a RELATIVE error
    /// of its answer, so the drift grew with |y · log x| — 457 ulp at 400 — and squaring
    /// repeatedly was no way out, because each squaring doubles the error it is handed. Carried
    /// wide, the answer is the true one rounded once, and so a whole answer comes out whole.</para>
    /// </summary>
    public static double Pow(double x, double y)
    {
        if (double.IsNaN(y)) return double.NaN;
        if (y == 0) return 1;
        if (double.IsNaN(x)) return double.NaN;
        bool wholeExponent = y == System.Math.Truncate(y) && !double.IsInfinity(y);
        if (wholeExponent && System.Math.Abs(y) <= MultipliedOut)
        {
            return RepeatedSquaring(y < 0 ? 1 / x : x, (long)System.Math.Abs(y));
        }
        // A negative base with a fractional exponent has no real answer, and saying
        // so is better than returning whatever the general route would produce.
        if (x < 0 && !wholeExponent) return double.NaN;
        if (x == 0) return y > 0 ? 0 : double.PositiveInfinity;
        if (y == 0.5) return System.Math.Sqrt(x);
        if (y == -0.5) return 1 / System.Math.Sqrt(x);
        double a = System.Math.Abs(x);
        double sign = x < 0 && y % 2 != 0 ? -1 : 1;
        if (a == 1) return sign;
        // One double is enough to see that there is nothing to compute, and it is what
        // answers for an infinite x or y.
        double size = y * Log(a);
        if (size > PowOverflow) return sign * double.PositiveInfinity;
        if (size < PowUnderflow) return 0;
        DoubleDouble.Power e =
            DoubleDouble.Of(y).Times(DoubleDouble.Of(a).Ln(DoubleDouble.LnBrisk)).Exp();
        return sign * e.M.ToDouble(e.K);
    }

    // ── The second wave: inverses and hyperbolics ────────────────────────────
    //
    // Same rule as everything above: + - * /, Math.Sqrt, and the functions this
    // class already built. Nothing here calls a transcendental of the host.

    /// <summary>Half-angle for the arctangent: atan(t) = 2·atan(h(t)). Built from sqrt alone.</summary>
    private static double AtanHalf(double t) => t / (1 + System.Math.Sqrt(1 + (t * t)));

    /// <summary><c>atan</c> on [0, 1], halved once so the series runs on |t| &lt;= 0.4143.</summary>
    private static double AtanCore(double t)
    {
        double h = AtanHalf(t);
        return 2 * (h * Horner(AtanCoeff, h * h));
    }

    /// <summary><c>atan(x)</c> — the arctangent, in radians, over the whole real line.</summary>
    public static double Atan(double x)
    {
        if (double.IsNaN(x)) return double.NaN;
        if (double.IsPositiveInfinity(x)) return PiOver2;
        if (double.IsNegativeInfinity(x)) return -PiOver2;
        double sign = x < 0 ? -1 : 1;
        double a = System.Math.Abs(x);
        double r = a > 1 ? PiOver2 - AtanCore(1 / a) : AtanCore(a);
        return sign * r;
    }

    /// <summary>
    /// <c>atan2(y, x)</c> — the angle of the point (x, y), in radians, over (−π, π].
    ///
    /// <para>The quadrant cannot be recovered from <c>y/x</c> alone: the ratio is the same in
    /// opposite quadrants, which is the whole reason this exists separately from Atan.</para>
    /// </summary>
    public static double Atan2(double y, double x)
    {
        if (double.IsNaN(y) || double.IsNaN(x)) return double.NaN;
        if (double.IsInfinity(y) && double.IsInfinity(x))
        {
            double magnitude = x > 0 ? PiOver4 : ThreePiOver4;
            return y > 0 ? magnitude : -magnitude;
        }
        if (double.IsInfinity(y)) return y > 0 ? PiOver2 : -PiOver2;
        if (double.IsInfinity(x))
        {
            if (x > 0) return 0;
            return y < 0 ? -Pi : Pi;
        }
        if (x == 0 && y == 0) return 0;
        if (x == 0) return y > 0 ? PiOver2 : -PiOver2;
        if (y == 0) return x > 0 ? 0 : Pi;
        double r = Atan(y / x);
        if (x > 0) return r;
        return y > 0 ? r + Pi : r - Pi;
    }

    /// <summary><c>asin</c> on [0, 0.5], where 1 − a² keeps every bit it started with.</summary>
    private static double AsinSmall(double a) => Atan(a / System.Math.Sqrt(1 - (a * a)));

    /// <summary>
    /// <c>asin(x)</c> — the arcsine, in radians, over [−1, 1].
    ///
    /// <para>Past a half the direct route would compute 1 − a² with a and 1 nearly equal, and
    /// lose most of its digits before sqrt ever saw them. The half-angle identity moves the
    /// subtraction to 1 − a, which is exact in that range.</para>
    /// </summary>
    public static double Asin(double x)
    {
        if (double.IsNaN(x)) return double.NaN;
        double sign = x < 0 ? -1 : 1;
        double a = System.Math.Abs(x);
        if (a > 1) return double.NaN;
        if (a == 1) return sign * PiOver2;
        if (a <= 0.5) return sign * AsinSmall(a);
        return sign * (PiOver2 - (2 * AsinSmall(System.Math.Sqrt((1 - a) / 2))));
    }

    /// <summary>
    /// <c>acos(x)</c> — the arccosine, in radians, over [−1, 1].
    ///
    /// <para>Not π/2 − asin(x) everywhere: near x = 1 the answer approaches zero, and that
    /// subtraction would compute it as the difference of two numbers that are nearly π/2,
    /// throwing away every digit that matters.</para>
    /// </summary>
    public static double Acos(double x)
    {
        if (double.IsNaN(x)) return double.NaN;
        if (x > 1 || x < -1) return double.NaN;
        if (x == 1) return 0;
        if (x == -1) return Pi;
        if (x >= 0.5) return 2 * AsinSmall(System.Math.Sqrt((1 - x) / 2));
        if (x <= -0.5) return Pi - (2 * AsinSmall(System.Math.Sqrt((1 + x) / 2)));
        return PiOver2 - (AsinSmall(System.Math.Abs(x)) * (x < 0 ? -1 : 1));
    }

    /// <summary>e^a / 2 for an a whose exponential overflows; a/2 is exact.</summary>
    private static double HalfExpLarge(double a)
    {
        double half = Exp(a / 2);
        return half / 2 * half;
    }

    /// <summary><c>sinh(x)</c> — below a half the exponential route would cancel the answer away.</summary>
    public static double Sinh(double x)
    {
        if (double.IsNaN(x) || double.IsInfinity(x)) return x;
        double a = System.Math.Abs(x);
        if (a < 0.5) return x * Horner(SinhCoeff, x * x);
        double sign = x < 0 ? -1 : 1;
        // Past this point e^x overflows but sinh(x) still fits, so it is built from two
        // halves. Folding the half into the exponent instead, as a - ln 2, rounded the
        // argument and cost 494 ulp.
        if (a > 709) return sign * HalfExpLarge(a);
        double t = Exp(a);
        return sign * (t - (1 / t)) / 2;
    }

    /// <summary><c>cosh(x)</c> — a sum rather than a difference, so nothing cancels.</summary>
    public static double Cosh(double x)
    {
        if (double.IsNaN(x)) return double.NaN;
        if (double.IsInfinity(x)) return double.PositiveInfinity;
        double a = System.Math.Abs(x);
        if (a < 0.5) return Horner(CoshCoeff, x * x);
        if (a > 709) return HalfExpLarge(a);
        double t = Exp(a);
        return (t + (1 / t)) / 2;
    }

    /// <summary>
    /// <c>tanh(x)</c> — past 20 the true value is within 10⁻¹⁷ of 1, closer than the next double,
    /// so the answer is 1 and computing e⁴⁰ to discover that would be waste.
    /// </summary>
    public static double Tanh(double x)
    {
        if (double.IsNaN(x)) return double.NaN;
        double sign = x < 0 ? -1 : 1;
        if (double.IsInfinity(x)) return sign;
        double a = System.Math.Abs(x);
        if (a > 20) return sign;
        if (a < 0.5)
        {
            double z = x * x;
            return x * Horner(SinhCoeff, z) / Horner(CoshCoeff, z);
        }
        double u = Exp(2 * a);
        return sign * (u - 1) / (u + 1);
    }

    /// <summary>
    /// <c>cbrt(x)</c> — the cube root, defined for negatives too.
    ///
    /// <para><c>Pow(x, 1/3)</c> is not the same function: one third is not a double, and a
    /// negative base with a fractional exponent has no real answer at all. So this is its own
    /// function, reduced by powers of eight — exact, being powers of two — and then refined by
    /// Newton's method.</para>
    /// </summary>
    public static double Cbrt(double x)
    {
        if (double.IsNaN(x) || double.IsInfinity(x) || x == 0) return x;
        double sign = x < 0 ? -1 : 1;
        double a = System.Math.Abs(x);
        long e = 0;
        while (a >= 8)
        {
            a /= 8;
            e += 1;
        }
        while (a < 1)
        {
            a *= 8;
            e -= 1;
        }
        // A straight line through the ends of [1, 8): within 11% everywhere, which
        // six Newton passes take past the last bit.
        double y = 1 + ((a - 1) / 7);
        for (int i = 0; i < 6; i += 1)
        {
            y = ((2 * y) + (a / (y * y))) / 3;
        }
        return sign * DoubleDouble.ScaleByPowerOfTwo(y, e);
    }

    // ── The third wave: the shapes that exist to avoid cancellation ──────────
    //
    // Expm1 and Log1p are not conveniences. Near zero, exp(x) − 1 and log(1 + x)
    // each throw away most of their answer to a subtraction or to a rounding
    // that happens before the function is even called — and these two are what
    // the inverse hyperbolics are built from, which is why they come first.

    /// <summary>
    /// <c>expm1(x)</c> — eˣ − 1, computed so that small x keeps its digits.
    ///
    /// <para><c>Exp(0.0000001) - 1</c> in plain arithmetic is a subtraction of two numbers that
    /// agree to seven places, and most of the answer dies in it.</para>
    /// </summary>
    public static double Expm1(double x)
    {
        if (double.IsNaN(x)) return double.NaN;
        if (System.Math.Abs(x) < 0.5) return x * Horner(Expm1Coeff, x);
        return Exp(x) - 1;
    }

    /// <summary>
    /// <c>log1p(x)</c> — log(1 + x), computed so that small x keeps its digits.
    ///
    /// <para>The loss here happens before the logarithm is reached: <c>1 + 1e-20</c> IS 1 as a
    /// double, so <c>Log(1 + x)</c> returns zero for every x under 1e-16. Reducing instead to
    /// 2·atanh(x/(2+x)) never forms 1 + x at all.</para>
    /// </summary>
    public static double Log1p(double x)
    {
        if (double.IsNaN(x) || x < -1) return double.NaN;
        if (x == -1) return double.NegativeInfinity;
        if (double.IsPositiveInfinity(x)) return double.PositiveInfinity;
        // Past a half, 1 + x has nothing left to lose and the direct route is
        // both shorter and better conditioned.
        if (System.Math.Abs(x) >= 0.5) return Log(1 + x);
        double s = x / (2 + x);
        return 2 * s * AtanhSeries(s * s, 39);
    }

    /// <summary>
    /// <c>log2(x)</c>.
    ///
    /// <para>Not <c>Log(x) / ln2</c>: that would make <c>Log2(8)</c> come out 2.9999999999999996,
    /// and a power of two is precisely the argument someone passes to Log2. The exponent is
    /// separated first.</para>
    /// </summary>
    public static double Log2(double x)
    {
        if (double.IsNaN(x) || x < 0) return double.NaN;
        if (x == 0) return double.NegativeInfinity;
        if (double.IsPositiveInfinity(x)) return double.PositiveInfinity;
        double m = x;
        double e = 0;
        while (m >= 1.4142135623730951)
        {
            m /= 2;
            e += 1;
        }
        while (m < 0.7071067811865476)
        {
            m *= 2;
            e -= 1;
        }
        if (m == 1) return e;
        return e + (Log(m) / Ln2);
    }

    /// <summary>
    /// <c>hypot(x, y)</c> — the length of the vector, without an intermediate that overflows.
    ///
    /// <para><c>Sqrt(x*x + y*y)</c> is the definition and the wrong implementation: for x = 1e200
    /// the square overflows to infinity and the answer comes back infinite, though it is perfectly
    /// representable. Factoring the larger side out first keeps every intermediate near 1.</para>
    /// </summary>
    public static double Hypot(double x, double y)
    {
        // An infinite side wins even against a NaN on the other, which is what
        // IEEE-754 recommends: the length is infinite whatever the other side is.
        if (double.IsInfinity(x) || double.IsInfinity(y)) return double.PositiveInfinity;
        if (double.IsNaN(x) || double.IsNaN(y)) return double.NaN;
        double a = System.Math.Abs(x);
        double b = System.Math.Abs(y);
        if (a < b)
        {
            (a, b) = (b, a);
        }
        if (a == 0) return 0;
        double ratio = b / a;
        return a * System.Math.Sqrt(1 + (ratio * ratio));
    }

    /// <summary><c>sign(x)</c> — −1, 0 or 1. Exact: there is nothing here to round.</summary>
    public static double Sign(double x)
    {
        if (double.IsNaN(x)) return double.NaN;
        if (x > 0) return 1;
        if (x < 0) return -1;
        return 0;
    }

    /// <summary>
    /// <c>asinh(x)</c> — the inverse hyperbolic sine, over the whole real line.
    ///
    /// <para>log(x + sqrt(x² + 1)) is the textbook form and cancels for small x. Rewriting the
    /// argument as x + x²/(1 + sqrt(1 + x²)) leaves Log1p a number near x rather than near 1.</para>
    /// </summary>
    public static double Asinh(double x)
    {
        if (double.IsNaN(x) || double.IsInfinity(x)) return x;
        double sign = x < 0 ? -1 : 1;
        double a = System.Math.Abs(x);
        // Past this, a² would overflow while asinh(a) is still a small number; up
        // there sqrt(1 + a²) is a to every bit, so the answer is log(2a).
        if (a > 1e150) return sign * (Log(a) + Ln2);
        return sign * Log1p(a + ((a * a) / (1 + System.Math.Sqrt(1 + (a * a)))));
    }

    /// <summary>
    /// <c>acosh(x)</c> — the inverse hyperbolic cosine, defined for x ≥ 1.
    ///
    /// <para>Written around t = x − 1, which is exact for the x near 1 where the answer approaches
    /// zero and the textbook form loses it.</para>
    /// </summary>
    public static double Acosh(double x)
    {
        if (double.IsNaN(x)) return double.NaN;
        if (x < 1) return double.NaN;
        if (x == 1) return 0;
        if (double.IsPositiveInfinity(x)) return double.PositiveInfinity;
        if (x > 1e150) return Log(x) + Ln2;
        double t = x - 1;
        return Log1p(t + System.Math.Sqrt((2 * t) + (t * t)));
    }

    /// <summary>
    /// <c>atanh(x)</c> — the inverse hyperbolic tangent, over (−1, 1).
    ///
    /// <para>½·log((1+x)/(1−x)) forms a ratio near 1 for small x and loses it. The same ratio
    /// written as 1 + 2x/(1−x) hands Log1p the small part directly.</para>
    /// </summary>
    public static double Atanh(double x)
    {
        if (double.IsNaN(x)) return double.NaN;
        if (x > 1 || x < -1) return double.NaN;
        if (x == 1) return double.PositiveInfinity;
        if (x == -1) return double.NegativeInfinity;
        // The identity is only well-conditioned on the positive side. Fed
        // x = -0.999999 directly it hands Log1p an argument of -0.9999995, which
        // is the very cancellation Log1p exists to avoid — and the answer came
        // back 37618 ulp wrong. Folding to |x| first keeps that argument positive.
        double sign = x < 0 ? -1 : 1;
        double a = System.Math.Abs(x);
        return sign * 0.5 * Log1p((2 * a) / (1 - a));
    }

    // ── The fourth wave: statistics ──────────────────────────────────────────
    //
    // Erf, Erfc and the bell Gauss. Gamma and what is built on it live in GammaFamily.

    private const double TwoOverSqrtPi = 1.1283791670955126;
    private static readonly DoubleDouble TwoOverSqrtPiWide =
        new(1.1283791670955126, 1.533545961316588e-17);
    private const double OneOverSqrtPi = 0.5641895835477563;

    /// <summary>2²⁷ + 1 — Dekker's splitting constant.</summary>
    private const double Split = 134217729;

    /// <summary>±n!(2n+1): erf(x)·√π/2 is x times the sum of x²ⁿ over these.</summary>
    private static readonly double[] ErfDenominator =
    {
        1.0, -3.0, 10.0, -42.0, 216.0, -1320.0, 9360.0, -75600.0, 685440.0, -6894720.0,
        76204800.0, -918086400.0, 11975040000.0, -168129561600.0, 2528170444800.0,
        -40537905408000.0, 690452066304000.0, -12449059983360000.0,
    };

    /// <summary>The first six coefficients are carried to thirty-two digits, for 1 − erf.</summary>
    private const int ErfWide = 6;

    private static readonly double[] ErfCoeff =
        System.Array.ConvertAll(ErfDenominator, d => 1 / d);

    private static readonly DoubleDouble[] ErfCoeffWide = WideErfCoefficients();

    private static DoubleDouble[] WideErfCoefficients()
    {
        var wide = new DoubleDouble[ErfDenominator.Length];
        for (int n = 0; n < wide.Length; n += 1)
        {
            wide[n] = n < ErfWide
                ? DoubleDouble.One.Over(DoubleDouble.Of(ErfDenominator[n]))
                : DoubleDouble.Of(ErfCoeff[n]);
        }
        return wide;
    }

    /// <summary>How deep the continued fraction for Erfc runs.</summary>
    private const int ErfcDepth = 160;

    /// <summary>
    /// <c>e^(−(x + dx)²)</c>, computed so the rounding of the square never reaches the exponent.
    /// <paramref name="dx"/> is what x lost when it was rounded, or zero.
    ///
    /// <para>This is the whole accuracy story for Erfc and Gauss. Squaring x rounds by about
    /// x²·2⁻⁵³; Exp then turns that ABSOLUTE error in its argument into a RELATIVE error in its
    /// answer, so at x = 23 the result drifts by about 6e-14 — four hundred ulp. The high part
    /// keeps 26 significant bits, so its square needs 52 and is exact.</para>
    /// </summary>
    private static double ExpNegSquare(double x, double dx)
    {
        // A number near the end of the range cannot be split: the product overflows. Its square is
        // past everything Exp can answer, so it needs no splitting either.
        if (!(System.Math.Abs(x) < BellEnds))
        {
            return Exp(-(x * x));
        }

        double s = Split * x;
        double hi = s - (s - x);
        double lo = x - hi;
        return Exp(-hi * hi) * (1 + Expm1(-((2 * hi * lo) + (lo * lo) + (2 * x * dx))));
    }

    /// <summary>Past this <c>e^(−t²)</c> is below the smallest double.</summary>
    private const double BellEnds = 28;

    /// <summary>
    /// <c>gauss(x, c, w)</c> = e^(−((x − c)/w)²) — the bell centred on c.
    ///
    /// <para>The exponential multiplies the relative error of (x − c)/w by twice its square, so
    /// what the subtraction and the division rounded away is carried along rather than dropped:
    /// seven widths out it would cost a hundred ulp.</para>
    /// </summary>
    public static double Gauss(double x, double c, double w)
    {
        DoubleDouble d = DoubleDouble.TwoSum(x, -c);
        double t = d.Hi / w;
        if (!(System.Math.Abs(t) < BellEnds)) return Exp(-(t * t));
        DoubleDouble p = DoubleDouble.TwoProd(t, w);
        double dt = (d.Hi - p.Hi - p.Lo + d.Lo) / w;
        // A width too large to split has a quotient too small to matter.
        return ExpNegSquare(t, System.Math.Abs(dt) < 1 ? dt : 0);
    }

    /// <summary>Erf on [0, 1] — no exponential involved, so nothing amplifies.</summary>
    private static double ErfSmall(double x) => TwoOverSqrtPi * x * Horner(ErfCoeff, x * x);

    /// <summary>
    /// 1 − erf(x) on [0, 1]. At x = 1 erf is 0.84 and what is left is 0.16, so the subtraction
    /// multiplies the error of erf by ten. Carried in two doubles it has none to multiply.
    /// </summary>
    private static double ErfcSmall(double x)
    {
        DoubleDouble series =
            DoubleDouble.Horner(ErfCoeffWide, DoubleDouble.TwoProd(x, x), ErfWide);
        DoubleDouble erf = TwoOverSqrtPiWide.Times(DoubleDouble.Of(x)).Times(series);
        return DoubleDouble.One.Plus(erf.Negated()).Hi;
    }

    /// <summary>
    /// Erfc for x &gt; 1, by continued fraction. A FIXED number of levels rather than a
    /// convergence test is one less thing for five implementations to agree about. It starts from
    /// the value the fraction settles towards, f = k/2 / (x + f) solved for f, instead of from
    /// zero: at the slowest point, just above x = 1, two hundred levels from zero still left five
    /// ulp.
    /// </summary>
    private static double ErfcLarge(double x)
    {
        double f = (System.Math.Sqrt((x * x) + (2 * ErfcDepth)) - x) / 2;
        for (int k = ErfcDepth; k >= 1; k -= 1)
        {
            f = k / 2.0 / (x + f);
        }
        return OneOverSqrtPi * ExpNegSquare(x, 0) / (x + f);
    }

    /// <summary>
    /// <c>erf(x)</c> — the error function. Below 1 the series is used directly; above it,
    /// <c>1 − erfc(x)</c>, because there erfc is the small quantity.
    /// </summary>
    public static double Erf(double x)
    {
        if (double.IsNaN(x)) return double.NaN;
        double sign = x < 0 ? -1 : 1;
        double a = System.Math.Abs(x);
        if (double.IsInfinity(a)) return sign;
        if (a <= 1) return sign * ErfSmall(a);
        return sign * (1 - ErfcLarge(a));
    }

    /// <summary>
    /// <c>erfc(x)</c> — the complement, and not computed as 1 − erf past 1. At x = 5 the true
    /// value is 1.5e-12 and the subtraction keeps only six of its twelve digits; by x = 6 erf has
    /// rounded to 1 and the answer is gone entirely.
    /// </summary>
    public static double Erfc(double x)
    {
        if (double.IsNaN(x)) return double.NaN;
        if (double.IsPositiveInfinity(x)) return 0;
        if (double.IsNegativeInfinity(x)) return 2;
        if (x < 0) return 2 - Erfc(-x);
        if (x <= 1) return ErfcSmall(x);
        return ErfcLarge(x);
    }

    /// <summary>
    /// <c>lgamma(x)</c> — the natural logarithm of |Γ(x)|. Both of its positive zeros come out
    /// exactly zero, and what is next to them keeps its digits.
    /// </summary>
    public static double Lgamma(double x) => GammaFamily.Lgamma(x);

    /// <summary><c>gamma(x)</c> — the factorial extended to the reals.</summary>
    public static double Gamma(double x) => GammaFamily.Gamma(x);

    /// <summary><c>beta(a, b)</c> — the Euler beta function, Γ(a)Γ(b)/Γ(a+b).</summary>
    public static double Beta(double a, double b) => GammaFamily.Beta(a, b);

    /// <summary><c>digamma(x)</c> — ψ(x), the derivative of log Γ(x).</summary>
    public static double Digamma(double x) => GammaFamily.Digamma(x);

    /// <summary><c>zeta(s)</c> — the Riemann zeta function, for real s.</summary>
    public static double Zeta(double s) => GammaFamily.Zeta(s);

    // ── The fifth wave: two conversions ──────────────────────────────────────

    private const double DegreesPerRadian = 57.29577951308232;
    private const double RadiansPerDegree = 0.017453292519943295;

    /// <summary>
    /// <c>degrees(x)</c> — one multiplication, so all five agree trivially. It exists because
    /// every circular function here takes radians and says so.
    /// </summary>
    public static double Degrees(double x) => x * DegreesPerRadian;

    /// <summary><c>radians(x)</c> — the other direction, same single rounding.</summary>
    public static double Radians(double x) => x * RadiansPerDegree;
}
