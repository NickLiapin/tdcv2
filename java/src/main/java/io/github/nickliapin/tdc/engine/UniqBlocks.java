package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.sequence.Uniq;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashMap;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

/**
 * Making records unique when a value may not go to every row.
 *
 * <p>{@link Uniq#arrange} deals whole columns afresh, so it needs every value to be as good on one
 * row as on another. A value that answers to something on its row ({@link BoundColumns}) is not: rows
 * may trade it only when they give the same answer. So the rows are cut into blocks that agree on
 * everything asked about, and each block is arranged on its own.
 *
 * <p>What still repeats — between two blocks, or in one too small to arrange — trades one column at
 * a time. A column asks less than the block does: only what it answers to itself. Beside a list that
 * is walked down the file every block is one value of the list, while a number drawn around {@code
 * M} may stand on any row of the same {@code M}, and a column nothing binds on any row at all. The
 * blocks a column may cross are its CLASS.
 *
 * <p>Both kinds of {@code uniq} come here: a config-level {@code <uniq>} group and {@code
 * uniq="true"} on a record of several fields.
 *
 * @param blocks positions of the rows that agree on everything asked about, in order of first
 *     appearance
 * @param classes for each column, the class of each block: a value may go to any block of the same
 *     class
 * @param kept whether each column of a record belongs to its row, and is not drawn again either;
 *     {@code null} for a group, whose members say it themselves ({@link GroupMembers})
 */
record UniqBlocks(List<List<Integer>> blocks, List<List<Integer>> classes, List<Boolean> kept) {

  /** The most values × blocks a column is spread over; past it a value hardly repeats anyway. */
  private static final long DEAL_LIMIT = 4_000_000;

  /**
   * Cut {@code rows} by the key they all have to agree on, and say how far each column may go.
   *
   * @param each one key for a column, a part of the whole one; a column without a key goes anywhere
   */
  static UniqBlocks cut(List<Integer> rows, RowTies.Answer key, List<RowTies.Answer> each) {
    Map<String, List<Integer>> byKey = new LinkedHashMap<>();
    for (int k = 0; k < rows.size(); k++) {
      String name = key == null ? "" : key.of(rows.get(k), k);
      byKey.computeIfAbsent(name, unused -> new ArrayList<>()).add(k);
    }
    List<List<Integer>> blocks = new ArrayList<>(byKey.values());
    List<List<Integer>> classes = new ArrayList<>();
    for (RowTies.Answer ofColumn : each) {
      Map<String, Integer> ids = new HashMap<>();
      List<Integer> ofBlock = new ArrayList<>(blocks.size());
      for (List<Integer> block : blocks) {
        int k = block.get(0);
        String name = ofColumn == null ? "" : ofColumn.of(rows.get(k), k);
        ids.putIfAbsent(name, ids.size());
        ofBlock.add(ids.get(name));
      }
      classes.add(ofBlock);
    }
    return new UniqBlocks(blocks, classes, null);
  }

  /** The blocks of a record with {@code uniq="true"}: by what its fields answer to above it. */
  static UniqBlocks ofRecord(
      List<Config.Field> fields,
      List<Integer> rows,
      MemoryEngine.Siblings registry,
      Map<String, List<String>> produced) {
    List<RowTies> ties = new ArrayList<>();
    List<Boolean> kept = new ArrayList<>();
    List<RowTies.Answer> own = new ArrayList<>();
    List<RowTies.Answer> each = new ArrayList<>();
    for (Config.Field field : fields) {
      RowTies tie = BoundColumns.ofGen(field.gen(), registry.has(), name -> false);
      // The record is not in the registry yet, so a field that belongs to its row is asked here.
      List<String> drawn = produced.get(field.name());
      List<RowTies.Answer> itself =
          tie.own() ? List.of((row, k) -> k < drawn.size() ? drawn.get(k) : "") : List.of();
      ties.add(tie);
      kept.add(tie.own());
      own.addAll(itself);
      each.add(tie.key(registry, itself));
    }
    UniqBlocks cut = cut(rows, RowTies.merged(ties).key(registry, own), each);
    return new UniqBlocks(cut.blocks, cut.classes, kept);
  }

