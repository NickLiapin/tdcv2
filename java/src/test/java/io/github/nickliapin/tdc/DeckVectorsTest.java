package io.github.nickliapin.tdc;

import static org.junit.jupiter.api.Assertions.assertArrayEquals;
import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertNotEquals;
import static org.junit.jupiter.api.Assertions.assertThrows;
import static org.junit.jupiter.api.Assertions.assertTrue;

import com.fasterxml.jackson.databind.JsonNode;
import com.fasterxml.jackson.databind.ObjectMapper;
import io.github.nickliapin.tdc.distribution.Deck;
import io.github.nickliapin.tdc.distribution.EvenDeal;
import io.github.nickliapin.tdc.distribution.PercentMask;
import io.github.nickliapin.tdc.distribution.Tally;
import io.github.nickliapin.tdc.generators.Repeat;
import io.github.nickliapin.tdc.prng.Permute;
import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.Arrays;
import java.util.HashSet;
import java.util.List;
import java.util.Set;
import java.util.stream.IntStream;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;

/**
 * Decks, checked against {@code fixtures/cross-language/deck-vectors.json} — the file every
 * implementation reads — and against the properties the reference's own deck tests hold.
 *
 * <p>Every key, weight source, shape, rescale, deal, repeat slot and whole-run deck the file
 * pins is recomputed here from what the file states. A mismatch is never a reason to edit the
 * vectors: they are what "the same bytes in every language" means.
 */
class DeckVectorsTest {

  private static final ObjectMapper JSON = new ObjectMapper();

  private static JsonNode vectors() throws IOException {
    String dir = System.getProperty("tdc.fixtures");
    assertTrue(dir != null && !dir.isBlank(), "system property tdc.fixtures is not set");
    Path root = Path.of(dir, "cross-language");
    JsonNode manifest = JSON.readTree(Files.readString(root.resolve("manifest.json")));
    Path file = root.resolve(manifest.get("vectorFiles").get("deck").asText());
    return JSON.readTree(Files.readString(file));
  }

  private static long[] longs(JsonNode array) {
    long[] out = new long[array.size()];
    for (int i = 0; i < out.length; i++) {
      out[i] = array.get(i).asLong();
    }
    return out;
  }

  private static int[] ints(JsonNode array) {
    int[] out = new int[array.size()];
    for (int i = 0; i < out.length; i++) {
      out[i] = array.get(i).asInt();
    }
    return out;
  }

  private static double[] doubles(JsonNode array) {
    double[] out = new double[array.size()];
    for (int i = 0; i < out.length; i++) {
      out[i] = array.get(i).asDouble();
    }
    return out;
  }

  /** Every value counted on its own. */
  private static int[] ownLanes(Deck deck) {
    return IntStream.range(0, deck.size()).toArray();
  }

  /** A shape as the file states it: {@code a}, {@code S}, {@code W}, {@code q}. */
  private static void assertShape(JsonNode expected, Deck.Shape shape, String label) {
    assertArrayEquals(ints(expected.get("a")), shape.a(), label + ": a");
    assertEquals(expected.get("S").asInt(), shape.sum(), label + ": S");
    assertEquals(expected.get("W").asInt(), shape.window(), label + ": W");
    assertArrayEquals(ints(expected.get("q")), shape.q(), label + ": q");
  }

  @Test
  @DisplayName("the file uses schema 1 and pins every section")
  void everySection() throws IOException {
    JsonNode doc = vectors();
    assertEquals(1, doc.get("schemaVersion").asInt());
    for (String section :
        List.of(
            "windowKey",
            "evenSlots",
            "permuteKey",
            "weights",
            "rescale",
            "deals",
            "tallies",
            "repeats",
            "wholeRun")) {
      assertTrue(doc.get(section).size() > 0, section + " is empty");
    }
  }

  @Test
  @DisplayName("windowKey reproduces every pinned key, as an unsigned 32-bit number")
  void windowKeys() throws IOException {
    for (JsonNode v : vectors().get("windowKey")) {
      int key = (int) v.get("key").asLong();
      long w = v.get("w").asLong();
      assertEquals(
          v.get("expected").asLong(),
          Integer.toUnsignedLong(EvenDeal.windowKey(key, w)),
          () -> "windowKey(" + v.get("key") + ", " + v.get("w") + ")");
    }
  }

  @Test
  @DisplayName("a window is dealt evenly, place by place")
  void evenSlots() throws IOException {
    for (JsonNode v : vectors().get("evenSlots")) {
      int n = v.get("n").asInt();
      int key = (int) v.get("key").asLong();
      EvenDeal deal = EvenDeal.of(n);
      int[] got = Arrays.stream(ints(v.get("places"))).map(o -> deal.slot(o, key)).toArray();
      assertArrayEquals(ints(v.get("slots")), got, () -> n + " cards under " + v.get("key"));
    }
  }

