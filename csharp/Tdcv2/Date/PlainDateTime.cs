namespace Tdcv2.Date;

/// <summary>
/// A calendar instant with no zone attached.
/// </summary>
/// <remarks>
/// Everything in TDC's date handling is UTC. A generator that quietly used the machine's zone would
/// produce different data in Moscow and in Denver from the same seed, which is the one thing the
/// product promises never happens.
/// </remarks>
public readonly record struct PlainDateTime(
    int Year, int Month, int Day, int Hour, int Minute, int Second, int Millisecond)
{
    public PlainDateTime StartOfDay() => new(Year, Month, Day, 0, 0, 0, 0);

    /// <summary>
    /// This date with every part after the first <paramref name="parts"/> at its start: what a cell
    /// printing them says. The parts are counted as <see cref="DateFormatter.PrintedParts"/> counts
    /// them.
    /// </summary>
    public PlainDateTime KeepParts(int parts) => new(
        parts >= 1 ? Year : 1,
        parts >= 2 ? Month : 1,
        parts >= 3 ? Day : 1,
        parts >= 4 ? Hour : 0,
        parts >= 5 ? Minute : 0,
        parts >= 6 ? Second : 0,
        parts >= 7 ? Millisecond : 0);
}

/// <summary>UTC Gregorian arithmetic, matching the reference implementation's helpers.</summary>
public static class Calendar
{
    public const long MsPerDay = 86_400_000L;

    public static bool IsLeapYear(int year) =>
        year % 4 == 0 && (year % 100 != 0 || year % 400 == 0);

    public static int DaysInMonth(int year, int month) => month switch
    {
        2 => IsLeapYear(year) ? 29 : 28,
        4 or 6 or 9 or 11 => 30,
        _ => 31,
    };

