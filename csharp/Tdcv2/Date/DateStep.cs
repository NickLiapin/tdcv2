using System;
using System.Collections.Generic;
using System.Globalization;

namespace Tdcv2.Date;

/// <summary>
/// Walking a date range instead of drawing from it: <c>step=</c> and <c>weekdays=</c>.
/// </summary>
/// <remarks>
/// A step is EITHER a fixed span or a calendar span, and never both. The distinction is not
/// pedantry: <c>15m</c> is always 900 000 milliseconds, while <c>1mo</c> is 28, 29, 30 or 31 days
/// depending on where you start. They compose within their own group — <c>1h30m</c>,
/// <c>1y6mo</c> — and refuse to compose across it, because "one month and fifteen days" depends on
/// which is applied first, and a config whose meaning turns on an invisible ordering is worse than
/// one that will not parse. Allowing the mix later is easy; changing what it already means is not.
/// </remarks>
public static class DateStep
{
    private const long MsPerSecond = 1000L;

    /// <summary>How far one row advances: milliseconds, or months. Exactly one is non-zero.</summary>
    public readonly record struct Spec(long Ms, long Months);

    /// <summary>The two ways a step can fail, which read differently because they ARE different.</summary>
    public enum Reason
    {
        /// <summary>A spelling this notation does not have.</summary>
        Syntax,

        /// <summary>A calendar unit and a fixed one in the same step.</summary>
        Mixed,
    }

    /// <summary>Either the step, or why it was refused. <c>Why</c> is null on success.</summary>
    public readonly record struct Result(Spec? Step, Reason? Why)
    {
        public bool Ok => Step is not null;
    }

    /// <summary>What a <c>step=</c> may say, for a diagnostic to quote.</summary>
    public const string StepSyntax = "15m, 1h30m, 2d, 3mo, 1y — units s, m, h, d, w, mo, y";

    /// <summary>The default step of a walked axis: one day.</summary>
    public static readonly Spec DefaultStep = new(Calendar.MsPerDay, 0);

    /// <summary>The weekday names a filter may use, Sunday first.</summary>
    public static readonly IReadOnlyList<string> WeekdayNames =
        new[] { "sun", "mon", "tue", "wed", "thu", "fri", "sat" };

    /// <summary>
    /// Milliseconds in a fixed unit, or <c>-1</c>. <c>m</c> is MINUTE, as it is everywhere this
    /// notation is used.
    /// </summary>
    private static long FixedUnitMs(string unit) => unit switch
    {
        "s" => MsPerSecond,
        "m" => 60 * MsPerSecond,
        "h" => 3600 * MsPerSecond,
        "d" => Calendar.MsPerDay,
        "w" => 7 * Calendar.MsPerDay,
        _ => -1,
    };

    /// <summary>Months in a calendar unit, or <c>-1</c>.</summary>
    /// <remarks>
    /// <c>mo</c> rather than <c>m</c> because <c>m</c> is already the minute, and rather than
    /// <c>M</c> because the difference between three minutes and three months would then rest on
    /// the case of one letter — a distinction no reader checks and no tool that normalizes case
    /// preserves.
    /// </remarks>
    private static long CalendarUnitMonths(string unit) => unit switch
    {
        "mo" => 1,
        "y" => 12,
        _ => -1,
    };

    /// <summary>
    /// The longest step, in milliseconds or months: 285 thousand years. Past the whole numbers a
    /// double holds the five implementations would each walk it their own way.
    /// </summary>
    private const long MaxSafe = 9_007_199_254_740_991L;

    /// <summary>
    /// <c>step="15m"</c>, <c>step="1h30m"</c>, <c>step="3mo"</c>, <c>step="2"</c>.
    /// </summary>
    /// <remarks>
    /// A bare number means DAYS, the default unit, so <c>step="2"</c> is every other day. A unit
    /// may appear once: <c>1h30m1h</c> is a typo, and summing it would hide the typo rather than
    /// report it.
    /// </remarks>
    public static Result ParseStep(string? raw)
    {
        string value = (raw ?? string.Empty).Trimmed().ToLowerInvariant();
        if (value.Length == 0)
        {
            return new Result(DefaultStep, null);
        }

        if (AllDigits(value))
        {
            return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long days)
                && days >= 1 && days <= MaxSafe / Calendar.MsPerDay
                ? new Result(new Spec(days * Calendar.MsPerDay, 0), null)
                : new Result(null, Reason.Syntax);
        }

