package io.github.nickliapin.tdc.distribution;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.BooleanSupplier;

/**
 * The rows of a {@link JointDeal} worked out as one: the cards every member was dealt there, and
 * their exchange. Settled once built, and never written to after that.
 */
final class JointBlock {

  /** Said of a place that is in another block. */
  static final int ELSEWHERE = -1;

  /** Times a block is gone over for the rows that found no trade before. */
  private static final int PASSES = 3;

  /** Rows asked to give a text away for the rest of their kind. */
  private static final int ASKED = 40;

  /** The exchanges tried for each of them. */
  private static final int ROOM_TRIES = 10;

  /** The reach that stays in the ten and the hundred of a row: {@link #rowNear} leaves them after. */
  private static final int NEAR = 10 + 2 * 100;

  /** Rows on end that find no trade for a text before the rest of their kind stop looking. */
  private static final int GIVE_UP = 10;

  /** No member. */
  private static final int NONE = -1;

  private final List<List<JointDeal.Member>> members;
  private final long first;
  private final int rows;
  private final int[][] cards;
  /** The place of the first row of each deck of a member in the block, and those rows. */
  private final Placed[][] placed;

  /** The rows of one deck in the block, in order, and the place of the first of them. */
  private static final class Placed {
    private long place;
    private int count;
    private final int[] at;

    Placed(int rows) {
      this.at = new int[rows];
    }

    void add(long number, int row) {
      if (count == 0) {
        place = number;
      }
      at[count++] = row;
    }
  }

  JointBlock(List<List<JointDeal.Member>> members, JointDeal.Rows span, int block) {
    this.members = members;
    this.first = span.first();
    this.rows = (int) (span.end() - span.first());
    this.cards = new int[members.size()][rows];
    this.placed = new Placed[members.size()][];
    new Exchange(block).settle();
  }

  long first() {
    return first;
  }

  long end() {
    return first + rows;
  }

  /** The card of a member that stands on every row. */
  int cardOn(int m, long idx) {
    return cards[m][(int) (idx - first)];
  }

  /** The card a deck of a member gives this place, or {@link #ELSEWHERE}. */
  int cardAt(int m, int d, long place) {
    Placed held = placed[m][d];
    long n = place - held.place;
    return n >= 0 && n < held.count ? cards[m][held.at[(int) n]] : ELSEWHERE;
  }

  /** What a search was for: a row to trade with, one to clear the way, room among a kind of rows. */
  private enum What {
    ROW,
    CLEAR,
    ROOM
  }

  private record Search(What what, int reach, int member, int kind, String text) {}

  /** How many rows there are of a kind, and how often they hold each text. */
  private static final class Kind {
    private int rows;
    private final Map<String, Integer> held = new HashMap<>();

    /** Do all the rows of this kind hold the text? */
    boolean isFull(String text) {
      return held.getOrDefault(text, 0) >= rows;
    }

    void count(String text, int by) {
      if (text != null) {
        held.merge(text, by, Integer::sum);
      }
    }
  }

  /** The exchange of the cards, and what it needs to know while it lasts. */
  private final class Exchange {

    private final String[][] texts;
    /** The deck each row of a member was dealt from, {@link #NONE} where it does not stand. */
    private final int[][] from;
    /** The window a member's card may not leave; 0 when the block is made of whole windows. */
    private final int[] bounds;
    /** The kind of each row: which members stand on it, and with which of their decks. */
    private final int[] kindOf = new int[rows];

    private final List<Kind> kinds = new ArrayList<>();
    /** The texts of each member in the block. */
    private final List<Set<String>> printed = new ArrayList<>();
    /** Searches that came to nothing since the last one that did not. */
    private final Map<Search, Integer> failed = new HashMap<>();
    /** The reach that asks every row of the block. */
    private final int farthest = NEAR + 2 * rows;

    Exchange(int block) {
      this.texts = new String[members.size()][rows];
      this.from = new int[members.size()][rows];
      this.bounds = new int[members.size()];
      for (int m = 0; m < members.size(); m++) {
        JointDeal.Member one = members.get(m).get(0);
        int w = one.deck().window();
        bounds[m] = one.stands() != null || block % w == 0 ? 0 : w;
        deal(m);
      }
    }

    private void deal(int m) {
      List<JointDeal.Member> decks = members.get(m);
      placed[m] = new Placed[decks.size()];
      Arrays.setAll(placed[m], d -> new Placed(decks.get(d).stands() == null ? 0 : rows));
      Arrays.fill(from[m], NONE);
      for (int o = 0; o < rows; o++) {
        for (int d = 0; d < decks.size() && from[m][o] == NONE; d++) {
          JointDeal.Member one = decks.get(d);
          long place = first + o;
          if (one.stands() != null) {
            place = one.stands().placeOf().applyAsLong(place);
            if (place < 0) {
              continue;
            }
            placed[m][d].add(place, o);
          }
          from[m][o] = d;
          cards[m][o] = one.deck().categoryAt(place);
          texts[m][o] = one.textOf().apply(cards[m][o]);
        }
      }
    }

