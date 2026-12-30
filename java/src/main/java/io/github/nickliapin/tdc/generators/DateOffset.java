package io.github.nickliapin.tdc.generators;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.date.Calendar;
import io.github.nickliapin.tdc.date.DateFormatter;
import io.github.nickliapin.tdc.date.DateParse;
import io.github.nickliapin.tdc.date.DateStep;
import io.github.nickliapin.tdc.date.KeptDate;
import io.github.nickliapin.tdc.date.PlainDateTime;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.prng.Prng;
import io.github.nickliapin.tdc.prng.Random;
import io.github.nickliapin.tdc.prng.Seekable;
import java.math.BigInteger;
import java.util.Map;
import java.util.function.IntFunction;

/**
 * {@code <gen type="date" of="Admitted" plus="3..10d">} — a date measured from another date.
 *
 * <p>The interval is in almost every real record — admitted and discharged, ordered and shipped,
 * issued and expires, the start and end of a shift — and it could not be said at all. Two
 * independent date columns put the discharge BEFORE the admission on a third of the rows, and the
 * workaround people reach for, non-overlapping windows ("admitted in January, discharged April to
 * June"), throws away exactly what the interval is for: its length, and how that length is
 * distributed. "Most stay a week, a few stay months" had no way to be written.
 *
 * <p>A generator sees no other column, by design — that is what makes a column's values a function
 * of the seed and the row index alone. This reads a sibling, so it is resolved in the engine beside
 * {@code running} and {@code stat}, in declaration order, which is also why {@code of=} must name a
 * column declared ABOVE it.
 */
public final class DateOffset {

  private DateOffset() {}

  /**
   * The instant of a cell that came from a date generator and holds no date: {@code missing=}
   * blanked it. Not the same as no instant at all, which says the text is all there is to read:
   * {@code missing_as="N/A"} prints a word nobody may mistake for a date that TDC failed to read.
   */
  public static final long NO_DATE = Long.MIN_VALUE;

  /** The offset column, and its own instants when a third column measures from it. */
  public record Column(String[] values, Long[] instants) {}

  /** A source column an offset cannot read. */
  public static final class DateOffsetException extends RuntimeException {
    private static final long serialVersionUID = 1L;

    public DateOffsetException(String message, Throwable cause) {
      super(message, cause);
    }
  }

  /** The column this date is measured from, or {@code ""} when the generator did not say. */
  public static String sourceOf(Map<String, String> attrs) {
    String of = attrs.get("of");
    return of == null ? "" : Whitespace.trim(of);
  }

  /** True when this {@code <gen type="date">} is an offset rather than a draw. */
  public static boolean isOffset(Config.Gen gen) {
    return gen != null && "date".equals(gen.type()) && !sourceOf(gen.attrs()).isEmpty();
  }

