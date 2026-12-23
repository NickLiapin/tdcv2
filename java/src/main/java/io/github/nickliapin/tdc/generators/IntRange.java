package io.github.nickliapin.tdc.generators;

import io.github.nickliapin.tdc.prng.Prng;
import io.github.nickliapin.tdc.prng.Random;
import java.math.BigInteger;
import java.util.List;

/**
 * Whole numbers drawn from ranges — exact over the whole signed 64-bit domain.
 *
 * <p>Drawing with doubles, {@code floor(u * (max + 1 - min) + min)}, skips integers above 2^53 and
 * rounds the sum below it: a narrow range high up ({@code 10000000000..10000000099}) could round up
 * onto the number after its last.
 *
 * <p>So the offset is drawn on its own ({@link Random#offset}) and added to an integer.
 */
final class IntRange {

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
    boolean plain = total.bitLength() < Long.SIZE && spans.stream().allMatch(Span::isLong);
    this.mins = plain ? spans.stream().mapToLong(s -> s.min().longValue()).toArray() : null;
    this.sizes = plain ? spans.stream().mapToLong(s -> s.size().longValue()).toArray() : null;
  }

  static IntRange of(long min, long max) {
    return new IntRange(List.of(Span.of(min, max)));
  }

  /** One number of the set, as text. */
  String draw(Prng.Sfc32 prng) {
    if (mins != null) {
      long at = Random.offset(prng, total.longValue());
      for (int i = 0; i < mins.length; i++) {
        if (at < sizes[i]) {
          return Long.toString(mins[i] + at);
        }
        at -= sizes[i];
      }
      return "0"; // an empty set is refused before anything is drawn from it
    }
    BigInteger k = Random.offset(prng, total);
    for (Span span : spans) {
      if (k.compareTo(span.size()) < 0) {
        return span.min().add(k).toString();
      }
      k = k.subtract(span.size());
    }
    return "0"; // an empty set is refused before anything is drawn from it
  }
}
