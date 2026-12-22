namespace Tdcv2.Prng;

/// <summary>
/// Draws that can be taken for one row without taking them for any other.
/// </summary>
/// <remarks>
/// <para>
/// The in-memory engine walks one generator from the start, so row 900 000's value exists only
/// after the 899 999 before it. That is fine when the whole run is in memory and impossible when
/// it is not.
/// </para>
/// <para>
/// Here each draw is keyed by <c>seed | streamId | index</c>, so a row's values are a function of
/// its own number. Nothing has to be kept, nothing has to be replayed, and a run of any size costs
/// the memory of one row. It is also what lets separate workers each render a slice of the same
/// file and agree at the seams.
/// </para>
/// </remarks>
public static class Seekable
{
    /// <summary>Half of a 32-bit unit in the last place — see <see cref="OpenUnit"/>.</summary>
    private const double HalfUlp = 0.5 / 4294967296.0;

    /// <summary>A generator private to one row of one stream.</summary>
    public static Sfc32 Generator(string seed, string streamId, long index)
    {
        int[] s = Prng.Cyrb128(seed + "|" + streamId + "|" + index.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return new Sfc32(s[0], s[1], s[2], s[3]);
    }

    public static double Next(string seed, string streamId, int index) =>
        Generator(seed, streamId, index).Next();

    /// <summary>An integer in <c>[0, n)</c> for this row.</summary>
    public static int NextInt(string seed, string streamId, int index, int n)
    {
        if (n <= 1)
        {
            return 0;
        }

        return (int)Math.Floor(Next(seed, streamId, index) * n);
    }

    /// <summary>
    /// Nudge a raw draw into the open interval (0,1).
    /// </summary>
    /// <remarks>
    /// sfc32 emits values in <c>[0, 1)</c>, and inverse-CDF sampling takes logarithms — at exactly
    /// zero those are infinite. The shift is about 1e-10 and changes nothing statistically.
    /// </remarks>
    public static double OpenUnit(double u) => Math.Min(1 - HalfUlp, Math.Max(HalfUlp, u + HalfUlp));

    /// <summary><c>count</c> uniforms in (0,1) for one row — what a fixed-draw sampler needs.</summary>
    public static double[] Uniforms(string seed, string streamId, long index, int count)
    {
        Sfc32 gen = Generator(seed, streamId, index);
        var result = new double[count];
        for (int k = 0; k < count; k++)
        {
            result[k] = OpenUnit(gen.Next());
        }

        return result;
    }

    /// <summary>A double as the 16 hex digits of its IEEE-754 image.</summary>
    private static string BitsHex(double value) =>
        BitConverter.DoubleToInt64Bits(value)
            .ToString("x16", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// A deterministic value in [0, 1) from a pair of numbers — <c>hash(n, salt)</c>.
    ///
    /// The key is built from the IEEE-754 BIT PATTERNS of the two arguments, not from
    /// their decimal forms: <c>salt</c> is any double, and the shortest decimal spelling
    /// of a double differs between languages, while those 64 bits are pinned by the
    /// standard and printing an integer as hex is exact everywhere. The mixing is
    /// cyrb128 and the stream is sfc32 — the PRNG the rest of TDC already runs on.
    /// </summary>
    /// <remarks>
    /// Text where a number belongs arrives as NaN, and the answer to it is NaN, as in every other
    /// function. Hashing its bits gave one plausible number on every row, and a different one in a
    /// language whose NaN has the sign bit set.
    /// </remarks>
    public static double HashUnit(double n, double salt) =>
        double.IsNaN(n) || double.IsNaN(salt)
            ? double.NaN
            : Generator("hash", BitsHex(Unsigned(n)) + "|" + BitsHex(Unsigned(salt)), 0).Next();

    /// <summary>Zero has two bit patterns and one meaning, so <c>-0</c> draws what <c>0</c> draws.</summary>
    private static double Unsigned(double x) => x == 0 ? 0 : x;

    /// <summary>
    /// Smooth one-dimensional value noise — <c>noise(t, scale, salt)</c>.
    ///
    /// A drifting baseline is not three sine waves: modulate those however you like
    /// and a spectrum still shows three pure tones. Here each lattice point is an
    /// independent draw and only the interpolation between them is smooth. The easing
    /// is the classic smoothstep; the interpolation is a*(1-u) + b*u for the same
    /// reason lerp uses it, so the lattice points equal HashUnit exactly. A scale of
    /// zero gives NaN.
    /// </summary>
    public static double NoiseUnit(double t, double scale, double salt)
    {
        double x = t / scale;
        double cell = Math.Floor(x);
        double u = x - cell;
        double eased = u * u * (3 - 2 * u);
        double a = HashUnit(cell, salt);
        double b = HashUnit(cell + 1, salt);
        return a * (1 - eased) + b * eased;
    }
}
