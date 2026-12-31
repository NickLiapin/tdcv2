package io.github.nickliapin.tdc.stats;

import java.util.ArrayList;
import java.util.List;
import java.util.function.Supplier;

/**
 * The cumulative tables {@code poisson} and {@code zipf} are drawn through, kept between values.
 *
 * <p>A table depends on the parameters alone, and one over ten thousand ranks takes milliseconds to
 * work out. An engine that makes a row at a time reads the parameters again for every row, so without
 * this it built the whole table for each value.
 */
final class DistributionTables {

  /** How many tables are kept: a parameter that reads a column asks for a new one on many rows. */
  private static final int MOST_TABLES = 64;

  /** How many numbers the kept tables may hold together; the largest table alone fits. */
  private static final int MOST_NUMBERS = 1 << 24;

  private record Kept(String name, double first, double second, double[] table) {}

  /** Newest first. Replaced whole and never changed, so a reader needs no lock. */
  private static volatile List<Kept> kept = List.of();

  private DistributionTables() {}

  /**
   * The table of this distribution and these parameters, worked out the first time it is asked for.
   */
  static double[] of(String name, double first, double second, Supplier<double[]> build) {
    double[] known = find(name, first, second);
    if (known != null) {
      return known;
    }
    synchronized (DistributionTables.class) {
      known = find(name, first, second);
      return known != null ? known : keep(new Kept(name, first, second, build.get()));
    }
  }

  private static double[] find(String name, double first, double second) {
    for (Kept each : kept) {
      if (each.first() == first && each.second() == second && each.name().equals(name)) {
        return each.table();
      }
    }
    return null;
  }

  private static double[] keep(Kept made) {
    List<Kept> next = new ArrayList<>();
    next.add(made);
    long numbers = made.table().length;
    for (Kept each : kept) {
      numbers += each.table().length;
      if (next.size() == MOST_TABLES || numbers > MOST_NUMBERS) {
        break;
      }
      next.add(each);
    }
    kept = List.copyOf(next);
    return made.table();
  }
}
