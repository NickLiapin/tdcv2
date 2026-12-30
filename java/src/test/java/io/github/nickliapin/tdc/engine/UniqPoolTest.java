package io.github.nickliapin.tdc.engine;

import static org.junit.jupiter.api.Assertions.assertNull;
import static org.junit.jupiter.api.Assertions.assertTrue;

import java.util.Collections;
import java.util.List;
import java.util.stream.IntStream;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;

/** The repair pool of a {@code <uniq>} group: what it looks at, not only what it answers. */
class UniqPoolTest {

  @Test
  @DisplayName("rows that share a blank are not compared pair by pair")
  void aSearchThatCannotHelpIsSkipped() {
    // A member skipped by its parent= is blank on every row here, so only the sums vary and a trade
    // moves whole records. Every repeated row used to be tried against every other: 20,000 rows took
    // seconds, and each doubling took four times longer.
    int size = 2000;
    List<String> sums = IntStream.range(0, size).mapToObj(i -> String.valueOf(i % 1800)).toList();
    List<List<String>> columns = List.of(Collections.nCopies(size, ""), sums);
    List<Integer> rows = IntStream.range(0, size).boxed().toList();
    int[] asked = {0};
    ExactUniq.Membership taken = key -> ++asked[0] < 0;
    assertNull(UniqPool.eachBlock(columns, rows, null, taken, new ExactUniq.RepairReport(null)));
    assertTrue(asked[0] <= size, "asked " + asked[0] + " times");
  }
}
