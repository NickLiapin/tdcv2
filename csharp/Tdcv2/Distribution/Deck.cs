using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using Tdcv2.Prng;

namespace Tdcv2.Distribution;

/// <summary>
/// How every exact share is laid out over rows: a deck of cards dealt a window at a time.
/// </summary>
/// <remarks>
/// <para>
/// An exact share used to be planned over the whole run — Hamilton quotas over the row count,
/// then a keyed permutation of the same count deciding which row got which slot. Both halves read
/// the count, so growing the run moved every row, and a 10,000-row sample was not the head of the
/// 10,000,000-row run with the same seed.
/// </para>
/// <para>
/// A deck reads nothing about the run. It is a fixed multiset of <c>W</c> cards — the window —
/// holding each value exactly <c>q_v</c> times, dealt in a fresh keyed order every <c>W</c> rows:
/// row <c>idx</c> reads window <c>w = idx / W</c> at position <c>idx mod W</c>, and gets the card
/// <see cref="EvenDeal"/> deals there. A row's value is therefore a function of the weights, the
/// seed, the stream and its own index, so every run is the prefix of every longer one.
/// </para>
/// <para>
/// A share is exact in every FULL window — at 100, 1,000, 10,000 rows for whole-number percents.
/// The last partial one is the head of a full window, and a window is dealt evenly: shares in 10%
/// are exact at every ten rows, shares in 5% at every twenty, a plain list of three at every
/// thirty, any other share within a row or two.
/// </para>
/// <para>
/// The arithmetic is shared with the other four implementations and pinned in
/// <c>fixtures/cross-language/deck-vectors.json</c>: integer weights reduced by their gcd, a sum
/// past 2^30 rescaled to exactly 2^30 seats, and a window of <c>lcm(S, 10)</c> for
/// <c>S ≤ 100</c> and <c>S</c> otherwise, so whole-number percents are exact at every hundred rows.
/// </para>
/// </remarks>
internal sealed class Deck
{
    /// <summary>The most seats a deck may have; a heavier one is rescaled to exactly this many.</summary>
    private static readonly BigInteger MaxSeats = BigInteger.One << 30;

    /// <summary>Exact powers of ten for the decimal reading of typed shares.</summary>
    /// <remarks>
    /// A table rather than <c>Math.Pow</c>, because the reading has to scale by the very same double
    /// the reference does, and a table leaves no room for a library to round differently.
    /// </remarks>
    private static readonly double[] PowersOfTen =
    {
        1d, 10d, 100d, 1000d, 10000d, 100000d, 1000000d, 10000000d, 100000000d, 1000000000d,
    };

    /// <summary>Shapes by the weights array they were computed from.</summary>
    /// <remarks>
    /// A pack's weights are one array for the life of a run, and a one-row build would otherwise
    /// redo the arithmetic over every value of a 160,000-line surname list on every row. Keyed by
    /// reference, as the reference keys its cache, so a fresh array is simply worked out again.
    /// </remarks>
    private static readonly ConditionalWeakTable<double[], Shape> Shapes = new();

    private static readonly ConcurrentDictionary<int, double[]> EqualOf = new();

    /// <summary>
    /// The card of a row, when the deck is dealt together with others (<see cref="JointDeal"/>).
    /// </summary>
    private readonly Func<long, int>? _dealt;

    private Deck(
        int[] a, int s, int w, int[] q, int[] lo, int[] hi, EvenDeal? even, int key,
        Func<long, int>? dealt = null)
    {
        _dealt = dealt;
        A = a;
        S = s;
        W = w;
        Q = q;
        Lo = lo;
        Hi = hi;
        Even = even;
        Key = key;
    }

    /// <summary>The weights, reduced by their gcd (and rescaled when they were too heavy).</summary>
    internal int[] A { get; }

    /// <summary>The sum of <see cref="A"/>.</summary>
    internal int S { get; }

    /// <summary>Rows per window.</summary>
    internal int W { get; }

    /// <summary>How many cards of each value one window holds.</summary>
    internal int[] Q { get; }

    /// <summary>Value <c>v</c> owns the window's slots <c>[Lo[v], Hi[v])</c>.</summary>
    internal int[] Lo { get; }

    internal int[] Hi { get; }

