package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.generators.Imperfections;
import io.github.nickliapin.tdc.model.Config;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.Consumer;
import java.util.function.Function;
import java.util.function.IntPredicate;

/**
 * What a column DREW, kept beside what its cells print, for the children that name it. The port of
 * the reference's {@code sequence/drawn-values.ts}.
 *
 * <p>{@code parent="City.Moscow"} picks the rows where the draw came out Moscow. {@code missing=}
 * can then blank the cell, {@code case="upper"} print it MOSCOW, {@code anomaly=} spike it — and
 * the row is a Moscow row all the same. So a column with one of those that some {@code parent=}
 * names is kept twice, the second time under a name no config can write ({@link #nameOf}).
 */
final class DrawnValues {

  private DrawnValues() {}

  /** What marks a name of the engine's own; no name in a config can hold it. */
  private static final String MARK = "#";

  /** Where the value a column DREW is kept when the cell prints something else. */
  static String nameOf(String name) {
    return name + MARK + "drawn";
  }

  /** Is this a column of the engine's own, which no reader of the run is shown? */
  static boolean isInternal(String name) {
    return name.contains(MARK);
  }

  /**
   * What {@code parent=} asks of a row: which column, and which value of it.
   *
   * @param drawn the name its drawn values are kept under, when the cells print something else
   * @param value the value wanted, or {@code null} for a bare {@code parent="Name"} — any value
   */
  record ParentRef(String name, String drawn, String value) {

    /** The question a sequence asks, or {@code null} when it has no parent. */
    static ParentRef of(Config.SequenceSpec spec) {
      String reference = spec.parent();
      if (reference == null || reference.isEmpty()) {
        return null;
      }
      int dot = reference.indexOf('.');
      String name = dot < 0 ? reference : reference.substring(0, dot);
      return new ParentRef(name, nameOf(name), dot < 0 ? null : reference.substring(dot + 1));
    }

    /** Does a row whose parent holds {@code cell} belong to the child? */
    boolean keeps(String cell) {
      return value == null ? cell != null : value.equals(cell);
    }
  }

  /**
   * The column {@code parent=} is asked about: what the parent drew, before {@code missing=},
   * {@code anomaly=}, {@code mask=} and {@code case=} changed the cell, or the cell itself when
   * nothing did. {@code null} when there is no such column.
   */
  static <T> T parentColumn(Function<String, T> registry, ParentRef parent) {
    T drawn = registry.apply(parent.drawn());
    return drawn != null ? drawn : registry.apply(parent.name());
  }

  /** What the parent drew on row {@code row}, or {@code null} when it has no value there. */
  static String parentCell(StreamReads registry, ParentRef parent, int row) {
    StreamEngine.Column column = parentColumn(registry::column, parent);
    return column == null ? null : column.valueAt(row);
  }

  /**
   * Whether a row belongs to a sequence's parent, asked of a registry whose columns answer row by
   * row; {@code null} when the sequence has no parent. The columns are looked up when a row is
   * asked for, so a parent replaced by a later pass is read as that pass left it.
   */
  static IntPredicate rowFilter(Config.SequenceSpec spec, StreamReads registry) {
    ParentRef parent = ParentRef.of(spec);
    return parent == null ? null : row -> parent.keeps(parentCell(registry, parent, row));
  }

  /** The attributes that change a cell after its value is drawn. */
  private static final Set<String> AFTER_THE_DRAW =
      Set.of(
          "missing",
          "missing_as",
          "missing_when",
          "anomaly",
          "anomaly_factor",
          "anomaly_flag",
          "mask",
          "case");

  /**
   * Does this generator print anything but what it drew? A repeating column has no one value, and
   * an {@code http} answer is what the service sent: asking twice for it would call the service
   * twice.
   */
  private static boolean printsAnother(Config.Gen gen) {
    Map<String, String> attrs = gen.attrs();
    if ("http".equals(gen.type()) || !Whitespace.trim(attrs.getOrDefault("repeat", "")).isEmpty()) {
      return false;
    }
    return Imperfections.parseMissing(attrs) != null
        || Imperfections.parseAnomaly(attrs) != null
        || !attrs.getOrDefault("mask", "").isEmpty()
        || !attrs.getOrDefault("case", "").isEmpty();
  }

  /**
   * The generator that builds a column again without what happens after the draw, or {@code null}
   * when nothing needs it: no {@code parent=} names the column, or its cells print what it drew. A
   * member of a pool built inside the rows ({@code per=}, {@code renew=}) may name a column of the
   * row too.
   */
  static Config.Gen drawnGen(Config.SequenceSpec spec, List<Config.SequenceSpec> specs) {
    if (spec.gen() == null || !printsAnother(spec.gen()) || !named(spec.name(), specs)) {
      return null;
    }
    Map<String, String> attrs = new LinkedHashMap<>(spec.gen().attrs());
    attrs.keySet().removeAll(AFTER_THE_DRAW);
    return new Config.Gen(spec.gen().type(), attrs);
  }

  /** Does a {@code parent=} name this column, in {@code specs} or in a pool built in the rows? */
  private static boolean named(String name, List<Config.SequenceSpec> specs) {
    for (Config.SequenceSpec spec : specs) {
      ParentRef parent = ParentRef.of(spec);
      if (parent != null && parent.name().equals(name)) {
        return true;
      }
      if (spec.isRowPool() && named(name, spec.rowPool().sequences())) {
        return true;
      }
    }
    return false;
  }

  /**
   * Forgets what each member of an env-level {@code <distinct>} or {@code <uniq>} group drew, once
   * the column being built stands below the whole group. The group moved or redrew the members'
   * values, so what a member drew is no longer what its row holds, and the cell itself is what a
   * later column reads.
   */
  static final class Settling {
    private record Group(List<String> members, int last) {}

    private final List<Group> pending = new ArrayList<>();

    Settling(Config config) {
      Map<String, Integer> at = new HashMap<>();
      for (int i = 0; i < config.sequences().size(); i++) {
        at.put(config.sequences().get(i).name(), i);
      }
      List<List<String>> groups = new ArrayList<>(config.envDistinctGroups());
      groups.addAll(config.envUniqGroups());
      for (List<String> members : groups) {
        int last = -1;
        for (String name : members) {
          last = Math.max(last, at.getOrDefault(name, -1));
        }
        pending.add(new Group(members, last));
      }
    }

    /** Hands {@code forget} every member of a group that lies wholly before {@code index}. */
    void before(int index, Consumer<String> forget) {
      pending.removeIf(
          group -> {
            if (group.last() >= index) {
              return false;
            }
            group.members().forEach(forget);
            return true;
          });
    }
  }
}