        long ms = 0;
        long months = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int at = 0;
        while (at < value.Length)
        {
            int digitsFrom = at;
            while (at < value.Length && IsDigit(value[at]))
            {
                at++;
            }

            if (at == digitsFrom
                || !long.TryParse(
                    value.AsSpan(digitsFrom, at - digitsFrom), NumberStyles.None,
                    CultureInfo.InvariantCulture, out long count))
            {
                return new Result(null, Reason.Syntax);
            }

            int unitFrom = at;
            while (at < value.Length && IsLetter(value[at]))
            {
                at++;
            }

            string unit = value[unitFrom..at];
            if (unit.Length == 0 || !seen.Add(unit))
            {
                return new Result(null, Reason.Syntax);
            }

            long fixedMs = FixedUnitMs(unit);
            long calendarMonths = CalendarUnitMonths(unit);
            if ((fixedMs < 0 && calendarMonths < 0)
                || count > MaxSafe / System.Math.Max(fixedMs, calendarMonths))
            {
                return new Result(null, Reason.Syntax);
            }

            if (fixedMs >= 0)
            {
                ms += count * fixedMs;
            }
            else
            {
                months += count * calendarMonths;
            }

            if (ms + months > MaxSafe)
            {
                return new Result(null, Reason.Syntax);
            }
        }

        if (ms > 0 && months > 0)
        {
            return new Result(null, Reason.Mixed);
        }

