using System.Globalization;

namespace Tdcv2.Generators;

/// <summary>
/// <c>&lt;gen type="stat"&gt;</c> — one number for the WHOLE run, on every row.
/// </summary>
/// <remarks>
/// <para><c>accumulate=</c> totals a list inside one record. <c>&lt;gen type="running"&gt;</c>
/// totals a column as it goes, so row i knows about rows 1..i. This is the third and last axis:
/// a row that knows something about EVERY row, including the ones after it.</para>
///
/// <para><c>sum</c>, <c>min</c> and <c>max</c> are the last value of the corresponding RUNNING
/// column, computed by <see cref="Accumulate.ApplyColumn"/>. That is not a shortcut — it is how
/// the two features are kept from drifting: the fixed-point scale rule, the treatment of an empty
/// cell and the "min returns the winning element's own spelling" rule are written once and used
/// twice.</para>
///
/// <para><c>mean</c>, <c>median</c> and <c>stddev</c> need not end, so without <c>decimals=</c>
/// they are computed in floating point over the numeric values — the same three formulas the
/// expression language's list functions use, including the POPULATION standard deviation. With
/// <c>decimals=</c> a mean and a median are divided out in whole numbers and rounded once, like the
/// other three.</para>
/// </remarks>
internal static class Stat
{
    /// <summary>What a statistic can be.</summary>
    internal static readonly string[] Ops =
        { "sum", "mean", "median", "min", "max", "count", "stddev" };

    /// <summary>
    /// Read <c>op=</c> where an unknown op simply means "none".
    /// </summary>
    /// <remarks>
    /// The engine path uses this one: by the time a value is drawn the validator has already
    /// refused a misspelled op, so throwing here would turn a reported problem into a crash.
    /// </remarks>
    internal static string? ReadOp(IReadOnlyDictionary<string, string> attrs)
    {
        string raw = (attrs.GetValueOrDefault("op") ?? "").Trimmed();
        return Array.IndexOf(Ops, raw) >= 0 ? raw : null;
    }

    /// <summary>The same, but strict — the validator's copy, which turns a bad op into a diagnostic.</summary>
    internal static string? ParseOp(IReadOnlyDictionary<string, string> attrs)
    {
        string raw = (attrs.GetValueOrDefault("op") ?? "").Trimmed();
        if (raw.Length == 0)
        {
            return null;
        }

        if (Array.IndexOf(Ops, raw) < 0)
        {
            throw new StatException($"op=\"{raw}\" is not one of {string.Join(", ", Ops)}");
        }

        return raw;
    }

