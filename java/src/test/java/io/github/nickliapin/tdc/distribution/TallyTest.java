package io.github.nickliapin.tdc.distribution;

import static org.junit.jupiter.api.Assertions.assertArrayEquals;
import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertTrue;

import io.github.nickliapin.tdc.prng.Permute;
import java.util.function.IntUnaryOperator;
import java.util.stream.IntStream;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;

/**
 * Counting a group's rows in file order: the number a row gets is how many earlier rows are in the
 * same group, whichever rows were asked for first and however long the deck's window is.
 */
class TallyTest {

  private static final int KEY = Permute.key("tally-seed", "Column");
  private static final int[] OWN_LANES = {0, 1, 2};

  /** The number every row must get, by counting from the first one. */
  private static long[] counted(Deck deck, int n, int[] laneOf) {
    long[] seen = new long[deck.size()];
    long[] out = new long[n];
    for (int i = 0; i < n; i++) {
      int lane = laneOf[deck.categoryAt(i)];
      out[i] = lane < 0 ? Tally.NONE : seen[lane]++;
    }
    return out;
  }

  private static long[] before(Tally tally, int n) {
    return IntStream.range(0, n).mapToLong(tally::before).toArray();
  }

  private static Deck smallDeck() {
    return Deck.of(new long[] {37, 41, 22}, KEY);
  }

  @Test
  @DisplayName("each value's rows are numbered 0, 1, 2 … in the order of the rows")
  void inRowOrder() {
    Deck deck = smallDeck();
    assertArrayEquals(
        counted(deck, 2500, OWN_LANES), before(Tally.of(deck, 3, OWN_LANES), 2500));
  }

  @Test
  @DisplayName("a row gets the same number whichever rows were asked for before it")
  void anyOrder() {
    Deck deck = smallDeck();
    long[] expected = counted(deck, 2500, OWN_LANES);
    Tally tally = Tally.of(deck, 3, OWN_LANES);
    for (int k = 0; k < 2500; k++) {
      int i = (int) ((k * 1601L) % 2500);
      assertEquals(expected[i], tally.before(i), "row " + i);
    }
  }

  @Test
  @DisplayName("the row of a number is found")
  void rowOfNumber() {
    Deck deck = smallDeck();
    long[] expected = counted(deck, 2500, OWN_LANES);
    Tally tally = Tally.of(deck, 3, OWN_LANES);
    for (int i = 0; i < 2500; i++) {
      assertEquals(i, tally.rowOf(deck.categoryAt(i), expected[i]));
    }
  }

  @Test
  @DisplayName("several values count as one lane, and a card in no lane is left out")
  void sharedLane() {
    Deck deck = smallDeck();
    int[] laneOf = {0, Tally.NONE, 0};
    assertArrayEquals(counted(deck, 1000, laneOf), before(Tally.of(deck, 1, laneOf), 1000));
  }

  @Test
  @DisplayName("the totals before a row are what each lane holds above it")
  void totals() {
    Deck deck = smallDeck();
    Tally tally = Tally.of(deck, 3, OWN_LANES);
    for (int n : new int[] {0, 1, 99, 100, 101, 250, 2500}) {
      long[] want = new long[3];
      for (int i = 0; i < n; i++) {
        want[deck.categoryAt(i)]++;
      }
      assertArrayEquals(want, tally.totals(n), "before row " + n);
    }
  }

  @Test
  @DisplayName("each card can add a step of its own")
  void steps() {
    Deck deck = smallDeck();
    int[] steps = {1, 2, 3};
    Tally tally = Tally.of(deck, 1, new int[3], steps);
    long sum = 0;
    for (int i = 0; i < 1000; i++) {
      assertEquals(sum, tally.before(i), "row " + i);
      sum += steps[deck.categoryAt(i)];
    }
  }

  /** 20,011 is prime, so its rows never line up with a power of two. */
  private static Deck longDeck() {
    Deck deck = Deck.of(new long[] {7000, 13011}, KEY);
    assertEquals(20011, deck.window());
    return deck;
  }

  @Test
  @DisplayName("a window longer than one stretch of memory is numbered reading forward")
  void longWindowForward() {
    Deck deck = longDeck();
    int n = 3 * deck.window() + 500;
    assertArrayEquals(
        counted(deck, n, OWN_LANES), before(Tally.of(deck, 2, new int[] {0, 1}), n));
  }

  @Test
  @DisplayName("a row reached by a jump, forward or back, gets the same number")
  void longWindowJumps() {
    Deck deck = longDeck();
    long[] expected = counted(deck, 3 * deck.window() + 500, OWN_LANES);
    Tally tally = Tally.of(deck, 2, new int[] {0, 1});
    for (int i : new int[] {45_000, 45_001, 3, 19_999, 60_100, 20_011, 20_010, 0, 59_000}) {
      assertEquals(expected[i], tally.before(i), "row " + i);
    }
  }

  @Test
  @DisplayName("a reader that looks ahead and comes back keeps getting the same numbers")
  void looksAhead() {
    Deck deck = longDeck();
    long[] expected = counted(deck, 9300, OWN_LANES);
    Tally tally = Tally.of(deck, 2, new int[] {0, 1});
    for (int i = 0; i + 300 < 9000; i += 100) {
      assertEquals(expected[i + 300], tally.before(i + 300), "row " + (i + 300));
      assertEquals(expected[i], tally.before(i), "row " + i);
    }
  }

  @Test
  @DisplayName("a column with no window of its own is counted from the first row")
  void noWindow() {
    int[] asked = {0};
    IntUnaryOperator lane = i -> i % 3 == 0 ? Tally.NONE : i % 3 == 1 ? 0 : 1;
    Tally tally =
        Tally.counting(
            2,
            i -> {
              asked[0]++;
              return lane.applyAsInt((int) i);
            });
    assertEquals(Tally.NONE, tally.before(0));
    assertEquals(3333, tally.before(10_000));
    assertEquals(Tally.NONE, tally.before(9_999));
    assertEquals(3332, tally.before(9_998));
    assertArrayEquals(new long[] {3333, 3333}, tally.totals(9_999));
    // A row is worked out once however often its neighbours are asked for.
    assertTrue(asked[0] < 2 * 10_001, "asked " + asked[0] + " times");
  }

  @Test
  @DisplayName("what one row holds is read without counting anything")
  void oneRowAlone() {
    int[] asked = {0};
    Tally tally =
        Tally.counting(
            1,
            i -> {
              asked[0]++;
              return 0;
            });
    assertEquals(0, tally.card(5_000_000));
    assertEquals(1, asked[0]);
  }

  @Test
  @DisplayName("a deck dealt once over the whole run is numbered in row order too")
  void wholeRun() {
    Deck deck = Deck.forWholeRun(777, new long[] {20, 80}, "seed", "G");
    int[] lanes = {0, 1};
    Tally tally = Tally.of(deck, 2, lanes);
    assertArrayEquals(counted(deck, 777, lanes), before(tally, 777));
    assertArrayEquals(new long[] {deck.q()[0], deck.q()[1]}, tally.totals(777));
  }

  @Test
  @DisplayName("several threads reading one tally each get every row's own number")
  void severalReaders() {
    Deck deck = longDeck();
    int n = 2 * deck.window();
    long[] expected = counted(deck, n, OWN_LANES);
    Tally tally = Tally.of(deck, 2, new int[] {0, 1});
    long wrong =
        IntStream.range(0, 4 * n)
            .parallel()
            .map(k -> k % n)
            .filter(i -> tally.before(i) != expected[i])
            .count();
    assertEquals(0, wrong);
  }
}
