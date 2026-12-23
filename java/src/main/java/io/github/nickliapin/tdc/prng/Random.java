package io.github.nickliapin.tdc.prng;

import java.math.BigInteger;
import java.util.ArrayList;
import java.util.List;

/**
 * Draws built on top of a raw {@link Prng.Sfc32}.
 *
 * <p>Kept apart from the generator itself so the generator stays small enough to audit against
 * the reference line by line. Everything here consumes a documented number of draws, which is
 * what makes two implementations produce the same data rather than merely similar-looking data.
 */
public final class Random {

  private Random() {}

  /**
   * An integer in {@code [min, max)} — half-open, as in the reference. Callers that mean an
   * inclusive upper bound pass {@code max + 1}, and every one of them says so at the call site.
   */
  public static int nextInt(Prng.Sfc32 prng, int min, int max) {
    return (int) Math.floor(prng.next() * (max - min) + min);
  }

  /** How many values one draw can take: it is {@code k / 2^32}. */
  private static final long ONE_DRAW = 1L << 32;

  /** How many draws name every offset below {@code size}: one for each 32 bits it takes to write them. */
  public static int drawsNeeded(BigInteger size) {
    return Math.max(1, (size.subtract(BigInteger.ONE).bitLength() + 31) / 32);
  }

  /**
   * The offset below {@code size} that several draws name together, each given as its {@code k}.
   * They are read as one integer and the first is the high end: it says about where in the range,
   * the rest say exactly.
   */
  public static BigInteger offsetOf(BigInteger size, long[] draws) {
    BigInteger k = BigInteger.ZERO;
    for (long draw : draws) {
      k = k.shiftLeft(32).or(BigInteger.valueOf(draw));
    }
    return k.multiply(size).shiftRight(32 * draws.length);
  }

  /**
   * An offset in {@code [0, size)}, every one of them possible however large the size.
   *
   * <p>One draw while it can name them all, and one more for every further 32 bits. A single draw
   * over more than 2^32 numbers reached 2^32 of them and no more, evenly spaced: a number from
   * {@code 1..9223372036854775807} was even on every row.
   *
   * <p>The caller's generator belongs to one value — it is keyed by the column and the row — so
   * the extra draw moves nothing else.
   */
  public static BigInteger offset(Prng.Sfc32 prng, BigInteger size) {
    if (size.bitLength() < Long.SIZE) {
      return BigInteger.valueOf(offset(prng, size.longValue()));
    }
    long[] draws = new long[drawsNeeded(size)];
    for (int i = 0; i < draws.length; i++) {
      draws[i] = (long) (prng.next() * ONE_DRAW);
    }
    return offsetOf(size, draws);
  }

  /** The same for a size that fits a {@code long}, with no {@link BigInteger} per value. */
  public static long offset(Prng.Sfc32 prng, long size) {
    if (size <= ONE_DRAW) {
      return (long) Math.floor(prng.next() * size);
    }
    long high = (long) (prng.next() * ONE_DRAW);
    return offsetOf(size, high, (long) (prng.next() * ONE_DRAW));
  }

  /** {@link #offsetOf(BigInteger, long[])} for the two draws a size in a {@code long} takes. */
  public static long offsetOf(long size, long high, long low) {
    long k = (high << 32) | low;
    // The top half of the 128-bit product. `k` is unsigned and multiplyHigh reads it as signed, so
    // with the top bit set it is short by exactly one `size`.
    return Math.multiplyHigh(k, size) + ((k >> 63) & size);
  }

  public static <T> T pick(Prng.Sfc32 prng, List<T> values) {
    return values.get((int) Math.floor(prng.next() * values.size()));
  }

  /**
   * Fisher-Yates, from the end backwards.
   *
   * <p>The direction is not a detail. Walking the array the other way consumes the same number
   * of draws but pairs them with different indices, so a port that flips it produces a shuffle
   * that is still uniform and still deterministic — and still disagrees with every other
   * implementation from the same seed.
   */
  public static <T> List<T> shuffle(Prng.Sfc32 prng, List<T> values) {
    List<T> out = new ArrayList<>(values);
    for (int i = out.size() - 1; i > 0; i--) {
      int j = (int) Math.floor(prng.next() * (i + 1));
      T tmp = out.get(i);
      out.set(i, out.get(j));
      out.set(j, tmp);
    }
    return out;
  }
}