  /**
   * Publish the offset column.
   *
   * <p>One draw per row, and only when the offset is a RANGE: {@code plus="7d"} is a fixed distance
   * and consumes no randomness at all, so a config that pins the interval leaves every other column
   * exactly where it was.
   *
   * <p>A row whose source is empty — outside a parent filter, or a source that was itself filtered
   * — stays empty. There is no date to measure from, and inventing one would put a value in a cell
   * the config said should have none.
   *
   * <p>{@code keeps} is the {@code parent=} filter the caller applies afterwards, or null when
   * there is none. It is read only to tell a row that will be blanked from one that will print.
   *
   * <p>{@code seed} is the run's: a ranged {@code plus=} draws each row from the column's own
   * stream, keyed by the row — see {@link #offsetSteps}.
   */
  public static Column build(
      String name,
      Map<String, String> attrs,
      String[] source,
      Long[] instants,
      int count,
      String seed,
      String locale,
      boolean keepInstants,
      Map<String, String[]> columns,
      java.util.function.IntPredicate keeps) {
    String[] values = new String[count];
    DateStep.OffsetResult parsed = DateStep.parseOffset(attrs.get("plus"));
    DateStep.ColumnOffset byColumn =
        parsed.ok() ? null : DateStep.parseColumnOffset(attrs.get("plus"));
    String[] distance = byColumn == null ? null : columns.get(byColumn.column());
    // A bad plus=, or a column nobody declared, is a diagnostic, not a crash.
    if ((!parsed.ok() && byColumn == null) || (byColumn != null && distance == null)) {
      return new Column(values, null);
    }

    String format = attrs.get("format");
    format = format == null || Whitespace.trim(format).isEmpty() ? "L" : Whitespace.trim(format);
    // Its own `local=` first, as on any other date: the offset is a date this column prints, and
    // the language it prints in is the column's to choose, not the environment's.
    String printIn = attrs.getOrDefault("local", locale);
    // An offset is itself a date this engine produced, so it keeps its own value when a THIRD
    // column measures from it — signed, expires a year later, remind a month before that.
    Long[] own = keepInstants ? new Long[count] : null;
    int parts = keepInstants ? KeptDate.partsOf(format) : 0;

    for (int i = 0; i < count; i++) {
      String text = i < source.length ? source[i] : null;
      if (text == null || Whitespace.trim(text).isEmpty()) {
        continue;
      }
      PlainDateTime start = startOfRow(name, attrs, instants, i, text);
      if (start == null) {
        continue;
      }
      PlainDateTime landed;
      if (byColumn != null) {
        Long steps = stepsFromColumn(name, byColumn, i < distance.length ? distance[i] : null, i);
        if (steps == null) {
          continue;
        }
        landed = DateStep.addStep(start, byColumn.unit(), steps);
      } else {
        DateStep.OffsetSpec offset = parsed.offset();
        landed = DateStep.applyOffset(start, offset, offsetSteps(offset, seed, name, i));
      }
      if (!Calendar.inPrintableYears(landed)) {
        // A row the parent filter blanks afterwards has no date to refuse.
        if (keeps != null && !keeps.test(i)) {
          continue;
        }
        throw outsideTheCalendar(name, i);
      }
      if (own != null) {
        own[i] = KeptDate.of(landed, parts);
      }
      values[i] = DateFormatter.format(landed, format, printIn);
    }
    return new Column(values, own);
  }

  /** A streaming offset column: its text and its instant, both answered for one row at a time. */
  public record Lazy(IntFunction<String> text, IntFunction<Long> instant) {}

  /**
   * The offset column for the streaming engines.
   *
   * <p>Row {@code i} is measured from row {@code i} of its source and nothing else, with the same
   * keyed draw {@link #build} makes — so the bytes are the in-memory engine's, row by row. The
   * landed date is kept for the last row asked, so the text and the instant a later offset reads
   * cost one measurement between them.
   *
   * @param has whether a column of that name exists
   * @param valueAt a column's text on a row
   * @param instantsOf a column's instants, read a row at a time, or {@code null} when it keeps none
   * @param keeps the {@code parent=} filter, or {@code null} when there is none
   */
  public static Lazy lazy(
      String name,
      Map<String, String> attrs,
      String seed,
      String locale,
      java.util.function.Predicate<String> has,
      java.util.function.BiFunction<String, Integer, String> valueAt,
      java.util.function.Function<String, IntFunction<Long>> instantsOf,
      java.util.function.IntPredicate keeps) {
    String of = sourceOf(attrs);
    DateStep.OffsetResult parsed = DateStep.parseOffset(attrs.get("plus"));
    DateStep.ColumnOffset byColumn =
        parsed.ok() ? null : DateStep.parseColumnOffset(attrs.get("plus"));
    String rawFormat = attrs.get("format");
    String format = rawFormat == null || Whitespace.trim(rawFormat).isEmpty() ? "L" : Whitespace.trim(rawFormat);
    String printIn = attrs.getOrDefault("local", locale);
    // One immutable record, so a reader on another thread sees a whole answer or misses.
    record Landed(int row, PlainDateTime at) {}
    java.util.concurrent.atomic.AtomicReference<Landed> last =
        new java.util.concurrent.atomic.AtomicReference<>(new Landed(-1, null));
    IntFunction<PlainDateTime> landedAt =
        i -> {
          Landed seen = last.get();
          if (seen.row() == i) {
            return seen.at();
          }
          PlainDateTime landed = measure(name, attrs, of, parsed, byColumn, seed, i, has,
              valueAt, instantsOf, keeps);
          last.set(new Landed(i, landed));
          return landed;
        };
    return new Lazy(
        i -> {
          PlainDateTime landed = landedAt.apply(i);
          return landed == null ? null : DateFormatter.format(landed, format, printIn);
        },
        i -> {
          PlainDateTime landed = landedAt.apply(i);
          return landed == null ? null : (Long) KeptDate.of(landed, KeptDate.partsOf(format));
        });
  }

