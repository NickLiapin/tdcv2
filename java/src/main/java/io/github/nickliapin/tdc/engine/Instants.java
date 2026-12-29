package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.date.Calendar;
import io.github.nickliapin.tdc.date.DateFormatter;
import io.github.nickliapin.tdc.generators.DateOffset;
import io.github.nickliapin.tdc.model.Config;
import java.util.ArrayList;
import java.util.Collection;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Objects;
import java.util.Set;
import java.util.function.UnaryOperator;

/**
 * The date behind a cell's text, for every shape that can print one.
 *
 * <p>A date's cell is a RENDERING: {@code March 2} has lost the year, {@code 2026-01-19} has lost
 * the time. So a column some {@code <gen type="date" of="…">} measures from keeps the instant it
 * generated beside the text, and the offset reads that. This holds whatever produced the cell — a
 * plain column, a field of a compound, a branch, a case, a member of a pool, a pack — because each
 * builder hands on the instant of the one {@code <gen>} that made the whole of the value, the way
 * {@link io.github.nickliapin.tdc.sequence.ListItems} hands on a list's elements. A value put
 * together from several parts is a text, not a date.
 *
 * <p>An instant is {@code null} when no date generator made the cell — its text is all there is to
 * read — and {@link DateOffset#NO_DATE} when one did and the cell holds no date.
 *
 * <p>Only a column that is measured from keeps anything ({@link #measured}). A streaming column
 * keeps nothing at all: it draws the row again when it is asked.
 */
final class Instants {

  private Instants() {}

  /**
   * Every column some date offset measures from, wherever the offset stands — a whole column, a
   * {@code <case>} at any depth, an {@code if=} branch, a member of a pool built inside the rows.
   */
  static Set<String> measured(List<Config.SequenceSpec> specs) {
    Set<String> out = new HashSet<>();
    for (Config.SequenceSpec spec : specs) {
      // A member of a per-row pool may measure from a column of its row — the visit after the
      // patient's own admission — so that column has to keep its instants too.
      if (spec.rowPool() != null) {
        out.addAll(measured(spec.rowPool().sequences()));
      }
      visit(spec.gen(), out);
      if (spec.branches() != null) {
        for (Config.Branch branch : spec.branches()) {
          visit(branch.gen(), out);
        }
      }
      if (spec.mix() != null) {
        for (Config.Case c : spec.mix().cases()) {
          visitCase(c, out);
        }
      }
      if (spec.switchSpec() != null) {
        visitSwitch(spec.switchSpec(), out);
      }
    }
    return out;
  }

  private static void visit(Config.Gen gen, Set<String> out) {
    if (DateOffset.isOffset(gen)) {
      out.add(DateOffset.sourceOf(gen.attrs()));
    }
  }

  private static void visitCase(Config.Case c, Set<String> out) {
    for (Config.CasePart part : c.parts()) {
      if (part.gen() != null) {
        visit(part.gen(), out);
      } else if (part.mix() != null) {
        for (Config.Case inner : part.mix().cases()) {
          visitCase(inner, out);
        }
      } else if (part.switchSpec() != null) {
        visitSwitch(part.switchSpec(), out);
      }
    }
  }

  private static void visitSwitch(Config.Switch sw, Set<String> out) {
    for (Config.SwitchEntry entry : sw.entries()) {
      visitCase(entry.value(), out);
    }
    if (sw.fallback() != null) {
      visitCase(sw.fallback(), out);
    }
  }

  /** The {@code <gen>}s one of which makes the whole value of a sequence or of a field of one. */
  private static List<Config.Gen> valueGens(List<Config.SequenceSpec> specs, String column) {
    List<Config.Gen> gens = new ArrayList<>();
    for (Config.SequenceSpec spec : specs) {
      if (column.equals(spec.name())) {
        if (spec.gen() != null) {
          gens.add(spec.gen());
        }
        if (spec.branches() != null) {
          spec.branches().forEach(branch -> gens.add(branch.gen()));
        }
        if (spec.mix() != null) {
          spec.mix().cases().forEach(c -> addCase(c, gens));
        }
        if (spec.switchSpec() != null) {
          addSwitch(spec.switchSpec(), gens);
        }
      }
      List<Config.Field> fields = new ArrayList<>();
      if (spec.fields() != null) {
        fields.addAll(spec.fields());
      }
      if (spec.items() != null) {
        spec.items().stream()
            .map(Config.Item::field)
            .filter(Objects::nonNull)
            .forEach(fields::add);
      }
      for (Config.Field field : fields) {
        if (column.equals(spec.name() + "." + field.name())) {
          gens.add(field.gen());
        }
      }
    }
    return gens;
  }

  private static void addCase(Config.Case c, List<Config.Gen> gens) {
    for (Config.CasePart part : c.parts()) {
      if (part.gen() != null) {
        gens.add(part.gen());
      } else if (part.mix() != null) {
        part.mix().cases().forEach(inner -> addCase(inner, gens));
      } else if (part.switchSpec() != null) {
        addSwitch(part.switchSpec(), gens);
      }
    }
  }

  private static void addSwitch(Config.Switch sw, List<Config.Gen> gens) {
    sw.entries().forEach(entry -> addCase(entry.value(), gens));
    if (sw.fallback() != null) {
      addCase(sw.fallback(), gens);
    }
  }

