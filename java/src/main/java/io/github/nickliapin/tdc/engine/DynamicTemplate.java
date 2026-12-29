package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.distribution.Tally;
import io.github.nickliapin.tdc.engine.StreamDomain.Domain;
import io.github.nickliapin.tdc.engine.StreamDomain.ParentCapable;
import io.github.nickliapin.tdc.engine.StreamDomain.Partition;
import io.github.nickliapin.tdc.format.Interpolate;
import io.github.nickliapin.tdc.generators.Repeat;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.packs.DataPacks;
import io.github.nickliapin.tdc.packs.TemplatePaths;
import io.github.nickliapin.tdc.parser.ConfigBuilder;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.function.Function;
import java.util.function.IntFunction;
import java.util.function.IntUnaryOperator;
import java.util.function.ToIntFunction;

/**
 * A {@code <gen type="template">} whose {@code value} interpolates a column — <code>
 * value="common.vehicle.model.${{Brand}}"</code>: the row's own Brand says which pack it draws
 * from. The port of the reference's {@code sequence/dynamic-template.ts}.
 *
 * <p>One rule on every engine: the rows whose address comes out the same are a column of their own,
 * built as a template with that address written out is built. They are numbered as they stand in
 * the file and drawn on a stream of their own, the way the rows of a {@code <switch>} case are. So
 * the shares a pack keeps are exact on every hundred of the rows that read it, and whatever a
 * template takes works here because the same code applies it.
 *
 * <p>The stream is named for the first row of the address, not for its text. The text is data: in
 * another language <code>medical.diagnosisByAncestry.${{Ancestry}}</code> ends in another word, and
 * one seed has to land on the same condition there.
 *
 * <p>Each row used to draw for itself, and a weighted pack came out near its shares, not on them.
 *
 * <p>{@code repeat=} belongs to the whole column: {@code lengths=} is a share of ITS rows, so the
 * lengths are dealt over them and only the elements are counted address by address.
 */
final class DynamicTemplate {

  private DynamicTemplate() {}

  /**
   * The addresses one generator comes to, numbered in the order they are met. A finished run may be
   * read by several threads, so the list is kept under a lock.
   */
  static final class Addresses {
    private final Config.Gen gen;
    private final String locale;
    private final DataPacks packs;
    private final MemoryEngine.Siblings columns;
    private final String template;
    private final Map<String, Integer> numbers = new HashMap<>();
    private final List<String> known = new ArrayList<>();

    Addresses(
        Config.Gen gen, String locale, DataPacks packs, MemoryEngine.Siblings columns) {
      this.gen = gen;
      this.locale = locale;
      this.packs = packs;
      this.columns = columns;
      this.template = gen.attr("value", "");
    }

    synchronized int size() {
      return known.size();
    }

    /** The columns the address reads, each once. */
    List<String> names() {
      // An attribute names a column with ${{…}} whatever marker the printed text uses.
      return List.copyOf(
          new LinkedHashSet<>(Interpolate.namesIn(template, ConfigBuilder.DEFAULT_INJECT)));
    }

    /** The number of the address row {@code row} comes to. */
    int at(int row) {
      return with(
          name -> columns != null && columns.has().test(name),
          name -> {
            String cell = columns.at().apply(name, row);
            return cell == null ? "" : cell;
          });
    }

    /** The number of the address made with {@code value} in the place of its column. */
    int with(String value) {
      return with(name -> true, name -> value);
    }

    private int with(java.util.function.Predicate<String> has, Function<String, String> read) {
      String address =
          Interpolate.apply(
              template,
              ConfigBuilder.DEFAULT_INJECT,
              new Interpolate.Lookup() {
                @Override
                public boolean has(String name) {
                  return has.test(name);
                }

                @Override
                public String value(String name) {
                  return read.apply(name);
                }
              });
      synchronized (this) {
        Integer number = numbers.get(address);
        if (number == null) {
          number = known.size();
          numbers.put(address, number);
          known.add(address);
        }
        return number;
      }
    }

    /**
     * The gen with address {@code number} written out. An address nothing answers to stops the run:
     * the config never wrote it, so the refusal names the template it came from.
     */
    Config.Gen genOf(int number) {
      String address;
      synchronized (this) {
        address = known.get(number);
      }
      if (!TemplatePaths.BUILTIN.contains(address)) {
        String own = gen.attr("local", locale);
        String packLocale = Whitespace.trim(own).isEmpty() ? locale : own;
        // One that is right with a broken file behind it is told that file's own fault.
        String fault =
            packs.exists(address, packLocale)
                ? packs.fault(address, packLocale, locale)
                : "sequence: template value \""
                    + template
                    + "\" resolved to unknown address \""
                    + address
                    + "\"";
        if (fault != null) {
          throw new IllegalArgumentException(fault);
        }
      }
      return StreamRefusals.withAddress(gen, address);
    }
  }

