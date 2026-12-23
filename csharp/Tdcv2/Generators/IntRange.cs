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
/// <para>So the offset is drawn on its own (<see cref="Offsets"/>) and added to an integer.</para>
/// </remarks>
internal sealed class IntRange
{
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
        if (_total <= long.MaxValue && _spans.All(s => s.Min >= long.MinValue && s.Max <= long.MaxValue))
        {
            _mins = _spans.Select(s => (long)s.Min).ToArray();
            _sizes = _spans.Select(s => (long)s.Size).ToArray();
        }
    }

    internal static IntRange Of(long min, long max) => new(new[] { new Span(min, max) });

    /// <summary>One number of the set, as text.</summary>
    internal string Draw(Sfc32 prng)
    {
        if (_mins is not null && _sizes is not null)
        {
            long at = Offsets.Draw(prng, (long)_total);
            for (int i = 0; i < _mins.Length; i++)
            {
                if (at < _sizes[i])
                {
                    return (_mins[i] + at).ToString(CultureInfo.InvariantCulture);
                }

                at -= _sizes[i];
            }

            return "0"; // an empty set is refused before anything is drawn from it
        }

        BigInteger k = Offsets.Draw(prng, _total);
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
