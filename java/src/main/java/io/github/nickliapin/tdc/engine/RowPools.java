package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.packs.DataPacks;
import io.github.nickliapin.tdc.sequence.Pool;
import io.github.nickliapin.tdc.sequence.RowPool;
import java.nio.file.Path;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.BiFunction;
import java.util.function.IntFunction;
import java.util.function.Predicate;

/**
 * A {@code <pool per="row">} as a row reads it — shared by the in-memory engine, which builds every
 * row's table up front, and the streaming one, which builds a row's table when that row is read.
 *
 * <p>Both go through {@link Access}, so the two cannot disagree about what a row's members are:
 * the same seed, the same size, the same columns of the row handed to the members.
 */
final class RowPools {

  private RowPools() {}

  /**
   * What an {@code each} over a per-row pool walks: this row's table, and the stride of its keys.
   *
   * <p>A row's keys get a block of {@code maxMembers}, so {@code _item_id} stays unique over the
   * run however many members each row drew — gaps where a row drew fewer, exactly as a list's lane
   * does.
   *
   * <p>{@code fields} are what the row reads it by, {@code Lines.<field>}, known before any table is
   * built. {@code group} marks a pool shared by a group of rows (GroupPools): such a pool has one
   * table for every row of the group, so a {@code <gen type="pool">} may draw one member from it;
   * a per-row pool's table is the row's own list, with no single member to take. {@code
   * listFields} are the fields that can hold a list on ONE member; every field is a list over all
   * of them. {@code measured} are the fields some date offset measures from, through a reference to
   * a group pool.
   */
  record Walk(
      IntFunction<Pool.Table> tableAt,
      int maxMembers,
      List<String> fields,
      Set<String> listFields,
      Set<String> measured,
      boolean group) {}

  /**
   * The row a pool's members read, one value for each column of {@code above}: the names a config
   * can write, and beside them what a column DREW, which is what a member's {@code parent=} asks
   * about. A list keeps its elements, so a member that counts them counts the row's list and not
   * one piece of text.
   */
  static MemoryEngine.Outer rowSeen(
      List<String> above,
      Instants.OfRowPool dates,
      BiFunction<String, Integer, String> valueAt,
      Predicate<String> keepsInstants,
      BiFunction<String, Integer, Long> instantAt,
      BiFunction<String, Integer, List<String>> itemsAt,
      int row,
      int mostMembers) {
    Map<String, String> values = new LinkedHashMap<>();
    Map<String, Long> instants = new HashMap<>();
    Map<String, List<String>> lists = new HashMap<>();
    for (String name : above) {
      String value = valueAt.apply(name, row);
      // What a column drew is kept only until the group the column stands in moves its values;
      // from then on the cell itself is what a member asks about.
      if (value == null && DrawnValues.isInternal(name)) {
        continue;
      }
      values.put(name, value);
      // Asked only for a column some member measures from: a streaming one draws its row again.
      if (dates.read().contains(name) && keepsInstants.test(name)) {
        instants.put(name, instantAt.apply(name, row));
      }
      List<String> items = itemsAt.apply(name, row);
      if (items != null) {
        lists.put(name, items);
      }
    }
    return new MemoryEngine.Outer(values, instants, lists, mostMembers);
  }

  /** One row's table, kept whole so a reader never sees one row's number beside another's table. */
  private record Built(int row, Pool.Table table) {}

  /**
   * Row by row access to a per-row pool.
   *
   * <p>The row's own columns are read through {@code valueAt} — only those already declared when
   * the pool was reached, so a column below can read the pool and the pool can never read it back.
   * The last row's table is kept: a row reads its pool's fields several times, and building it
   * once is the difference between one build per row and one per read.
   */
  static final class Access {
    private final Config.RowPoolSpec spec;
    private final RowPool.Count count;
    private final List<String> above;
    private final BiFunction<String, Integer, String> valueAt;
    private final BiFunction<String, Integer, Long> instantAt;
    private final Predicate<String> keepsInstants;
    private final BiFunction<String, Integer, List<String>> itemsAt;
    private final Config config;
    private final DataPacks packs;
    private final long nowMillis;
    private final Path baseDir;
    private final Map<String, Pool.Table> pools;
    private final int maxMembers;
    private final List<String> fields;
    private final Set<String> listFields;
    private final Instants.OfRowPool dates;
    private volatile Built last;

    /**
     * @param above the row's columns declared above the pool, builtins left out: a member has its
     *     own, and {@code _count} inside the pool is the member's place
     * @param keepsInstants which of them carry the instant a date was generated at, so a member
     *     measuring from the row's date measures from the value and not from how it was printed
     * @param itemsAt the elements of a list column of the row; null for any other column
     */
    Access(
        Config.RowPoolSpec spec,
        List<Config.SequenceSpec> specs,
        List<String> above,
        BiFunction<String, Integer, String> valueAt,
        BiFunction<String, Integer, Long> instantAt,
        Predicate<String> keepsInstants,
        BiFunction<String, Integer, List<String>> itemsAt,
        Config config,
        DataPacks packs,
        long nowMillis,
        Path baseDir,
        Map<String, Pool.Table> pools) {
      this.spec = spec;
      this.count = RowPool.parseCount(spec.count());
      this.above = List.copyOf(above);
      this.valueAt = valueAt;
      this.instantAt = instantAt;
      this.keepsInstants = keepsInstants;
      this.itemsAt = itemsAt;
      this.config = config;
      this.packs = packs;
      this.nowMillis = nowMillis;
      this.baseDir = baseDir;
      this.pools = pools;
      this.maxMembers = RowPool.maxMembers(spec, specs);
      this.fields = RowPool.fields(spec, pools);
      this.listFields = RowPool.listFields(spec, pools);
      this.dates = Instants.OfRowPool.of(spec, config);
    }

    /** The most members any row can have — the stride of {@code _item_id} over the pool. */
    int maxMembers() {
      return maxMembers;
    }

    /** The fields the row reads, {@code Lines.<field>}, known before any row is built. */
    List<String> fields() {
      return fields;
    }

    /** The fields that can hold a list on one member. */
    Set<String> listFields() {
      return listFields;
    }

    /** The fields a row measures a date from. */
    Set<String> measured() {
      return dates.kept();
    }

    Pool.Table tableAt(int row) {
      Built seen = last;
      if (seen != null && seen.row() == row) {
        return seen.table();
      }
      int size = RowPool.size(spec.name(), count, config.seed(), row, name -> valueAt.apply(name, row));
      Pool.Table table;
      try {
        table =
            MemoryEngine.buildPoolTable(
                spec.withMembers(size),
                size,
                RowPool.seed(config.seed(), spec.name(), row),
                config,
                packs,
                nowMillis,
                baseDir,
                pools,
                dates.kept(),
                rowSeen(
                    above, dates, valueAt, keepsInstants, instantAt, itemsAt, row, maxMembers));
      } catch (Pool.UniqError e) {
        throw new RowPool.Error(
            "pool \"" + spec.name() + "\" on row " + (row + 1) + ": " + e.getMessage());
      }
      last = new Built(row, table);
      return table;
    }
  }
}
