package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.sequence.Uniq;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;

/**
 * Making records unique when a value may not go to every row.
 *
 * <p>{@link Uniq#arrange} deals whole columns afresh, so it needs every value to be as good on one
 * row as on another. A value that answers a column of its row ({@link BoundColumns}) is not: rows
 * may trade it only when they agree on that column. So the rows are cut into blocks that agree on
 * every column asked about, each block is arranged on its own, and what still repeats — between two
 * blocks, or in one too small to arrange — trades a value nothing binds with any other row.
 *
 * <p>Both kinds of {@code uniq} come here: a config-level {@code <uniq>} group and {@code
 * uniq="true"} on a record of several fields.
 *
 * @param blocks positions of the rows that agree on every column asked about, in order of first
 *     appearance
 * @param free whether each column may also go to a row of another block
 */
record UniqBlocks(List<List<Integer>> blocks, List<Boolean> free) {

  /** The most values × blocks a column is spread over; past it a value hardly repeats anyway. */
  private static final long DEAL_LIMIT = 4_000_000;

  /** Cut {@code rows} by the values they hold in {@code subjects}. No subject, one block. */
  static List<List<Integer>> by(
      List<Integer> rows, Set<String> subjects, Map<String, String[]> columns) {
    Map<List<String>, List<Integer>> blocks = new LinkedHashMap<>();
    for (int k = 0; k < rows.size(); k++) {
      List<String> key = new ArrayList<>(subjects.size());
      for (String subject : subjects) {
        // A row the subject has no value on takes the branch an empty subject takes, so the two
        // stand in one block.
        String value = columns.get(subject)[rows.get(k)];
        key.add(value == null ? "" : value);
      }
      blocks.computeIfAbsent(key, unused -> new ArrayList<>()).add(k);
    }
    return new ArrayList<>(blocks.values());
  }

  /** The blocks of a record with {@code uniq="true"}: by what its own fields read above it. */
  static UniqBlocks ofRecord(
      List<Config.Field> fields, List<Integer> rows, Map<String, String[]> columns) {
    Set<String> subjects = new LinkedHashSet<>();
    List<Boolean> free = new ArrayList<>();
    for (Config.Field field : fields) {
      List<String> read = BoundColumns.readBy(field.gen(), columns::containsKey);
      subjects.addAll(read);
      free.add(read.isEmpty());
    }
    return new UniqBlocks(by(rows, subjects, columns), free);
  }

  /**
   * Rearrange {@code columns} so that no record repeats, each value staying where its block lets
   * it. {@code distinct} is how many different records there are, or — short of all — how many the
   * values allow.
   */
  Uniq.Arrangement arrange(List<List<String>> columns) {
    int size = columns.isEmpty() ? 0 : columns.get(0).size();
    List<List<Integer>> counts = countsOf(columns);
    // One block means nothing was cut, and spreading anyway is NOT a no-op: it regroups the column
    // by value, a different order for the arrangement to work from. Many small blocks are left as
    // drawn too: a block of three rows has no share of two hundred values to be fair about.
    boolean spread = blocks.size() > 1 && blocks.size() * 8L <= Math.max(size, 64);
    List<Integer> sizes = blocks.stream().map(List::size).toList();
    List<List<List<String>>> inBlock = new ArrayList<>();
    blocks.forEach(block -> inBlock.add(new ArrayList<>()));
    for (int c = 0; c < columns.size(); c++) {
      List<String> column = columns.get(c);
      List<List<String>> dealt =
          spread && free.get(c) && (long) counts.get(c).size() * blocks.size() <= DEAL_LIMIT
              ? deal(column, sizes)
              : null;
      for (int b = 0; b < blocks.size(); b++) {
        inBlock
            .get(b)
            .add(dealt != null ? dealt.get(b) : blocks.get(b).stream().map(column::get).toList());
      }
    }

    // Every block is measured before any of them is refused, because the number the refusal carries
    // has to describe the run the user asked for: a shape that renders 23 rows was refused at 24
    // saying "at most 11", which is what one of its two blocks holds.
    int reach = 0;
    for (List<List<String>> cells : inBlock) {
      reach += Uniq.upperBound(countsOf(cells));
    }
    boolean canTrade = blocks.size() > 1 && free.contains(true);
    if (reach < size && (!canTrade || Uniq.upperBound(counts) < size)) {
      return new Uniq.Arrangement(List.of(), reach);
    }

    String[][] records = new String[size][];
    for (int b = 0; b < blocks.size(); b++) {
      List<Integer> block = blocks.get(b);
      List<List<String>> cells =
          block.size() == 1 ? inBlock.get(b) : Uniq.arrange(inBlock.get(b)).columns();
      for (int at = 0; at < block.size(); at++) {
        String[] record = new String[cells.size()];
        for (int c = 0; c < record.length; c++) {
          record[c] = cells.get(c).get(at);
        }
        records[block.get(at)] = record;
      }
    }

    int distinct = tradeFree(records);
    List<List<String>> out = new ArrayList<>();
    for (int c = 0; c < columns.size(); c++) {
      List<String> column = new ArrayList<>(size);
      for (String[] record : records) {
        column.add(record[c]);
      }
      out.add(column);
    }
    return new Uniq.Arrangement(
        out, distinct < size ? Math.max(distinct, reach < size ? reach : 0) : distinct);
  }