  @Test
  @DisplayName("permuteKey reproduces every pinned key")
  void permuteKeys() throws IOException {
    for (JsonNode v : vectors().get("permuteKey")) {
      assertEquals(
          v.get("expected").asLong(),
          Integer.toUnsignedLong(Permute.key(v.get("seed").asText(), v.get("stream").asText())));
    }
  }

  @Test
  @DisplayName("every weight source becomes the pinned integers and shape")
  void weightSources() throws IOException {
    for (JsonNode v : vectors().get("weights")) {
      String source = v.get("source").asText();
      long[] weights =
          switch (source) {
            case "mask" -> Deck.maskWeights(v.get("mask").asText(), v.get("valueCount").asInt());
            case "equal" -> Deck.equalWeights(v.get("valueCount").asInt());
            case "decimal" -> Deck.decimalWeights(doubles(v.get("values")));
            default -> longs(v.get("weights"));
          };
      assertArrayEquals(longs(v.get("weights")), weights, v::toString);
      assertShape(v.get("shape"), Deck.shape(weights), v.toString());
    }
  }

  @Test
  @DisplayName("a deck heavier than 2^30 seats is rescaled to the pinned shape")
  void rescales() throws IOException {
    for (JsonNode v : vectors().get("rescale")) {
      Deck.Shape shape = Deck.shape(longs(v.get("weights")));
      assertShape(v.get("shape"), shape, v.toString());
      assertTrue(shape.sum() <= 1 << 30);
    }
  }

  @Test
  @DisplayName("a deck deals the pinned slot, category and rank at every row")
  void deals() throws IOException {
    for (JsonNode v : vectors().get("deals")) {
      int key = Permute.key(v.get("seed").asText(), v.get("stream").asText());
      assertEquals(v.get("key").asLong(), Integer.toUnsignedLong(key));
      Deck deck = Deck.of(longs(v.get("weights")), key);
      assertEquals(v.get("W").asInt(), deck.window());
      Tally tally = Tally.of(deck, deck.size(), ownLanes(deck));
      for (JsonNode row : v.get("rows")) {
        long idx = row.get("idx").asLong();
        String label = v.get("stream").asText() + " at " + idx;
        assertEquals(row.get("slot").asInt(), deck.slotAt(idx), label);
        assertEquals(row.get("category").asInt(), deck.categoryAt(idx), label);
        // Left out where counting the earlier rows would walk a very long window.
        if (row.has("rank")) {
          assertEquals(row.get("rank").asLong(), tally.before(idx), label);
        }
      }
    }
  }

  @Test
  @DisplayName("the rows of a group are counted in the order of the file")
  void tallies() throws IOException {
    for (JsonNode v : vectors().get("tallies")) {
      Deck deck =
          Deck.of(
              longs(v.get("weights")),
              Permute.key(v.get("seed").asText(), v.get("stream").asText()));
      int[] laneOf = ints(v.get("lanes"));
      int lanes = Arrays.stream(laneOf).max().orElse(-1) + 1;
      Tally tally = Tally.of(deck, lanes, laneOf);
      for (JsonNode row : v.get("rows")) {
        long idx = row.get("idx").asLong();
        String label = v.get("stream").asText() + " at " + idx;
        long before = row.get("before").isNull() ? Tally.NONE : row.get("before").asLong();
        assertEquals(before, tally.before(idx), label);
        assertArrayEquals(longs(row.get("totals")), tally.totals(idx), label);
      }
    }
  }

  @Test
  @DisplayName("a uniq member is dealt from one window the size of its population")
  void wholeRun() throws IOException {
    for (JsonNode v : vectors().get("wholeRun")) {
      int n = v.get("n").asInt();
      Deck deck =
          Deck.forWholeRun(n, longs(v.get("weights")), v.get("seed").asText(),
              v.get("stream").asText());
      assertEquals(v.get("key").asLong(), Integer.toUnsignedLong(deck.key()));
      assertEquals(n, deck.window());
      assertArrayEquals(ints(v.get("q")), deck.q());
      int sum = 0;
      for (int q : deck.q()) {
        sum += q;
      }
      assertEquals(n, sum);
      Tally tally = Tally.of(deck, deck.size(), ownLanes(deck));
      for (JsonNode row : v.get("rows")) {
        long idx = row.get("idx").asLong();
        assertEquals(row.get("slot").asInt(), deck.slotAt(idx));
        assertEquals(row.get("category").asInt(), deck.categoryAt(idx));
        assertEquals(row.get("rank").asLong(), tally.before(idx));
      }
    }
  }