  /**
   * Rearrange {@code columns} so that no record repeats, each value staying where its class lets
   * it. {@code distinct} is how many different records there are, or — short of all — how many the
   * values allow.
   *
   * <p>From a fair deal first. A fair share can be more than a block has a use for — beside one value
   * of a walked list it is one of a kind — so a deal that does not come out is followed by the values
   * where they were drawn.
   */
  Uniq.Arrangement arrange(List<List<String>> columns) {
    return arrange(columns, key -> false);
  }

  /**
   * {@link #arrange(List)}, with no record that is {@code taken} either; {@code distinct} counts only
   * the records that are not.
   */
  Uniq.Arrangement arrange(List<List<String>> columns, ExactUniq.Membership taken) {
    int size = columns.isEmpty() ? 0 : columns.get(0).size();
    List<List<List<String>>> asDrawn = new ArrayList<>();
    List<List<List<String>>> dealt = new ArrayList<>();
    boolean moved = false;
    for (int c = 0; c < columns.size(); c++) {
      List<String> column = columns.get(c);
      List<List<String>> parts = new ArrayList<>();
      blocks.forEach(block -> parts.add(block.stream().map(column::get).toList()));
      asDrawn.add(parts);
      List<List<String>> fair = new ArrayList<>(parts);
      moved |= dealByClass(column, classes.get(c), fair);
      dealt.add(fair);
    }
    Uniq.Arrangement fair = arrangeFrom(columns, dealt, taken);
    if (fair.distinct() == size || !moved) {
      return fair;
    }
    Uniq.Arrangement drawn = arrangeFrom(columns, asDrawn, taken);
    return drawn.distinct() > fair.distinct() ? drawn : fair;
  }

