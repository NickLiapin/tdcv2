package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.date.KeptDate;
import io.github.nickliapin.tdc.generators.DateOffset;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.packs.DataPacks;
import io.github.nickliapin.tdc.prng.Seekable;
import io.github.nickliapin.tdc.sequence.Pool;
import io.github.nickliapin.tdc.sequence.RowPool;
import java.nio.file.Path;
import java.util.List;
import java.util.Map;
import java.util.Objects;
import java.util.Set;
import java.util.concurrent.atomic.AtomicReference;
import java.util.function.BiFunction;
import java.util.function.Function;
import java.util.function.IntFunction;
import java.util.function.IntPredicate;
import java.util.function.Predicate;

/**
 * Group pools — {@code <pool per="Day">} and {@code <pool renew="…">} — one table shared by a
 * GROUP of rows.
 *
 * <p>A per-row pool builds a table for every row. A group pool builds one for every group of rows
 * and hands the same table to each row in the group: the doctors on duty on a given day, the stock
 * on the shelf until the next delivery. Everything a row does with a per-row pool — {@code each},
 * {@code G.field} as a list, {@code G._length} — goes through a table for the row, so a group pool
 * is that walk with a different answer to "which table": the table of the row's group.
 *
 * <p>Which group a row is in:
 *
 * <ul>
 *   <li>{@code per="Day"} — the row's Day. Rows with the same Day share a table wherever they are
 *       in the run, so the table is keyed by the value itself: {@code <seed>#pool:<Name>#=<value>}.
 *       A blank Day is no group: the row reads nothing from the pool.
 *   <li>{@code renew="cond"} — the last row at or above this one where {@code cond} holds; row 1
 *       always starts a group. Keyed by that row: {@code <seed>#pool:<Name>#<row>}, counted from 1
 *       — the seed a per-row pool would use for the group's first row.
 * </ul>
 *
 * <p>Why no pass over the run first: the group of row r under {@code renew=} is found by walking
 * back from r to the row that started it. Walking forward, which every engine does, that is one
 * evaluation of the condition per row, because the previous row's answer is kept. A {@code --jobs}
 * worker starting in the middle of a group walks back once to find where the group began. The
 * groups are the same as a pass that stored every boundary would find, without the pass and
 * without the list.
 */
final class GroupPools {

  private GroupPools() {}

  /**
   * The group a row is in: the seed its table is drawn from, and the row its members read.
   *
   * <p>{@code date} is the one a member measures from under {@code per=}, when one does: two
   * branches of the key may print one text for two dates ({@code DD/MM/YYYY} and {@code
   * MM/DD/YYYY}), and each row measures from its own.
   */
  private record Group(String seed, int readRow, Long date) {

    /** Whether both rows read one table. */
    boolean sameAs(Group other) {
      return other != null && seed.equals(other.seed()) && Objects.equals(date, other.date());
    }
  }

  /** One group's table, kept whole with the group it was built for. */
  private record Built(Group group, Pool.Table table) {}

  /** The last row's date under {@code per=}, which every field of the row asks about. */
  private record Dated(int row, Long date) {}

  /** The row a {@code renew=} walk last answered, and the row its group started on. */
  private record Walked(int row, int start) {}

  /**
   * Row by row access to a group pool, shared by the in-memory engine, which asks for every row in
   * order, and the streaming one, which asks as rows are read.
   *
   * <p>The row's columns are read through {@code valueAt}, as the per-row access reads them: only
   * those declared above the pool. The last group's table is kept, so the rows of one group build
   * it once. Both caches hold one immutable record each, so a reader on another thread sees a
   * whole answer or recomputes it.
   */
  static final class Access {
    private final Config.RowPoolSpec spec;
    private final Config.GroupLifetime lifetime;
    private final RowPool.Count count;
    private final List<String> above;
    private final BiFunction<String, Integer, String> valueAt;
    private final BiFunction<String, Integer, Long> instantAt;
    private final Predicate<String> keepsInstants;
    private final BiFunction<String, Integer, List<String>> itemsAt;
    private final IntPredicate condition;
    private final Config config;
    private final DataPacks packs;
    private final long nowMillis;
    private final Path baseDir;
    private final Map<String, Pool.Table> pools;
    private final int maxMembers;
    private final List<String> fields;
    private final Set<String> listFields;
    private final Instants.OfRowPool dates;
    private final Pool.Table empty;
    private volatile Walked walked = new Walked(-1, 0);
    private volatile Built last;
    private volatile Dated dated = new Dated(-1, null);

