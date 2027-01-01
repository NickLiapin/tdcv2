package io.github.nickliapin.tdc.lib;

import java.math.BigDecimal;
import java.math.RoundingMode;

/**
 * A number rounded to a fixed number of places, a half away from zero.
 *
 * <p>What is rounded is the number the value is printed as. The double behind 56.025 is a little
 * less than that, and a tax printed in full as 56.025 became 56.02. A number of more than fifteen
 * digits has no such shorter writing, and there the double itself is rounded.
 */
public final class Fixed {

  private Fixed() {}

  public static String toFixed(double value, int decimals) {
    // From 1e21 up JavaScript's own toFixed gives the exponent form, and so do the other ports.
    if (Double.isNaN(value) || Double.isInfinite(value) || Math.abs(value) >= 1e21) {
      return Numbers.toText(value);
    }
    Decimals.Written written = Decimals.written(value);
    BigDecimal exact = written == null ? new BigDecimal(value) : written.exactly();
    return exact.setScale(decimals, RoundingMode.HALF_UP).toPlainString();
  }
}
