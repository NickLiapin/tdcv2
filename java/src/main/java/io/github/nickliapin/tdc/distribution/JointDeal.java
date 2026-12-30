package io.github.nickliapin.tdc.distribution;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicReferenceArray;
import java.util.function.IntFunction;
import java.util.function.LongUnaryOperator;
import java.util.stream.IntStream;
import java.util.stream.Stream;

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
 * repeats one text less and row {@code j} repeats nothing new. When the member finds no such row,
 * the other one that holds {@code v} looks for its own.
 *
 * <p>A row without {@code v} is there to be found exactly when the block holds {@code v} no more
 * times than it has rows. Hence the whole rule about what a {@code <distinct>} can keep: <b>the
 * shares of one text, added up over the members, must not pass 100%.</b> Below that every share
 * stays exact; above it no arrangement exists, and the rows left over keep their repeat for the
 * caller to deal with.
 *
 * <p><b>A member on some of the rows.</b> Under {@code parent="G.M"}, or in a {@code <case>}, a deck
 * is dealt over the rows of its own, numbered on their own. It takes part with those: {@link
 * Standing} says which rows of the run they are, and a card of it changes places only with another
 * row it stands on. A {@code <switch>} is one member with a deck for every case.
 *
 * <p>The rule holds there for the rows of each kind, the ones the same decks stand on. Where a text
 * is dealt to more of them than there are, no trade among them helps: a member that stands on other
 * rows too has to give that text away there, for one these rows have room for ({@code
 * JointBlock.makeRoom}). It is tried within a hundred rows before the whole block is asked, so a
 * short file is even too.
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
 *
 * <p>With a member on some of the rows there are no parts, and the block is never shorter than
 * {@link #LONG_BLOCK}: how many rows of ten the member stands on is as even as the column that
 * decides it, and a wider block has room for the uneven tens. Only a pool built again on every row
 * is worked out ten or a hundred rows at a time, when it can never have more members than that.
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
   * The rows of the run a deck is dealt over, when they are not all of them.
   *
   * @param placeOf the number of a row among them, negative for a row that is not one of them
   * @param rowOf the row of this number
   * @param window the window of the deck that decides which rows they are
   */
  public record Standing(LongUnaryOperator placeOf, LongUnaryOperator rowOf, int window) {}

  /**
   * A deck of a member.
   *
   * @param textOf what a card prints: null for a blank and for a value still to be drawn, which
   *     repeat nothing
   * @param crowd {@link #crowdOf} the deck and its texts
   * @param stands null when it is dealt over every row
   * @param still its cards stay where they were dealt: another column counts them
   */
  public record Member(
      Deck deck, IntFunction<String> textOf, long crowd, Standing stands, boolean still) {

    /** A member dealt over every row. */
    public Member(Deck deck, IntFunction<String> textOf, long crowd) {
      this(deck, textOf, crowd, null, false);
    }
  }

  /** Rows {@code first} up to {@code end}. */
  record Rows(long first, long end) {}

  /** The decks of each member: one, or several that stand on different rows. */
  private final List<List<Member>> members;
  /** Does some deck stand on some of the rows only? */
  private final boolean standing;
  /** The rows after which the block starts anew. */
  private final int block;
  /** The rows of a part, or 0 when the block is worked out whole. */
  private final int part;
  /** The windows that would cut a part in two where they end inside the block. */
  private final int[] uneven;

  /** Never written to once kept: a finished plan may be read by several threads. */
  private final AtomicReferenceArray<JointBlock> kept = new AtomicReferenceArray<>(KEPT);
  private final AtomicInteger settled = new AtomicInteger();

  private JointDeal(List<List<Member>> members, long mostRows) {
    this.members = members;
    this.standing = members.stream().flatMap(List::stream).anyMatch(one -> one.stands() != null);
    // Cards dealt to rows nobody reads need not be traded: a pool of three on every row.
    this.block =
        Arrays.stream(PARTS).filter(n -> mostRows <= n).findFirst().orElseGet(this::wholeWindows);
    this.part =
        Arrays.stream(PARTS)
            .filter(n -> !standing && 2 * n <= block && settles(n) && settles(n + block % n))
            .findFirst()
            .orElse(0);
    this.uneven =
        everywhere()
            .mapToInt(one -> one.deck().window())
            .filter(w -> part != 0 && w % part != 0 && (block % w != 0 || w % 10 != 0))
            .toArray();
  }

  /** The decks dealt over every row. */
  private Stream<Member> everywhere() {
    return members.stream().flatMap(List::stream).filter(one -> one.stands() == null);
  }

  /**
   * The decks of one group as decks that agree on every row, in the same order.
   *
   * @param members the decks of each member: one, or several that stand on different rows
   * @param mostRows the most rows anybody can ever read, {@link Long#MAX_VALUE} when a longer run
   *     may follow
   */
  public static List<List<Deck>> dealTogether(List<List<Member>> members, long mostRows) {
    JointDeal group = new JointDeal(members.stream().map(List::copyOf).toList(), mostRows);
    return IntStream.range(0, members.size()).mapToObj(group::decksOf).toList();
  }

  private List<Deck> decksOf(int m) {
    List<Deck> out = new ArrayList<>();
    for (int d = 0; d < members.get(m).size(); d++) {
      Deck deck = members.get(m).get(d).deck();
      Standing stands = members.get(m).get(d).stands();
      if (stands != null) {
        int own = d;
        out.add(deck.dealtAs(1, place -> cardAt(m, own, place, stands)));
        continue;
      }
      // A block of several windows is the member's window now; a longer window stays its own.
      int times = block % deck.window() == 0 ? block / deck.window() : 1;
      out.add(deck.dealtAs(times, idx -> blockAt(idx).cardOn(m, idx)));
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
  private int wholeWindows() {
    long rows = 1;
    for (int w : everywhere().mapToInt(one -> one.deck().window()).toArray()) {
      rows = lcm(rows, w);
      if (rows > BLOCK_LIMIT) {
        return LONG_BLOCK;
      }
    }
    if (!standing) {
      return (int) rows;
    }
    // The windows that say where the members on some of the rows stand.
    for (List<Member> decks : members) {
      for (Member one : decks) {
        long both = one.stands() == null ? rows : lcm(rows, one.stands().window());
        rows = both <= BLOCK_LIMIT ? both : rows;
      }
    }
    return (int) (rows * ((LONG_BLOCK + rows - 1) / rows));
  }

  private static long lcm(long rows, int window) {
    return rows * (window / Deck.gcd(rows, window));
  }

  /**
   * Is no text on more of {@code n} rows in a row than there are? They touch one ten of a window
   * more where its tens do not start with the block's.
   */
  private boolean settles(int n) {
    long rows = 0;
    for (Member one : everywhere().toList()) {
      int w = one.deck().window();
      boolean aligned = w % 10 == 0 || w == block;
      rows += one.crowd() * ((n + 9) / 10 + (aligned ? 0 : 1));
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

  /** The card a deck that stands on some of the rows gives this place among them. */
  private int cardAt(int m, int d, long place, Standing stands) {
    for (int k = 0; k < KEPT; k++) {
      JointBlock rows = kept.get(k);
      int card = rows == null ? JointBlock.ELSEWHERE : rows.cardAt(m, d, place);
      if (card != JointBlock.ELSEWHERE) {
        return card;
      }
    }
    // Read forward, the next place is in the next block.
    JointBlock last = kept.get(Math.floorMod(settled.get() - 1, KEPT));
    int next = last == null ? JointBlock.ELSEWHERE : blockAt(last.end()).cardAt(m, d, place);
    if (next != JointBlock.ELSEWHERE) {
      return next;
    }
    return Math.max(0, blockAt(stands.rowOf().applyAsLong(place)).cardAt(m, d, place));
  }

  private JointBlock blockAt(long idx) {
    for (int k = 0; k < KEPT; k++) {
      JointBlock rows = kept.get(k);
      if (rows != null && rows.first() <= idx && idx < rows.end()) {
        return rows;
      }
    }
    JointBlock now = new JointBlock(members, rowsOf(idx), block);
    kept.set(Math.floorMod(settled.getAndIncrement(), KEPT), now);
    return now;
  }
}
