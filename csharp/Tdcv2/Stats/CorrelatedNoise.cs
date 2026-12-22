using System.Threading;

namespace Tdcv2.Stats;

/// <summary>
/// Noise that remembers — a first-order autoregression any row of which can be computed on its
/// own.
/// </summary>
/// <remarks>
/// <para>
/// <c>noise_correlation="ρ"</c> promises that a row and the row h later correlate at exactly ρ^h,
/// for every h and every ρ in (−1, 1), and that each row has the spread <c>noise=</c> names. The
/// textbook way is a recurrence, <c>e(t) = ρ·e(t−1) + √(1−ρ²)·z(t)</c>, and a seekable engine
/// cannot run one: row 900,000 would have to replay 900,000 rows. Cutting its memory off after 64
/// rows is not a way out — at ρ = 0.999 the weight of the 64th row back is still 0.94, and rows 32
/// apart came out correlated at 0.50 instead of 0.97.
/// </para>
/// <para>
/// The process is Markov: given the values at two rows, everything between them is independent of
/// everything outside. So it is built from the ends inwards. The rows are cut into blocks of B, a
/// power of two so large that ρ^B is below the last bit of a double; rows a whole block apart are
/// independent as far as any double can tell, so each block boundary simply takes its own draw.
/// Inside a block, the row halfway between two known ones is
/// </para>
/// <code>
/// e(mid) = a·(e(left) + e(right)) + s·z(mid)
/// a = r/(1 + r²),   s = √((1 − r²)/(1 + r²)),   r = ρ^(half the distance)
/// </code>
/// <para>
/// which is the exact distribution of the middle given the ends. Halving again and again reaches
/// any row in log₂B steps — 16 for ρ = 0.999. Every row spends its own one draw, keyed by its own
/// number, so a value depends on the seed, the column, the row and ρ, and on nothing else.
/// </para>
/// <para>
/// Every line mirrors <c>typescript/src/generators/correlated-noise.ts</c> in the same order.
/// </para>
/// </remarks>
public sealed class CorrelatedNoise
{
    /// <summary>ρ^B below this is nothing: half the last bit of 1.</summary>
    private const double NoCorrelation = 1.1102230246251565e-16;

    /// <summary>The deepest halving, a block of 2^40 rows.</summary>
    /// <remarks>
    /// Reached only by a ρ within 3e-11 of ±1, which is still correlated with itself a trillion
    /// rows later. Such a run is one block long, so the far end is drawn GIVEN the near one, and
    /// the promise holds there as well.
    /// </remarks>
    private const int Deepest = 40;

    /// <summary>What halving a stretch of <c>2 * Half</c> rows takes.</summary>
    private readonly record struct Halving(long Half, double Pull, double Spread);

    private readonly Func<long, double> _draw;
    private readonly Halving[] _steps;
    private readonly long _block;
    private readonly double _endsPull;
    private readonly double _endsSpread;

    /// <summary>The walk nobody is using right now. A second thread reading the same column
    /// starts its own.</summary>
    private Walk? _idle;

    /// <param name="rho">The declared correlation, in (−1, 1).</param>
    /// <param name="draw">A row's own standard normal.</param>
    public CorrelatedNoise(double rho, Func<long, double> draw)
    {
        _draw = draw;
        // r = ρ^h and 1 − r² for h = 1, 2, 4, …, by squaring. The second is carried on its own:
        // next to ρ = 1 the subtraction would have no digits left to give.
        var found = new List<Halving>();
        double r = rho;
        double gap = 1 - Math.Abs(rho);
        long size = 1;
        while (Math.Abs(r) > NoCorrelation && found.Count < Deepest)
        {
            double squared = r * r;
            double gapSquared = gap * (2 - gap);
            found.Add(new Halving(
                size, r / (1 + squared), Math.Sqrt(gapSquared / (1 + squared))));
            r = squared;
            gap = gapSquared;
            size *= 2;
        }

        found.Reverse();
        _steps = found.ToArray();
        _block = size;
        // The ends of a block are independent, unless ρ is too close to 1 for one.
        _endsPull = Math.Abs(r) > NoCorrelation ? r : 0;
        _endsSpread = Math.Sqrt(gap * (2 - gap));
    }

    /// <summary>The noise of one row.</summary>
    public double At(long row)
    {
        if (_steps.Length == 0)
        {
            return _draw(row);
        }

        Walk walk = Interlocked.Exchange(ref _idle, null) ?? new Walk(this);
        double value = walk.To(row);
        Volatile.Write(ref _idle, walk);
        return value;
    }

    /// <summary>
    /// The last path down a block. Walking forward then costs one draw a row however strong the
    /// correlation; a jump costs log₂B of them and cannot give a different number.
    /// </summary>
    private sealed class Walk
    {
        private readonly CorrelatedNoise _of;
        private readonly long[] _pathRow;
        private readonly double[] _pathValue;
        private long _start = -1;
        private double _first;
        private double _last;

        internal Walk(CorrelatedNoise of)
        {
            _of = of;
            _pathRow = new long[of._steps.Length];
            Array.Fill(_pathRow, -1);
            _pathValue = new double[of._steps.Length];
        }

        internal double To(long row)
        {
            long at = row - (row % _of._block);
            if (at != _start)
            {
                _first = _start >= 0 && at == _start + _of._block ? _last : _of._draw(at);
                double far = _of._draw(at + _of._block);
                _last = _of._endsPull == 0
                    ? far
                    : (_of._endsPull * _first) + (_of._endsSpread * far);
                _start = at;
            }

            if (row == at)
            {
                return _first;
            }

            double left = _first;
            double right = _last;
            long leftRow = at;
            for (int level = 0; level < _of._steps.Length; level++)
            {
                Halving step = _of._steps[level];
                long middle = leftRow + step.Half;
                if (_pathRow[level] != middle)
                {
                    _pathValue[level] =
                        (step.Pull * (left + right)) + (step.Spread * _of._draw(middle));
                    _pathRow[level] = middle;
                }

                double value = _pathValue[level];
                if (row == middle)
                {
                    return value;
                }

                if (row < middle)
                {
                    right = value;
                }
                else
                {
                    left = value;
                    leftRow = middle;
                }
            }

            return left;
        }
    }
}
