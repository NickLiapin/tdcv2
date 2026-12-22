package io.github.nickliapin.tdc.generators;

import io.github.nickliapin.tdc.prng.Prng;
import java.math.BigInteger;
import java.util.List;

/**
 * Whole numbers drawn from ranges — exact over the whole signed 64-bit domain.
 *
 * <p>Drawing with doubles, {@code floor(u * (max + 1 - min) + min)}, skips integers above 2^53 and
 * rounds the sum below it: a narrow range high up ({@code 10000000000..10000000099}) could round up
 * onto the number after its last.
 *
 * <p>So the offset is drawn on its own and added to an integer. While the range holds no more than
 * 2^53 numbers the offset is {@code floor(u * size)}, which every implementation computes in one
 * multiplication. Beyond it the draw is taken as the integer it is — {@code u} is always {@code k /
 * 2^32} — and {@code k * size / 2^32} is done in integers.
 */
final class IntRange {

  private static final double TWO_32 = 4294967296.0;
  private static final BigInteger TWO_53 = BigInteger.ONE.shiftLeft(53);

  /** The numbers from {@code min} to {@code max}, both included. */
  record Span(BigInteger min, BigInteger max) {

    static Span of(long min, long max) {
      return new Span(BigInteger.valueOf(min), BigInteger.valueOf(max));
    }

    BigInteger size() {
      return max.subtract(min).add(BigInteger.ONE);
    }

    private boolean isLong() {
      return min.bitLength() < Long.SIZE && max.bitLength() < Long.SIZE;
    }
  }

  private final List<Span> spans;
  private final BigInteger total;

  // The same in 64-bit integers while everything fits: no BigInteger per row.
  private final long[] mins;
  private final long[] sizes;

  /** Several spans drawn from as ONE set: every number in them is as likely as any other. */
  IntRange(List<Span> spans) {
    this.spans = List.copyOf(spans);
    this.total = spans.stream().map(Span::size).reduce(BigInteger.ZERO, BigInteger::add);
    boolean plain = total.compareTo(TWO_53) <= 0 && spans.stream().allMatch(Span::isLong);
    this.mins = plain ? spans.stream().mapToLong(s -> s.min().longValue()).toArray() : null;
    this.sizes = plain ? spans.stream().mapToLong(s -> s.size().longValue()).toArray() : null;
  }

  static IntRange of(long min, long max) {
    return new IntRange(List.of(Span.of(min, max)));
  }

  /** One number of the set, from one draw, as text. */
  String draw(Prng.Sfc32 prng) {
    double u = prng.next();
    if (mins != null) {
      long at = (long) Math.floor(u * total.longValue());
      for (int i = 0; i < mins.length; i++) {
        if (at < sizes[i]) {
          return Long.toString(mins[i] + at);
        }
        at -= sizes[i];
      }
    }
    BigInteger k =
        total.compareTo(TWO_53) <= 0
            ? BigInteger.valueOf((long) Math.floor(u * total.doubleValue()))
            : BigInteger.valueOf((long) Math.floor(u * TWO_32)).multiply(total).shiftRight(32);
    for (Span span : spans) {
      if (k.compareTo(span.size()) < 0) {
        return span.min().add(k).toString();
      }
      k = k.subtract(span.size());
    }
    return "0"; // an empty set is refused before anything is drawn from it
  }
}
