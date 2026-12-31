package io.github.nickliapin.tdc.date;

import io.github.nickliapin.tdc.format.Whitespace;
import java.util.ArrayList;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Set;

/**
 * Walking a date range instead of drawing from it: {@code step=} and {@code weekdays=}.
 *
 * <p>A step is EITHER a fixed span or a calendar span, and never both. The distinction is not
 * pedantry: {@code 15m} is always 900 000 milliseconds, while {@code 1mo} is 28, 29, 30 or 31
 * days depending on where you start. They compose within their own group — {@code 1h30m},
 * {@code 1y6mo} — and refuse to compose across it, because "one month and fifteen days" depends
 * on which is applied first, and a config whose meaning turns on an invisible ordering is worse
 * than one that will not parse. Allowing the mix later is easy; changing what it already means is
 * not.
 */
public final class DateStep {

  private static final long MS_PER_SECOND = 1000L;

  /**
   * The longest step, in milliseconds or months: 285 thousand years. Past the whole numbers a
   * double holds the five implementations would each walk it their own way.
   */
  private static final long MAX_SAFE = 9_007_199_254_740_991L;

  /** How far one row advances: milliseconds, or months. Exactly one is non-zero. */
  public record Spec(long ms, long months) {}

  /** Why a {@code step=} was refused, or the step it means. */
  public record Result(Spec step, Reason reason) {
    public boolean ok() {
      return step != null;
    }
  }

  /** The two ways a step can fail, which read differently because they ARE different. */
  public enum Reason {
    /** A spelling this notation does not have. */
    SYNTAX,
    /** A calendar unit and a fixed one in the same step. */
    MIXED
  }

  /** What a {@code step=} may say, for a diagnostic to quote. */
  public static final String STEP_SYNTAX = "15m, 1h30m, 2d, 3mo, 1y — units s, m, h, d, w, mo, y";

  /** The default step of a walked axis: one day. */
  public static final Spec DEFAULT_STEP = new Spec(Calendar.MS_PER_DAY, 0);

  /** The weekday names a filter may use, Sunday first. */
  public static final List<String> WEEKDAY_NAMES =
      List.of("sun", "mon", "tue", "wed", "thu", "fri", "sat");

  private DateStep() {}

  /**
   * Milliseconds in a fixed unit, or {@code -1}. {@code m} is MINUTE, as it is everywhere this
   * notation is used.
   */
  private static long fixedUnitMs(String unit) {
    return switch (unit) {
      case "s" -> MS_PER_SECOND;
      case "m" -> 60 * MS_PER_SECOND;
      case "h" -> 3600 * MS_PER_SECOND;
      case "d" -> Calendar.MS_PER_DAY;
      case "w" -> 7 * Calendar.MS_PER_DAY;
      default -> -1;
    };
  }

  /**
   * Months in a calendar unit, or {@code -1}.
   *
   * <p>{@code mo} rather than {@code m} because {@code m} is already the minute, and rather than
   * {@code M} because the difference between three minutes and three months would then rest on
   * the case of one letter — a distinction no reader checks and no tool that normalizes case
   * preserves.
   */
  private static long calendarUnitMonths(String unit) {
    return switch (unit) {
      case "mo" -> 1;
      case "y" -> 12;
      default -> -1;
    };
  }

