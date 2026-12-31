using System.Globalization;
using System.Text;

namespace Tdcv2.Date;

/// <summary>One language's names and its shorthand formats.</summary>
public sealed record DateLocale(
    IReadOnlyList<string> Months,
    IReadOnlyList<string> MonthsShort,
    IReadOnlyList<string> Weekdays,
    IReadOnlyList<string> WeekdaysShort,
    IReadOnlyDictionary<string, string> Formats,
    /// <summary>The month as it is written WITH a day number beside it.</summary>
    /// <remarks>
    /// Russian <c>январь</c> becomes <c>15 января</c>; Finnish <c>tammikuu</c> becomes
    /// <c>15. tammikuuta</c>. <c>null</c> when the language does not distinguish the two, in
    /// which case <c>Months</c> serves for both.
    /// </remarks>
    IReadOnlyList<string>? MonthsInDate = null,
    /// <summary>The SHORT month beside a day number — the same split one size down.</summary>
    /// <remarks>
    /// Russian abbreviates <c>март</c> alone but <c>15 мар.</c> in a date. <c>null</c> when the
    /// short forms do not change, which is every built-in language but Russian.
    /// </remarks>
    IReadOnlyList<string>? MonthsShortInDate = null);

/// <summary>
/// The Moment-style formatting subset TDC uses.
/// </summary>
/// <remarks>
/// Deliberately not .NET's custom format strings. Their patterns differ from Moment's in ways that
/// would show up as wrong output rather than as an error — <c>dd</c> is a two-digit day here and an
/// abbreviated weekday there, <c>M</c> and <c>m</c> swap meaning — and .NET reads locale data from
/// ICU or the host OS, which would print different month names on different machines. The names live
/// in <see cref="DateLocales"/>, byte for byte the same in every implementation.
/// </remarks>
public static class DateFormatter
{
    /// <summary>Longest first: <c>MMMM</c> must be recognised before <c>MMM</c> and <c>MM</c>.</summary>
    private static readonly string[] Tokens =
    {
        "YYYY", "MMMM", "dddd", "MMM", "ddd", "SSS", "YY", "MM", "DD", "HH", "mm", "ss", "ZZ",
        "M", "D", "H", "m", "s", "Z",
    };

    public static DateLocale Locale(string? name) => DateLocales.Resolve(name);

    /// <summary>
    /// Whether a format string is well formed, without a date to apply it to.
    /// </summary>
    /// <remarks>
    /// Only the bracket literals can be malformed; an unknown token is passed through as text by
    /// design, so it is not an error.
    /// </remarks>
    public static void CheckFormat(string format)
    {
        UnknownToken? unknown = FindUnknownToken(format);
        if (unknown is not null)
        {
            throw new ArgumentException(
                $"date format: \"{unknown.Text}\" is not a token — write it as [{unknown.Text}] "
                + "if it is meant to be literal text");
        }
    }

    /// <summary>
    /// Letters that are tokens in Moment, Java or .NET and mean nothing here.
    /// </summary>
    /// <remarks>
    /// Refused only when a run of one of them stands on its own: <c>yyyy</c> and <c>Q</c> are,
    /// <c>by</c> and <c>Week</c> are words. <c>e</c> is left out though Moment has it, because a
    /// lone <c>e</c> is the "and" of Italian and Portuguese.
    /// </remarks>
    private const string ForeignLetters = "yQwWXxkEGg";

    /// <summary>The number tokens Moment turns into an ordinal with an <c>o</c>: <c>Do</c> is "11th".</summary>
    private static readonly HashSet<string> OrdinalTokens = new(StringComparer.Ordinal)
    {
        "D", "DD", "M", "MM",
    };

    /// <summary>A token somebody expected to work, and the one to write instead.</summary>
    public sealed record UnknownToken(string Text, string? Instead);

    private static string? TokenAt(string format, int i) =>
        Match(NamedFormats, format, i) ?? Match(Tokens, format, i);

    /// <summary>Whether the character at <paramref name="i"/> is a letter the formatter prints as text.</summary>
    private static bool IsWordLetter(string format, int i) =>
        i < format.Length
        && format[i] is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z')
        && TokenAt(format, i) is null;

