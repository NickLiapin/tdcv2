package io.github.nickliapin.tdc;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertThrows;
import static org.junit.jupiter.api.Assertions.assertTrue;

import com.fasterxml.jackson.databind.JsonNode;
import com.fasterxml.jackson.databind.ObjectMapper;
import io.github.nickliapin.tdc.expr.Evaluate;
import io.github.nickliapin.tdc.generators.Counter;
import io.github.nickliapin.tdc.lib.Numbers;
import io.github.nickliapin.tdc.prng.Random;
import java.io.IOException;
import java.math.BigInteger;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.Map;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.CsvSource;

/** How a number becomes text and is read back: a double against the shared vectors, a counter at its edges. */
class NumbersTest {

  @Test
  void aDoublePrintsAsTheReferencePrintsIt() throws IOException {
    Path file = Path.of(System.getProperty("tdc.fixtures")).resolve("cross-language/number-vectors.json");
    int count = 0;
    for (JsonNode v : new ObjectMapper().readTree(Files.readString(file)).get("vectors")) {
      String bits = v.get("bits").asText();
      double value = Double.longBitsToDouble(Long.parseUnsignedLong(bits, 16));
      assertEquals(bits + " " + v.get("text").asText(), bits + " " + Numbers.toText(value));
      count++;
    }
    assertTrue(count > 400);
  }

  @Test
  void aTextCountsAsTheNumberTheReferenceReads() throws IOException {
    Path file = Path.of(System.getProperty("tdc.fixtures")).resolve("cross-language/number-vectors.json");
    int count = 0;
    for (JsonNode r : new ObjectMapper().readTree(Files.readString(file)).get("reads")) {
      String text = r.get("text").asText();
      double value = Evaluate.jsNumber(text);
      String bits =
          Double.isNaN(value) ? "NaN" : String.format("%016x", Double.doubleToRawLongBits(value));
      assertEquals(text + ": " + r.get("bits").asText(), text + ": " + bits);
      count++;
    }
    assertTrue(count > 80);
  }

  @Test
  void aRangeWiderThanOneDrawReadsItsDrawsAsOneInteger() throws IOException {
    Path file = Path.of(System.getProperty("tdc.fixtures")).resolve("cross-language/range-vectors.json");
    int count = 0;
    for (JsonNode v : new ObjectMapper().readTree(Files.readString(file)).get("vectors")) {
      BigInteger size = new BigInteger(v.get("size").asText());
      long[] draws = new long[v.get("draws").size()];
      for (int i = 0; i < draws.length; i++) {
        draws[i] = v.get("draws").get(i).asLong();
      }
      String offset = v.get("offset").asText();
      assertEquals(draws.length, Random.drawsNeeded(size), size.toString());
      assertEquals(offset, Random.offsetOf(size, draws).toString(), size.toString());
      if (size.bitLength() < Long.SIZE) {
        long plain = Random.offsetOf(size.longValue(), draws[0], draws[1]);
        assertEquals(offset, Long.toString(plain), size.toString());
      }
      count++;
    }
    assertTrue(count > 100);
  }

  @ParameterizedTest
  @CsvSource({
    "0, 9223372036854775807, 1, true, 9223372036854775807",
    "9223372036854775807, 9223372036854775807, 2, false, -9223372036854775807",
    "0, -9223372036854775808, 1, true, -9223372036854775808",
  })
  void aCounterReachesTheEndsOfSixtyFourBits(
      String value, String step, long row, boolean up, String expected) {
    assertEquals(expected, Counter.valueAt(Map.of("value", value, "step", step), row, up));
  }

  @Test
  void aCounterPastTheEndIsRefusedByName() {
    var e =
        assertThrows(
            IllegalArgumentException.class,
            () -> Counter.valueAt(Map.of("value", "0", "step", "-9223372036854775808"), 1, false));
    assertEquals(
        "a counter cannot reach 9223372036854775808: it is outside the signed 64-bit range",
        e.getMessage());
  }
}
