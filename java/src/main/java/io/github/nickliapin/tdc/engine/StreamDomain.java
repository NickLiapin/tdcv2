package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.distribution.Deck;
import io.github.nickliapin.tdc.distribution.Tally;
import io.github.nickliapin.tdc.generators.Repeat;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.prng.Permute;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.function.IntUnaryOperator;
import java.util.function.Supplier;
import java.util.function.ToIntFunction;

/**
 * Which rows a streaming column is built over, and how they are numbered: all of them, the rows a
 * {@code parent=} value selects, a {@code <mix>} or {@code <switch>} case's, an {@code if=}
 * branch's. The port of the reference's {@code sequence/stream-domain.ts}.
 *
 * <p>One rule for every one of them: a group's rows are numbered 0, 1, 2 … in the order of the
 * file. A share inside the group is dealt from a deck read at those numbers, so it is exact on
 * every full window of the group's rows as they stand in the file. The in-memory engine has the
 * rows in hand and gets the same numbers by counting them; here they come from a {@link Tally}.
 */
final class StreamDomain {

  private StreamDomain() {}

  /** The answer for a row that is not one of the group's. */
  static final int NONE = Tally.NONE;

  /** The rows a column is built over. */
  interface Domain {
    /** Is row {@code row} one of them? Never counts, so a column that needs no number pays none. */
    boolean has(int row);

    /** Row {@code row}'s number among them, in file order; {@link #NONE} when it is not one. */
    int popIndexAt(int row);

    /** How many of the run's rows are in it. Reads the whole run where no deck answers it. */
    int size();

    /** Every row of the run is in it. */
    boolean full();

    /**
     * The column takes part in a uniq: its layouts are dealt whole-run ({@link Deck#forWholeRun})
     * over {@link #size} rows. The one place a size is a layout input.
     */
    boolean wholeRun();

    /**
     * The lengths of a {@code repeat=} column by the row's number here, when something wider than
     * these rows dealt them; null otherwise. See {@link PerRow.Stream#lengths}.
     */
    default Repeat.Deal lengths() {
      return null;
    }
  }

  /** The whole run: every row is its own number. */
  static Domain full(int count, boolean wholeRun) {
    return new Domain() {
      @Override
      public boolean has(int row) {
        return true;
      }

      @Override
      public int popIndexAt(int row) {
        return row;
      }

      @Override
      public int size() {
        return count;
      }

      @Override
      public boolean full() {
        return true;
      }

      @Override
      public boolean wholeRun() {
        return wholeRun;
      }
    };
  }

  /** The rows of a domain by their numbers in it, which are asked for one after another. */
  static IntUnaryOperator rowsInTurn(Domain rows) {
    if (rows.full()) {
      return place -> place;
    }
    int[] later = {0};
    return place -> {
      while (!rows.has(later[0])) {
        later[0]++;
      }
      return later[0]++;
    };
  }

  /** The same rows, dealt whole-run when the column over them takes part in a uniq. */
  static Domain dealtAs(Domain rows, boolean wholeRun) {
    if (rows.wholeRun() == wholeRun) {
      return rows;
    }
    return new Domain() {
      @Override
      public boolean has(int row) {
        return rows.has(row);
      }

      @Override
      public int popIndexAt(int row) {
        return rows.popIndexAt(row);
      }

      @Override
      public int size() {
        return rows.size();
      }

      @Override
      public boolean full() {
        return rows.full();
      }

      @Override
      public Repeat.Deal lengths() {
        return rows.lengths();
      }

      @Override
      public boolean wholeRun() {
        return wholeRun;
      }
    };
  }

  /** Rows split into parts, each part a domain of its own. */
  interface Partition {
    /** The part row {@code row} belongs to, {@link #NONE} for none. */
    int partAt(int row);

    Domain domain(int part);
  }

  /**
   * The parts of a domain by the card each of its rows is dealt.
   *
   * @param partOf the part each card belongs to, {@link #NONE} for a card in none
   */
  static Partition dealtPartition(Supplier<Deck> deckAt, Domain over, int parts, int[] partOf) {
    return new DealtPartition(deckAt, over, parts, partOf);
  }

