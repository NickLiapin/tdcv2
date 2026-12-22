namespace Tdcv2.Maths;

/// <summary>
/// Range reduction for the circular functions: how many quarter turns an angle holds, and what is
/// left over.
/// </summary>
/// <remarks>
/// <para>
/// <c>sin(x)</c> for a large x is decided entirely by the remainder of x / (pi/2), and the
/// remainder is only as good as the pi it was taken with. Three pieces of pi/2 subtracted in plain
/// doubles were enough up to a few thousand: <c>sin(1e9)</c> came back right to seven digits,
/// <c>sin(1e15)</c> to one, and past 1e30 the answer was not between -1 and 1 at all.
/// </para>
/// <para>
/// So the argument decides how much of pi is needed: up to about 1.6 million, three 33-bit pieces
/// of pi/2 and a tail, each piece times the quadrant count being exact; above that the argument, a
/// whole number times a power of two, is multiplied by 2/pi itself, written out to 1,248 bits in
/// 24-bit digits, whose products and sums fit a double exactly.
/// </para>
/// <para>
/// Every line mirrors <c>typescript/src/math/quarter-turn.ts</c> in the same order.
/// </para>
/// </remarks>
/// <param name="Quadrant">Whole quarter turns, modulo four.</param>
/// <param name="Remainder">What is left, in [-pi/4, pi/4].</param>
internal readonly record struct QuarterTurn(int Quadrant, double Remainder)
{
    private const double PiOver2 = 1.5707963267948966;
    private const double PiOver4 = 0.7853981633974483;

    /// <summary>pi/2 = P1 + P2 + P3 + TAIL; the first three carry 33 bits each.</summary>
    private const double PiOver2A = 1.5707963267341256;

    private const double PiOver2B = 6.077100506303966e-11;
    private const double PiOver2C = 2.0222662487111665e-21;
    private const double PiOver2Tail = 8.4784276603689e-32;

    /// <summary>Up to 2^20 quarter turns, a 33-bit piece times the count is exact.</summary>
    private const double ExactPiecesBelow = 1647099;

    /// <summary>2/pi in base 2^24, the first digit being the one right after the point.</summary>
    private static readonly double[] TwoOverPi =
    {
        10680707, 7228996, 1387004, 2578385, 16069853, 12639074, 9804092, 4427841, 16666979, 11263675,
        12935607, 2387514, 4345298, 14681673, 3074569, 13734428, 16653803, 1880361, 10960616, 8533493,
        3062596, 8710556, 7349940, 6258241, 3772886, 3769171, 3798172, 8675211, 12450088, 3874808,
        9961438, 366607, 15675153, 9132554, 7151469, 3571407, 2607881, 12013382, 4155038, 6285869,
        7677882, 13102053, 15825725, 473591, 9065106, 15363067, 6271263, 9264392, 5636912, 4652155,
        7056368, 13614112,
    };

    private const double Digit = 16777216; // 2^24
    private const double HalfDigit = 8388608;

    /// <summary>Digits kept after the point: 168 bits, of which a double can cancel 62.</summary>
    private const int FractionDigits = 7;

    /// <summary>Split a finite angle into quarter turns and a remainder.</summary>
    public static QuarterTurn Of(double x)
    {
        double a = System.Math.Abs(x);
        if (a <= PiOver4)
        {
            return new QuarterTurn(0, x);
        }
        QuarterTurn turned = a < ExactPiecesBelow ? ByPieces(a) : ByDigits(a);
        if (x > 0)
        {
            return turned;
        }
        return new QuarterTurn((4 - turned.Quadrant) % 4, -turned.Remainder);
    }

    private static QuarterTurn ByPieces(double a)
    {
        double k = System.Math.Floor(a / PiOver2 + 0.5);
        DoubleDouble r1 = DoubleDouble.TwoSum(a - k * PiOver2A, -(k * PiOver2B));
        DoubleDouble r2 = DoubleDouble.TwoSum(r1.Hi, -(k * PiOver2C));
        return new QuarterTurn(
                (int)(k % 4), r2.Hi + (r2.Lo + (r1.Lo - k * PiOver2Tail)));
    }

    private static QuarterTurn ByDigits(double a)
    {
        // a = whole * 2^exponent, with 53 bits in `whole`.
        double whole = a;
        int exponent = 0;
        while (whole >= 9007199254740992.0)
        {
            whole /= 2;
            exponent += 1;
        }
        while (whole < 4503599627370496.0)
        {
            whole *= 2;
            exponent -= 1;
        }
        // Line the point up with a digit boundary: 2^exponent = 2^shift * 2^(24*places).
        int places = (int)System.Math.Floor(exponent / 24.0);
        int shift = exponent - 24 * places;
        double[] digits = new double[4];
        double rest = whole;
        double carry = 0;
        double scale = 1;
        for (int i = 0; i < shift; i += 1)
        {
            scale *= 2;
        }
        for (int l = 0; l < 4; l += 1)
        {
            double high = System.Math.Floor(rest / Digit);
            double product = (rest - high * Digit) * scale + carry;
            carry = System.Math.Floor(product / Digit);
            digits[l] = product - carry * Digit;
            rest = high;
        }

        // Column p holds the digits worth 2^(-24p). Column 0 is the whole turns, and everything above
        // it is a multiple of 2^24 quarter turns — of no interest.
        double[] columns = new double[FractionDigits + 1];
        for (int p = 0; p <= FractionDigits; p += 1)
        {
            double sum = 0;
            for (int l = 0; l < 4; l += 1)
            {
                int at = p + places + l - 1;
                if (at >= 0)
                {
                    sum += digits[l] * TwoOverPi[at];
                }
            }
            columns[p] = sum;
        }
        for (int p = FractionDigits; p >= 1; p -= 1)
        {
            double over = System.Math.Floor(columns[p] / Digit);
            columns[p] -= over * Digit;
            columns[p - 1] += over;
        }

        int quadrant = (int)(columns[0] % 4);
        // More than half a turn left over is less than half a turn short of the next.
        bool isShort = columns[1] >= HalfDigit;
        if (isShort)
        {
            quadrant = (quadrant + 1) % 4;
            for (int p = 1; p <= FractionDigits; p += 1)
            {
                columns[p] = Digit - 1 - columns[p];
            }
        }
        DoubleDouble top =
                DoubleDouble.TwoSum(Pair(columns, 1) / Digit, Pair(columns, 3) / Digit / Digit / Digit);
        double low = Pair(columns, 5) / Digit / Digit / Digit / Digit / Digit;
        double remainder =
                DoubleDouble.TwoSum(top.Hi, top.Lo + low).Times(DoubleDouble.PiOver2).Hi;
        return new QuarterTurn(quadrant, isShort ? -remainder : remainder);
    }

    private static double Pair(double[] columns, int p)
    {
        return columns[p] + columns[p + 1] / Digit;
    }
}