  /** The stream the rows of one address are drawn on: the column's own, and the first of them. */
  private static String streamOf(String column, int firstRow) {
    return column + "#at" + firstRow;
  }

  // ── in memory ────────────────────────────────────────────────────────────────────────────

  /** The rows of one address: their positions in the column, and the build that makes them. */
  record Part(List<Integer> positions, Config.Gen gen, PerRow.Stream stream) {}

  /** The column in memory: the rows are in hand, so each address gets its own. */
  static List<Part> parts(
      Config.Gen gen, int count, Addresses addresses, PerRow.Stream stream) {
    List<List<Integer>> positions = new ArrayList<>();
    for (int i = 0; i < count; i++) {
      int part = addresses.at(stream == null ? i : stream.rowAt(i));
      if (part == positions.size()) {
        positions.add(new ArrayList<>());
      }
      positions.get(part).add(i);
    }
    Repeat.Deal lengths = lengthsOf(gen, count, stream);
    List<Part> out = new ArrayList<>(positions.size());
    for (int part = 0; part < positions.size(); part++) {
      List<Integer> own = positions.get(part);
      List<Integer> rows =
          stream == null ? own : own.stream().map(stream::rowAt).toList();
      PerRow.Stream base = stream == null ? PerRow.Stream.unnamed() : stream;
      out.add(
          new Part(
              own,
              addresses.genOf(part),
              base.ofAddress(
                  base.id() == null ? null : streamOf(base.id(), rows.get(0)),
                  rows,
                  lengths == null ? null : lengthsAt(own, lengths))));
    }
    return out;
  }

  /** The lengths of the whole column; null without {@code repeat=}, and for a row drawn alone. */
  private static Repeat.Deal lengthsOf(Config.Gen gen, int count, PerRow.Stream stream) {
    Repeat.Spec repeat = Repeat.parse(gen.attrs());
    boolean keyed =
        stream != null
            && stream.seed() != null
            && stream.id() != null
            && !(stream.oneRow() && count == 1);
    return repeat == null || !keyed ? null : Repeat.deal(repeat, stream.seed(), stream.id());
  }

  /** The lengths of the rows at {@code positions}, their elements numbered from the first one. */
  private static Repeat.Deal lengthsAt(List<Integer> positions, Repeat.Deal lengths) {
    long[] starts = new long[positions.size()];
    long start = 0;
    for (int k = 0; k < starts.length; k++) {
      starts[k] = start;
      start += lengths.keepAt(positions.get(k));
    }
    return new Repeat.Deal() {
      @Override
      public Repeat.Slots at(long p) {
        return new Repeat.Slots(keepAt(p), starts[(int) p]);
      }

      @Override
      public int keepAt(long p) {
        return lengths.keepAt(positions.get((int) p));
      }
    };
  }

  // ── streaming ────────────────────────────────────────────────────────────────────────────

  /** Builds the rows of one address, given the stream they are drawn on. */
  interface PartBuilder {
    StreamEngine.Built build(String streamId, Config.Gen gen, Domain rows);
  }

  /**
   * The column for the streaming engines. An address is built when the first row that reads it is.
   */
  static StreamEngine.Built streamed(
      String streamId,
      Config.Gen gen,
      Domain domain,
      String seed,
      int count,
      Addresses addresses,
      Function<String, ParentCapable> dealt,
      PartBuilder buildPart) {
    IntUnaryOperator addressAt = row -> domain.has(row) ? addresses.at(row) : StreamDomain.NONE;
    Repeat.Spec repeat = Repeat.parse(gen.attrs());
    Partition rows;
    if (repeat != null) {
      rows =
          elementsByAddress(
              addressAt, domain, repeat, Repeat.deal(repeat, seed, streamId), count);
    } else {
      Partition byDeck = dealtRows(addresses, domain, dealt);
      rows =
          byDeck != null
              ? byDeck
              : StreamDomain.countedPartition(addressAt, 1, count, domain.wholeRun());
    }
    Parts parts = new Parts(streamId, addresses, rows, buildPart);
    String name = Whitespace.trim(gen.attr("anomaly_flag", ""));
    StreamEngine.Built built =
        new StreamEngine.Built(
            row -> {
              StreamEngine.Built part = parts.at(row);
              return part == null ? null : part.column().valueAt(row);
            },
            null,
            name.isEmpty() ? null : name,
            name.isEmpty()
                ? null
                : row -> {
                  StreamEngine.Built part = parts.at(row);
                  if (part == null) {
                    return null;
                  }
                  return part.flag() == null ? "false" : part.flag().valueAt(row);
                });
    IntFunction<Long> dates =
        row -> {
          StreamEngine.Built part = parts.at(row);
          return part == null || part.dates() == null ? null : part.dates().apply(row);
        };
    return built.datedBy(dates);
  }