  private static final class DealtPartition implements Partition {
    private final Supplier<Deck> deckAt;
    private final Domain over;
    private final int parts;
    private final int[] partOf;
    // Made once and the same whoever makes it; all three hold nothing but final fields or whole
    // arrays, and volatile lets a second reader of a finished run see them filled in.
    private volatile Tally tally;
    private volatile long[] sizes;

    DealtPartition(Supplier<Deck> deckAt, Domain over, int parts, int[] partOf) {
      this.deckAt = deckAt;
      this.over = over;
      this.parts = parts;
      this.partOf = partOf;
    }

    private Tally counted() {
      Tally made = tally;
      if (made == null) {
        synchronized (this) {
          made = tally;
          if (made == null) {
            made = Tally.of(deckAt.get(), parts, partOf);
            tally = made;
          }
        }
      }
      return made;
    }

    private long[] sizes() {
      long[] known = sizes;
      if (known == null) {
        known = counted().totals(over.size());
        sizes = known;
      }
      return known;
    }

    @Override
    public int partAt(int row) {
      int p = over.popIndexAt(row);
      return p < 0 ? NONE : partOf[counted().card(p)];
    }

    @Override
    public Domain domain(int part) {
      return new Domain() {
        @Override
        public boolean has(int row) {
          return partAt(row) == part;
        }

        @Override
        public int popIndexAt(int row) {
          int p = over.popIndexAt(row);
          if (p < 0 || partOf[counted().card(p)] != part) {
            return NONE;
          }
          return (int) counted().before(p);
        }

        @Override
        public int size() {
          return (int) sizes()[part];
        }

        @Override
        public boolean full() {
          return false;
        }

        @Override
        public boolean wholeRun() {
          return over.wholeRun();
        }
      };
    }
  }

  /**
   * The parts of the run by a question about each row, for a group no single deck decides: a
   * condition on two columns, a subject that is a formula, a parent that is a number. Its rows are
   * counted from the first one. There may be more parts than {@code parts} says: a row may be the
   * first to name one.
   */
  static Partition countedPartition(
      IntUnaryOperator partAt, int parts, int count, boolean wholeRun) {
    return new CountedPartition(partAt, parts, count, wholeRun);
  }

  private static final class CountedPartition implements Partition {
    private final IntUnaryOperator question;
    private final int count;
    private final boolean wholeRun;
    private final Tally tally;
    /**
     * The last row asked about and its part, the row in the upper half. The same row is asked
     * about once for the branch it takes and once for its number. One volatile number rather than
     * two fields, so a second reader of a finished run never pairs one row with another's part.
     */
    private volatile long last = pack(-1, NONE);

    private volatile long[] sizes;

    CountedPartition(IntUnaryOperator question, int parts, int count, boolean wholeRun) {
      this.question = question;
      this.count = count;
      this.wholeRun = wholeRun;
      this.tally = Tally.counting(parts, row -> partAt((int) row));
    }

    private static long pack(int row, int part) {
      return ((long) row << 32) | (part & 0xffffffffL);
    }

    @Override
    public int partAt(int row) {
      long seen = last;
      if ((int) (seen >> 32) == row) {
        return (int) seen;
      }
      int part = question.applyAsInt(row);
      last = pack(row, part);
      return part;
    }

    private long[] sizes() {
      long[] known = sizes;
      if (known == null) {
        known = tally.totals(count);
        sizes = known;
      }
      return known;
    }

    @Override
    public Domain domain(int part) {
      return new Domain() {
        @Override
        public boolean has(int row) {
          return partAt(row) == part;
        }

        @Override
        public int popIndexAt(int row) {
          return partAt(row) == part ? (int) tally.before(row) : NONE;
        }

        @Override
        public int size() {
          return (int) sizes()[part];
        }

        @Override
        public boolean full() {
          return false;
        }

        @Override
        public boolean wholeRun() {
          return wholeRun;
        }
      };
    }
  }

  /** The deck a layout over {@code domain} is dealt from: in windows, or whole-run inside a uniq. */
  static Supplier<Deck> deckOver(Domain domain, long[] weights, String seed, String streamId) {
    return deckOver(domain, weights, seed, streamId, Map.of());
  }