  /**
   * {@code step="15m"}, {@code step="1h30m"}, {@code step="3mo"}, {@code step="2"}.
   *
   * <p>A bare number means DAYS, the default unit, so {@code step="2"} is every other day. A unit
   * may appear once: {@code 1h30m1h} is a typo, and summing it would hide the typo rather than
   * report it.
   */
  public static Result parseStep(String raw) {
    String value = raw == null ? "" : Whitespace.trim(raw).toLowerCase(java.util.Locale.ROOT);
    if (value.isEmpty()) {
      return new Result(DEFAULT_STEP, null);
    }
    if (value.chars().allMatch(DateStep::isDigit)) {
      long days;
      try {
        days = Long.parseLong(value);
      } catch (NumberFormatException e) {
        return new Result(null, Reason.SYNTAX);
      }
      return days >= 1 && days <= MAX_SAFE / Calendar.MS_PER_DAY
          ? new Result(new Spec(days * Calendar.MS_PER_DAY, 0), null)
          : new Result(null, Reason.SYNTAX);
    }

    long ms = 0;
    long months = 0;
    Set<String> seen = new LinkedHashSet<>();
    int at = 0;
    while (at < value.length()) {
      int digitsFrom = at;
      while (at < value.length() && isDigit(value.charAt(at))) {
        at++;
      }
      if (at == digitsFrom) {
        return new Result(null, Reason.SYNTAX);
      }
      long count;
      try {
        count = Long.parseLong(value.substring(digitsFrom, at));
      } catch (NumberFormatException e) {
        return new Result(null, Reason.SYNTAX);
      }

      int unitFrom = at;
      while (at < value.length() && Character.isLetter(value.charAt(at))) {
        at++;
      }
      String unit = value.substring(unitFrom, at);
      if (unit.isEmpty() || !seen.add(unit)) {
        return new Result(null, Reason.SYNTAX);
      }

      long fixed = fixedUnitMs(unit);
      long calendar = calendarUnitMonths(unit);
      if (fixed < 0 && calendar < 0) {
        return new Result(null, Reason.SYNTAX);
      }
      if (count > MAX_SAFE / Math.max(fixed, calendar)) {
        return new Result(null, Reason.SYNTAX);
      }
      if (fixed >= 0) {
        ms += count * fixed;
      } else {
        months += count * calendar;
      }
      if (ms + months > MAX_SAFE) {
        return new Result(null, Reason.SYNTAX);
      }
    }

    if (ms > 0 && months > 0) {
      return new Result(null, Reason.MIXED);
    }
    if (ms == 0 && months == 0) {
      return new Result(null, Reason.SYNTAX);
    }
    return new Result(new Spec(ms, months), null);
  }

  /**
   * {@code start} advanced by {@code n} steps.
   *
   * <p>A calendar month has no fixed length, so stepping by month or year keeps the DAY OF MONTH
   * and clamps it to the last day of a shorter one: 31 January plus one month is 28 February, not
   * 3 March. That is the same rule {@link Calendar#subtractUtcYears} already applies to {@code
   * person.b_day}, so the engine answers one way about calendars rather than two.
   */
  public static PlainDateTime addStep(PlainDateTime start, Spec step, long n) {
    if (step.months() == 0) {
      // A distance read from a column can be past what a long holds, and a wrapped sum lands on an
      // ordinary-looking date. Held far outside the calendar instead, where the caller refuses it.
      long far = Long.MAX_VALUE / 4;
      long most = step.ms() == 0 ? far : far / step.ms();
      long moved = n > most ? far : n < -most ? -far : n * step.ms();
      return Calendar.fromEpochMillis(Calendar.toEpochMillis(start) + moved);
    }
    long months = (long) start.year() * 12 + (start.month() - 1) + n * step.months();
    // Kept past the end of the calendar, where the caller looks for it, and not wrapped back in.
    int year = (int) Math.max(-1_000_000, Math.min(1_000_000, Math.floorDiv(months, 12)));
    int month = (int) Math.floorMod(months, 12) + 1;
    return new PlainDateTime(
        year,
        month,
        Math.min(start.day(), Calendar.daysInMonth(year, month)),
        start.hour(),
        start.minute(),
        start.second(),
        start.millisecond());
  }

  /**
   * How many steps fit in {@code start..end}, counting both ends.
   *
   * <p>Computed rather than counted, because a second-by-second span of a century is a number no
   * loop should walk. A fixed step divides; a calendar one is estimated from the month difference
   * and corrected by at most one, which is what the clamping in {@link #addStep} can cost.
   */
  public static long stepsBetween(PlainDateTime start, PlainDateTime end, Spec step) {
    if (step.months() == 0) {
      long span = Calendar.toEpochMillis(end) - Calendar.toEpochMillis(start);
      return span < 0 ? 1 : span / step.ms() + 1;
    }
    long months = (long) (end.year() - start.year()) * 12 + end.month() - start.month();
    long n = Math.floorDiv(months, step.months());
    if (n < 0) {
      return 1;
    }
    if (Calendar.toEpochMillis(addStep(start, step, n)) > Calendar.toEpochMillis(end)) {
      n--;
    }
    return n + 1;
  }