  /** The columns of the addresses met so far, each built once. */
  private static final class Parts {
    private final String streamId;
    private final Addresses addresses;
    private final Partition rows;
    private final PartBuilder buildPart;
    private final List<StreamEngine.Built> built = new ArrayList<>();

    /**
     * The first row of each address, {@link StreamDomain#NONE} where it is not known. A run read
     * from its top meets every row once, in order; a worker that starts further down looks for the
     * first row of an address when it meets one.
     */
    private final List<Integer> firsts = new ArrayList<>();

    private int next;

    Parts(String streamId, Addresses addresses, Partition rows, PartBuilder buildPart) {
      this.streamId = streamId;
      this.addresses = addresses;
      this.rows = rows;
      this.buildPart = buildPart;
    }

    /** The column row {@code row} is read from, or null for a row outside the domain. */
    synchronized StreamEngine.Built at(int row) {
      if (row == next) {
        meetNext();
      }
      int part = rows.partAt(row);
      if (part < 0) {
        return null;
      }
      while (built.size() <= part) {
        built.add(null);
      }
      StreamEngine.Built found = built.get(part);
      if (found == null) {
        found =
            buildPart.build(
                streamOf(streamId, firstRowOf(part)), addresses.genOf(part), rows.domain(part));
        built.set(part, found);
      }
      return found;
    }

    private void meetNext() {
      int part = rows.partAt(next);
      while (firsts.size() <= part) {
        firsts.add(StreamDomain.NONE);
      }
      if (part >= 0 && firsts.get(part) == StreamDomain.NONE) {
        firsts.set(part, next);
      }
      next++;
    }

    private int firstRowOf(int part) {
      while (firsts.size() <= part || firsts.get(part) == StreamDomain.NONE) {
        meetNext();
      }
      return firsts.get(part);
    }
  }

  /**
   * The rows of each address read off the deck of the one column that decides it, or null. The
   * numbers are the ones counting gives; this only spares a run split over threads the count from
   * its first row.
   */
  private static Partition dealtRows(
      Addresses addresses, Domain domain, Function<String, ParentCapable> dealt) {
    List<String> names = addresses.names();
    ParentCapable subject = names.size() == 1 ? dealt.apply(names.get(0)) : null;
    if (!domain.full() || subject == null || !subject.plain()) {
      return null;
    }
    ToIntFunction<String> numberOf = addresses::with;
    subject.values().forEach(numberOf::applyAsInt);
    Partition rows = subject.split(numberOf, addresses.size());
    return new Partition() {
      @Override
      public int partAt(int row) {
        return rows.partAt(row);
      }

      @Override
      public Domain domain(int part) {
        return StreamDomain.dealtAs(rows.domain(part), domain.wholeRun());
      }
    };
  }

  /**
   * The rows of a repeating column by address, with the elements of each address numbered down the
   * file. A list is read by the place of its elements, never by the row's number, so a row's number
   * here is the row, and {@code lengths} turns it into that place.
   */
  private static Partition elementsByAddress(
      IntUnaryOperator addressAt,
      Domain domain,
      Repeat.Spec repeat,
      Repeat.Deal lengths,
      int count) {
    // One row is asked about several times in a row, which this partition remembers.
    Partition whose = StreamDomain.countedPartition(addressAt, 1, count, domain.wholeRun());
    IntUnaryOperator keepAt = row -> lengths.keepAt(Math.max(0, domain.popIndexAt(row)));
    int width = repeat.max() + 1;
    Tally elements =
        Tally.adding(
            width,
            row -> {
              int part = whose.partAt((int) row);
              return part < 0 ? Tally.NONE : part * width + keepAt.applyAsInt((int) row);
            });
    Repeat.Deal places =
        new Repeat.Deal() {
          @Override
          public Repeat.Slots at(long row) {
            return new Repeat.Slots(keepAt(row), elements.before(row));
          }

          @Override
          public int keepAt(long row) {
            return keepAt.applyAsInt((int) row);
          }
        };
    return new Partition() {
      @Override
      public int partAt(int row) {
        return whose.partAt(row);
      }

      @Override
      public Domain domain(int part) {
        return new Domain() {
          @Override
          public boolean has(int row) {
            return whose.partAt(row) == part;
          }

          @Override
          public int popIndexAt(int row) {
            return has(row) ? row : StreamDomain.NONE;
          }

          @Override
          public int size() {
            return domain.size();
          }

          @Override
          public boolean full() {
            return false;
          }

          @Override
          public boolean wholeRun() {
            return domain.wholeRun();
          }

          @Override
          public Repeat.Deal lengths() {
            return places;
          }
        };
      }
    };
  }
}
