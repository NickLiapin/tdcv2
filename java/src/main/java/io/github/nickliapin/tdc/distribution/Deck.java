package io.github.nickliapin.tdc.distribution;

import io.github.nickliapin.tdc.prng.Permute;
import io.github.nickliapin.tdc.prng.Prng;
import java.math.BigInteger;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.List;
import java.util.Map;
import java.util.WeakHashMap;
import java.util.concurrent.ConcurrentHashMap;

/**
 * Decks — how every exact share in TDC is laid out over rows. The port of the reference's
 * {@code distribution/deck.ts}.
 *
 * <p><b>Why a deck, and not a quota over the run.</b> An exact share used to be planned over the
 * whole run: Hamilton quotas over {@code count} rows, then a keyed permutation of {@code [0,
 * count)} deciding which row got which slot. Both halves read {@code count}, so growing the run
 * moved every row. Row 7,510 got a different person while its card number — a formula of the row
 * — stayed put, and a 10,000-row sample was not the head of the 10,000,000-row run.
 *
 * <p>A deck reads nothing about the run. It is a fixed multiset of {@code W} cards — the window —
 * holding each value exactly {@code q_v} times, and it is dealt in a fresh keyed order every
 * {@code W} rows: row {@code idx} reads window {@code w = idx / W} at position {@code o = idx mod
 * W}, and gets the card {@code permute(o, W, windowKey(key, w))}. So a row's value is a function
 * of the weights, the seed, the stream and its own index, and every run is byte for byte the
 * prefix of every longer run.
 *
 * <p>What it costs: a share is exact in every FULL window — at 100, 1,000, 10,000 rows for
 * whole-number percents — and approximate in the last partial one, which is the head of a full
 * window, a sample without replacement from the deck.
 *
 * <p><b>The arithmetic, which every implementation reproduces exactly.</b> Weights are
 * non-negative integers. They are reduced by their gcd; when their sum {@code S} is past 2^30 they
 * are rescaled to 2^30 seats (largest remainders, ties to the lowest index) and reduced again. The
 * window is {@code lcm(S, 100)} for {@code S <= 100} and {@code S} otherwise, so whole-number
 * percents are exact at every hundred rows. Nothing here touches a float except the decimal
 * reading of typed shares, and that is pinned in {@code deck-vectors.json}.
 */
public final class Deck {

  /** The most seats a deck may have; a heavier one is rescaled to exactly this many. */
  private static final BigInteger MAX_SEATS = BigInteger.ONE.shiftLeft(30);

  /** {@code 10^d} for d in 0…9, written out so no library rounding can enter the decimal rule. */
  private static final double[] POWERS_OF_TEN = {
    1d, 10d, 100d, 1_000d, 10_000d, 100_000d, 1_000_000d, 10_000_000d, 100_000_000d,
    1_000_000_000d
  };

  /**
   * A deck's fixed shape: the weights reduced by their gcd ({@code a}, rescaled when too heavy),
   * their sum, the rows per window, how many cards of each value one window holds ({@code q_v = a_v
   * · W / S}), and the slots {@code [lo_v, hi_v)} each value owns.
   */
  public record Shape(int[] a, int sum, int window, int[] q, int[] lo, int[] hi) {}

  /** The value a row is dealt, and the row's index among that value's rows. */
  public record Dealt(int v, long r) {}

  /**
   * Shapes by the weights array they were computed from — by identity, since an array's equality
   * is its identity.
   *
   * <p>A pack's weights are one array for the life of a run, and a one-row build — a redraw, a
   * pack body built for a single row — would otherwise redo the arithmetic over every one of a
   * surname list's 160,000 values on every row. Weak, so a run's arrays leave with the run.
   */
  private static final Map<long[], Shape> SHAPES =
      Collections.synchronizedMap(new WeakHashMap<>());

  private static final Map<Integer, long[]> EQUAL = new ConcurrentHashMap<>();

  private final Shape shape;
  private final int key;

  private Deck(Shape shape, int key) {
    this.shape = shape;
    this.key = key;
  }

  /** The fixed shape for these weights. Throws when no weight is positive. */
  public static Shape shape(long[] weights) {
    Shape cached = SHAPES.get(weights);
    if (cached != null) {
      return cached;
    }
    Shape computed = computeShape(weights);
    SHAPES.put(weights, computed);
    return computed;
  }

