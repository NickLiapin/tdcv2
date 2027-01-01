using Tdcv2.Format;
using System.Globalization;

namespace Tdcv2.Generators;

/// <summary>
/// The two things real data has that generated data usually does not: gaps and outliers.
/// </summary>
/// <remarks>
/// Both are attributes on any <c>&lt;gen&gt;</c> rather than generator types of their own, because
/// both apply to whatever the generator produced. This is what the attributes say and how a number is
/// spiked; which values are is dealt in <c>Modifiers</c>.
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
        if (Whitespace.IsBlank(raw))
        {
            return null;
        }

        string? when = attrs.GetValueOrDefault("missing_when")?.Trimmed();
        return new Missing(
            Probability(raw, "missing"),
            attrs.GetValueOrDefault("missing_as", ""),
            string.IsNullOrEmpty(when) ? null : when);
    }

    public static Anomaly? ParseAnomaly(IReadOnlyDictionary<string, string> attrs)
    {
        string? raw = attrs.GetValueOrDefault("anomaly");
        if (Whitespace.IsBlank(raw))
        {
            return null;
        }

        double p = Probability(raw, "anomaly");
        string? factorRaw = attrs.GetValueOrDefault("anomaly_factor");
        double factor;
        if (Whitespace.IsBlank(factorRaw))
        {
            factor = DefaultFactor;
        }
        else if (!double.TryParse(
                     factorRaw.Trimmed(), NumberStyles.Float, CultureInfo.InvariantCulture,
                     out factor)
                 || !double.IsFinite(factor))
        {
            throw new ArgumentException(
                $"anomaly: anomaly_factor \"{factorRaw}\" must be a number");
        }

        return new Anomaly(p, factor);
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
        if (text is null || Spikeable(text) is null)
        {
            return null;
        }

        string outlier = KeepShape(text, factor);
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
    private static string KeepShape(string original, double factor)
    {
        int dot = original.IndexOf('.');
        int places = dot < 0 ? 0 : original.Length - dot - 1;

        // Multiplied digit by digit, and rounded once, a half away from zero. A double holds
        // fifteen digits, so an account number of twenty-five came back as `1.69…e+25`.
        string text = Accumulate.MultiplyText(original, Stats.Numbers.ToText(factor), places);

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

    private static double Probability(string raw, string label)
    {
        if (!double.TryParse(
                raw.Trimmed(), NumberStyles.Float, CultureInfo.InvariantCulture, out double p)
            || !double.IsFinite(p) || p < 0 || p > 1)
        {
            throw new ArgumentException(
                $"{label}: probability \"{raw}\" must be a number in [0, 1]");
        }

        return p;
    }
}
