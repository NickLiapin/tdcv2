package io.github.nickliapin.tdc.distribution;

/**
 * The order a window is dealt in: even from its first row, not only at its end. The port of the
 * reference's {@code distribution/even-deal.ts}.
 *
 * <p><b>Why a plain shuffle is not enough.</b> A window of 100 cards shuffled as a whole holds
 * 50/30/20 exactly at row 100 and nowhere before it. Its first twenty rows are twenty cards drawn
 * blind: 10/6/4 came out for one seed in twenty, and the worst seeds were nine rows off. A file of
 * twenty rows IS those first twenty rows.
 *
 * <p>So the cards, which lie sorted by value, are cut into tenths, and every ten rows take one card
 * from each. A value that owns three tenths of the cards then gets three rows of every ten. Each
 * tenth is cut into tenths again, and those once more; the tenths of a tenth are taken from its two
 * halves in turn. Hence every 10 rows hold one card of each tenth (shares in 10% are exact), every
 * 20 rows one of each half of a tenth (shares in 5%), every 100 one of each hundredth (shares in
 * 1%), every 1,000 one of each thousandth.
 *
 * <p>What is left after three cuts, or sooner when there are fewer than ten cards, is walked by
 * one step close to the golden section of its size: however many of those cards are out, they lie
 * evenly over it. In a long window two or three more levels of tenths would do the same at twice
 * the price.
 *
 * <p>Any other share ends inside a tenth, a hundredth and so on, and can miss by the card or two
 * dealt from there. Within ten rows the order is a shuffle, so nothing shows a pattern. What the
 * window holds in full does not change: this is still a bijection of its cards.
 *
 * <p><b>When the cards do not divide.</b> With {@code n = 10·F + T} cards, {@code T} of the tenths
 * are one card longer. The first {@code 10·F} rows take {@code F} cards from every tenth, and the
 * last {@code T} rows take the odd ones. Which cards are odd would then be fixed by arithmetic, and
 * those cards would never come early, so the whole circle of cards is turned by a keyed step —
 * once, at the first level that does not divide: under a turned circle no card has a fixed place at
 * any level below.
 *
 * <p>All of it is integer arithmetic on 32-bit keys, pinned in {@code deck-vectors.json}.
 */
public final class EvenDeal {

  /** Set apart the draws that one key serves. */
  private static final int TENTH = 0x5bd1e995;

  private static final int TURN = 0x27d4eb2f;
  private static final int ODD = 0x165667b1;

  /** How many times the cards are cut into tenths. */
  private static final int LEVELS = 3;

  /**
   * The steps at most ten cards are walked by, by their number. None is written for four and six:
   * every step that visits them all goes from a card to its neighbour, so they are shuffled.
   */
  private static final int[] FEW_STEPS = {0, 1, 1, 1, 0, 3, 0, 4, 5, 5, 7};

  /** Cards in the window. */
  private final int n;

  /** The smaller of the two sizes a thousandth may have; the other is one card more. */
  private final int least;

  /** The step each of the two sizes is walked by. */
  private final int leastStep;

  private final int longerStep;

  private EvenDeal(int n) {
    this.n = n;
    this.least = n / 1000;
    this.leastStep = goldenStep(least);
    this.longerStep = goldenStep(least + 1);
  }

  /** Even deals of a window of {@code n} cards, {@code n ≤ 2^30}. */
  public static EvenDeal of(int n) {
    return new EvenDeal(n);
  }

  /** The first number from the golden section of {@code m} up that shares no divisor with it. */
  private static int goldenStep(int m) {
    if (m <= 10) {
      return 1; // FEW_STEPS has theirs
    }
    int step = (int) (m * 618_034L / 1_000_000L);
    while (gcd(m, step) != 1) {
      step++;
    }
    return step;
  }

