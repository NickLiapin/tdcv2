using Tdcv2.Format;
using System.Globalization;
using Tdcv2.Prng;
using Tdcv2.Maths;

namespace Tdcv2.Stats;

/// <summary>
/// <c>&lt;gen type="timeseries" .../&gt;</c> — a value that depends on when it happened.
/// </summary>
/// <remarks>
/// <para>The layered model every real series is built from:</para>
/// <para><c>value(i) = base + trend·i + Σ amplitude·cos(2π·(i − peak)/period) + noise·e(i)</c></para>
/// <para>
/// A trend, one or more seasonal waves, and noise, with the row index as the clock. Sales, sensor
/// readings and traffic look like this. A uniform draw over the same range does not, and anything
/// that plots the column will show the difference immediately.
/// </para>
/// <para>
/// Like the counters, the value comes from the absolute row index rather than from the row before
/// it, so any row can be computed on its own.
/// </para>
/// </remarks>
public static class Timeseries
{
    /// <summary>One seasonal wave: how long it is, how far it swings, and where it peaks.</summary>
    /// <param name="PeakAt">
    /// Which row the wave peaks on, or null for the classic sine. A plain
    /// <c>sin(2π·i/period)</c> crosses zero at row 0 and peaks a QUARTER PERIOD later, so a year
    /// of daily rows peaks in early April — the one season nobody means by "warmer in summer".
    /// <c>peak_at</c> names the ROW rather than a shift, because the row is what the author
    /// knows: 181 of 365 is the first of July, the first row being 0.
    /// </param>
    public readonly record struct Wave(double Period, double Amplitude, double? PeakAt);

    /// <param name="Waves">
    /// The seasonal waves, in the order written. Empty means no seasonality. A list rather than
    /// one wave because real series carry more than one season at a time: shop takings rise on
    /// Saturdays AND in December, and a model given only the weekly wave has nothing to find in
    /// the yearly one. The waves simply sum.
    /// </param>
    /// <param name="NoiseSd">Standard deviation of the noise; zero means no noise, and no draws.</param>
    /// <param name="NoiseCorrelation">
    /// How strongly one row's noise carries into the next, in (−1, 1): rows h apart correlate at
    /// ρ^h. Zero is independent (white) noise. See <see cref="Stats.CorrelatedNoise"/>. Real measurement error is rarely
    /// independent: a sensor reading high today tends to read high tomorrow, and a model tested
    /// only against white noise has never met the case it will actually fail on.
    /// </param>
    public readonly record struct Spec(
        double Base, double Trend, IReadOnlyList<Wave> Waves,
        double NoiseSd, double NoiseCorrelation, int Decimals)
    {
        public bool HasNoise => NoiseSd != 0;
    }

    /// <param name="rowAt">
    /// The row of the run each position stands on, when the build is for some of its rows: the time
    /// axis is the run's, so a value drawn again for row 43 is still row 43's.
    /// </param>
    public static IReadOnlyList<string> Generate(
        IReadOnlyDictionary<string, string> attrs, int count, Sfc32 prng,
        Func<int, int>? rowAt = null)
    {
        Spec spec = Parse(attrs);
        bool noisy = spec.HasNoise;
        double spread = Math.Sqrt((1 - spec.NoiseCorrelation) * (1 + spec.NoiseCorrelation));
        double noise = 0;
        var result = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            // Two uniforms per row when there is noise, none at all when there is not — the draw
            // budget has to be exactly this, or a column declared after this one shifts.
            if (noisy)
            {
                double own = StandardNormal(
                    Seekable.OpenUnit(prng.Next()), Seekable.OpenUnit(prng.Next()));
                // A shared stream has no rows to seek to and is only ever read in order, so the
                // textbook recurrence serves: the same process CorrelatedNoise builds where there
                // are rows.
                noise = i == 0 ? own : (spec.NoiseCorrelation * noise) + (spread * own);
            }

            result.Add(Fixed(ValueAt(spec, rowAt is null ? i : rowAt(i), noise), spec.Decimals));
        }

