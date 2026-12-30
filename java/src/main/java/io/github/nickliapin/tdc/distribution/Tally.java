package io.github.nickliapin.tdc.distribution;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;
import java.util.function.LongToIntFunction;

/**
 * Counting rows in the order of the file, without holding the file. The port of the reference's
 * {@code distribution/tally.ts}.
 *
 * <p><b>What it is for.</b> A share inside a group — {@code parent="City.Moscow"}, a {@code <mix>}
 * or {@code <switch>} case, an {@code if=} branch — is dealt from a deck of its own, and a deck is
 * exact on every full window of the rows it is dealt over. Which rows those are is decided by how
 * the group's rows are NUMBERED. Numbered 0, 1, 2 … as they stand in the file, the first hundred
 * Moscow rows are the first hundred cards, so 33/33/34 is 33/33/34 on every hundred of them.
 * Numbered by anything else — a row's place in its parent's deck, say — each hundred of the FILE
 * is a mix of cards from several windows, and 33/33/34 comes out as 29/39/32.
 *
 * <p>So the number a row needs is a count: how many rows above it are in the same group. The deck
 * helps — a full window holds each value exactly {@code q_v} times, so only the row's own window
 * has to be walked. A group decided by something that is not a deck (a formula, a condition on two
 * columns) has no window, and is counted from the first row.
 *
 * <p><b>What it costs.</b> Read forward, each row is worked out once and remembered for a stretch
 * of 4,096 rows; a few stretches are kept, so a reader that looks ahead and comes back finds its
 * place. Of a longer window only one running total per stretch and lane is kept, and a jump lands
 * on the nearest one. A row's number never depends on the rows below it, so a longer run numbers
 * the same rows the same way.
 *
 * <p><b>Threads.</b> What has been counted is remembered per thread: a finished run may be read by
 * several threads at once, and each then keeps a place of its own in the file. The thread that
 * asks first — in a run or in one of its {@code --jobs} workers, the only one — finds its place
 * with one comparison, so nothing on the way to a row takes a lock.
 */
public final class Tally {

  /** Rows worked out and remembered together. */
  private static final int STRETCH = 4096;

  /** Stretches kept at once. */
  private static final int KEPT = 4;

  /** The answer for a row that counts in no lane. */
  public static final int NONE = -1;

  private final int lanes;
  private final LongToIntFunction cardAt;
  /** The lane each card counts in, or {@code null} when a card is its own lane. */
  private final int[] laneOf;
  /** How much each card adds to its lane, or {@code null} when every card adds 1. */
  private final int[] stepOf;
  /** Rows per window; 0 when there is no window. */
  private final long rows;
  /**
   * How many cards one lane has, when a card is a lane and a step together ({@link #adding}); 0
   * otherwise.
   */
  private final int width;
  /** Stretches per window; 0 when there is no window. */
  private final int perWindow;
  /** What one full window adds to each lane; {@code null} when there is no window. */
  private final long[] adds;

  /** The place of the thread that asked first. */
  private Place first;
  /** The places of every other thread, made as they ask. */
  private final ThreadLocal<Walk> others = ThreadLocal.withInitial(Walk::new);

  private Tally(
      int lanes,
      LongToIntFunction cardAt,
      int[] laneOf,
      int[] stepOf,
      int width,
      long rows,
      long[] adds) {
    this.lanes = lanes;
    this.width = width;
    this.cardAt = cardAt;
    this.laneOf = laneOf;
    this.stepOf = stepOf;
    this.rows = rows;
    this.perWindow = (int) ((rows + STRETCH - 1) / STRETCH);
    this.adds = adds;
  }

  /**
   * Rows with no window behind them, counted from the first one.
   *
   * @param lanes how many separate counts are kept; more are made when a row names one
   * @param cardAt the lane row {@code idx} counts in, {@link #NONE} when it counts nowhere
   */
  public static Tally counting(int lanes, LongToIntFunction cardAt) {
    return new Tally(lanes, cardAt, null, null, 0, 0, null);
  }

