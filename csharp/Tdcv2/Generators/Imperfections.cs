using System.Globalization;
using Tdcv2.Prng;

namespace Tdcv2.Generators;

/// <summary>
/// The two things real data has that generated data usually does not: gaps and outliers.
/// </summary>
/// <remarks>
/// <para>
/// Both are attributes on any <c>&lt;gen&gt;</c> rather than generator types of their own, because
/// both apply to whatever the generator produced. They run as a pass over the finished column,
/// anomaly first and missing second — so a value can be spiked and then blanked, and a blanked value
/// is never spiked afterwards.
/// </para>
/// <para>
/// Each takes exactly one draw per row when it is active and none at all when it is not. That is
/// what lets a config add <c>missing="0.1"</c> to one column without changing any other.
/// </para>
/// </remarks>
public static class Imperfections
{
    /// <summary>The value this row would have held, inside <c>missing_when</c>.</summary>
    /// <remarks>
    /// Named like the run's other built-ins (<c>_count</c>, <c>_first</c>, <c>_last</c>,
    /// <c>_total</c>) because it is one: a name the language provides rather than one a config
    /// declares. The underscore is what keeps it from colliding with a column.
    /// </remarks>
    public const string MissingValueName = "_value";

    /// <summary>
    /// <c>missing="p"</c> with an optional <c>missing_as="NULL"</c> and <c>missing_when="…"</c>.
    /// </summary>
    /// <remarks>
    /// <paramref name="When"/> is null when every row is eligible — MCAR. It is kept as the
    /// source TEXT rather than a parsed tree because the evaluator takes text, and because the
    /// streaming engine builds this spec per row.
    /// </remarks>
    public readonly record struct Missing(double Probability, string Token, string? When = null);

    /// <summary><c>anomaly="p"</c> with an optional <c>anomaly_factor="10"</c>.</summary>
    public readonly record struct Anomaly(double Probability, double Factor);

    private const double DefaultFactor = 10;

    public static Missing? ParseMissing(IReadOnlyDictionary<string, string> attrs)
    {
        string? raw = attrs.GetValueOrDefault("missing");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string? when = attrs.GetValueOrDefault("missing_when")?.Trim();
        return new Missing(
            Probability(raw, "missing"),
            attrs.GetValueOrDefault("missing_as", ""),
            string.IsNullOrEmpty(when) ? null : when);
    }

    public static Anomaly? ParseAnomaly(IReadOnlyDictionary<string, string> attrs)
    {
        string? raw = attrs.GetValueOrDefault("anomaly");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        double p = Probability(raw, "anomaly");
        string? factorRaw = attrs.GetValueOrDefault("anomaly_factor");
        double factor;
        if (string.IsNullOrWhiteSpace(factorRaw))
        {
            factor = DefaultFactor;
        }
        else if (!double.TryParse(
                     factorRaw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture,
                     out factor)
                 || !double.IsFinite(factor))
        {
            throw new ArgumentException(
                $"anomaly: anomaly_factor \"{factorRaw}\" must be a number");
        }

        return new Anomaly(p, factor);
    }

    /// <summary>Blank each ELIGIBLE value with the given probability.</summary>
    /// <remarks>
    /// <para>
    /// Real datasets have holes, and code that has only ever seen complete data tends to fall over
    /// on the first one. <c>missing_when=</c> decides which rows are eligible, and that one
    /// attribute is the whole difference between the three mechanisms the literature names:
    /// MCAR (every row), MAR (eligibility from another column) and MNAR (from the value itself).
    /// </para>
    /// <para>
    /// <paramref name="eligible"/> of null means every row is. <b>The draw is made only for an
    /// eligible row</b>, and that is deliberate: drawing for every row and discarding the result
    /// would spend a number per row on a column that may never blank, and would tie the eligible
    /// rows' randomness to how many ineligible ones came before — so widening a condition would
    /// change rows it does not cover.
    /// </para>
    /// </remarks>
    public static void ApplyMissing(
        IList<string> values, Missing spec, Sfc32 prng, Func<int, string, bool>? eligible = null)
    {
        if (spec.Probability <= 0)
        {
            // No draws at all when nothing can go missing, so `missing="0"` costs nothing.
            return;
        }

        for (int i = 0; i < values.Count; i++)
        {
            if (eligible is not null && !eligible(i, values[i]))
            {
                continue;
            }

            if (prng.Next() < spec.Probability)
            {
                values[i] = spec.Token;
            }
        }
    }