    /// <summary>
    /// The whole run when <paramref name="token"/> is only the start of a longer one of the same
    /// letter, or null.
    /// </summary>
    /// <remarks>
    /// <c>DDD</c> is the day of the year in Moment and Java. Here it was read as <c>DD</c> and
    /// <c>D</c> and printed the day twice, <c>055</c>; <c>MMMMM</c> gave <c>March3</c> and
    /// <c>HHH</c> gave <c>077</c>.
    /// </remarks>
    private static string? LongerRun(string format, int at, string token)
    {
        char letter = token[0];
        int end = at;
        while (end < format.Length && format[end] == letter)
        {
            end++;
        }

        return token.All(c => c == letter) && end > at + token.Length ? format[at..end] : null;
    }

    /// <summary><c>LT</c> and <c>LTS</c>, which are the hour in Moment.</summary>
    /// <remarks>
    /// Here they were the date and a letter, <c>10/18/2024T</c>. A <c>T</c> with an hour after it
    /// stays the letter: <c>LTHH:mm</c>.
    /// </remarks>
    private static UnknownToken? LocalClock(string format, int at)
    {
        string rest = format.Substring(at);
        if (rest.StartsWith("LTS", StringComparison.Ordinal))
        {
            return new UnknownToken("LTS", "HH:mm:ss");
        }

        bool isLetter = !rest.StartsWith("LT", StringComparison.Ordinal)
            || rest.StartsWith("LTH", StringComparison.Ordinal)
            || rest.StartsWith("LTh", StringComparison.Ordinal);
        return isLetter ? null : new UnknownToken("LT", "HH:mm");
    }

    /// <summary>
    /// The first thing in a format that was written as a token and is not one.
    /// </summary>
    /// <remarks>
    /// The same walk the formatter does, so what is found here is exactly what would have been
    /// printed as literal text there. A near-miss token used to pass validation and then print
    /// itself: <c>hh:mm A</c> gave <c>hh:00 A</c>, <c>YYY</c> gave <c>24Y</c>, <c>DD.MM.yyyy</c>
    /// gave <c>28.11.yyyy</c>, and the run said nothing.
    /// </remarks>
    public static UnknownToken? FindUnknownToken(string format)
    {
        // Whether the character before `i` was a letter printed as text, so that `i` continues a
        // word rather than starting one.
        bool inWord = false;
        int i = 0;
        while (i < format.Length)
        {
            if (format[i] == '[')
            {
                int end = format.IndexOf(']', i + 1);
                if (end < 0)
                {
                    throw new ArgumentException($"date format: unterminated literal \"{format}\"");
                }

                i = end + 1;
                inWord = false;
                continue;
            }

            string? token = TokenAt(format, i);
            if (token == "L" && LocalClock(format, i) is { } clock)
            {
                return clock;
            }

            if (token is not null)
            {
                if (LongerRun(format, i, token) is { } run)
                {
                    return new UnknownToken(run, null);
                }

                i += token.Length;
                inWord = false;
                if (OrdinalTokens.Contains(token)
                    && i < format.Length
                    && format[i] == 'o'
                    && !IsWordLetter(format, i + 1))
                {
                    return new UnknownToken(token + "o", token);
                }

                continue;
            }

            char letter = format[i];
            if (TokenLetters.IndexOf(letter) >= 0)
            {
                // The whole run, so the message names what the writer typed rather than one letter.
                int end = i;
                while (end < format.Length && TokenLetters.IndexOf(format[end]) >= 0)
                {
                    end++;
                }

                return new UnknownToken(format.Substring(i, end - i), null);
            }

            if (!inWord && ForeignLetters.IndexOf(letter) >= 0)
            {
                int end = i;
                while (end < format.Length && format[end] == letter)
                {
                    end++;
                }

                if (!IsWordLetter(format, end))
                {
                    string run = format.Substring(i, end - i);
                    return new UnknownToken(
                        run, letter != 'y' ? null : run.Length == 2 ? "YY" : "YYYY");
                }
            }

            inWord = IsWordLetter(format, i);
            i += 1;
        }

        return null;
    }

