using Tdcv2.Format;
using System.Globalization;
using Tdcv2.Distribution;
using Tdcv2.Prng;
using Distributions = Tdcv2.Stats.Distribution;

namespace Tdcv2.Generators;

/// <summary>
/// A file read as a QUANTILE FUNCTION rather than as a bag of values.
/// </summary>
/// <remarks>
/// <para><c>&lt;gen type="file" src="amounts.txt" read="quantile"/&gt;</c> — the file is one
/// measurement per line, the engine sorts it once, and a row lands anywhere on that sorted ruler,
/// interpolating between two neighbours when it falls between them.</para>
///
/// <para>Why this exists beside <c>weight=</c>: a weighted read honours declared shares exactly
/// and is the right answer for a countable value, but it can only ever emit values that were
/// written in the file. Stretch a thousand-line sample to a million rows and a thousand distinct
/// values come back with nothing between them — a comb, and for a MEASURED quantity that comb is
/// structure the real data never had.</para>
///
/// <para>Why it fits the engine: one uniform per row, and the answer depends on that row alone.
/// So it streams, it parallelises, and it needs no totals up front — unlike <c>weight=</c>, which
/// is in-memory precisely because an exact quota has to see the whole file first.</para>
/// </remarks>
internal static class Quantile
{
    /// <summary>A source read as a quantile function: sorted values, and how they were written.</summary>
    /// <param name="Sorted">The sample, ascending. Duplicates are kept — they are what makes an atom.</param>
    /// <param name="Decimals">The most decimal places any line used, so the answer is written like the source.</param>
    internal sealed record Source(double[] Sorted, int Decimals);

    /// <summary>Parse and sort the file's values.</summary>
    /// <remarks>
    /// A line that is not a number is refused rather than skipped: dropping it would change the
    /// very shape the file was chosen for, and silently. The message names the line, because in a
    /// file of ten thousand numbers "one of them is not a number" is not an answer anyone can act
    /// on.
    /// </remarks>
    internal static Source Read(IReadOnlyList<string> values, string src)
    {
        if (values.Count == 0)
        {
            throw new ArgumentException(
                $"file generator: read=\"quantile\" needs values, and \"{src}\" has none");
        }

        var sorted = new double[values.Count];
        int decimals = 0;
        for (int i = 0; i < values.Count; i++)
        {
            string text = Whitespace.Trim(values[i]);
            if (text.Length == 0
                || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
                || double.IsNaN(v) || double.IsInfinity(v))
            {
                throw new ArgumentException(
                    "file generator: read=\"quantile\" reads the file as measurements, and line "
                    + $"{i + 1} of \"{src}\" is \"{values[i]}\", which is not a number. Every value "
                    + "has to be one, because the sorted sample IS the distribution.");
            }

            sorted[i] = v;
            decimals = Math.Max(decimals, DecimalsOf(text));
        }

        Array.Sort(sorted);
        return new Source(sorted, decimals);
    }

    /// <summary>As many places as the reference writes.</summary>
    private const int MostDecimals = 100;

    /// <summary>How many digits stand after the point once the number is written out.</summary>
    /// <remarks>
    /// <c>12.50</c> is two, <c>12</c> is none, and <c>1.5e-3</c> is four, because it is
    /// <c>0.0015</c>.
    /// </remarks>
    private static int DecimalsOf(string text)
    {
        string[] parts = text.Split('e', 'E');
        int dot = parts[0].IndexOf('.');
        int written = dot < 0 ? 0 : parts[0].Length - dot - 1;
        double exponent =
            parts.Length > 1 ? double.Parse(parts[1], CultureInfo.InvariantCulture) : 0;
        return (int)Math.Min(MostDecimals, Math.Max(0, written - exponent));
    }