    /// <summary>How the window is dealt evenly from its first row on.</summary>
    /// <remarks>
    /// Null for a list of more than a hundred equal values: it has no share to keep, so it is
    /// shuffled whole.
    /// </remarks>
    internal EvenDeal? Even { get; }

    /// <summary>The key the deck is dealt with — <c>Permute.Key(seed, streamId)</c> as raw bits.</summary>
    internal int Key { get; }

    /// <summary>A deck's fixed shape: everything but the key.</summary>
    internal sealed record Shape(int[] A, int S, int W, int[] Q, int[] Lo, int[] Hi, EvenDeal? Even);

    /// <summary>The fixed shape for these weights. Throws when no weight is positive.</summary>
    internal static Shape ShapeOf(double[] weights) =>
        Shapes.GetValue(weights, ComputeShape);

    /// <summary>A deck over these weights, dealt with <paramref name="key"/>.</summary>
    internal static Deck Of(double[] weights, int key)
    {
        Shape shape = ShapeOf(weights);
        return new Deck(shape.A, shape.S, shape.W, shape.Q, shape.Lo, shape.Hi, shape.Even, key);
    }

    /// <summary>
    /// This deck with its cards given out by <paramref name="dealt"/>, <paramref name="times"/>
    /// windows being one.
    /// </summary>
    internal Deck DealtAs(int times, Func<long, int> dealt) =>
        new(
            A, S, W * times, times == 1 ? Q : Array.ConvertAll(Q, cards => cards * times), Lo, Hi,
            Even, Key, dealt);

    /// <summary>
    /// A deck dealt ONCE over a whole population of <paramref name="n"/> rows — the layout of a
    /// column that takes part in a <c>uniq</c>.
    /// </summary>
    /// <remarks>
    /// <c>uniq</c> is the one place a run looks at itself whole: it rearranges rows by finding the
    /// tuples that repeat across the entire run. Its columns keep the guarantee they had before
    /// decks — every share exact over the run — which is what lets a small group fill at all. So
    /// the window is the population, the counts are Hamilton quotas of <c>n</c> under the
    /// <c>{seed}|{streamId}|pct</c> stream they always used, and row <c>o</c> holds the card
    /// <c>permute(o, n, windowKey(key, 0))</c>. Such a column reads <c>n</c>, so it is NOT the
    /// prefix of a longer run: the exception uniq has always been.
    /// </remarks>
    internal static Deck ForWholeRun(int n, double[] weights, string seed, string streamId)
    {
        Shape shape = ShapeOf(weights);
        var percents = new double[shape.A.Length];
        for (int i = 0; i < percents.Length; i++)
        {
            percents[i] = (double)shape.A[i] * 100 / shape.S;
        }

        int[] q = Hamilton.CountsPerValue(
            n, percents, Prng.Prng.Create($"{seed}|{streamId}|pct"));
        var lo = new int[q.Length];
        var hi = new int[q.Length];
        int acc = 0;
        for (int i = 0; i < q.Length; i++)
        {
            lo[i] = acc;
            acc += q[i];
            hi[i] = acc;
        }

        return new Deck(shape.A, shape.S, n, q, lo, hi, null, Permute.Key(seed, streamId));
    }

    /// <summary>The slot of its window that row <paramref name="idx"/> is dealt.</summary>
    internal int SlotAt(long idx)
    {
        uint key = unchecked((uint)Key);
        if (Even is not null)
        {
            return Even.SlotAt(idx, key);
        }

        long w = idx / W;
        return Permute.Apply((int)(idx - (w * W)), W, unchecked((int)EvenDeal.WindowKey(key, w)));
    }

    /// <summary>The value row <paramref name="idx"/> is dealt.</summary>
    internal int CategoryAt(long idx) => _dealt is null ? ValueOfSlot(SlotAt(idx)) : _dealt(idx);

    /// <summary>
    /// One weight per value — a plain list, where every value is as likely as any other.
    /// </summary>
    /// <remarks>
    /// The same array for the same length, so a plain list's shape is worked out once per run
    /// rather than once per row of every one-row build that deals from it. Callers never write to
    /// it.
    /// </remarks>
    internal static double[] EqualWeights(int n) =>
        EqualOf.GetOrAdd(n, count =>
        {
            var weights = new double[count];
            Array.Fill(weights, 1d);
            return weights;
        });

