package io.github.nickliapin.tdc.expr;

import io.github.nickliapin.tdc.date.Calendar;
import io.github.nickliapin.tdc.date.PlainDateTime;
import io.github.nickliapin.tdc.format.Whitespace;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * The date a text names, when it is written year first — what {@code <}, {@code >}, {@code <=} and
 * {@code >=} compare two dates by.
 *
 * <p>{@code 2024-02-27}, {@code 2024/02/27} and {@code 2024.02.27}, alone or followed by a time:
 * {@code 2024-02-27 10:30}, {@code 2024-02-27T10:30:15.250Z}, {@code 2024-02-27T10:30+02:00}. No
 * other spelling is read. {@code 03/04/2024} is the third of April in one country and the fourth of
 * March in another, and a guess would put rows in the wrong order without a word.
 *
 * @param seconds whole seconds since 1970 in UTC
 * @param nanos the nanoseconds after them
 */
public record Moment(long seconds, int nanos) implements Comparable<Moment> {

  private static final Pattern YEAR_FIRST =
      Pattern.compile(
          "([0-9]{4})([./-])([0-9]{2})\\2([0-9]{2})"
              + "(?:[T ]([0-9]{2}):([0-9]{2})(?::([0-9]{2})(?:\\.([0-9]{1,9}))?)?"
              + "(?: ?(Z|[+-][0-9]{2}:?[0-9]{2}))?)?");

  /** The moment {@code text} names, or {@code null} when it is no date written year first. */
  public static Moment of(String text) {
    Matcher match = YEAR_FIRST.matcher(Whitespace.trim(text));
    if (!match.matches()) {
      return null;
    }
    int year = part(match, 1);
    int month = part(match, 3);
    int day = part(match, 4);
    int hour = part(match, 5);
    int minute = part(match, 6);
    int second = part(match, 7);
    if (year < 1 || month < 1 || month > 12 || day < 1 || day > Calendar.daysInMonth(year, month)) {
      return null;
    }
    Integer ahead = secondsAhead(match.group(9));
    if (hour > 23 || minute > 59 || second > 59 || ahead == null) {
      return null;
    }
    PlainDateTime local = new PlainDateTime(year, month, day, hour, minute, second, 0);
    String fraction = match.group(8) == null ? "" : match.group(8);
    int nanos = Integer.parseInt(fraction + "0".repeat(9 - fraction.length()));
    return new Moment(Calendar.toEpochMillis(local) / 1000 - ahead, nanos);
  }

  @Override
  public int compareTo(Moment other) {
    int first = Long.compare(seconds, other.seconds);
    return first != 0 ? first : Integer.compare(nanos, other.nanos);
  }

  private static int part(Matcher match, int group) {
    return match.group(group) == null ? 0 : Integer.parseInt(match.group(group));
  }

  /** How far ahead of UTC {@code +02:00} is, in seconds. A time without a zone is in UTC. */
  private static Integer secondsAhead(String zone) {
    if (zone == null || zone.equals("Z")) {
      return 0;
    }
    int hours = Integer.parseInt(zone.substring(1, 3));
    int minutes = Integer.parseInt(zone.substring(zone.length() - 2));
    if (hours > 23 || minutes > 59) {
      return null;
    }
    return (zone.charAt(0) == '-' ? -1 : 1) * (hours * 3600 + minutes * 60);
  }
}