    /// <summary>The value at probability <paramref name="u"/>, interpolating between neighbours.</summary>
    /// <remarks>
    /// <para>Each observation sits at <c>(i + 0.5) / n</c> — the MIDDLE of the slice of probability
    /// it owns — rather than at <c>i / (n - 1)</c>, which is where the ENDS of the sample would be.
    /// That is not a detail of taste: the end convention gives the smallest and largest
    /// observations exactly half the weight they should have, because there is nothing on the far
    /// side of them to ramp from. Measured on the reference before it was fixed, over a hundred
    /// distinct values that each owe 1.000%: first 0.505%, middle 1.010%, last 0.505%.</para>
    /// </remarks>
    internal static double At(double[] sorted, double u)
    {
        int n = sorted.Length;
        if (n == 1)
        {
            return sorted[0];
        }

        double p = Math.Min(n - 1, Math.Max(0.0, (u * n) - 0.5));
        int lo = (int)Math.Floor(p);
        double low = sorted[lo];
        if (lo + 1 >= n)
        {
            return sorted[n - 1];
        }

        // A repeated value makes low == high, and the interpolation returns it unchanged — that is
        // how an atom keeps its plateau while everything around it stays continuous.
        return low + ((p - lo) * (sorted[lo + 1] - low));
    }

    /// <summary>The finished cell: written like the source unless the config said otherwise.</summary>
    internal static string Render(double value, int decimals) => Distributions.ToFixed(value, decimals);

    /// <summary>The equal strata of the exact sweep.</summary>
    private const int Strata = 100;

    private static readonly EvenDeal StrataDeal = new(Strata);

    /// <summary>The EXACT sweep: rows are spread evenly over the ruler rather than thrown at it.</summary>
    /// <remarks>
    /// <para>The ruler is cut into a hundred strata of equal probability, and the strata are a
    /// deck: every window of a hundred rows takes each stratum once, in a fresh keyed order, and
    /// row <c>idx</c> reads the stratum <c>s</c> it was dealt. Inside the stratum the row lands at
    /// a jitter <c>U</c> drawn from its own <c>#qj</c> stream, so the point is
    /// <c>(s + U) / 100</c> — without the jitter a column would only ever hold a hundred distinct
    /// values.</para>
    ///
    /// <para>Nothing here reads the run's length: row <c>idx</c> reads the same point in a run of a
    /// hundred rows and in a run of ten million, and every full hundred covers the distribution
    /// once over. Every ten rows hold one row of each tenth of it, so a short file already has its
    /// shape. <c>idx</c> is the row's population index — inside a <c>parent=</c> filter, its
    /// number among the parent's rows in file order — which both engines hand in alike.</para>
    /// </remarks>
    internal static string ExactAt(Source source, int decimals, string seed, string streamId, int idx)
    {
        int stratum = StrataDeal.SlotAt(idx, unchecked((uint)Permute.Key(seed, streamId)));
        double u = (stratum + Seekable.Next(seed, streamId + "#qj", idx)) / Strata;
        return Render(At(source.Sorted, u), decimals);
    }

    /// <summary><c>read="quantile"</c>: the file is a distribution, not a bag of values.</summary>
    internal static bool IsQuantile(IReadOnlyDictionary<string, string> attrs) =>
        (attrs.GetValueOrDefault("read") ?? "").Trimmed() == "quantile";

    /// <summary><c>sample="exact"</c>: cover the distribution evenly rather than draw from it.</summary>
    internal static bool IsExactSample(IReadOnlyDictionary<string, string> attrs) =>
        (attrs.GetValueOrDefault("sample") ?? "").Trimmed() == "exact";

    /// <summary><c>decimals=</c> when the config declared one, otherwise the source's own precision.</summary>
    /// <remarks>
    /// Interpolating between 31 and 40 gives 35.4, which is right for money and wrong for a count
    /// of orders. Rather than guess, the answer is printed with the same number of decimal places
    /// as the SOURCE.
    /// </remarks>
    internal static int DecimalsFor(IReadOnlyDictionary<string, string> attrs, Source source)
    {
        string raw = (attrs.GetValueOrDefault("decimals") ?? "").Trimmed();
        return raw.Length == 0
            || !int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int d)
            ? source.Decimals
            : d;
    }
}