  /** Row {@code i} of a streaming offset column, or null when the row has no date. */
  private static PlainDateTime measure(
      String name,
      Map<String, String> attrs,
      String of,
      DateStep.OffsetResult parsed,
      DateStep.ColumnOffset byColumn,
      String seed,
      int i,
      java.util.function.Predicate<String> has,
      java.util.function.BiFunction<String, Integer, String> valueAt,
      java.util.function.Function<String, IntFunction<Long>> instantsOf,
      java.util.function.IntPredicate keeps) {
    if (!has.test(of) || (keeps != null && !keeps.test(i))) {
      return null;
    }
    String from = valueAt.apply(of, i);
    if (from == null || Whitespace.trim(from).isEmpty()) {
      return null;
    }
    PlainDateTime start = startOfRow(name, attrs, instantsOf.apply(of), i, from);
    if (start == null) {
      return null;
    }
    PlainDateTime landed;
    if (byColumn != null) {
      if (!has.test(byColumn.column())) {
        return null;
      }
      Long steps = stepsFromColumn(name, byColumn, valueAt.apply(byColumn.column(), i), i);
      if (steps == null) {
        return null;
      }
      landed = DateStep.addStep(start, byColumn.unit(), steps);
    } else if (parsed.ok()) {
      DateStep.OffsetSpec offset = parsed.offset();
      landed = DateStep.applyOffset(start, offset, offsetSteps(offset, seed, name, i));
    } else {
      return null;
    }
    if (!Calendar.inPrintableYears(landed)) {
      throw outsideTheCalendar(name, i);
    }
    return landed;
  }

  /**
   * The refusal for an offset that carries row {@code i} past year 1 or year 9999.
   *
   * <p>Refused rather than printed: a four-digit year has no spelling for year 0 or year 10000,
   * and the calendar has no agreed day before year 1, so the answers that came out there — {@code
   * 0000}, {@code 00-1}, {@code 10002}, a day apart between two implementations — were not dates
   * anyone could use.
   */
  public static DateOffsetException outsideTheCalendar(String column, int i) {
    return new DateOffsetException(
        "date offset (\""
            + column
            + "\"): on row "
            + (i + 1)
            + " the date lands outside the years 1 to 9999, and a date prints with a four-digit "
            + "year. Shorten plus=, or keep the column it is measured from further from the edge "
            + "of the calendar.",
        null);
  }

  /** The largest whole number every implementation reads exactly — JavaScript's safe integer. */
  private static final long MAX_SAFE = 9_007_199_254_740_991L;

  private static final java.util.regex.Pattern WHOLE = java.util.regex.Pattern.compile("-?[0-9]+");

  /**
   * How many steps row {@code i} moves when {@code plus=} names a column, or null when its cell is
   * empty — {@code missing=} blanked it, or a parent filter left the row without one — and the date
   * stays empty with it, as it does when the date it is measured from is missing.
   *
   * <p>Only a whole number is a distance. A decimal is refused rather than rounded: {@code 1.5}
   * hours is ninety minutes, and silently landing on one or two hours would put a wrong time in a
   * column that looks right. No draw is taken, so adding such a column moves no other value.
   */
  public static Long stepsFromColumn(
      String name, DateStep.ColumnOffset offset, String cell, int i) {
    String text = cell == null ? "" : Whitespace.trim(cell);
    if (text.isEmpty()) {
      return null;
    }
    Long n = null;
    if (WHOLE.matcher(text).matches()) {
      try {
        long parsed = Long.parseLong(text);
        if (parsed >= -MAX_SAFE && parsed <= MAX_SAFE) {
          n = parsed;
        }
      } catch (NumberFormatException tooLong) {
        n = null;
      }
    }
    if (n == null) {
      throw new DateOffsetException(
          "date offset (\"" + name + "\"): \"" + text + "\" in column \"" + offset.column()
              + "\" on row " + (i + 1) + " is not a whole number. plus= reads the distance from "
              + "that column, so it has to hold one — 15, -3, 120; for a fraction of an hour, "
              + "count in minutes.",
          null);
    }
    return offset.sign() * n;
  }