  @Test
  @DisplayName("the repeat slot arithmetic over the lengths deck")
  void repeats() throws IOException {
    for (JsonNode v : vectors().get("repeats")) {
      JsonNode r = v.get("repeat");
      int min = r.get("min").asInt();
      int max = r.get("max").asInt();
      double[] lengths = r.has("lengths") ? doubles(r.get("lengths")) : null;
      Repeat.Spec spec = new Repeat.Spec(min, max, ",", null, false, lengths);
      Repeat.Deal deal = Repeat.deal(spec, v.get("seed").asText(), v.get("stream").asText());
      for (JsonNode row : v.get("rows")) {
        long p = row.get("p").asLong();
        Repeat.Slots at = deal.at(p);
        assertEquals(row.get("keep").asInt(), at.keep(), "keep at " + p);
        assertEquals(row.get("start").asLong(), at.start(), "start at " + p);
      }
    }
  }

  // ------------------------------------------------------ the reference's own deck properties

  private static final int KEY = Permute.key("deck-seed", "Column");

  @Test
  @DisplayName("a small deck is reduced by its gcd and widened to a multiple of 100")
  void smallDeckShape() {
    Deck.Shape shape = Deck.shape(new long[] {60, 40});
    assertArrayEquals(new int[] {3, 2}, shape.a());
    assertEquals(5, shape.sum());
    assertEquals(100, shape.window());
    assertArrayEquals(new int[] {60, 40}, shape.q());
    assertArrayEquals(new int[] {0, 60}, shape.lo());
    assertArrayEquals(new int[] {60, 100}, shape.hi());
    assertEquals(300, Deck.shape(new long[] {1, 1, 1}).window());
    assertEquals(1000, Deck.shape(new long[] {333, 333, 334}).window());
  }

  @Test
  @DisplayName("a zero weight is a value that never appears; all zeros is refused")
  void zeroWeights() {
    Deck.Shape shape = Deck.shape(new long[] {0, 5, 0, 5});
    assertArrayEquals(new int[] {0, 1, 0, 1}, shape.a());
    assertArrayEquals(new int[] {0, 50, 0, 50}, shape.q());
    assertArrayEquals(new int[] {0, 0, 50, 50}, shape.lo());
    IllegalArgumentException none =
        assertThrows(IllegalArgumentException.class, () -> Deck.shape(new long[] {0, 0}));
    assertTrue(none.getMessage().contains("every weight is zero"));
    assertThrows(IllegalArgumentException.class, () -> Deck.shape(new long[0]));
  }

  @Test
  @DisplayName("a percent mask is read as exact integers, empties sharing the remainder")
  void masks() {
    assertArrayEquals(new long[] {60, 40}, Deck.maskWeights("60,40", 2));
    assertArrayEquals(new long[] {125, 875}, Deck.maskWeights("12.5,87.5", 2));
    assertArrayEquals(new long[] {30, 40, 30}, Deck.maskWeights("30,40", 3));
    assertArrayEquals(new long[] {50, 50, 100}, Deck.maskWeights(",50", 3));
    assertArrayEquals(new long[] {50, 50, 0}, Deck.maskWeights("50,50", 3));
    assertThrows(PercentMask.MaskException.class, () -> Deck.maskWeights("30,40", 2));
    assertThrows(PercentMask.MaskException.class, () -> Deck.maskWeights("10,nope,", 3));
    assertArrayEquals(new long[] {1, 1, 1}, Deck.percentWeights(null, 3));
    assertArrayEquals(new long[] {1, 1}, Deck.percentWeights(" ", 2));
  }

  @Test
  @DisplayName("every full window holds each value exactly q times, in a fresh order")
  void fullWindows() {
    Deck deck = Deck.of(new long[] {60, 25, 15}, KEY);
    for (int windows : new int[] {1, 3, 10}) {
      int[] counts = new int[3];
      for (int i = 0; i < windows * deck.window(); i++) {
        counts[deck.categoryAt(i)]++;
      }
      assertArrayEquals(
          new int[] {deck.q()[0] * windows, deck.q()[1] * windows, deck.q()[2] * windows},
          counts);
    }
    int differ = 0;
    for (int o = 0; o < deck.window(); o++) {
      if (deck.slotAt(o) != deck.slotAt(deck.window() + o)) {
        differ++;
      }
    }
    assertTrue(differ > deck.window() / 2);
  }

  @Test
  @DisplayName("windowKey moves with the window")
  void windowKeysDiffer() {
    Set<Integer> seen = new HashSet<>();
    for (int w = 0; w < 1000; w++) {
      seen.add(EvenDeal.windowKey(KEY, w));
    }
    assertEquals(1000, seen.size());
    assertNotEquals(EvenDeal.windowKey(KEY, 0), EvenDeal.windowKey(KEY, 1));
  }
}
