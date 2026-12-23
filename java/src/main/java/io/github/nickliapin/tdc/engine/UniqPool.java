package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.sequence.Uniq;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.IntFunction;

/**
 * Arranging the repair pool of {@link ExactUniq}: the few rows taken out of a run so that no two
 * records of it are the same.
 *
 * <p>The rows of one block may trade every value and are arranged by themselves. That is not enough
 * when the blocks are small. A line of a file linked by {@code row=} stands on a handful of rows,
 * and a handful of rows has no value to spare — while the column beside it, which nothing binds, may
 * take one from any row of the run. So a pool that cannot be settled block by block is settled a
 * second time, wider, by the rule of the in-memory engine: each column trades within its own class
 * ({@link UniqBlocks}).
 */
final class UniqPool {

  private UniqPool() {}

  /** The pool's columns with their values moved, or {@code null} when they are not distinct. */
  interface Arranger {
    List<List<String>> arrange(
        List<List<String>> columns,
        List<Integer> rows,
        IntFunction<String> blockOf,
        ExactUniq.Membership taken,
        ExactUniq.RepairReport report);
  }

  /** May rows {@code i} and {@code j} trade their cells of this column? */
  private interface MayTrade {
    boolean test(int column, int i, int j);
  }

  /** One block at a time: values only ever move among rows that were allowed to hold them. */
  static List<List<String>> eachBlock(
      List<List<String>> columns,
      List<Integer> rows,
      IntFunction<String> blockOf,
      ExactUniq.Membership taken,
      ExactUniq.RepairReport report) {
    List<List<Integer>> blocks = cut(rows, blockOf, List.of()).blocks();
    List<List<String>> out = new ArrayList<>();
    columns.forEach(column -> out.add(new ArrayList<>(column)));
    // What the blocks before it were given is taken too: two blocks can hold the same values, and
    // arranged without a word of each other they handed out one record twice.
    Set<String> placed = new HashSet<>();
    ExactUniq.Membership used = key -> placed.contains(key) || taken.has(key);
    for (List<Integer> positions : blocks) {
      List<List<String>> cells = new ArrayList<>();
      columns.forEach(column -> cells.add(positions.stream().map(column::get).toList()));
      List<List<String>> arranged =
          arrangeAvoiding(cells, used, positions.size(), report, null, null);
      if (arranged == null) {
        return null;
      }
      for (int at = 0; at < positions.size(); at++) {
        List<String> record = new ArrayList<>();
        for (int c = 0; c < arranged.size(); c++) {
          String value = arranged.get(c).get(at);
          out.get(c).set(positions.get(at), value);
          record.add(value);
        }
        if (blocks.size() > 1) {
          placed.add(keyOf(record));
        }
      }
    }
    return out;
  }

  /** All blocks together, each column trading between the rows that agree on what it answers to. */
  static Arranger acrossBlocks(List<RowTies.Answer> each) {
    return (columns, rows, blockOf, taken, report) -> {
      UniqBlocks cut = cut(rows, blockOf, each);
      List<List<String>> start = cut.arrange(columns).columns();
      if (start.isEmpty()) {
        return null;
      }
      int[] blockAt = new int[rows.size()];
      for (int b = 0; b < cut.blocks().size(); b++) {
        for (int m : cut.blocks().get(b)) {
          blockAt[m] = b;
        }
      }
      return arrangeAvoiding(
          columns,
          taken,
          rows.size(),
          report,
          start,
          (column, i, j) -> {
            List<Integer> classOf = cut.classes().get(column);
            return classOf.get(blockAt[i]).equals(classOf.get(blockAt[j]));
          });
    };
  }

  private static UniqBlocks cut(
      List<Integer> rows, IntFunction<String> blockOf, List<RowTies.Answer> each) {
    return UniqBlocks.cut(rows, blockOf == null ? null : (row, k) -> blockOf.apply(row), each);
  }

