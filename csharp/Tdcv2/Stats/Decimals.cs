using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;

namespace Tdcv2.Stats;

/// <summary>Arithmetic on the numbers as they are written: 0.1 + 0.2 is 0.3.</summary>
/// <remarks>
/// <para>A double holds 0.1 as the nearest sum of powers of two, and an operation on two such
/// stand-ins answers about them: 0.1 + 0.2 came out 0.30000000000000004, 747 * 0.075 rounded to
/// cents came out a cent short, and 100 * 1.1 was greater than 110. Every number in a config and in
/// a column is written in tens, though, and a double still knows which one it stands for while that
/// has no more than fifteen digits. So each operator works on the written numbers, as whole numbers
/// of some 1/10ⁿ, and answers with the double nearest to the exact result.</para>
///
/// <para>A number with more digits than that (1/3, sqrt(2)) stands for itself, and the operation on
/// it is the double's own.</para>
/// </remarks>
internal static class Decimals
{
    /// <summary>The widest run of digits a double always gives back, as the first number past it.</summary>
    private const double PastFifteenDigits = 1e15;

    /// <summary>The last whole number before doubles start skipping.</summary>
    private const double MostExact = 9007199254740991;

    /// <summary>The powers of ten a double holds exactly: a whole number over one is rounded once.</summary>
    private static readonly double[] Tens =
    {
        1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11, 1e12, 1e13, 1e14, 1e15, 1e16,
        1e17, 1e18, 1e19, 1e20, 1e21, 1e22,
    };

    private static int WidestScale => Tens.Length - 1;

    /// <summary>The units of <paramref name="size"/> at a scale, or -1 when it takes more places.</summary>
    private static double UnitsAt(double size, int scale)
    {
        double units = Math.Floor(size * Tens[scale] + 0.5);
        return units / Tens[scale] == size ? units : -1;
    }

    /// <summary>
    /// The written number <paramref name="x"/> stands for, as <c>Units / 10^Scale</c>, or null when
    /// it takes more than fifteen digits.
    /// </summary>
    internal static (long Units, int Scale)? Written(double x)
    {
        double size = Math.Abs(x);
        // Written this way round, NaN leaves here too.
        if (!(size < PastFifteenDigits))
        {
            return null;
        }

        // At the widest scale that fifteen digits reach, every number of no more digits shows
        // itself: most of those that are drawn or computed have more, and are told by this one look.
        int widest = size < 1 ? WidestScale : 14;
        while (size * Tens[widest] >= PastFifteenDigits)
        {
            widest--;
        }

        if (UnitsAt(size, widest) < 0)
        {
            return null;
        }

        for (int scale = 0; scale <= widest; scale++)
        {
            double units = UnitsAt(size, scale);
            if (units >= 0)
            {
                return ((long)(x < 0 ? -units : units), scale);
            }
        }

        return null;
    }

    /// <summary>A written number rounded to so many places, a half away from zero.</summary>
    internal static string Rounded(long units, int scale, int places)
    {
        BigInteger kept;
        if (scale <= places)
        {
            kept = At(units, scale, places);
        }
        else
        {
            BigInteger unit = BigInteger.Pow(10, scale - places);
            kept = (BigInteger.Abs(units) + (unit / 2)) / unit * Math.Sign(units);
        }

        return Numbers.WithPoint(kept.ToString(CultureInfo.InvariantCulture), places);
    }

    private static BigInteger At(long units, int scale, int wanted) =>
        units * BigInteger.Pow(10, wanted - scale);

    /// <summary>The double nearest to <c>units / 10^scale</c>.</summary>
    private static double Over(BigInteger units, int scale)
    {
        // Zero leaves here as well, and never as the zero with a minus.
        if (BigInteger.Abs(units) <= (long)MostExact && scale <= WidestScale)
        {
            return (double)(long)units / Tens[scale];
        }

        return Parsed(units, -scale);
    }

    private static double Parsed(BigInteger digits, int power) =>
        double.Parse(
            digits.ToString(CultureInfo.InvariantCulture) + "e" + power.ToString(CultureInfo.InvariantCulture),
            NumberStyles.Float,
            CultureInfo.InvariantCulture);