    /// <summary>
    /// Multiply selected values out of their normal range, for testing detectors and pipelines
    /// against spikes.
    /// </summary>
    /// <remarks>
    /// A non-numeric value is selected but left alone: an outlier is a numeric idea, and there is
    /// nothing sensible to do to the word "Tuesday". <paramref name="flags"/>, when supplied,
    /// records what the spike CHANGED rather than the selection: a ground-truth column that marked
    /// a selected word, or a <c>0</c> that came back <c>0</c>, would say "outlier" beside a value
    /// nothing moved.
    /// </remarks>
    public static void ApplyAnomaly(IList<string> values, Anomaly spec, Sfc32 prng, bool[]? flags)
    {
        for (int i = 0; i < values.Count; i++)
        {
            bool selected = spec.Probability > 0 && prng.Next() < spec.Probability;
            string? outlier = selected ? SpikeOf(values[i], spec.Factor) : null;
            if (flags is not null && i < flags.Length)
            {
                flags[i] = outlier is not null;
            }

            if (outlier is not null)
            {
                values[i] = outlier;
            }
        }
    }

    /// <summary>A plain decimal: an optional minus, digits, an optional fraction.</summary>
    /// <remarks>
    /// <c>[0-9]</c> rather than <c>\d</c>, which in .NET also matches every other script's
    /// digits, and <c>\z</c> rather than <c>$</c>, which in .NET also matches before a final
    /// newline: the pattern has to say yes to exactly the texts the other four say yes to.
    /// </remarks>
    private static readonly System.Text.RegularExpressions.Regex PlainDecimal =
        new(@"^-?[0-9]+(?:\.[0-9]+)?\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The number an anomaly may spike this text as, or null when it is not one.</summary>
    /// <remarks>
    /// Only a plain decimal counts, because that is the shape <see cref="KeepShape"/> knows how to
    /// keep. Each host's own number parser says yes to a different set, and every extra yes was a
    /// wrong answer: .NET's <c>double.TryParse</c> read <c>1e3</c>, <c>+7</c> and a padded
    /// <c> 5</c>; JavaScript's <c>Number</c> read an empty cell as 0 and <c>0x10</c> as
    /// hexadecimal; Python's <c>float</c> reads <c>1_000</c>, Java's <c>parseDouble</c> reads
    /// <c>1d</c>. One pattern, spelled the same in all five, is the only answer they can share.
    /// </remarks>
    public static double? Spikeable(string? text) =>
        text is not null && PlainDecimal.IsMatch(text)
            ? double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture)
            : null;

    /// <summary>Whether this value is one a spike reads as a number: a plain decimal.</summary>
    /// <remarks>
    /// The question the validator asks of a <c>value=</c> list — is there anything here to
    /// perturb. Whether a spike MOVED a value is a different question, and
    /// <see cref="SpikeOf"/> answers it.
    /// </remarks>
    public static bool IsSpikeable(string value) => Spikeable(value) is not null;

