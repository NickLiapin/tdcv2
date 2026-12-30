package io.github.nickliapin.tdc.distribution;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicReferenceArray;
import java.util.function.IntFunction;

/**
 * Several decks dealt together, so that no row is dealt one text twice. The port of the reference's
 * {@code distribution/joint-deal.ts}.
 *
 * <p><b>Why the decks have to know of each other.</b> The members of a {@code <distinct>} are dealt
 * each from a deck of its own, and on some rows two of them are dealt the same text. Drawing one of
 * the two again puts a card on the table that no deck held: over a thousand rows a list of 50/30/20
 * came out 337/370/293. So nothing is drawn again here. The member TRADES its card with another row
 * of the same block, and every deck still holds exactly the cards it held.
 *
 * <p><b>One trade.</b> Row {@code o} is dealt {@code v} twice. Take a row {@code j} with no {@code
 * v} on it and let the two rows exchange the member's cards. Row {@code j} is glad of {@code v}. Row
 * {@code o} gets {@code j}'s card {@code w}; if another member of {@code o} already holds a {@code
 * w}, that member exchanges too, and so on along the members. The walk ends: it never comes back to
 * a member, and {@code v} cannot come up in it, since {@code j} has none. Afterwards row {@code o}
 * repeats one text less and row {@code j} repeats nothing new.
 *
 * <p>A row without {@code v} is there to be found exactly when the block holds {@code v} no more
 * times than it has rows. Hence the whole rule about what a {@code <distinct>} can keep: <b>the
 * shares of one text, added up over the members, must not pass 100%.</b> Below that every share
 * stays exact; above it no arrangement exists, and the rows left over keep their repeat for the
 * caller to deal with.
 *
 * <p><b>The block.</b> Cards are exchanged inside a block of rows that is a whole number of windows
 * of every deck, so a share that was exact in every window is exact in every block: a hundred rows
 * for whole-number percents, ten for shares in 10%. The nearest rows are asked first, those of the
 * same ten before any, so the run stays as even as it was dealt. A block reads nothing but the
 * decks, and never the length of the run: a longer run still begins with the shorter one.
 *
 * <p>Windows that only come together after {@link #BLOCK_LIMIT} rows — a list of names weighted by a
 * census beside a list of three — are exchanged in blocks of {@link #LONG_BLOCK} rows instead, and a
 * card then stays inside the window it was dealt from, which keeps that window whole.
 *
 * <p><b>The part of a block.</b> Most groups never need the whole block. A deck gives out one card
 * of each tenth in every ten rows, so its weights alone say how many rows of ten can hold one text
 * ({@link #crowdOf}). Where all the members together cannot crowd ten rows with a text, those ten
 * rows can always be settled among themselves, and they are a block of their own: every ten rows
 * then keep the cards they were dealt, and three rows cost ten rows of work, not a thousand. Failing
 * that, a hundred rows are asked the same.
 */
public final class JointDeal {

  /** The longest block worked out as one. */
  private static final int BLOCK_LIMIT = 10_000;

  /** The block when the windows never line up within the limit. */
  private static final int LONG_BLOCK = 1_000;

  /** The parts a block may be cut into. */
  private static final int[] PARTS = {10, 100};

  /** Blocks kept: the members are read together, and a group's rows run ahead. */
  private static final int KEPT = 4;

  /**
   * One member of a group.
   *
   * @param textOf what a card prints: null for a blank and for a value still to be drawn, which
   *     repeat nothing
   * @param crowd {@link #crowdOf} the deck and its texts
   */
  public record Member(Deck deck, IntFunction<String> textOf, long crowd) {}

  /** Rows {@code first} up to {@code end}. */
  private record Rows(long first, long end) {}

  /** The rows worked out as one: the cards of every member there. Never written to once kept. */
  private record Settled(long first, long end, int[][] cards) {}

  private final List<Member> members;
  /** The rows after which the block starts anew. */
  private final int block;
  /** The rows of a part, or 0 when the block is worked out whole. */
  private final int part;
  /** The windows that would cut a part in two where they end inside the block. */
  private final int[] uneven;

  /** A finished plan may be read by several threads. */
  private final AtomicReferenceArray<Settled> kept = new AtomicReferenceArray<>(KEPT);
  private final AtomicInteger settled = new AtomicInteger();

  private JointDeal(List<Member> members) {
    this.members = members;
    this.block = blockOf(members);
    this.part =
        Arrays.stream(PARTS)
            .filter(n -> 2 * n <= block && settles(n) && settles(n + block % n))
            .findFirst()
            .orElse(0);
    this.uneven =
        members.stream()
            .mapToInt(member -> member.deck().window())
            .filter(w -> part != 0 && w % part != 0 && (block % w != 0 || w % 10 != 0))
            .toArray();
  }

  /** The decks of one group as decks that agree on every row. */
  public static List<Deck> dealTogether(List<Member> members) {
    JointDeal group = new JointDeal(List.copyOf(members));
    List<Deck> out = new ArrayList<>(members.size());
    for (int m = 0; m < members.size(); m++) {
      Deck deck = members.get(m).deck();
      int member = m;
      // A block of several windows is the member's window now; a longer window stays its own.
      int times = group.block % deck.window() == 0 ? group.block / deck.window() : 1;
      out.add(deck.dealtAs(times, idx -> group.card(member, idx)));
    }
    return out;
  }

  /** The most rows of ten on which this deck prints one text. */
  public static long crowdOf(Deck.Shape deck, IntFunction<String> textOf) {
    int tenth = deck.window() / 10;
    Map<String, Long> rows = new HashMap<>();
    long most = 0;
    for (int card = 0; card < deck.q().length; card++) {
      int cards = deck.q()[card];
      String text = cards > 0 ? textOf.apply(card) : null;
      if (text != null) {
        // So many cards lie side by side, in this many tenths at most, wherever they start.
        long touched = Math.min(cards, (cards + tenth - 1) / tenth + 1);
        most = Math.max(most, rows.merge(text, touched, Long::sum));
      }
    }
    return most;
  }