  /**
   * True when every row of this step lands on the same weekday.
   *
   * <p>A calendar step does, and so does any whole number of weeks — {@code 14d} as much as
   * {@code 2w}, which a test on the unit's NAME would have missed. A weekday filter over such a
   * step matches every row or none, so it is refused rather than silently producing a full column
   * or an empty one.
   */
  public static boolean fixesWeekday(Spec step) {
    return step.months() > 0 || step.ms() % (7 * Calendar.MS_PER_DAY) == 0;
  }

  /**
   * {@code weekdays="mon..fri"} or {@code weekdays="sun,wed"} — which weekdays an axis keeps.
   *
   * <p>{@code ..} is the range operator everywhere else in the language, so it is the range
   * operator here. A SPAN wraps: {@code fri..mon} is Friday, Saturday, Sunday, Monday, because a
   * week is a circle and refusing to go round it would make half the spans unwritable. Returns
   * {@code null} on a name it does not know, so the caller can say which.
   */
  public static boolean[] parseWeekdays(String raw) {
    String value = raw == null ? "" : Whitespace.trim(raw).toLowerCase(java.util.Locale.ROOT);
    if (value.isEmpty()) {
      return null;
    }
    boolean[] keep = new boolean[7];
    for (String part : value.split(",", -1)) {
      String span = Whitespace.trim(part);
      if (span.isEmpty()) {
        return null;
      }
      int at = span.indexOf("..");
      if (at < 0) {
        int i = WEEKDAY_NAMES.indexOf(span);
        if (i < 0) {
          return null;
        }
        keep[i] = true;
        continue;
      }
      int first = WEEKDAY_NAMES.indexOf(Whitespace.trim(span.substring(0, at)));
      int last = WEEKDAY_NAMES.indexOf(Whitespace.trim(span.substring(at + 2)));
      if (first < 0 || last < 0) {
        return null;
      }
      for (int day = first; ; day = (day + 1) % 7) {
        keep[day] = true;
        if (day == last) {
          break;
        }
      }
    }
    return keep;
  }

  /** Which offsets within one cycle a weekday filter keeps, found once and then indexed. */
  public static List<Long> keptOffsets(PlainDateTime start, Spec step, boolean[] keep, long perCycle) {
    List<Long> offsets = new ArrayList<>();
    for (long i = 0; i < perCycle; i++) {
      if (keep[Calendar.weekday(addStep(start, step, i))]) {
        offsets.add(i);
      }
    }
    return offsets;
  }

  /** A drawn offset: {@code lo..hi} steps of one unit. {@code lo == hi} is a fixed offset. */
  public record OffsetSpec(long lo, long hi, Spec unit) {}

  /** Why a {@code plus=} was refused. */
  public enum OffsetReason {
    /** A spelling this notation does not have. */
    SYNTAX,
    /** The low bound is above the high one. */
    ORDER
  }

  /** Either the offset, or why it was refused. {@code why} is null on success. */
  public record OffsetResult(OffsetSpec offset, OffsetReason why) {
    public boolean ok() {
      return offset != null;
    }
  }

  /** What a {@code plus=} may say, for a diagnostic to quote. */
  public static final String OFFSET_SYNTAX =
      "7d, 3..10d, 1..3mo, -5..-1d, or a column holding the number: Dur m — "
          + "units s, m, h, d, w, mo, y";

  /**
   * {@code plus="Dur m"}: the distance read from a column, row by row, in one unit.
   *
   * @param sign {@code -1} for {@code plus="-Lead d"}, which measures backwards
   */
  public record ColumnOffset(String column, long sign, Spec unit) {}

  /** ASCII classes and no CASE_INSENSITIVE, so the five implementations' regex engines agree. */
  private static final java.util.regex.Pattern COLUMN_OFFSET =
      java.util.regex.Pattern.compile(
          "^(-?)([A-Za-z_][A-Za-z0-9_.]*)(?: +([Mm][Oo]|[SsMmHhDdWwYy]))?$");