    /// <summary><c>decimals=</c>, or null when the answer is printed at full precision.</summary>
    internal static int? ParseDecimals(IReadOnlyDictionary<string, string> attrs)
    {
        string raw = (attrs.GetValueOrDefault("decimals") ?? "").Trimmed();
        if (raw.Length == 0)
        {
            return null;
        }

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n)
            || n < 0 || n > 10)
        {
            throw new StatException($"decimals=\"{raw}\" is not a whole number from 0 to 10");
        }

        return n;
    }

    /// <summary>Refuse a column of words before any statistic is taken over it.</summary>
    /// <remarks>
    /// <c>count</c> counts cells and takes anything. Every other op is arithmetic, and it used to
    /// split: <c>sum</c>, <c>min</c> and <c>max</c> went through the running total and refused
    /// <c>abc</c> in its words, while <c>mean</c>, <c>median</c> and <c>stddev</c> printed
    /// <c>NaN</c> on every row with exit 0. One rule now, in the statistic's own words, naming the
    /// first cell that is not a number. An empty cell is not a word: a filtered or blanked row
    /// takes no part, as it never has.
    /// </remarks>
    internal static void RefuseNonNumeric(string name, string of, string op, string?[] values)
    {
        if (op == "count")
        {
            return;
        }

        foreach (string? value in values)
        {
            if (string.IsNullOrEmpty(value) || value.Trimmed().Length == 0)
            {
                continue;
            }

            if (!Accumulate.IsNumberText(value))
            {
                throw new StatException(
                    $"stat (\"{name}\"): column \"{of}\" holds \"{value}\", which is not a number, so "
                    + $"op=\"{op}\" has nothing to compute. Take the statistic of a numeric column \u2014 "
                    + "op=\"count\" is the one that counts any cell.");
            }
        }
    }

    /// <summary>
    /// The statistic itself, as the text that goes in every cell.
    /// </summary>
    /// <remarks>
    /// A cell the parent filter emptied does not take part — the same rule
    /// <see cref="Accumulate.ApplyColumn"/> follows, so a filtered column has one meaning across
    /// the three features rather than three.
    /// </remarks>
    internal static string Statistic(string?[] values, string op, int? decimals)
    {
        List<string> present = values
            .Where(v => v is not null && v.Trimmed().Length != 0)
            .Select(v => v!)
            .ToList();
        if (op == "count")
        {
            return present.Count.ToString(CultureInfo.InvariantCulture);
        }

        if (present.Count == 0)
        {
            return string.Empty;
        }

        if (op is "sum" or "min" or "max")
        {
            // The last value of the running column IS the total over every row, and reusing it
            // is what keeps the exact-decimal arithmetic from drifting. It runs over the PRESENT
            // cells: a cell `missing=` blanked holds "" rather than nothing, and when it was the
            // last one the total came out empty on every row while `count` beside it was right.
            string?[] running = Accumulate.ApplyColumn(present.ToArray(), op, null, null);
            string last = running.Length == 0 ? string.Empty : running[^1] ?? string.Empty;
            return decimals is null ? last : Accumulate.RoundText(last, decimals.Value);
        }

        if (decimals is int places && op is "mean" or "median")
        {
            return op == "mean"
                ? Accumulate.MeanText(present, places)
                : Accumulate.MedianText(present, places);
        }

        double[] figures = present.Select(AsNumber).ToArray();
        double answer = op switch
        {
            "mean" => Mean(figures),
            "median" => Median(figures),
            _ => StdDev(figures),
        };
        return decimals is null ? Stats.Numbers.ToText(answer) : Fixed(answer, decimals.Value);
    }

    /// <summary>A cell as a number. The column it reads is numeric by construction.</summary>
    private static double AsNumber(string raw) =>
        double.TryParse(raw.Trimmed(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
            ? v
            : double.NaN;

    private static double Mean(double[] values) => values.Sum() / values.Length;

    private static double Median(double[] values)
    {
        double[] sorted = (double[])values.Clone();
        Array.Sort(sorted);
        int half = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[half] : (sorted[half - 1] + sorted[half]) / 2;
    }

    /// <summary>
    /// The POPULATION standard deviation — divided by n, matching <c>stddev()</c> in an expression.
    /// </summary>
    private static double StdDev(double[] values)
    {
        double average = Mean(values);
        double variance = values.Sum(v => (v - average) * (v - average)) / values.Length;
        return Maths.TdcMath.Sqrt(variance);
    }

    /// <summary>
    /// <c>decimals=</c> applied to a standard deviation, a square root that has no exact text.
    /// </summary>
    /// <remarks>
    /// The same ToFixed <c>decimals=</c> on <c>&lt;gen type="number"&gt;</c> already uses, and
    /// nothing hand-rolled: multiplying by 10^decimals and flooring introduces a rounding error of
    /// its own before the rounding rule ever runs, so two implementations could land on either
    /// side of a tie for the same input.
    /// </remarks>
    private static string Fixed(double value, int decimals) =>
        double.IsNaN(value) || double.IsInfinity(value)
            ? Stats.Numbers.ToText(value)
            : Stats.Distribution.ToFixed(value, decimals);
}

/// <summary>A statistic that cannot be read as one.</summary>
/// <remarks>
/// An <see cref="InvalidOperationException"/>, like every other refusal the engine raises at run
/// time, so a caller catching that type catches this one too.
/// </remarks>
internal sealed class StatException : InvalidOperationException
{
    internal StatException(string message)
        : base(message)
    {
    }
}
