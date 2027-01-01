package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.distribution.Tally;
import io.github.nickliapin.tdc.engine.StreamDomain.Domain;
import io.github.nickliapin.tdc.engine.StreamDomain.ParentCapable;
import io.github.nickliapin.tdc.engine.StreamEngine.Column;
import io.github.nickliapin.tdc.generators.DateOffset;
import io.github.nickliapin.tdc.generators.Repeat;
import io.github.nickliapin.tdc.model.Config;
import java.util.List;
import java.util.function.Function;
import java.util.function.IntFunction;
import java.util.function.IntPredicate;
import java.util.function.IntToLongFunction;

/**
 * {@code missing=}, {@code anomaly=} and the formatting for the streaming engines: a column finished
 * a row at a time, with its {@code anomaly_flag=} and its dates beside it.
 *
 * <p>The decks are the ones the in-memory engine deals from ({@link Modifiers}). What a row needs
 * beside them is a number: its own in the group of rows the column has, or, under {@code
 * missing_when=}, how many of the rows above it the condition picked. That one is counted from the
 * first row, as the rows of an {@code if=} branch are, unless a deck answers it.
 *
 * <p>The port of the reference's {@code sequence/stream-modifiers.ts}.
 */
final class StreamModifiers {

  private StreamModifiers() {}

  /**
   * A column as it is drawn: single values, or the lists of a column with {@code repeat=}.
   *
   * @param column null for a column of lists
   * @param listAt null for a column of single values; answers null on a row without one
   * @param dates the date behind each row's cell; null when the column can print none
   * @param pickAt see {@link StreamEngine.Built}
   */
  record RawColumn(
      Column column,
      IntFunction<Modifiers.RawList> listAt,
      ParentCapable parent,
      IntFunction<Long> dates,
      IntFunction<Integer> pickAt) {

    static RawColumn of(Column column) {
      return new RawColumn(column, null, null, null, null);
    }

    static RawColumn ofLists(IntFunction<Modifiers.RawList> listAt) {
      return new RawColumn(null, listAt, null, null, null);
    }

    RawColumn datedBy(IntFunction<Long> of) {
      return new RawColumn(column, listAt, parent, of, pickAt);
    }

    RawColumn pickedBy(IntFunction<Integer> of) {
      return new RawColumn(column, listAt, parent, dates, of);
    }

    RawColumn childrenOf(ParentCapable of) {
      return new RawColumn(column, listAt, of, dates, pickAt);
    }
  }

  /**
   * A column as it is printed.
   *
   * @param eligible which rows {@code missing_when=} picked, where it asks about the value: {@link
   *     Config.Fate#eligible}; null anywhere else
   */
  record FinishedColumn(
      Column column, String flagName, Column flag, IntFunction<Long> dates, IntPredicate eligible) {}

  /**
   * Where a column stands: its stream, its rows, and the columns beside it.
   *
   * @param dealt the columns whose deck answers a condition on them; null for any other name
   */
  record ColumnPlace(
      String streamId,
      String seed,
      Domain domain,
      MemoryEngine.Siblings columns,
      Function<String, ParentCapable> dealt) {

    private PerRow.Draws key() {
      return new PerRow.Draws(seed, streamId);
    }
  }

  /** The column {@code raw} with everything its generator does to a value once it is drawn. */
  static FinishedColumn finishColumn(Config.Gen gen, RawColumn raw, ColumnPlace place) {
    Modifiers own = Modifiers.of(gen);
    Repeat.Spec spec = Repeat.parse(gen.attrs());
    if (spec != null) {
      return finishedLists(gen, spec, own, raw, place);
    }
    Column drawn = raw.column();
    if (own == null) {
      return new FinishedColumn(drawn, null, null, raw.dates(), null);
    }
    if (!own.deals()) {
      return new FinishedColumn(
          row -> {
            String text = drawn.valueAt(row);
            return text == null ? null : own.format().apply(text);
          },
          null,
          null,
          raw.dates(),
          null);
    }
    return finishedValues(gen, own, drawn, raw.dates(), place);
  }

  /** One value and what it was dealt. */
  private record Dealt(String raw, Config.Fate fate) {}

  private static FinishedColumn finishedValues(
      Config.Gen gen,
      Modifiers own,
      Column drawn,
      IntFunction<Long> dateOf,
      ColumnPlace place) {
    Modifiers.FateDecks decks = own.fateDecks(place::key);
    Domain domain = place.domain();
    // A condition on the value asks for it before the cell does.
    IntFunction<String> rawAt = lastRow(drawn::valueAt);
    IntPredicate isSpiked =
        row -> own.anomaly() != null && decks.spiked().test(Math.max(0, domain.popIndexAt(row)));
    String when = own.missing() == null ? null : own.missing().when();
    IntToLongFunction picked =
        when == null
            ? null
            : pickedRows(
                when,
                place,
                row -> {
                  String text = rawAt.apply(row);
                  return text == null ? null : own.afterSpike(text, isSpiked.test(row));
                });
    IntFunction<Dealt> dealtAt =
        lastRow(
            row -> {
              String text = rawAt.apply(row);
              if (text == null) {
                return null; // a row with no value has none to lose
              }
              boolean blank = false;
              if (own.missing() != null) {
                long number = picked == null ? domain.popIndexAt(row) : picked.applyAsLong(row);
                blank = number >= 0 && decks.blank().test(number);
              }
              return new Dealt(text, new Config.Fate(isSpiked.test(row), blank));
            });
    String name = Modifiers.flagNameOf(gen);
    return new FinishedColumn(
        row -> {
          Dealt dealt = dealtAt.apply(row);
          return dealt == null ? null : own.printed(dealt.raw(), dealt.fate());
        },
        name,
        name == null
            ? null
            : row -> {
              Dealt dealt = dealtAt.apply(row);
              return dealt == null
                  ? null
                  : String.valueOf(own.isOutlier(dealt.raw(), dealt.fate()));
            },
        dateOf == null
            ? null
            : row -> {
              Long date = dateOf.apply(row);
              if (date == null) {
                return null;
              }
              Dealt dealt = dealtAt.apply(row);
              return dealt != null && dealt.fate().blank() ? (Long) DateOffset.NO_DATE : date;
            },
        picked != null && BoundColumns.readsOwnValue(when)
            ? row -> picked.applyAsLong(row) >= 0
            : null);
  }