  /**
   * Rows counted from the first one, each adding a number of its own to its lane.
   *
   * @param width one more than the largest number a row adds
   * @param cardAt {@code lane * width + number} for row {@code idx}, {@link #NONE} when it counts
   *     nowhere
   */
  public static Tally adding(int width, LongToIntFunction cardAt) {
    return new Tally(1, cardAt, null, null, width, 0, null);
  }

  /** The rows of a deck, each counted by the lane its card belongs to. */
  public static Tally of(Deck deck, int lanes, int[] laneOf) {
    return of(deck, lanes, laneOf, null);
  }

  /**
   * The rows of a deck, counted by the lane each card belongs to.
   *
   * @param laneOf the lane of each card, {@link #NONE} for a card that counts nowhere
   * @param stepOf how much each card adds to its lane, or {@code null} when each adds 1
   */
  public static Tally of(Deck deck, int lanes, int[] laneOf, int[] stepOf) {
    long[] adds = new long[lanes];
    int[] q = deck.q();
    for (int card = 0; card < q.length; card++) {
      if (q[card] > 0 && laneOf[card] >= 0) {
        adds[laneOf[card]] += (long) q[card] * (stepOf == null ? 1 : stepOf[card]);
      }
    }
    return new Tally(lanes, deck::categoryAt, laneOf, stepOf, 0, deck.window(), adds);
  }

  /** What row {@code idx} holds. Never walks: a row far from the last one is worked out alone. */
  public int card(long idx) {
    return mine().card(idx);
  }

  /** What row {@code idx}'s lane holds before it, or {@link #NONE} when the row counts nowhere. */
  public long before(long idx) {
    return mine().before(idx);
  }

  /** What each lane holds before row {@code idx} — over the rows {@code [0, idx)}. */
  public long[] totals(long idx) {
    return mine().totals(idx);
  }

  /**
   * The row for which {@link #before} answers {@code held} in this lane. For the rows of a deck
   * whose cards add 1 each.
   */
  public long rowOf(int lane, long held) {
    long low = held / adds[lane] * rows;
    long high = low + rows - 1;
    while (low < high) {
      long mid = low + (high - low) / 2;
      if (totals(mid + 1)[lane] > held) {
        high = mid;
      } else {
        low = mid + 1;
      }
    }
    return low;
  }

  /** Whose place it is. Final fields, so a thread that sees the record sees it whole. */
  private record Place(Thread thread, Walk walk) {}

  private Walk mine() {
    Place place = first;
    return place != null && place.thread() == Thread.currentThread() ? place.walk() : elsewhere();
  }

  private Walk elsewhere() {
    Thread current = Thread.currentThread();
    synchronized (this) {
      if (first == null) {
        first = new Place(current, new Walk());
      }
      if (first.thread() == current) {
        return first.walk();
      }
    }
    return others.get();
  }

  private int laneOf(int card) {
    if (width > 0) {
      return card < 0 ? card : card / width;
    }
    return card < 0 || laneOf == null ? card : laneOf[card];
  }

  private int stepOf(int card) {
    if (width > 0) {
      return card % width;
    }
    return stepOf == null ? 1 : stepOf[card];
  }

  /** A run of consecutive rows, worked out from its first row on. */
  private static final class Stretch {
    /** The absolute index of its first row. */
    long start;
    /** The first row it does not hold. */
    long end;
    int[] cards;
    /** What each row's lane held before the row. */
    long[] before;
    /** What every lane holds before the first row not worked out yet. */
    long[] running;
    /** How many of its rows are worked out. */
    int filled;
  }

  /** The lane totals at the start of each stretch of one window, as far as it was walked. */
  private record Ledger(long window, List<long[]> starts) {}

  /** What one thread has counted, and where it stands. */
  private final class Walk {
    private final Stretch[] kept = new Stretch[KEPT];
    private final Ledger[] ledgers = new Ledger[2];

    int card(long idx) {
      Stretch held = held(idx);
      if (held != null) {
        int o = (int) (idx - held.start);
        if (o == held.filled) {
          fill(held, o);
        }
        if (o < held.filled) {
          return held.cards[o];
        }
      }
      return cardAt.applyAsInt(idx);
    }