  private static List<List<Integer>> countsOf(List<List<String>> columns) {
    return columns.stream().map(Uniq::valueCounts).toList();
  }

  /** NUL joins the cells: a generated value cannot contain it. */
  private static String keyOf(String[] record) {
    return String.join("\0", record);
  }

  private static String[] with(String[] record, int c, String value) {
    String[] changed = record.clone();
    changed[c] = value;
    return changed;
  }

  /**
   * Give each repeated record a value from another row, wherever that row stands, and that row its
   * own — only values nothing binds, and only when both records come out new. Says how many
   * different records there are in the end.
   *
   * <p>The number of rows looked at is bounded: past it the values are spent, and the search would
   * only confirm it.
   */
  private int tradeFree(String[][] records) {
    int size = records.length;
    Map<String, Integer> held = new HashMap<>();
    for (String[] record : records) {
      count(held, keyOf(record), 1);
    }
    long[] tries = {64L * size + 100_000};
    int[] next = {0};
    for (int i = 0; i < size && held.size() < size; i++) {
      if (held.getOrDefault(keyOf(records[i]), 0) < 2) {
        continue;
      }
      for (int c = 0; c < free.size(); c++) {
        if (free.get(c) && trade(records, i, c, held, tries, next)) {
          break;
        }
      }
    }
    return held.size();
  }

  private static boolean trade(
      String[][] records, int i, int c, Map<String, Integer> held, long[] tries, int[] next) {
    int size = records.length;
    String[] mine = records[i];
    for (int step = 0; step < size && tries[0] > 0; step++) {
      int j = (int) (((long) next[0] + step) % size);
      String[] theirs = records[j];
      tries[0]--;
      if (theirs[c].equals(mine[c])) {
        continue;
      }
      String[] one = with(mine, c, theirs[c]);
      String[] other = with(theirs, c, mine[c]);
      String oneKey = keyOf(one);
      String otherKey = keyOf(other);
      if (oneKey.equals(otherKey) || held.containsKey(oneKey) || held.containsKey(otherKey)) {
        continue;
      }
      count(held, keyOf(mine), -1);
      count(held, keyOf(theirs), -1);
      count(held, oneKey, 1);
      count(held, otherKey, 1);
      records[i] = one;
      records[j] = other;
      next[0] = (j + 1) % size;
      return true;
    }
    return false;
  }

  private static void count(Map<String, Integer> held, String key, int by) {
    held.merge(key, by, (a, b) -> a + b == 0 ? null : a + b);
  }