        return ms == 0 && months == 0
            ? new Result(null, Reason.Syntax)
            : new Result(new Spec(ms, months), null);
    }

    // Explicit ranges rather than `char.IsAsciiDigit`, which arrived in .NET 7 and this project
    // targets earlier. The value is already lowercased, so letters are a..z.
    private static bool IsDigit(char c) => c >= '0' && c <= '9';

    private static bool IsLetter(char c) => c >= 'a' && c <= 'z';

    private static bool AllDigits(string value)
    {
        foreach (char c in value)
        {
            if (!IsDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// About a hundred million years in milliseconds: past either edge of the calendar from any
    /// start inside it, and small enough that adding a start to it cannot overflow.
    /// </summary>
    private const long FarMillis = 3_000_000_000_000_000_000L;

    /// <summary>The same reach in months, small enough that its year still fits in an <c>int</c>.</summary>
    private const long FarMonths = 1_200_000_000L;

    /// <summary><c>start</c> advanced by <c>n</c> steps.</summary>
    /// <remarks>
    /// A calendar month has no fixed length, so stepping by month or year keeps the DAY OF MONTH
    /// and clamps it to the last day of a shorter one: 31 January plus one month is 28 February,
    /// not 3 March. That is the same rule <c>SubtractUtcYears</c> already applies to
    /// <c>person.b_day</c>, so the engine answers one way about calendars rather than two.
    /// <para>
    /// The result may fall outside the years 1 to 9999. It is returned as it is, and whoever moved
    /// the date there refuses it (<see cref="Calendar.InPrintableYears"/>) naming its column. A
    /// distance far past either edge is capped first, because only which side it lands on matters
    /// there, and the uncapped product overflows a <c>long</c> and can wrap back INTO the calendar
    /// as a date that looks right.
    /// </para>
    /// </remarks>
    public static PlainDateTime AddStep(PlainDateTime start, Spec step, long n)
    {
        if (step.Months == 0)
        {
            long moved = step.Ms > 0 && n > FarMillis / step.Ms ? FarMillis
                : step.Ms > 0 && n < -(FarMillis / step.Ms) ? -FarMillis
                : n * step.Ms;
            return Calendar.FromEpochMillis(Calendar.ToEpochMillis(start) + moved);
        }

        long monthsMoved = step.Months > 0 && n > FarMonths / step.Months ? FarMonths
            : step.Months > 0 && n < -(FarMonths / step.Months) ? -FarMonths
            : n * step.Months;
        long months = ((long)start.Year * 12) + (start.Month - 1) + monthsMoved;
        int year = (int)FloorDiv(months, 12);
        int month = (int)FloorMod(months, 12) + 1;
        return new PlainDateTime(
            year,
            month,
            Math.Min(start.Day, Calendar.DaysInMonth(year, month)),
            start.Hour,
            start.Minute,
            start.Second,
            start.Millisecond);
    }

    /// <summary>How many steps fit in <c>start..end</c>, counting both ends.</summary>
    /// <remarks>
    /// Computed rather than counted, because a second-by-second span of a century is a number no
    /// loop should walk. A fixed step divides; a calendar one is estimated from the month
    /// difference and corrected by at most one, which is what the clamping in
    /// <see cref="AddStep"/> can cost.
    /// </remarks>
    public static long StepsBetween(PlainDateTime start, PlainDateTime end, Spec step)
    {
        if (step.Months == 0)
        {
            long span = Calendar.ToEpochMillis(end) - Calendar.ToEpochMillis(start);
            return span < 0 ? 1 : (span / step.Ms) + 1;
        }

        long months = ((long)(end.Year - start.Year) * 12) + end.Month - start.Month;
        long n = FloorDiv(months, step.Months);
        if (n < 0)
        {
            return 1;
        }

        if (Calendar.ToEpochMillis(AddStep(start, step, n)) > Calendar.ToEpochMillis(end))
        {
            n--;
        }

        return n + 1;
    }

    /// <summary>True when every row of this step lands on the same weekday.</summary>
    /// <remarks>
    /// A calendar step does, and so does any whole number of weeks — <c>14d</c> as much as
    /// <c>2w</c>, which a test on the unit's NAME would have missed. A weekday filter over such a
    /// step matches every row or none, so it is refused rather than silently producing a full
    /// column or an empty one.
    /// </remarks>
    public static bool FixesWeekday(Spec step) =>
        step.Months > 0 || step.Ms % (7 * Calendar.MsPerDay) == 0;

    /// <summary>
    /// <c>weekdays="mon..fri"</c> or <c>weekdays="sun,wed"</c> — which weekdays an axis keeps.
    /// </summary>
    /// <remarks>
    /// <c>..</c> is the range operator everywhere else in the language, so it is the range operator
    /// here. A SPAN wraps: <c>fri..mon</c> is Friday, Saturday, Sunday, Monday, because a week is a
    /// circle and refusing to go round it would make half the spans unwritable. Returns
    /// <c>null</c> on a name it does not know, so the caller can say which.
    /// </remarks>
    public static bool[]? ParseWeekdays(string? raw)
    {
        string value = (raw ?? string.Empty).Trimmed().ToLowerInvariant();
        if (value.Length == 0)
        {
            return null;
        }

        bool[] keep = new bool[7];
        foreach (string part in value.Split(','))
        {
            string span = part.Trimmed();
            if (span.Length == 0)
            {
                return null;
            }

            int at = span.IndexOf("..", StringComparison.Ordinal);
            if (at < 0)
            {
                int only = IndexOfWeekday(span);
                if (only < 0)
                {
                    return null;
                }

                keep[only] = true;
                continue;
            }

            int first = IndexOfWeekday(span[..at].Trimmed());
            int last = IndexOfWeekday(span[(at + 2)..].Trimmed());
            if (first < 0 || last < 0)
            {
                return null;
            }

            for (int day = first; ; day = (day + 1) % 7)
            {
                keep[day] = true;
                if (day == last)
                {
                    break;
                }
            }
        }

        return keep;
    }

    private static int IndexOfWeekday(string name)
    {
        for (int i = 0; i < WeekdayNames.Count; i++)
        {
            if (string.Equals(WeekdayNames[i], name, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private static long FloorDiv(long a, long b)
    {
        long q = a / b;
        return (a % b != 0 && ((a < 0) != (b < 0))) ? q - 1 : q;
    }

    private static long FloorMod(long a, long b) => a - (FloorDiv(a, b) * b);

    /// <summary>A drawn offset: <c>lo..hi</c> steps of one unit. <c>Lo == Hi</c> is a fixed offset.</summary>
    /// <param name="Unit">One step, as <see cref="AddStep"/> takes it — so the calendar clamping is shared.</param>
    public readonly record struct OffsetSpec(long Lo, long Hi, Spec Unit);

    /// <summary>Why a <c>plus=</c> was refused.</summary>
    public enum OffsetReason
    {
        /// <summary>A spelling this notation does not have.</summary>
        Syntax,

        /// <summary>The low bound is above the high one.</summary>
        Order,
    }

    /// <summary>Either the offset, or why it was refused. <c>Why</c> is null on success.</summary>
    public readonly record struct OffsetResult(OffsetSpec? Offset, OffsetReason? Why)
    {
        public bool Ok => Offset is not null;
    }

    /// <summary>What a <c>plus=</c> may say, for a diagnostic to quote.</summary>
    public const string OffsetSyntax =
        "7d, 3..10d, 1..3mo, -5..-1d, or a column holding the number: Dur m — units s, m, h, d, w, mo, y";

    /// <summary><c>plus="Dur m"</c>: the distance read from a column, row by row, in one unit.</summary>
    /// <param name="Column">The column the distance is read from.</param>
    /// <param name="Sign"><c>-1</c> for <c>plus="-Lead d"</c>, which measures backwards.</param>
    /// <param name="Unit">One step of the unit.</param>
    public sealed record ColumnOffset(string Column, long Sign, Spec Unit);

    /// <summary>ASCII classes and no IgnoreCase, so the five implementations' regex engines agree.</summary>
    private static readonly System.Text.RegularExpressions.Regex ColumnOffsetShape = new(
        "^(-?)([A-Za-z_][A-Za-z0-9_.]*)(?: +([Mm][Oo]|[SsMmHhDdWwYy]))?$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// <c>plus="Dur m"</c>, <c>plus="-Lead d"</c>, <c>plus="Shift.hours h"</c> — how far, from a
    /// column.
    /// </summary>
    /// <remarks>
    /// The end of an appointment is its start plus ITS OWN length, and a length that differs per row
    /// could not be said: a literal is the same distance on every row, and a range is drawn, not
    /// read. A name followed by a unit reads the distance from that column instead. A bare name
    /// means days, as a bare number does. Null when <c>raw</c> is not this shape — it may still be a
    /// literal, which <see cref="ParseOffset"/> reads first.
    /// </remarks>
    public static ColumnOffset? ParseColumnOffset(string? raw)
    {
        System.Text.RegularExpressions.Match shape = ColumnOffsetShape.Match((raw ?? string.Empty).Trimmed());
        if (!shape.Success)
        {
            return null;
        }

        string unitName = shape.Groups[3].Success ? shape.Groups[3].Value.ToLowerInvariant() : "d";
        long fixedMs = FixedUnitMs(unitName);
        long calendarMonths = CalendarUnitMonths(unitName);
        if (fixedMs < 0 && calendarMonths < 0)
        {
            return null;
        }

        Spec unit = fixedMs >= 0 ? new Spec(fixedMs, 0) : new Spec(0, calendarMonths);
        return new ColumnOffset(shape.Groups[2].Value, shape.Groups[1].Value == "-" ? -1 : 1, unit);
    }

    /// <summary><c>plus="3..10d"</c>, <c>plus="7d"</c>, <c>plus="-5..-1d"</c>, <c>plus="1..3mo"</c>.</summary>
    /// <remarks>
    /// A bare number means DAYS, matching <c>step=</c>. The low bound may not exceed the high one:
    /// <c>10..3d</c> is a typo, and silently swapping it would hide the typo rather than report it.
    /// The unit sits at the end rather than on both sides because <c>3d..10d</c> invites two
    /// DIFFERENT units, and "three days to two months" has no whole number of steps to draw.
    /// </remarks>
    public static OffsetResult ParseOffset(string? raw)
    {
        string value = (raw ?? string.Empty).Trimmed().ToLowerInvariant();
        if (value.Length == 0)
        {
            return new OffsetResult(null, OffsetReason.Syntax);
        }

        // The unit, if any, is the trailing run of letters; the rest is `lo` or `lo..hi`.
        int split = value.Length;
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] is >= 'a' and <= 'z')
            {
                split = i;
                break;
            }
        }

        string numbers = value[..split];
        string unitName = split == value.Length ? "d" : value[split..];

        int dots = numbers.IndexOf("..", StringComparison.Ordinal);
        string loText = dots < 0 ? numbers : numbers[..dots];
        string hiText = dots < 0 ? numbers : numbers[(dots + 2)..];
        if (!TryBound(loText, out long lo) || !TryBound(hiText, out long hi))
        {
            return new OffsetResult(null, OffsetReason.Syntax);
        }

        if (lo > hi)
        {
            return new OffsetResult(null, OffsetReason.Order);
        }

        // Both lookups answer -1 for a unit this notation does not have, which is why the guard
        // reads that way rather than testing for zero: a zero-length step is not the failure.
        long fixedMs = FixedUnitMs(unitName);
        long calendarMonths = CalendarUnitMonths(unitName);
        if ((fixedMs < 0 && calendarMonths < 0)
            || System.Math.Max(System.Math.Abs(lo), System.Math.Abs(hi))
                > MaxSafe / System.Math.Max(fixedMs, calendarMonths))
        {
            return new OffsetResult(null, OffsetReason.Syntax);
        }

        Spec unit = fixedMs >= 0 ? new Spec(fixedMs, 0) : new Spec(0, calendarMonths);
        return new OffsetResult(new OffsetSpec(lo, hi, unit), null);
    }

    /// <summary>One bound of an offset: an optional minus and at least one digit, nothing else.</summary>
    private static bool TryBound(string text, out long value)
    {
        value = 0;
        string digits = text.StartsWith('-') ? text[1..] : text;
        if (digits.Length == 0)
        {
            return false;
        }

        foreach (char c in digits)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value)
            && value is >= -MaxSafe and <= MaxSafe;
    }

    /// <summary>The source date moved by <c>n</c> steps of the offset's unit.</summary>
    public static PlainDateTime ApplyOffset(PlainDateTime start, OffsetSpec offset, long n) =>
        AddStep(start, offset.Unit, n);
}
