package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.sequence.DistinctRepair;
import io.github.nickliapin.tdc.sequence.Uniq;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.Supplier;

/**
 * Making records unique by drawing cells again.
 *
 * <p>A list holds shares, so a {@code uniq} may only move its values between rows. A number, a date
 * or a pattern holds none: any other draw is as good ({@link DistinctRepair.Firmness#DRAWN}). Moved
 * like the rest, such a column made whole groups impossible: 60 rows of {@code 1..40} beside three
 * words have 120 records to choose from, but a number that came up four times has only three words
 * to stand beside, and the run was refused.
 *
 * <p>So a row whose record an earlier row holds draws its free cells again, on streams of its own,
 * until the record is new. No other row changes. That leaves two kinds of rows:
 *
 * <ul>
 *   <li><b>A row with no free cell</b> trades its values with other rows ({@link UniqBlocks}).
 *   <li><b>A row that finds nothing new in a thousand draws.</b> Then nearly every record there is
 *       has been taken, and luck will not find the few that are left. The free columns are dealt
 *       evenly over all the values they can have, which leaves the arrangement the most room there
 *       is.
 * </ul>
 */
final class UniqRedraw {

  private UniqRedraw() {}

  /** The cells of a group or of a record, by member and by place among its rows. */
  interface Cells {

    String at(int member, int k);

    /** May this cell be drawn again? */
    boolean free(int member, int k);

    /**
     * What the cell was dealt and keeps when it is drawn again: its case, a length, a word beside
     * it. Compared with {@code equals}.
     */
    Object kept(int member, int k);

    /** The cell drawn again; null when the draw left it blank. */
    SettledCells.Drawn redraw(int member, int k, int attempt);
  }

  /** The draw a cell comes from: the place it was made for, and the attempt, 0 for the first. */
  record Origin(int k, int attempt) {}

  /**
   * @param drawn the attempt that gave each row a new record
   * @param left the rows that still repeat
   * @param tight did a row with a free cell find no new record?
   */
  record Redraws(Map<Integer, Integer> drawn, List<Integer> left, boolean tight) {}

  /**
   * Draw the free cells of each {@code repeated} row again until its record is new.
   *
   * @param taken the records it may not have; asked for once, and only when some cell is free: on a
   *     long run it reads every record
   */
  static Redraws redrawRepeats(
      List<Integer> repeated, int width, Cells cells, Supplier<ExactUniq.Membership> taken) {
    Map<Integer, Integer> drawn = new LinkedHashMap<>();
    List<Integer> left = new ArrayList<>();
    Set<String> placed = new HashSet<>();
    ExactUniq.Membership known =
        new ExactUniq.Membership() {
          private ExactUniq.Membership records;

          @Override
          public boolean has(String key) {
            if (placed.contains(key)) {
              return true;
            }
            if (records == null) {
              records = taken.get();
            }
            return records.has(key);
          }
        };
    boolean tight = false;
    for (int k : repeated) {
      List<Integer> free = tight ? List.of() : freeMembers(k, width, cells);
      if (free.isEmpty()) {
        left.add(k);
        continue;
      }
      String[] record = new String[width];
      for (int m = 0; m < width; m++) {
        record[m] = cells.at(m, k);
      }
      int attempt = firstNew(k, record, free, cells, known);
      if (attempt == 0) {
        tight = true;
        left.add(k);
        continue;
      }
      drawn.put(k, attempt);
      placed.add(UniqBlocks.keyOf(record));
    }
    return new Redraws(drawn, left, tight);
  }

  private static List<Integer> freeMembers(int k, int width, Cells cells) {
    List<Integer> free = new ArrayList<>();
    for (int m = 0; m < width; m++) {
      if (cells.free(m, k)) {
        free.add(m);
      }
    }
    return free;
  }

  /**
   * The first attempt that gives the row a new record, which {@code record} then holds; 0 when none
   * does.
   */
  private static int firstNew(
      int k, String[] record, List<Integer> free, Cells cells, ExactUniq.Membership known) {
    int tried = 0;
    for (int attempt = 1;
        attempt <= DistinctRepair.ATTEMPTS && tried < DistinctRepair.FUSE;
        attempt++) {
      List<SettledCells.Drawn> again = new ArrayList<>(free.size());
      for (int m : free) {
        again.add(cells.redraw(m, k, attempt));
      }
      if (again.contains(null)) {
        continue;
      }
      for (int f = 0; f < free.size(); f++) {
        record[free.get(f)] = again.get(f).value();
      }
      if (!known.has(UniqBlocks.keyOf(record))) {
        return attempt;
      }
      tried++;
    }
    return 0;
  }

  /** The cell of row {@code k} as it was drawn again; null for a cell that stayed. */
  static SettledCells.Drawn redrawnCellAt(
      Cells cells, int m, Map<Integer, Integer> drawn, int k) {
    Integer attempt = drawn.get(k);
    return attempt != null && cells.free(m, k) ? cells.redraw(m, k, attempt) : null;
  }

  /**
   * What became of the records of a group.
   *
   * @param drawn where the cells of a row drawn again come from, by member; null for a cell that
   *     stayed
   * @param columns the columns after that and, when {@code moved}, after their values changed rows
   * @param distinct how many different records there are, or — short of all — how many the values
   *     allow
   */
  record Settled(
      Map<Integer, Origin[]> drawn, List<List<String>> columns, boolean moved, int distinct) {}