  /**
   * The same, or the deck {@code joint} holds for the stream: the one a member of a {@code
   * <distinct>} was dealt together with its fellows ({@link DistinctShares}).
   */
  static Supplier<Deck> deckOver(
      Domain domain, long[] weights, String seed, String streamId, Map<String, Deck> joint) {
    if (!domain.wholeRun()) {
      Deck together = joint.get(streamId);
      Deck deck = together != null ? together : Deck.of(weights, Permute.key(seed, streamId));
      return () -> deck;
    }
    // Weights that cannot be dealt are refused here, not at the first row. The deck itself waits:
    // how many rows it holds may be known only once every column above this one is settled.
    Deck.shape(weights);
    return new Supplier<>() {
      private Deck dealt;

      @Override
      public Deck get() {
        Deck deck = dealt;
        if (deck == null) {
          deck = Deck.forWholeRun(domain.size(), weights, seed, streamId);
          dealt = deck;
        }
        return deck;
      }
    };
  }

  /**
   * A column dealt from a list, as its children, a {@code <switch>} on it and an {@code if=} about
   * it see it.
   */
  static final class ParentCapable {
    private final Supplier<Deck> deckAt;
    private final Domain over;
    private final List<String> values;
    private final boolean plain;
    private final Map<String, Domain> rows = new HashMap<>();

    /**
     * @param plain every row prints exactly the value it was dealt — no {@code missing=}, {@code
     *     anomaly=}, {@code mask=} or {@code case=}
     */
    ParentCapable(Supplier<Deck> deckAt, Domain over, List<String> values, boolean plain) {
      this.deckAt = deckAt;
      this.over = over;
      this.values = values;
      this.plain = plain && over.full();
    }

    /** The list's values, in order. */
    List<String> values() {
      return values;
    }

    /**
     * Every row of the run prints exactly the value it was dealt, so a question about the printed
     * cell is a question about the list. Never true under a parent of the column's own, which
     * leaves rows it has no value on.
     */
    boolean plain() {
      return plain;
    }

    /** The same column, when what it prints is not always what it was dealt. */
    ParentCapable reworded() {
      return new ParentCapable(deckAt, over, values, false);
    }

    /** The column's rows by the value dealt: {@code partOf} puts a value into a part or none. */
    Partition split(ToIntFunction<String> partOf, int parts) {
      return dealtPartition(deckAt, over, parts, values.stream().mapToInt(partOf).toArray());
    }

    /** The rows dealt {@code value}, however many times the list writes it. */
    Domain rowsOf(String value) {
      return rows.computeIfAbsent(
          value, wanted -> split(v -> v.equals(wanted) ? 0 : NONE, 1).domain(0));
    }
  }

  /** The rows a sequence applies to: every one, or the ones its {@code parent=} names. */
  static Domain domainOf(
      Config.SequenceSpec spec,
      Map<String, ParentCapable> parents,
      StreamReads registry,
      int count,
      boolean wholeRun) {
    DrawnValues.ParentRef parent = DrawnValues.ParentRef.of(spec);
    if (parent == null) {
      return full(count, wholeRun);
    }
    ParentCapable dealt = parent.value() == null ? null : parents.get(parent.name());
    if (dealt != null) {
      return dealtAs(dealt.rowsOf(parent.value()), wholeRun);
    }
    if (!registry.has(parent.name())) {
      throw StreamEngine.unsupported(
          "parent \"" + parent.name() + "\" (no column of that name is declared above)",
          spec.name());
    }
    return countedPartition(
            row -> parent.keeps(DrawnValues.parentCell(registry, parent, row)) ? 0 : NONE,
            1,
            count,
            wholeRun)
        .domain(0);
  }

  /**
   * Advertise a compound's fields as parents under their dotted names ({@code P.g}), so a {@code
   * <switch on="P.g">} or an {@code if="P.g == 'M'"} branch is counted by the field's deck. A
   * compound with {@code <distinct>} or {@code uniq="true"} rearranges its fields after the draw,
   * so the deck no longer says which row holds which value, and none of its fields is advertised:
   * the finished column is counted instead.
   */
  static void advertiseFields(
      Config.SequenceSpec spec,
      Map<String, ParentCapable> fields,
      Map<String, ParentCapable> parents) {
    if (spec.distinctGroups() == null && !spec.uniq()) {
      parents.putAll(fields);
    }
  }
}
