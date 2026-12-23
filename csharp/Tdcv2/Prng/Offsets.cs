using System.Numerics;

namespace Tdcv2.Prng;

/// <summary>An offset into a range of whole numbers, from as many draws as it takes to name one.</summary>
/// <remarks>
/// One draw is <c>k / 2^32</c>, so over more than 2^32 numbers it reached 2^32 of them and no more,
/// evenly spaced: a number from <c>1..9223372036854775807</c> was even on every row. A wider range
/// takes one more draw for every further 32 bits, and all of them are read as one integer. The
/// caller's generator belongs to one value — it is keyed by the column and the row — so the extra
/// draw moves nothing else.
/// </remarks>
public static class Offsets
{
    /// <summary>How many values one draw can take.</summary>
    private const long OneDraw = 1L << 32;

    /// <summary>How many draws name every offset below <paramref name="size"/>.</summary>
    public static int DrawsNeeded(BigInteger size) =>
        Math.Max(1, (int)(((size - 1).GetBitLength() + 31) / 32));

    /// <summary>
    /// The offset below <paramref name="size"/> that several draws name together, each given as its
    /// <c>k</c>. The first is the high end: it says about where in the range, the rest say exactly.
    /// </summary>
    public static BigInteger Of(BigInteger size, IReadOnlyList<uint> draws)
    {
        BigInteger k = BigInteger.Zero;
        foreach (uint draw in draws)
        {
            k = (k << 32) | draw;
        }

        return (k * size) >> (32 * draws.Count);
    }

    /// <summary>The same for the two draws a size in a <c>long</c> takes.</summary>
    public static long Of(long size, uint high, uint low) =>
        (long)Math.BigMul(((ulong)high << 32) | low, (ulong)size, out _);

    /// <summary>An offset in <c>[0, size)</c>, every one of them possible however large the size.</summary>
    public static BigInteger Draw(Sfc32 prng, BigInteger size)
    {
        if (size <= long.MaxValue)
        {
            return Draw(prng, (long)size);
        }

        var draws = new uint[DrawsNeeded(size)];
        for (int i = 0; i < draws.Length; i++)
        {
            draws[i] = Unit(prng);
        }

        return Of(size, draws);
    }

    /// <summary>The same for a size that fits a <c>long</c>, with no BigInteger per value.</summary>
    public static long Draw(Sfc32 prng, long size)
    {
        if (size <= OneDraw)
        {
            return (long)Math.Floor(prng.Next() * size);
        }

        uint high = Unit(prng);
        return Of(size, high, Unit(prng));
    }

    private static uint Unit(Sfc32 prng) => (uint)(prng.Next() * OneDraw);
}
