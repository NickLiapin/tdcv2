using Tdcv2.Format;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using Tdcv2.Distribution;
using Tdcv2.Prng;
using Tdcv2.Stats;

namespace Tdcv2.Generators;

/// <summary>
/// <c>&lt;gen type="number"/&gt;</c> — digits, ranges and decimals.
/// </summary>
/// <remarks>
/// <para>
/// The paths ported so far are the ones the shared cases exercise: a plain width
/// (<c>length="6"</c>), one or more inclusive ranges (<c>value="1..9"</c>,
/// <c>value="[1..9],[20..30]"</c>), and decimals. Zero-padding is implied by how the bounds were
/// written, never by their magnitude — <c>00..99</c> pads and <c>0..99</c> does not.
/// </para>
/// <para>
/// <c>include=</c> and <c>exclude=</c> are interval arithmetic rather than enumeration, so
/// <c>value="1..1000000000" exclude="7"</c> stays instant instead of listing a billion numbers to
/// drop one. <c>percent=</c> apportions rows between length groups exactly, over the whole column.
/// </para>
/// </remarks>
public static class NumberGen
{
    private static readonly Regex RangePattern = Whitespace.Pattern(@"^\s*(-?[0-9]+)\s*\.\.\s*(-?[0-9]+)\s*$", RegexOptions.Compiled);
    private static readonly Regex SinglePattern = new(@"^-?[0-9]+$", RegexOptions.Compiled);
    private static readonly Regex LengthRange = Whitespace.Pattern(@"^([0-9]+)\s*-\s*([0-9]+)$", RegexOptions.Compiled);
    private static readonly Regex SingleInt = new(@"^-?[0-9]+$", RegexOptions.Compiled);

    /// <summary>
    /// An inclusive integer range; <c>Width</c> is how many DIGITS its bounds were written with when
    /// one has a leading zero — <c>007..012</c> is 3 — and 0 otherwise.
    /// </summary>
    public readonly record struct Range(long Min, long Max, int Width);

    /// <summary>One entry of <c>length="2,10-12"</c>: a fixed width, or a range of them.</summary>
    public readonly record struct LengthChoice(int Min, int Max);

    public static IReadOnlyList<string> Generate(
        IReadOnlyDictionary<string, string> attrs, int count, Sfc32 prng)
    {
        string rangeSpec = (attrs.GetValueOrDefault("value") ?? "").Trimmed();
        IReadOnlyList<Range> ranges = rangeSpec.Length == 0
            ? Array.Empty<Range>()
            : Ranges.Get(rangeSpec);

        bool hasExplicitLength = attrs.ContainsKey("length");
        IReadOnlyList<LengthChoice> lengthChoices = hasExplicitLength
            ? ParseLengthChoices(attrs["length"])
            : ranges.Count == 0
                ? new[] { new LengthChoice(1, 1) }
                : Array.Empty<LengthChoice>();

        string? firstZero = attrs.GetValueOrDefault("first_zero");
        bool allowLeadingZero = firstZero is not null
            ? bool.Parse(firstZero.Trimmed())
            : ranges.Count > 0 || !hasExplicitLength;

        string? percent = attrs.GetValueOrDefault("percent");
        if (percent is not null && lengthChoices.Count <= 1)
        {
            // Validates the mask and reports the same complaint the reference does. It cannot
            // select anything with one choice, but a mask that is wrong should still say so.
            PercentMask.Expand(percent, lengthChoices.Count);
        }

        string? include = attrs.GetValueOrDefault("include");
        string? exclude = attrs.GetValueOrDefault("exclude");
        bool hasModifiers =
            !Whitespace.IsBlank(include) || !Whitespace.IsBlank(exclude);
        IReadOnlyList<Interval>? allowed = null;
        int allowedWidth = 0;
        if (hasModifiers)
        {
            if (ranges.Count == 0)
            {
                throw new ArgumentException(
                    "number generator: include/exclude require a numeric range in \"value\", "
                    + "e.g. value=\"0..9\"");
            }

            allowed = ComputeAllowed(ranges, include, exclude);
            allowedWidth = ranges.Where(r => r.Width > 0).Select(r => r.Width).FirstOrDefault();
        }

        int decimals = ParseDecimals(attrs.GetValueOrDefault("decimals"));
        if (decimals > 0 && ranges.Count > 0 && allowed is null)
        {
            IntRange grid = DecimalGrid(ranges, decimals);
            var decimalValues = new List<string>(count);
            for (int i = 0; i < count; i++)
            {
                decimalValues.Add(Numbers.WithPoint(grid.Draw(prng), decimals));
            }

            return decimalValues;
        }

        // Every number that is left is as likely as any other: `value="0..9" exclude="3"` is
        // uniform over the nine, so the intervals are drawn from as one set.
        IntRange? left = allowed is null
            ? null
            : new IntRange(allowed.Select(iv => new IntRange.Span(iv.Min, iv.Max)));
        IntRange[] spans = left is null
            ? ranges.Select(r => IntRange.Of(r.Min, r.Max)).ToArray()
            : Array.Empty<IntRange>();
        string DrawNumber(int width)
        {
            if (left is not null)
            {
                return Padded(left.Draw(prng), width, allowedWidth);
            }

            int picked = spans.Length == 1 ? 0 : Rand.NextInt(prng, 0, spans.Length);
            return Padded(spans[picked].Draw(prng), width, ranges[picked].Width);
        }

        int[] widths = MaterializeWidths(count, lengthChoices, percent, prng);
        var result = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            int width = widths[i];
            if (ranges.Count == 0)
            {
                result.Add(DigitString(width, allowLeadingZero, prng));
                continue;
            }

            string text = DrawNumber(width);
            for (int guard = 0; !allowLeadingZero && LeadsWithZero(text) && guard < 100; guard++)
            {
                text = DrawNumber(width);
            }

            result.Add(text);
        }

