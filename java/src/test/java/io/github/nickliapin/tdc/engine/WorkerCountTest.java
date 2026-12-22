package io.github.nickliapin.tdc.engine;

import static org.junit.jupiter.api.Assertions.assertEquals;

import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;

/** How many threads a run gets when nobody said, and that saying so is obeyed. */
class WorkerCountTest {

  @Test
  @DisplayName("a run that just passes the threshold gets a few threads, a long one gets them all")
  void growsWithTheRows() {
    assertEquals(1, Parallel.resolveWorkers(null, true, 99_999, 11));
    assertEquals(4, Parallel.resolveWorkers(null, true, 100_000, 11));
    assertEquals(8, Parallel.resolveWorkers(null, true, 200_000, 11));
    assertEquals(11, Parallel.resolveWorkers(null, true, 275_000, 11));
    assertEquals(11, Parallel.resolveWorkers(null, true, 10_000_000, 11));
  }

  @Test
  @DisplayName("a small machine is never asked for more threads than it has to spare")
  void staysWithinTheMachine() {
    assertEquals(3, Parallel.resolveWorkers(null, true, 100_000, 3));
    assertEquals(1, Parallel.resolveWorkers(null, true, 10_000_000, 1));
  }

  @Test
  @DisplayName("--jobs is taken as written, unless the run cannot be split")
  void anExplicitCountWins() {
    assertEquals(16, Parallel.resolveWorkers(16, true, 100, 11));
    assertEquals(1, Parallel.resolveWorkers(16, false, 1_000_000, 11));
    assertEquals(1, Parallel.resolveWorkers(null, false, 1_000_000, 11));
  }
}
