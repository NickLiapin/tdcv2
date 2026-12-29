package io.github.nickliapin.tdc.stats;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.lib.Numbers;
import io.github.nickliapin.tdc.mathx.TdcMath;
import io.github.nickliapin.tdc.prng.Prng;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import java.util.function.IntUnaryOperator;

/**
 * {@code <gen type="timeseries" .../>} — a value that depends on when it happened.
 *
 * <p>The layered model every real series is built from:
 *
 * <pre>{@code value(i) = base + trend·i + Σ amplitude·cos(2π·(i − peak)/period) + noise·e(i)}</pre>
 *
 * <p>A trend, one or more seasonal waves, and noise, with the row index as the clock. Sales,
 * sensor readings and traffic look like this. A uniform draw over the same range does not, and
 * anything that plots the column will show the difference immediately.
 *
 * <p>Like the counters, the value comes from the absolute row index rather than from the row
 * before it, so any row can be computed on its own.
 */
public final class Timeseries {

  /** One seasonal wave: how long it is, how far it swings, and where it peaks. */
  public record Wave(
      double period,
      double amplitude,
      /**
       * Which row the wave peaks on, or null for the classic sine.
       *
       * <p>A plain {@code sin(2π·i/period)} crosses zero at row 0 and peaks a QUARTER PERIOD
       * later, so a year of daily rows peaks in early April — the one season nobody means by
       * "warmer in summer". {@code peak_at} names the ROW rather than a shift, because the row
       * is what the author knows: 181 of 365 is the first of July, the first row being 0.
       */
      Double peakAt) {}

  public record Spec(
      double base,
      double trend,
      /**
       * The seasonal waves, in the order written. Empty means no seasonality.
       *
       * <p>A list rather than one wave because real series carry more than one season at a time:
       * shop takings rise on Saturdays AND in December, and a model given only the weekly wave
       * has nothing to find in the yearly one. The waves simply sum.
       */
      List<Wave> waves,
      /** Standard deviation of the noise; zero means no noise, and no draws. */
      double noiseSd,
      /**
       * How strongly one row's noise carries into the next, in (−1, 1): rows h apart correlate at
       * ρ^h.
       *
       * <p>Zero is independent (white) noise. See {@link CorrelatedNoise}. Real
       * measurement error is rarely independent: a sensor reading high today tends to read high
       * tomorrow, and a model tested only against white noise has never met the case it will
       * actually fail on.
       */
      double noiseCorrelation,
      int decimals) {

    public boolean hasNoise() {
      return noiseSd != 0;
    }
  }

  private Timeseries() {}

  public static List<String> generate(Map<String, String> attrs, int count, Prng.Sfc32 prng) {
    return generate(attrs, count, prng, i -> i);
  }

  /**
   * The same over the rows {@code rowAt} names: the series is read at the ROW, so one value redrawn
   * for row 7 is still row 7 of the wave.
   */
  public static List<String> generate(
      Map<String, String> attrs, int count, Prng.Sfc32 prng, IntUnaryOperator rowAt) {
    Spec spec = parse(attrs);
    boolean noisy = spec.hasNoise();
    double spread =
        Math.sqrt((1 - spec.noiseCorrelation()) * (1 + spec.noiseCorrelation()));
    double noise = 0;
    List<String> out = new ArrayList<>(count);
    for (int i = 0; i < count; i++) {
      // Two uniforms per row when there is noise, none at all when there is not — the draw
      // budget has to be exactly this, or a column declared after this one shifts.
      if (noisy) {
        double own =
            standardNormal(Distribution.openUnit(prng.next()), Distribution.openUnit(prng.next()));
        // A shared stream has no rows to seek to and is only ever read in order, so the textbook
        // recurrence serves: the same process CorrelatedNoise builds where there are rows.
        noise = i == 0 ? own : spec.noiseCorrelation() * noise + spread * own;
      }
      out.add(format(valueAt(spec, rowAt.applyAsInt(i), noise), spec.decimals()));
    }
    return out;
  }

