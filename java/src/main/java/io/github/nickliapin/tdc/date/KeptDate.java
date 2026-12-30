package io.github.nickliapin.tdc.date;

import io.github.nickliapin.tdc.format.Whitespace;

/**
 * The date behind a cell, in one number: the instant that was drawn, and how much of it the cell
 * prints.
 *
 * <p>A column that another one measures from keeps this beside its text. Most readers want the
 * instant. A {@code per="Day"} pool wants what the cell prints and nothing it does not, and only
 * the generator that made the cell knows its format: a template, a branch and a pool's member each
 * have one of their own, so the answer travels with the date.
 */
public final class KeptDate {

  /**
   * {@link DateFormatter#printedParts} answers 0 to 7. The years 1 to 9999 in milliseconds leave
   * room for it.
   */
  private static final long PARTS = 8;

  private KeptDate() {}

  /** How much of a date a cell with this {@code format=} prints; without one it is {@code L}. */
  public static int partsOf(String format) {
    String written = format == null ? "" : Whitespace.trim(format);
    return DateFormatter.printedParts(written.isEmpty() ? "L" : written);
  }

  /** What a cell keeps of {@code value} when it prints the first {@code parts} parts of it. */
  public static long of(PlainDateTime value, int parts) {
    return Calendar.toEpochMillis(value) * PARTS + parts;
  }

  /** The date that was drawn, whole. */
  public static PlainDateTime drawn(long kept) {
    return Calendar.fromEpochMillis(Math.floorDiv(kept, PARTS));
  }

  /**
   * The same cell keeping only what it prints: midnight for {@code YYYY-MM-DD}, the first of the
   * month for {@code YYYY-MM}. Null when what it prints names no one date, as {@code DD.MM} does
   * not.
   */
  public static Long asPrinted(long kept) {
    int parts = (int) Math.floorMod(kept, PARTS);
    return parts == 0 ? null : (Long) of(drawn(kept).keepParts(parts), parts);
  }
}