        return result;
    }

    public static Spec Parse(IReadOnlyDictionary<string, string> attrs)
    {
        IReadOnlyList<double> periods = NumberList(attrs, "period");
        IReadOnlyList<double> amplitudes = NumberList(attrs, "amplitude");
        IReadOnlyList<double> peaks = NumberList(attrs, "peak_at");
        foreach (double period in periods)
        {
            if (period < 0)
            {
                throw new ArgumentException("timeseries: \"period\" must be >= 0");
            }
        }

        // The three lists describe the same waves position by position, so a length that
        // disagrees is not a wave anybody can draw. The validator says this first and better;
        // this is the backstop for callers who build a gen through the library.
        if (amplitudes.Count > 1 && amplitudes.Count != periods.Count)
        {
            throw new ArgumentException(
                "timeseries: \"amplitude\" must have as many entries as \"period\"");
        }

        if (peaks.Count > 0 && peaks.Count != periods.Count)
        {
            throw new ArgumentException(
                "timeseries: \"peak_at\" must have as many entries as \"period\"");
        }

        var waves = new List<Wave>(periods.Count);
        for (int k = 0; k < periods.Count; k++)
        {
            // One amplitude for many periods is the shorthand for waves of equal height; the far
            // more common case is one of each, which reads the same.
            double amplitude = amplitudes.Count == 0
                ? 0
                : amplitudes[amplitudes.Count == 1 ? 0 : k];
            waves.Add(new Wave(periods[k], amplitude, peaks.Count == 0 ? null : peaks[k]));
        }

        double noiseSd = Number(attrs, "noise", 0);
        if (noiseSd < 0)
        {
            throw new ArgumentException("timeseries: \"noise\" must be >= 0");
        }

        double noiseCorrelation = Number(attrs, "noise_correlation", 0);
        if (!(Math.Abs(noiseCorrelation) < 1))
        {
            throw new ArgumentException(
                "timeseries: \"noise_correlation\" must be between -1 and 1");
        }

        string? decimalsRaw = attrs.GetValueOrDefault("decimals");
        int decimals = 0;
        if (!Whitespace.IsBlank(decimalsRaw)
            && (!int.TryParse(decimalsRaw.Trimmed(), out decimals) || decimals < 0 || decimals > 10))
        {
            throw new ArgumentException(
                "timeseries: \"decimals\" must be a whole number from 0 to 10");
        }

        return new Spec(
            Number(attrs, "base", 0),
            Number(attrs, "trend", 0),
            waves,
            noiseSd,
            noiseCorrelation,
            decimals);
    }

    /// <summary>
    /// The noise layer of one column, <c>row → e(row)</c>: the row's own draw, or the remembering
    /// kind when <c>noise_correlation</c> asks for it.
    /// </summary>
    public static Func<long, double> NoiseAt(Spec spec, Func<long, double> draw)
    {
        if (!spec.HasNoise)
        {
            return _ => 0;
        }

        return spec.NoiseCorrelation == 0
            ? draw
            : new CorrelatedNoise(spec.NoiseCorrelation, draw).At;
    }

    /// <summary>A standard normal deviate by Box–Muller, from two uniforms in (0,1).</summary>
    public static double StandardNormal(double u1, double u2) =>
        Math.Sqrt(-2 * TdcMath.Log(u1)) * TdcMath.Cos(2 * Math.PI * u2);

    public static double ValueAt(Spec spec, int i, double e)
    {
        double v = spec.Base + (spec.Trend * i);
        foreach (Wave wave in spec.Waves)
        {
            if (wave.Period <= 0 || wave.Amplitude == 0)
            {
                continue;
            }

            // One formula for both. `cos` peaks where its argument is zero, so the wave peaks
            // exactly on `peak`. The DEFAULT peak is a quarter period in, which is where a plain
            // `sin(2π·i/period)` already peaked — so a config without `peak_at` produces the same
            // bytes it always did, without a second branch saying so.
            double peak = wave.PeakAt ?? wave.Period / 4;
            v += wave.Amplitude * TdcMath.Cos(2 * Math.PI * (i - peak) / wave.Period);
        }

        if (spec.NoiseSd != 0)
        {
            v += spec.NoiseSd * e;
        }

        return v;
    }

    /// <summary>A comma-separated list of numbers, or empty when the attribute is absent.</summary>
    private static IReadOnlyList<double> NumberList(
        IReadOnlyDictionary<string, string> attrs, string key)
    {
        string? raw = attrs.GetValueOrDefault(key);
        if (Whitespace.IsBlank(raw))
        {
            return Array.Empty<double>();
        }

        var out_ = new List<double>();
        foreach (string piece in raw.Split(','))
        {
            if (!double.TryParse(
                    piece.Trimmed(), NumberStyles.Float, CultureInfo.InvariantCulture, out double n)
                || !double.IsFinite(n))
            {
                throw new ArgumentException(
                    $"timeseries: \"{key}\" must be a number (got \"{raw}\")");
            }

            out_.Add(n);
        }

        return out_;
    }

    private static string Fixed(double v, int decimals) => Distribution.ToFixed(v, decimals);

    private static double Number(
        IReadOnlyDictionary<string, string> attrs, string key, double fallback)
    {
        string? raw = attrs.GetValueOrDefault(key);
        if (Whitespace.IsBlank(raw))
        {
            return fallback;
        }

        if (!double.TryParse(
                raw.Trimmed(), NumberStyles.Float, CultureInfo.InvariantCulture, out double n)
            || !double.IsFinite(n))
        {
            throw new ArgumentException(
                $"timeseries: \"{key}\" must be a number (got \"{raw}\")");
        }

        return n;
    }
}