  /**
   * Make every record of {@code columns} different: draw again where that is free, move values
   * elsewhere.
   */
  static Settled settleRecords(List<List<String>> columns, Cells cells, Supplier<UniqBlocks> cut) {
    int size = columns.isEmpty() ? 0 : columns.get(0).size();
    Set<String> held = new HashSet<>();
    List<Integer> repeated = new ArrayList<>();
    String[] record = new String[columns.size()];
    for (int k = 0; k < size; k++) {
      for (int m = 0; m < record.length; m++) {
        record[m] = columns.get(m).get(k);
      }
      if (!held.add(UniqBlocks.keyOf(record))) {
        repeated.add(k);
      }
    }
    Redraws again = redrawRepeats(repeated, columns.size(), cells, () -> held::contains);
    List<List<String>> settled = new ArrayList<>();
    columns.forEach(column -> settled.add(new ArrayList<>(column)));
    Map<Integer, Origin[]> origins = new LinkedHashMap<>();
    again.drawn().forEach(
        (k, attempt) -> {
          Origin[] row = new Origin[columns.size()];
          for (int m = 0; m < row.length; m++) {
            SettledCells.Drawn cell = redrawnCellAt(cells, m, again.drawn(), k);
            if (cell != null) {
              settled.get(m).set(k, cell.value());
              row[m] = new Origin(k, attempt);
            }
          }
          origins.put(k, row);
        });
    if (again.left().isEmpty()) {
      return new Settled(origins, settled, false, size);
    }
    UniqBlocks blocks = cut.get();
    int reached = 0;
    if (!again.tight()) {
      Uniq.Arrangement arranged = blocks.arrange(settled);
      if (arranged.distinct() == size) {
        return new Settled(origins, arranged.columns(), true, size);
      }
      reached = arranged.distinct();
    }
    List<List<String>> even = new ArrayList<>();
    columns.forEach(column -> even.add(new ArrayList<>(column)));
    Map<Integer, Origin[]> dealt = dealEvenly(even, cells, blocks);
    if (!again.tight() && dealt.isEmpty() && again.drawn().isEmpty()) {
      // Not one cell is free, so this is what was arranged above.
      return new Settled(origins, settled, true, reached);
    }
    Uniq.Arrangement arranged = blocks.arrange(even);
    return new Settled(
        dealt, arranged.columns(), true, Math.max(reached, arranged.distinct()));
  }

  /** The class of the row's block, and what the cell keeps. */
  private record Share(int ofClass, Object kept) {}

  /**
   * Every free column dealt evenly over the values it can have, among the cells that keep the same:
   * a cell keeps what was drawn while its value is owed to a row, and takes a value still owed after.
   * Says which cells took another value, and where it was drawn.
   */
  private static Map<Integer, Origin[]> dealEvenly(
      List<List<String>> columns, Cells cells, UniqBlocks cut) {
    Map<Integer, Origin[]> drawn = new HashMap<>();
    int[] blockAt = new int[columns.isEmpty() ? 0 : columns.get(0).size()];
    for (int b = 0; b < cut.blocks().size(); b++) {
      for (int k : cut.blocks().get(b)) {
        blockAt[k] = b;
      }
    }
    for (int m = 0; m < columns.size(); m++) {
      List<String> column = columns.get(m);
      Map<Share, List<Integer>> groups = new LinkedHashMap<>();
      for (int k = 0; k < column.size(); k++) {
        if (cells.free(m, k)) {
          Share share = new Share(cut.classes().get(m).get(blockAt[k]), cells.kept(m, k));
          groups.computeIfAbsent(share, unused -> new ArrayList<>()).add(k);
        }
      }
      for (List<Integer> rows : groups.values()) {
        Map<String, Origin> values = valuesOf(m, rows, cells);
        int each = rows.size() / values.size();
        int spare = rows.size() % values.size();
        Map<String, Integer> owed = new LinkedHashMap<>();
        for (String value : values.keySet()) {
          owed.put(value, each + (spare-- > 0 ? 1 : 0));
        }
        List<Integer> waiting = new ArrayList<>();
        for (int k : rows) {
          int due = owed.getOrDefault(column.get(k), 0);
          if (due > 0) {
            owed.put(column.get(k), due - 1);
          } else {
            waiting.add(k);
          }
        }
        int at = 0;
        for (Map.Entry<String, Integer> given : owed.entrySet()) {
          for (int n = 0; n < given.getValue(); n++) {
            int k = waiting.get(at++);
            drawn.computeIfAbsent(k, unused -> new Origin[columns.size()])[m] =
                values.get(given.getKey());
            column.set(k, given.getKey());
          }
        }
      }
    }
    return drawn;
  }

  /**
   * The values these cells can have, each with the draw it was first seen in, up to one for a row.
   * They are drawn until nothing new has come up for eight times as many draws as there are values.
   */
  private static Map<String, Origin> valuesOf(int m, List<Integer> rows, Cells cells) {
    Map<String, Origin> seen = new LinkedHashMap<>();
    for (int k : rows) {
      seen.putIfAbsent(cells.at(m, k), new Origin(k, 0));
    }
    long since = 0;
    for (long n = 0; seen.size() < rows.size() && since < 64 + 8L * seen.size(); n++) {
      int k = rows.get((int) (n % rows.size()));
      int attempt = (int) (1 + n / rows.size());
      SettledCells.Drawn again = cells.redraw(m, k, attempt);
      since++;
      if (again != null && !seen.containsKey(again.value())) {
        seen.put(again.value(), new Origin(k, attempt));
        since = 0;
      }
    }
    return seen;
  }
}