    /// <summary>
    /// Numbers as integer weights, by one common decimal scale: <c>0.5, 1.25</c> → <c>50, 125</c>.
    /// </summary>
    /// <remarks>For a weight column read from a file, and an advanced_regex weighted choice.</remarks>
    internal static double[] DecimalWeights(IReadOnlyList<double> values)
    {
        double scale = PowersOfTen[DecimalScale(values)];
        var weights = new double[values.Count];
        for (int i = 0; i < weights.Length; i++)
        {
            weights[i] = RoundHalfUp(values[i] * scale);
        }

        return weights;
    }

    /// <summary>A percent mask as integer weights, one per value.</summary>
    /// <remarks>
    /// The typed parts are read by <see cref="DecimalWeights"/>'s rule. The parts left empty share
    /// what the typed ones leave of 100: each gets that remainder <c>R</c> while every typed part is
    /// multiplied by the number of empty ones, <c>E</c> — so the shares come out exactly as
    /// <see cref="PercentMask.Expand"/> states them, <c>R / E</c> per empty part, with no division.
    /// The mask is validated first, by the very function that reads it as shares, so a bad mask
    /// fails with the same message wherever it is written.
    /// </remarks>
    internal static double[] MaskWeights(string mask, int valueCount)
    {
        PercentMask.Expand(mask, valueCount);
        IReadOnlyList<string> parts = PercentMask.Normalize(mask, valueCount);
        var typed = new List<double>();
        foreach (string part in parts)
        {
            if (part.Length > 0)
            {
                typed.Add(double.Parse(part, NumberStyles.Float, CultureInfo.InvariantCulture));
            }
        }

        double scale = PowersOfTen[DecimalScale(typed)];
        var ints = new double?[parts.Count];
        int empties = 0;
        double typedSum = 0;
        for (int i = 0; i < parts.Count; i++)
        {
            if (parts[i].Length == 0)
            {
                empties++;
                continue;
            }

            double weight = RoundHalfUp(
                double.Parse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture) * scale);
            ints[i] = weight;
            typedSum += weight;
        }

        var weights = new double[parts.Count];
        double remainder = Math.Max(0, (100 * scale) - typedSum);
        for (int i = 0; i < weights.Length; i++)
        {
            weights[i] = ints[i] is double typedWeight
                ? (empties == 0 ? typedWeight : typedWeight * empties)
                : remainder;
        }