    private static bool Exact(double n) => Math.Abs(n) <= MostExact;

    internal static double Plus(double a, double b)
    {
        if (Written(a) is not (long m, int p) || Written(b) is not (long n, int q))
        {
            return a + b;
        }

        int scale = Math.Max(p, q);
        double left = m * Tens[scale - p];
        double right = n * Tens[scale - q];
        return Exact(left) && Exact(right) && Exact(left + right)
            ? (left + right == 0 ? 0 : (left + right) / Tens[scale])
            : Over(At(m, p, scale) + At(n, q, scale), scale);
    }

    internal static double Minus(double a, double b) => Plus(a, -b);

    internal static double Times(double a, double b)
    {
        if (Written(a) is not (long m, int p) || Written(b) is not (long n, int q))
        {
            return a * b;
        }

        return Over((BigInteger)m * n, p + q);
    }

    /// <summary>Digits enough for the quotient of two fifteen-digit numbers to fall on its side of any half.</summary>
    private const int QuotientDigits = 72;

    internal static double DividedBy(double a, double b)
    {
        if (Written(a) is not (long m, int p) || Written(b) is not (long n, int q) || n == 0)
        {
            return a / b;
        }

        double top = m * Tens[Math.Max(0, q - p)];
        double bottom = n * Tens[Math.Max(0, p - q)];
        if (Exact(top) && Exact(bottom))
        {
            return top == 0 ? 0 : top / bottom;
        }

        BigInteger digits = BigInteger.DivRem(
            BigInteger.Abs(m) * BigInteger.Pow(10, QuotientDigits), BigInteger.Abs(n), out BigInteger rest);
        // What is left over is told by one digit more: it only has to be there.
        digits = (digits * 10) + (rest.IsZero ? 0 : 1);
        double size = Parsed(digits, q - p - QuotientDigits - 1);
        return m < 0 == n < 0 ? size : -size;
    }

    /// <summary>The Euclidean remainder, in <c>[0, |b|)</c>. <paramref name="b"/> is not zero.</summary>
    internal static double Remainder(double a, double b)
    {
        if (Written(a) is not (long m, int p) || Written(b) is not (long n, int q))
        {
            double size = Math.Abs(b);
            double r = a % size;
            return r < 0 ? r + size : r;
        }

        int scale = Math.Max(p, q);
        BigInteger by = BigInteger.Abs(At(n, q, scale));
        BigInteger left = BigInteger.Remainder(At(m, p, scale), by);
        return Over(left.Sign < 0 ? left + by : left, scale);
    }

    /// <summary>A base multiplied out, or null once that takes more digits than a double gives back.</summary>
    private static double? MultipliedOut(double number, double factors)
    {
        if (Written(number) is not (long m, int p) || m == 0 || p * factors > WidestScale)
        {
            return null;
        }

        // One and minus one never grow, and only their sign is a question.
        double count = Math.Abs(m) == 1 ? 2 - (factors % 2) : factors;
        double units = 1;
        for (int i = 0; i < count; i++)
        {
            units *= m;
            if (Math.Abs(units) >= PastFifteenDigits)
            {
                return null;
            }
        }

        return Over((long)units, (int)(p * factors));
    }

    /// <summary>A power with a whole exponent is a product, and as exact as one: 1.05² is 1.1025.</summary>
    internal static double Power(double number, double exponent)
    {
        bool whole = !double.IsInfinity(exponent) && exponent == Math.Floor(exponent) && exponent != 0;
        if (!whole || MultipliedOut(number, Math.Abs(exponent)) is not double product)
        {
            return Maths.TdcMath.Pow(number, exponent);
        }

        return exponent < 0 ? DividedBy(1, product) : product;
    }

    internal static double Total(IEnumerable<double> values) => values.Aggregate(0.0, Plus);

    internal static double Average(params double[] values) => DividedBy(Total(values), values.Length);

    /// <summary>The POPULATION standard deviation: divided by n.</summary>
    internal static double StandardDeviation(double[] values)
    {
        double middle = Average(values);
        double[] squares = values
            .Select(v => Minus(v, middle))
            .Select(off => Times(off, off))
            .ToArray();
        return Maths.TdcMath.Sqrt(Average(squares));
    }
}