  /**
   * {@code plus="Dur m"}, {@code plus="-Lead d"}, {@code plus="Shift.hours h"} — how far, from a
   * column.
   *
   * <p>The end of an appointment is its start plus ITS OWN length, and a length that differs per
   * row could not be said: a literal is the same distance on every row, and a range is drawn, not
   * read. A name followed by a unit reads the distance from that column instead. A bare name means
   * days, as a bare number does. Null when {@code raw} is not this shape — it may still be a
   * literal, which {@link #parseOffset} reads first.
   */
  public static ColumnOffset parseColumnOffset(String raw) {
    java.util.regex.Matcher shape = COLUMN_OFFSET.matcher(raw == null ? "" : Whitespace.trim(raw));
    if (!shape.matches()) {
      return null;
    }
    String unitName =
        shape.group(3) == null ? "d" : shape.group(3).toLowerCase(java.util.Locale.ROOT);
    long fixed = fixedUnitMs(unitName);
    long calendar = calendarUnitMonths(unitName);
    if (fixed < 0 && calendar < 0) {
      return null;
    }
    Spec unit = fixed >= 0 ? new Spec(fixed, 0) : new Spec(0, calendar);
    return new ColumnOffset(shape.group(2), "-".equals(shape.group(1)) ? -1 : 1, unit);
  }

  /**
   * {@code plus="3..10d"}, {@code plus="7d"}, {@code plus="-5..-1d"}, {@code plus="1..3mo"}.
   *
   * <p>A bare number means DAYS, matching {@code step=}. The low bound may not exceed the high
   * one: {@code 10..3d} is a typo, and silently swapping it would hide the typo rather than
   * report it.
   *
   * <p>The unit sits at the end rather than on both sides because {@code 3d..10d} invites two
   * DIFFERENT units, and "three days to two months" has no whole number of steps to draw.
   */
  public static OffsetResult parseOffset(String raw) {
    String value = raw == null ? "" : Whitespace.trim(raw).toLowerCase(java.util.Locale.ROOT);
    if (value.isEmpty()) {
      return new OffsetResult(null, OffsetReason.SYNTAX);
    }

    // The unit, if any, is the trailing run of letters; the rest is `lo` or `lo..hi`.
    int split = value.length();
    for (int i = 0; i < value.length(); i++) {
      char c = value.charAt(i);
      if (c >= 'a' && c <= 'z') {
        split = i;
        break;
      }
    }

    String numbers = value.substring(0, split);
    String unitName = split == value.length() ? "d" : value.substring(split);

    int dots = numbers.indexOf("..");
    String loText = dots < 0 ? numbers : numbers.substring(0, dots);
    String hiText = dots < 0 ? numbers : numbers.substring(dots + 2);
    Long lo = bound(loText);
    Long hi = bound(hiText);
    if (lo == null || hi == null) {
      return new OffsetResult(null, OffsetReason.SYNTAX);
    }
    if (lo > hi) {
      return new OffsetResult(null, OffsetReason.ORDER);
    }

    // Both lookups answer -1 for a unit this notation does not have, which is why the guard reads
    // that way rather than testing for zero: a zero-length step is not the failure.
    long fixed = fixedUnitMs(unitName);
    long calendar = calendarUnitMonths(unitName);
    if (fixed < 0 && calendar < 0) {
      return new OffsetResult(null, OffsetReason.SYNTAX);
    }
    if (Math.max(Math.abs(lo), Math.abs(hi)) > MAX_SAFE / Math.max(fixed, calendar)) {
      return new OffsetResult(null, OffsetReason.SYNTAX);
    }

    Spec unit = fixed >= 0 ? new Spec(fixed, 0) : new Spec(0, calendar);
    return new OffsetResult(new OffsetSpec(lo, hi, unit), null);
  }

  /** One bound of an offset: an optional minus and at least one digit, nothing else. */
  private static Long bound(String text) {
    String digits = text.startsWith("-") ? text.substring(1) : text;
    if (digits.isEmpty()) {
      return null;
    }
    for (int i = 0; i < digits.length(); i++) {
      char c = digits.charAt(i);
      if (c < '0' || c > '9') {
        return null;
      }
    }
    try {
      long value = Long.parseLong(text);
      return value < -MAX_SAFE || value > MAX_SAFE ? null : (Long) value;
    } catch (NumberFormatException e) {
      return null;
    }
  }

  /** 0 to 9: {@code Character.isDigit} also takes the digits of other scripts. */
  private static boolean isDigit(int c) {
    return c >= '0' && c <= '9';
  }

  /** The source date moved by {@code n} steps of the offset's unit. */
  public static PlainDateTime applyOffset(PlainDateTime start, OffsetSpec offset, long n) {
    return addStep(start, offset.unit(), n);
  }
}