    /**
     * @param above the row's columns declared above the pool, builtins left out; a {@code
     *     per="Day"} pool's members read Day alone, whatever is passed here
     * @param condition the {@code renew=} condition on a row; never asked of row 0, which always
     *     starts a group, nor for a {@code per=} pool
     */
    Access(
        Config.RowPoolSpec spec,
        List<Config.SequenceSpec> specs,
        List<String> above,
        BiFunction<String, Integer, String> valueAt,
        BiFunction<String, Integer, Long> instantAt,
        Predicate<String> keepsInstants,
        BiFunction<String, Integer, List<String>> itemsAt,
        IntPredicate condition,
        Config config,
        DataPacks packs,
        long nowMillis,
        Path baseDir,
        Map<String, Pool.Table> pools) {
      this.spec = spec;
      this.lifetime = spec.lifetime();
      this.count = RowPool.parseCount(spec.count());
      // A per-Day pool's members see the day and nothing else of the row: the rows of the group
      // differ in every other column, and the table is the group's, not one row's. That includes
      // what the day drew and the time it does not print.
      // Under renew= they see the whole row the group started on.
      this.above =
          lifetime instanceof Config.GroupLifetime.Per per ? List.of(per.column()) : above;
      this.valueAt = valueAt;
      this.instantAt = instantAt;
      this.keepsInstants = keepsInstants;
      this.itemsAt = itemsAt;
      this.condition = condition;
      this.config = config;
      this.packs = packs;
      this.nowMillis = nowMillis;
      this.baseDir = baseDir;
      this.pools = pools;
      this.maxMembers = RowPool.maxMembers(spec, specs);
      this.fields = RowPool.fields(spec, pools);
      this.listFields = RowPool.listFields(spec, pools);
      this.dates = Instants.OfRowPool.of(spec, config);
      this.empty = new Pool.Table(spec.name(), 0, List.of(), Map.of());
    }

    /** The most members any group can have — the stride of {@code _item_id} over the pool. */
    int maxMembers() {
      return maxMembers;
    }

    /** The fields the row reads, {@code G.<field>}, known before any table is built. */
    List<String> fields() {
      return fields;
    }

    /** The fields that can hold a list on one member. */
    Set<String> listFields() {
      return listFields;
    }

    /** The fields a row measures a date from, through a reference to this pool. */
    Set<String> measured() {
      return dates.kept();
    }

    private boolean holds(int row) {
      return row == 0 || condition.test(row);
    }

    /**
     * The row {@code row}'s group started on under {@code renew=}: the row before's answer when
     * the walk goes forward, a walk back to the last row where the condition holds otherwise.
     */
    private int startOf(int row) {
      Walked seen = walked;
      if (row == seen.row()) {
        return seen.start();
      }
      int start;
      if (row == seen.row() + 1) {
        start = holds(row) ? row : seen.start();
      } else {
        start = row;
        while (!holds(start)) {
          start--;
        }
      }
      walked = new Walked(row, start);
      return start;
    }

    /** The row's group, or {@code null} when a blank key leaves it in none. */
    private Group groupAt(int row) {
      if (lifetime instanceof Config.GroupLifetime.Per per) {
        String value = valueAt.apply(per.column(), row);
        if (value == null || value.isEmpty()) {
          return null;
        }
        // The members read the day, which every row of the group holds alike.
        return new Group(
            RowPool.groupSeed(config.seed(), spec.name(), value),
            row,
            printedDate(per.column(), row, value));
      }
      int start = startOf(row);
      return new Group(RowPool.seed(config.seed(), spec.name(), start), start, null);
    }

    /**
     * The date a member measures from: the one the row's Day prints, and nothing it does not.
     *
     * <p>The rows of a day share a table because they print the same Day, and each may have drawn
     * a time of its own that the cell does not show.
     */
    private Long printedDate(String column, int row, String text) {
      if (!dates.read().contains(column) || !keepsInstants.test(column)) {
        return null;
      }
      Dated seen = dated;
      if (seen.row() == row) {
        return seen.date();
      }
      Long drawn = instantAt.apply(column, row);
      Long date =
          drawn == null || drawn == DateOffset.NO_DATE ? drawn : KeptDate.asPrinted(drawn);
      if (date == null && drawn != null) {
        throw new RowPool.Error(
            "pool \""
                + spec.name()
                + "\" on row "
                + (row + 1)
                + ": \""
                + text
                + "\" in column \""
                + column
                + "\" does not print a whole date, and every row that prints the same "
                + column
                + " shares this table. Print the year in four digits, the month and the day: "
                + "format=\"YYYY-MM-DD\".");
      }
      dated = new Dated(row, date);
      return date;
    }

