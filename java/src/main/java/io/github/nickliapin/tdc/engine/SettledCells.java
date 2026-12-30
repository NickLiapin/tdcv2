package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.sequence.DistinctRepair;
import io.github.nickliapin.tdc.sequence.ListItems;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Deque;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.Objects;
import java.util.function.IntFunction;
import java.util.function.IntUnaryOperator;
import java.util.function.Supplier;

/**
 * What goes with a cell when a {@code <distinct>} draws it again or a {@code <uniq>} moves it to
 * another row: the elements of its list and the date it was printed from ({@link Instants}).
 *
 * <p>Both groups are settled on the finished TEXTS, so both would leave what stands beside the text
 * behind.
 */
final class SettledCells {

  private SettledCells() {}

  /**
   * One value drawn again for one row, and what is known of it beside the text.
   *
   * @param separator what joins it when it is a list; null for a single value
   * @param instant the date it was printed from; null for a text
   */
  record Drawn(String value, String separator, Long instant)
      implements DistinctRepair.HasValue {}

  /**
   * What the cell of a row became, where a group did not leave it alone.
   *
   * @param again the new draw; null when the cell of another row was put there
   * @param from that row
   */
  record Became(Drawn again, int from) {

    static Became drawn(Drawn again) {
      return again == null ? null : new Became(again, -1);
    }
  }

  /**
   * The elements of a member of a group once some of its cells were drawn again: a row the group
   * left alone keeps its own, and a row it drew again has those of the new draw.
   *
   * @param after the column with the new cells in it
   */
  static IntFunction<List<String>> itemsOf(
      IntFunction<List<String>> before, IntFunction<String> after, IntFunction<Became> became) {
    return row -> {
      Became now = became.apply(row);
      if (now == null || now.again() == null) {
        return before.apply(now == null ? row : now.from());
      }
      return ListItems.ofCell(after.apply(row), now.again().separator());
    };
  }

  /** The dates of a member of a group once some of its cells were drawn again, by the same rule. */
  static IntFunction<Long> instantsOf(IntFunction<Long> before, IntFunction<Became> became) {
    return row -> {
      Became now = became.apply(row);
      if (now == null || now.again() == null) {
        return before.apply(now == null ? row : now.from());
      }
      return now.again().instant();
    };
  }

  /**
   * Which row each cell of a {@code <uniq>} member came from, once its group moved them: a row not
   * among {@code moved} kept its own. Worked out on the first read, once, whichever thread asks: a
   * config that never reads what stands beside the text must not pay for the pairing.
   */
  static IntUnaryOperator sourceOf(
      IntFunction<String> before, IntFunction<String> after, Supplier<int[]> moved) {
    return new IntUnaryOperator() {
      private volatile Map<Integer, Integer> from;

      @Override
      public int applyAsInt(int row) {
        Map<Integer, Integer> sources = from;
        if (sources == null) {
          synchronized (this) {
            sources = from;
            if (sources == null) {
              sources = sourceRows(before, after, moved.get());
              from = sources;
            }
          }
        }
        return sources.getOrDefault(row, row);
      }
    };
  }

  /**
   * Which row each moved cell came from, told by the texts alone.
   *
   * <p>The group rearranges texts, so between {@code rows} the column holds the same ones as before.
   * A row whose text did not change kept its cell. Each other row, in the order of the file, takes
   * the first row, not taken yet, that lost its text. Two cells can print alike and differ in what
   * stands beside them — two times of one day — and either answer is a cell that was drawn and is
   * printed once, on a row that shows its text.
   */
  static Map<Integer, Integer> sourceRows(
      IntFunction<String> before, IntFunction<String> after, int[] rows) {
    List<Integer> changed = new ArrayList<>();
    Map<String, Deque<Integer>> holders = new HashMap<>();
    for (int row : rows) {
      String text = textOf(before, row);
      if (!text.equals(textOf(after, row))) {
        changed.add(row);
        holders.computeIfAbsent(text, held -> new ArrayDeque<>()).add(row);
      }
    }
    Map<Integer, Integer> from = new HashMap<>();
    for (int row : changed) {
      Deque<Integer> held = holders.get(textOf(after, row));
      Integer source = held == null ? null : held.poll();
      if (source != null) {
        from.put(row, source);
      }
    }
    return from;
  }

  private static String textOf(IntFunction<String> column, int row) {
    return Objects.requireNonNullElse(column.apply(row), "");
  }
}