    /** Trade until no row repeats a text, or nothing more can be traded. */
    void settle() {
      List<Integer> repeating = new ArrayList<>();
      for (int o = 0; o < rows; o++) {
        if (repeats(o)) {
          repeating.add(o);
        }
      }
      if (repeating.isEmpty()) {
        return;
      }
      countKinds();
      // The trades of the others may have made room for a row that found none.
      for (int pass = 0; pass < PASSES && !repeating.isEmpty(); pass++) {
        failed.clear();
        repeating.removeIf(this::settleRow);
      }
    }

    /** Do two members hold one text on this row? */
    private boolean repeats(int o) {
      for (int m = 1; m < texts.length; m++) {
        if (texts[m][o] != null && holderOf(texts[m][o], o, m) != NONE) {
          return true;
        }
      }
      return false;
    }

    private void countKinds() {
      Map<List<Integer>, Integer> ids = new HashMap<>();
      for (int o = 0; o < rows; o++) {
        List<Integer> on = new ArrayList<>();
        for (int[] decks : from) {
          on.add(decks[o]);
        }
        kindOf[o] = ids.computeIfAbsent(on, own -> ids.size());
        if (kindOf[o] == kinds.size()) {
          kinds.add(new Kind());
        }
        Kind kind = kinds.get(kindOf[o]);
        kind.rows++;
        for (String[] column : texts) {
          kind.count(column[o], 1);
        }
      }
      for (String[] column : texts) {
        Set<String> own = new HashSet<>(Arrays.asList(column));
        own.remove(null);
        printed.add(own);
      }
    }

    /** Trade until row {@code o} repeats nothing; false when a repeat is left. */
    private boolean settleRow(int o) {
      boolean settled = true;
      int m = 1;
      while (m < texts.length) {
        String text = texts[m][o];
        int other = text == null ? NONE : holderOf(text, o, m);
        if (other == NONE) {
          m++;
          continue;
        }
        // What the hundred rows around can settle stays there.
        settled = settlePair(o, m, other, text, NEAR) || settlePair(o, m, other, text, farthest);
        // Each trade takes one repeat off the row, so starting over comes to an end.
        m = settled ? 1 : m + 1;
      }
      return settled;
    }

    /** Take the text off one of the two members, asking the rows within {@code reach}. */
    private boolean settlePair(int o, int m, int other, String text, int reach) {
      if (trade(o, m, text, reach, NONE) || trade(o, other, text, reach, NONE)) {
        return true;
      }
      Search room = new Search(What.ROOM, reach, 0, kindOf[o], text);
      if (!search(room, () -> makeRoom(o, text, reach))) {
        return false;
      }
      // It may have been this row that gave it away.
      if (!text.equals(texts[m][o]) || !text.equals(texts[other][o])) {
        return true;
      }
      failed.remove(new Search(What.ROW, reach, m, kindOf[o], text));
      failed.remove(new Search(What.ROW, reach, other, kindOf[o], text));
      return trade(o, m, text, reach, NONE) || trade(o, other, text, reach, NONE);
    }

    /** The first member below {@code upTo} that holds {@code text} on row {@code o}. */
    private int holderOf(String text, int o, int upTo) {
      for (int m = 0; m < upTo; m++) {
        if (text.equals(texts[m][o])) {
          return m;
        }
      }
      return NONE;
    }

    /**
     * Give member {@code m} of row {@code o} another card for its {@code text}; false when no row
     * can take it. Member {@code keep} holds on to its own card.
     */
    private boolean trade(int o, int m, String text, int reach, int keep) {
      What what = keep == NONE ? What.ROW : What.CLEAR;
      return search(
          new Search(what, reach, m, kindOf[o], text),
          () -> {
            for (int k = 1; k < reach; k++) {
              if (exchange(o, m, text, rowNear(o, k), keep)) {
                return true;
              }
            }
            return false;
          });
    }

    /** Look for something, unless the last rows of this kind looked in vain. */
    private boolean search(Search search, BooleanSupplier look) {
      int before = failed.getOrDefault(search, 0);
      if (before >= GIVE_UP) {
        return false;
      }
      boolean found = look.getAsBoolean();
      failed.put(search, found ? 0 : before + 1);
      return found;
    }

    /**
     * Take {@code text} off one of the rows of this kind, all of which hold it: a member that
     * stands on others too gives it away there, for a text these rows have room for.
     */
    private boolean makeRoom(int o, String text, int reach) {
      boolean[] giving = new boolean[members.size()];
      boolean any = false;
      for (int m = 0; m < giving.length; m++) {
        giving[m] = canGiveAway(kindOf[o], m, text);
        any |= giving[m];
      }
      // First where nothing is in the way of the card coming in.
      for (int round = 0; any && round < 2; round++) {
        int tries = ASKED;
        for (int k = 0; k < reach && tries > 0; k++) {
          int at = rowNear(o, k);
          int m = at < 0 || kindOf[at] != kindOf[o] ? NONE : holderOf(text, at, giving.length);
          if (m == NONE || !giving[m]) {
            continue;
          }
          if (giveAway(at, m, text, round == 1, reach)) {
            return true;
          }
          tries--;
        }
      }
      return false;
    }