  /**
   * The rows {@code missing_when=} picks, numbered in the order of the file; {@link
   * StreamDomain#NONE} for the others.
   */
  private static IntToLongFunction pickedRows(String when, ColumnPlace place, Column valueAt) {
    Domain domain = place.domain();
    MemoryEngine.Siblings columns = place.columns();
    // A condition on one dealt list is answered by its deck, and nothing is counted.
    if (domain.full()) {
      IfBranchKey.Taken taken =
          IfBranchKey.valuesTaken(
              List.of(new Config.Branch(when, null)),
              0,
              name -> {
                ParentCapable subject = place.dealt().apply(name);
                return subject != null && subject.plain() ? subject.values() : null;
              },
              columns.has());
      if (taken != null) {
        Domain rows =
            place
                .dealt()
                .apply(taken.on())
                .split(value -> taken.values().contains(value) ? 0 : StreamDomain.NONE, 1)
                .domain(0);
        return rows::popIndexAt;
      }
    }
    boolean own = BoundColumns.readsOwnValue(when);
    // Asked about every row, picked or not: the count keeps up with the reading, and a row is
    // tested once.
    Tally counted =
        Tally.counting(
            1,
            at -> {
              int row = (int) at;
              if (!domain.has(row)) {
                return Tally.NONE;
              }
              String value = own ? valueAt.valueAt(row) : "";
              return value != null && Modifiers.missingRowEligible(when, columns, row, value)
                  ? 0
                  : Tally.NONE;
            });
    return counted::before;
  }

  /**
   * The lists of a column, whose elements are numbered by the slots its lengths deal gave the rows.
   */
  private static FinishedColumn finishedLists(
      Config.Gen gen, Repeat.Spec spec, Modifiers written, RawColumn raw, ColumnPlace place) {
    Modifiers own = written == null ? Modifiers.NONE : written;
    Modifiers.FateDecks decks = own.fateDecks(place::key);
    Domain domain = place.domain();
    Repeat.Deal lengths =
        domain.lengths() != null
            ? domain.lengths()
            : Repeat.deal(spec, place.seed(), place.streamId());
    IntFunction<Modifiers.FinishedList> finishedAt =
        lastRow(
            row -> {
              Modifiers.RawList drawn = raw.listAt().apply(row);
              if (drawn == null) {
                return null;
              }
              long start =
                  own.deals() ? lengths.at(Math.max(0, domain.popIndexAt(row))).start() : 0;
              return own.finishList(gen, spec, drawn, decks, start);
            });
    String name = Modifiers.flagNameOf(gen);
    return new FinishedColumn(
        row -> {
          Modifiers.FinishedList finished = finishedAt.apply(row);
          return finished == null ? null : Repeat.join(finished.texts(), spec);
        },
        name,
        name == null
            ? null
            : row -> {
              Modifiers.FinishedList finished = finishedAt.apply(row);
              return finished == null ? null : finished.labels(spec.separator());
            },
        null,
        null);
  }

  /**
   * {@code column} with the cell of each row, its label and its date read from the column that
   * {@code chosenAt} names for the row.
   */
  static FinishedColumn printing(FinishedColumn column, IntFunction<FinishedColumn> chosenAt) {
    return new FinishedColumn(
        row -> chosenAt.apply(row).column().valueAt(row),
        column.flagName(),
        column.flag() == null
            ? null
            : row -> {
              Column read = chosenAt.apply(row).flag();
              return read == null ? null : read.valueAt(row);
            },
        column.dates() == null
            ? null
            : row -> {
              IntFunction<Long> read = chosenAt.apply(row).dates();
              return read == null ? null : read.apply(row);
            },
        column.eligible());
  }

  /** What was answered about one row. Final fields, so another thread sees both or neither. */
  private record Answer<T>(int row, T of) {}

  /**
   * {@code of}, answering a repeat question about the last row from memory: the value, its flag, its
   * date.
   */
  private static <T> IntFunction<T> lastRow(IntFunction<T> of) {
    return new IntFunction<>() {
      private volatile Answer<T> last;

      @Override
      public T apply(int row) {
        Answer<T> seen = last;
        if (seen == null || seen.row() != row) {
          seen = new Answer<>(row, of.apply(row));
          last = seen;
        }
        return seen.of();
      }
    };
  }
}