    long before(long idx) {
      if (idx == 0) {
        return laneOf(card(0)) < 0 ? NONE : 0;
      }
      Stretch at = reach(idx);
      int o = (int) (idx - at.start);
      return laneOf(at.cards[o]) < 0 ? NONE : at.before[o];
    }

    long[] totals(long idx) {
      if (idx <= 0) {
        return new long[lanes];
      }
      Stretch at = reach(idx - 1);
      long[] out = at.running.clone();
      // Rows past the last one asked for are already counted in; take them back off.
      for (int o = (int) (idx - at.start); o < at.filled; o++) {
        out = add(out, at.cards[o], -1);
      }
      return out;
    }

    private long[] add(long[] totals, int card, int times) {
      int lane = laneOf(card);
      if (lane < 0) {
        return totals;
      }
      long[] out = withLane(totals, lane);
      out[lane] += (long) times * stepOf(card);
      return out;
    }

    /** {@code totals} with room for a lane a row was the first to name. */
    private static long[] withLane(long[] totals, int lane) {
      return lane < totals.length
          ? totals
          : Arrays.copyOf(totals, Math.max(lane + 1, 2 * totals.length));
    }

    /** The stretch holding {@code idx}, if it is one of the kept ones. */
    private Stretch held(long idx) {
      for (Stretch s : kept) {
        if (s != null && idx >= s.start && idx < s.end) {
          return s;
        }
      }
      return null;
    }

    /** The stretch holding {@code idx}, worked out at least that far. */
    private Stretch reach(long idx) {
      Stretch held = held(idx);
      Stretch at = held != null ? held : open(idx);
      fill(at, (int) (idx - at.start));
      return at;
    }

    private Stretch open(long idx) {
      long window = perWindow == 0 ? 0 : idx / rows;
      long base = window * rows;
      int at = (int) ((idx - base) / STRETCH);
      long start = base + (long) at * STRETCH;
      long[] running = startOf(window, at).clone();
      if (adds != null) {
        for (int lane = 0; lane < running.length; lane++) {
          running[lane] += window * adds[lane];
        }
      }
      int slot = (int) ((window * perWindow + at) % KEPT);
      Stretch s = kept[slot];
      if (s == null) {
        s = new Stretch();
        int size = perWindow == 0 ? STRETCH : (int) Math.min(STRETCH, rows);
        s.cards = new int[size];
        s.before = new long[size];
        kept[slot] = s;
      }
      s.start = start;
      s.end = perWindow == 0 ? start + STRETCH : Math.min(start + STRETCH, base + rows);
      s.running = running;
      s.filled = 0;
      return s;
    }

    /** The lane totals at the start of stretch {@code at} of a window, within that window. */
    private long[] startOf(long window, int at) {
      if (at == 0) {
        return new long[lanes];
      }
      int slot = (int) (window % ledgers.length);
      Ledger ledger = ledgers[slot];
      if (ledger == null || ledger.window() != window) {
        ledger = new Ledger(window, new ArrayList<>());
        ledger.starts().add(new long[lanes]);
        ledgers[slot] = ledger;
      }
      List<long[]> starts = ledger.starts();
      while (starts.size() <= at) {
        int last = starts.size() - 1;
        long[] totals = starts.get(last).clone();
        long from = window * rows + (long) last * STRETCH;
        for (long i = from; i < from + STRETCH; i++) {
          totals = add(totals, card(i), 1);
        }
        starts.add(totals);
      }
      return starts.get(at);
    }

    private void fill(Stretch s, int to) {
      for (int o = s.filled; o <= to; o++) {
        int card = cardAt.applyAsInt(s.start + o);
        s.cards[o] = card;
        int lane = laneOf(card);
        if (lane >= 0) {
          s.running = withLane(s.running, lane);
          s.before[o] = s.running[lane];
          s.running[lane] += stepOf(card);
        }
        s.filled = o + 1;
      }
    }
  }
}