    /** Does the member stand on other rows, which lack the text, and has it one these rows lack? */
    private boolean canGiveAway(int kind, int m, String text) {
      if (members.get(m).get(0).stands() != null) {
        return false;
      }
      boolean elsewhere = false;
      for (int k = 0; k < kinds.size(); k++) {
        elsewhere |= k != kind && !kinds.get(k).isFull(text);
      }
      Kind here = kinds.get(kind);
      return elsewhere
          && printed.get(m).stream().anyMatch(one -> !one.equals(text) && !here.isFull(one));
    }

    /**
     * Exchange the text for one from a row of another kind; {@code clearing} for one this row holds
     * too.
     */
    private boolean giveAway(int o, int m, String text, boolean clearing, int reach) {
      Kind here = kinds.get(kindOf[o]);
      int tries = ROOM_TRIES;
      for (int k = 1; k < reach && tries > 0; k++) {
        int j = rowNear(o, k);
        if (j < 0 || kindOf[j] == kindOf[o] || !mayTrade(m, o, j)) {
          continue;
        }
        String incoming = texts[m][j];
        if (text.equals(incoming)
            || (incoming != null && here.isFull(incoming))
            || kinds.get(kindOf[j]).isFull(text)) {
          continue;
        }
        int inTheWay = incoming == null ? NONE : holderOf(incoming, o, texts.length);
        if ((inTheWay != NONE) != clearing) {
          continue;
        }
        tries--;
        int holder = holderOf(text, j, texts.length);
        if ((holder == NONE || trade(j, holder, text, reach, NONE))
            && (inTheWay == NONE || trade(o, inTheWay, incoming, reach, m))
            && exchange(o, m, text, j, NONE)) {
          return true;
        }
      }
      return false;
    }

    /**
     * The {@code k}-th row to ask, row {@code o} itself being the first: those of the same ten, of
     * the same hundred, then the rest, the nearest first; -1 for none.
     */
    private int rowNear(int o, int k) {
      int ten = o - o % 10;
      if (k < 10) {
        int j = ten + (o - ten + k) % 10;
        return j < rows ? j : -1;
      }
      boolean near = k < NEAR;
      int d = (near ? k - 10 : k - NEAR) / 2 + 1;
      int j = k % 2 == 0 ? o + d : o - d;
      if (j < 0 || j >= rows || (j >= ten && j < ten + 10)) {
        return -1;
      }
      return (j / 100 == o / 100) == near ? j : -1;
    }

    /** Exchange the cards of member {@code m}, and of those that have to go along, with a row. */
    private boolean exchange(int o, int m, String text, int j, int keep) {
      if (j < 0 || holderOf(text, j, texts.length) != NONE) {
        return false;
      }
      List<Integer> along = along(o, m, j);
      if (along.isEmpty() || along.contains(keep)) {
        return false;
      }
      Kind here = kinds.get(kindOf[o]);
      Kind there = kinds.get(kindOf[j]);
      for (int n : along) {
        here.count(texts[n][o], -1);
        there.count(texts[n][o], 1);
        there.count(texts[n][j], -1);
        here.count(texts[n][j], 1);
        int card = cards[n][o];
        cards[n][o] = cards[n][j];
        cards[n][j] = card;
        String moved = texts[n][o];
        texts[n][o] = texts[n][j];
        texts[n][j] = moved;
      }
      return true;
    }

    /** The members that exchange with row {@code j} for {@code m} to; none when one may not. */
    private List<Integer> along(int o, int m, int j) {
      List<Integer> along = new ArrayList<>();
      int at = m;
      while (at != NONE) {
        if (!mayTrade(at, o, j)) {
          return Collections.emptyList();
        }
        along.add(at);
        at = holderOf(texts[at][j], o, along);
      }
      return along;
    }

    /** The member outside {@code but} that holds {@code text} on row {@code o}. */
    private int holderOf(String text, int o, List<Integer> but) {
      for (int n = 0; text != null && n < texts.length; n++) {
        if (text.equals(texts[n][o]) && !but.contains(n)) {
          return n;
        }
      }
      return NONE;
    }

    /** May a member's cards on these two rows change places? */
    private boolean mayTrade(int m, int o, int j) {
      int d = from[m][o];
      if (d == NONE || from[m][j] != d || members.get(m).get(d).still()) {
        return false;
      }
      int window = bounds[m];
      return window == 0 || (first + o) / window == (first + j) / window;
    }
  }
}