  private static int gcd(int x, int y) {
    int p = x;
    int r = y;
    while (r != 0) {
      int next = p % r;
      p = r;
      r = next;
    }
    return p;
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

  /** One pass over ten places seen as two halves of five: swap, turn each half, swap. */
  private static int stir(int x, int k) {
    int half = x < 5 ? 0 : 1;
    int place = x - 5 * half;
    half ^= (k >>> place) & 1;
    int step = 1 + ((k >>> (5 + 2 * half)) & 3);
    int from = (k >>> (9 + 9 * half)) & 511;
    place = (from + step * place) % 5;
    half ^= (k >>> (27 + place)) & 1;
    return 5 * half + place;
  }

  /**
   * A shuffle of {@code 0 … 9}. The Feistel walk of {@code Permute} is not used here: on a domain
   * this small it favours some orders, and it costs ten times as much.
   */
  private static int shuffleTen(int x, int key) {
    return stir((3 * stir(x, key) + 1) % 10, (key ^ (key >>> 15)) * 0x2c1b3c6d);
  }

  /** A shuffle of {@code 0 … n−1}, for {@code n ≤ 10}. */
  private static int shuffleFew(int i, int n, int key) {
    if (n <= 1) {
      return 0;
    }
    int x = i;
    do {
      x = shuffleTen(x, key);
    } while (x >= n);
    return x;
  }

  /**
   * The order {@code 0 … 9} in which a tenth gives out its own tenths: every two in a row come from
   * different halves, and each half is walked in steps of two or three, so that no stretch of it
   * waits long.
   */
  private static int alternate(int m, int key) {
    int pair = m >>> 1;
    int upper = (m & 1) ^ ((key >>> (25 + pair)) & 1);
    int from = upper == 1 ? key >>> 12 : key;
    int step = 2 + ((key >>> (upper == 1 ? 30 : 24)) & 1);
    return 5 * upper + ((from & 4095) + step * pair) % 5;
  }

  /** Of the tenths that are one card longer, {@code odd} out of ten, the {@code t}-th. */
  private static int longerTenth(int t, int odd) {
    return ((t + 1) * 10 + odd - 1) / odd - 1;
  }

  /** The card position {@code o} of a window is dealt, under the window's key. */
  public int slot(int o, int key) {
    int place = o;
    int size = n;
    int k = key;
    int base = 0; // the first of the cards still in question
    int circle = 0; // the size of the circle that is turned, its first card and by how much
    int start = 0;
    int turn = 0;
    for (int level = 0; level < LEVELS && size >= 10; level++) {
      int each = size / 10;
      int odd = size - 10 * each;
      int round = Math.min(place / 10, each);
      int at = place - 10 * round;
      int j; // the tenth this place takes its card from
      if (round == each) {
        j = longerTenth(shuffleFew(at, odd, k ^ ODD), odd);
      } else if (level == 0) {
        j = shuffleTen(at, windowKey(k, round));
      } else {
        j = alternate(at, windowKey(k, round));
      }
      if (odd != 0 && circle == 0) {
        circle = size;
        start = base;
        turn = Integer.remainderUnsigned(windowKey(k ^ TURN, 0), size);
      }
      int before = j * odd / 10;
      base += j * each + before;
      place = round;
      size = each + (j + 1) * odd / 10 - before;
      k = windowKey(k ^ TENTH, j);
    }
    int card = base + walk(place, size, k);
    // A window holds at most 2^30 cards, so the sum of two of its places fits an int.
    return circle == 0 ? card : start + (card - start + turn) % circle;
  }

  /** The card place {@code o} takes of the last few: a keyed start, one step, one direction. */
  private int walk(int o, int size, int key) {
    long step = size <= 10 ? FEW_STEPS[size] : size == least ? leastStep : longerStep;
    if (step == 0) {
      return shuffleFew(o, size, key);
    }
    int card = (int) ((Integer.remainderUnsigned(key, size) + o * step) % size);
    return key >= 0 ? card : size - 1 - card;
  }

  /** The card row {@code idx} is dealt from windows of {@code n} cards, each under its own key. */
  public int slotAt(long idx, int key) {
    long w = idx / n;
    return slot((int) (idx - w * n), windowKey(key, w));
  }
}