  /**
   * Spread one column's values across the blocks before anything is arranged inside them.
   *
   * <p>A {@code text} list is laid out in exact shares over the WHOLE column, and then the
   * subject of a {@code <switch>} cuts the rows into blocks — so a block gets whichever values happened to
   * fall there, not a fair share of them. Measured on a group of four over 29 rows: the male
   * block came out {@code [7,3,4]} and {@code [6,5,3]} where an even deal is {@code [5,5,4]} and
   * {@code [5,5,4]}, and that is the difference between 13 achievable tuples and 14. The run was
   * refused for want of data it had.
   *
   * <p>Each value is split over the blocks in proportion to their sizes, largest remainder first,
   * clamped to the room a block has left. The MULTISET is untouched — the same values in the same
   * numbers, only distributed — so every declared percentage survives exactly.
   *
   * <p>Package-private rather than private so {@code BlockDealTest} can pin the rule itself. The
   * arrangement IS the output, so it deserves a test that names the values it expects rather than
   * only the shapes that happen to exercise it.
   */
  static List<List<String>> deal(List<String> column, List<Integer> sizes) {
    List<String> order = new ArrayList<>();
    Map<String, Integer> counts = new LinkedHashMap<>();
    for (String value : column) {
      if (!counts.containsKey(value)) {
        order.add(value);
      }
      counts.merge(value, 1, Integer::sum);
    }

    int total = column.size();
    List<List<String>> out = new ArrayList<>();
    for (int i = 0; i < sizes.size(); i++) {
      out.add(new ArrayList<>());
    }
    if (total == 0) {
      return out;
    }

    // Two phases, both global. FLOORS first: value v owes block b floor(want*size/total), and
    // the floors of one block can never exceed its size, because the exact shares of one block
    // sum to the size itself. Then the LEFTOVER UNITS: every claim a value holds on a block —
    // its fractional remainder there — goes into one list, sorted by remainder, ties by value
    // order then block order, and the walk assigns a unit wherever the value still has copies
    // to place and the block still has room.
    //
    // Assigning per VALUE was tried twice and starved a block both times. With equal blocks
    // every remainder is a tie, and "ties to block 0" filled it before the last value arrived
    // — [1,4] where a fair split is [2,3]. A room tie-break cured the ties and left the
    // non-ties: an ODD count cuts blocks 13/12, every value's remainder favours the 13, and
    // the fifth value landed [1,4] again — the whole difference between "count 25 collects"
    // and "at most 24". The global walk cannot starve anyone: it hands out exactly each
    // block's deficit, and a filled block simply stops winning claims.
    int valueCount = order.size();
    int blockCount = sizes.size();
    int[][] floors = new int[valueCount][blockCount];
    int[] leftover = new int[valueCount];
    int[] room = new int[blockCount];
    for (int b = 0; b < blockCount; b++) {
      room[b] = sizes.get(b);
    }
    for (int v = 0; v < valueCount; v++) {
      int want = counts.getOrDefault(order.get(v), 0);
      int placed = 0;
      for (int b = 0; b < blockCount; b++) {
        int f = (int) Math.floor((double) want * sizes.get(b) / total);
        floors[v][b] = f;
        placed += f;
        room[b] -= f;
      }
      leftover[v] = want - placed;
    }

    record Claim(double rem, int v, int b) {}
    List<Claim> claims = new ArrayList<>(valueCount * blockCount);
    for (int v = 0; v < valueCount; v++) {
      int want = counts.getOrDefault(order.get(v), 0);
      for (int b = 0; b < blockCount; b++) {
        claims.add(new Claim((double) want * sizes.get(b) / total - floors[v][b], v, b));
      }
    }
    claims.sort(
        (a, c) -> {
          int byRem = Double.compare(c.rem(), a.rem());
          if (byRem != 0) {
            return byRem;
          }
          int byValue = Integer.compare(a.v(), c.v());
          return byValue != 0 ? byValue : Integer.compare(a.b(), c.b());
        });
    for (Claim claim : claims) {
      if (leftover[claim.v()] > 0 && room[claim.b()] > 0) {
        floors[claim.v()][claim.b()]++;
        leftover[claim.v()]--;
        room[claim.b()]--;
      }
    }

    for (int b = 0; b < blockCount; b++) {
      for (int v = 0; v < valueCount; v++) {
        for (int k = 0; k < floors[v][b]; k++) {
          out.get(b).add(order.get(v));
        }
      }
    }
    return out;
  }
}