  /**
   * Rearrange the pool's columns so its tuples are distinct and none is already taken.
   *
   * <p>Each column is permuted within itself, never added to or taken from, so the pool's totals
   * survive the pass. What changes is which values meet each other.
   *
   * @param start what to start from, for rows of several blocks; {@code null} for a fresh deal
   * @param mayTrade which cells two rows of them may trade; {@code null} for all of them
   */
  private static List<List<String>> arrangeAvoiding(
      List<List<String>> columns,
      ExactUniq.Membership forbidden,
      int size,
      ExactUniq.RepairReport report,
      List<List<String>> start,
      MayTrade mayTrade) {
    int k = columns.size();
    if (size == 0 || k == 0) {
      return new ArrayList<>(columns);
    }

    // Said BEFORE the first deal: Uniq.arrange below is itself seconds of work on a large pool,
    // and a watcher that only heard from the sweep loop would sit on a stale "uniq-sort"
    // throughout it. The phase NAME is the part that answers "what is it doing".
    report.step(size);
    List<List<String>> arranged = start == null ? Uniq.arrange(columns).columns() : start;
    List<List<String>> rows = new ArrayList<>(size);
    for (int i = 0; i < size; i++) {
      List<String> row = new ArrayList<>(k);
      for (List<String> column : arranged) {
        row.add(column.get(i));
      }
      rows.add(row);
    }

    int reportEvery = Math.max(1, size / 200);
    for (int sweep = 0; sweep < 32; sweep++) {
      // Each sweep is another `size` units taken on, so the scale grows with the work instead of
      // the counter restarting inside the phase.
      if (sweep > 0) {
        report.step(size);
      }
      Map<String, Integer> tally = new HashMap<>();
      for (List<String> row : rows) {
        tally.merge(keyOf(row), 1, Integer::sum);
      }
      boolean improved = false;

      for (int i = 0; i < size; i++) {
        if (i % reportEvery == 0) {
          report.at(i);
        }
        List<String> ri = rows.get(i);
        String keyI = keyOf(ri);
        if (tally.getOrDefault(keyI, 0) <= 1 && !forbidden.has(keyI)) {
          continue;
        }
        boolean done = false;
        for (int col = 0; col < k && !done; col++) {
          for (int j = 0; j < size && !done; j++) {
            List<String> rj = rows.get(j);
            if (j == i
                || ri.get(col).equals(rj.get(col))
                || (mayTrade != null && !mayTrade.test(col, i, j))) {
              continue;
            }
            List<String> ni = new ArrayList<>(ri);
            List<String> nj = new ArrayList<>(rj);
            ni.set(col, rj.get(col));
            nj.set(col, ri.get(col));
            String keyJ = keyOf(rj);
            String newI = keyOf(ni);
            String newJ = keyOf(nj);

            // Row i is known bad — that is why a partner is being looked for at all.
            int before = 1 + (isBad(tally, forbidden, keyJ) ? 1 : 0);
            // A swap moves two rows, so only four tallies can change. Computing the delta beats
            // copying the whole table inside the innermost loop, which is what makes a large
            // pool finish rather than hang.
            int after =
                (isBadAfter(tally, forbidden, newI, keyI, keyJ, newI, newJ) ? 1 : 0)
                    + (isBadAfter(tally, forbidden, newJ, keyI, keyJ, newI, newJ) ? 1 : 0);
            if (after < before) {
              rows.set(i, ni);
              rows.set(j, nj);
              tally.merge(keyI, -1, Integer::sum);
              tally.merge(keyJ, -1, Integer::sum);
              tally.merge(newI, 1, Integer::sum);
              tally.merge(newJ, 1, Integer::sum);
              improved = true;
              done = true;
            }
          }
        }
      }
      if (!improved) {
        break;
      }
    }

    Map<String, Integer> finalTally = new HashMap<>();
    for (List<String> row : rows) {
      finalTally.merge(keyOf(row), 1, Integer::sum);
    }
    for (List<String> row : rows) {
      if (isBad(finalTally, forbidden, keyOf(row))) {
        return null;
      }
    }

    List<List<String>> out = new ArrayList<>(k);
    for (int j = 0; j < k; j++) {
      List<String> column = new ArrayList<>(size);
      for (List<String> row : rows) {
        column.add(row.get(j));
      }
      out.add(column);
    }
    return out;
  }

  private static boolean isBad(
      Map<String, Integer> tally, ExactUniq.Membership forbidden, String key) {
    return tally.getOrDefault(key, 0) > 1 || forbidden.has(key);
  }

  /** The verdict on {@code key} as it would stand after the two rows swapped. */
  private static boolean isBadAfter(
      Map<String, Integer> tally,
      ExactUniq.Membership forbidden,
      String key,
      String oldI,
      String oldJ,
      String newI,
      String newJ) {
    int after =
        tally.getOrDefault(key, 0)
            + (key.equals(newI) ? 1 : 0)
            + (key.equals(newJ) ? 1 : 0)
            - (key.equals(oldI) ? 1 : 0)
            - (key.equals(oldJ) ? 1 : 0);
    return after > 1 || forbidden.has(key);
  }

  private static String keyOf(List<String> row) {
    return String.join(String.valueOf(ExactUniq.JOIN), row);
  }
}
