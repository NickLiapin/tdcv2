using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using Tdcv2.Stats;

namespace Tdcv2.Generators;

/// <summary>
/// <c>&lt;gen type="increment"/&gt;</c> and <c>&lt;gen type="decrement"/&gt;</c>.
/// </summary>
/// <remarks>
/// <para>Position, not chance: row <c>i</c> holds <c>value ± i * step</c> whatever the seed is, and
/// no draw is taken. That is what makes a counter safe to add to an existing config — every column
/// declared after it keeps the values it had. Every engine and the inline form read a counter
/// through here.</para>
/// <para>A counter counts in WHOLE steps of its last decimal place. <c>value="9.99" step="0.50"</c>
/// is 999 and 50, row 17 is 999 − 17 × 50 = 149, and the point goes back in when it is printed.
/// Adding doubles gave <c>1.4900000000000002</c> there, and dropped the zeros of
/// <c>1.50 2.00 2.50</c>. The count of decimals is the one the config was written with, the longer
/// of the two attributes, so a price column stays a price column.</para>
/// </remarks>
public sealed class Counter
{
    /// <summary>What is wrong with one of a counter's attributes.</summary>
    /// <param name="TooLong">The text is a number, only one with more digits than a counter holds.</param>
    public sealed record Fault(string Attribute, string Message, bool TooLong);

    /// <summary>Digits with an optional point and exponent — a number as a config writes one.</summary>
    private static readonly Regex Written =
        new(@"^([+-]?)([0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE]([+-]?[0-9]+))?\z", RegexOptions.Compiled);

    /// <summary>The widest a signed 64-bit integer gets, and so the most decimals a counter can carry.</summary>
    private const int MostDigits = 19;

    // The streaming engine asks for one row at a time, and the attributes are the same on each.
    private static readonly TextMemo<Counter> Counters = new(key =>
    {
        string[] parts = key.Split('\0');
        return Build(parts[0] == "+", parts[1], parts[2]);
    });

    private readonly long _start;
    private readonly long _step;
    private readonly bool _ascending;

    private Counter(long start, long step, bool ascending, int decimals)
    {
        _start = start;
        _step = step;
        _ascending = ascending;
        Decimals = decimals;
    }

    /// <summary>How many digits stand after the point of every value.</summary>
    public int Decimals { get; }

    public static IReadOnlyList<string> Generate(
        IReadOnlyDictionary<string, string> attrs, int count, bool ascending)
    {
        Counter counter = Of(attrs, ascending);
        var result = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            result.Add(counter.TextAt(i));
        }

        return result;
    }

    /// <summary>One row's value, for the engines that build a counter a row at a time.</summary>
    public static string ValueAt(
        IReadOnlyDictionary<string, string> attrs, long index, bool ascending) =>
        Of(attrs, ascending).TextAt(index);

    /// <summary>The counter these attributes describe. Throws where the validator refuses.</summary>
    public static Counter Of(IReadOnlyDictionary<string, string> attrs, bool ascending) =>
        Counters.Get(string.Join(
            '\0',
            ascending ? "+" : "-",
            attrs.GetValueOrDefault("value") ?? "0",
            attrs.GetValueOrDefault("step") ?? "1"));

    /// <summary>Everything wrong with <c>value=</c> and <c>step=</c> — the validator's TDC090.</summary>
    public static IReadOnlyList<Fault> Faults(string? value, string? step) =>
        Read(value ?? "0", step ?? "1", out _, out _, out _);

    /// <summary>Row <paramref name="index"/>, counted from zero, as it is printed.</summary>
    public string TextAt(long index)
    {
        try
        {
            long travelled = checked(index * _step);
            long units = _ascending ? checked(_start + travelled) : checked(_start - travelled);
            return Numbers.WithPoint(units.ToString(CultureInfo.InvariantCulture), Decimals);
        }
        catch (OverflowException)
        {
            // The way there may leave 64 bits and the value still be inside them, so it is asked
            // again in wide arithmetic before anything is refused.
            BigInteger travelled = new BigInteger(index) * _step;
            BigInteger units = _ascending ? _start + travelled : _start - travelled;
            string text = Numbers.WithPoint(units.ToString(CultureInfo.InvariantCulture), Decimals);
            return units >= long.MinValue && units <= long.MaxValue
                ? text
                : throw new ArgumentException(
                    $"a counter cannot reach {text}: it is outside the signed 64-bit range");
        }
    }

    private static Counter Build(bool ascending, string value, string step)
    {
        IReadOnlyList<Fault> faults = Read(value, step, out long start, out long stride, out int decimals);
        if (faults.Count > 0)
        {
            throw new ArgumentException($"{(ascending ? "increment" : "decrement")}: {faults[0].Message}");
        }

        return new Counter(start, stride, ascending, decimals);
    }

    private static IReadOnlyList<Fault> Read(
        string value, string step, out long start, out long stride, out int decimals)
    {
        start = 0;
        stride = 0;
        decimals = 0;
        var faults = new List<Fault>();
        (BigInteger Digits, BigInteger Exponent)? from = Parse(value);
        (BigInteger Digits, BigInteger Exponent)? by = Parse(step);
        if (from is null)
        {
            faults.Add(new Fault("value", $"invalid value \"{value}\" — expected a number", false));
        }

        if (by is null)
        {
            faults.Add(new Fault("step", $"invalid step \"{step}\" — expected a number", false));
        }

        if (from is null || by is null)
        {
            return faults;
        }

        BigInteger places = BigInteger.Max(0, BigInteger.Max(-from.Value.Exponent, -by.Value.Exponent));
        long? units = places > MostDigits ? null : Scaled(from.Value, (int)places);
        long? each = places > MostDigits ? null : Scaled(by.Value, (int)places);
        if (units is null)
        {
            faults.Add(new Fault("value", $"value \"{value}\" has more digits than a counter can hold", true));
        }

        if (each is null)
        {
            faults.Add(new Fault("step", $"step \"{step}\" has more digits than a counter can hold", true));
        }

        if (faults.Count == 0)
        {
            start = units!.Value;
            stride = each!.Value;
            decimals = (int)places;
        }

        return faults;
    }

    /// <summary>The digits of a written decimal and the power of ten they stand on.</summary>
    private static (BigInteger Digits, BigInteger Exponent)? Parse(string raw)
    {
        Match m = Written.Match(Format.Whitespace.Trim(raw));
        if (!m.Success)
        {
            return null;
        }

        string[] parts = m.Groups[2].Value.Split('.');
        string fraction = parts.Length > 1 ? parts[1] : "";
        BigInteger digits = BigInteger.Parse(parts[0] + fraction, CultureInfo.InvariantCulture);
        BigInteger exponent = m.Groups[3].Success
            ? BigInteger.Parse(m.Groups[3].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)
            : BigInteger.Zero;
        return (m.Groups[1].Value == "-" ? -digits : digits, exponent - fraction.Length);
    }

    /// <summary>The decimal in units of 10^-decimals, or null when that leaves the 64-bit domain.</summary>
    private static long? Scaled((BigInteger Digits, BigInteger Exponent) number, int decimals)
    {
        if (number.Digits.IsZero)
        {
            return 0;
        }

        // Asked before the multiplication: `1e999999999` would build a billion digits to refuse them.
        BigInteger power = number.Exponent + decimals;
        if (power > MostDigits)
        {
            return null;
        }

        BigInteger value = number.Digits * BigInteger.Pow(10, (int)power);
        return value >= long.MinValue && value <= long.MaxValue ? (long)value : null;
    }
}