    /// <summary>Hours and seconds: the company that makes a minutes token mean minutes.</summary>
    private static readonly HashSet<string> ClockTokens = new(StringComparer.Ordinal)
    {
        "HH", "H", "ss", "s", "SSS",
    };

    /// <summary>The named formats that print no time of day.</summary>
    private static readonly HashSet<string> DateOnlyNamed = new(StringComparer.Ordinal)
    {
        "L", "LL", "ISO",
    };

    /// <summary>The minutes token of a format that has no other clock in it, or <c>null</c>.</summary>
    /// <remarks>
    /// <c>mm</c> is minutes, while <c>%m</c> and a hand-written <c>yyyy-mm-dd</c> mean the month,
    /// so the lowercase month is an easy habit to bring in. A format with minutes and neither an
    /// hour nor a second beside them almost always means the month, and a date drawn without a time
    /// then prints month <c>00</c> on every row while the run says nothing. A clock part anywhere
    /// in the format, a named one included, means the minutes were meant. Walked the way <see
    /// cref="CheckFormat"/> walks, so a bracketed literal is never read as a token.
    /// </remarks>
    public static string? MinutesWithoutClock(string format)
    {
        string? minutes = null;
        int i = 0;
        while (i < format.Length)
        {
            if (format[i] == '[')
            {
                int end = format.IndexOf(']', i + 1);
                if (end < 0)
                {
                    return null;
                }

                i = end + 1;
                continue;
            }

            string? named = Match(NamedFormats, format, i);
            if (named is not null)
            {
                if (!DateOnlyNamed.Contains(named))
                {
                    return null;
                }

                i += named.Length;
                continue;
            }

            string? token = Match(Tokens, format, i);
            if (token is not null)
            {
                if (ClockTokens.Contains(token))
                {
                    return null;
                }

                if (minutes is null && token is "mm" or "m")
                {
                    minutes = token;
                }

                i += token.Length;
                continue;
            }

            i += 1;
        }

        return minutes;
    }

    /// <summary>
    /// How much of a date <paramref name="format"/> prints: 1 for the year alone, 2 for the year and
    /// the month, 3 for a whole day, then the hour, the minute, the second, and 7 for milliseconds.
    /// </summary>
    /// <remarks>
    /// 0 when what it prints does not name one moment, because a part is left out above one that is
    /// there: <c>DD.MM</c> could be a day of any year. A two-digit year names no year, and a weekday
    /// no date. Every locale's <c>L</c> and <c>LL</c> print a whole day and its <c>LLL</c> and
    /// <c>LLLL</c> the hour and the minute too, so the answer is the same in any language.
    /// </remarks>
    public static int PrintedParts(string format)
    {
        var printed = new bool[8];
        int i = 0;
        while (i < format.Length)
        {
            if (format[i] == '[')
            {
                int end = format.IndexOf(']', i + 1);
                if (end < 0)
                {
                    return 0;
                }

                i = end + 1;
                continue;
            }

            string? named = Match(NamedFormats, format, i);
            if (named is not null)
            {
                int upTo = DateOnlyNamed.Contains(named) ? 3 : named == "ISO_TIME" ? 6 : 5;
                Array.Fill(printed, true, 1, upTo);
                i += named.Length;
                continue;
            }

            string? token = Match(Tokens, format, i);
            if (token is null)
            {
                i += 1;
                continue;
            }

            printed[PartOf(token)] = true;
            i += token.Length;
        }

        int finest = 7;
        while (finest > 0 && !printed[finest])
        {
            finest--;
        }

        for (int part = 1; part <= finest; part++)
        {
            if (!printed[part])
            {
                return 0;
            }
        }

        return finest;
    }

    /// <summary>The part of a date a token prints, 0 for one that prints none of them.</summary>
    private static int PartOf(string token) => token switch
    {
        "YYYY" => 1,
        "MMMM" or "MMM" or "MM" or "M" => 2,
        "DD" or "D" => 3,
        "HH" or "H" => 4,
        "mm" or "m" => 5,
        "ss" or "s" => 6,
        "SSS" => 7,
        _ => 0,
    };

