using Tdcv2.Format;
using System.Globalization;
using Tdcv2.Distribution;
using Tdcv2.Engine;
using Tdcv2.Model;
using Tdcv2.Prng;

namespace Tdcv2.Generators;

/// <summary>
/// <c>repeat="N"</c> or <c>repeat="A..B"</c> — several values in one cell instead of one.
/// </summary>
/// <remarks>
/// <para>
/// A customer with three orders, a post with a handful of tags. The values are joined by
/// <c>separator</c> in text output, and <c>each=</c> on a line walks them.
/// </para>
/// <para>
/// The whole difficulty is that a row has to be computable without computing the rows before it. A
/// variable number of values would mean a variable number of draws, which breaks that. The way out
/// is to decide the <b>lengths first</b>, dealt from a deck: every window of the lengths deck then
/// holds a known number of value slots, so nothing is generated and discarded, and a row's slice
/// starts where the rows above it end: whole windows are added up in one step, and only the row's
/// own window is walked (see <see cref="DealOf"/>).
/// </para>
/// <para>
/// Deciding lengths first also keeps <c>percent=</c> exact. The obvious alternative — give every row
/// <c>max</c> slots and throw away the extras — spends quota on the discarded slots, and a declared
/// 50/50 split quietly stops coming out 50/50.
/// </para>
/// </remarks>
public static class Repeat
{
    /// <summary>A ceiling, so one careless attribute cannot make a run a thousand times slower.</summary>
    public const int MaxRepeat = 64;

    public const string DefaultSeparator = ",";

    /// <summary>Bounded retries before a <c>distinct</c> draw admits it cannot find a fresh value.</summary>
    public const int DistinctMaxTries = 64;

    /// <param name="Distinct">
    /// <c>distinct=</c>: the row's values are drawn WITHOUT replacement.
    /// <para>
    /// This changes the regime the column is built in, which is why <c>percent</c> is refused
    /// beside it. Ordinarily a listed column deals its values from a deck, exact in every window;
    /// under <c>distinct</c> it draws per row instead, because holding an exact share AND a
    /// per-row guarantee at once costs either streaming or the randomness of the sample. Frequencies stay approximate, rows stay independent.
    /// </para>
    /// </param>
    /// <param name="Lengths">
    /// <c>lengths=</c>: the share of rows that get each possible length, <c>Min</c> first.
    /// <para>
    /// Without it every length is equally likely, and exactly so — the lengths are dealt from a
    /// deck, which is the wrong shape for every real one-to-many relationship. The
    /// shares live HERE, in the spec, rather than in a per-row draw: a per-row count would make a
    /// row's draws depend on the rows before it.
    /// </para>
    /// </param>
    public readonly record struct Spec(
        int Min, int Max, string Separator, string? Accumulate, bool Distinct,
        double[]? Lengths = null);

    /// <summary><c>null</c> when the generator has no <c>repeat</c>, which is the ordinary case.</summary>
    public static Spec? Parse(IReadOnlyDictionary<string, string> attrs)
    {
        string? raw = attrs.GetValueOrDefault("repeat");
        if (Whitespace.IsBlank(raw))
        {
            return null;
        }

        string text = raw.Trimmed();
        int dots = text.IndexOf("..", StringComparison.Ordinal);
        string minText = dots < 0 ? text : text[..dots].Trimmed();
        string maxText = dots < 0 ? text : text[(dots + 2)..].Trimmed();

        int min = Whole(minText, raw, "minimum");
        int max = Whole(maxText, raw, "maximum");
        if (min < 0)
        {
            throw new ArgumentException($"repeat: minimum of \"{raw}\" must not be negative");
        }

        if (max < min)
        {
            throw new ArgumentException($"repeat: \"{raw}\" has its maximum below its minimum");
        }

        if (max > MaxRepeat)
        {
            throw new ArgumentException(
                $"repeat: maximum of \"{raw}\" must not exceed {MaxRepeat}");
        }

        return new Spec(
            min,
            max,
            attrs.GetValueOrDefault("separator", DefaultSeparator),
            Accumulate.Read(attrs),
            ReadDistinct(attrs),
            ParseLengths(attrs.GetValueOrDefault("lengths"), min, max));
    }