  /** {@link #arrange} from one start: {@code parts} is the values of each column in each block. */
  private Uniq.Arrangement arrangeFrom(
      List<List<String>> columns, List<List<List<String>>> parts, ExactUniq.Membership taken) {
    int size = columns.isEmpty() ? 0 : columns.get(0).size();
    List<List<List<String>>> inBlock = new ArrayList<>();
    for (int b = 0; b < blocks.size(); b++) {
      List<List<String>> cells = new ArrayList<>();
      for (List<List<String>> ofColumn : parts) {
        cells.add(ofColumn.get(b));
      }
      inBlock.add(cells);
    }

    // Every block is measured before any of them is refused, because the number the refusal carries
    // has to describe the run the user asked for: a shape that renders 23 rows was refused at 24
    // saying "at most 11", which is what one of its two blocks holds.
    int reach = 0;
    for (List<List<String>> cells : inBlock) {
      reach += Uniq.upperBound(countsOf(cells));
    }
    // The columns that may leave their block first: they have the most rows to choose from.
    List<Integer> order = new ArrayList<>();
    int crossing = 0;
    for (int c = 0; c < classes.size(); c++) {
      if (new HashSet<>(classes.get(c)).size() < blocks.size()) {
        order.add(crossing++, c);
      } else {
        order.add(c);
      }
    }
    if (reach < size && (crossing == 0 || Uniq.upperBound(countsOf(columns)) < size)) {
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

    int distinct = tradeRepeats(records, order, taken);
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

  /**
   * Spread one column fairly over the blocks of each class, into {@code parts}; a block it leaves
   * alone keeps what was drawn on it. Says whether anything was spread.
   *
   * <p>One block means nothing was cut, and spreading anyway is NOT a no-op: it regroups the column
   * by value, a different order for the arrangement to work from. Many small blocks are left as drawn
   * too: a block of three rows has no share of two hundred values to be fair about.
   */
  private boolean dealByClass(
      List<String> column, List<Integer> classOf, List<List<String>> parts) {
    Map<Integer, List<Integer>> held = new LinkedHashMap<>();
    for (int b = 0; b < classOf.size(); b++) {
      held.computeIfAbsent(classOf.get(b), unused -> new ArrayList<>()).add(b);
    }
    boolean moved = false;
    for (List<Integer> members : held.values()) {
      List<Integer> rows =
          members.stream().flatMap(b -> blocks.get(b).stream()).sorted().toList();
      if (members.size() < 2 || members.size() * 8L > Math.max(rows.size(), 64)) {
        continue;
      }
      List<String> values = rows.stream().map(column::get).toList();
      if ((long) Uniq.valueCounts(values).size() * members.size() > DEAL_LIMIT) {
        continue;
      }
      List<List<String>> dealt =
          deal(values, members.stream().map(b -> blocks.get(b).size()).toList());
      for (int at = 0; at < members.size(); at++) {
        parts.set(members.get(at), dealt.get(at));
      }
      moved = true;
    }
    return moved;
  }

  /**
   * A record as one text, which no two different records share: SOH joins the cells, as in the keys
   * of {@link ExactUniq}, and a value cannot contain it.
   */
  static String keyOf(String[] record) {
    return String.join(String.valueOf(ExactUniq.JOIN), record);
  }

  private static String[] with(String[] record, int c, String value) {
    String[] changed = record.clone();
    changed[c] = value;
    return changed;
  }

  /** The rows of one class of one column, and where the last search among them stopped. */
  private static final class Mates {
    private final List<Integer> rows = new ArrayList<>();
    private int next;
  }

  /**
   * Give each repeated or taken record a value from another row of the column's class, and that row
   * its own — only when both records come out new. {@code order} is the columns, the first to be tried
   * first. Says how many different records that are not taken there are in the end.
   *
   * <p>The number of rows looked at is bounded: past it the values are spent, and the search would
   * only confirm it.
   */
  private int tradeRepeats(
      String[][] records, List<Integer> order, ExactUniq.Membership taken) {
    int size = records.length;
    Map<String, Integer> held = new HashMap<>();
    for (String[] record : records) {
      count(held, keyOf(record), 1);
    }
    if (free(held, taken) == size) {
      return size;
    }
    int[] blockAt = new int[size];
    for (int b = 0; b < blocks.size(); b++) {
      for (int k : blocks.get(b)) {
        blockAt[k] = b;
      }
    }
    List<Map<Integer, Mates>> mates = new ArrayList<>();
    for (List<Integer> ofBlock : classes) {
      Map<Integer, Mates> byClass = new HashMap<>();
      for (int k = 0; k < size; k++) {
        byClass.computeIfAbsent(ofBlock.get(blockAt[k]), unused -> new Mates()).rows.add(k);
      }
      mates.add(byClass);
    }
    long[] tries = {64L * size + 100_000};
    for (int i = 0; i < size; i++) {
      String key = keyOf(records[i]);
      if (held.getOrDefault(key, 0) < 2 && !taken.has(key)) {
        continue;
      }
      for (int c : order) {
        Mates among = mates.get(c).get(classes.get(c).get(blockAt[i]));
        if (trade(records, i, c, held, taken, tries, among)) {
          break;
        }
      }
    }
    return free(held, taken);
  }

  /** How many different records there are that are not taken. */
  private static int free(Map<String, Integer> held, ExactUniq.Membership taken) {
    int free = 0;
    for (String key : held.keySet()) {
      if (!taken.has(key)) {
        free++;
      }
    }
    return free;
  }

  private static boolean trade(
      String[][] records,
      int i,
      int c,
      Map<String, Integer> held,
      ExactUniq.Membership taken,
      long[] tries,
      Mates among) {
    int size = among.rows.size();
    String[] mine = records[i];
    for (int step = 0; step < size && tries[0] > 0; step++) {
      int at = (int) (((long) among.next + step) % size);
      int j = among.rows.get(at);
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
      if (taken.has(oneKey) || taken.has(otherKey)) {
        continue;
      }
      count(held, keyOf(mine), -1);
      count(held, keyOf(theirs), -1);
      count(held, oneKey, 1);
      count(held, otherKey, 1);
      records[i] = one;
      records[j] = other;
      among.next = (at + 1) % size;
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
    // Walked again while anything is left: a claim takes one unit at a time, and with many blocks a
    // value can be owed several and find every block but one full. What was left over used to be
    // dropped, and the rows it belonged to came out empty.
    while (Arrays.stream(leftover).anyMatch(units -> units > 0)) {
      for (Claim claim : claims) {
        if (leftover[claim.v()] > 0 && room[claim.b()] > 0) {
          floors[claim.v()][claim.b()]++;
          leftover[claim.v()]--;
          room[claim.b()]--;
        }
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