  /**
   * The date row {@code i} is measured FROM, or null when the row has none.
   *
   * <p>Three readings, in this order:
   *
   * <ol>
   *   <li><b>The instant the cell was printed from.</b> A date this engine generated is remembered,
   *       so the offset works from the value and {@code format=} is free to be anything at all —
   *       the cell may read {@code March 2} or {@code 02.03.2026} and the arithmetic is the same
   *       either way.
   *   <li><b>A date generator's cell with no date in it</b> ({@link #NO_DATE}). {@code
   *       missing="0.1"} blanked it, perhaps with a word ({@code missing_as="N/A"}). The offset has
   *       nothing to measure and the cell stays empty.
   *   <li><b>The text, read as ISO.</b> A cell no date generator made — a line of a file, a word of
   *       a list — has only its spelling. The ISO form has one reading in every locale, so it is
   *       accepted; anything else is refused rather than guessed at, because {@code 02/03/2026} is
   *       the 2nd of March in one locale and the 3rd of February in another.
   * </ol>
   *
   * <p>Asked cell by cell, because one column can hold both kinds: one {@code <case>} draws a date
   * and the other prints a fixed one.
   */
  public static PlainDateTime startOfRow(
      String name, Map<String, String> attrs, Long[] instants, int i, String text) {
    IntFunction<Long> instantAt =
        instants == null ? null : row -> row < instants.length ? instants[row] : null;
    return startOfRow(name, attrs, instantAt, i, text);
  }

  /**
   * The same, reading the source's instants a row at a time — a streaming column has no array of
   * them, only an answer for the row asked. {@code null} when the source keeps none.
   */
  public static PlainDateTime startOfRow(
      String name, Map<String, String> attrs, IntFunction<Long> instantAt, int i, String text) {
    Long kept = instantAt == null ? null : instantAt.apply(i);
    if (kept != null) {
      return kept == NO_DATE ? null : KeptDate.drawn(kept);
    }
    try {
      return DateParse.dateTime(Whitespace.trim(text)).value();
    } catch (RuntimeException error) {
      throw new DateOffsetException(
          "date offset (\""
              + name
              + "\"): \""
              + text
              + "\" in column \""
              + sourceOf(attrs)
              + "\" is not a date this can measure from. A date TDC generated carries its own "
              + "value and any format= works; one read from a file or a pack has only its text, "
              + "and only the ISO form (YYYY-MM-DD) means the same thing in every locale.",
          error);
    }
  }

  /**
   * How many steps row {@code i} of the offset column {@code column} moves under a ranged
   * {@code plus=}.
   *
   * <p>The draw comes from the column's own stream keyed by the row — the scheme every other
   * drawn column uses. It used to come from the one stream the in-memory engine threads through
   * the whole config, in declaration order, which had two costs: another ranged offset added
   * ABOVE moved every value here, and row 5,000,000 could not be computed without the 4,999,999
   * before it, so a config holding a date offset could not stream at all.
   */
  public static long offsetSteps(DateStep.OffsetSpec offset, String seed, String column, int i) {
    return drawSteps(offset, Seekable.generator(seed, column, i));
  }

  /**
   * How many steps this row moves.
   *
   * <p>A fixed offset takes no draw, which is what lets {@code plus="7d"} be added to a config
   * without shifting any other column. A range takes one, or two when it holds more steps than
   * one draw can name (see {@link Random#offset}).
   */
  public static long drawSteps(DateStep.OffsetSpec offset, Prng.Sfc32 prng) {
    if (offset.lo() == offset.hi()) {
      return offset.lo();
    }
    // Wide enough for any two bounds `plus=` parses: `-9e18..9e18` spans more than a long holds,
    // and the step drawn from it is still one.
    BigInteger lo = BigInteger.valueOf(offset.lo());
    BigInteger size = BigInteger.valueOf(offset.hi()).subtract(lo).add(BigInteger.ONE);
    return lo.add(Random.offset(prng, size)).longValue();
  }
}