    /// <summary>
    /// The outlier <paramref name="text"/> becomes at <paramref name="factor"/>, or null when the
    /// spike leaves it as it was: not a plain decimal, or a product that prints the same.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>0 × 10</c> is <c>0</c>, <c>0.00</c> stays <c>0.00</c>, and a factor of 1 moves nothing
    /// at all. <c>anomaly_flag</c> is true exactly where this answers, because the flag is the
    /// ground truth a detector is graded on, and a row whose printed value did not move is not an
    /// outlier however it was selected. The flag used to record the selection, so <c>0</c> sat
    /// beside <c>true</c> and <c>anomaly_factor="1"</c> flagged every selected row of a column
    /// nothing had touched.
    /// </para>
    /// <para>
    /// Shared by every engine and every road — a column, a repeated element, a streamed row — so
    /// the value and its label are decided by one comparison and cannot disagree.
    /// </para>
    /// </remarks>
    public static string? SpikeOf(string? text, double factor)
    {
        if (text is null || Spikeable(text) is not double n)
        {
            return null;
        }

        string outlier = KeepShape(text, n * factor);
        return outlier == text ? null : outlier;
    }

    /// <summary>The spike keeps the SHAPE of the value it replaced.</summary>
    /// <remarks>
    /// Multiplying and re-stringifying threw away everything the column had already been
    /// rendered with — the zero padding <c>length=</c> asked for, and the decimal places
    /// <c>decimals=</c> asked for — so the outlier rows were the only ones in the file with a
    /// different shape: <c>length="5"</c> gave 00014, 00046 and then 117; <c>decimals="2"</c>
    /// gave 85.66, 40.97 and then 6.445. A column of fixed-width identifiers stopped being
    /// fixed width on exactly the rows a test is about to exercise, and a column declared with
    /// decimals is typed a float in Parquet — a third place is a value the declared type never
    /// promised. An outlier is meant to be far from the others in VALUE, not in format.
    /// </remarks>
    private static string KeepShape(string original, double spiked)
    {
        int dot = original.IndexOf('.');
        int places = dot < 0 ? 0 : original.Length - dot - 1;

        // Rounded on the SCALED integer, half away from zero, rather than by handing an
        // arbitrary product to a host formatter: `round` already means that everywhere else in
        // TDC, and it is the one rule all five spell the same.
        double scale = Math.Pow(10, places);
        double scaled = spiked * scale;
        double rounded = scaled < 0 ? -Math.Floor(-scaled + 0.5) : Math.Floor(scaled + 0.5);
        string text = (rounded / scale).ToString(
            "F" + places.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        // A spike that rounds to zero prints as zero, without a sign, as `decimals=` prints it
        // everywhere else: `-3 × 0.1` is `0`, not `-0`, in all five.
        if (text.StartsWith('-') && text.AsSpan(1).TrimStart('0').TrimStart('.').TrimStart('0').IsEmpty)
        {
            text = text[1..];
        }

        // Only a value that was ZERO-PADDED has a width to preserve. `12.89` is five
        // characters wide because the number is, not because the column asked for five.
        string bare = original.StartsWith('-') ? original[1..] : original;
        int bareDot = bare.IndexOf('.');
        string wholePart = bareDot < 0 ? bare : bare[..bareDot];
        if (!wholePart.StartsWith('0') || wholePart.Length < 2)
        {
            return text;
        }

        bool negative = text.StartsWith('-');
        string body = negative ? text[1..] : text;
        int cut = body.IndexOf('.');
        string whole = cut < 0 ? body : body[..cut];
        string rest = cut < 0 ? "" : body[cut..];
        return (negative ? "-" : "") + whole.PadLeft(wholePart.Length, '0') + rest;
    }

    /// <summary><c>String(n)</c> as JavaScript writes it: a whole number carries no decimal point.</summary>
    private static string NumberToString(double n)
    {
        if (n == Math.Round(n, MidpointRounding.ToEven) && Math.Abs(n) < 1e21)
        {
            return ((long)n).ToString(CultureInfo.InvariantCulture);
        }

        return n.ToString("R", CultureInfo.InvariantCulture);
    }

    private static double Probability(string raw, string label)
    {
        if (!double.TryParse(
                raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double p)
            || !double.IsFinite(p) || p < 0 || p > 1)
        {
            throw new ArgumentException(
                $"{label}: probability \"{raw}\" must be a number in [0, 1]");
        }

        return p;
    }
}