    /** How many members the group gets — the per-row rule, read on the group's first row. */
    private int sizeOf(Group group) {
      if (count instanceof RowPool.Range range) {
        return range.lo()
            + Seekable.nextInt(group.seed(), "pool-size", 0, range.hi() - range.lo() + 1);
      }
      // A column count is refused with per= (TDC318), so the group here starts on a row.
      int row = lifetime instanceof Config.GroupLifetime.Renew ? group.readRow() : 0;
      return RowPool.size(
          spec.name(), count, config.seed(), row, name -> valueAt.apply(name, row));
    }

    /** The table of the row's group; an empty one for a row in no group. */
    Pool.Table tableAt(int row) {
      Group group = groupAt(row);
      if (group == null) {
        return empty;
      }
      Built seen = last;
      if (seen != null && group.sameAs(seen.group())) {
        return seen.table();
      }
      int size = sizeOf(group);
      int readRow = group.readRow();
      BiFunction<String, Integer, Long> seenDate =
          lifetime instanceof Config.GroupLifetime.Per ? (name, at) -> group.date() : instantAt;
      Pool.Table table;
      try {
        table =
            MemoryEngine.buildPoolTable(
                spec.withMembers(size),
                size,
                group.seed(),
                config,
                packs,
                nowMillis,
                baseDir,
                pools,
                dates.kept(),
                RowPools.rowSeen(
                    above, dates, valueAt, keepsInstants, seenDate, itemsAt, readRow, maxMembers));
      } catch (Pool.UniqError e) {
        throw new RowPool.Error(
            "pool \"" + spec.name() + "\" on row " + (readRow + 1) + ": " + e.getMessage());
      }
      last = new Built(group, table);
      return table;
    }

    /**
     * True on a row whose group differs from the row before it's, and on row 1 with a group.
     *
     * <p>Under {@code renew=} asked of the row itself, not by comparing two groups: that would
     * walk back to the previous row's group start and spoil the forward walk {@link #startOf}
     * keeps.
     */
    boolean renewedAt(int row) {
      if (lifetime instanceof Config.GroupLifetime.Per) {
        Group before = row == 0 ? null : groupAt(row - 1);
        Group group = groupAt(row);
        return group != null && !group.sameAs(before);
      }
      return holds(row);
    }
  }

  /** The member a row took: the table it came from, and its place there. */
  record Member(Pool.Table table, int index) {

    /** One field of the member; blank for a field it has no value in. */
    String field(String name) {
      List<String> column = table.columns().get(name);
      return column != null && index < column.size() ? column.get(index) : "";
    }

    /** The member's elements in a field that can hold a list; none in any other. */
    List<String> items(String name) {
      List<String> items = table.items(name, index);
      return items == null ? List.of() : items;
    }

    /** The date one field was printed from; null when none is known. */
    Long instant(String name) {
      return table.instant(name, index);
    }
  }

  /** The candidates a filter leaves over one table, built once for that table. */
  private record Picker(Pool.Table table, IntFunction<List<Integer>> candidates) {}

  /** The last row's member, kept because a row reads every field of the same member. */
  private record Picked(int row, Member member) {}

  /**
   * A reference to a group pool: row {@code i} takes one member of ITS GROUP's table.
   *
   * <p>The pick is the ordinary one — {@code filter=} and all — over the table the row's group
   * has, so a patient seen on Monday gets one of Monday's doctors. {@code candidatesFor} builds a
   * table's candidate function once (a filter's buckets are the table's); this keeps the last
   * table's. A row with no group, or a group with no members, gets {@code null}: it reads blank.
   */
  static IntFunction<Member> members(
      IntFunction<Pool.Table> tableAt,
      String refName,
      String seed,
      Function<Pool.Table, IntFunction<List<Integer>>> candidatesFor) {
    AtomicReference<Picker> pickers = new AtomicReference<>();
    AtomicReference<Picked> picks = new AtomicReference<>();
    return row -> {
      Picked seen = picks.get();
      if (seen != null && seen.row() == row) {
        return seen.member();
      }
      Pool.Table table = tableAt.apply(row);
      Member member = null;
      if (table.count() > 0) {
        Picker picker = pickers.get();
        if (picker == null || picker.table() != table) {
          picker = new Picker(table, candidatesFor.apply(table));
          pickers.set(picker);
        }
        List<Integer> candidates = picker.candidates().apply(row);
        int slot = Seekable.nextInt(seed, Pool.refStream(refName), row, candidates.size());
        member = new Member(table, slot < candidates.size() ? candidates.get(slot) : 0);
      }
      picks.set(new Picked(row, member));
      return member;
    };
  }
}