  /** The rows after which every window ends at once, or {@link #LONG_BLOCK} when that is too far. */
  private static int blockOf(List<Member> members) {
    long rows = 1;
    for (Member member : members) {
      int w = member.deck().window();
      rows *= w / Deck.gcd(rows, w);
      if (rows > BLOCK_LIMIT) {
        return LONG_BLOCK;
      }
    }
    return (int) rows;
  }

  /**
   * Is no text on more of {@code n} rows in a row than there are? They touch one ten of a window
   * more where its tens do not start with the block's.
   */
  private boolean settles(int n) {
    long rows = 0;
    for (Member member : members) {
      int w = member.deck().window();
      boolean aligned = w % 10 == 0 || w == block;
      rows += member.crowd() * ((n + 9) / 10 + (aligned ? 0 : 1));
    }
    return rows <= n;
  }

  /** Which rows are worked out together with a row: a part of its block, or all of the block. */
  private Rows rowsOf(long idx) {
    long first = idx - idx % block;
    long end = first + block;
    if (part == 0 || Arrays.stream(uneven).anyMatch(w -> first / w != (end - 1) / w)) {
      return new Rows(first, end);
    }
    long last = block / part - 1;
    long k = Math.min((idx - first) / part, last);
    long from = first + k * part;
    return new Rows(from, k == last ? end : from + part);
  }

  /** The card member {@code m} is dealt on row {@code idx}. */
  private int card(int m, long idx) {
    Settled rows = settledAt(idx);
    return rows.cards()[m][(int) (idx - rows.first())];
  }

  private Settled settledAt(long idx) {
    for (int k = 0; k < KEPT; k++) {
      Settled rows = kept.get(k);
      if (rows != null && rows.first() <= idx && idx < rows.end()) {
        return rows;
      }
    }
    Rows rows = rowsOf(idx);
    Settled now = new Settled(rows.first(), rows.end(), new Block(rows).cards);
    kept.set(Math.floorMod(settled.getAndIncrement(), KEPT), now);
    return now;
  }

  /** The cards every member was dealt on some rows, and their exchange. */
  private final class Block {

    private final long first;
    private final int rows;
    private final int[][] cards;
    private final String[][] texts;
    /** The window a member's card may not leave; 0 when the block is made of whole windows. */
    private final int[] bounds;

    Block(Rows span) {
      this.first = span.first();
      this.rows = (int) (span.end() - span.first());
      this.cards = new int[members.size()][rows];
      this.texts = new String[members.size()][rows];
      this.bounds = new int[members.size()];
      for (int m = 0; m < members.size(); m++) {
        Member member = members.get(m);
        for (int o = 0; o < rows; o++) {
          cards[m][o] = member.deck().categoryAt(first + o);
          texts[m][o] = member.textOf().apply(cards[m][o]);
        }
        int w = member.deck().window();
        bounds[m] = block % w == 0 ? 0 : w;
      }
      for (int o = 0; o < rows; o++) {
        settle(o);
      }
    }

    /** Trade until row {@code o} repeats nothing, or nothing more can be traded. */
    private void settle(int o) {
      int m = 1;
      while (m < texts.length) {
        String text = texts[m][o];
        // Each trade takes one repeat off the row, so starting over comes to an end.
        m = text != null && held(text, o, m) && trade(o, m, text) ? 1 : m + 1;
      }
    }

    /** Does a member below {@code upTo} hold {@code text} on row {@code o}? */
    private boolean held(String text, int o, int upTo) {
      for (int m = 0; m < upTo; m++) {
        if (text.equals(texts[m][o])) {
          return true;
        }
      }
      return false;
    }

    /** Give member {@code m} of row {@code o} another card; false when no row can take its own. */
    private boolean trade(int o, int m, String text) {
      int ten = o - o % 10;
      for (int d = 1; d < 10; d++) {
        if (exchange(o, m, text, ten + (o - ten + d) % 10)) {
          return true;
        }
      }
      for (int d = 1; d < rows; d++) {
        if (o + d >= ten + 10 && exchange(o, m, text, o + d)) {
          return true;
        }
        if (o - d < ten && exchange(o, m, text, o - d)) {
          return true;
        }
      }
      return false;
    }

    private boolean exchange(int o, int m, String text, int j) {
      if (j < 0 || j >= rows || held(text, j, texts.length)) {
        return false;
      }
      List<Integer> along = along(o, m, j);
      if (along == null) {
        return false;
      }
      for (int n : along) {
        int card = cards[n][o];
        cards[n][o] = cards[n][j];
        cards[n][j] = card;
        String moved = texts[n][o];
        texts[n][o] = texts[n][j];
        texts[n][j] = moved;
      }
      return true;
    }

    /** The members that exchange with row {@code j} for {@code m} to; null when one may not. */
    private List<Integer> along(int o, int m, int j) {
      List<Integer> along = new ArrayList<>();
      int at = m;
      while (at >= 0) {
        int window = bounds[at];
        if (window != 0 && (first + o) / window != (first + j) / window) {
          return null;
        }
        along.add(at);
        at = holderOf(texts[at][j], o, along);
      }
      return along;
    }

    /** The member outside {@code but} that holds {@code text} on row {@code o}, or -1. */
    private int holderOf(String text, int o, List<Integer> but) {
      for (int n = 0; text != null && n < texts.length; n++) {
        if (text.equals(texts[n][o]) && !but.contains(n)) {
          return n;
        }
      }
      return -1;
    }
  }
}
