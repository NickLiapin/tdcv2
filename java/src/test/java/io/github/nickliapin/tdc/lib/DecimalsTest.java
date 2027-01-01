package io.github.nickliapin.tdc.lib;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertTrue;

import com.fasterxml.jackson.databind.JsonNode;
import com.fasterxml.jackson.databind.ObjectMapper;
import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;

/** Arithmetic on the numbers as they are written, against answers worked out on fractions. */
class DecimalsTest {

  private static JsonNode fixture() throws IOException {
    return new ObjectMapper()
        .readTree(
            Files.readString(
                Path.of("..", "fixtures", "cross-language", "decimal-vectors.json")
                    .toAbsolutePath()
                    .normalize()));
  }

  @Test
  @DisplayName("an operator gives the double nearest to the exact answer")
  void anOperatorGivesTheNearestDouble() throws IOException {
    int seen = 0;
    for (JsonNode vector : fixture().get("arithmetic")) {
      double a = vector.get("a").asDouble();
      double b = vector.get("b").asDouble();
      double got =
          switch (vector.get("op").asText()) {
            case "+" -> Decimals.plus(a, b);
            case "-" -> Decimals.minus(a, b);
            case "*" -> Decimals.times(a, b);
            case "/" -> Decimals.dividedBy(a, b);
            case "%" -> Decimals.remainder(a, b);
            case "pow" -> Decimals.power(a, b);
            default -> throw new IllegalStateException(vector.toString());
          };
      // assertEquals on doubles compares the bits, which is the claim.
      assertEquals(vector.get("value").asDouble(), got, vector.toString());
      seen++;
    }
    assertTrue(seen > 1000, "the fixture lost its vectors");
  }

  @Test
  @DisplayName("what is rounded is the number that is printed")
  void whatIsRoundedIsTheNumberThatIsPrinted() throws IOException {
    for (JsonNode v : fixture().get("rounding")) {
      assertEquals(
          v.get("text").asText(),
          Fixed.toFixed(v.get("number").asDouble(), v.get("decimals").asInt()),
          v.toString());
    }
  }

  @Test
  @DisplayName("what is no number is left to the double")
  void whatIsNoNumberIsLeftToTheDouble() {
    assertTrue(Double.isNaN(Decimals.plus(Double.NaN, 1)));
    assertEquals(Double.POSITIVE_INFINITY, Decimals.times(Double.POSITIVE_INFINITY, 2));
    assertEquals(Double.POSITIVE_INFINITY, Decimals.dividedBy(1, 0));
    assertTrue(Double.isNaN(Decimals.dividedBy(0, 0)));
  }
}
