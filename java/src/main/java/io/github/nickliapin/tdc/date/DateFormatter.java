package io.github.nickliapin.tdc.date;

import java.util.List;
import java.util.Map;
import java.util.Set;

/**
 * The Moment-style formatting subset TDC uses.
 *
 * <p>Deliberately not {@code DateTimeFormatter}. The JDK's patterns differ from Moment's in
 * ways that would show up as wrong output rather than as an error — {@code DD} means day of
 * year in one and day of month in the other — and its locale data comes from the platform,
 * which would make the same seed print different month names on different machines. The names
 * live in {@link DateLocales}, byte for byte the same in every implementation.
 */
public final class DateFormatter {

  /** Longest first: {@code MMMM} must be recognised before {@code MMM} and {@code MM}. */
  private static final List<String> TOKENS =
      List.of(
          "YYYY", "MMMM", "dddd", "MMM", "ddd", "SSS", "YY", "MM", "DD", "HH", "mm", "ss", "ZZ",
          "M", "D", "H", "m", "s", "Z");

  /** One language's names and its shorthand formats. */
  public record DateLocale(
      List<String> months,
      List<String> monthsShort,
      List<String> weekdays,
      List<String> weekdaysShort,
      Map<String, String> formats,
      /**
       * The month as it is written WITH a day number beside it — Russian {@code январь} becomes
       * {@code 15 января}. {@code null} when the language does not distinguish the two, in which
       * case {@code months} serves for both.
       */
      List<String> monthsInDate,
      /**
       * The SHORT month beside a day number — the same split one size down. Russian abbreviates
       * {@code март} alone but {@code 15 мар.} in a date. {@code null} when the short forms do
       * not change, which is every built-in language but Russian.
       */
      List<String> monthsShortInDate) {

    /** The eighteen languages whose month has a single form. */
    public DateLocale(
        List<String> months,
        List<String> monthsShort,
        List<String> weekdays,
        List<String> weekdaysShort,
        Map<String, String> formats) {
      this(months, monthsShort, weekdays, weekdaysShort, formats, null, null);
    }

    /** A language whose full month changes beside a day number, and whose short one does not. */
    public DateLocale(
        List<String> months,
        List<String> monthsShort,
        List<String> weekdays,
        List<String> weekdaysShort,
        Map<String, String> formats,
        List<String> monthsInDate) {
      this(months, monthsShort, weekdays, weekdaysShort, formats, monthsInDate, null);
    }
  }

  private DateFormatter() {}

  public static DateLocale locale(String name) {
    return DateLocales.resolve(name);
  }

  /**
   * Letters that are tokens in Moment, Java or .NET and mean nothing here.
   *
   * <p>Refused only when a run of one of them stands on its own: {@code yyyy} and {@code Q} are,
   * {@code by} and {@code Week} are words. {@code e} is left out though Moment has it, because a
   * lone {@code e} is the "and" of Italian and Portuguese.
   */
  private static final String FOREIGN_LETTERS = "yQwWXxkEGg";

  /** The number tokens Moment turns into an ordinal with an {@code o}: {@code Do} is "11th". */
  private static final Set<String> ORDINAL_TOKENS = Set.of("D", "DD", "M", "MM");

  /** A token somebody expected to work, and the one to write instead ({@code null} for none). */
  public record UnknownToken(String text, String instead) {}

  private static String tokenAt(String format, int i) {
    String named = match(NAMED_FORMATS, format, i);
    return named != null ? named : match(TOKENS, format, i);
  }

