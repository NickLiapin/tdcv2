package io.github.nickliapin.tdc;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertTrue;

import com.fasterxml.jackson.databind.JsonNode;
import com.fasterxml.jackson.databind.ObjectMapper;
import io.github.nickliapin.tdc.mathx.TdcMath;
import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import org.junit.jupiter.api.DisplayName;
import org.junit.jupiter.api.Test;

/**
 * TdcMath against the shared cross-language vectors, bit for bit.
 *
 * <p>The reference implementation checks that {@code value} is within 4 ulp of the true answer.
 * What a port has to show is that it returns the SAME double, at the arguments where a different
 * order of operations or a host libm would not: next to zeros and poles, and very far out.
 */
class MathVectorsTest {

  @Test
  @DisplayName("every function gives the shared double")
  void everyFunctionGivesTheSharedDouble() throws IOException {
    JsonNode fixture =
        new ObjectMapper()
            .readTree(
                Files.readString(
                    Path.of("..", "fixtures", "cross-language", "math-vectors.json")
                        .toAbsolutePath()
                        .normalize()));
    int seen = 0;
    for (JsonNode vector : fixture.get("vectors")) {
      String fn = vector.get("fn").asText();
      double[] args = new double[vector.get("args").size()];
      for (int i = 0; i < args.length; i++) {
        args[i] = vector.get("args").get(i).asDouble();
      }
      // assertEquals on doubles compares the bits, which is the claim.
      assertEquals(
          vector.get("value").asDouble(), call(fn, args), fn + "(" + vector.get("args") + ")");
      seen++;
    }
    assertTrue(seen > 500, "the fixture lost its vectors");
  }

  private static double call(String fn, double[] a) {
    return switch (fn) {
      case "sqrt" -> TdcMath.sqrt(a[0]);
      case "exp" -> TdcMath.exp(a[0]);
      case "log" -> TdcMath.log(a[0]);
      case "log2" -> TdcMath.log2(a[0]);
      case "log10" -> TdcMath.log10(a[0]);
      case "log1p" -> TdcMath.log1p(a[0]);
      case "expm1" -> TdcMath.expm1(a[0]);
      case "sin" -> TdcMath.sin(a[0]);
      case "cos" -> TdcMath.cos(a[0]);
      case "tan" -> TdcMath.tan(a[0]);
      case "asin" -> TdcMath.asin(a[0]);
      case "acos" -> TdcMath.acos(a[0]);
      case "atan" -> TdcMath.atan(a[0]);
      case "atan2" -> TdcMath.atan2(a[0], a[1]);
      case "sinh" -> TdcMath.sinh(a[0]);
      case "cosh" -> TdcMath.cosh(a[0]);
      case "tanh" -> TdcMath.tanh(a[0]);
      case "asinh" -> TdcMath.asinh(a[0]);
      case "acosh" -> TdcMath.acosh(a[0]);
      case "atanh" -> TdcMath.atanh(a[0]);
      case "cbrt" -> TdcMath.cbrt(a[0]);
      case "hypot" -> TdcMath.hypot(a[0], a[1]);
      case "pow" -> TdcMath.pow(a[0], a[1]);
      case "gauss" -> TdcMath.gauss(a[0], a[1], a[2]);
      case "erf" -> TdcMath.erf(a[0]);
      case "erfc" -> TdcMath.erfc(a[0]);
      case "gamma" -> TdcMath.gamma(a[0]);
      case "lgamma" -> TdcMath.lgamma(a[0]);
      case "digamma" -> TdcMath.digamma(a[0]);
      case "zeta" -> TdcMath.zeta(a[0]);
      case "beta" -> TdcMath.beta(a[0], a[1]);
      case "degrees" -> TdcMath.degrees(a[0]);
      case "radians" -> TdcMath.radians(a[0]);
      default -> throw new IllegalArgumentException("no such function: " + fn);
    };
  }
}