    /// <summary><c>lengths="40,25,15,10,7,3"</c> — one share per possible length, <c>min</c> first.</summary>
    /// <remarks>
    /// One share per length and a sum of 100, both refused rather than repaired: a fan-out
    /// written with five shares for six lengths is a config whose author is thinking of a
    /// different range, and quietly filling the sixth in would hide that.
    /// </remarks>
    public static double[]? ParseLengths(string? raw, int min, int max)
    {
        string text = (raw ?? "").Trimmed();
        if (text.Length == 0)
        {
            return null;
        }

        string[] parts = text.Split(',')
            .Select(p => p.Trimmed())
            .Where(p => p.Length > 0)
            .ToArray();
        int groups = Math.Max(1, max - min + 1);
        if (parts.Length != groups)
        {
            throw new ArgumentException(
                $"lengths: {parts.Length} share(s) for {groups} possible length(s) — "
                + $"repeat=\"{min}..{max}\" can produce {min} to {max} values, so it needs one "
                + "share for each");
        }

        var values = new double[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!double.TryParse(
                    parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
                || double.IsNaN(v) || double.IsInfinity(v) || v < 0)
            {
                throw new ArgumentException(
                    $"lengths: share for length {min + i} is not a number >= 0");
            }

            values[i] = v;
        }

        double total = values.Sum();
        if (Math.Abs(total - 100.0) > 1e-9)
        {
            throw new ArgumentException(
                "lengths: shares sum to "
                + Stats.Numbers.ToText(total) + ", expected 100");
        }

        return values;
    }

    /// <summary>The same attributes without <c>repeat</c>, for building one element at a time.</summary>
    public static IReadOnlyDictionary<string, string> Without(
        IReadOnlyDictionary<string, string> attrs)
    {
        var result = new Dictionary<string, string>(attrs, StringComparer.Ordinal);
        result.Remove("repeat");
        return result;
    }

    /// <summary>
    /// How many values each row of a repeating column keeps, and where they start.
    /// </summary>
    internal interface ILengths
    {
        /// <summary>
        /// How many values the row numbered <paramref name="p"/> keeps, and its first value slot.
        /// </summary>
        (int Keep, long Start) At(long p);

        /// <summary>How many values it keeps, for a reader that has no use for the slots.</summary>
        int KeepAt(long p);
    }

    /// <summary>
    /// Lengths first, then filling — the deal that makes a VARIABLE repeat keep exact percentages.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The naive way gives every row <c>max</c> slots and throws away the ones past its length;
    /// the discarded slots already consumed values, so the declared split stops coming out exact.
    /// Dealing the lengths first removes the waste: the lengths deck (stream <c>#replen</c>) gives
    /// every window of <c>W</c> rows exactly <c>q_j</c> rows of length <c>min + j</c>, so the
    /// window holds a known <c>Σ q_j · (min + j)</c> value slots, and the values deck is dealt over
    /// those slots.
    /// </para>
    /// <para>
    /// A row takes the slots right after the ones the rows above it took, so the values read down
    /// the file are the deck's cards in order, and every hundred of them holds each share exactly.
    /// Where a row's slots start is therefore a count of the values above it: whole windows add a
    /// known number each, and the row's own window is counted by a <see cref="Tally"/>. It reads
    /// nothing below the row, so it is the same in a run of any length.
    /// </para>
    /// </remarks>
    internal sealed class Deal : ILengths
    {
        private readonly int min;
        private readonly Tally slots;

        internal Deal(int min, Deck lengths)
        {
            this.min = min;
            var steps = new int[lengths.Q.Length];
            for (int j = 0; j < steps.Length; j++)
            {
                steps[j] = min + j;
            }

            this.slots = Tally.OfDeck(lengths, 1, new int[steps.Length], steps);
        }

        /// <summary>
        /// How many values the row numbered <paramref name="p"/> keeps, and its first value slot.
        /// </summary>
        public (int Keep, long Start) At(long p) => (this.KeepAt(p), this.slots.Before(p));

        /// <summary>How many values it keeps, for a reader that has no use for the slots.</summary>
        public int KeepAt(long p) => this.min + this.slots.Card(p);
    }