  /**
   * The date a {@code per="Day"} pool's members measure from: the one {@code column} prints, and
   * nothing it does not.
   *
   * <p>Its rows share a table because they print the same Day, and each drew a time of its own that
   * the cell does not show; measured from that, the table would be the first row's to ask. With
   * {@code format="YYYY-MM-DD"} that is midnight, with {@code format="YYYY-MM"} the first of the
   * month. A cell whose format is not known here, a pack's, or names no one day, is read as text.
   */
  static UnaryOperator<Long> printed(List<Config.SequenceSpec> specs, String column) {
    Set<Integer> parts = new HashSet<>();
    for (Config.Gen gen : valueGens(specs, column)) {
      // A word or a line of a file has no instant to cut; a pack's or another pool's date has
      // one, and a format this column does not say.
      if ("date".equals(gen.type())) {
        String format = Whitespace.trim(gen.attr("format", ""));
        parts.add(DateFormatter.printedParts(format.isEmpty() ? "L" : format));
      } else if ("template".equals(gen.type()) || "pool".equals(gen.type())) {
        parts.add(0);
      }
    }
    int only = parts.size() == 1 ? parts.iterator().next() : 0;
    return drawn -> {
      if (drawn == null || drawn == DateOffset.NO_DATE) {
        return drawn;
      }
      return only == 0
          ? null
          : Calendar.toEpochMillis(Calendar.fromEpochMillis(drawn).keepParts(only));
    };
  }

  /**
   * The fields of {@code pool} that {@code measured} reads through the references among {@code
   * specs}: with {@code <gen type="pool" value="Doctors"/>} named {@code Doc}, the column {@code
   * Doc.hired} is the field {@code hired}.
   */
  static Set<String> measuredFields(
      String pool, List<Config.SequenceSpec> specs, Set<String> measured) {
    Set<String> fields = new HashSet<>();
    for (Config.SequenceSpec spec : specs) {
      if (spec.gen() == null
          || !"pool".equals(spec.gen().type())
          || !Whitespace.trim(spec.gen().attr("value", "")).equals(pool)) {
        continue;
      }
      String prefix = spec.name() + ".";
      for (String name : measured) {
        if (name.startsWith(prefix)) {
          fields.add(name.substring(prefix.length()));
        }
      }
    }
    return fields;
  }

  /** The specs that read a pool, and the names measured from among them. */
  private record Reader(List<Config.SequenceSpec> specs, Set<String> measured) {}

  /**
   * For each run-wide pool, the fields measured from by the rows, by the pools built inside the
   * rows, and by the pools declared below it. Worked from the last pool up, because a pool sees
   * only the ones above it.
   */
  static Map<String, Set<String>> measuredPoolFields(Config config) {
    List<Config.SequenceSpec> specs = config.sequences();
    Set<String> inRows = measured(specs);
    List<Reader> readers = new ArrayList<>();
    readers.add(new Reader(specs, inRows));
    for (Config.SequenceSpec spec : specs) {
      if (spec.rowPool() != null) {
        Set<String> own = measured(spec.rowPool().sequences());
        own.addAll(measuredFields(spec.rowPool().name(), specs, inRows));
        readers.add(new Reader(spec.rowPool().sequences(), own));
      }
    }
    Map<String, Set<String>> wanted = new HashMap<>();
    for (int i = config.pools().size() - 1; i >= 0; i--) {
      Config.PoolSpec pool = config.pools().get(i);
      Set<String> fields = new HashSet<>();
      for (Reader reader : readers) {
        fields.addAll(measuredFields(pool.name(), reader.specs(), reader.measured()));
      }
      wanted.put(pool.name(), fields);
      Set<String> inside = measured(pool.sequences());
      inside.addAll(fields);
      readers.add(new Reader(pool.sequences(), inside));
    }
    return wanted;
  }

  /**
   * The dates a pool and its rows measure from in each other: {@code read} names the row's columns a
   * member reads, {@code kept} the fields a row reads through a reference. Worked out once for the
   * pool, not once for each table.
   */
  record OfRowPool(Set<String> read, Set<String> kept) {
    static OfRowPool of(Config.RowPoolSpec spec, Config config) {
      return new OfRowPool(
          measured(spec.sequences()),
          measuredFields(spec.name(), config.sequences(), measured(config.sequences())));
    }
  }

  /** A list to collect the dates of a build in, when somebody reads them. */
  static List<Long> collect(boolean wanted) {
    return wanted ? new ArrayList<>() : null;
  }

  /**
   * One instant per value built: a builder that made no date wrote none, and its cells are texts.
   */
  static void fill(Collection<Long> instants, int count) {
    while (instants != null && instants.size() < count) {
      instants.add(null);
    }
  }

  /** The one instant a build of one value kept, or {@code null} when it kept none. */
  static Long only(List<Long> one) {
    return one == null || one.isEmpty() ? null : one.get(0);
  }

  /**
   * The instants laid over the real rows exactly as the values are: a filtered column builds
   * compacted and is spread afterwards, and an offset must not measure row 3 from row 1's date.
   */
  static Long[] over(List<Integer> rows, List<Long> built, int count) {
    Long[] over = new Long[count];
    for (int at = 0; at < rows.size() && at < built.size(); at++) {
      over[rows.get(at)] = built.get(at);
    }
    return over;
  }
}