  public static Spec parse(Map<String, String> attrs) {
    List<Double> periods = numberList(attrs, "period");
    List<Double> amplitudes = numberList(attrs, "amplitude");
    List<Double> peaks = numberList(attrs, "peak_at");
    for (double period : periods) {
      if (period < 0) {
        throw new IllegalArgumentException("timeseries: \"period\" must be >= 0");
      }
    }
    // The three lists describe the same waves position by position, so a length that disagrees is
    // not a wave anybody can draw. The validator says this first and better; this is the backstop
    // for callers who build a gen through the library without validating.
    if (amplitudes.size() > 1 && amplitudes.size() != periods.size()) {
      throw new IllegalArgumentException(
          "timeseries: \"amplitude\" must have as many entries as \"period\"");
    }
    if (!peaks.isEmpty() && peaks.size() != periods.size()) {
      throw new IllegalArgumentException(
          "timeseries: \"peak_at\" must have as many entries as \"period\"");
    }
    List<Wave> waves = new ArrayList<>(periods.size());
    for (int k = 0; k < periods.size(); k++) {
      // One amplitude for many periods is the shorthand for waves of equal height; the far more
      // common case is one of each, which reads the same.
      double amplitude =
          amplitudes.isEmpty() ? 0 : amplitudes.get(amplitudes.size() == 1 ? 0 : k);
      waves.add(new Wave(periods.get(k), amplitude, peaks.isEmpty() ? null : peaks.get(k)));
    }

    double noiseSd = number(attrs, "noise", 0);
    if (noiseSd < 0) {
      throw new IllegalArgumentException("timeseries: \"noise\" must be >= 0");
    }
    double noiseCorrelation = number(attrs, "noise_correlation", 0);
    if (!(Math.abs(noiseCorrelation) < 1)) {
      throw new IllegalArgumentException(
          "timeseries: \"noise_correlation\" must be between -1 and 1");
    }

    String decimalsRaw = attrs.get("decimals");
    int decimals;
    if (decimalsRaw == null || Whitespace.trim(decimalsRaw).isEmpty()) {
      decimals = 0;
    } else {
      try {
        decimals = Numbers.whole(decimalsRaw);
      } catch (NumberFormatException e) {
        throw new IllegalArgumentException("timeseries: \"decimals\" must be a whole number from 0 to 10");
      }
      if (decimals < 0 || decimals > 10) {
        throw new IllegalArgumentException("timeseries: \"decimals\" must be a whole number from 0 to 10");
      }
    }

    return new Spec(
        number(attrs, "base", 0), number(attrs, "trend", 0), waves, noiseSd, noiseCorrelation,
        decimals);
  }

  /**
   * The noise layer of one column, {@code row → e(row)}: the row's own draw, or the remembering kind
   * when {@code noise_correlation} asks for it.
   */
  public static CorrelatedNoise.Draw noiseAt(Spec spec, CorrelatedNoise.Draw draw) {
    if (!spec.hasNoise()) {
      return row -> 0;
    }
    return spec.noiseCorrelation() == 0
        ? draw
        : new CorrelatedNoise(spec.noiseCorrelation(), draw)::at;
  }

  /** A standard normal deviate by Box–Muller, from two uniforms in (0,1). */
  public static double standardNormal(double u1, double u2) {
    return Math.sqrt(-2 * TdcMath.log(u1)) * TdcMath.cos(2 * Math.PI * u2);
  }

  public static double valueAt(Spec spec, int i, double e) {
    double v = spec.base() + spec.trend() * i;
    for (Wave wave : spec.waves()) {
      if (wave.period() <= 0 || wave.amplitude() == 0) {
        continue;
      }
      // One formula for both. `cos` peaks where its argument is zero, so the wave peaks exactly
      // on `peak`. The DEFAULT peak is a quarter period in, which is where a plain
      // `sin(2π·i/period)` already peaked — so a config without `peak_at` produces the same
      // bytes it always did, without a second branch saying so.
      double peak = wave.peakAt() == null ? wave.period() / 4 : wave.peakAt();
      v += wave.amplitude() * TdcMath.cos(2 * Math.PI * (i - peak) / wave.period());
    }
    if (spec.noiseSd() != 0) {
      v += spec.noiseSd() * e;
    }
    return v;
  }

  /** A comma-separated list of numbers, or an empty list when the attribute is absent. */
  private static List<Double> numberList(Map<String, String> attrs, String key) {
    String raw = attrs.get(key);
    if (raw == null || Whitespace.trim(raw).isEmpty()) {
      return List.of();
    }
    List<Double> out = new ArrayList<>();
    for (String piece : raw.split(",", -1)) {
      try {
        double n = Numbers.decimal(piece);
        if (!Double.isFinite(n)) {
          throw new NumberFormatException();
        }
        out.add(n);
      } catch (NumberFormatException e) {
        throw new IllegalArgumentException(
            "timeseries: \"" + key + "\" must be a number (got \"" + raw + "\")");
      }
    }
    return out;
  }

  private static String format(double v, int decimals) {
    return io.github.nickliapin.tdc.lib.Fixed.toFixed(v, decimals);
  }

  private static double number(Map<String, String> attrs, String key, double fallback) {
    String raw = attrs.get(key);
    if (raw == null || Whitespace.trim(raw).isEmpty()) {
      return fallback;
    }
    try {
      double n = Numbers.decimal(raw);
      if (!Double.isFinite(n)) {
        throw new NumberFormatException();
      }
      return n;
    } catch (NumberFormatException e) {
      throw new IllegalArgumentException(
          "timeseries: \"" + key + "\" must be a number (got \"" + raw + "\")");
    }
  }
}
