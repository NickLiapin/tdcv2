package io.github.nickliapin.tdc.stats;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.List;
import java.util.concurrent.atomic.AtomicReference;

/**
 * Noise that remembers — a first-order autoregression any row of which can be computed on its own.
 *
 * <p>{@code noise_correlation="ρ"} promises that a row and the row h later correlate at exactly ρ^h,
 * for every h and every ρ in (−1, 1), and that each row has the spread {@code noise=} names. The
 * textbook way is a recurrence, {@code e(t) = ρ·e(t−1) + √(1−ρ²)·z(t)}, and a seekable engine cannot
 * run one: row 900,000 would have to replay 900,000 rows. Cutting its memory off after 64 rows is
 * not a way out — at ρ = 0.999 the weight of the 64th row back is still 0.94, and rows 32 apart came
 * out correlated at 0.50 instead of 0.97.
 *
 * <p>The process is Markov: given the values at two rows, everything between them is independent of
 * everything outside. So it is built from the ends inwards. The rows are cut into blocks of B, a
 * power of two so large that ρ^B is below the last bit of a double; rows a whole block apart are
 * independent as far as any double can tell, so each block boundary simply takes its own draw.
 * Inside a block, the row halfway between two known ones is
 *
 * <pre>
 * e(mid) = a·(e(left) + e(right)) + s·z(mid)
 * a = r/(1 + r²),   s = √((1 − r²)/(1 + r²)),   r = ρ^(half the distance)
 * </pre>
 *
 * which is the exact distribution of the middle given the ends. Halving again and again reaches any
 * row in log₂B steps — 16 for ρ = 0.999. Every row spends its own one draw, keyed by its own number,
 * so a value depends on the seed, the column, the row and ρ, and on nothing else.
 *
 * <p>Every line mirrors {@code typescript/src/generators/correlated-noise.ts} in the same order.
 */
public final class CorrelatedNoise {

  /** ρ^B below this is nothing: half the last bit of 1. */
  private static final double NO_CORRELATION = 1.1102230246251565e-16;

  /**
   * The deepest halving, a block of 2^40 rows.
   *
   * <p>Reached only by a ρ within 3e-11 of ±1, which is still correlated with itself a trillion rows
   * later. Such a run is one block long, so the far end is drawn GIVEN the near one, and the promise
   * holds there as well.
   */
  private static final int DEEPEST = 40;

  /** How a row's own standard normal is drawn. */
  @FunctionalInterface
  public interface Draw {
    double at(long row);
  }

  /** What halving a stretch of {@code 2 * half} rows takes. */
  private record Halving(long half, double pull, double spread) {}

  private final Draw draw;
  private final Halving[] steps;
  private final long block;
  private final double endsPull;
  private final double endsSpread;

  /** The walk nobody is using right now. A second thread reading the same column starts its own. */
  private final AtomicReference<Walk> idle = new AtomicReference<>();

  public CorrelatedNoise(double rho, Draw draw) {
    this.draw = draw;
    // r = ρ^h and 1 − r² for h = 1, 2, 4, …, by squaring. The second is carried on its own: next to
    // ρ = 1 the subtraction would have no digits left to give.
    List<Halving> found = new ArrayList<>();
    double r = rho;
    double gap = 1 - Math.abs(rho);
    long size = 1;
    while (Math.abs(r) > NO_CORRELATION && found.size() < DEEPEST) {
      double squared = r * r;
      double gapSquared = gap * (2 - gap);
      found.add(
          new Halving(size, r / (1 + squared), Math.sqrt(gapSquared / (1 + squared))));
      r = squared;
      gap = gapSquared;
      size *= 2;
    }
    Collections.reverse(found);
    this.steps = found.toArray(new Halving[0]);
    this.block = size;
    // The ends of a block are independent, unless ρ is too close to 1 for one.
    this.endsPull = Math.abs(r) > NO_CORRELATION ? r : 0;
    this.endsSpread = Math.sqrt(gap * (2 - gap));
  }

  /** The noise of one row. */
  public double at(long row) {
    if (steps.length == 0) {
      return draw.at(row);
    }
    Walk walk = idle.getAndSet(null);
    if (walk == null) {
      walk = new Walk();
    }
    double value = walk.to(row);
    idle.set(walk);
    return value;
  }

  /**
   * The last path down a block. Walking forward then costs one draw a row however strong the
   * correlation; a jump costs log₂B of them and cannot give a different number.
   */
  private final class Walk {
    private long start = -1;
    private double first;
    private double last;
    private final long[] pathRow = new long[steps.length];
    private final double[] pathValue = new double[steps.length];

    Walk() {
      Arrays.fill(pathRow, -1);
    }

    double to(long row) {
      long at = row - row % block;
      if (at != start) {
        first = start >= 0 && at == start + block ? last : draw.at(at);
        double far = draw.at(at + block);
        last = endsPull == 0 ? far : endsPull * first + endsSpread * far;
        start = at;
      }
      if (row == at) {
        return first;
      }
      double left = first;
      double right = last;
      long leftRow = at;
      for (int level = 0; level < steps.length; level += 1) {
        Halving step = steps[level];
        long middle = leftRow + step.half;
        if (pathRow[level] != middle) {
          pathValue[level] = step.pull * (left + right) + step.spread * draw.at(middle);
          pathRow[level] = middle;
        }
        double value = pathValue[level];
        if (row == middle) {
          return value;
        }
        if (row < middle) {
          right = value;
        } else {
          left = value;
          leftRow = middle;
        }
      }
      return left;
    }
  }
}