    /// <summary>Where <paramref name="letter"/> first stands outside <c>[literal text]</c>, or -1.</summary>
    private static int IndexOutside(string format, char letter)
    {
        bool literal = false;
        for (int i = 0; i < format.Length; i++)
        {
            char ch = format[i];
            if (ch == '[')
            {
                literal = true;
            }
            else if (ch == ']')
            {
                literal = false;
            }
            else if (!literal && ch == letter)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Does a locale's long date print the month and then the day, as Lithuanian does?</summary>
    private static bool MonthLeads(string longDate)
    {
        int month = IndexOutside(longDate, 'M');
        return month >= 0 && month < IndexOutside(longDate, 'D');
    }

    public static string Format(PlainDateTime value, string? format, string? localeName)
    {
        DateLocale locale = Locale(localeName);
        string expanded = Expand(format ?? "L", locale);

        var result = new StringBuilder();
        // Whether the month stands beside a day: one already rendered, or, in a locale whose own
        // long date puts the month first, one anywhere in the format. `MMMM` reads it to pick
        // between the month's two forms. See `Render`.
        bool besideDay = MonthLeads(locale.Formats["LL"]) && IndexOutside(expanded, 'D') >= 0;
        int i = 0;
        while (i < expanded.Length)
        {
            char ch = expanded[i];
            if (ch == '[')
            {
                int end = expanded.IndexOf(']', i + 1);
                if (end < 0)
                {
                    throw new ArgumentException(
                        $"date format: unterminated literal \"{expanded}\"");
                }

                result.Append(expanded, i + 1, end - i - 1);
                i = end + 1;
                continue;
            }

            string? token = null;
            foreach (string candidate in Tokens)
            {
                if (string.CompareOrdinal(expanded, i, candidate, 0, candidate.Length) == 0
                    && i + candidate.Length <= expanded.Length)
                {
                    token = candidate;
                    break;
                }
            }

            if (token is not null)
            {
                result.Append(Render(token, value, locale, besideDay));
                if (token is "D" or "DD")
                {
                    besideDay = true;
                }

                i += token.Length;
                continue;
            }

            result.Append(ch);
            i++;
        }

        return result.ToString();
    }

    /// <summary>The named formats, longest first — the order they have to be tried in.</summary>
    /// <remarks>
    /// <c>LLLL</c> before <c>LLL</c> before <c>LL</c> before <c>L</c>, and <c>ISO_TIME</c>
    /// before <c>ISO</c>, or a longer name is read as a shorter one followed by letters nobody
    /// asked for.
    /// </remarks>
    private static readonly string[] NamedFormats =
        { "LLLL", "LLL", "LL", "L", "ISO_TIME", "ISO" };

    /// <summary>
    /// The letters a TOKEN is spelled with, plus the two a reader arrives with from elsewhere.
    /// </summary>
    /// <remarks>
    /// <c>A</c>/<c>a</c> is Moment's AM/PM and <c>h</c> its 12-hour clock; TDC has neither, and
    /// a format carrying them was written by somebody expecting them to work. Letters outside
    /// this set — the <c>o</c> and <c>f</c> of <c>of</c>, the <c>t</c> and <c>e</c> of
    /// <c>date:</c> — are ordinary words, and a word beside a date is a reasonable thing to
    /// write unbracketed.
    /// </remarks>
    private const string TokenLetters = "YMDdHhmsSZAaL";

    private static string Named(string name, DateLocale locale) => name switch
    {
        "ISO" => "YYYY-MM-DD",
        "ISO_TIME" => "YYYY-MM-DDTHH:mm:ss",
        _ => locale.Formats[name],
    };

    /// <summary>Replace every named format with the tokens it stands for, once.</summary>
    /// <remarks>
    /// These are TOKENS, not whole formats: the reference table documents them beside
    /// <c>YYYY</c> and <c>MM</c>, and a reader who writes <c>LL [at] HH:mm</c> is owed the date
    /// the table promises. They used to be matched against the WHOLE format string, so
    /// <c>LL</c> alone worked and <c>LL HH:mm</c> printed the literal text <c>LL 00:00</c> —
    /// the config was accepted, the run succeeded, and the file was wrong.
    /// <para>
    /// Bracketed text is skipped, so <c>[LL]</c> stays the letters. The result is not expanded
    /// again: a locale's own <c>LL</c> is written in plain tokens, and a second pass could only
    /// find a name a locale had put there, which would be a loop rather than a feature.
    /// </para>
    /// </remarks>
    private static string Expand(string format, DateLocale locale)
    {
        var out_ = new System.Text.StringBuilder();
        int i = 0;
        while (i < format.Length)
        {
            if (format[i] == '[')
            {
                int end = format.IndexOf(']', i + 1);
                if (end < 0)
                {
                    // Left for the caller to report, so the message is the one it always was.
                    out_.Append(format, i, format.Length - i);
                    break;
                }

                out_.Append(format, i, end + 1 - i);
                i = end + 1;
                continue;
            }

            string? name = Match(NamedFormats, format, i);
            if (name is not null)
            {
                out_.Append(Named(name, locale));
                i += name.Length;
                continue;
            }

            out_.Append(format[i]);
            i += 1;
        }

        return out_.ToString();
    }

    /// <summary>The first candidate the format starts with at <paramref name="i"/>, or null.</summary>
    private static string? Match(string[] candidates, string format, int i)
    {
        foreach (string candidate in candidates)
        {
            if (string.CompareOrdinal(format, i, candidate, 0, candidate.Length) == 0
                && i + candidate.Length <= format.Length)
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>Renders one token. <paramref name="besideDay"/> selects the month form.</summary>
    /// <remarks>
    /// Half the world writes the month differently depending on whether a day number stands
    /// beside it. <c>MMMM</c> takes the in-date form when a day token came BEFORE it and the
    /// standalone form otherwise — the rule the reference applies, read off the format string
    /// alone so all five implementations agree:
    /// <c>D. MMMM YYYY</c> in-date (Czech, Finnish, Russian); <c>MMMM D, YYYY</c> standalone
    /// (English); <c>YYYY. MMMM D.</c> standalone (Hungarian, which wants the nominative);
    /// <c>dddd, D MMMM YYYY</c> in-date, because <c>dddd</c> is a weekday and not a day number. A
    /// locale whose own long date puts the month BEFORE the day (Lithuanian
    /// <c>2024 m. sausio 5 d.</c>) takes the in-date form whenever the format holds a day.
    /// </remarks>
    private static string Render(string token, PlainDateTime v, DateLocale locale, bool besideDay)
        => token switch
    {
        "YYYY" => Pad(v.Year, 4),
        "YY" => Pad(v.Year % 100, 2),
        "MMMM" => (besideDay && locale.MonthsInDate is not null ? locale.MonthsInDate : locale.Months)[v.Month - 1],
        // The same rule one size down: Russian writes `март` alone and `15 мар.` in a date.
        "MMM" => (besideDay && locale.MonthsShortInDate is not null ? locale.MonthsShortInDate : locale.MonthsShort)[v.Month - 1],
        "MM" => Pad(v.Month, 2),
        "M" => v.Month.ToString(CultureInfo.InvariantCulture),
        "DD" => Pad(v.Day, 2),
        "D" => v.Day.ToString(CultureInfo.InvariantCulture),
        "dddd" => locale.Weekdays[Calendar.Weekday(v)],
        "ddd" => locale.WeekdaysShort[Calendar.Weekday(v)],
        "HH" => Pad(v.Hour, 2),
        "H" => v.Hour.ToString(CultureInfo.InvariantCulture),
        "mm" => Pad(v.Minute, 2),
        "m" => v.Minute.ToString(CultureInfo.InvariantCulture),
        "ss" => Pad(v.Second, 2),
        "s" => v.Second.ToString(CultureInfo.InvariantCulture),
        "SSS" => Pad(v.Millisecond, 3),
        "Z" => "+00:00",
        "ZZ" => "+0000",
        _ => token,
    };

    private static string Pad(int value, int length) =>
        value.ToString(CultureInfo.InvariantCulture).PadLeft(length, '0');
}
