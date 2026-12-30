using System.Globalization;
using System.Text.RegularExpressions;
using Tdcv2.Date;
using Tdcv2.Format;
using Calendar = Tdcv2.Date.Calendar;

namespace Tdcv2.Expr;

/// <summary>
/// The date a text names, when it is written year first — what <c>&lt;</c>, <c>&gt;</c>,
/// <c>&lt;=</c> and <c>&gt;=</c> compare two dates by.
/// </summary>
/// <remarks>
/// <c>2024-02-27</c>, <c>2024/02/27</c> and <c>2024.02.27</c>, alone or followed by a time:
/// <c>2024-02-27 10:30</c>, <c>2024-02-27T10:30:15.250Z</c>, <c>2024-02-27T10:30+02:00</c>. No other
/// spelling is read. <c>03/04/2024</c> is the third of April in one country and the fourth of March
/// in another, and a guess would put rows in the wrong order without a word.
/// </remarks>
/// <param name="Seconds">Whole seconds since 1970 in UTC.</param>
/// <param name="Nanos">The nanoseconds after them.</param>
internal readonly record struct Moment(long Seconds, int Nanos)
{
    private static readonly Regex YearFirst = new(
        @"\A([0-9]{4})([./-])([0-9]{2})\2([0-9]{2})"
        + @"(?:[T ]([0-9]{2}):([0-9]{2})(?::([0-9]{2})(?:\.([0-9]{1,9}))?)?"
        + @"(?: ?(Z|[+-][0-9]{2}:?[0-9]{2}))?)?\z",
        RegexOptions.CultureInvariant);

    /// <summary>The moment <paramref name="text"/> names, or null when it is no date written year first.</summary>
    internal static Moment? Of(string text)
    {
        Match match = YearFirst.Match(Whitespace.Trim(text));
        if (!match.Success)
        {
            return null;
        }

        int Part(int group) => match.Groups[group].Success ? Digits(match.Groups[group].Value) : 0;
        (int year, int month, int day) = (Part(1), Part(3), Part(4));
        (int hour, int minute, int second) = (Part(5), Part(6), Part(7));
        if (year < 1 || month < 1 || month > 12 || day < 1 || day > Calendar.DaysInMonth(year, month)
            || hour > 23 || minute > 59 || second > 59
            || SecondsAhead(match.Groups[9].Value) is not int ahead)
        {
            return null;
        }

        var local = new PlainDateTime(year, month, day, hour, minute, second, 0);
        return new Moment(
            (Calendar.ToEpochMillis(local) / 1000) - ahead,
            Digits(match.Groups[8].Value.PadRight(9, '0')));
    }

    /// <summary>Below zero when this one comes first, above when <paramref name="other"/> does.</summary>
    internal int CompareTo(Moment other) =>
        Seconds == other.Seconds ? Nanos.CompareTo(other.Nanos) : Seconds.CompareTo(other.Seconds);

    /// <summary>How far ahead of UTC <c>+02:00</c> is, in seconds. A time without a zone is in UTC.</summary>
    private static int? SecondsAhead(string zone)
    {
        if (zone is "" or "Z")
        {
            return 0;
        }

        int hours = Digits(zone.Substring(1, 2));
        int minutes = Digits(zone[^2..]);
        return hours > 23 || minutes > 59
            ? null
            : (zone[0] == '-' ? -1 : 1) * ((hours * 3600) + (minutes * 60));
    }

    private static int Digits(string text) => int.Parse(text, CultureInfo.InvariantCulture);
}
