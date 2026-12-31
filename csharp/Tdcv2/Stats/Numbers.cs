using System.Globalization;
using System.Numerics;
using System.Text;
using Tdcv2.Format;

namespace Tdcv2.Stats;

/// <summary>
/// How a number becomes text when nothing asked for a particular shape, and how a text is read as
/// a number.
/// </summary>
/// <remarks>
/// One rule in all five, and it is ECMAScript's <c>Number.prototype.toString</c>, because the
/// reference writes <c>String(x)</c>: the shortest digits that read back as the same double, no
/// point on a whole number, and an exponent only from 1e21 up and below 1e-6. Every place that
/// prints a double comes here. <c>fixtures/cross-language/number-vectors.json</c> pins it.
/// </remarks>
public static class Numbers
{
    /// <summary>A double as JavaScript prints it.</summary>
    public static string ToText(double value)
    {
        if (double.IsNaN(value))
        {
            return "NaN";
        }

        if (double.IsInfinity(value))
        {
            return value > 0 ? "Infinity" : "-Infinity";
        }

        // The ordinary cell, and exact: below 2^53 every whole double is the integer it prints.
        // A negative zero lands here too and prints as 0, as it does in JavaScript.
        if (Math.Abs(value) < 9007199254740992 && value == Math.Floor(value))
        {
            return ((long)value).ToString(CultureInfo.InvariantCulture);
        }

        (bool negative, string digits, int point) = Shortest(value);
        var text = new StringBuilder(digits.Length + 8);
        if (negative)
        {
            text.Append('-');
        }

        if (point > 21 || point <= -6)
        {
            text.Append(digits[0]);
            if (digits.Length > 1)
            {
                text.Append('.').Append(digits, 1, digits.Length - 1);
            }

            int exponent = point - 1;
            return text.Append('e').Append(exponent < 0 ? '-' : '+')
                .Append(Math.Abs(exponent).ToString(CultureInfo.InvariantCulture)).ToString();
        }

        if (point <= 0)
        {
            return text.Append("0.").Append('0', -point).Append(digits).ToString();
        }

        return point >= digits.Length
            ? text.Append(digits).Append('0', point - digits.Length).ToString()
            : text.Append(digits, 0, point).Append('.')
                .Append(digits, point, digits.Length - point).ToString();
    }

    /// <summary>
    /// The shortest round-tripping digits, and where the decimal point stands in them: the value
    /// is <c>0.digits × 10^point</c>. .NET finds the same digits as JavaScript and only lays them
    /// out differently, so they are taken from its text.
    /// </summary>
    private static (bool Negative, string Digits, int Point) Shortest(double value)
    {
        string raw = value.ToString("R", CultureInfo.InvariantCulture);
        bool negative = raw[0] == '-';
        int e = raw.IndexOf('E');
        string mantissa = raw[(negative ? 1 : 0)..(e < 0 ? raw.Length : e)];
        int exponent = e < 0 ? 0 : int.Parse(raw[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        int dot = mantissa.IndexOf('.');
        int point = exponent + (dot < 0 ? mantissa.Length : dot);
        string digits = mantissa.Replace(".", "");
        string bare = digits.TrimStart('0');
        return (negative, bare.TrimEnd('0'), point - (digits.Length - bare.Length));
    }

    /// <summary>
    /// The number a text counts as, by ECMAScript's <c>Number(text)</c>: blank is zero, and what
    /// it cannot read is NaN.
    /// </summary>
    public static double Parse(string raw)
    {
        string s = Whitespace.Trim(raw);
        if (s.Length == 0)
        {
            return 0;
        }

        if (s.Length > 2 && s[0] == '0' && Radix(s[1]) is int radix and > 0)
        {
            return InRadix(s.AsSpan(2), radix);
        }

        switch (s)
        {
            case "Infinity" or "+Infinity":
                return double.PositiveInfinity;
            case "-Infinity":
                return double.NegativeInfinity;
        }

        return Plain(s);
    }

    /// <summary>
    /// A number as a data file writes it: digits, one point, an exponent, spaces around it aside.
    /// NaN for anything else.
    /// </summary>
    public static double Plain(string raw)
    {
        string s = Whitespace.Trim(raw);

        // .NET also reads "infinity", "nan" and the sign for infinity, which JavaScript does not:
        // only the characters of a decimal are let through, and what they spell is left to it.
        foreach (char c in s)
        {
            if (!"0123456789.+-eE".Contains(c))
            {
                return double.NaN;
            }
        }

        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double n)
            ? n
            : double.NaN;
    }

    private static int Radix(char letter) => letter switch
    {
        'x' or 'X' => 16,
        'o' or 'O' => 8,
        'b' or 'B' => 2,
        _ => 0,
    };

    private static double InRadix(ReadOnlySpan<char> digits, int radix)
    {
        BigInteger value = BigInteger.Zero;
        foreach (char c in digits)
        {
            int digit = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= 'a' and <= 'f' => c - 'a' + 10,
                >= 'A' and <= 'F' => c - 'A' + 10,
                _ => radix,
            };
            if (digit >= radix)
            {
                return double.NaN;
            }

            value = (value * radix) + digit;
        }

        // Through the decimal text: the cast from BigInteger cuts the low bits off, not rounds.
        return double.Parse(value.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// A whole number of units of the last decimal place, with the point put back: <c>149</c> at
    /// two decimals is <c>1.49</c>. Exact, where <c>149 / 100</c> printed is only as good as the
    /// division.
    /// </summary>
    public static string WithPoint(string units, int decimals)
    {
        if (decimals == 0)
        {
            return units;
        }

        string sign = units.StartsWith('-') ? "-" : "";
        string digits = units[sign.Length..].PadLeft(decimals + 1, '0');
        int point = digits.Length - decimals;
        return $"{sign}{digits[..point]}.{digits[point..]}";
    }
}