    /// <summary>The lengths deck of a repeat, keyed by <c>{streamId}#replen</c>, and the slot arithmetic over it.</summary>
    /// <remarks>
    /// <c>lengths=</c> is read as weights by the decimal rule; without it every length weighs the
    /// same.
    /// </remarks>
    internal static Deal DealOf(Spec spec, string seed, string streamId) =>
        new(spec.Min, Deck.Of(LengthWeights(spec), Permute.Key(seed, $"{streamId}#replen")));

    /// <summary>
    /// The shares of the lengths of a repeat, the shortest first, as a deck's integer weights.
    /// </summary>
    internal static double[] LengthWeights(Spec spec) =>
        spec.Lengths is { } lengths
            ? Deck.DecimalWeights(lengths)
            : Deck.EqualWeights(spec.Max - spec.Min + 1);

    /// <summary>
    /// A cell back into its elements — a literal split, since a separator is data.
    /// </summary>
    /// <remarks>
    /// An empty cell is an EMPTY LIST, not a list holding one blank. A list joined with nothing is
    /// cut into its characters, no other seam being left: whole CODE POINTS, the unit <c>len</c>
    /// counts and <c>split(X, '')</c> cuts by. .NET's own <c>Split("")</c> does not cut at all.
    /// </remarks>
    public static IReadOnlyList<string> Split(string? cell, string separator) =>
        string.IsNullOrEmpty(cell) ? Array.Empty<string>()
        : separator.Length == 0 ? CodePoints(cell)
        : cell.Split(separator);

    private static IReadOnlyList<string> CodePoints(string text)
    {
        var points = new List<string>(text.Length);
        for (int i = 0; i < text.Length; i += points[^1].Length)
        {
            points.Add(text.Substring(i, char.IsSurrogatePair(text, i) ? 2 : 1));
        }

        return points;
    }

    /// <summary>
    /// The key for one element: card <paramref name="card"/> (1-based), position
    /// <paramref name="position"/> (1-based).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each card owns a block of <paramref name="stride"/> keys and each list owns a lane inside it.
    /// Both parts are needed — a config with two repeating sequences writes both into the same child
    /// table, and one shared counter would make their keys collide.
    /// </para>
    /// <para>
    /// Derived from the card index alone, so a row still resolves without knowing anything about the
    /// rows before it. That leaves gaps when a card holds fewer elements than its list allows, which
    /// is the deliberate trade: keys that increase down the file read better in a dump than gapless
    /// keys that jump around.
    /// </para>
    /// </remarks>
    public static long ItemKey(int card, int position, int lane, int stride) =>
        ((long)(card - 1) * stride) + lane + position;

    /// <summary>
    /// The last step every repeat list goes through: accumulate, then join.
    ///
    /// One method rather than three copies because there are three places a list becomes
    /// a cell — one in the in-memory engine and two in the streaming one — and a running
    /// total that appeared on one engine and not the other is the failure this shape
    /// prevents.
    /// </summary>
    public static string Join(IReadOnlyList<string> parts, Spec spec)
    {
        IReadOnlyList<string> running =
            spec.Accumulate is null ? parts : Accumulate.Apply(parts, spec.Accumulate);
        return string.Join(spec.Separator, running);
    }

    private static int Whole(string text, string raw, string label) =>
        int.TryParse(text, out int value)
            ? value
            : throw new ArgumentException(
                $"repeat: {label} of \"{raw}\" must be a whole number");

    /// <summary><c>distinct="true"</c>. Anything but the two words is refused by the validator.</summary>
    public static bool ReadDistinct(IReadOnlyDictionary<string, string> attrs) =>
        attrs.GetValueOrDefault("distinct", "").Trimmed() == "true";

