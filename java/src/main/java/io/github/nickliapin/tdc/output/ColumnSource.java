package io.github.nickliapin.tdc.output;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.model.Config.SequenceSpec;
import java.util.ArrayList;
import java.util.List;

/**
 * Where a {@code ${{…}}} name gets its value: the sequence that makes it, and what is stepped
 * through on the way there — a pool reference, a compound sequence, a pool built for the row.
 *
 * @param name the name to type
 * @param specs the sequences {@code name} stands among
 * @param via the steps taken to get to them, outermost first
 * @param list a per-row pool's field: the column is a LIST of what {@code name} would be
 * @param made the type of a column the engine itself makes, which no sequence declares; {@code
 *     null} for any other
 */
record ColumnSource(
    String name, List<SequenceSpec> specs, List<Step> via, boolean list, String made) {

  /**
   * A sequence that hands a row a record rather than a value.
   *
   * @param spec the sequence stepped through
   * @param specs the sequences it stands among
   * @param pool the pool with a lifetime its record comes from, or {@code null}: on some rows that
   *     pool may have no members
   */
  record Step(SequenceSpec spec, List<SequenceSpec> specs, Config.RowPoolSpec pool) {}

  /**
   * Follow {@code name} to the sequence that feeds it.
   *
   * <p>A plain name is itself; {@code Ref.field} steps through a pool reference into the pool's own
   * sequences (and on, for {@code Seen.at.city}), or into a compound sequence's named field. {@code
   * null} when a step leads nowhere — the caller then falls back to text.
   */
  static ColumnSource resolve(String name, List<SequenceSpec> specs, List<Config.PoolSpec> pools) {
    int dot = name.indexOf('.');
    if (dot < 0 || specNamed(name, specs) != null) {
      return new ColumnSource(name, specs, List.of(), false, null);
    }
    SequenceSpec spec = specNamed(name.substring(0, dot), specs);
    String rest = name.substring(dot + 1);
    if (spec == null) {
      return null;
    }

    // `Lines.qty` reads one value per member of the row's own pool: a list of whatever `qty` is.
    if (spec.rowPool() != null) {
      // What a pool with a lifetime says about its table: how many members, and is it a new one.
      String made = rest.equals("_length") ? "int64" : rest.equals("_renewed") ? "bool" : null;
      if (made != null) {
        return new ColumnSource(rest, List.of(), List.of(), false, made);
      }
      ColumnSource member = resolve(rest, membersOf(spec.rowPool(), specs), pools);
      return member == null ? null : member.after(new Step(spec, specs, spec.rowPool()), true);
    }

    if (spec.gen() != null && "pool".equals(spec.gen().type())) {
      String wanted = Whitespace.trim(spec.gen().attr("value", ""));
      SequenceSpec holder = specNamed(wanted, specs);
      Config.RowPoolSpec pool = holder == null ? null : holder.rowPool();
      List<SequenceSpec> members =
          pool != null ? membersOf(pool, specs) : sequencesOf(wanted, pools);
      ColumnSource inner = members == null ? null : resolve(rest, members, pools);
      return inner == null ? null : inner.after(new Step(spec, specs, pool), inner.list());
    }

    SequenceSpec own = fieldSpec(spec, rest);
    // The field is read as a sequence of its own, beside the ones it may read.
    return own == null
        ? null
        : new ColumnSource(
            rest, joined(List.of(own), specs), List.of(new Step(spec, specs, null)), false, null);
  }

  /** The sequence {@link #name} is, or {@code null} for a name declared as none. */
  SequenceSpec spec() {
    return specNamed(name, specs);
  }

  static SequenceSpec specNamed(String name, List<SequenceSpec> specs) {
    for (SequenceSpec spec : specs) {
      if (name.equals(spec.name())) {
        return spec;
      }
    }
    return null;
  }

  private ColumnSource after(Step step, boolean asList) {
    return new ColumnSource(name, specs, joined(List.of(step), via), asList, made);
  }

  /** What a member of a pool built inside the rows can read: its fellows, then the row's columns. */
  private static List<SequenceSpec> membersOf(Config.RowPoolSpec pool, List<SequenceSpec> specs) {
    return joined(pool.sequences(), specs);
  }

  private static List<SequenceSpec> sequencesOf(String name, List<Config.PoolSpec> pools) {
    for (Config.PoolSpec pool : pools) {
      if (pool.name().equals(name)) {
        return pool.sequences();
      }
    }
    return null;
  }

  /** A compound sequence's named field, as a sequence on its own. */
  private static SequenceSpec fieldSpec(SequenceSpec spec, String name) {
    List<Config.Item> items = spec.items() == null ? List.of() : spec.items();
    List<Config.Field> fields = new ArrayList<>(spec.fields() == null ? List.of() : spec.fields());
    items.stream().map(Config.Item::field).filter(f -> f != null).forEach(fields::add);
    for (Config.Field field : fields) {
      if (name.equals(field.name())) {
        return new SequenceSpec(name, null, field.gen());
      }
    }
    for (Config.Item item : items) {
      if (name.equals(item.constantName())) {
        return constant(name, item.text());
      }
    }
    for (Config.Constant fixed : spec.constants() == null ? List.<Config.Constant>of() : spec.constants()) {
      if (name.equals(fixed.name())) {
        return constant(name, fixed.text());
      }
    }
    return null;
  }

  private static SequenceSpec constant(String name, String text) {
    return SequenceSpec.composed(name, null, List.of(Config.Item.ofText(text)), null, false);
  }

  /**
   * The sequence whose generator mints the ground-truth column {@code name} — an {@code
   * anomaly_flag} or a {@code <mix flag="…">} — which is declared nowhere as a sequence of its own.
   */
  static SequenceSpec flagOwner(String name, List<SequenceSpec> specs) {
    for (SequenceSpec spec : specs) {
      if (spec.mix() != null && name.equals(trimmed(spec.mix().flag()))
          || writesFlag(spec.gen(), name)
          || spec.branches() != null
              && spec.branches().stream().anyMatch(b -> writesFlag(b.gen(), name))
          || spec.fields() != null
              && spec.fields().stream().anyMatch(f -> writesFlag(f.gen(), name))) {
        return spec;
      }
    }
    return null;
  }

  /** Does this generator label its anomalies in the column {@code name}? */
  static boolean writesFlag(Config.Gen gen, String name) {
    return gen != null && name.equals(trimmed(gen.attrs().get("anomaly_flag")));
  }

  private static String trimmed(String text) {
    return text == null ? null : Whitespace.trim(text);
  }

  private static <T> List<T> joined(List<T> first, List<T> second) {
    List<T> both = new ArrayList<>(first);
    both.addAll(second);
    return both;
  }
}