  /** A deck over these weights, dealt with {@code key} — {@code Permute.key(seed, streamId)}. */
  public static Deck of(long[] weights, int key) {
    return new Deck(shape(weights), key);
  }

  private static Shape computeShape(long[] weights) {
    for (long w : weights) {
      if (w < 0) {
        throw new IllegalArgumentException(
            "deck: weight " + w + " is not a non-negative whole number");
      }
    }
    long g = gcdAll(weights);
    if (g == 0) {
      throw new IllegalArgumentException("deck: every weight is zero, so there is nothing to deal");
    }
    long[] reduced = new long[weights.length];
    BigInteger sum = BigInteger.ZERO;
    for (int i = 0; i < weights.length; i++) {
      reduced[i] = weights[i] / g;
      sum = sum.add(BigInteger.valueOf(reduced[i]));
    }
    if (sum.compareTo(MAX_SEATS) > 0) {
      reduced = rescale(reduced, sum);
      long again = gcdAll(reduced);
      sum = BigInteger.ZERO;
      for (int i = 0; i < reduced.length; i++) {
        reduced[i] /= again;
        sum = sum.add(BigInteger.valueOf(reduced[i]));
      }
    }

    int[] a = new int[reduced.length];
    for (int i = 0; i < a.length; i++) {
      a[i] = (int) reduced[i];
    }
    int s = sum.intValueExact();
    // Whole-number percents reduce to a sum dividing 100, so a window of 100 rows makes them
    // exact at every hundred. A heavier deck is its own window.
    int window = s <= 100 ? s * 100 / (int) gcd(s, 100) : s;
    int per = window / s;
    int[] q = new int[a.length];
    int[] lo = new int[a.length];
    int[] hi = new int[a.length];
    int acc = 0;
    for (int i = 0; i < a.length; i++) {
      q[i] = a[i] * per;
      lo[i] = acc;
      acc += q[i];
      hi[i] = acc;
    }
    return new Shape(a, s, window, q, lo, hi);
  }

  /**
   * Exactly {@code 2^30} seats in proportion to {@code weights}: the whole part of each share
   * first, then one more seat to each of the largest remainders, ties to the lowest index. Integer
   * arithmetic throughout, so every implementation seats the same.
   */
  private static long[] rescale(long[] weights, BigInteger sum) {
    long[] seats = new long[weights.length];
    BigInteger[] remainders = new BigInteger[weights.length];
    BigInteger given = BigInteger.ZERO;
    for (int i = 0; i < weights.length; i++) {
      BigInteger[] qr = BigInteger.valueOf(weights[i]).multiply(MAX_SEATS).divideAndRemainder(sum);
      seats[i] = qr[0].longValueExact();
      remainders[i] = qr[1];
      given = given.add(qr[0]);
    }
    long leftover = MAX_SEATS.subtract(given).longValueExact();
    List<Integer> order = new ArrayList<>(weights.length);
    for (int i = 0; i < weights.length; i++) {
      order.add(i);
    }
    order.sort((x, y) -> {
      int byRemainder = remainders[y].compareTo(remainders[x]);
      return byRemainder != 0 ? byRemainder : Integer.compare(x, y);
    });
    for (int i : order) {
      if (leftover == 0) {
        break;
      }
      seats[i]++;
      leftover--;
    }
    return seats;
  }

  private static long gcd(long x, long y) {
    long p = x;
    long r = y;
    while (r != 0) {
      long next = p % r;
      p = r;
      r = next;
    }
    return p;
  }

  private static long gcdAll(long[] values) {
    long g = 0;
    for (long v : values) {
      if (v != 0) {
        g = gcd(v, g);
      }
    }
    return g;
  }

