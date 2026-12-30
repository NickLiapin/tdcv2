package io.github.nickliapin.tdc.sequence;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertFalse;
import static org.junit.jupiter.api.Assertions.assertThrows;
import static org.junit.jupiter.api.Assertions.assertTrue;

import io.github.nickliapin.tdc.sequence.DistinctRepair.Firmness;
import io.github.nickliapin.tdc.sequence.DistinctRepair.RowCell;
import java.util.Arrays;
import java.util.List;
import java.util.stream.IntStream;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;

/** A row of a {@code <distinct>} that repeats a value. */
class SettleRowTest {

  private record Drawn(String value) implements DistinctRepair.HasValue {}

  private static RowCell<Drawn> cell(String value, Firmness firmness, String... next) {
    return cell(value, firmness, List.of(next), List.of(next));
  }

  /**
   * A cell that prints {@code next[attempt - 1]} when it is drawn again, and the last of them from
   * then on; {@code free} is what it prints once it may leave its case.
   */
  private static RowCell<Drawn> cell(
      String value, Firmness firmness, List<String> next, List<String> free) {
    return new RowCell<>(
        value,
        firmness,
        "missing"::equals,
        (attempt, keep) -> {
          List<String> from = keep ? next : free;
          return new Drawn(from.isEmpty() ? value : from.get(Math.min(attempt, from.size()) - 1));
        },
        attempts -> new IllegalStateException(value + " after " + attempts));
  }

  private static List<String> settled(List<RowCell<Drawn>> cells) {
    List<Drawn> drawn = DistinctRepair.settleRow(cells);
    return IntStream.range(0, cells.size())
        .mapToObj(m -> drawn.get(m) == null ? cells.get(m).value() : drawn.get(m).value())
        .toList();
  }

  @Test
  @DisplayName("sees a repeat, and none between blanks")
  void repeatsOnRow() {
    assertTrue(DistinctRepair.repeatsOnRow(List.of("a", "b", "a")));
    assertFalse(DistinctRepair.repeatsOnRow(Arrays.asList("", "b", "", null, null)));
  }

  @Test
  @DisplayName("draws the least firm cell again, wherever it is written")
  void leastFirm() {
    assertEquals(
        List.of("b", "a"),
        settled(List.of(cell("a", Firmness.DRAWN, "b"), cell("a", Firmness.DEALT, "c"))));
    assertEquals(
        List.of("b", "a"),
        settled(List.of(cell("a", Firmness.DEALT, "b"), cell("a", Firmness.FIXED, "c"))));
  }

  @Test
  @DisplayName("draws the later one again when both stand alike")
  void laterOne() {
    assertEquals(
        List.of("a", "c"),
        settled(List.of(cell("a", Firmness.DEALT, "b"), cell("a", Firmness.DEALT, "c"))));
  }

  @Test
  @DisplayName("asks the others to make way for a cell that has one value")
  void makesWay() {
    assertEquals(
        List.of("b", "a"),
        settled(List.of(cell("a", Firmness.DEALT, "b"), cell("a", Firmness.DRAWN, "a"))));
  }

  @Test
  @DisplayName("leaves the case of a cell only when nothing else is left")
  void leavesItsCase() {
    assertEquals(
        List.of("a", "d"),
        settled(
            List.of(
                cell("a", Firmness.FIXED, "a"),
                cell("a", Firmness.DRAWN, List.of("a"), List.of("d")))));
  }

  @Test
  @DisplayName("does not move a fixed cell for one that can be moved")
  void fixedStays() {
    List<RowCell<Drawn>> cells =
        List.of(cell("a", Firmness.FIXED, "b"), cell("a", Firmness.DRAWN, "a"));
    IllegalStateException refused =
        assertThrows(IllegalStateException.class, () -> DistinctRepair.settleRow(cells));
    assertEquals("a after 1000", refused.getMessage());
  }

  @Test
  @DisplayName("passes over a redraw that missing= left blank")
  void passesOverMissing() {
    assertEquals(
        List.of("a", "c"),
        settled(
            List.of(cell("a", Firmness.DEALT), cell("a", Firmness.DEALT, "missing", "a", "c"))));
  }
}
