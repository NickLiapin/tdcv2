package io.github.nickliapin.tdc.engine;

import static org.junit.jupiter.api.Assertions.assertArrayEquals;
import static org.junit.jupiter.api.Assertions.assertEquals;

import java.util.concurrent.atomic.AtomicInteger;
import java.util.function.IntUnaryOperator;
import java.util.stream.IntStream;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;

/** Which row a cell came from once a uniq group has moved the texts. */
class SettledCellsTest {

  private static int[] sources(String[] before, String[] after, int... moved) {
    IntUnaryOperator from =
        SettledCells.sourceOf(row -> before[row], row -> after[row], () -> moved);
    return IntStream.range(0, before.length).map(from).toArray();
  }

  @Test
  @DisplayName("a moved cell comes from the row that lost its text")
  void aCellComesFromTheRowThatLostIt() {
    String[] before = {"a", "b", "c", "d"};
    String[] after = {"d", "b", "a", "c"};
    assertArrayEquals(new int[] {3, 1, 0, 2}, sources(before, after, 0, 2, 3));
  }

  @Test
  @DisplayName("a row whose text did not change keeps its cell, moved or not")
  void anUnchangedRowKeepsItsCell() {
    // Rows 0 and 2 print alike and stand beside different things; row 2 was not touched.
    String[] before = {"a,b", "c", "a,b", "d"};
    String[] after = {"d", "c", "a,b", "a,b"};
    assertArrayEquals(new int[] {3, 1, 2, 0}, sources(before, after, 0, 2, 3));
  }

  @Test
  @DisplayName("equal texts are handed out one row each, in the order of the file")
  void equalTextsAreTakenOnce() {
    String[] before = {"x", "x", "y", "z"};
    String[] after = {"y", "z", "x", "x"};
    assertArrayEquals(new int[] {2, 3, 0, 1}, sources(before, after, 0, 1, 2, 3));
  }

  @Test
  @DisplayName("the move is worked out once, however many threads ask first")
  void theMoveIsWorkedOutOnce() {
    int rows = 4_000;
    AtomicInteger asked = new AtomicInteger();
    IntUnaryOperator from =
        SettledCells.sourceOf(
            row -> "v" + row,
            row -> "v" + (rows - 1 - row),
            () -> {
              asked.incrementAndGet();
              return IntStream.range(0, rows).toArray();
            });

    IntStream.range(0, rows)
        .parallel()
        .forEach(row -> assertEquals(rows - 1 - row, from.applyAsInt(row)));
    assertEquals(1, asked.get());
  }
}
