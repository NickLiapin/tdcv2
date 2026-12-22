using System.Globalization;
using System.Numerics;
using Tdcv2.Prng;

namespace Tdcv2.Generators;

/// <summary>
/// Whole numbers drawn from ranges — exact over the whole signed 64-bit domain.
/// </summary>
/// <remarks>
/// <para>Drawing with doubles, <c>floor(u * (max + 1 - min) + min)</c>, skips integers above 2^53
/// and rounds the sum below it: a narrow range high up (<c>10000000000..10000000099</c>) could
/// round up onto the number after its last.</para>
/// <para>So the offset is drawn on its own and added to an integer. While the range holds no more
/// than 2^53 numbers the offset is <c>floor(u * size)</c>, which every implementation computes in
/// one multiplication. Beyond it the draw is taken as the integer it is — <c>u</c> is always
/// <c>k / 2^32</c> — and <c>k * size / 2^32</c> is done in integers.</para>
/// </remarks>
internal sealed class IntRange
{
    private const double Two32 = 4294967296.0;
    private const long Two53 = 9007199254740992;

    /// <summary>The numbers from <c>Min</c> to <c>Max</c>, both included.</summary>
    internal readonly record struct Span(BigInteger Min, BigInteger Max)
    {
        internal BigInteger Size => Max - Min + 1;
    }

    private readonly Span[] _spans;
    private readonly BigInteger _total;

    // The same in 64-bit integers while everything fits: no BigInteger per row.
    private readonly long[]? _mins;
    private readonly long[]? _sizes;

    /// <summary>Several spans drawn from as ONE set: every number in them is as likely as any other.</summary>
    internal IntRange(IEnumerable<Span> spans)
    {
        _spans = spans.ToArray();
        _total = _spans.Aggregate(BigInteger.Zero, (sum, s) => sum + s.Size);
        if (_total <= Two53 && _spans.All(s => s.Min >= long.MinValue && s.Max <= long.MaxValue))
        {
            _mins = _spans.Select(s => (long)s.Min).ToArray();
            _sizes = _spans.Select(s => (long)s.Size).ToArray();
        }
    }

    internal static IntRange Of(long min, long max) => new(new[] { new Span(min, max) });

    /// <summary>One number of the set, from one draw, as text.</summary>
    internal string Draw(Sfc32 prng)
    {
        double u = prng.Next();
        if (_mins is not null && _sizes is not null)
        {
            long at = (long)Math.Floor(u * (long)_total);
            for (int i = 0; i < _mins.Length; i++)
            {
                if (at < _sizes[i])
                {
                    return (_mins[i] + at).ToString(CultureInfo.InvariantCulture);
                }

                at -= _sizes[i];
            }
        }

        BigInteger k = _total <= Two53
            ? new BigInteger(Math.Floor(u * (double)_total))
            : (new BigInteger(Math.Floor(u * Two32)) * _total) >> 32;
        foreach (Span span in _spans)
        {
            if (k < span.Size)
            {
                return (span.Min + k).ToString(CultureInfo.InvariantCulture);
            }

            k -= span.Size;
        }

        return "0"; // an empty set is refused before anything is drawn from it
    }
}