    public static long ToEpochMillis(PlainDateTime v)
    {
        var utc = new DateTime(
            v.Year, v.Month, v.Day, v.Hour, v.Minute, v.Second, v.Millisecond, DateTimeKind.Utc);
        // In ticks, which are whole: TotalMilliseconds is a double, and far from 1970 it lands a
        // hair under the millisecond and the cast drops it.
        return (utc.Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerMillisecond;
    }

    /// <summary>The first millisecond of year 1, where <see cref="DateTime"/> starts.</summary>
    public const long FirstPrintableMillis = -62_135_596_800_000L;

    /// <summary>The last millisecond of year 9999, where <see cref="DateTime"/> stops.</summary>
    public const long LastPrintableMillis = 253_402_300_799_999L;

    /// <summary>
    /// True when <c>value</c> falls in the years 1 to 9999 — the years a date can be printed with.
    /// </summary>
    /// <remarks>
    /// Every format prints a four-digit year, and a calendar that starts at year 1 has no agreed
    /// day before it, so outside this band the five implementations printed <c>0000</c>,
    /// <c>00-1</c> and <c>10002</c>, disagreed by a day, or stopped on a platform error. A date
    /// that arithmetic carries past either edge is refused instead, by whoever moved it there.
    /// </remarks>
    public static bool InPrintableYears(PlainDateTime value) =>
        value.Year >= 1 && value.Year <= 9999;

    public static PlainDateTime FromEpochMillis(long ms)
    {
        if (ms < FirstPrintableMillis || ms > LastPrintableMillis)
        {
            return BeyondTheYears(ms);
        }

        DateTime t = DateTime.UnixEpoch.AddTicks(ms * TimeSpan.TicksPerMillisecond);
        return new PlainDateTime(
            t.Year, t.Month, t.Day, t.Hour, t.Minute, t.Second, t.Millisecond);
    }

    /// <summary>
    /// The date <c>ms</c> falls on outside the years 1 to 9999, where <see cref="DateTime"/> has
    /// none to give.
    /// </summary>
    /// <remarks>
    /// Arithmetic carries a date there — a thousand days after 9999-12-01, a walk with no end — and
    /// the caller refuses it by its year (<see cref="InPrintableYears"/>), naming the column that
    /// moved it. <see cref="DateTime"/> threw first instead, and the run stopped on a platform
    /// message that named nothing. The same proleptic Gregorian calendar, carried on past its range
    /// (Hinnant's <c>civil_from_days</c>), so the date is the true one even though it never prints.
    /// </remarks>
    private static PlainDateTime BeyondTheYears(long ms)
    {
        long day = FloorDiv(ms, MsPerDay);
        long within = ms - (day * MsPerDay);
        long z = day + 719_468;
        long era = FloorDiv(z, 146_097);
        long doe = z - (era * 146_097);
        long yoe = (doe - (doe / 1460) + (doe / 36_524) - (doe / 146_096)) / 365;
        long doy = doe - ((365 * yoe) + (yoe / 4) - (yoe / 100));
        long mp = ((5 * doy) + 2) / 153;
        int month = (int)(mp < 10 ? mp + 3 : mp - 9);
        long year = yoe + (era * 400) + (month <= 2 ? 1 : 0);
        return new PlainDateTime(
            (int)year,
            month,
            (int)(doy - (((153 * mp) + 2) / 5) + 1),
            (int)(within / 3_600_000),
            (int)(within / 60_000 % 60),
            (int)(within / 1000 % 60),
            (int)(within % 1000));
    }

    /// <summary>Days from 1970-01-01 to this date (Hinnant's <c>days_from_civil</c>), for any year.</summary>
    private static long DaysFromCivil(long year, int month, int day)
    {
        long y = month <= 2 ? year - 1 : year;
        long era = FloorDiv(y, 400);
        long yoe = y - (era * 400);
        long doy = ((153 * (month > 2 ? month - 3 : month + 9)) + 2) / 5 + day - 1;
        long doe = (yoe * 365) + (yoe / 4) - (yoe / 100) + doy;
        return (era * 146_097) + doe - 719_468;
    }

    public static long ToEpochDay(PlainDateTime v) =>
        FloorDiv(ToEpochMillis(v.StartOfDay()), MsPerDay);

    public static PlainDateTime FromEpochDay(long day) => FromEpochMillis(day * MsPerDay);

    /// <summary>
    /// Step back whole years, clamping the day.
    /// </summary>
    /// <remarks>
    /// The clamp is what keeps 29 February from silently becoming 1 March: a birthday on a leap day,
    /// taken back to a non-leap year, lands on the 28th.
    /// </remarks>
    public static long SubtractUtcYears(long ms, int years)
    {
        PlainDateTime source = FromEpochMillis(ms);
        int year = source.Year - years;
        int day = Math.Min(source.Day, DaysInMonth(year, source.Month));
        return ToEpochMillis(
            new PlainDateTime(
                year, source.Month, day, source.Hour, source.Minute, source.Second,
                source.Millisecond));
    }

    /// <summary>Day of week, Sunday = 0, to match the reference's weekday tables.</summary>
    /// <remarks>
    /// Total over every year: a <c>weekdays=</c> filter lays out one cycle of candidates from the
    /// start of a walk, and near year 9999 some of them fall past it. Those are refused when the
    /// walk reaches them, but the cycle has to be laid out first, and the 1970-01-01 Thursday the
    /// arithmetic counts from is the one <see cref="DateTime"/> agrees with.
    /// </remarks>
    public static int Weekday(PlainDateTime v)
    {
        if (InPrintableYears(v))
        {
            return (int)new DateTime(v.Year, v.Month, v.Day, 0, 0, 0, DateTimeKind.Utc).DayOfWeek;
        }

        long fromThursday = DaysFromCivil(v.Year, v.Month, v.Day) + 4;
        return (int)(fromThursday - (FloorDiv(fromThursday, 7) * 7));
    }

    /// <summary>Division that rounds toward negative infinity, as the reference's does.</summary>
    internal static long FloorDiv(long a, long b)
    {
        long q = a / b;
        return a % b != 0 && a < 0 != b < 0 ? q - 1 : q;
    }
}
