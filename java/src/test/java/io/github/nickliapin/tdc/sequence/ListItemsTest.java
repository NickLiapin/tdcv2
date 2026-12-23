package io.github.nickliapin.tdc.sequence;

import static org.junit.jupiter.api.Assertions.assertEquals;

import java.util.List;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;

/** How a cell's text comes apart into the elements of its list. */
class ListItemsTest {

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
