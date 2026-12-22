package io.github.nickliapin.tdc.generators;

import static org.junit.jupiter.api.Assertions.assertArrayEquals;
import static org.junit.jupiter.api.Assertions.assertEquals;

import java.util.Map;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;

/**
 * The lengths of a {@code repeat=} are dealt before any value is, and a row's values are the slots
 * after the ones the rows above it took.
 */
class RepeatDealTest {

  private static Repeat.Deal deal(Map<String, String> attrs) {
    return Repeat.deal(Repeat.parse(attrs), "seed", "col");
  }

  @Test
  @DisplayName("a window of rows holds each length equally and takes its slots without a gap")
  void slotsRunOn() {
    // Three equal lengths: a window of 300 rows, a hundred of each length, 600 slots. Read down
    // the file the values are the deck's cards in order, which is what makes every hundred of them
    // hold each share exactly.
    Repeat.Deal deal = deal(Map.of("repeat", "1..3"));
    long taken = 0;
    int[] lengths = new int[4];
    for (int p = 0; p < 900; p++) {
      assertEquals(new Repeat.Slots(deal.keepAt(p), taken), deal.at(p), "row " + p);
      lengths[deal.keepAt(p)]++;
      taken += deal.keepAt(p);
      if (p % 300 == 299) {
        assertEquals((p + 1) / 300 * 600L, taken);
        int each = (p + 1) / 3;
        assertArrayEquals(new int[] {0, each, each, each}, lengths);
      }
    }
  }

  @Test
  @DisplayName("lengths= is held per window, and an empty row takes nothing")
  void weightedLengths() {
    Repeat.Deal deal = deal(Map.of("repeat", "0..2", "lengths", "50,30,20"));
    int[] lengths = new int[3];
    for (int p = 0; p < 200; p++) {
      lengths[deal.keepAt(p)]++;
    }
    assertArrayEquals(new int[] {100, 60, 40}, lengths);
    assertEquals(60 + 80, deal.at(200).start());
  }

  @Test
  @DisplayName("a fixed repeat takes the same slots a row, however far the row")
  void fixedRepeat() {
    Repeat.Deal deal = deal(Map.of("repeat", "3"));
    for (int p : new int[] {0, 1, 99, 100, 12_345}) {
      assertEquals(new Repeat.Slots(3, 3L * p), deal.at(p));
    }
  }
}