        return weights;
    }

    /// <summary><c>percent=</c> as deck weights when it is written, equal weights when it is not.</summary>
    internal static double[] PercentWeights(string? percentAttr, int valueCount) =>
        percentAttr is not null && percentAttr.Trimmed().Length > 0
            ? MaskWeights(percentAttr, valueCount)
            : EqualWeights(valueCount);

    /// <summary>The value whose slots hold <paramref name="slot"/> — never a value with no cards.</summary>
    private int ValueOfSlot(int slot)
    {
        int lo = 0;
        int hi = Hi.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (slot < Hi[mid])
            {
                hi = mid;
            }
            else
            {
                lo = mid + 1;
            }
        }

        return lo;
    }

    private static Shape ComputeShape(double[] weights)
    {
        var big = new BigInteger[weights.Length];
        for (int i = 0; i < weights.Length; i++)
        {
            double w = weights[i];
            if (double.IsNaN(w) || double.IsInfinity(w) || w < 0 || w != Math.Floor(w))
            {
                throw new ArgumentException(
                    $"deck: weight {w.ToString(CultureInfo.InvariantCulture)} is not a non-negative whole number");
            }

            big[i] = new BigInteger(w);
        }

        BigInteger g = GcdAll(big);
        if (g.IsZero)
        {
            throw new ArgumentException("deck: every weight is zero, so there is nothing to deal");
        }

        BigInteger sum = Reduce(big, g);
        if (sum > MaxSeats)
        {
            big = Rescale(big, sum);
            sum = Reduce(big, GcdAll(big));
        }

        var a = new int[big.Length];
        for (int i = 0; i < a.Length; i++)
        {
            a[i] = (int)big[i];
        }

        int s = (int)sum;

        // Rows are dealt by tens, so a light deck takes a whole number of tens. Whole-number
        // percents reduce to a sum dividing 100, and then the window divides 100 too: they are
        // exact at every hundred. A heavier deck is its own window.
        int window = s <= 100 ? s * 10 / (int)BigInteger.GreatestCommonDivisor(s, 10) : s;
        int per = window / s;
        var q = new int[a.Length];
        var lo = new int[a.Length];
        var hi = new int[a.Length];
        int acc = 0;
        for (int i = 0; i < a.Length; i++)
        {
            q[i] = a[i] * per;
            lo[i] = acc;
            acc += q[i];
            hi[i] = acc;
        }

        EvenDeal? even = s <= 100 || Array.Exists(q, cards => cards > 1) ? new EvenDeal(window) : null;
        return new Shape(a, s, window, q, lo, hi, even);
    }

    /// <summary>Divide every weight by <paramref name="g"/> in place and return the new sum.</summary>
    private static BigInteger Reduce(BigInteger[] values, BigInteger g)
    {
        BigInteger sum = BigInteger.Zero;
        for (int i = 0; i < values.Length; i++)
        {
            values[i] /= g;
            sum += values[i];
        }

        return sum;
    }

    /// <summary>
    /// Exactly 2^30 seats in proportion to the weights: the whole part of each share first, then
    /// one more seat to each of the largest remainders, ties to the lowest index.
    /// </summary>
    /// <remarks>Integer arithmetic throughout, so every implementation seats the same.</remarks>
    private static BigInteger[] Rescale(BigInteger[] weights, BigInteger sum)
    {
        var seats = new BigInteger[weights.Length];
        var remainders = new BigInteger[weights.Length];
        BigInteger leftover = MaxSeats;
        for (int i = 0; i < weights.Length; i++)
        {
            seats[i] = BigInteger.DivRem(weights[i] * MaxSeats, sum, out remainders[i]);
            leftover -= seats[i];
        }

        int[] order = Enumerable.Range(0, weights.Length).ToArray();
        Array.Sort(order, (x, y) =>
        {
            int byRemainder = remainders[y].CompareTo(remainders[x]);
            return byRemainder != 0 ? byRemainder : x.CompareTo(y);
        });
        foreach (int i in order)
        {
            if (leftover.IsZero)
            {
                break;
            }

            seats[i] += BigInteger.One;
            leftover -= BigInteger.One;
        }

        return seats;
    }

    private static BigInteger GcdAll(BigInteger[] values)
    {
        BigInteger g = BigInteger.Zero;
        foreach (BigInteger v in values)
        {
            if (!v.IsZero)
            {
                g = BigInteger.GreatestCommonDivisor(v, g);
            }
        }

        return g;
    }

    /// <summary>
    /// The smallest <c>d</c> in 0…9 for which every number, scaled by <c>10^d</c>, is a whole
    /// number to within a relative 1e-9 — 9 when none is.
    /// </summary>
    /// <remarks>
    /// Float operations only, and <c>10^d</c> is an exact double, so every implementation lands on
    /// the same <c>d</c>.
    /// </remarks>
    private static int DecimalScale(IReadOnlyList<double> values)
    {
        for (int d = 0; d <= 9; d++)
        {
            double scale = PowersOfTen[d];
            bool whole = true;
            foreach (double x in values)
            {
                double y = x * scale;
                if (!(Math.Abs(y - RoundHalfUp(y)) <= 1e-9 * Math.Max(1, y)))
                {
                    whole = false;
                    break;
                }
            }

            if (whole)
            {
                return d;
            }
        }

        return 9;
    }

    /// <summary>
    /// Round to the nearest whole number, halves toward positive infinity — JavaScript's
    /// <c>Math.round</c>, which the reference uses.
    /// </summary>
    /// <remarks>
    /// <c>Math.Round</c> rounds halves to even, and <c>Math.Floor(y + 0.5)</c> is wrong for the
    /// double just below one half, so neither gives the same weight on every input.
    /// </remarks>
    private static double RoundHalfUp(double y)
    {
        double floor = Math.Floor(y);
        return y - floor >= 0.5 ? floor + 1 : floor;
    }
}