  /** Whether the character at {@code i} is a letter the formatter prints as text. */
  private static boolean isWordLetter(String format, int i) {
    if (i >= format.length()) {
      return false;
    }
    char c = format.charAt(i);
    return ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) && tokenAt(format, i) == null;
  }

  /** Whether a format string is well formed, without a date to apply it to. */
  public static void checkFormat(String format) {
    UnknownToken unknown = unknownToken(format);
    if (unknown != null) {
      throw new IllegalArgumentException(
          "date format: \"" + unknown.text() + "\" is not a token — write it as ["
              + unknown.text() + "] if it is meant to be literal text");
    }
  }

  /**
   * The first thing in a format that was written as a token and is not one, or {@code null}.
   *
   * <p>The same walk the formatter does, so what is found here is exactly what would have been
   * printed as literal text there. A near-miss token used to pass validation and then print
   * itself: {@code hh:mm A} gave {@code hh:00 A}, {@code YYY} gave {@code 24Y}, {@code DD.MM.yyyy}
   * gave {@code 28.11.yyyy}, and the run said nothing.
   */
  public static UnknownToken unknownToken(String format) {
    // Whether the character before `i` was a letter printed as text, so that `i` continues a
    // word rather than starting one.
    boolean inWord = false;
    int i = 0;
    while (i < format.length()) {
      if (format.charAt(i) == '[') {
        int end = format.indexOf(']', i + 1);
        if (end < 0) {
          throw new IllegalArgumentException(
              "date format: unterminated literal \"" + format + "\"");
        }
        i = end + 1;
        inWord = false;
        continue;
      }
      String token = tokenAt(format, i);
      UnknownToken clock = "L".equals(token) ? localClock(format, i) : null;
      if (clock != null) {
        return clock;
      }
      if (token != null) {
        String run = longerRun(format, i, token);
        if (run != null) {
          return new UnknownToken(run, null);
        }
        i += token.length();
        inWord = false;
        if (ORDINAL_TOKENS.contains(token)
            && format.startsWith("o", i)
            && !isWordLetter(format, i + 1)) {
          return new UnknownToken(token + "o", token);
        }
        continue;
      }
      char letter = format.charAt(i);
      if (TOKEN_LETTERS.indexOf(letter) >= 0) {
        // The whole run, so the message names what the writer typed rather than one letter.
        int end = i;
        while (end < format.length() && TOKEN_LETTERS.indexOf(format.charAt(end)) >= 0) {
          end++;
        }
        return new UnknownToken(format.substring(i, end), null);
      }
      if (!inWord && FOREIGN_LETTERS.indexOf(letter) >= 0) {
        int end = i;
        while (end < format.length() && format.charAt(end) == letter) {
          end++;
        }
        if (!isWordLetter(format, end)) {
          String run = format.substring(i, end);
          return new UnknownToken(
              run, letter != 'y' ? null : run.length() == 2 ? "YY" : "YYYY");
        }
      }
      inWord = isWordLetter(format, i);
      i += 1;
    }
    return null;
  }

  /**
   * {@code LT} and {@code LTS}, which are the hour in Moment. Here they were the date and a letter,
   * {@code 10/18/2024T}. A {@code T} with an hour after it stays the letter: {@code LTHH:mm}.
   */
  private static UnknownToken localClock(String format, int at) {
    if (format.startsWith("LTS", at)) {
      return new UnknownToken("LTS", "HH:mm:ss");
    }
    if (!format.startsWith("LT", at)
        || format.startsWith("H", at + 2)
        || format.startsWith("h", at + 2)) {
      return null;
    }
    return new UnknownToken("LT", "HH:mm");
  }

  /**
   * The whole run when {@code token} is only the start of a longer one of the same letter, or
   * {@code null}.
   *
   * <p>{@code DDD} is the day of the year in Moment and Java. Here it was read as {@code DD} and
   * {@code D} and printed the day twice, {@code 055}; {@code MMMMM} gave {@code March3} and
   * {@code HHH} gave {@code 077}.
   */
  private static String longerRun(String format, int at, String token) {
    char letter = token.charAt(0);
    int end = at;
    while (end < format.length() && format.charAt(end) == letter) {
      end++;
    }
    boolean oneLetter = token.chars().allMatch(c -> c == letter);
    return oneLetter && end > at + token.length() ? format.substring(at, end) : null;
  }

  /** Hours and seconds: the company that makes a minutes token mean minutes. */
  private static final Set<String> CLOCK_TOKENS = Set.of("HH", "H", "ss", "s", "SSS");

  /** The named formats that print no time of day. */
  private static final Set<String> DATE_ONLY_NAMED = Set.of("L", "LL", "ISO");

  /**
   * The minutes token of a format that has no other clock in it, or {@code null}.
   *
   * <p>{@code mm} is minutes, while {@code %m} and a hand-written {@code yyyy-mm-dd} mean the
   * month, so the lowercase month is an easy habit to bring in. A format with minutes and neither
   * an hour nor a second beside them almost always means the month, and a date drawn without a time
   * then prints month {@code 00} on every row while the run says nothing. A clock part anywhere in
   * the format, a named one included, means the minutes were meant. Walked the way {@link
   * #checkFormat} walks, so a bracketed literal is never read as a token.
   */
  public static String minutesWithoutClock(String format) {
    String minutes = null;
    int i = 0;
    while (i < format.length()) {
      if (format.charAt(i) == '[') {
        int end = format.indexOf(']', i + 1);
        if (end < 0) {
          return null;
        }
        i = end + 1;
        continue;
      }
      String named = match(NAMED_FORMATS, format, i);
      if (named != null) {
        if (!DATE_ONLY_NAMED.contains(named)) {
          return null;
        }
        i += named.length();
        continue;
      }
      String token = match(TOKENS, format, i);
      if (token != null) {
        if (CLOCK_TOKENS.contains(token)) {
          return null;
        }
        if (minutes == null && (token.equals("mm") || token.equals("m"))) {
          minutes = token;
        }
        i += token.length();
        continue;
      }
      i += 1;
    }
    return minutes;
  }

  /**
   * How much of a date {@code format} prints: 1 for the year alone, 2 for the year and the month, 3
   * for a whole day, then the hour, the minute, the second, and 7 for milliseconds. 0 when what it
   * prints does not name one moment, because a part is left out above one that is there: {@code
   * DD.MM} could be a day of any year. A two-digit year names no year, and a weekday no date.
   *
   * <p>Every locale's {@code L} and {@code LL} print a whole day and its {@code LLL} and {@code
   * LLLL} the hour and the minute too, so the answer is the same in any language.
   */
  public static int printedParts(String format) {
    boolean[] printed = new boolean[8];
    int i = 0;
    while (i < format.length()) {
      if (format.charAt(i) == '[') {
        int end = format.indexOf(']', i + 1);
        if (end < 0) {
          return 0;
        }
        i = end + 1;
        continue;
      }
      String named = match(NAMED_FORMATS, format, i);
      if (named != null) {
        int upTo = DATE_ONLY_NAMED.contains(named) ? 3 : named.equals("ISO_TIME") ? 6 : 5;
        for (int part = 1; part <= upTo; part++) {
          printed[part] = true;
        }
        i += named.length();
        continue;
      }
      String token = match(TOKENS, format, i);
      if (token == null) {
        i += 1;
        continue;
      }
      printed[partOf(token)] = true;
      i += token.length();
    }
    int finest = 7;
    while (finest > 0 && !printed[finest]) {
      finest--;
    }
    for (int part = 1; part <= finest; part++) {
      if (!printed[part]) {
        return 0;
      }
    }
    return finest;
  }

  /** The part of a date a token prints, 0 for one that prints none of them. */
  private static int partOf(String token) {
    return switch (token) {
      case "YYYY" -> 1;
      case "MMMM", "MMM", "MM", "M" -> 2;
      case "DD", "D" -> 3;
      case "HH", "H" -> 4;
      case "mm", "m" -> 5;
      case "ss", "s" -> 6;
      case "SSS" -> 7;
      default -> 0;
    };
  }

  /** Where {@code letter} first stands outside {@code [literal text]}, or -1. */
  private static int indexOutside(String format, char letter) {
    boolean literal = false;
    for (int i = 0; i < format.length(); i++) {
      char ch = format.charAt(i);
      if (ch == '[') {
        literal = true;
      } else if (ch == ']') {
        literal = false;
      } else if (!literal && ch == letter) {
        return i;
      }
    }
    return -1;
  }

  /** Does a locale's long date print the month and then the day, as Lithuanian does? */
  private static boolean monthLeads(String longDate) {
    int month = indexOutside(longDate, 'M');
    return month >= 0 && month < indexOutside(longDate, 'D');
  }

  public static String format(PlainDateTime value, String format, String localeName) {
    DateLocale locale = locale(localeName);
    String expanded = expand(format == null ? "L" : format, locale);

    StringBuilder out = new StringBuilder();
    // Whether the month stands beside a day: one already rendered, or, in a locale whose own long
    // date puts the month first, one anywhere in the format. `MMMM` reads it to pick between the
    // month's two forms. See `render`.
    boolean besideDay = monthLeads(locale.formats().get("LL")) && indexOutside(expanded, 'D') >= 0;
    int i = 0;
    while (i < expanded.length()) {
      char ch = expanded.charAt(i);
      if (ch == '[') {
        int end = expanded.indexOf(']', i + 1);
        if (end < 0) {
          throw new IllegalArgumentException("date format: unterminated literal \"" + expanded + "\"");
        }
        out.append(expanded, i + 1, end);
        i = end + 1;
        continue;
      }
      String token = null;
      for (String candidate : TOKENS) {
        if (expanded.startsWith(candidate, i)) {
          token = candidate;
          break;
        }
      }
      if (token != null) {
        out.append(render(token, value, locale, besideDay));
        if (token.equals("D") || token.equals("DD")) {
          besideDay = true;
        }
        i += token.length();
        continue;
      }
      out.append(ch);
      i++;
    }
    return out.toString();
  }

  /**
   * The named formats, longest first — the order they have to be tried in.
   *
   * <p>{@code LLLL} before {@code LLL} before {@code LL} before {@code L}, and
   * {@code ISO_TIME} before {@code ISO}, or a longer name is read as a shorter one followed
   * by letters nobody asked for.
   */
  private static final List<String> NAMED_FORMATS =
      List.of("LLLL", "LLL", "LL", "L", "ISO_TIME", "ISO");

  /**
   * The letters a TOKEN is spelled with, plus the two a reader arrives with from elsewhere.
   *
   * <p>{@code A}/{@code a} is Moment's AM/PM and {@code h} its 12-hour clock; TDC has neither,
   * and a format carrying them was written by somebody expecting them to work. Letters outside
   * this set — the {@code o} and {@code f} of {@code of}, the {@code t} and {@code e} of
   * {@code date:} — are ordinary words, and a word beside a date is a reasonable thing to
   * write unbracketed.
   */
  private static final String TOKEN_LETTERS = "YMDdHhmsSZAaL";

  private static String named(String name, DateLocale locale) {
    return switch (name) {
      case "ISO" -> "YYYY-MM-DD";
      case "ISO_TIME" -> "YYYY-MM-DDTHH:mm:ss";
      default -> locale.formats().get(name);
    };
  }

  /**
   * Replace every named format with the tokens it stands for, once.
   *
   * <p>These are TOKENS, not whole formats: the reference table documents them beside
   * {@code YYYY} and {@code MM}, and a reader who writes {@code LL [at] HH:mm} is owed the
   * date the table promises. They used to be matched against the WHOLE format string, so
   * {@code LL} alone worked and {@code LL HH:mm} printed the literal text {@code LL 00:00} —
   * the config was accepted, the run succeeded, and the file was wrong.
   *
   * <p>Bracketed text is skipped, so {@code [LL]} stays the letters. The result is not
   * expanded again: a locale's own {@code LL} is written in plain tokens, and a second pass
   * could only find a name a locale had put there, which would be a loop rather than a
   * feature.
   */
  private static String expand(String format, DateLocale locale) {
    StringBuilder out = new StringBuilder();
    int i = 0;
    while (i < format.length()) {
      if (format.charAt(i) == '[') {
        int end = format.indexOf(']', i + 1);
        if (end < 0) {
          // Left for the caller to report, so the message is the one it always was.
          out.append(format, i, format.length());
          break;
        }
        out.append(format, i, end + 1);
        i = end + 1;
        continue;
      }
      String name = match(NAMED_FORMATS, format, i);
      if (name != null) {
        out.append(named(name, locale));
        i += name.length();
        continue;
      }
      out.append(format.charAt(i));
      i += 1;
    }
    return out.toString();
  }

  /** The first candidate the format starts with at {@code i}, or null. */
  private static String match(List<String> candidates, String format, int i) {
    for (String candidate : candidates) {
      if (format.startsWith(candidate, i)) {
        return candidate;
      }
    }
    return null;
  }

  /**
   * Renders one token. {@code besideDay} selects the month form.
   *
   * <p>Half the world writes the month differently depending on whether a day number stands beside
   * it. {@code MMMM} takes the in-date form when a day token came BEFORE it and the standalone form
   * otherwise — the rule the reference applies, read off the format string alone so all five
   * implementations agree: {@code D. MMMM YYYY} in-date (Czech, Finnish, Russian);
   * {@code MMMM D, YYYY} standalone (English); {@code YYYY. MMMM D.} standalone (Hungarian, which
   * wants the nominative); {@code dddd, D MMMM YYYY} in-date, because {@code dddd} is a weekday and
   * not a day number. A locale whose own long date puts the month BEFORE the day (Lithuanian {@code
   * 2024 m. sausio 5 d.}) takes the in-date form whenever the format holds a day, on either side.
   */
  private static String render(
      String token, PlainDateTime v, DateLocale locale, boolean besideDay) {
    return switch (token) {
      case "YYYY" -> pad(v.year(), 4);
      case "YY" -> pad(v.year() % 100, 2);
      case "MMMM" ->
          (besideDay && locale.monthsInDate() != null ? locale.monthsInDate() : locale.months())
              .get(v.month() - 1);
      // The same rule one size down: Russian writes `март` alone and `15 мар.` in a date.
      case "MMM" ->
          (besideDay && locale.monthsShortInDate() != null
                  ? locale.monthsShortInDate()
                  : locale.monthsShort())
              .get(v.month() - 1);
      case "MM" -> pad(v.month(), 2);
      case "M" -> String.valueOf(v.month());
      case "DD" -> pad(v.day(), 2);
      case "D" -> String.valueOf(v.day());
      case "dddd" -> locale.weekdays().get(Calendar.weekday(v));
      case "ddd" -> locale.weekdaysShort().get(Calendar.weekday(v));
      case "HH" -> pad(v.hour(), 2);
      case "H" -> String.valueOf(v.hour());
      case "mm" -> pad(v.minute(), 2);
      case "m" -> String.valueOf(v.minute());
      case "ss" -> pad(v.second(), 2);
      case "s" -> String.valueOf(v.second());
      case "SSS" -> pad(v.millisecond(), 3);
      case "Z" -> "+00:00";
      case "ZZ" -> "+0000";
      default -> token;
    };
  }

  private static String pad(int value, int length) {
    String s = String.valueOf(value);
    return s.length() >= length ? s : "0".repeat(length - s.length()) + s;
  }
}