    /// <summary>Draw <paramref name="keep"/> DIFFERENT values from a weighted list.</summary>
    /// <remarks>
    /// <para>
    /// Weights survive — a frequent name is still likelier to be picked first — but the exact
    /// share does not, which is the documented price of <c>distinct</c> and the reason
    /// <c>percent</c> may not appear beside it.
    /// </para>
    /// <para>
    /// Running out throws rather than returning a short list: a cell quietly shorter than
    /// <c>repeat</c> asked for is the silent-and-wrong outcome the feature exists to prevent.
    /// </para>
    /// </remarks>
    public static List<string> DrawDistinct(
        IReadOnlyList<string> values,
        IReadOnlyList<double> weights,
        int keep,
        Func<double> nextUniform,
        string describePool)
    {
        if (keep > values.Count)
        {
            throw new ArgumentException(
                $"repeat with distinct=\"true\" asks for {keep} different values, but "
                    + $"{describePool} holds only {values.Count}");
        }

        // Weighted draw without replacement: pick against the remaining weight, then swap the
        // winner out with the last live candidate. What remains is a pure function of the picks
        // already made, so the draw stays deterministic.
        var pool = new List<string>(values);
        var w = new double[values.Count];
        for (var i = 0; i < w.Length; i++)
        {
            w[i] = weights != null && weights.Count == values.Count ? weights[i] : 1.0;
        }

        var total = 0.0;
        foreach (var x in w)
        {
            if (x > 0)
            {
                total += x;
            }
        }

        var outp = new List<string>(keep);
        for (var picked = 0; picked < keep; picked++)
        {
            var size = pool.Count - picked;
            var index = size - 1;
            if (total > 0)
            {
                var target = nextUniform() * total;
                for (var i = 0; i < size; i++)
                {
                    target -= Math.Max(0, w[i]);
                    if (target < 0)
                    {
                        index = i;
                        break;
                    }
                }
            }
            else
            {
                index = Math.Min(size - 1, (int)(nextUniform() * size));
            }

            var chosen = pool[index];
            outp.Add(chosen);
            total -= Math.Max(0, w[index]);
            var last = size - 1;
            pool[index] = pool[last];
            w[index] = w[last];
            pool[last] = chosen;
        }

        return outp;
    }

    /// <summary>Ask <paramref name="draw"/> for a value that is not already in <paramref name="seen"/>.</summary>
    /// <remarks>
    /// <para>
    /// A drawn generator has no pool to draw down, so <c>distinct</c> is rejection sampling.
    /// <paramref name="draw"/> receives the sub-stream suffix: empty for the first attempt (so a
    /// config WITHOUT <c>distinct</c> reads the very same stream), then <c>r1</c>, <c>r2</c> and
    /// so on. An element <c>missing=</c> blanked is not a value: it repeats freely, and is no answer
    /// to a collision.
    /// </para>
    /// <para>
    /// Exhausting the tries throws rather than returning a duplicate or a short list.
    /// <c>regex="[01]"</c> under <c>repeat="5"</c> cannot be satisfied by anything, and saying so
    /// is the entire point of the attribute.
    /// </para>
    /// </remarks>
    internal static string RedrawUntilFresh(
        IReadOnlyList<string> seen, Gen gen, Func<string, string> draw) =>
        RedrawUntilFreshAt(seen, gen, draw).Value;

    /// <summary>The same loop, reporting WHICH sub-stream won.</summary>
    /// <remarks>
    /// The anomaly flag needs this. A flag is resolved by re-running the element's draw and
    /// asking whether it spiked — and under <c>distinct</c> the value that survived may have come
    /// from <c>r3</c> rather than the first attempt. Resolving the flag on the first attempt would
    /// describe a value that was thrown away: the list would say <c>false</c> beside a number that
    /// plainly spiked, which is worse than no flag at all.
    /// </remarks>
    internal static (string Value, string Suffix) RedrawUntilFreshAt(
        IReadOnlyList<string> seen, Gen gen, Func<string, string> draw)
    {
        Func<string, bool> missed = DistinctRepair.MissingTextOf(gen);
        string first = draw("");
        if (missed(first) || !seen.Contains(first))
        {
            return (first, "");
        }

        (DrawnCell? fresh, int attempt) = DistinctRepair.RedrawFresh(
            seen.Contains, missed, DistinctMaxTries, n => new DrawnCell(draw($"r{n}"), null, null));
        if (fresh is not { } drawn)
        {
            throw new ArgumentException(
                $"repeat with distinct=\"true\" could not find {seen.Count(text => !missed(text)) + 1} "
                    + $"different values for <gen type=\"{gen.Type}\"> after {attempt} tries — the "
                    + "generator does not produce that many");
        }

        return (drawn.Value, $"r{attempt}");
    }
}