        return result;
    }

    /// <summary>
    /// The length groups <c>percent=</c> apportions between, or <c>null</c> when there is no split.
    /// </summary>
    /// <remarks>
    /// Which group a row lands in is an exact quota over the whole column, so the streaming engine
    /// has to plan it rather than draw it — with one row to apportion, the largest share takes
    /// everything and an 85/15 split silently becomes 100/0.
    /// </remarks>
    public static IReadOnlyList<LengthChoice>? WeightedLengthChoices(
        IReadOnlyDictionary<string, string> attrs)
    {
        string? length = attrs.GetValueOrDefault("length");
        string? percent = attrs.GetValueOrDefault("percent");
        if (length is null || Whitespace.IsBlank(percent))
        {
            return null;
        }

        try
        {
            IReadOnlyList<LengthChoice> choices = ParseLengthChoices(length);
            return choices.Count > 1 ? choices : null;
        }
        catch (ArgumentException)
        {
            // Not a length spec this engine can split on; the ordinary path will report it.
            return null;
        }
    }

    /// <summary>
    /// What a value is TURNED INTO after it is drawn: spiked, blanked, re-spelled. A length
    /// group's column applies these once, over the column, on the keyed <c>#anom</c>/<c>#miss</c>
    /// streams.
    /// </summary>
    private static readonly HashSet<string> ValueModifiers = new(StringComparer.Ordinal)
    {
        "anomaly", "anomaly_factor", "missing", "missing_as", "missing_when", "mask", "case",
    };

    /// <summary>The same attributes with one length group pinned, for a row already assigned to it.</summary>
    /// <remarks>
    /// <c>percent</c> goes because the per-row build cannot re-run a split it has lost the context
    /// for. The modifiers go too: the column applies them to the digits this build returns, and a
    /// build that applied them as well blanked and spiked twice.
    /// </remarks>
    public static IReadOnlyDictionary<string, string> PinLength(
        IReadOnlyDictionary<string, string> attrs, LengthChoice group) =>
        WithoutModifiers(WithLength(attrs, group));

    /// <summary>The same attributes, which leave no cell blank.</summary>
    internal static IReadOnlyDictionary<string, string> WithoutMissing(
        IReadOnlyDictionary<string, string> attrs) =>
        attrs.Where(attr => attr.Key is not ("missing" or "missing_as" or "missing_when"))
            .ToDictionary(attr => attr.Key, attr => attr.Value, StringComparer.Ordinal);

    /// <summary>The same attributes, the value left as it is drawn.</summary>
    internal static IReadOnlyDictionary<string, string> WithoutModifiers(
        IReadOnlyDictionary<string, string> attrs)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> entry in attrs)
        {
            if (!ValueModifiers.Contains(entry.Key))
            {
                result[entry.Key] = entry.Value;
            }
        }

        return result;
    }

    /// <summary>
    /// The attributes held to ONE length group, modifiers and all: an element of a list takes its
    /// own.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> WithLength(
        IReadOnlyDictionary<string, string> attrs, LengthChoice group)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> entry in attrs)
        {
            if (entry.Key != "percent" && entry.Key != "length")
            {
                result[entry.Key] = entry.Value;
            }
        }

        result["length"] = group.Min == group.Max
            ? group.Min.ToString(CultureInfo.InvariantCulture)
            : $"{group.Min}-{group.Max}";
        return result;
    }

    // The streaming engine reads `value=` again on every row; see TextMemo. An array behind a
    // read-only list, so no row can change the copy the next one gets.
    private static readonly TextMemo<IReadOnlyList<Range>> Ranges =
        new(source => Array.AsReadOnly(ParseRanges(source).ToArray()));

    public static IReadOnlyList<Range> ParseRanges(string source)
    {
        string spec = source.Trimmed();
        if (spec.Length == 0)
        {
            throw new ArgumentException("number generator: range is empty");
        }

        if (spec == "bit")
        {
            return new[] { new Range(0, 1, 0) };
        }

        // Split, then parse each piece with an anchored pattern — never one regex over
        // the whole string. `^\[\s*([^\]]+?)\s*]` once said what the bracket form means,
        // but `\s*` and `[^\]]+?` can both match a space, so an unclosed bracket made the
        // engine try every way to divide the run between them: `value="["` followed by
        // four thousand spaces took a minute. A generator hanging on its own config is not
        // a slow path, it is a stopped program. Splitting on a comma is linear.
        var ranges = new List<Range>();
        foreach (string piece in spec.Split(','))
        {
            ranges.Add(ParseRangeItem(piece, source));
        }

        return ranges;
    }

    /// <summary>One comma-separated piece: <c>45</c>, <c>34..89</c>, or either in brackets.</summary>
    private static Range ParseRangeItem(string piece, string source)
    {
        string item = piece.Trimmed();
        if (item.StartsWith('['))
        {
            if (!item.EndsWith(']'))
            {
                throw new ArgumentException($"number generator: invalid range list \"{source}\"");
            }

            item = item[1..^1].Trimmed();
        }

        // A bracket left INSIDE a piece means the list itself is malformed — a missing
        // comma, as in `[1..9] [2..3]`. Saying "invalid range list" there is the useful
        // answer; falling through to the range parser names the symptom, not the cause.
        if (item.Contains('[') || item.Contains(']') || item.Length == 0)
        {
            throw new ArgumentException($"number generator: invalid range list \"{source}\"");
        }

        // A bare number is the range of one point, so the drawing code, the uniq capacity
        // check and include/exclude all keep working on it unchanged.
        return SinglePattern.IsMatch(item) ? MakeRange(item, item, item) : ParseRange(item);
    }

    private static Range ParseRange(string range)
    {
        Match m = RangePattern.Match(range);
        if (!m.Success || m.Length != range.Length)
        {
            throw new ArgumentException(
                $"number generator: invalid range \"{range}\" (expected MIN..MAX)");
        }

        return MakeRange(m.Groups[1].Value, m.Groups[2].Value, range);
    }

    private static Range MakeRange(string minText, string maxText, string source)
    {
        if (!long.TryParse(minText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long min)
            || !long.TryParse(maxText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long max)
            || min > max)
        {
            throw new ArgumentException($"number generator: invalid numeric range \"{source}\"");
        }

        return new Range(min, max, InferWidth(minText, maxText));
    }

    /// <summary>Zero-padding is implied by the way the bounds were written, never by magnitude.</summary>
    private static int InferWidth(string minText, string maxText)
    {
        // The minus is not a digit: `-05..05` is two digits wide on both sides of zero.
        string min = minText.TrimStart('-');
        string max = maxText.TrimStart('-');
        bool hasLeadingZeros =
            (min.Length > 1 && min.StartsWith('0')) || (max.Length > 1 && max.StartsWith('0'));
        return hasLeadingZeros ? Math.Max(min.Length, max.Length) : 0;
    }

    public static IReadOnlyList<LengthChoice> ParseLengthChoices(string source)
    {
        var choices = new List<LengthChoice>();
        foreach (string rawPart in source.Split(','))
        {
            string part = rawPart.Trimmed();
            if (part.Length == 0)
            {
                continue;
            }

            Match m = LengthRange.Match(part);
            if (m.Success && m.Length == part.Length)
            {
                int least = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                int most = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                choices.Add(new LengthChoice(least, most));
                continue;
            }

            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int one))
            {
                throw new ArgumentException($"number generator: invalid length \"{part}\"");
            }

            choices.Add(new LengthChoice(one, one));
        }

        if (choices.Count == 0)
        {
            throw new ArgumentException($"number generator: invalid length \"{source}\"");
        }

        return choices;
    }

    private static int[] MaterializeWidths(
        int count, IReadOnlyList<LengthChoice> choices, string? percent, Sfc32 prng)
    {
        var widths = new int[count];
        if (choices.Count == 0)
        {
            return widths;
        }

        // With `percent`, the length groups are dealt from a deck keyed by one draw — the shape a
        // column with no name of its own gets; a named column deals them on its own `#lenpct`
        // stream before it ever gets here.
        IReadOnlyList<LengthChoice> selected;
        if (percent is null)
        {
            selected = RandomLengthChoices(count, choices, prng);
        }
        else
        {
            Deck deck = Deck.Of(
                Deck.MaskWeights(percent, choices.Count),
                unchecked((int)(uint)(prng.Next() * 4294967296.0)));
            var dealt = new LengthChoice[count];
            for (int i = 0; i < count; i++)
            {
                dealt[i] = choices[deck.CategoryAt(i)];
            }

            selected = dealt;
        }

        for (int i = 0; i < count; i++)
        {
            LengthChoice choice = selected[i];
            widths[i] = choice.Min == choice.Max
                ? choice.Min
                : Rand.NextInt(prng, choice.Min, choice.Max + 1);
        }

        return widths;
    }

    private static IReadOnlyList<LengthChoice> RandomLengthChoices(
        int count, IReadOnlyList<LengthChoice> choices, Sfc32 prng)
    {
        if (choices.Count == 1)
        {
            // No draw at all with a single choice — which is why `length="4"` leaves the stream
            // untouched and a config can add it without shifting every later column.
            return Enumerable.Repeat(choices[0], count).ToArray();
        }

        var result = new List<LengthChoice>(count);
        for (int i = 0; i < count; i++)
        {
            result.Add(choices[Rand.NextInt(prng, 0, choices.Count)]);
        }

        return result;
    }

    // ── what a typed column asks before the run ──────────────────────────────────────────────

    /// <summary>
    /// Can this column print a zero in front of a value — <c>007</c>, a width the config asked for?
    /// </summary>
    /// <remarks>
    /// An integer column would drop that zero, so a typed output keeps such a column as text. The
    /// answer follows <see cref="Generate"/>: which width a value is padded to, and when none is.
    /// </remarks>
    internal static bool KeepsLeadingZeros(IReadOnlyDictionary<string, string> attrs)
    {
        if (!Whitespace.IsBlank(attrs.GetValueOrDefault("distribution")))
        {
            return false;
        }

        string? length = attrs.GetValueOrDefault("length");
        int asked = length is null ? 0 : ParseLengthChoices(length).Max(choice => choice.Max);
        string? firstZero = attrs.GetValueOrDefault("first_zero");
        string value = attrs.GetValueOrDefault("value", "").Trimmed();
        if (value.Length == 0)
        {
            return asked > 1 && firstZero is not null && firstZero != "false";
        }

        IReadOnlyList<Range> ranges = Ranges.Get(value);
        string? include = attrs.GetValueOrDefault("include");
        string? exclude = attrs.GetValueOrDefault("exclude");
        bool modified = !Whitespace.IsBlank(include) || !Whitespace.IsBlank(exclude);
        if (!modified && ParseDecimals(attrs.GetValueOrDefault("decimals")) > 0)
        {
            return false;
        }

        int shared = ranges.Where(r => r.Width > 0).Select(r => r.Width).FirstOrDefault();
        IEnumerable<Range> spans = modified
            ? ComputeAllowed(ranges, include, exclude).Select(iv => new Range(iv.Min, iv.Max, shared))
            : ranges;
        return spans.Any(span =>
        {
            // The two widths of `Padded`: `length` counts the minus, a written range does not.
            int digits = asked > 0 ? asked : span.Width;
            if (digits < 2)
            {
                return false;
            }

            BigInteger full = CountFrom(span.Min, span.Max, BigInteger.Pow(10, digits - 1))
                + CountFrom(
                    -(BigInteger)span.Max,
                    -(BigInteger)span.Min,
                    BigInteger.Pow(10, asked > 0 ? digits - 2 : digits - 1));
            BigInteger shorter = (BigInteger)span.Max - span.Min + 1 - full;
            // `first_zero="false"` draws again while the text starts with a zero, a hundred times
            // at most: enough unless most values are short, and never enough when all of them are.
            return firstZero == "false" ? shorter > full : shorter > 0;
        });
    }

    /// <summary>How many of the numbers min..max are <paramref name="floor"/> or above.</summary>
    private static BigInteger CountFrom(BigInteger min, BigInteger max, BigInteger floor)
    {
        BigInteger from = BigInteger.Max(min, floor);
        return max < from ? 0 : max - from + 1;
    }

    /// <summary>Is every value this column can draw above <paramref name="floor"/>?</summary>
    internal static bool EveryValueAbove(IReadOnlyDictionary<string, string> attrs, long floor)
    {
        string value = attrs.GetValueOrDefault("value", "").Trimmed();
        return value.Length > 0
            && ComputeAllowed(
                    Ranges.Get(value),
                    attrs.GetValueOrDefault("include"),
                    attrs.GetValueOrDefault("exclude"))
                .All(interval => interval.Min > floor);
    }

    // ── include / exclude ────────────────────────────────────────────────────────────────────

    internal readonly record struct Interval(long Min, long Max);

    /// <summary>
    /// <c>(base ∪ include) − exclude</c>, as disjoint intervals.
    /// </summary>
    /// <remarks>
    /// Interval arithmetic rather than enumeration: <c>value="1..1000000000" exclude="7"</c> has to
    /// stay instant, and listing a billion values to remove one of them would not be.
    /// </remarks>
    internal static IReadOnlyList<Interval> ComputeAllowed(
        IReadOnlyList<Range> baseRanges, string? include, string? exclude)
    {
        var combined = baseRanges.Select(r => new Interval(r.Min, r.Max)).ToList();
        if (!Whitespace.IsBlank(include))
        {
            combined.AddRange(ParseIntervalList(include, "include"));
        }

        IReadOnlyList<Interval> merged = Merge(combined);
        if (!Whitespace.IsBlank(exclude))
        {
            merged = Subtract(merged, ParseIntervalList(exclude, "exclude"));
        }

        if (merged.Count == 0)
        {
            throw new ArgumentException(
                "number generator: the range is empty after include/exclude");
        }

        return merged;
    }

    internal static List<Interval> ParseIntervalList(string source, string label)
    {
        string spec = source.Trimmed();
        if (spec.Length == 0)
        {
            throw new ArgumentException($"number generator: {label} is empty");
        }

        var result = new List<Interval>();
        foreach (string raw in spec.Split(','))
        {
            string part = raw.Trimmed();
            Match m = RangePattern.Match(part);
            string from = m.Success ? m.Groups[1].Value : part;
            string to = m.Success ? m.Groups[2].Value : part;
            if ((m.Success || SingleInt.IsMatch(part))
                && long.TryParse(from, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long a)
                && long.TryParse(to, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long b))
            {
                if (a > b)
                {
                    throw new ArgumentException(
                        $"number generator: {label} range \"{part}\" is reversed");
                }

                result.Add(new Interval(a, b));
                continue;
            }

            throw new ArgumentException($"number generator: invalid {label} \"{source}\"");
        }

        return result;
    }

    /// <summary>Touching intervals join, so 1..3 and 4..6 become one; the draw must not double-count.</summary>
    private static List<Interval> Merge(List<Interval> intervals)
    {
        List<Interval> sorted = intervals.OrderBy(i => i.Min).ThenBy(i => i.Max).ToList();
        var merged = new List<Interval>();
        foreach (Interval iv in sorted)
        {
            // Subtracted rather than added: `Max + 1` leaves the domain at its very end.
            if (merged.Count > 0 && (iv.Min <= merged[^1].Max || iv.Min - 1 == merged[^1].Max))
            {
                Interval last = merged[^1];
                merged[^1] = new Interval(last.Min, Math.Max(last.Max, iv.Max));
            }
            else
            {
                merged.Add(iv);
            }
        }

        return merged;
    }

    private static List<Interval> Subtract(
        IReadOnlyList<Interval> ranges, IReadOnlyList<Interval> excludes)
    {
        var result = new List<Interval>(ranges);
        foreach (Interval ex in excludes)
        {
            var next = new List<Interval>();
            foreach (Interval r in result)
            {
                if (ex.Max < r.Min || ex.Min > r.Max)
                {
                    next.Add(r);
                    continue;
                }

                if (ex.Min > r.Min)
                {
                    next.Add(new Interval(r.Min, ex.Min - 1));
                }

                if (ex.Max < r.Max)
                {
                    next.Add(new Interval(ex.Max + 1, r.Max));
                }
            }

            result = next;
        }

        return result;
    }

    private static int ParseDecimals(string? raw)
    {
        if (Whitespace.IsBlank(raw))
        {
            return 0;
        }

        if (!int.TryParse(raw.Trimmed(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n)
            || n < 0)
        {
            throw new ArgumentException($"number generator: invalid decimals \"{raw}\"");
        }

        return n;
    }

    private static string DigitString(int width, bool allowLeadingZero, Sfc32 prng)
    {
        var result = new StringBuilder(width);
        for (int i = 0; i < width; i++)
        {
            int min = i == 0 && !allowLeadingZero ? 1 : 0;
            result.Append(Rand.NextInt(prng, min, 10).ToString(CultureInfo.InvariantCulture));
        }

        return result.ToString();
    }

    /// <summary>
    /// The decimal grid of the ranges, to draw from uniformly.
    /// </summary>
    /// <remarks>
    /// Scaling by a power of ten and drawing one integer costs the same single draw an integer
    /// range costs. Drawing the whole part and the fraction separately would cost two and would
    /// over-represent the endpoints. The integer is printed with the point put back, so the last
    /// decimal is as exact as the first however large the range.
    /// </remarks>
    private static IntRange DecimalGrid(IReadOnlyList<Range> ranges, int decimals)
    {
        BigInteger scale = BigInteger.Pow(10, decimals);
        return new IntRange(ranges.Select(r => new IntRange.Span(r.Min * scale, r.Max * scale)));
    }

    /// <summary>The first DIGIT is a zero — the sign is not one.</summary>
    private static bool LeadsWithZero(string text) =>
        text.StartsWith('0') || text.StartsWith("-0", StringComparison.Ordinal);

    /// <summary>
    /// A drawn number at its width, the zeros between the sign and the digits: <c>-045</c>, never
    /// <c>0-45</c>.
    /// </summary>
    /// <remarks>
    /// <c>length</c> is a display width, so it counts characters: at <c>length="4"</c> both
    /// <c>0045</c> and <c>-045</c> are four wide and the column lines up. The width a range was
    /// WRITTEN with counts digits, so <c>-05..05</c> prints <c>-03</c> and <c>03</c>, the way its
    /// own bounds are spelled.
    /// </remarks>
    private static string Padded(string text, int length, int digits)
    {
        string sign = text.StartsWith('-') ? "-" : "";
        int width = length > 0 ? length - sign.Length : digits;
        return sign + text[sign.Length..].PadLeft(Math.Max(width, 0), '0');
    }
}

/// <summary>Draws shaped the way the reference shapes them.</summary>
public static class Rand
{
    public static int NextInt(Sfc32 prng, int min, int max) =>
        (int)Math.Floor((prng.Next() * (max - min)) + min);

    public static T Pick<T>(Sfc32 prng, IReadOnlyList<T> values) =>
        values[(int)Math.Floor(prng.Next() * values.Count)];
}