  /**
   * A deck dealt ONCE over a whole population of {@code n} rows — the layout of a column that
   * takes part in a {@code uniq}.
   *
   * <p>{@code uniq} is the one place a run is allowed to look at itself whole: a compound {@code
   * uniq="true"} and a {@code <uniq>} group rearrange rows by finding the tuples that repeat across
   * the entire run. Their columns keep the guarantee they had before decks, which is what makes a
   * small group feasible at all — every share exact over the run, so a 2×2×3 group fills its twelve
   * rows on every seed. Dealt in windows of 100, the twelve rows would be the head of each deck, a
   * sample, and a sample of a tight pool often cannot be arranged.
   *
   * <p>It is still a deck — the same reading methods apply — with one window the size of the
   * population: {@code W = n}, the counts are Hamilton quotas of {@code n} (ties broken by the
   * {@code <seed>|<streamId>|pct} stream they have always used), and row {@code o} holds the card
   * {@code permute(o, n, windowKey(key, 0))}. The shares are the deck's own weights read as
   * percents, {@code a_v · 100 / S}. Such a column reads {@code n}, so it is NOT the prefix of a
   * longer run: that is the exception uniq has always been.
   */
  public static Deck forWholeRun(int n, long[] weights, String seed, String streamId) {
    Shape base = shape(weights);
    double[] percents = new double[base.a().length];
    for (int i = 0; i < percents.length; i++) {
      percents[i] = (double) (base.a()[i] * 100L) / base.sum();
    }
    int[] q = Hamilton.countsPerValue(n, percents, Prng.create(seed + "|" + streamId + "|pct"));
    int[] lo = new int[q.length];
    int[] hi = new int[q.length];
    int acc = 0;
    for (int i = 0; i < q.length; i++) {
      lo[i] = acc;
      acc += q[i];
      hi[i] = acc;
    }
    return new Deck(new Shape(base.a(), base.sum(), n, q, lo, hi), Permute.key(seed, streamId));
  }

  /**
   * The key window {@code w} is dealt with: a 32-bit avalanche of the deck's key and the window
   * number, so consecutive windows are shuffled independently. {@code w + 1} is taken modulo 2^32,
   * as the reference's {@code Math.imul} takes it; the result is the unsigned key's bits.
   */
  public static int windowKey(int key, long w) {
    int h = key ^ ((int) (w + 1) * 0x9e3779b1);
    h = (h ^ (h >>> 16)) * 0x85ebca6b;
    h = (h ^ (h >>> 13)) * 0xc2b2ae35;
    return h ^ (h >>> 16);
  }

  /** The key this deck is dealt with. */
  public int key() {
    return key;
  }

  /** Rows per window. */
  public int window() {
    return shape.window();
  }

  /** How many cards of each value one window holds. */
  public int[] q() {
    return shape.q();
  }

  /** The value count — one per weight, zero-weighted ones included. */
  public int size() {
    return shape.q().length;
  }

  /** The slot of its window that row {@code idx} is dealt. */
  public int slotAt(long idx) {
    long w = idx / shape.window();
    int o = (int) (idx - w * shape.window());
    return Permute.permute(o, shape.window(), windowKey(key, w));
  }

  /** The value whose slots {@code [lo_v, hi_v)} hold {@code slot} — never a value with no cards. */
  private int valueOfSlot(int slot) {
    int[] hi = shape.hi();
    int lo = 0;
    int top = hi.length - 1;
    while (lo < top) {
      int mid = (lo + top) >>> 1;
      if (slot < hi[mid]) {
        top = mid;
      } else {
        lo = mid + 1;
      }
    }
    return lo;
  }

  /** The value row {@code idx} is dealt. */
  public int categoryAt(long idx) {
    return valueOfSlot(slotAt(idx));
  }

  /**
   * The value row {@code idx} is dealt, and the row's index among that value's rows: {@code r = w ·
   * q_v + (slot − lo_v)}.
   *
   * <p>This is how a sub-population is numbered — a {@code parent=} child, a {@code <mix>} case, a
   * {@code <switch>} branch. For each value it is a bijection onto 0, 1, 2 …, and like everything
   * else here it never reads the run's length, so a child's rows keep their numbers however long
   * the run grows. Over full windows the numbers are contiguous; in the last partial window some are
   * not dealt yet.
   */
  public Dealt rankAt(long idx) {
    long w = idx / shape.window();
    int slot = Permute.permute((int) (idx - w * shape.window()), shape.window(), windowKey(key, w));
    int v = valueOfSlot(slot);
    return new Dealt(v, w * shape.q()[v] + (slot - shape.lo()[v]));
  }

