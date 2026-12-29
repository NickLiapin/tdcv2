package io.github.nickliapin.tdc.date;

/**
 * A calendar instant with no zone attached.
 *
 * <p>Everything in TDC's date handling is UTC. A generator that quietly used the machine's
 * zone would produce different data in Moscow and in Denver from the same seed, which is the
 * one thing the product promises never happens.
 */
public record PlainDateTime(
    int year, int month, int day, int hour, int minute, int second, int millisecond) {

  public PlainDateTime startOfDay() {
    return new PlainDateTime(year, month, day, 0, 0, 0, 0);
  }

  /**
   * This date with every part after the first {@code parts} at its start: what a cell printing
   * them says. The parts are counted as {@link DateFormatter#printedParts} counts them.
   */
  public PlainDateTime keepParts(int parts) {
    return new PlainDateTime(
        parts >= 1 ? year : 1,
        parts >= 2 ? month : 1,
        parts >= 3 ? day : 1,
        parts >= 4 ? hour : 0,
        parts >= 5 ? minute : 0,
        parts >= 6 ? second : 0,
        parts >= 7 ? millisecond : 0);
  }
}
