package io.github.nickliapin.tdc.sequence;

import static org.junit.jupiter.api.Assertions.assertEquals;

import java.util.List;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.function.IntFunction;
import java.util.stream.IntStream;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;

/** Which elements a cell has after a group moved it to another row or drew it again. */
class ListItemsTest {

  /** Two rows that print alike and hold different elements, and two that print something else. */
  private static final String[] CELLS = {"a,b", "c", "a,b", "d,e,f"};

  private static final List<List<String>> ELEMENTS =
      List.of(List.of("a", "b"), List.of("c"), List.of("a,b"), List.of("d", "e", "f"));

  @Test
  @DisplayName("a moved cell keeps the elements it had on the row it came from")
  void elementsMoveWithTheCell() {
    String[] after = {"d,e,f", "c", "a,b", "a,b"};
    IntFunction<List<String>> moved =
        ListItems.moved(
            ELEMENTS::get, row -> CELLS[row], row -> after[row], () -> new int[] {0, 3});

    assertEquals(List.of("d", "e", "f"), moved.apply(0));
    assertEquals(List.of("a", "b"), moved.apply(3));
    assertEquals(List.of("c"), moved.apply(1), "a row outside the group's move keeps its own");
    assertEquals(List.of("a,b"), moved.apply(2), "and so does one that prints like a moved row");
  }

  @Test
  @DisplayName("equal texts are handed out one row each, in row order")
  void equalTextsAreTakenOnce() {
    String[] after = {"c", "a,b", "a,b", "d,e,f"};
    IntFunction<List<String>> moved =
        ListItems.moved(
            ELEMENTS::get, row -> CELLS[row], row -> after[row], () -> new int[] {0, 1, 2, 3});

    assertEquals(List.of("c"), moved.apply(0));
    assertEquals(List.of("a", "b"), moved.apply(1));
    assertEquals(List.of("a,b"), moved.apply(2));
  }

  @Test
  @DisplayName("the move is worked out once, however many threads ask first")
  void theMoveIsWorkedOutOnce() {
    int rows = 4_000;
    AtomicInteger asked = new AtomicInteger();
    IntFunction<List<String>> moved =
        ListItems.moved(
            row -> List.of("v" + row, "x"),
            row -> "v" + row + ",x",
            row -> "v" + (rows - 1 - row) + ",x",
            () -> {
              asked.incrementAndGet();
              return IntStream.range(0, rows).toArray();
            });

    IntStream.range(0, rows)
        .parallel()
        .forEach(row -> assertEquals(List.of("v" + (rows - 1 - row), "x"), moved.apply(row)));
    assertEquals(1, asked.get());
  }

  @Test
  @DisplayName("a cell drawn again is cut the way the new draw joined it")
  void aRedrawnCellHasItsOwnSeparator() {
    String[] after = {"a,b", "p;q", "r,s", "d,e,f"};
    ListItems.Redrawn[] again = {
      null, new ListItems.Redrawn(";"), new ListItems.Redrawn(null), null
    };
    IntFunction<List<String>> settled =
        ListItems.redrawn(ELEMENTS::get, row -> after[row], row -> again[row]);

    assertEquals(List.of("a", "b"), settled.apply(0));
    assertEquals(List.of("p", "q"), settled.apply(1));
    assertEquals(List.of("r,s"), settled.apply(2), "one value, whatever commas it holds");
  }

  @Test
  @DisplayName("a list joined by nothing comes apart into its characters")
  void anEmptySeparatorAddsNoElement() {
    assertEquals(List.of("x", "y", "z"), ListItems.ofCell("xyz", ""));
  }

  @Test
  @DisplayName("an empty cell and no cell have no elements")
  void nothingHasNoElements() {
    assertEquals(List.of(), ListItems.ofCell("", ","));
    assertEquals(List.of(), ListItems.ofCell(null, ","));
    assertEquals(List.of(), ListItems.ofCell("", null));
    assertEquals(List.of("a,b"), ListItems.ofCell("a,b", null));
  }
}