  /**
   * One weight per value — a plain list, where every value is as likely as any other.
   *
   * <p>The same array for the same length, so a plain list's deck shape is worked out once per run
   * rather than once per row of every one-row build that deals from it. Callers must not write
   * into it.
   */
  public static long[] equalWeights(int n) {
    return EQUAL.computeIfAbsent(
        n,
        size -> {
          long[] weights = new long[size];
          Arrays.fill(weights, 1);
          return weights;
        });
  }

  /**
   * The smallest {@code d} in 0…9 for which every number, scaled by {@code 10^d}, is a whole
   * number to within a relative 1e-9 — 9 when none is. Float operations only, and {@code 10^d} is
   * an exact double, so every implementation lands on the same {@code d}.
   */
  private static int decimalScale(double[] values) {
    for (int d = 0; d <= 9; d++) {
      double scale = POWERS_OF_TEN[d];
      boolean whole = true;
      for (double x : values) {
        double y = x * scale;
        if (Math.abs(y - roundHalfUp(y)) > 1e-9 * Math.max(1, y)) {
          whole = false;
          break;
        }
      }
      if (whole) {
        return d;
      }
    }
    return 9;
  }

  /** The reference's {@code Math.round}: the nearest whole number, halves toward positive infinity. */
  private static double roundHalfUp(double y) {
    return Math.round(y);
  }

  /**
   * Numbers as integer weights, by one common decimal scale: {@code 0.5, 1.25} → {@code 50, 125}.
   * For a weight column read from a file, a repeat's {@code lengths=} and an advanced_regex
   * weighted choice.
   */
  public static long[] decimalWeights(double[] values) {
    double scale = POWERS_OF_TEN[decimalScale(values)];
    long[] out = new long[values.length];
    for (int i = 0; i < values.length; i++) {
      out[i] = (long) roundHalfUp(values[i] * scale);
    }
    return out;
  }

  /**
   * A percent mask as integer weights, one per value.
   *
   * <p>The typed parts are read by {@link #decimalWeights}'s rule. The parts left empty share what
   * the typed ones leave of 100: each gets that remainder {@code R} while every typed part is
   * multiplied by the number of empty ones, {@code E} — so the shares come out exactly as {@link
   * PercentMask#expand} states them, {@code R / E} per empty part, with no division. When the typed
   * parts already make 100, {@code R} is 0 and an empty part is a value that never appears, which is
   * what a share of zero has always meant.
   *
   * <p>The mask is validated first, by the very method that reads it as shares, so a bad mask fails
   * with the same message wherever it is written.
   */
  public static long[] maskWeights(String mask, int valueCount) {
    PercentMask.expand(mask, valueCount);
    List<String> parts = PercentMask.parts(mask, valueCount);
    List<Double> typedList = new ArrayList<>();
    for (String p : parts) {
      if (!p.isEmpty()) {
        typedList.add(Double.parseDouble(p));
      }
    }
    double[] typed = new double[typedList.size()];
    for (int i = 0; i < typed.length; i++) {
      typed[i] = typedList.get(i);
    }
    double scale = POWERS_OF_TEN[decimalScale(typed)];
    long[] ints = new long[parts.size()];
    boolean[] empty = new boolean[parts.size()];
    int empties = 0;
    long typedSum = 0;
    for (int i = 0; i < parts.size(); i++) {
      if (parts.get(i).isEmpty()) {
        empty[i] = true;
        empties++;
      } else {
        ints[i] = (long) roundHalfUp(Double.parseDouble(parts.get(i)) * scale);
        typedSum += ints[i];
      }
    }
    if (empties == 0) {
      return ints;
    }
    long remainder = Math.max(0, (long) (100 * scale) - typedSum);
    for (int i = 0; i < ints.length; i++) {
      ints[i] = empty[i] ? remainder : ints[i] * empties;
    }
    return ints;
  }

  /** {@code percent=} as deck weights when it is written, equal weights when it is not. */
  public static long[] percentWeights(String percent, int valueCount) {
    return percent != null && !percent.trim().isEmpty()
        ? maskWeights(percent, valueCount)
        : equalWeights(valueCount);
  }
}
