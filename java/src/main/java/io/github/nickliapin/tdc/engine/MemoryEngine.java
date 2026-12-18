package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.expr.MatchKey;
import io.github.nickliapin.tdc.compute.Compute;
import io.github.nickliapin.tdc.date.DateGen;
import io.github.nickliapin.tdc.distribution.Deck;
import io.github.nickliapin.tdc.expr.Evaluate;
import io.github.nickliapin.tdc.format.Interpolate;
import io.github.nickliapin.tdc.format.Mask;
import io.github.nickliapin.tdc.format.Transforms;
import io.github.nickliapin.tdc.generators.DateOffset;
import io.github.nickliapin.tdc.generators.AdvancedRegexGen;
import io.github.nickliapin.tdc.generators.Counter;
import io.github.nickliapin.tdc.generators.FileGen;
import io.github.nickliapin.tdc.generators.Formula;
import io.github.nickliapin.tdc.generators.Quantile;
import io.github.nickliapin.tdc.generators.HttpColumn;
import io.github.nickliapin.tdc.generators.Accumulate;
import io.github.nickliapin.tdc.generators.Stat;
import io.github.nickliapin.tdc.generators.Imperfections;
import io.github.nickliapin.tdc.generators.NumberGen;
import io.github.nickliapin.tdc.generators.Repeat;
import io.github.nickliapin.tdc.generators.RegexGen;
import io.github.nickliapin.tdc.generators.SymbolGen;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.packs.DataPacks;
import io.github.nickliapin.tdc.pattern.PatternGen;
import io.github.nickliapin.tdc.parser.ConfigBuilder;
import io.github.nickliapin.tdc.parser.generated.TDCParser;
import io.github.nickliapin.tdc.sequence.Assertions;
import io.github.nickliapin.tdc.sequence.Pool;
import io.github.nickliapin.tdc.prng.Permute;
import io.github.nickliapin.tdc.prng.Prng;
import io.github.nickliapin.tdc.prng.Seekable;
import io.github.nickliapin.tdc.sequence.Uniq;
import io.github.nickliapin.tdc.stats.DistParams;
import io.github.nickliapin.tdc.stats.Distribution;
import io.github.nickliapin.tdc.stats.Timeseries;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;

/**
 * The in-memory engine: materialize every column up front, then render row by row.
 *
 * <p>This is the engine the golden fixtures were captured from, so it is the one a port has to
 * match. The streaming engines compute a row from its index instead, and are a separate job.
 *
 * <p>The thing that decides whether output matches is not the algorithm but the <b>order the
 * shared generator is consumed in</b>. Columns are built in declaration order, each drawing
 * from one generator seeded once. Building them in a different order, or giving each its own
 * generator, produces perfectly valid data that matches nothing.
 */
public final class MemoryEngine {

  private MemoryEngine() {}

  /**
   * A finished run: the text, and the columns it was rendered from.
   *
   * <p>Both, because they answer different questions. A test that asserts on a field wants the
   * column; a file on disk wants the text. Generating them separately would take two runs of the
   * generator and could produce two different answers.
   */
  public record Rendered(String text, Map<String, String[]> columns, int count)
      implements RowSource {

    /** The value of one column on one row; {@code null} when that row has none. */
    @Override
    public String value(String column, int row) {
      String[] values = columns.get(column);
      return values == null ? null : values[row];
    }

    @Override
    public boolean has(String column) {
      return columns.containsKey(column);
    }

    @Override
    public List<String> items(String column, int row) {
      return itemsAt(columns, column, row);
    }

    /** Only the declared sequences, in declaration order — not the built-in {@code _count} row. */
    @Override
    public List<String> sequenceNames() {
      List<String> out = new ArrayList<>();
      for (String name : columns.keySet()) {
        if (!name.startsWith("_")) {
          out.add(name);
        }
      }
      return out;
    }
  }

  public static String render(Config config, DataPacks packs, long nowMillis) {
    return build(config, packs, nowMillis, null).text();
  }

  /**
   * @param baseDir the folder a {@code src=} path is relative to — the config file's own folder,
   *     so a config means the file next to itself rather than the one next to whatever directory
   *     the program was started from.
   */
  public static Rendered build(Config config, DataPacks packs, long nowMillis, Path baseDir) {
    return build(config, packs, nowMillis, baseDir, null);
  }

  /** The same, reporting what it is doing as it goes. */
  public static Rendered build(
      Config config, DataPacks packs, long nowMillis, Path baseDir, Progress onProgress) {
    int count = config.count();
    Map<String, Pool.Table> tables = buildPoolTables(config, packs, nowMillis, baseDir);
    Map<String, String[]> columns =
        buildColumns(config, count, packs, nowMillis, baseDir, tables);

    // A service's answers marked uniq="true" are checked first, for the same reason.
    for (String name : HttpUniq.sequences(config)) {
      String[] column = columns.get(name);
      if (column != null) {
        HttpUniq.check(name, row -> row < column.length ? column[row] : null, count);
      }
    }
    // The run is finished; now the config gets to check its own output — before a single line is
    // written, because a file that exists is a file someone will use.
    Assertions.check(
        config,
        (name, row) -> {
          String[] column = columns.get(name);
          return column == null || row >= column.length ? null : column[row];
        },
        columns::containsKey);

    Map<String, Repeat.Spec> eachInfo = eachInfo(config);
    Config.Fixtures fx = config.fixtures();
    StringBuilder out = new StringBuilder();
    emit(out, fx.before(), columns, 0, config.inject(), eachInfo, tables);

    // About one report per half-percent: cheap enough to leave on always.
    int reportEvery = Math.max(1, count / 200);
    for (int row = 0; row < count; row++) {
      if (onProgress != null && row % reportEvery == 0) {
        onProgress.report("render", row, count);
      }
      // Before the row is written, not after: a row that fails its own config's claim should
      // not reach the file when the engine can still help it.
      Assertions.checkRow(
          config,
          (name, at) -> {
            String[] column = columns.get(name);
            return column == null || at >= column.length ? null : column[at];
          },
          columns::containsKey,
          row);
      emit(out, fx.beforeBlock(), columns, row, config.inject(), eachInfo, tables);

      // Drop the suppressed lines first. A delimiter belongs between the lines that survive,
      // so deciding that up front is what keeps a separator off the last one standing.
      List<Config.Line> active = new ArrayList<>();
      for (Config.Line line : config.block()) {
        // An each= line asks its if= of every element instead, with the element in scope, and a
        // <group> decides its own if= as a whole.
        if (line.ifExpr() == null
            || line.each() != null
            || line.isGroup()
            || condition(line.ifExpr(), columns, row)) {
          active.add(line);
        }
      }
      // The OUTPUT lines, not the <line> ELEMENTS. One `<line each="Items">` produces as many
      // output lines as the list has elements, and the three per-line fixtures are documented as
      // wrapping "the lines of a record" — so they have to see what the reader sees. They used to
      // see the elements, and <delimiter_line> between the repetitions of an each= line therefore
      // did nothing at all: no comma between the members of an array, in silence.
      List<String> emitted = new ArrayList<>();
      for (Config.Line line : active) {
        emitted.addAll(renderLine(line, columns, row, config.inject(), eachInfo, tables));
      }
      for (int i = 0; i < emitted.size(); i++) {
        emit(out, fx.beforeLine(), columns, row, config.inject(), eachInfo, tables);
        out.append(emitted.get(i));
        emit(out, fx.afterLine(), columns, row, config.inject(), eachInfo, tables);
        if (i < emitted.size() - 1) {
          emit(out, fx.delimiterLine(), columns, row, config.inject(), eachInfo, tables);
        }
      }

      emit(out, fx.afterBlock(), columns, row, config.inject(), eachInfo, tables);
      if (row < count - 1) {
        emit(out, fx.delimiterBlock(), columns, row, config.inject(), eachInfo, tables);
      }
    }

    emit(out, fx.after(), columns, count - 1, config.inject(), eachInfo, tables);
    // Said at the end as well as along the way: a phase a watcher sees CLOSE is a phase it can
    // tell from a stall. The sweep above reports every half-percent and so stops short.
    if (onProgress != null) {
      onProgress.report("render", count, count);
    }
    return new Rendered(out.toString(), columns, count);
  }

  private static void emit(
      StringBuilder out,
      List<Config.Line> lines,
      Map<String, String[]> columns,
      int row,
      String inject,
      Map<String, Repeat.Spec> eachInfo,
      Map<String, Pool.Table> pools) {
    for (Config.Line line : lines) {
      // Its if= is read on the row the fixture stands beside: it used to be ignored in all five,
      // so a header the config said to leave out was printed anyway.
      if (!line.isGroup()
          && line.each() == null
          && line.ifExpr() != null
          && !condition(line.ifExpr(), columns, row)) {
        continue;
      }
      // A fixture line is one output line, and renderLine hands back the LINES.
      for (String text : renderLine(line, columns, row, inject, eachInfo, pools)) {
        out.append(text);
      }
    }
  }

  /**
   * The repeating sequences, indexed by name.
   *
   * <p>A name that is not here is not a list, so {@code each=} on it walks nothing.
   */
  private static Map<String, Repeat.Spec> eachInfo(Config config) {
    Map<String, Repeat.Spec> out = new LinkedHashMap<>();
    for (Config.SequenceSpec spec : config.sequences()) {
      if (spec.gen() == null) {
        continue;
      }
      Repeat.Spec repeat = Repeat.parse(spec.gen().attrs());
      if (repeat != null) {
        out.put(spec.name(), repeat);
      }
    }
    return out;
  }

  /**
   * Materialize every column.
   *
   * <p>A value of {@code null} means "this row is outside the column's parent filter", which
   * renders as empty rather than as a neighbour's value shifted up.
   */
  /**
   * Compute every {@code <pool>} declared in the config, once, before any row exists.
   *
   * <p>A pool is built by the ORDINARY column machinery with {@code count} set to the member count
   * instead of the row count — which is the whole reason a {@code <uniq>}, a {@code <mix>}, an
   * {@code if=} or a {@code parent=} inside a pool behaves exactly as it does outside one, with
   * nothing here to make it so.
   */
  /**
   * Publish a running total.
   *
   * <p>Reads its source out of the columns rather than drawing anything: a running total consumes
   * no randomness at all, which is why adding one leaves every other column exactly where it was.
   */
  private static void runningColumn(
      Config.SequenceSpec spec, Map<String, String[]> columns, int count) {
    Map<String, String> attrs = spec.gen().attrs();
    String of = attrs.getOrDefault("of", "").trim();
    String op = Accumulate.read(attrs);
    String[] source = columns.get(of);
    if (op == null || source == null) {
      return; // the validator reports both
    }
    String resetName = attrs.getOrDefault("reset", "").trim();
    String[] resetAt = resetName.isEmpty() ? null : columns.get(resetName);
    String base = attrs.getOrDefault("base", "").trim();
    String[] values = java.util.Arrays.copyOf(source, Math.min(count, source.length));
    columns.put(spec.name(), Accumulate.applyColumn(values, op, base.isEmpty() ? null : base, resetAt));
  }

  /**
   * Publish a statistic over the whole run: ONE value, on every row.
   *
   * <p>Reads its source out of the columns rather than drawing anything, exactly as a running
   * total does — which is why adding one leaves every other column where it was.
   */
  /**
   * {@code <gen type="formula">} — arithmetic over the columns beside it.
   *
   * <p>Resolved here for the same reason {@code running} and {@code stat} are: it reads columns
   * that already exist, so every name in {@code expr=} has to be declared above. Unlike them it
   * needs only its OWN row, which is why it also streams — unless it calls {@code prev()}, and
   * then {@code sequential} hands it the row before.
   */
  private static void formulaColumn(
      Config.SequenceSpec spec,
      Map<String, String[]> columns,
      int count,
      boolean sequential,
      boolean[] mask) {
    Map<String, String> attrs = spec.gen().attrs();
    String source = Formula.expressionOf(attrs);
    Integer decimals = Formula.decimalsOf(attrs);
    String[] values = new String[count];
    for (int row = 0; row < count; row++) {
      // `parent=`: a row the parent did not pick stays empty, as in any other column. It used to
      // be skipped here, so the formula came out on every row.
      if (row < mask.length && !mask[row]) {
        values[row] = null;
        continue;
      }
      final int here = row;
      // The previous row, and only under the mode that promises there IS one. The column's own
      // earlier cells live in `values` — they are not in `columns` until the loop ends — so its
      // own past is read from there and every other column from the map.
      java.util.function.Function<String, String> previousAt =
          !sequential
              ? null
              : name -> {
                if (here == 0) {
                  return null; // no earlier row: prev() falls back to its initial value
                }
                if (name.equals(spec.name())) {
                  return values[here - 1];
                }
                String[] column = columns.get(name);
                return column != null && here - 1 < column.length ? column[here - 1] : null;
              };
      values[row] =
          Formula.valueAtRow(
              source,
              decimals,
              here,
              columns::containsKey,
              name -> {
                String[] column = columns.get(name);
                return column != null && here < column.length ? column[here] : null;
              },
              previousAt,
              name -> itemsAt(columns, name, here));
    }
    columns.put(spec.name(), values);
  }

  private static void statColumn(
      Config.SequenceSpec spec, Map<String, String[]> columns, int count) {
    Map<String, String> attrs = spec.gen().attrs();
    String of = attrs.getOrDefault("of", "").trim();
    String op = Stat.read(attrs);
    String[] source = columns.get(of);
    if (op == null || source == null) {
      return; // the validator reports both
    }
    Integer decimals;
    try {
      decimals = Stat.parseDecimals(attrs);
    } catch (Stat.StatError e) {
      return; // a bad decimals= is a diagnostic, not a crash
    }
    String[] values = java.util.Arrays.copyOf(source, Math.min(count, source.length));
    Stat.refuseNonNumeric(spec.name(), of, op, values);
    String answer = Stat.statistic(values, op, decimals);
    String[] column = new String[count];
    java.util.Arrays.fill(column, answer);
    columns.put(spec.name(), column);
  }

  /**
   * The columns of one run, and what some of them know beyond their text.
   *
   * <p>A map of cells to everything that reads a cell, which is nearly everything. Two things ride
   * along because they are read in the same places the cells are: a list column's ELEMENTS — a
   * per-row pool's field keeps a member value holding a comma as one element, where splitting the
   * joined text would make two — and the per-row pools themselves, which an {@code each} walks.
   */
  static final class RunColumns extends LinkedHashMap<String, String[]> {
    private static final long serialVersionUID = 1L;

    /** Row {@code i}'s list, element by element, for a column that is a list. */
    final transient Map<String, java.util.function.IntFunction<List<String>>> items =
        new LinkedHashMap<>();

    /** Every per-row pool by name: the table each row built. */
    final transient Map<String, RowPools.Walk> rowPools = new LinkedHashMap<>();
  }

  /**
   * {@code name}'s elements on {@code row} when it is a list column — a {@code repeat=} sequence,
   * a per-row pool's field — and {@code null} for anything else. The list functions of an
   * expression read these; everything else reads the text.
   */
  static List<String> itemsAt(Map<String, String[]> columns, String name, int row) {
    if (!(columns instanceof RunColumns run)) {
      return null;
    }
    java.util.function.IntFunction<List<String>> items = run.items.get(name);
    return items == null ? null : items.apply(row);
  }

  /**
   * The pools an {@code each} may walk on {@code row}: this row's table of a per-row pool, with
   * its keys a block of the pool's most members per row, or a run-wide pool's one table.
   */
  private static Each.Pools poolsAt(
      Map<String, String[]> columns, Map<String, Pool.Table> tables, int row) {
    Map<String, RowPools.Walk> own =
        columns instanceof RunColumns run ? run.rowPools : Map.of();
    return new Each.Pools() {
      @Override
      public Pool.Table table(String name) {
        RowPools.Walk walk = own.get(name);
        return walk != null ? walk.tableAt().apply(row) : tables.get(name);
      }

      @Override
      public long keyBase(String name) {
        RowPools.Walk walk = own.get(name);
        return walk == null ? 0 : (long) row * walk.maxMembers();
      }
    };
  }

  /**
   * {@code <pool per="row">} on the in-memory engine: every row's table built in row order, and the
   * columns the row reads it by — {@code Lines.<field>} joined with a comma and holding its exact
   * elements beside the text, and {@code Lines._length}. A pool shared by a group of rows ({@code
   * per="Day"}, {@code renew=}) hands each row its group's table instead, and adds {@code
   * G._renewed}.
   */
  private static void registerRowPool(
      Config.RowPoolSpec pool,
      RunColumns columns,
      Map<String, Long[]> instants,
      int count,
      Config config,
      DataPacks packs,
      long nowMillis,
      Path baseDir,
      Map<String, Pool.Table> tables) {
    List<String> above = new ArrayList<>();
    for (String name : columns.keySet()) {
      if (!name.startsWith("_")) {
        above.add(name);
      }
    }
    java.util.function.BiFunction<String, Integer, String> valueAt =
        (name, row) -> {
          String[] column = columns.get(name);
          return column == null || row >= column.length ? null : column[row];
        };
    java.util.function.BiFunction<String, Integer, Long> instantAt =
        (name, row) -> {
          Long[] kept = instants.get(name);
          return kept == null || row >= kept.length ? null : kept[row];
        };
    Pool.Table[] built = new Pool.Table[count];
    String[] renewed = null;
    RowPools.Walk walk;
    if (pool.lifetime() != null) {
      // Shared by a group of rows: the same walk, each row handed its group's table. Rows of one
      // group share the table object, so this holds one table per run of a group.
      Config.GroupLifetime lifetime = pool.lifetime();
      GroupPools.Access access =
          new GroupPools.Access(
              pool,
              config.sequences(),
              above,
              valueAt,
              instantAt,
              instants::containsKey,
              row ->
                  lifetime instanceof Config.GroupLifetime.Renew renew
                      && condition(renew.expr(), columns, row),
              config,
              packs,
              nowMillis,
              baseDir,
              tables);
      renewed = new String[count];
      for (int row = 0; row < count; row++) {
        built[row] = access.tableAt(row);
        renewed[row] = String.valueOf(access.renewedAt(row));
      }
      walk = new RowPools.Walk(row -> built[row], access.maxMembers(), access.fields(), true);
    } else {
      RowPools.Access access =
          new RowPools.Access(
              pool,
              config.sequences(),
              above,
              valueAt,
              instantAt,
              instants::containsKey,
              config,
              packs,
              nowMillis,
              baseDir,
              tables);
      for (int row = 0; row < count; row++) {
        built[row] = access.tableAt(row);
      }
      walk = new RowPools.Walk(row -> built[row], access.maxMembers(), access.fields(), false);
    }
    columns.rowPools.put(pool.name(), walk);
    for (String field : walk.fields()) {
      String path = pool.name() + "." + field;
      String[] joined = new String[count];
      for (int row = 0; row < count; row++) {
        joined[row] = String.join(",", built[row].columns().getOrDefault(field, List.of()));
      }
      columns.put(path, joined);
      columns.items.put(path, row -> built[row].columns().getOrDefault(field, List.of()));
    }
    String[] lengths = new String[count];
    for (int row = 0; row < count; row++) {
      lengths[row] = String.valueOf(built[row].count());
    }
    columns.put(pool.name() + "._length", lengths);
    if (renewed != null) {
      columns.put(pool.name() + "._renewed", renewed);
    }
  }

  static Map<String, Pool.Table> buildPoolTables(
      Config config, DataPacks packs, long nowMillis, Path baseDir) {
    Map<String, Pool.Table> tables = new LinkedHashMap<>();
    for (Config.PoolSpec spec : config.pools()) {
      if (spec.name().isEmpty() || spec.count() < 1) {
        continue; // the validator already said so
      }
      // The pools already built — so a MEMBER can reference one, exactly as a row does.
      // Declaration order is the whole cycle check: a pool sees only the pools above it.
      tables.put(
          spec.name(),
          buildPoolTable(
              spec,
              spec.count(),
              Pool.poolSeed(config.seed(), spec.name()),
              config,
              packs,
              nowMillis,
              baseDir,
              tables,
              null));
    }
    return tables;
  }

  /**
   * The columns of the ROW a per-row pool is built inside: one value each, the row's own, and the
   * instant behind a date for the columns that keep one.
   *
   * <p>A member reads a name that is not one of its fields from here — the visit after the
   * patient's own admission. The validator has made sure none of them is also a field (TDC320).
   */
  record Outer(Map<String, String> values, Map<String, Long> instants) {}

  /**
   * One pool's table: {@code count} members built from {@code seed}.
   *
   * <p>Shared by the run-wide pools above and by a per-row pool, which calls it once per row with
   * that row's size, a seed keyed by the row and the row's own columns as {@code outer} — so the
   * two kinds of pool cannot drift apart in what a member may hold.
   */
  static Pool.Table buildPoolTable(
      Config.PoolSpec spec,
      int count,
      String seed,
      Config config,
      DataPacks packs,
      long nowMillis,
      Path baseDir,
      Map<String, Pool.Table> pools,
      Outer outer) {
    if (count < 1) {
      return new Pool.Table(spec.name(), 0, List.of(), Map.of());
    }
    Config inner =
        new Config(
            count,
            seed,
            config.locale(),
            config.inject(),
            config.regexMaxLength(),
            spec.sequences(),
            config.block(),
            config.fixtures(),
            config.mode(),
            config.engine(),
            spec.uniqGroups(),
            spec.distinctGroups());
    Map<String, String[]> built = buildColumns(inner, count, packs, nowMillis, baseDir, pools, outer);

    List<String> fields = new ArrayList<>();
    Map<String, List<String>> columns = new LinkedHashMap<>();
    for (Config.SequenceSpec member : spec.sequences()) {
      // A member that references another pool publishes ONLY `name.field` — a record has no
      // value of its own — which is why the dotted keys are matched here too.
      for (Map.Entry<String, String[]> entry : built.entrySet()) {
        if (!entry.getKey().equals(member.name())
            && !entry.getKey().startsWith(member.name() + ".")) {
          continue;
        }
        fields.add(entry.getKey());
        List<String> values = new ArrayList<>(entry.getValue().length);
        for (String v : entry.getValue()) {
          values.add(v == null ? "" : v);
        }
        columns.put(entry.getKey(), values);
      }
    }
    return new Pool.Table(spec.name(), count, fields, columns);
  }

  /**
   * Publish one member of a pool per row, under {@code Ref.field} for every field it has.
   *
   * <p>One pick per ROW, shared by every field: that is what makes the first name and the last
   * name in a row belong to the same doctor. Not one pick per field, which is exactly how
   * "Дмитрий Иванова" would get out.
   */
  /**
   * The members row {@code row} may draw from: all of them, or what a {@code filter=} leaves.
   *
   * <p>Its own method because three callers need the same answer — the reference itself, and a
   * config-level {@code <distinct>} or {@code <uniq>} deciding which member each of its
   * references may still take. The group draws again from what this returns MINUS what the row
   * has already given away, which is why the set matters and not just the pick.
   */
  private static List<Integer> refCandidates(
      String expression,
      String[] equality,
      Map<String, List<Integer>> buckets,
      String poolName,
      Pool.Table table,
      Map<String, String[]> columns,
      int row) {
    if (expression.isEmpty()) {
      List<Integer> all = new ArrayList<>(table.count());
      for (int m = 0; m < table.count(); m++) {
        all.add(m);
      }
      return all;
    }
    List<Integer> eligible;
    String detail;
    if (equality != null) {
      String[] driver = columns.get(equality[1]);
      String wanted = driver == null || driver[row] == null ? "" : driver[row];
      eligible = buckets.getOrDefault(MatchKey.of(wanted), List.of());
      detail = " (" + equality[1] + "=\"" + wanted + "\")";
    } else {
      eligible = new ArrayList<>();
      Map<String, String> read = new java.util.LinkedHashMap<>();
      for (int m = 0; m < table.count(); m++) {
        if (Evaluate.asCondition(expression, new MemberScope(columns, table, m, row, read))) {
          eligible.add(m);
        }
      }
      detail = Pool.rowValuesDetail(read);
    }
    if (eligible.isEmpty()) {
      throw new IllegalStateException(Pool.noCandidateMessage(poolName, expression, row, detail));
    }
    return eligible;
  }

  /**
   * Draw one of {@code candidates} for {@code row}, on the reference's own stream.
   *
   * <p>Attempt 0 is the plain stream, so a reference in no group produces exactly what it always
   * did. A repair draw is a NEW stream named for the attempt. Both names are part of the
   * cross-language contract.
   */
  private static int drawMember(
      String seed, String refName, List<Integer> candidates, int row, int attempt) {
    String stream =
        attempt == 0 ? Pool.refStream(refName) : Pool.refStream(refName) + "#ed" + attempt;
    int slot = Seekable.nextInt(seed, stream, row, candidates.size());
    return slot < candidates.size() ? candidates.get(slot) : 0;
  }

  /** What one reference in a group needs to answer for itself, gathered once. */
  private record GroupRef(
      String name,
      String pool,
      Pool.Table table,
      String expression,
      String[] equality,
      Map<String, List<Integer>> buckets,
      boolean[] mask) {}

  /** The references a config-level group holds, or nothing when it holds fewer than two. */
  private static List<GroupRef> groupRefs(
      List<String> group,
      Config config,
      Map<String, String[]> columns,
      int count,
      Map<String, Pool.Table> tables) {
    List<GroupRef> refs = new ArrayList<>();
    for (String name : group) {
      Config.SequenceSpec spec = null;
      for (Config.SequenceSpec s : config.sequences()) {
        if (name.equals(s.name())) {
          spec = s;
          break;
        }
      }
      if (spec == null || spec.gen() == null || !"pool".equals(spec.gen().type())) {
        continue;
      }
      String poolName = spec.gen().attr("value", "").trim();
      Pool.Table table = tables.get(poolName);
      if (table == null || table.count() < 1) {
        continue;
      }
      String expression = spec.gen().attr("filter", "").trim();
      String[] equality =
          expression.isEmpty()
              ? null
              : Pool.parseEqualityFilter(expression, table, columns::containsKey);
      Map<String, List<Integer>> buckets =
          equality == null ? null : Pool.bucketByField(table, equality[0]);
      refs.add(
          new GroupRef(
              name,
              poolName,
              table,
              expression,
              equality,
              buckets,
              parentMask(spec, columns, count)));
    }
    return refs.size() < 2 ? List.of() : refs;
  }

  /**
   * {@code <distinct>} around two or more references to the same pool.
   *
   * <p>A record has no value of its own to compare — {@code ${{Doctor}}} is not a string — so the
   * group keeps its promise by IDENTITY: no two of its references hand one row the same member.
   * Settled here, while the members are being picked, rather than on the finished columns: a
   * column declared after the group must read the repaired value, not the one about to collide.
   *
   * <p>A collision is not retried blindly. The candidate set is known, so the member is drawn
   * again from the candidates this row has not already given away.
   */
  private static Map<String, int[]> poolDistinctPicks(
      List<GroupRef> refs, Map<String, String[]> columns, int count, String seed) {
    Map<String, int[]> out = new java.util.LinkedHashMap<>();
    for (GroupRef r : refs) {
      int[] column = new int[count];
      java.util.Arrays.fill(column, -1);
      out.put(r.name(), column);
    }
    for (int row = 0; row < count; row++) {
      List<Integer> taken = new ArrayList<>();
      for (GroupRef r : refs) {
        // A row this reference does not cover prints nothing, so it takes nothing: counting it
        // would let an absent column narrow a present one.
        if (!r.mask()[row]) {
          continue;
        }
        List<Integer> candidates =
            refCandidates(
                r.expression(), r.equality(), r.buckets(), r.pool(), r.table(), columns, row);
        int pick = drawMember(seed, r.name(), candidates, row, 0);
        if (taken.contains(pick)) {
          List<Integer> free = new ArrayList<>();
          for (int m : candidates) {
            if (!taken.contains(m)) {
              free.add(m);
            }
          }
          if (free.isEmpty()) {
            throw new IllegalStateException(
                "<distinct> across sequences: row "
                    + row
                    + " has no member left for \""
                    + r.name()
                    + "\" — the sequences in this group have taken every candidate the pool "
                    + "offers. A group of "
                    + refs.size()
                    + " references needs "
                    + refs.size()
                    + " members to choose from.");
          }
          pick = drawMember(seed, r.name(), free, row, 1);
        }
        taken.add(pick);
        out.get(r.name())[row] = pick;
      }
    }
    return out;
  }

  /**
   * {@code <uniq>} around two or more references to the same pool.
   *
   * <p>One axis further out than {@code <distinct>}: no two ROWS take the same combination of
   * members. Kept by rearranging the sequence of picks rather than redrawing, so every reference
   * keeps its multiset — and the fields follow for free, because a field is a pure function of
   * the member.
   */
  private static Map<String, int[]> poolUniqPicks(
      List<GroupRef> refs, Map<String, String[]> columns, int count, String seed) {
    Map<String, int[]> plain = new java.util.LinkedHashMap<>();
    for (GroupRef r : refs) {
      int[] column = new int[count];
      java.util.Arrays.fill(column, -1);
      for (int row = 0; row < count; row++) {
        if (!r.mask()[row]) {
          continue;
        }
        List<Integer> candidates =
            refCandidates(
                r.expression(), r.equality(), r.buckets(), r.pool(), r.table(), columns, row);
        column[row] = drawMember(seed, r.name(), candidates, row, 0);
      }
      plain.put(r.name(), column);
    }

    // Only rows every reference covers carry a combination to keep unique.
    List<Integer> rows = new ArrayList<>();
    for (int row = 0; row < count; row++) {
      boolean all = true;
      for (GroupRef r : refs) {
        if (plain.get(r.name())[row] < 0) {
          all = false;
          break;
        }
      }
      if (all) {
        rows.add(row);
      }
    }
    if (rows.isEmpty()) {
      return plain;
    }

    List<List<String>> grid = new ArrayList<>();
    for (GroupRef r : refs) {
      List<String> column = new ArrayList<>(rows.size());
      for (int row : rows) {
        column.add(String.valueOf(plain.get(r.name())[row]));
      }
      grid.add(column);
    }
    Uniq.Arrangement arranged = Uniq.arrange(grid);
    if (arranged.distinct() < rows.size()) {
      StringBuilder label = new StringBuilder();
      for (GroupRef r : refs) {
        if (label.length() > 0) {
          label.append(" × ");
        }
        label.append(r.name());
      }
      throw new IllegalStateException(
          uniqGroupMessage(label.toString(), rows.size(), arranged.distinct()));
    }
    for (int m = 0; m < refs.size(); m++) {
      int[] column = plain.get(refs.get(m).name());
      for (int k = 0; k < rows.size(); k++) {
        column[rows.get(k)] = Integer.parseInt(arranged.columns().get(m).get(k));
      }
    }
    return plain;
  }

  private static void poolReference(
      Config.SequenceSpec spec,
      Map<String, String[]> columns,
      boolean[] mask,
      int count,
      Map<String, Pool.Table> tables,
      String seed,
      Config config,
      Map<String, int[]> groupPicks) {
    String poolName = spec.gen().attr("value", "").trim();
    RowPools.Walk lived = columns instanceof RunColumns run ? run.rowPools.get(poolName) : null;
    if (lived != null && lived.group()) {
      groupPoolReference(spec, columns, mask, count, lived, poolName, seed);
      return;
    }
    Pool.Table table = tables.get(poolName);
    if (table == null || table.count() < 1) {
      return; // unknown pool — the validator reports it
    }

    String expression = spec.gen().attr("filter", "").trim();
    String[] equality =
        expression.isEmpty()
            ? null
            : Pool.parseEqualityFilter(expression, table, columns::containsKey);
    Map<String, List<Integer>> buckets =
        equality == null ? null : Pool.bucketByField(table, equality[0]);

    // A `<distinct>` or `<uniq>` around this reference decides its picks, and decides them for
    // the whole group at once — a later member needs the ones before it, and a pick is not a
    // column anybody could read back.
    if (config != null && groupPicks != null && !groupPicks.containsKey(spec.name())) {
      for (int kind = 0; kind < 2; kind++) {
        List<List<String>> groups =
            kind == 0 ? config.envDistinctGroups() : config.envUniqGroups();
        for (List<String> group : groups) {
          if (!group.contains(spec.name())) {
            continue;
          }
          List<GroupRef> refs = groupRefs(group, config, columns, count, tables);
          if (refs.isEmpty()) {
            continue;
          }
          groupPicks.putAll(
              kind == 0
                  ? poolDistinctPicks(refs, columns, count, seed)
                  : poolUniqPicks(refs, columns, count, seed));
        }
      }
    }

    // A group settled this reference's picks; take them and draw nothing. `uniq="true"` — legal
    // only inside a pool — draws without replacement instead: no two members share a record.
    int[] settled =
        spec.uniq()
            ? Pool.distinctMembers(seed, spec.name(), poolName, table.count(), mask)
            : groupPicks == null ? null : groupPicks.get(spec.name());
    int[] members = settled != null ? settled : new int[count];
    for (int row = 0; settled == null && row < count; row++) {
      if (!mask[row]) {
        members[row] = -1;
        continue;
      }
      List<Integer> eligible =
          refCandidates(expression, equality, buckets, poolName, table, columns, row);
      members[row] = drawMember(seed, spec.name(), eligible, row, 0);
    }

    for (String field : table.fields()) {
      List<String> column = table.columns().getOrDefault(field, List.of());
      String[] values = new String[count];
      for (int row = 0; row < count; row++) {
        int m = members[row];
        values[row] = m < 0 ? null : (m < column.size() ? column.get(m) : "");
      }
      columns.put(spec.name() + "." + field, values);
    }
  }

  /**
   * A reference to a pool shared by a group of rows: each row takes one member of ITS GROUP's
   * table, by the ordinary pick — {@code filter=} and all — over that table, so a patient seen on
   * Monday gets one of Monday's doctors. A row with no group, or a group with no members, reads
   * blank. {@code uniq=} on such a reference is refused (TDC218), and so is a {@code <uniq>} or
   * {@code <distinct>} around it (TDC325), so neither has a say here.
   */
  private static void groupPoolReference(
      Config.SequenceSpec spec,
      Map<String, String[]> columns,
      boolean[] mask,
      int count,
      RowPools.Walk lived,
      String poolName,
      String seed) {
    String expression = spec.gen().attr("filter", "").trim();
    java.util.function.IntFunction<GroupPools.Member> memberAt =
        GroupPools.members(
            lived.tableAt(),
            spec.name(),
            seed,
            table -> {
              // A filter's buckets are the table's, so they are worked out once per group table.
              String[] equality =
                  expression.isEmpty()
                      ? null
                      : Pool.parseEqualityFilter(expression, table, columns::containsKey);
              Map<String, List<Integer>> buckets =
                  equality == null ? null : Pool.bucketByField(table, equality[0]);
              return row ->
                  refCandidates(expression, equality, buckets, poolName, table, columns, row);
            });
    GroupPools.Member[] members = new GroupPools.Member[count];
    for (int row = 0; row < count; row++) {
      members[row] = mask[row] ? memberAt.apply(row) : null;
    }
    for (String field : lived.fields()) {
      String[] values = new String[count];
      for (int row = 0; row < count; row++) {
        values[row] = members[row] == null ? null : members[row].field(field);
      }
      columns.put(spec.name() + "." + field, values);
    }
  }

  /**
   * A candidate member's fields first, then the row's columns.
   *
   * <p>A qualified {@code Pool.field} always means the member's field. A name that is both a field
   * and a column is refused by the validator, so this never has to guess.
   */
  private record MemberScope(
      Map<String, String[]> columns,
      Pool.Table table,
      int member,
      int row,
      /** The ROW columns the filter read, and what they held — see Pool.rowValuesDetail. */
      Map<String, String> read)
      implements Evaluate.Scope {

    @Override
    public boolean has(String name) {
      return field(name) != null || columns.containsKey(name);
    }

    @Override
    public String value(String name) {
      String found = field(name);
      if (found != null) {
        return found;
      }
      String[] column = columns.get(name);
      String value = column == null || column[row] == null ? "" : column[row];
      if (column != null) {
        read.put(name, value);
      }
      return value;
    }

    private String field(String name) {
      String prefix = table.name() + ".";
      String key = name.startsWith(prefix) ? name.substring(prefix.length()) : name;
      List<String> column = table.columns().get(key);
      if (column == null) {
        return null;
      }
      return member < column.size() ? column.get(member) : "";
    }
  }

  /**
   * The columns of a run. The pools come in already built — a run's own, which its {@code each=}
   * lines print as well, or the outer run's, which is how a POOL body is materialised so that one
   * of its members can draw from a pool declared above it.
   */
  private static RunColumns buildColumns(
      Config config,
      int count,
      DataPacks packs,
      long nowMillis,
      Path baseDir,
      Map<String, Pool.Table> prebuilt) {
    return buildColumns(config, count, packs, nowMillis, baseDir, prebuilt, null);
  }

  /** The same, for a per-row pool's members: {@code outer} is the row they are built inside. */
  private static RunColumns buildColumns(
      Config config,
      int count,
      DataPacks packs,
      long nowMillis,
      Path baseDir,
      Map<String, Pool.Table> prebuilt,
      Outer outer) {
    RunColumns columns = new RunColumns();
    // The run's http columns. A `type="http"` generator asks the session for its column and waits
    // for the batches it needs, right where the column is built — so a column declared below
    // reads the real answer, and its `in=` column is read back from these finished ones.
    HttpColumn.Session session =
        HttpColumn.Session.open(
            config.seed(),
            baseDir,
            count,
            (name, row) -> {
              String[] column = columns.get(name);
              return column != null && row < column.length ? column[row] : null;
            });
    try {
      return buildColumnsInto(columns, config, count, packs, nowMillis, baseDir, prebuilt, outer);
    } finally {
      session.close();
    }
  }

  private static RunColumns buildColumnsInto(
      RunColumns columns,
      Config config,
      int count,
      DataPacks packs,
      long nowMillis,
      Path baseDir,
      Map<String, Pool.Table> prebuilt,
      Outer outer) {
    // Before a single row exists: can the uniq groups cover `count` at all? The post-build check
    // asks the same question over the finished columns, which means reaching it costs the
    // allocation this refusal is meant to save.
    checkEnvUniqCapacity(config, count);

    // A config-level group over pool references settles every one of its members at once, the
    // first time any of them is reached: a later member needs the picks of the ones before it,
    // and a pick is not a column to read back.
    Map<String, int[]> poolGroupPicks = new LinkedHashMap<>();
    // The REAL value behind a date column's text, for the columns some offset measures from.
    //
    // A date cell holds a PRESENTATION: `02/03/2026` in an en locale, `03.02.2026` in a ru one,
    // `March 2` under format="MMMM D". Reading a date back out of that is guesswork at best and
    // impossible at worst — the last form has thrown the year away. So the column that produced
    // it keeps what it actually generated, and an offset measures from THAT. Only the columns
    // named by some `of=` are kept, so a config with no offset in it pays nothing.
    Map<String, Long[]> instants = new LinkedHashMap<>();
    // An offset inside a `<case>` or an `if=` branch counts too.
    Set<String> wantsInstant = BranchDerived.offsetSources(config);

    // Row links are shared across the whole render: two sequences naming one key must land on
    // the same rows, whichever sequence reaches it first.
    Map<String, RowLinkPlan> rowLinks = new LinkedHashMap<>();

    // Built-ins first. They are positional, consume no randomness, and are therefore
    // identical for a given count no matter what else the config does.
    String[] counts = new String[count];
    String[] first = new String[count];
    String[] last = new String[count];
    String[] total = new String[count];
    for (int i = 0; i < count; i++) {
      counts[i] = String.valueOf(i + 1);
      first[i] = i == 0 ? "true" : "false";
      last[i] = i == count - 1 ? "true" : "false";
      total[i] = String.valueOf(count);
    }
    columns.put("_count", counts);
    columns.put("_first", first);
    columns.put("_last", last);
    columns.put("_total", total);

    // A per-row pool's members are built inside a row: that row's columns stand beside the
    // builtins as constant columns over the members, dates with the instant they were drawn at.
    if (outer != null) {
      for (Map.Entry<String, String> entry : outer.values().entrySet()) {
        String[] spread = new String[count];
        Arrays.fill(spread, entry.getValue());
        columns.put(entry.getKey(), spread);
      }
      for (Map.Entry<String, Long> entry : outer.instants().entrySet()) {
        Long[] spread = new Long[count];
        Arrays.fill(spread, entry.getValue());
        instants.put(entry.getKey(), spread);
      }
    }
    // A `repeat=` column is a list to the list functions: its elements are its cell split on its
    // own separator, read when asked — every reader is declared below it, so the cell exists by
    // then, and a <uniq> that rearranges the column is read as it left it.
    for (Config.SequenceSpec spec : config.sequences()) {
      Repeat.Spec repeat =
          spec.gen() == null || "pool".equals(spec.gen().type())
              ? null
              : Repeat.parse(spec.gen().attrs());
      if (repeat != null) {
        String name = spec.name();
        columns.items.put(
            name,
            row -> {
              String[] column = columns.get(name);
              return Repeat.split(
                  column == null || row >= column.length ? null : column[row], repeat.separator());
            });
      }
    }

    Prng.Sfc32 prng = Prng.create(config.seed());

    // Pools first, and off a DERIVED seed. A pool must be invisible to every column it does not
    // feed: adding one leaves the ids, the ages and the names exactly where they were, so an old
    // snapshot still matches.
    Map<String, Pool.Table> tables =
        prebuilt != null ? prebuilt : buildPoolTables(config, packs, nowMillis, baseDir);

    // What each finished column's exact layout gave each row, by column name. A child that
    // filters on one of them is ordered by its RANK there, not by row order.
    Map<String, PerRow.ExactLayout> layouts = new LinkedHashMap<>();

    // Env-level groups are settled the moment their last member exists, not after the whole
    // table: a column declared below a group reads its members, and has to read the values the
    // group leaves behind. Settled after the loop, a <uniq> rearranged B under a pool lookup that
    // had already picked by the old B, and a formula of a <distinct> member kept the value the
    // group then repaired. Members sit together inside their group's tag and a column reads only
    // what is declared above it, so "after the last member" is early enough for every reader.
    // Both draw from keyed streams, so settling earlier moves no other column.
    PendingGroups groups = new PendingGroups(config);
    List<Config.SequenceSpec> specs = config.sequences();
    // A column that takes part in a uniq is dealt over the whole run: one window of n cards with
    // exact Hamilton quotas, so a group fills exactly where it would without the windows. Every
    // other column is dealt in windows and is the prefix of any longer run.
    Set<String> uniqMembers = new HashSet<>();
    for (List<String> group : config.envUniqGroups()) {
      uniqMembers.addAll(group);
    }
    for (int index = 0; index < specs.size(); index++) {
      groups.settle(index, config, columns, count, prng, packs, nowMillis, baseDir);
      Config.SequenceSpec spec = specs.get(index);
      boolean[] mask = parentMask(spec, columns, count);
      // In row order, and for a child each row's population index: its rank in the parent's deck,
      // which is what the streaming engine numbers the same cell by.
      PerRow.Ordered ordered = PerRow.orderedRows(spec.parent(), mask, layouts);
      List<Integer> rows = ordered.rows();
      boolean wholeRun = uniqMembers.contains(spec.name()) || (spec.uniq() && spec.isCompound());
      int applicable = rows.size();
      // A pool built again for every row, standing among the sequences: it reads the columns
      // above it and the ones below read it, by its fields.
      if (spec.isRowPool()) {
        registerRowPool(spec.rowPool(), columns, instants, count, config, packs, nowMillis, baseDir,
            tables);
        continue;
      }
      // A reference to a <pool>: this row gets one member, and every field of that member is
      // published under `Ref.field`. Resolved HERE, in declaration order, so a later
      // `<switch on="Doc.city">` finds the field already registered.
      if (spec.gen() != null && "pool".equals(spec.gen().type())) {
        poolReference(
            spec, columns, mask, count, tables, config.seed(), config, poolGroupPicks);
        continue;
      }

      // A running total down a column. Resolved HERE, in declaration order, so it reads a column
      // that already exists — which is also why `of=` must name a sequence declared above it.
      if (spec.gen() != null && "running".equals(spec.gen().type())) {
        runningColumn(spec, columns, count);
        continue;
      }
      // A statistic over the whole run. Resolved here for the same reason and by the same rule:
      // it reads a column that already exists, so `of=` has to name a sequence above it.
      // Arithmetic over the columns beside it. Resolved here for the same reason as the two
      // below: it reads columns that already exist, so every name in `expr=` has to be declared
      // above. Unlike them it needs only its OWN row, which is why it also streams.
      if (spec.gen() != null && "formula".equals(spec.gen().type())) {
        formulaColumn(
            spec,
            columns,
            count,
            config.mode() != null && "sequential".equals(config.mode().trim()),
            mask);
        continue;
      }
      if (spec.gen() != null && "stat".equals(spec.gen().type())) {
        statColumn(spec, columns, count);
        continue;
      }
      // A date measured from another date, for the same reason and by the same rule: it reads a
      // column that already exists.
      if (DateOffset.isOffset(spec.gen())) {
        String of = DateOffset.sourceOf(spec.gen().attrs());
        String[] offsetSource = columns.get(of);
        if (offsetSource != null) {
          DateOffset.Column built =
              DateOffset.build(
                  spec.name(),
                  spec.gen().attrs(),
                  offsetSource,
                  instants.get(of),
                  count,
                  config.seed(),
                  config.locale(),
                  wantsInstant.contains(spec.name()),
                  columns,
                  row -> row >= mask.length || mask[row]);
          // `parent=` blanks the rows its parent did not pick — AFTER the build. A ranged offset
          // draws each row from its own keyed stream, so the picked rows keep their dates.
          String[] kept = built.values();
          Long[] keptInstants = built.instants();
          for (int row = 0; row < count; row++) {
            if (row < mask.length && !mask[row]) {
              if (row < kept.length) {
                kept[row] = null;
              }
              if (keptInstants != null && row < keptInstants.length) {
                keptInstants[row] = null;
              }
            }
          }
          columns.put(spec.name(), kept);
          if (keptInstants != null) {
            instants.put(spec.name(), keptInstants);
          }
        }
        continue;
      }
      if (spec.isComposed()) {
        // The body in declaration order — one pass, because the order the gens draw in is part of
        // the contract and taking the named ones first would shift every column after this one.
        String[] composed = new String[applicable];
        Arrays.fill(composed, "");
        Map<String, List<String>> built = new LinkedHashMap<>();

        // `uniq="true"` on a composed value. A concatenation is unique exactly when the join is
        // injective — true when ONE part is drawn and the rest are constants, because appending a
        // constant cannot make two different draws collide. Two drawn parts is the variable-width
        // trap and the validator refuses it (TDC220), so this stays null there.
        List<Config.Item> drawnParts =
            spec.items().stream()
                .filter(i -> i.gen() != null && i.field() == null)
                .toList();
        Config.Item uniqPart = spec.uniq() && drawnParts.size() == 1 ? drawnParts.get(0) : null;

        // Unnamed parts are numbered among ALL parts, literals included, because that is how the
        // streaming engine numbers them.
        int unnamed = 0;

        for (Config.Item item : spec.items()) {
          if (item.constantName() != null) {
            // A constant costs no draw at all — that is the whole reason it exists rather than a
            // one-value generator.
            List<String> constant = new ArrayList<>();
            for (int i = 0; i < applicable; i++) {
              constant.add(item.text() == null ? "" : item.text());
            }
            built.put(item.constantName(), constant);
            continue;
          }
          if (item.text() != null) {
            for (int i = 0; i < applicable; i++) {
              composed[i] += item.text();
            }
            continue;
          }
          Config.Gen gen = item.field() != null ? item.field().gen() : item.gen();
          String partId =
              item.field() != null
                  ? spec.name() + "." + item.field().name()
                  : spec.name() + "#p" + unnamed++;
          PerRow.Stream part = PerRow.Stream.of(config.seed(), partId, ordered, wholeRun);
          List<String> values;
          if (applicable == 0) {
            values = new ArrayList<>();
          } else if (item == uniqPart) {
            values =
                new ArrayList<>(
                    UniqSimple.build(
                        spec.name(), gen, applicable, ownStream(config, spec.name()), packs,
                        config.locale(), baseDir, config.regexMaxLength(), part));
          } else {
            values =
                new ArrayList<>(
                    columnValues(
                        gen, applicable, prng, packs, config, nowMillis, baseDir, rowLinks,
                        part, null, layouts, Siblings.of(columns)));
          }
          if (item.field() != null) {
            built.put(item.field().name(), values);
            continue;
          }
          for (int i = 0; i < applicable; i++) {
            composed[i] += values.get(i);
          }
        }

        if (applicable > 0 && spec.distinctGroups() != null) {
          // The groups name FIELDS, and a composed body carries its fields in `items` — so the
          // constraint is checked against a spec that spells them out.
          enforceDistinct(
              withFieldsOf(spec), built, applicable, prng, packs, config, nowMillis, baseDir,
              rowLinks, rows, false);
        }
        PerRow.forgetFieldLayouts(spec, built.keySet(), layouts);

        // Only when something unnamed actually composed it. A body of nothing but named items has
        // no value of its own, and ${{Name}} stays the literal marker that says you meant a field.
        if (composesOwnValue(spec.items())) {
          columns.put(spec.name(), spread(rows, Arrays.asList(composed), count));
        }
        for (Map.Entry<String, List<String>> entry : built.entrySet()) {
          columns.put(spec.name() + "." + entry.getKey(), spread(rows, entry.getValue(), count));
        }
        continue;
      }

      if (spec.isCompound()) {
        // Every field shares the parent mask and draws from the shared stream in declaration
        // order, which is what keeps a compound coherent: the city and the postcode of one
        // generated address belong to the same row, not to two independent ones.
        Map<String, List<String>> produced = new LinkedHashMap<>();
        for (Config.Field field : spec.fields()) {
          produced.put(
              field.name(),
              applicable == 0
                  ? new ArrayList<>()
                  : new ArrayList<>(
                      columnValues(
                          field.gen(), applicable, prng, packs, config, nowMillis, baseDir,
                          rowLinks,
                          PerRow.Stream.of(
                              config.seed(), spec.name() + "." + field.name(), ordered, wholeRun),
                          null,
                          layouts,
                          Siblings.of(columns))));
        }

        if (applicable > 0 && spec.distinctGroups() != null) {
          enforceDistinct(
              spec, produced, applicable, prng, packs, config, nowMillis, baseDir, rowLinks, rows,
              false);
        }
        if (applicable > 0 && spec.uniq()) {
          enforceUniqRedrawing(
              spec, produced, applicable, prng, packs, config, nowMillis, baseDir, rowLinks);
        }
        PerRow.forgetFieldLayouts(spec, produced.keySet(), layouts);

        for (Config.Field field : spec.fields()) {
          columns.put(
              spec.name() + "." + field.name(),
              spread(rows, produced.get(field.name()), count));
        }
        continue;
      }

      if (spec.isMix()) {
        boolean[] flags = new boolean[applicable];
        List<String> produced =
            applicable == 0
                ? List.of()
                : mixValues(
                    spec.mix(), applicable, prng, packs, config, nowMillis, baseDir, rowLinks,
                    flags,
                    // The '#switch' suffix is a stable historical key: the streaming engine
                    // spells it that way so a <mix> keeps the values of the <switch> it replaced.
                    PerRow.Stream.of(config.seed(), spec.name() + "#switch", ordered, wholeRun)
                        .withInstants(instants),
                    columns);
        columns.put(spec.name(), spread(rows, produced, count));

        String flagName = spec.mix().flag();
        if (flagName != null && !flagName.isBlank()) {
          // The ground-truth companion: which rows took a case declared anomalous. It shares
          // the parent mask, so the label is absent exactly where the value is.
          List<String> labels = new ArrayList<>(applicable);
          for (boolean on : flags) {
            labels.add(String.valueOf(on));
          }
          columns.put(flagName, spread(rows, labels, count));
        }
        continue;
      }

      if (spec.isSwitch()) {
        columns.put(
            spec.name(),
            switchValues(
                spec.switchSpec(), count, prng, packs, config, nowMillis, baseDir, rowLinks,
                columns, spec.name(), layouts, instants, wholeRun));
        continue;
      }

      if (spec.isComputed()) {
        // Derived, not drawn: no PRNG at all. A check digit is a function of the values already
        // in the row, so it takes nothing from the stream and adding one shifts nothing.
        String[] values = new String[count];
        for (int i = 0; i < count; i++) {
          final int row = i;
          values[i] =
              Compute.evaluateRow(
                  spec.name(),
                  (TDCParser.OpenCloseElementContext) spec.compute(),
                  row,
                  name -> {
                    String[] column = columns.get(name);
                    return column == null ? null : column[row];
                  });
        }
        columns.put(spec.name(), values);
        continue;
      }

      if (spec.isConditional()) {
        // A branch keyed on one value, or carrying a share, draws over the rows it takes; every
        // other branch over every row, as in the reference. `parent=` is one more question about
        // the row, asked before the branches: a row outside the parent's rows takes no branch
        // (see #conditional).
        columns.put(
            spec.name(),
            conditional(
                    spec, count, prng, packs, config, nowMillis, baseDir, rowLinks, columns,
                    instants, mask, layouts, wholeRun)
                .toArray(new String[0]));
        continue;
      }

      // `common.vehicle.model.${{Brand}}` — the pack to draw from is decided by another
      // column, so the address is not known until the row is. Built here rather than in the
      // generator, because this is the only place the sibling columns exist.
      // Each row draws from its own keyed stream, so the streaming engines build the same row the
      // same way.
      if (isDynamicTemplate(spec.gen())) {
        List<String> produced = new ArrayList<>(applicable);
        for (int row : rows) {
          produced.add(
              dynamicTemplateRow(
                  spec.gen(),
                  spec.name(),
                  row,
                  columns::containsKey,
                  name -> {
                    String[] column = columns.get(name);
                    return column == null || row >= column.length ? null : column[row];
                  },
                  packs,
                  config,
                  nowMillis,
                  baseDir));
        }
        columns.put(spec.name(), spread(rows, produced, count));
        continue;
      }

      // A single column cannot be both proportional and unique, so — unlike the
      // compound path, which only rearranges — uniq changes the draw: without
      // replacement, one PRNG draw per pick (UniqSimple).
      // An http column's uniq is a check of the answers (HttpUniq) — nothing to draw here.
      if (spec.uniq()
          && !"increment".equals(spec.gen().type())
          && !"decrement".equals(spec.gen().type())
          && !"http".equals(spec.gen().type())) {
        List<String> unique =
            applicable == 0
                ? List.of()
                : UniqSimple.build(
                    spec.name(), spec.gen(), applicable, ownStream(config, spec.name()), packs,
                    config.locale(), baseDir, config.regexMaxLength(),
                    PerRow.Stream.of(config.seed(), spec.name(), ordered, wholeRun));
        columns.put(spec.name(), spread(rows, unique, count));
        continue;
      }

      boolean[] anomalyFlags = new boolean[applicable];
      Repeat.Spec repeat = Repeat.parse(spec.gen().attrs());
      PerRow.Stream stream = PerRow.Stream.of(config.seed(), spec.name(), ordered, wholeRun);
      String flagName = spec.gen().attrs().get("anomaly_flag");
      boolean flagNamed = flagName != null && !flagName.isBlank();

      // With `repeat` the anomaly label is a LIST parallel to the values, saying which ELEMENT
      // spiked rather than merely that one did.
      List<String> repeatFlags = null;
      List<String> produced;
      if (applicable == 0) {
        produced = List.of();
      } else if (repeat != null) {
        repeatFlags = flagNamed ? new ArrayList<>() : null;
        produced =
            repeatValues(
                spec.gen(), repeat, applicable, prng, packs, config, nowMillis, baseDir, rowLinks,
                stream, Siblings.of(columns), repeatFlags);
      } else {
        // A column some `<gen type="date" of="…">` measures from keeps the instant it generated
        // beside the text it renders. Nothing else asks, so nothing else allocates.
        List<Long> collected =
            "date".equals(spec.gen().type()) && wantsInstant.contains(spec.name())
                ? new ArrayList<>(applicable)
                : null;
        produced =
            columnValues(
                spec.gen(), applicable, prng, packs, config, nowMillis, baseDir, rowLinks,
                stream, anomalyFlags, layouts, collected, Siblings.of(columns));
        // Attach the instants only if the build actually filled them for every row. A sink that
        // was asked for and left empty is NOT "this column has no date on any row" — it is "this
        // build never wrote one", and the two answers are opposite. Refusing to attach gives the
        // text reading, which either works or names the problem out loud.
        if (collected != null && collected.size() == applicable) {
          // Laid over the real rows exactly as the values are: a filtered column builds compacted
          // and is spread afterwards, so the two must be spread the same way or an offset would
          // measure row 3 from row 1's date.
          Long[] over = new Long[count];
          for (int at = 0; at < rows.size(); at++) {
            over[rows.get(at)] = at < collected.size() ? collected.get(at) : null;
          }
          instants.put(spec.name(), over);
        }
      }
      columns.put(spec.name(), spread(rows, produced, count));

      if (flagNamed) {
        // The ground-truth companion: which rows the run chose to spike. It shares the parent
        // mask, so the label is absent on exactly the rows the value is absent from — a
        // detector trained on this cannot learn from a label the data never had.
        List<String> flags;
        if (repeatFlags != null) {
          flags = repeatFlags;
        } else {
          flags = new ArrayList<>(applicable);
          for (boolean on : anomalyFlags) {
            flags.add(String.valueOf(on));
          }
        }
        columns.put(flagName, spread(rows, flags, count));
      }
    }
    groups.settle(specs.size(), config, columns, count, prng, packs, nowMillis, baseDir);
    return columns;
  }

  /**
   * The env-level groups not yet settled — see the call before the build loop.
   *
   * <p>{@code settle(index)} settles every group whose members all lie before {@code index};
   * {@code specs.size()} settles whatever is left. Within one call, {@code <distinct>} before
   * {@code <uniq>}, the order they had when both ran after the loop.
   */
  private static final class PendingGroups {
    private final Map<String, Integer> position = new LinkedHashMap<>();
    private List<List<String>> distinct;
    private List<List<String>> uniq;

    PendingGroups(Config config) {
      List<Config.SequenceSpec> specs = config.sequences();
      for (int i = 0; i < specs.size(); i++) {
        position.put(specs.get(i).name(), i);
      }
      distinct = new ArrayList<>(config.envDistinctGroups());
      uniq = new ArrayList<>(config.envUniqGroups());
    }

    private boolean ready(List<String> group, int index) {
      for (String name : group) {
        Integer at = position.get(name);
        if (at != null && at >= index) {
          return false;
        }
      }
      return true;
    }

    void settle(
        int index,
        Config config,
        Map<String, String[]> columns,
        int count,
        Prng.Sfc32 prng,
        DataPacks packs,
        long nowMillis,
        Path baseDir) {
      List<List<String>> distinctNow = new ArrayList<>();
      List<List<String>> distinctLater = new ArrayList<>();
      for (List<String> group : distinct) {
        (ready(group, index) ? distinctNow : distinctLater).add(group);
      }
      List<List<String>> uniqNow = new ArrayList<>();
      List<List<String>> uniqLater = new ArrayList<>();
      for (List<String> group : uniq) {
        (ready(group, index) ? uniqNow : uniqLater).add(group);
      }
      distinct = distinctLater;
      uniq = uniqLater;
      if (!distinctNow.isEmpty()) {
        enforceEnvDistinct(config, columns, count, prng, packs, nowMillis, baseDir, distinctNow);
      }
      if (!uniqNow.isEmpty()) {
        enforceEnvUniq(config, columns, count, uniqNow);
      }
    }
  }

  /**
   * Env-level {@code <distinct>}: the wrapped sequences differ from each other on every row.
   *
   * <p>Same idea as {@code <distinct>} inside one compound, one level up. A colliding sequence
   * redraws until it differs, which is cheap because a collision is rare and the alternative —
   * planning the whole group together — would tie sequences that are otherwise independent.
   */
  private static void enforceEnvDistinct(
      Config config,
      Map<String, String[]> columns,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      long nowMillis,
      Path baseDir,
      List<List<String>> groups) {
    Map<String, Config.SequenceSpec> byName = new LinkedHashMap<>();
    for (Config.SequenceSpec spec : config.sequences()) {
      byName.put(spec.name(), spec);
    }

    for (List<String> group : groups) {
      List<String> members = scalarMembers(group, byName, columns);
      if (members.size() < 2) {
        continue;
      }
      for (int i = 0; i < count; i++) {
        Set<String> seen = new java.util.LinkedHashSet<>();
        for (String name : members) {
          String[] values = columns.get(name);
          String value = values[i];
          if (value == null) {
            continue; // a row this sequence does not apply to
          }
          int attempts = 0;
          while (seen.contains(value)) {
            if (attempts >= DISTINCT_FUSE) {
              throw new IllegalStateException(
                  "<distinct> across sequences: could not find a value for sequence \""
                      + name
                      + "\" different from the others after "
                      + DISTINCT_FUSE
                      + " attempts — its source likely has too few distinct values.");
            }
            attempts++;
            // Named for the sequence and the attempt, exactly as the streaming engine names it,
            // so the replacement is the same value on both engines.
            Prng.Sfc32 one = Seekable.generator(config.seed(), name + "#ed" + attempts, i);
            value = oneScalar(byName.get(name), one, packs, config, nowMillis, baseDir, columns, i);
          }
          values[i] = value;
          seen.add(value);
        }
      }
    }
  }

  /**
   * Env-level {@code <uniq>}: the tuple of the wrapped sequences is unique across the run.
   *
   * <p>The values are already drawn, so this rearranges rather than redraws — each column keeps
   * the multiset it produced and only the pairings change. That is what keeps a weighted member's
   * proportions intact while the combinations become distinct.
   */
  private static void enforceEnvUniq(
      Config config, Map<String, String[]> columns, int count, List<List<String>> groups) {
    Map<String, Config.SequenceSpec> byName = new LinkedHashMap<>();
    for (Config.SequenceSpec spec : config.sequences()) {
      byName.put(spec.name(), spec);
    }

    for (List<String> group : groups) {
      List<String> members = scalarMembers(group, byName, columns);
      if (members.size() < 2) {
        continue;
      }
      // Only the rows where every member has a value: a row one member skips has no tuple to
      // make unique, and forcing one would invent a value the config never asked for.
      List<Integer> rows = new ArrayList<>();
      for (int i = 0; i < count; i++) {
        boolean complete = true;
        for (String name : members) {
          if (columns.get(name)[i] == null) {
            complete = false;
            break;
          }
        }
        if (complete) {
          rows.add(i);
        }
      }
      if (rows.isEmpty()) {
        continue;
      }

      String label = String.join(" × ", members);
      Map<Integer, List<String>> byRow = new LinkedHashMap<>();

      List<String> subjects = subjectsOf(members, byName);
      List<List<Integer>> blocks = partitionRows(rows, subjects, columns);
      List<Integer> blockSizes = new ArrayList<>();
      for (List<Integer> b : blocks) {
        blockSizes.add(b.size());
      }
      /*
       * Dealt before any block is looked at, so each one gets a fair share of every value rather
       * than whichever ones fell into it.
       *
       * TWO members are held back, for two different reasons. A `<switch>` answers the subject of
       * its own row, so moving it would put a male name in a female row. And the SUBJECT itself is
       * what the blocks were cut by: deal it and the block no longer describes the rows in it. One
       * block means nothing was cut and the deal is skipped — it is NOT a no-op there, it regroups
       * the column by value and so changes the arrangement.
       */
      List<List<List<String>>> dealt = new ArrayList<>();
      for (String name : members) {
        Config.SequenceSpec spec = byName.get(name);
        boolean free = spec != null && spec.switchSpec() == null && !subjects.contains(name);
        if (blocks.size() > 1 && free) {
          List<String> whole = new ArrayList<>(rows.size());
          for (int row : rows) {
            whole.add(columns.get(name)[row]);
          }
          dealt.add(dealAcrossBlocks(whole, blockSizes));
        } else {
          dealt.add(null);
        }
      }

      // Every block is measured BEFORE any of them is refused, because the number the refusal
      // carries has to describe the run the user asked for. Refusing inside the loop reported one
      // block's ceiling against the whole run's count, which halves the answer on a two-subject
      // group: a shape that renders 23 rows was refused at 24 saying "at most 11", 11 being what
      // one of its two blocks holds. The reach of a cut group is the SUM over its blocks, so that
      // is what gets reported.
      List<List<List<String>>> grids = new ArrayList<>();
      for (int bi = 0; bi < blocks.size(); bi++) {
        List<Integer> block = blocks.get(bi);
        List<List<String>> grid = new ArrayList<>();
        for (int m = 0; m < members.size(); m++) {
          String name = members.get(m);
          List<String> column;
          if (dealt.get(m) != null) {
            column = dealt.get(m).get(bi);
          } else {
            column = new ArrayList<>(block.size());
            for (int row : block) {
              column.add(columns.get(name)[row]);
            }
          }
          grid.add(column);
        }
        grids.add(grid);
      }

      // Cheap: value counts, no arrangement. So every block can be measured before any of them
      // is refused.
      int reach = 0;
      boolean tooTight = false;
      for (int bi = 0; bi < blocks.size(); bi++) {
        List<List<Integer>> counts = new ArrayList<>();
        for (List<String> column : grids.get(bi)) {
          counts.add(Uniq.valueCounts(column));
        }
        int upper = Uniq.upperBound(counts);
        reach += upper;
        if (blocks.get(bi).size() > upper) {
          tooTight = true;
        }
      }
      if (tooTight) {
        throw new IllegalStateException(uniqGroupMessage(label, rows.size(), reach));
      }

      List<Uniq.Arrangement> arrangements = new ArrayList<>();
      int reached = 0;
      boolean shortOfIt = false;
      for (int bi = 0; bi < blocks.size(); bi++) {
        Uniq.Arrangement arranged = Uniq.arrange(grids.get(bi));
        arrangements.add(arranged);
        reached += arranged.distinct();
        if (arranged.distinct() < blocks.get(bi).size()) {
          shortOfIt = true;
        }
      }
      if (shortOfIt) {
        throw new IllegalStateException(uniqGroupMessage(label, rows.size(), reached));
      }

      for (int bi = 0; bi < blocks.size(); bi++) {
        List<Integer> block = blocks.get(bi);
        Uniq.Arrangement arranged = arrangements.get(bi);
        for (int k = 0; k < block.size(); k++) {
          List<String> tuple = new ArrayList<>(members.size());
          for (int m = 0; m < members.size(); m++) {
            tuple.add(arranged.columns().get(m).get(k));
          }
          byRow.put(block.get(k), tuple);
        }
      }

      // Blocks are made unique on their own; two of them could still meet on the same tuple when
      // the subjects share a value (a name in both lists). Rare, but silence here would be a
      // broken promise, so it is counted and refused.
      Set<List<String>> seen = new HashSet<>();
      for (int row : rows) {
        seen.add(byRow.get(row));
      }
      if (seen.size() < rows.size()) {
        throw new IllegalStateException(uniqGroupMessage(label, rows.size(), seen.size()));
      }

      for (int m = 0; m < members.size(); m++) {
        String[] values = columns.get(members.get(m));
        for (int row : rows) {
          values[row] = byRow.get(row).get(m);
        }
      }
    }
  }

  /** The most distinct values this spec can produce, or null when unknowable. */
  private static Long staticCapacity(Config.SequenceSpec spec) {
    Config.Gen gen = spec.gen();
    if (gen == null) {
      return null; // a mix, a switch, a compound — not bounded here
    }
    // `repeat=` makes the cell a LIST of draws, whose distinct combinations are a different and
    // larger count than one draw's. Not bounded here.
    if (gen.attrs().get("repeat") != null) {
      return null;
    }

    if ("text".equals(gen.type())) {
      String raw = gen.attrs().get("value");
      if (raw == null) {
        return null;
      }
      Set<String> items = new java.util.LinkedHashSet<>();
      for (String part : raw.split(",", -1)) {
        items.add(part.trim());
      }
      return (long) items.size();
    }

    if ("number".equals(gen.type())) {
      // A decimal range holds far more than its integer span, and `distribution=` draws a real
      // number: neither is the count of whole numbers between the bounds.
      if (gen.attrs().get("decimals") != null || gen.attrs().get("distribution") != null) {
        return null;
      }
      String source = gen.attrs().getOrDefault("value", gen.attrs().getOrDefault("range", ""));
      source = source.trim();
      if (source.isEmpty()) {
        return null;
      }
      try {
        long total = 0;
        for (NumberGen.Range range : NumberGen.parseRanges(source)) {
          total += range.max() - range.min() + 1;
        }
        return total > 0 ? total : null;
      } catch (RuntimeException e) {
        // A range this cannot read is the validator's to report, not this check's.
        return null;
      }
    }

    return null;
  }

  /**
   * Can each {@code <uniq>} group cover {@code count} at all — asked before a single row is built.
   *
   * <p>The group already had this check, and its message is the right one. But it ran over the
   * FINISHED columns, so reaching it meant materialising them first: two lists of ten values and
   * {@code count="1000000000"} died in the allocator instead, exactly where the warning is worth
   * most, because the alternative is a long run that was never going to succeed.
   *
   * <p>A member whose capacity is not knowable from its spec makes the group unbounded, and then
   * this says nothing and the post-build check does its work as before. A refusal here is a PROOF,
   * never a guess: no config that could have worked is turned away.
   */
  public static void checkEnvUniqCapacity(Config config, int count) {
    Map<String, Config.SequenceSpec> byName = new LinkedHashMap<>();
    for (Config.SequenceSpec spec : config.sequences()) {
      byName.put(spec.name(), spec);
    }

    for (List<String> group : config.envUniqGroups()) {
      List<Config.SequenceSpec> members = new ArrayList<>();
      for (String name : group) {
        Config.SequenceSpec spec = byName.get(name);
        if (spec != null && (spec.gen() != null || spec.isMix() || spec.isSwitch())) {
          members.add(spec);
        }
      }
      if (members.size() < 2) {
        continue;
      }
      // A parent filter means fewer rows carry the tuple than `count`, and the exact number is not
      // known until the parent is built.
      boolean filtered = false;
      for (Config.SequenceSpec spec : members) {
        if (spec.parent() != null && !spec.parent().isEmpty()) {
          filtered = true;
          break;
        }
      }
      if (filtered) {
        continue;
      }

      double ceiling = 1;
      for (Config.SequenceSpec spec : members) {
        Long capacity = staticCapacity(spec);
        if (capacity == null) {
          ceiling = Double.POSITIVE_INFINITY;
          break;
        }
        ceiling *= capacity;
        if (ceiling >= count) {
          break;
        }
      }

      if (count > ceiling) {
        throw new IllegalStateException(
            uniqGroupMessage(String.join(" × ", group), count, (int) ceiling));
      }
    }
  }

  private static String uniqGroupMessage(String label, int need, int available) {
    return "uniq: group \""
        + label
        + "\" cannot produce "
        + need
        + " unique combinations — the values drawn for these sequences allow at most "
        + available
        + " distinct rows. Add more values to a member (more distinct names, wider ranges…) "
        + "or lower the count.";
  }

  /**
   * The subjects the group's {@code <switch>} members are keyed by, in order, without repeats.
   *
   * <p>Empty when no member is a switch, which is the ordinary case and leaves the behaviour
   * exactly as it was.
   */
  private static List<String> subjectsOf(
      List<String> members, Map<String, Config.SequenceSpec> byName) {
    List<String> subjects = new ArrayList<>();
    for (String name : members) {
      Config.SequenceSpec spec = byName.get(name);
      if (spec != null && spec.switchSpec() != null && !subjects.contains(spec.switchSpec().on())) {
        subjects.add(spec.switchSpec().on());
      }
    }
    return subjects;
  }

  /**
   * Spread one member's values across the blocks before anything is arranged inside them.
   *
   * <p>A {@code text} list is laid out in exact shares over the WHOLE column, and then a
   * {@code <switch>} cuts the rows into blocks — so a block gets whichever values happened to
   * fall there, not a fair share of them. Measured on a group of four over 29 rows: the male
   * block came out {@code [7,3,4]} and {@code [6,5,3]} where an even deal is {@code [5,5,4]} and
   * {@code [5,5,4]}, and that is the difference between 13 achievable tuples and 14. The run was
   * refused for want of data it had.
   *
   * <p>Each value is split over the blocks in proportion to their sizes, largest remainder first,
   * clamped to the room a block has left. The MULTISET is untouched — the same values in the same
   * numbers, only distributed — so every declared percentage survives exactly.
   *
   * <p>Package-private rather than private so {@code BlockDealTest} can pin the rule itself. The
   * arrangement IS the output, so it deserves a test that names the values it expects rather than
   * only the shapes that happen to exercise it.
   */
  static List<List<String>> dealAcrossBlocks(List<String> column, List<Integer> sizes) {
    List<String> order = new ArrayList<>();
    Map<String, Integer> counts = new LinkedHashMap<>();
    for (String value : column) {
      if (!counts.containsKey(value)) {
        order.add(value);
      }
      counts.merge(value, 1, Integer::sum);
    }

    int total = column.size();
    List<List<String>> out = new ArrayList<>();
    for (int i = 0; i < sizes.size(); i++) {
      out.add(new ArrayList<>());
    }
    if (total == 0) {
      return out;
    }

    // Two phases, both global. FLOORS first: value v owes block b floor(want*size/total), and
    // the floors of one block can never exceed its size, because the exact shares of one block
    // sum to the size itself. Then the LEFTOVER UNITS: every claim a value holds on a block —
    // its fractional remainder there — goes into one list, sorted by remainder, ties by value
    // order then block order, and the walk assigns a unit wherever the value still has copies
    // to place and the block still has room.
    //
    // Assigning per VALUE was tried twice and starved a block both times. With equal blocks
    // every remainder is a tie, and "ties to block 0" filled it before the last value arrived
    // — [1,4] where a fair split is [2,3]. A room tie-break cured the ties and left the
    // non-ties: an ODD count cuts blocks 13/12, every value's remainder favours the 13, and
    // the fifth value landed [1,4] again — the whole difference between "count 25 collects"
    // and "at most 24". The global walk cannot starve anyone: it hands out exactly each
    // block's deficit, and a filled block simply stops winning claims.
    int valueCount = order.size();
    int blockCount = sizes.size();
    int[][] floors = new int[valueCount][blockCount];
    int[] leftover = new int[valueCount];
    int[] room = new int[blockCount];
    for (int b = 0; b < blockCount; b++) {
      room[b] = sizes.get(b);
    }
    for (int v = 0; v < valueCount; v++) {
      int want = counts.getOrDefault(order.get(v), 0);
      int placed = 0;
      for (int b = 0; b < blockCount; b++) {
        int f = (int) Math.floor((double) want * sizes.get(b) / total);
        floors[v][b] = f;
        placed += f;
        room[b] -= f;
      }
      leftover[v] = want - placed;
    }

    record Claim(double rem, int v, int b) {}
    List<Claim> claims = new ArrayList<>(valueCount * blockCount);
    for (int v = 0; v < valueCount; v++) {
      int want = counts.getOrDefault(order.get(v), 0);
      for (int b = 0; b < blockCount; b++) {
        claims.add(new Claim((double) want * sizes.get(b) / total - floors[v][b], v, b));
      }
    }
    claims.sort(
        (a, c) -> {
          int byRem = Double.compare(c.rem(), a.rem());
          if (byRem != 0) {
            return byRem;
          }
          int byValue = Integer.compare(a.v(), c.v());
          return byValue != 0 ? byValue : Integer.compare(a.b(), c.b());
        });
    for (Claim claim : claims) {
      if (leftover[claim.v()] > 0 && room[claim.b()] > 0) {
        floors[claim.v()][claim.b()]++;
        leftover[claim.v()]--;
        room[claim.b()]--;
      }
    }

    for (int b = 0; b < blockCount; b++) {
      for (int v = 0; v < valueCount; v++) {
        for (int k = 0; k < floors[v][b]; k++) {
          out.get(b).add(order.get(v));
        }
      }
    }
    return out;
  }

  /**
   * Split the rows into blocks that may be shuffled among themselves.
   *
   * <p>With no switch member there is one block holding every row — the old behaviour, bit for
   * bit. With one, rows are grouped by the value of its subject, so male rows only ever trade with
   * male rows: a switch's value answers the subject of ITS row.
   */
  private static List<List<Integer>> partitionRows(
      List<Integer> rows, List<String> subjects, Map<String, String[]> columns) {
    if (subjects.isEmpty()) {
      return List.of(rows);
    }
    Map<List<String>, List<Integer>> blocks = new LinkedHashMap<>();
    for (int row : rows) {
      List<String> key = new ArrayList<>(subjects.size());
      for (String subject : subjects) {
        String[] column = columns.get(subject);
        key.add(column == null ? "" : String.valueOf(column[row]));
      }
      blocks.computeIfAbsent(key, k -> new ArrayList<>()).add(row);
    }
    return new ArrayList<>(blocks.values());
  }

  /** The members of a group that are single-valued sequences and were actually built. */
  private static List<String> scalarMembers(
      List<String> group,
      Map<String, Config.SequenceSpec> byName,
      Map<String, String[]> columns) {
    List<String> out = new ArrayList<>();
    for (String name : group) {
      Config.SequenceSpec spec = byName.get(name);
      boolean scalar = spec != null && (spec.gen() != null || spec.isMix() || spec.isSwitch());
      if (scalar && columns.containsKey(name)) {
        out.add(name);
      }
    }
    return out;
  }

  /** One fresh value from a sequence — what a {@code <distinct>} collision redraws. */
  /**
   * One fresh value from a sequence — what a {@code <distinct>} collision redraws.
   *
   * <p>A switch needs the ROW, which the other two do not: its branch is chosen by the subject
   * column's value on that row, so a redraw has to land in the branch the original did — a
   * {@code <case is="p">} row must come back with another p value. Without the row this returned
   * the empty string, which the caller then accepted as "different from the others" and wrote
   * into the cell: colliding rows came out BLANK, with no diagnostic, from a config the docs
   * describe as supported.
   */
  private static String oneScalar(
      Config.SequenceSpec spec,
      Prng.Sfc32 prng,
      DataPacks packs,
      Config config,
      long nowMillis,
      Path baseDir,
      Map<String, String[]> columns,
      int row) {
    if (spec.gen() != null) {
      List<String> built =
          finish(
              generate(spec.gen(), 1, prng, packs, config, nowMillis, baseDir, new LinkedHashMap<>()),
              spec.gen().attrs(),
              prng,
              new boolean[1]);
      return built.isEmpty() ? "" : built.get(0);
    }
    if (spec.isMix()) {
      List<String> built =
          mixValues(
              spec.mix(), 1, prng, packs, config, nowMillis, baseDir, new LinkedHashMap<>(),
              new boolean[1], null, Map.of());
      return built.isEmpty() ? "" : built.get(0);
    }
    if (spec.isSwitch()) {
      // The FIRST entry whose keys hold the subject's value, else <default>, else empty — the
      // precedence switchValues builds the whole column with.
      Config.Switch sw = spec.switchSpec();
      String[] subject = columns.get(sw.on());
      String key = subject != null && row < subject.length && subject[row] != null
          ? subject[row]
          : "";
      Config.Case chosen = null;
      for (Config.SwitchEntry entry : sw.entries()) {
        if (entry.keys().contains(key)) {
          chosen = entry.value();
          break;
        }
      }
      if (chosen == null) {
        chosen = sw.fallback();
      }
      if (chosen == null) {
        return "";
      }
      List<String> built =
          caseValues(
              chosen, 1, prng, packs, config, nowMillis, baseDir, Map.of(), null, columns);
      return built.isEmpty() ? "" : built.get(0);
    }
    return "";
  }


  /** How many redraws a {@code <distinct>} field gets before its source is called too small. */
  private static final int DISTINCT_FUSE = 100;

  /**
   * {@code <distinct>} — fields inside one group must differ from each other within a row.
   *
   * <p>Redraw on collision, field by field, in declaration order. A person's city of birth and
   * city of residence come from the same list and are usually different; without this they
   * coincide about as often as the list is short.
   *
   * <p>Redrawing appends to the stream, so the result stays deterministic. The fuse is there
   * because a one-value list can never satisfy two fields, and spinning forever would say far
   * less than naming the problem.
   *
   * <p>{@code sharedPrng} is for a PACK BODY, which is a nested build with no seed of its own:
   * there is nothing to key a repair stream by, so the replacement comes off the prng the body was
   * handed. The reference draws exactly this distinction, and a Spanish or Portuguese full name —
   * two given names and two surnames, each pair {@code <distinct>} — is where it shows.
   */
  private static void enforceDistinct(
      Config.SequenceSpec spec,
      Map<String, List<String>> produced,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      Config config,
      long nowMillis,
      Path baseDir,
      Map<String, RowLinkPlan> rowLinks,
      List<Integer> rows,
      boolean sharedPrng) {
    Map<String, Config.Gen> genByField = new LinkedHashMap<>();
    for (Config.Field field : spec.fields()) {
      genByField.put(field.name(), field.gen());
    }

    for (List<String> group : spec.distinctGroups()) {
      List<String> fields = new ArrayList<>();
      for (String name : group) {
        if (produced.containsKey(name) && genByField.containsKey(name)) {
          fields.add(name);
        }
      }
      if (fields.size() < 2) {
        continue;
      }

      for (int i = 0; i < count; i++) {
        Set<String> seen = new java.util.HashSet<>();
        for (String fieldName : fields) {
          List<String> values = produced.get(fieldName);
          Config.Gen gen = genByField.get(fieldName);
          String value = values.get(i);
          int attempts = 0;
          while (seen.contains(value)) {
            if (attempts >= DISTINCT_FUSE) {
              throw new IllegalStateException(
                  "<distinct> in sequence \""
                      + spec.name()
                      + "\": could not find a value for field \""
                      + fieldName
                      + "\" different from the others after "
                      + DISTINCT_FUSE
                      + " attempts — its source likely has too few distinct values.");
            }
            attempts++;
            // Each attempt has a stream of its own, named for the field and the attempt number —
            // the same names the streaming engine redraws under, so both engines land on the
            // same replacement.
            int row = i < rows.size() ? rows.get(i) : i;
            Prng.Sfc32 one =
                sharedPrng
                    ? prng
                    : Seekable.generator(
                        config.seed(), spec.name() + "." + fieldName + "#d" + attempts, row);
            value = generate(gen, 1, one, packs, config, nowMillis, baseDir, rowLinks).get(0);
          }
          values.set(i, value);
          seen.add(value);
        }
      }
    }
  }

  /**
   * {@code uniq="true"} — no two rows carry the same tuple.
   *
   * <p>The values are only rearranged, never replaced, so a declared {@code percent=} share
   * comes through untouched. Uniqueness and an exact distribution are not a trade here.
   *
   * <p>Checked before any output: a cheap upper bound first, then the builder's own answer. A
   * config that cannot produce the requested number of distinct rows says so, with the number it
   * could reach, rather than quietly emitting duplicates.
   */
  /** How many independent redraws before a config is declared genuinely impossible. */
  private static final int UNIQ_REDRAW_ATTEMPTS = 8;

  /** Thrown by the arranger alone, so the retry below can tell it from a real failure. */
  private static final class UniqInfeasible extends RuntimeException {

    private static final long serialVersionUID = 1L;
    final int achievable;

    UniqInfeasible(int achievable) {
      super("uniq is infeasible");
      this.achievable = achievable;
    }
  }

  private static void arrangeUnique(
      Config.SequenceSpec spec, Map<String, List<String>> produced, int count) {
    List<List<String>> columns = new ArrayList<>();
    for (Config.Field field : spec.fields()) {
      columns.add(produced.get(field.name()));
    }

    // Already unique as drawn? Then there is nothing to rearrange, and moving values anyway would
    // only make this engine disagree with the exact one, which checks the same thing first and
    // leaves a passing draw untouched. Cheap enough to always ask: one pass, one set. NUL joins
    // the tuple because a generated value cannot contain it, so no two different tuples can join
    // into the same key.
    Set<String> seenTuples = new java.util.HashSet<>();
    boolean collided = false;
    for (int i = 0; i < count && !collided; i++) {
      StringBuilder key = new StringBuilder();
      for (List<String> column : columns) {
        key.append(i < column.size() ? column.get(i) : "").append('\0');
      }
      collided = !seenTuples.add(key.toString());
    }
    if (!collided) {
      return;
    }

    List<List<Integer>> columnCounts = new ArrayList<>();
    for (List<String> column : columns) {
      columnCounts.add(Uniq.valueCounts(column));
    }

    // The cheap bound first: it cannot be reached, so there is no point building anything.
    int upper = Uniq.upperBound(columnCounts);
    if (count > upper) {
      throw new UniqInfeasible(upper);
    }

    Uniq.Arrangement arranged = Uniq.arrange(columns);
    if (arranged.distinct() < count) {
      throw new UniqInfeasible(arranged.distinct());
    }
    for (int i = 0; i < spec.fields().size(); i++) {
      produced.put(spec.fields().get(i).name(), arranged.columns().get(i));
    }
  }

  /**
   * {@code uniq="true"}, and a fresh draw when the first one happened to be unarrangeable.
   *
   * <p>The arranger may only rearrange what was drawn — that is what keeps {@code percent=}
   * exact. But when nothing pins the proportions, a lopsided draw is an accident of sampling
   * rather than something to protect, and refusing the whole run over it blames the value lists
   * for a problem they do not have:
   *
   * <pre>{@code
   * 4 values x 8 values, count=20   ->  32 combinations exist
   * drawn: a1x7 a2x6 a3x3 a4x4      ->  "its data supports at most 19"
   * }</pre>
   *
   * <p>So it draws again. This runs only where the previous behaviour threw, so no config that
   * works today shifts by a byte — a successful run consumes exactly the draws it always did.
   *
   * <p>When the columns come from an exact quota, a redraw returns the same multiset in a
   * different order and cannot help. That is detected after one attempt and reported as what it
   * is, rather than retried seven more times for nothing.
   */
  private static void enforceUniqRedrawing(
      Config.SequenceSpec spec,
      Map<String, List<String>> produced,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      Config config,
      long nowMillis,
      Path baseDir,
      Map<String, RowLinkPlan> rowLinks) {
    try {
      arrangeUnique(spec, produced, count);
      return;
    } catch (UniqInfeasible ignored) {
      // Fall through to the redraw.
    }

    String firstSignature = uniqSignature(spec, produced);
    int best = 0;
    for (int attempt = 0; attempt < UNIQ_REDRAW_ATTEMPTS; attempt++) {
      for (Config.Field field : spec.fields()) {
        produced.put(
            field.name(),
            new ArrayList<>(
                finish(
                    generate(field.gen(), count, prng, packs, config, nowMillis, baseDir, rowLinks),
                    field.gen().attrs(),
                    prng,
                    new boolean[count])));
      }
      // The same value frequencies mean the draw is quota-fixed: every further attempt would
      // produce this multiset again.
      boolean quotaFixed = attempt == 0 && uniqSignature(spec, produced).equals(firstSignature);
      try {
        arrangeUnique(spec, produced, count);
        return;
      } catch (UniqInfeasible e) {
        best = Math.max(best, e.achievable);
        if (quotaFixed) {
          throw new IllegalStateException(uniqQuotaMessage(spec.name(), count, e.achievable));
        }
      }
    }
    throw new IllegalStateException(uniqRedrawnMessage(spec.name(), count, best));
  }

  /** Per field, its value frequencies sorted — what changes when a draw is not quota-fixed. */
  private static String uniqSignature(Config.SequenceSpec spec, Map<String, List<String>> produced) {
    List<String> parts = new ArrayList<>();
    for (Config.Field field : spec.fields()) {
      List<Integer> counts = new ArrayList<>(Uniq.valueCounts(produced.get(field.name())));
      counts.sort(null);
      StringBuilder b = new StringBuilder();
      for (int i = 0; i < counts.size(); i++) {
        if (i > 0) {
          b.append(',');
        }
        b.append(counts.get(i));
      }
      parts.add(b.toString());
    }
    return String.join("|", parts);
  }

  /** The proportions are the config's requirement, so the draw is not the engine's to change. */
  private static String uniqQuotaMessage(String name, int requested, int achievable) {
    return "uniq: sequence \""
        + name
        + "\" cannot produce "
        + requested
        + " unique combinations. Its values are drawn to an exact share (percent=, or a weighted"
        + " pack), so their proportions are fixed by the config, and those proportions allow at"
        + " most "
        + achievable
        + " distinct rows. Add more values to a field (more distinct names, wider ranges…),"
        + " relax the share, or lower the count.";
  }

  /** Nothing pinned the draw, and redrawing still could not get there. */
  private static String uniqRedrawnMessage(String name, int requested, int achievable) {
    return "uniq: sequence \""
        + name
        + "\" cannot produce "
        + requested
        + " unique combinations — "
        + UNIQ_REDRAW_ATTEMPTS
        + " independent draws each topped out around "
        + achievable
        + " distinct rows. Its fields do not hold enough distinct values between them. Add more"
        + " values to a field (more distinct names, wider ranges…) or lower the count.";
  }

  /**
   * A mix: the cases are dealt to the rows from a deck, then each case fills its own.
   *
   * <p>Grouping the rows by case before generating is what makes a nested mix mean what it
   * says. The inner percentages then apply to the subset the outer case selected, so "20% of
   * the readings are faulty, and half of those are out of range" comes out as ten per cent of
   * everything rather than as two independent coin flips.
   */
  private static List<String> mixValues(
      Config.Mix mix,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      Config config,
      long nowMillis,
      Path baseDir,
      Map<String, RowLinkPlan> rowLinks,
      boolean[] flags,
      PerRow.Stream stream,
      Map<String, String[]> columns) {
    List<Config.Case> cases = mix.cases();
    if (cases.isEmpty()) {
      List<String> out = new ArrayList<>(count);
      for (int i = 0; i < count; i++) {
        out.add("");
      }
      return out;
    }

    List<String> out = new ArrayList<>(count);
    for (int i = 0; i < count; i++) {
      out.add("");
    }

    // Named and seeded, this mix is dealt exactly as the streaming engine deals it: the case from a
    // deck keyed by the column, read at each row's population index. Without a name of its own —
    // an inline mix inside a pack generator body — or building one row, the deck is keyed by a
    // draw (see PerRow#layoutDraws).
    PerRow.Draws draws = PerRow.layoutDraws(stream, count, prng);
    boolean keyed = stream != null && draws.id().equals(stream.id());
    PerRow.Deal deal =
        PerRow.layoutDeal(
            stream, count, Deck.percentWeights(mix.percent(), cases.size()), draws);
    List<List<Integer>> positions = new ArrayList<>(cases.size());
    List<List<Integer>> ranks = new ArrayList<>(cases.size());
    for (int c = 0; c < cases.size(); c++) {
      positions.add(new ArrayList<>());
      ranks.add(new ArrayList<>());
    }
    for (int i = 0; i < count; i++) {
      Deck.Dealt dealt = deal.deck().rankAt(deal.at().applyAsLong(i));
      positions.get(dealt.v()).add(i);
      ranks.get(dealt.v()).add((int) dealt.r());
      // The label reads the same deal the value did, so the two cannot disagree on a row — which
      // is the whole point of a ground-truth column.
      if (flags != null && i < flags.length) {
        flags[i] = cases.get(dealt.v()).anomaly();
      }
    }

    for (int c = 0; c < cases.size(); c++) {
      List<Integer> taken = positions.get(c);
      if (taken.isEmpty()) {
        continue;
      }
      PerRow.Stream caseStream;
      if (keyed) {
        // A case's body sees a domain of its own: its rows in row order, each numbered by its
        // rank among the rows dealt this case — exactly what the streaming engine hands it.
        List<Integer> caseRows = new ArrayList<>(taken.size());
        for (int position : taken) {
          caseRows.add(stream.rowAt(position));
        }
        caseStream = stream.over(stream.id() + "#c" + c, caseRows, ranks.get(c));
      } else {
        // No column of its own to key the case by: the case is built the way a nameless body is,
        // under the context the mix was handed.
        caseStream = stream;
      }
      List<String> values =
          caseValues(
              cases.get(c), taken.size(), prng, packs, config, nowMillis, baseDir, rowLinks,
              caseStream, columns);
      for (int local = 0; local < taken.size(); local++) {
        out.set(taken.get(local), values.get(local));
      }
    }
    return out;
  }

  /** A case body: its pieces concatenated, each built for the rows that chose this case. */
  private static List<String> caseValues(
      Config.Case caseSpec,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      Config config,
      long nowMillis,
      Path baseDir,
      Map<String, RowLinkPlan> rowLinks,
      PerRow.Stream stream,
      Map<String, String[]> columns) {
    List<StringBuilder> out = new ArrayList<>(count);
    for (int i = 0; i < count; i++) {
      out.add(new StringBuilder());
    }
    // Parts are numbered among ALL of them, literals included: the streaming engine numbers them
    // off the same list, and a different count here would key the same part under a different
    // name.
    for (int p = 0; p < caseSpec.parts().size(); p++) {
      Config.CasePart part = caseSpec.parts().get(p);
      PerRow.Stream sub = stream == null ? null : stream.named(stream.id() + "#p" + p);
      List<String> values;
      if (part.text() != null) {
        // `${{Name}}` in a case body reads the row the case is on — the same seam a nested
        // `<switch>` finds its subject through. A generator beside it draws a NEW value; a
        // reference keeps the record coherent with what the row already holds.
        values = new ArrayList<>(count);
        for (int i = 0; i < count; i++) {
          int row = stream == null ? i : stream.rowAt(i);
          values.add(caseText(part.text(), config, columns, row));
        }
      } else if (part.gen() != null) {
        values =
            columnValues(
                part.gen(), count, prng, packs, config, nowMillis, baseDir, rowLinks, sub, null,
                null, columns == null ? null : Siblings.of(columns));
      } else if (part.mix() != null) {
        values =
            mixValues(
                part.mix(), count, prng, packs, config, nowMillis, baseDir, rowLinks, null, sub,
                columns);
      } else {
        values =
            nestedSwitchValues(
                part.switchSpec(), count, prng, packs, config, nowMillis, baseDir, rowLinks, sub,
                columns);
      }
      for (int i = 0; i < count; i++) {
        out.get(i).append(values.get(i));
      }
    }
    List<String> text = new ArrayList<>(count);
    for (StringBuilder b : out) {
      text.add(b.toString());
    }
    return text;
  }

  /**
   * A switch: look the subject's value up in the table.
   *
   * <p>An entry is built over THE ROWS THAT CHOSE IT, exactly as a mix builds a case over the
   * rows it won. Every entry used to be built over the whole run and the values that landed on
   * rows belonging to another branch were dropped, so a {@code <mix percent="20,80">} inside
   * {@code <case is="Male">} apportioned its 20% across all the rows rather than across the men.
   * Measured over 100 runs of 10 rows split 5/5: 0, 1 or 2 survivors, and 23 runs with none at
   * all, where the config plainly asked for one man in five.
   *
   * <p>A row with no match and no default is empty — which is a value, not a failure: a country
   * with no currency listed simply has none here.
   */
  private static String[] switchValues(
      Config.Switch spec,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      Config config,
      long nowMillis,
      Path baseDir,
      Map<String, RowLinkPlan> rowLinks,
      Map<String, String[]> columns,
      String name,
      Map<String, PerRow.ExactLayout> layouts,
      Map<String, Long[]> instants,
      boolean wholeRun) {
    // Group the rows by branch BEFORE generating: the subject's whole column is already here.
    String[] subject = columns.get(spec.on());
    List<List<Integer>> entryRows = new ArrayList<>(spec.entries().size());
    for (int e = 0; e < spec.entries().size(); e++) {
      entryRows.add(new ArrayList<>());
    }
    List<Integer> fallbackRows = new ArrayList<>();
    for (int i = 0; i < count; i++) {
      String key = subject == null || subject[i] == null ? "" : subject[i];
      int picked = -1;
      for (int e = 0; e < spec.entries().size(); e++) {
        if (spec.entries().get(e).keys().contains(key)) {
          picked = e;
          break;
        }
      }
      (picked < 0 ? fallbackRows : entryRows.get(picked)).add(i);
    }

    String[] out = new String[count];
    for (int e = 0; e < spec.entries().size(); e++) {
      Config.SwitchEntry entry = spec.entries().get(e);
      place(
          entry.value(), entryRows.get(e),
          branchRanks(spec.on(), entry.keys(), entryRows.get(e), layouts),
          name + "#sw" + e, count, prng, packs, config, nowMillis, baseDir, rowLinks, out,
          columns, instants, wholeRun);
    }
    if (spec.fallback() != null) {
      // <default> holds the rows no entry matched — a complement, which no layout enumerates.
      place(
          spec.fallback(), fallbackRows, null, name + "#swdef", count, prng, packs, config,
          nowMillis, baseDir, rowLinks, out, columns, instants, wholeRun);
    }
    return out;
  }

  /**
   * A {@code <switch>} written inside a {@code <case>} — the nested form.
   *
   * <p>It looks its subject up over THE ROWS OF THE BRANCH IT SITS IN. {@code stream} already
   * carries those rows and this part's name, so position {@code i} here is the same cell the
   * streaming engine resolves at the absolute row.
   *
   * <p>A branch of a nested switch is never RANKED: its rows are an intersection of two
   * partitions — the enclosing branch's and the inner subject's — and the streaming engines
   * cannot number an intersection one row at a time. A branch that declares a share is refused
   * there, the router sends the config here, and the quota goes over the branch's own rows. One
   * that declares none is built over the enclosing branch's rows, which is what the streaming
   * engines do.
   */
  private static List<String> nestedSwitchValues(
      Config.Switch spec,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      Config config,
      long nowMillis,
      Path baseDir,
      Map<String, RowLinkPlan> rowLinks,
      PerRow.Stream stream,
      Map<String, String[]> columns) {
    String streamId = stream == null ? "" : stream.id();
    String[] subject = columns.get(spec.on());
    List<List<Integer>> entryPositions = new ArrayList<>();
    for (int e = 0; e < spec.entries().size(); e++) {
      entryPositions.add(new ArrayList<>());
    }
    List<Integer> fallbackPositions = new ArrayList<>();
    for (int i = 0; i < count; i++) {
      int row = stream == null ? i : stream.rowAt(i);
      String key = subject == null || row >= subject.length || subject[row] == null
          ? ""
          : subject[row];
      int picked = -1;
      for (int e = 0; e < spec.entries().size(); e++) {
        if (spec.entries().get(e).keys().contains(key)) {
          picked = e;
          break;
        }
      }
      (picked < 0 ? fallbackPositions : entryPositions.get(picked)).add(i);
    }

    String[] out = new String[count];
    Arrays.fill(out, "");
    for (int e = 0; e < spec.entries().size(); e++) {
      placeNested(
          spec.entries().get(e).value(), entryPositions.get(e), streamId + "#sw" + e, count, prng,
          packs, config, nowMillis, baseDir, rowLinks, stream, out, columns);
    }
    if (spec.fallback() != null) {
      placeNested(
          spec.fallback(), fallbackPositions, streamId + "#swdef", count, prng, packs, config,
          nowMillis, baseDir, rowLinks, stream, out, columns);
    }
    return Arrays.asList(out);
  }

  /** One branch of a nested switch, over the positions that chose it. */
  private static void placeNested(
      Config.Case body,
      List<Integer> positions,
      String streamId,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      Config config,
      long nowMillis,
      Path baseDir,
      Map<String, RowLinkPlan> rowLinks,
      PerRow.Stream stream,
      String[] out,
      Map<String, String[]> columns) {
    if (positions.isEmpty()) {
      return;
    }
    if (!caseCarriesShare(body)) {
      List<String> whole =
          caseValues(
              body, count, prng, packs, config, nowMillis, baseDir, rowLinks,
              // A formula or a date offset in it computes only the rows picked. The enclosing
              // case's rows and population indices stay: the branch is that case, renamed.
              (stream == null
                      ? new PerRow.Stream(config.seed(), streamId, null)
                      : stream.named(streamId))
                  .keeping(keptRows(positions, stream)),
              columns);
      for (int i : positions) {
        out[i] = whole.get(i);
      }
      return;
    }
    List<Integer> rows = new ArrayList<>(positions.size());
    for (int i : positions) {
      rows.add(stream == null ? i : stream.rowAt(i));
    }
    List<String> values =
        caseValues(
            body, positions.size(), prng, packs, config, nowMillis, baseDir, rowLinks,
            stream == null
                ? new PerRow.Stream(config.seed(), streamId, rows)
                : stream.over(streamId, rows, null),
            columns);
    for (int local = 0; local < positions.size(); local++) {
      out[positions.get(local)] = values.get(local);
    }
  }

  /**
   * One switch branch over its own rows.
   *
   * <p>A branch no row chose draws nothing: a quota over zero rows is not a quota.
   *
   * <p>{@code pops} is each row's population index as the STREAMING engine numbers it — its rank
   * in the subject's deck — and the rows stay in row order. {@code null} when they cannot be
   * numbered, and then the branch is built over the whole run and read at the row — which is what
   * the streaming engine does with such a branch, and the two must agree.
   */
  private static void place(
      Config.Case body,
      List<Integer> rows,
      List<Integer> pops,
      String streamId,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      Config config,
      long nowMillis,
      Path baseDir,
      Map<String, RowLinkPlan> rowLinks,
      String[] out,
      Map<String, String[]> columns,
      Map<String, Long[]> instants,
      boolean wholeRun) {
    if (rows.isEmpty()) {
      return;
    }
    PerRow.Stream base =
        new PerRow.Stream(config.seed(), streamId, null, false, null, null, null, wholeRun);
    if (pops == null) {
      if (!caseCarriesShare(body)) {
        // The streaming engines cannot number the rows of a multi-key branch or of <default>, so
        // they build those over the whole run and read the row they want. This engine has to do
        // the same or the two would answer differently on a config neither of them refuses.
        List<String> whole =
            caseValues(
                body, count, prng, packs, config, nowMillis, baseDir, rowLinks,
                // A formula or a date offset in it computes only the rows picked.
                base.withInstants(instants).keeping(rows),
                columns);
        for (int row : rows) {
          out[row] = whole.get(row);
        }
        return;
      }
      // It declares a share, so the streaming engines refuse it and the router sends the whole
      // config here: no other engine will ever produce this column, and it is free to be exact.
      // The quota goes over the branch's OWN rows, in row order.
      List<String> exact =
          caseValues(
              body, rows.size(), prng, packs, config, nowMillis, baseDir, rowLinks,
              base.over(streamId, rows, null).withInstants(instants), columns);
      for (int local = 0; local < rows.size(); local++) {
        out[rows.get(local)] = exact.get(local);
      }
      return;
    }
    List<String> values =
        caseValues(
            body, rows.size(), prng, packs, config, nowMillis, baseDir, rowLinks,
            base.over(streamId, rows, pops).withInstants(instants), columns);
    for (int local = 0; local < rows.size(); local++) {
      out[rows.get(local)] = values.get(local);
    }
  }

  /** The absolute rows behind {@code positions} of a build over {@code stream}. */
  private static List<Integer> keptRows(List<Integer> positions, PerRow.Stream stream) {
    List<Integer> rows = new ArrayList<>(positions.size());
    for (int i : positions) {
      rows.add(stream == null ? i : stream.rowAt(i));
    }
    return rows;
  }

  /** Does this {@code <case>} body declare a share that the denominator has to be right for? */
  private static boolean caseCarriesPercent(Config.Case body) {
    for (Config.CasePart part : body.parts()) {
      if (part.mix() != null
          && part.mix().percent() != null
          && !part.mix().percent().trim().isEmpty()) {
        return true;
      }
      String genPercent = part.gen() == null ? null : part.gen().attrs().get("percent");
      if (genPercent != null && !genPercent.trim().isEmpty()) {
        return true;
      }
    }
    return false;
  }

  /**
   * A share this engine deals over the branch's own rows: a percentage, or a weighted choice in an
   * advanced_regex. The streaming engines refuse the latter wherever it stands, so only this
   * engine needs to know about it.
   */
  private static boolean caseCarriesShare(Config.Case body) {
    if (caseCarriesPercent(body)) {
      return true;
    }
    for (Config.CasePart part : body.parts()) {
      if (part.gen() != null && IfBranchKey.genHasWeightedChoice(part.gen())) {
        return true;
      }
    }
    return false;
  }

  /**
   * The population index of each of a switch branch's rows, as the STREAMING engine numbers them,
   * or {@code null} when it cannot number them at all.
   *
   * <p>A branch keyed {@code Male} of {@code <switch on="Gender">} is the same subset as {@code
   * parent="Gender.Male"}, and both engines must deal a deck over it the same way: by each row's
   * rank in the subject's deck, which is what {@code orderedRows} computes for a child and what the
   * streaming engine's {@code childRankAt} hands out.
   *
   * <p>{@code null} for a multi-key entry ({@code US|CA|MX}): its rows are a union of subsets, and
   * ranks across a union do not compose from the per-value ranks.
   */
  private static List<Integer> branchRanks(
      String on, List<String> keys, List<Integer> rows, Map<String, PerRow.ExactLayout> layouts) {
    if (keys.size() != 1) {
      return null;
    }
    PerRow.ExactLayout plan = layouts.get(on);
    if (plan == null || !plan.values().contains(keys.get(0))) {
      return null;
    }
    return PerRow.subsetRanks(rows, plan);
  }

  /**
   * How an {@code if=} branch is dealt over the rows it took: {@code pops} is each row's
   * population index as the streaming engine numbers it, or null when the rows number themselves
   * in row order.
   */
  private record BranchSubset(List<Integer> pops) {}

  /**
   * The rows an {@code if=} branch is dealt over, or null when it is built over the whole run.
   *
   * <p>A branch keyed on ONE value of a plain list — {@code if="G == 'Male'"}, every branch before
   * it a test of the same column, no {@code parent=} — is the subset {@code parent="G.Male"}
   * names, and is numbered by each row's rank in G's deck, as a single-key {@code <case>} is. A
   * branch that carries a share and cannot be numbered so is dealt over its rows in row order:
   * the streaming engines refuse it and the router sends the config here, so no other engine
   * produces this column. Every other branch draws over the whole run, as it streams.
   */
  private static BranchSubset ifBranchSubset(
      List<Config.Branch> branches,
      int k,
      Config.Gen gen,
      List<Integer> rows,
      boolean underParent,
      Map<String, PerRow.ExactLayout> layouts,
      Map<String, String[]> columns) {
    IfBranchKey.Key key =
        underParent
            ? null
            : IfBranchKey.of(
                branches,
                k,
                name -> {
                  PerRow.ExactLayout layout = layouts == null ? null : layouts.get(name);
                  return layout == null ? null : layout.values();
                },
                name -> columns != null && columns.containsKey(name));
    PerRow.ExactLayout plan = key == null || layouts == null ? null : layouts.get(key.on());
    List<Integer> pops = plan == null ? null : PerRow.subsetRanks(rows, plan);
    if (pops != null) {
      return new BranchSubset(pops);
    }
    return IfBranchKey.genCarriesShare(gen) ? new BranchSubset(null) : null;
  }

  /**
   * A conditional sequence: the first branch whose condition holds wins.
   *
   * <p>Which branch takes each row is settled first; then each branch is built — over the rows it
   * took when it is keyed on one value or carries a share, over every row otherwise. A branch built
   * over every row keeps only the values that land on its rows. That is not waste to be optimised
   * away — the draws such a branch takes are keyed by the row, as the streaming engine keys them,
   * and building only the winning rows would number them differently there.
   */
  private static List<String> conditional(
      Config.SequenceSpec spec,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      Config config,
      long nowMillis,
      Path baseDir,
      Map<String, RowLinkPlan> rowLinks,
      Map<String, String[]> columns,
      Map<String, Long[]> instants,
      boolean[] parentMask,
      Map<String, PerRow.ExactLayout> layouts,
      boolean wholeRun) {
    if (count == 0) {
      return List.of();
    }
    // Each branch draws under its OWN stream — `Name#if0`, `Name#if1` — the ids the
    // streaming engine gives them. They used to take the run's shared PRNG, which made a
    // branch's values depend on how many draws the columns before it had made, so the same
    // config and seed produced different data here than when streaming.
    //
    // Which branch takes each row is decided by the conditions alone, so it is settled BEFORE
    // any branch is built: a formula or a date offset in a branch then computes only the rows it
    // won (see PerRow.Stream#keeping), and the other branches know their rows (below).
    // `parent=` is one more question about the row, asked before the branches: a row outside the
    // parent's rows takes no branch, so its value, flags and constant fields stay empty, as every
    // child's do. A branch under `parent=` is never keyed on one value, so a row inside keeps the
    // value it has without a parent unless the branch carries a share.
    int[] winners = new int[count];
    List<List<Integer>> won = new ArrayList<>();
    for (int b = 0; b < spec.branches().size(); b++) {
      won.add(new ArrayList<>());
    }
    for (int i = 0; i < count; i++) {
      int winner = -1;
      for (int b = 0; parentMask[i] && b < spec.branches().size(); b++) {
        String condition = spec.branches().get(b).ifExpr();
        if (condition == null || condition(condition, columns, i)) {
          winner = b;
          break;
        }
      }
      winners[i] = winner;
      if (winner >= 0) {
        won.get(winner).add(i);
      }
    }
    // A branch is dealt over the rows it takes — numbered by their rank in the subject's deck when
    // it is keyed on one value, which is how the streaming engine numbers them, or in row order
    // when it carries a share no streaming engine can number (the router sends those configs
    // here). Any other branch still draws over the whole run, where the streaming engine puts it.
    boolean underParent = spec.parent() != null && !spec.parent().isEmpty();
    List<List<String>> built = new ArrayList<>();
    List<String> flagNames = new ArrayList<>();
    List<boolean[]> flags = new ArrayList<>();
    for (int b = 0; b < spec.branches().size(); b++) {
      Config.Gen gen = spec.branches().get(b).gen();
      boolean[] spiked = new boolean[count];
      String streamId = spec.name() + "#if" + b;
      PerRow.Stream branchStream =
          new PerRow.Stream(config.seed(), streamId, null, false, null, null, null, wholeRun)
              .withInstants(instants);
      List<Integer> rows = won.get(b);
      BranchSubset subset =
          BranchDerived.isRowLocal(gen)
              ? null
              : ifBranchSubset(spec.branches(), b, gen, rows, underParent, layouts, columns);
      if (subset != null) {
        List<String> values = new ArrayList<>(java.util.Collections.nCopies(count, ""));
        if (!rows.isEmpty()) {
          boolean[] spikedAt = new boolean[rows.size()];
          List<String> produced =
              columnValues(
                  gen,
                  rows.size(),
                  prng,
                  packs,
                  config,
                  nowMillis,
                  baseDir,
                  rowLinks,
                  branchStream.over(streamId, rows, subset.pops()),
                  spikedAt,
                  null,
                  columns == null ? null : Siblings.of(columns));
          for (int p = 0; p < rows.size(); p++) {
            String value = p < produced.size() ? produced.get(p) : null;
            values.set(rows.get(p), value == null ? "" : value);
            spiked[rows.get(p)] = spikedAt[p];
          }
        }
        built.add(values);
      } else {
        if (BranchDerived.isRowLocal(gen)) {
          branchStream = branchStream.keeping(rows);
        }
        built.add(
            columnValues(
                gen,
                count,
                prng,
                packs,
                config,
                nowMillis,
                baseDir,
                rowLinks,
                branchStream,
                spiked,
                null,
                columns == null ? null : Siblings.of(columns)));
      }
      String declared = gen.attrs().get("anomaly_flag");
      flagNames.add(declared == null || declared.trim().isEmpty() ? null : declared.trim());
      flags.add(spiked);
    }

    // One column per DISTINCT name: branches sharing anomaly_flag="IsOutlier" share the
    // column, which is the point of writing it on each branch.
    Map<String, String[]> flagColumns = new LinkedHashMap<>();
    for (String name : flagNames) {
      if (name != null) {
        flagColumns.computeIfAbsent(name, key -> new String[count]);
      }
    }

    List<String> out = new ArrayList<>(count);
    for (int i = 0; i < count; i++) {
      int winner = winners[i];
      // No branch matched: the row is not covered, so neither the value nor any claim
      // about it exists — every flag column stays null here, masked like the value.
      out.add(winner < 0 ? null : built.get(winner).get(i));
      if (winner < 0) {
        continue;
      }
      for (Map.Entry<String, String[]> entry : flagColumns.entrySet()) {
        // A covered row always has an answer. `false` — not empty — when the branch that
        // produced it cannot spike at all, because "no outlier" is the truth about that
        // row and a detector scored against the column needs it stated, not left blank.
        boolean spiked =
            entry.getKey().equals(flagNames.get(winner)) && flags.get(winner)[i];
        entry.getValue()[i] = spiked ? "true" : "false";
      }
    }
    columns.putAll(flagColumns);
    // A constant field is the same text on every row, whichever branch fired or none, as a
    // constant is in any body — and it costs no draw. Outside the parent's rows it is empty.
    if (spec.constants() != null) {
      for (Config.Constant constant : spec.constants()) {
        String[] column = new String[count];
        for (int i = 0; i < count; i++) {
          column[i] = parentMask[i] ? constant.text() : null;
        }
        columns.put(spec.name() + "." + constant.name(), column);
      }
    }
    return out;
  }

  /**
   * The passes that run over a finished column, in this order: outliers, then blanks, then
   * formatting.
   *
   * <p>The order is the contract. Spiking after blanking would multiply an empty string, and
   * formatting before either would format a value that is about to be replaced.
   */
  /**
   * One generator's finished values for a whole column, keyed the way the streaming engine keys
   * them.
   *
   * <p>Three shapes, and which one applies is the streaming engine's own split: a LISTED column —
   * a {@code text} list, a weighted file column, a weighted pack — is laid out exactly over the
   * rows and permuted, never picked per row; an independent generator is built ROW BY ROW off
   * {@code (seed, streamId, row)}, with the modifiers applied inside that loop so {@code anomaly=}
   * spends the row's own draw; everything else keeps the older shape.
   *
   * <p>Without a {@code stream} — an inline generator, a nested pack body — all three collapse to
   * the last, which is what those callers want.
   */
  private static List<String> columnValues(
      Config.Gen gen,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      Config config,
      long nowMillis,
      Path baseDir,
      Map<String, RowLinkPlan> rowLinks,
      PerRow.Stream stream,
      boolean[] anomalyFlags,
      Map<String, PerRow.ExactLayout> layouts,
      Siblings siblings) {
    return columnValues(
        gen, count, prng, packs, config, nowMillis, baseDir, rowLinks, stream, anomalyFlags,
        layouts, null, siblings);
  }

  /**
   * A repeating generator's cells — a LIST per row — wherever the generator is written.
   *
   * <p>A {@code <gen>} inside a {@code <switch>} or {@code <mix>} branch repeats exactly as one
   * at the top of a sequence. Only the sequence level used to reach the repeat code, so a
   * branch's {@code repeat="1..3"} came out as one value a row on this engine — and on this engine
   * alone, since the streaming one and the reference build the branch with the same code as any
   * other column.
   */
  static List<String> repeatValues(
      Config.Gen gen,
      Repeat.Spec repeat,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      Config config,
      long nowMillis,
      Path baseDir,
      Map<String, RowLinkPlan> rowLinks,
      PerRow.Stream stream,
      Siblings siblings,
      List<String> flagTextOut) {
    // order="sequential" with a fixed repeat: the row's values are decided by its position — its
    // population index — so none of the deals below apply: nothing to deal and nothing to draw.
    List<String> walked =
        walkedRepeat(gen, repeat, count, prng, packs, baseDir, stream, flagTextOut);
    if (walked != null) {
      return walked;
    }
    Config.Gen element = new Config.Gen(gen.type(), Repeat.without(gen.attrs()));
    // A listed column deals every element of every row from one deck and reads the slots the
    // length deck gave the row; anything drawn takes one sub-stream per element. Which of the two
    // is the streaming engine's own split. A build with no column of its own — an inline generator
    // inside a pack body — keys both decks by a draw and takes the same road.
    PerRow.Draws draws = PerRow.layoutDraws(stream, count, prng);
    Listed listed = listedValues(gen, packs, config, baseDir);
    if (listed != null) {
      return RepeatKeyed.buildLayout(
          repeat,
          listed.values(),
          listed.weights(),
          count,
          stream,
          draws.seed(),
          draws.id(),
          elementModifier(gen, repeat, draws.seed(), draws.id()),
          flagTextOut == null
              ? null
              : RepeatKeyed.elementFlag(gen.attrs(), repeat, draws.seed(), draws.id()),
          flagTextOut);
    }
    return RepeatKeyed.buildDraws(
        repeat,
        count,
        stream,
        draws.seed(),
        draws.id(),
        gen.type(),
        // One element of ONE row, told which row and which element stream it is, as the streaming
        // engine's one-row build is: a pack body seeds itself from them, and a distribution reads
        // its parameter off the row. Without them every element seeded a pack body alike — one
        // e-mail address repeated down the column — and a parameter naming a sibling had no row to
        // read.
        (row, elementId, elementPrng, flag) -> {
          List<String> done =
              finish(
                  generate(
                      element, 1, elementPrng, packs, config, nowMillis, baseDir, rowLinks, null,
                      siblings, position -> row, elementId, true),
                  element.attrs(),
                  elementPrng,
                  flag);
          return done.isEmpty() ? "" : done.get(0);
        },
        flagTextOut);
  }

  /**
   * The elements of a row of the walk a fixed {@code repeat="N"} rides, or {@code null} when this
   * is not that column.
   *
   * <p>Both engines ask the same question here, so neither spells the condition out and they
   * cannot drift apart on which configs are walked; and both apply {@code missing=}, {@code
   * anomaly=} and the formatting layer to these elements one by one, as every other repeating
   * column does. The function takes the row's population index.
   */
  static java.util.function.IntFunction<List<String>> walkedElements(
      Config.Gen gen, Repeat.Spec spec, Path baseDir, DataPacks packs) {
    if (spec == null || spec.min() != spec.max()) {
      return null;
    }
    if (!"text".equals(gen.type()) && !"file".equals(gen.type())) {
      return null;
    }
    if (!"sequential".equals(gen.attrs().get("order"))) {
      return null;
    }
    List<String> list =
        "file".equals(gen.type())
            ? FileGen.load(gen.attrs(), baseDir, packs.dataRoots())
            : splitText(gen.attrs().getOrDefault("value", ""));
    boolean cycle = !"false".equals(gen.attrs().get("cycle"));
    int n = spec.max();
    return at -> sequentialRow(list, at, n, cycle);
  }

  /**
   * A fixed {@code repeat="N"} riding {@code order="sequential"}, on the in-memory engine, or
   * {@code null} when this is not that column.
   *
   * <p>Each element takes {@code missing=}, {@code anomaly=} and the formatting layer on its own
   * and is labelled on its own, off the same {@code #miss}/{@code #anom} draws the streaming engine
   * reads. The walk used to be returned joined and untouched: every modifier was ignored here,
   * while the streaming engine blanked or re-cased the whole cell and never spiked it.
   */
  private static List<String> walkedRepeat(
      Config.Gen gen,
      Repeat.Spec spec,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      Path baseDir,
      PerRow.Stream stream,
      List<String> flagTextOut) {
    java.util.function.IntFunction<List<String>> elementsAt =
        walkedElements(gen, spec, baseDir, packs);
    if (elementsAt == null) {
      return null;
    }
    java.util.function.IntFunction<List<String>> plain =
        i -> elementsAt.apply(stream == null ? i : stream.popAt(i));
    boolean wantsModifier = elementModifier(gen, spec, "", "") != null;
    boolean wantsFlag =
        flagTextOut != null && RepeatKeyed.elementFlag(gen.attrs(), spec, "", "") != null;
    List<String> out = new ArrayList<>(count);
    // Nothing to apply: no draw is taken, so a walk without modifiers is exactly what it was.
    if (!wantsModifier && !wantsFlag) {
      for (int i = 0; i < count; i++) {
        out.add(Repeat.join(plain.apply(i), spec));
      }
      return out;
    }
    PerRow.Draws draws = PerRow.layoutDraws(stream, count, prng);
    RepeatKeyed.Modifier modify = elementModifier(gen, spec, draws.seed(), draws.id());
    RepeatKeyed.ElementFlag flag =
        flagTextOut == null
            ? null
            : RepeatKeyed.elementFlag(gen.attrs(), spec, draws.seed(), draws.id());
    for (int i = 0; i < count; i++) {
      int row = stream == null ? i : stream.rowAt(i);
      List<String> raws = plain.apply(i);
      List<String> parts = new ArrayList<>(raws.size());
      for (int k = 0; k < raws.size(); k++) {
        parts.add(modify == null ? raws.get(k) : modify.apply(row, raws.get(k), k));
      }
      out.add(Repeat.join(parts, spec));
      if (flag != null) {
        List<String> marks = new ArrayList<>(raws.size());
        for (int k = 0; k < raws.size(); k++) {
          marks.add(String.valueOf(flag.at(row, raws.get(k), k)));
        }
        flagTextOut.add(String.join(spec.separator(), marks));
      }
    }
    return out;
  }

  /** {@link #columnValues}, also keeping the instants behind a date column some offset reads. */
  private static List<String> columnValues(
      Config.Gen gen,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      Config config,
      long nowMillis,
      Path baseDir,
      Map<String, RowLinkPlan> rowLinks,
      PerRow.Stream stream,
      boolean[] anomalyFlags,
      Map<String, PerRow.ExactLayout> layouts,
      List<Long> instants,
      Siblings siblings) {
    // A formula or a date offset in a branch reads the row's own columns; it has nothing to lay
    // out and nothing of the per-row draw below to share.
    if (BranchDerived.isRowLocal(gen)) {
      return BranchDerived.values(gen, count, prng, config.locale(), stream, siblings, instants);
    }
    Repeat.Spec repeat = Repeat.parse(gen.attrs());
    if (repeat != null) {
      return repeatValues(
          gen, repeat, count, prng, packs, config, nowMillis, baseDir, rowLinks, stream, siblings,
          null);
    }
    List<NumberGen.LengthChoice> lengths =
        "number".equals(gen.type()) ? NumberGen.weightedLengthChoices(gen.attrs()) : null;
    if (lengths != null) {
      // The digits come back bare and the modifiers are applied ONCE, over the column, keyed the
      // way the streaming engines key them.
      return finishKeyed(
          numberLengthValues(
              gen, lengths, count, prng, packs, config, nowMillis, baseDir, rowLinks, stream,
              siblings),
          gen, prng, anomalyFlags, stream,
          siblings == null ? null : new Neighbours(siblings, null));
    }
    if (stream == null) {
      return finish(
          generate(
              gen, count, prng, packs, config, nowMillis, baseDir, rowLinks, instants, siblings,
              null),
          gen.attrs(),
          prng,
          anomalyFlags,
          instants,
          siblings == null ? null : new Neighbours(siblings, null));
    }

    Listed listed = listedValues(gen, packs, config, baseDir);
    if (listed != null) {
      return finishKeyed(
          PerRow.exactTextLayout(listed.values(), listed.weights(), count, stream, layouts, prng),
          gen,
          prng,
          anomalyFlags,
          stream,
          siblings == null ? null : new Neighbours(siblings, null));
    }

    // `sample="exact"` on a quantile read is a PLAN, like the layout above: every row takes its
    // own stratum of the sorted sample, dealt from a deck keyed by the column. Built a row at a
    // time it would have no column to key the deck by.
    if ("file".equals(gen.type())
        && Quantile.isQuantile(gen.attrs())
        && Quantile.isExactSample(gen.attrs())) {
      return finishKeyed(
          generate(
              gen, count, prng, packs, config, nowMillis, baseDir, rowLinks, null, siblings,
              stream::rowAt, stream.id(), stream.oneRow(), stream),
          gen, prng, anomalyFlags, stream,
          siblings == null ? null : new Neighbours(siblings, null));
    }

    // Two types the streaming engine builds INLINE: the value follows the position, and only the
    // one draw that perturbs it is keyed by the row.
    if ("timeseries".equals(gen.type())) {
      return finishKeyed(
          timeseriesKeyed(gen.attrs(), count, stream), gen, prng, anomalyFlags, stream,
          siblings == null ? null : new Neighbours(siblings, null));
    }
    if ("pattern".equals(gen.type())) {
      return finishKeyed(
          patternKeyed(gen.attrs(), count, config.count(), baseDir, stream), gen, prng, anomalyFlags,
          stream,
          siblings == null ? null : new Neighbours(siblings, null));
    }

    // A weighted choice inside an advanced_regex — `(?%{RU:70|US:20|DE:10})` — is a quota over the
    // column like any other share. Decided one row at a time it awards every row to the largest
    // share: 100% RU, not 70/20/10.
    boolean weighted =
        weightedTemplatePack(gen, packs, config) != null
            || plainListedValues(gen, packs, config, baseDir) != null
            || ("advanced_regex".equals(gen.type())
                && AdvancedRegexGen.hasWeightedChoice(gen.attr("value", "")));
    if (PerRow.perRowBuildable(
        gen, count, weighted, packNeedsWholeColumn(gen, packs, config), stream.oneRow())) {
      List<String> out = new ArrayList<>(count);
      for (int i = 0; i < count; i++) {
        Prng.Sfc32 rowPrng = PerRow.rowGenerator(stream, stream.rowAt(i));
        final int here = stream.rowAt(i);
        boolean[] one = new boolean[1];
        // One row's instant lands in its own scratch: the inner call knows nothing of `i`, and a
        // later `missing=` pass has to line up with the values it just blanked.
        List<Long> scratch = instants == null ? null : new ArrayList<>(1);
        List<String> done =
            finish(
                generate(
                    gen, 1, rowPrng, packs, config, nowMillis, baseDir, rowLinks, scratch,
                    siblings, position -> here, stream.id(), true),
                gen.attrs(),
                rowPrng,
                one,
                scratch,
                // One value, on ONE row of the run — so the view carries that row rather than
                // letting position 0 read row 0 of every sibling.
                siblings == null ? null : new Neighbours(siblings, position -> here));
        out.add(done.isEmpty() ? "" : done.get(0));
        if (anomalyFlags != null && i < anomalyFlags.length) {
          anomalyFlags[i] = one[0];
        }
        if (instants != null) {
          instants.add(scratch != null && !scratch.isEmpty() ? scratch.get(0) : null);
        }
      }
      return out;
    }

    // The sink goes in here too. A walked date — order="sequential" — is never built a row at a
    // time, so every top-level one lands on this path; handed null, it kept no instant, the
    // offset measuring from it found none and read its TEXT instead, and a format= that printed
    // only the day put every offset at midnight. The reference passes its sink on this path.
    List<String> whole =
        generate(
            gen, count, prng, packs, config, nowMillis, baseDir, rowLinks, instants, siblings,
            // INHERITED, not false: this is the whole-column path, but a pack body built for
            // one row runs its own sequences through it, and those are still one row of the run.
            // Flattened to false, a nested pack body lost the row from its seed — the domain
            // half of every generated e-mail moved.
            stream::rowAt, stream.id(), stream.oneRow(), stream);
    Neighbours neighbours = siblings == null ? null : new Neighbours(siblings, null);
    // The instant behind any cell `missing=` blanks is cleared with it, keyed or not: a walked
    // date is laid out over the column like any other, so its modifiers come off the keyed
    // streams too.
    return finishKeyed(whole, gen, prng, anomalyFlags, stream, neighbours, instants);
  }

  /**
   * {@link #finish}, with the two modifier draws taken from the column's own {@code #anom} and
   * {@code #miss} streams whenever the streaming engines take them from there — see {@link
   * PerRow#keysModifierDraws}.
   */
  private static List<String> finishKeyed(
      List<String> values,
      Config.Gen gen,
      Prng.Sfc32 prng,
      boolean[] anomalyFlags,
      PerRow.Stream stream,
      Neighbours cols) {
    return finishKeyed(values, gen, prng, anomalyFlags, stream, cols, null);
  }

  private static List<String> finishKeyed(
      List<String> values,
      Config.Gen gen,
      Prng.Sfc32 prng,
      boolean[] anomalyFlags,
      PerRow.Stream stream,
      Neighbours cols,
      List<Long> instants) {
    return PerRow.keysModifierDraws(gen, stream)
        ? finishWith(values, gen.attrs(), anomalyFlags, stream, cols, instants)
        : finish(values, gen.attrs(), prng, anomalyFlags, instants, cols);
  }

  /**
   * {@link #finish}, with the anomaly and missing draws taken from a stream rather than in order,
   * also clearing the instant behind any cell {@code missing=} blanked.
   */
  private static List<String> finishWith(
      List<String> values,
      Map<String, String> attrs,
      boolean[] anomalyFlags,
      PerRow.Stream stream,
      Neighbours cols,
      List<Long> instants) {
    List<String> out = new ArrayList<>(values);

    Imperfections.Anomaly anomaly = Imperfections.parseAnomaly(attrs);
    if (anomaly != null) {
      for (int i = 0; i < out.size(); i++) {
        boolean selected =
            anomaly.probability() > 0
                && PerRow.purposeDraw(stream, "#anom", stream.rowAt(i)) < anomaly.probability();
        // What happened, not what was selected: a selected word, or a 0 the factor leaves at 0,
        // prints as it was, and a flag beside it would label a spike that never landed — see
        // `Imperfections.spikeOf`.
        String outlier = selected ? Imperfections.spikeOf(out.get(i), anomaly.factor()) : null;
        if (anomalyFlags != null && i < anomalyFlags.length) {
          anomalyFlags[i] = outlier != null;
        }
        if (outlier != null) {
          out.set(i, outlier);
        }
      }
    }

    Imperfections.Missing missing = Imperfections.parseMissing(attrs);
    if (missing != null && missing.probability() > 0) {
      Siblings read = cols == null ? null : cols.siblings();
      for (int i = 0; i < out.size(); i++) {
        // The eligibility test comes BEFORE the draw — see `applyMissing`.
        if (!missingRowEligible(missing.when(), read, stream.rowAt(i), out.get(i))) {
          continue;
        }
        if (PerRow.purposeDraw(stream, "#miss", stream.rowAt(i)) < missing.probability()) {
          out.set(i, missing.token());
          // A blanked cell has no spike left to label. `anomaly_flag` is the ground truth an
          // outlier detector is scored against, and the anomalies page promises the flag and the
          // spike "can never disagree".
          if (anomalyFlags != null && i < anomalyFlags.length) {
            anomalyFlags[i] = false;
          }
          // Nor a date for an offset to measure from.
          if (instants != null && i < instants.size()) {
            instants.set(i, null);
          }
        }
      }
    }

    return formatValues(out, attrs);
  }

  /**
   * {@code <gen type="number" length="2,10-12" percent="85,15">}: the length GROUP is dealt from
   * a deck, the digits are the row's own draw.
   *
   * <p>The deck is keyed by {@code <streamId>#lenpct} and read at the row's population index,
   * exactly as the streaming engine reads it; the digits come from the row's seekable stream
   * through the same one-row build the streaming engine runs on the gen pinned to that group.
   * Without a column of its own (an inline build), the key comes from the PRNG and the digits
   * follow it in order.
   *
   * <p>The digits come back bare: {@code anomaly=}, {@code missing=}, {@code mask=} and {@code
   * case=} are the caller's, applied once over the column ({@link NumberGen#pinLength} drops them).
   */
  private static List<String> numberLengthValues(
      Config.Gen gen,
      List<NumberGen.LengthChoice> lengths,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      Config config,
      long nowMillis,
      Path baseDir,
      Map<String, RowLinkPlan> rowLinks,
      PerRow.Stream stream,
      Siblings siblings) {
    PerRow.Draws draws = PerRow.layoutDraws(stream, count, prng);
    PerRow.Deal deal =
        PerRow.layoutDeal(
            stream,
            count,
            Deck.percentWeights(gen.attrs().get("percent"), lengths.size()),
            new PerRow.Draws(draws.seed(), draws.id() + "#lenpct"));
    boolean keyed = stream != null && draws.id().equals(stream.id()) && stream.seed() != null;
    List<String> out = new ArrayList<>(count);
    for (int i = 0; i < count; i++) {
      NumberGen.LengthChoice group =
          lengths.get(deal.deck().categoryAt(deal.at().applyAsLong(i)));
      Config.Gen pinned = new Config.Gen(gen.type(), NumberGen.pinLength(gen.attrs(), group));
      final int row = stream == null ? i : stream.rowAt(i);
      Prng.Sfc32 draw = keyed ? Seekable.generator(draws.seed(), draws.id(), row) : prng;
      List<String> done =
          generate(
              pinned, 1, draw, packs, config, nowMillis, baseDir, rowLinks, null, siblings,
              position -> row, stream == null ? "" : stream.id(), true);
      out.add(done.isEmpty() ? "" : done.get(0));
    }
    return out;
  }

  /** A value list and the integer weights of the deck it is dealt from. */
  private record Listed(List<String> values, long[] weights) {}

  /** The value list and the shares a column lays out, when its values are LISTED. */
  private static Listed listedValues(
      Config.Gen gen, DataPacks packs, Config config, Path baseDir) {
    Listed listed = listedWeightedOrText(gen, packs, config, baseDir);
    if (listed != null) {
      return listed;
    }
    // A PLAIN pack and a PLAIN file list take the same road as a plain text list: laid out in
    // equal shares over the column and permuted, not picked row by row. A per-row pick leaves
    // every value's count to chance, and inside a <uniq> that chance decided whether the run
    // collects.
    List<String> plain = plainListedValues(gen, packs, config, baseDir);
    return plain == null ? null : new Listed(plain, Deck.equalWeights(plain.size()));
  }

  /** The weighted-or-text half of {@link #listedValues}. */
  private static Listed listedWeightedOrText(
      Config.Gen gen, DataPacks packs, Config config, Path baseDir) {
    if ("sequential".equals(gen.attrs().get("order"))) {
      return null;
    }
    if (gen.attrs().containsKey("weight")) {
      // `row=` links whole rows of the file; the choice is not this column's.
      if (trimToNull(gen.attrs().get("row")) != null) {
        return null;
      }
      FileGen.Weighted weighted = FileGen.loadWeighted(gen.attrs(), baseDir, packs.dataRoots());
      return weighted == null ? null : new Listed(weighted.values(), weighted.weights());
    }
    Listed pack = weightedTemplatePack(gen, packs, config);
    if (pack != null) {
      return pack;
    }
    if (!"text".equals(gen.type())) {
      return null;
    }
    List<String> values = splitText(gen.attr("value", ""));
    return new Listed(values, Deck.percentWeights(gen.attr("percent", ""), values.size()));
  }

  /** The value list of a PLAIN pack or a PLAIN file — no weights, no rows, no quantile. */
  private static List<String> plainListedValues(
      Config.Gen gen, DataPacks packs, Config config, Path baseDir) {
    if ("template".equals(gen.type())) {
      String path = gen.attr("value", "");
      String locale = packLocale(gen, config);
      if (path.isEmpty() || !packs.exists(path, locale)) {
        return null;
      }
      DataPacks.Entry entry = packs.load(path, locale);
      if (entry.generator() != null || entry.weighted() || entry.values().isEmpty()) {
        return null;
      }
      return entry.values();
    }
    if ("file".equals(gen.type())
        && !"sequential".equals(gen.attrs().get("order"))
        && !gen.attrs().containsKey("weight")
        && trimToNull(gen.attrs().get("row")) == null
        && !Quantile.isQuantile(gen.attrs())) {
      try {
        List<String> values = FileGen.load(gen.attrs(), baseDir, packs.dataRoots());
        return values.isEmpty() ? null : values;
      } catch (RuntimeException e) {
        // An unreadable file is the row's failure to report, not the plan's.
        return null;
      }
    }
    return null;
  }

  /**
   * A {@code <gen type="template">} pointing at a pack that carries its own shares.
   *
   * <p>A synthetic address ({@code person.b_day} and its kind) is resolved inside the generator and
   * has no pack file behind it, so asking the registry would throw rather than answer.
   */
  /**
   * The locale a pack address resolves in: {@code local=} on the {@code <gen>} when it carries
   * one, the run's locale otherwise -- the same rule {@code <env local=>} follows.
   *
   * <p>Reading only the run's locale made a gen-level {@code local=} a NO-OP. Measured:
   * {@code <gen type="template" value="person.lastName" local="de"/>} gave Voigt/Riedel/Winkelmann
   * in the reference and {@code Smith Smith Smith} here. Not merely the wrong language --
   * {@code Smith} is the heaviest line of the weighted ENGLISH file, so the column came out a
   * CONSTANT, and {@code check} called it valid.
   */
  private static String packLocale(Config.Gen gen, Config config) {
    String local = gen.attrs().get("local");
    return local == null || local.isBlank() ? config.locale() : local;
  }

  private static Listed weightedTemplatePack(Config.Gen gen, DataPacks packs, Config config) {
    if (!"template".equals(gen.type())) {
      return null;
    }
    String path = gen.attr("value", "");
    String locale = packLocale(gen, config);
    if (path.isEmpty() || !packs.exists(path, locale)) {
      return null;
    }
    DataPacks.Entry entry = packs.load(path, locale);
    return entry.weighted() ? new Listed(entry.values(), entry.weights()) : null;
  }

  /**
   * Whether a pack GENERATOR apportions a share over the whole column. Its values are computed
   * rather than listed, so there is no list to lay out.
   */
  private static boolean packNeedsWholeColumn(Config.Gen gen, DataPacks packs, Config config) {
    if (!"template".equals(gen.type())) {
      return false;
    }
    String path = gen.attr("value", "");
    String locale = packLocale(gen, config);
    return !path.isEmpty()
        && packs.exists(path, locale)
        && packs.needsWholeColumn(path, locale);
  }

  /**
   * {@code <gen type="timeseries" noise=…>} keyed by the row.
   *
   * <p>The value follows the POSITION — a series read at a point of the run — while the noise
   * follows the ROW, on the dedicated {@code :ts} stream the streaming engine uses. Same two names,
   * same two uniforms, same series.
   */
  private static List<String> timeseriesKeyed(
      Map<String, String> attrs, int count, PerRow.Stream stream) {
    Timeseries.Spec spec = Timeseries.parse(attrs);
    boolean noisy = spec.hasNoise();
    // `noise_correlation` reads the rows before it through the ring — one draw a row while the
    // walk goes forward, which is all a sequential build ever asks for.
    Timeseries.Ring ring = new Timeseries.Ring();
    Timeseries.Draw draw =
        r -> {
          double[] u = Seekable.uniforms(stream.seed(), stream.id() + ":ts", r, 2);
          return Timeseries.standardNormal(u[0], u[1]);
        };
    List<String> out = new ArrayList<>(count);
    for (int i = 0; i < count; i++) {
      double z = 0;
      if (noisy) {
        final int row = stream.rowAt(i);
        z = Timeseries.correlatedNoise(spec, row, k -> ring.read(row, k, draw));
      }
      // Read at the ROW: inside a `parent=` child or a `<mix>` case, row 7 is still row 7 of the
      // run, not the 7th slot the subset was dealt.
      out.add(
          io.github.nickliapin.tdc.lib.Fixed.toFixed(
              Timeseries.valueAt(spec, stream.rowAt(i), z), spec.decimals()));
    }
    return out;
  }

  /**
   * {@code <gen type="pattern">} keyed by the row.
   *
   * <p>As with timeseries: the curve is read at the ROW, and so is the one draw that places the
   * value inside its band, on the streaming engine's {@code :pat} stream. A subset reads the run's
   * curve at its own rows, so the curve is stretched over the whole run ({@code total}), not over
   * the rows the subset was dealt.
   */
  private static List<String> patternKeyed(
      Map<String, String> attrs, int count, int total, Path baseDir, PerRow.Stream stream) {
    PatternGen gen = PatternGen.of(attrs, baseDir);
    boolean draws = gen.draws();
    int span = stream.rows() != null ? total : count;
    double denom = span > 1 ? span - 1 : 1;
    List<String> out = new ArrayList<>(count);
    for (int i = 0; i < count; i++) {
      double u =
          draws
              ? Seekable.uniforms(stream.seed(), stream.id() + ":pat", stream.rowAt(i), 1)[0]
              : 0;
      out.add(gen.valueAt(stream.rowAt(i) / denom, u));
    }
    return out;
  }

  /**
   * {@code anomaly=}, {@code missing=} and the formatting layer for ONE element of a repeating
   * LISTED column.
   *
   * <p>The two probability draws come off the row's {@code #anom} and {@code #miss} streams with a
   * budget of the row's maximum length, so element k always gets the same uniform however long its
   * row turned out to be.
   */
  private static RepeatKeyed.Modifier elementModifier(
      Config.Gen gen, Repeat.Spec spec, String seed, String streamId) {
    Imperfections.Anomaly anomaly = Imperfections.parseAnomaly(gen.attrs());
    Imperfections.Missing missing = Imperfections.parseMissing(gen.attrs());
    String mask = gen.attrs().get("mask");
    String caseName = gen.attrs().get("case");
    boolean hasAnomaly = anomaly != null && anomaly.probability() > 0;
    boolean hasMissing = missing != null && missing.probability() > 0;
    boolean hasFormat = mask != null || (caseName != null && Transforms.isCaseTransform(caseName));
    if (!hasAnomaly && !hasMissing && !hasFormat) {
      return null;
    }

    int budget = Math.max(1, spec.max());
    RepeatKeyed.ElementDraw anomalyAt =
        hasAnomaly ? RepeatKeyed.elementUniforms(seed, streamId, "#anom", budget) : null;
    RepeatKeyed.ElementDraw missingAt =
        hasMissing ? RepeatKeyed.elementUniforms(seed, streamId, "#miss", budget) : null;

    return (row, value, k) -> {
      String out = value;
      if (anomalyAt != null && anomalyAt.at(row, k) < anomaly.probability()) {
        out = Imperfections.spike(out, anomaly.factor());
      }
      if (missingAt != null && missingAt.at(row, k) < missing.probability()) {
        out = missing.token();
      }
      if (mask != null) {
        out = Mask.apply(mask, out);
      }
      if (caseName != null && Transforms.isCaseTransform(caseName)) {
        out = Transforms.applyCase(caseName, out);
      }
      return out;
    };
  }

  static List<String> finish(
      List<String> values, Map<String, String> attrs, Prng.Sfc32 prng, boolean[] anomalyFlags) {
    return finish(values, attrs, prng, anomalyFlags, null, null);
  }

  static List<String> finish(
      List<String> values,
      Map<String, String> attrs,
      Prng.Sfc32 prng,
      boolean[] anomalyFlags,
      Neighbours cols) {
    return finish(values, attrs, prng, anomalyFlags, null, cols);
  }

  /**
   * {@link #finish}, also clearing the instant behind any cell {@code missing=} blanked.
   *
   * <p>A blanked cell no longer shows the date it was built from, so a column measuring from this
   * one must find nothing there rather than produce a date on a row whose source says nothing.
   * {@code mask=}/{@code case=} change only the SPELLING, which is exactly what the instant
   * outlives.
   */
  static List<String> finish(
      List<String> values,
      Map<String, String> attrs,
      Prng.Sfc32 prng,
      boolean[] anomalyFlags,
      List<Long> instants,
      Neighbours cols) {
    List<String> out = new ArrayList<>(values);

    Imperfections.Anomaly anomaly = Imperfections.parseAnomaly(attrs);
    if (anomaly != null) {
      Imperfections.applyAnomaly(out, anomaly, prng, anomalyFlags);
    }
    Imperfections.Missing missing = Imperfections.parseMissing(attrs);
    if (missing != null) {
      List<String> before = new ArrayList<>(out);
      Imperfections.applyMissing(out, missing, prng, eligibleOf(missing, cols));
      if (instants != null) {
        for (int i = 0; i < Math.min(out.size(), instants.size()); i++) {
          if (!java.util.Objects.equals(out.get(i), before.get(i))) {
            instants.set(i, null);
          }
        }
      }
      // And the ground-truth flag goes with it, for the same reason. `anomaly_flag` is sold as
      // the label an outlier detector is scored against, and the anomalies page promises the flag
      // and the spike "can never disagree" — but a blanked cell HAS no spike to agree with.
      if (anomalyFlags != null) {
        for (int i = 0; i < Math.min(out.size(), anomalyFlags.length); i++) {
          if (!java.util.Objects.equals(out.get(i), before.get(i))) {
            anomalyFlags[i] = false;
          }
        }
      }
    }

    return formatValues(out, attrs);
  }

  /**
   * {@code case=} and {@code mask=}, which reach the same code the {@code |upper} and {@code
   * |mask:} filters do so the three ways of asking cannot drift apart.
   */
  private static List<String> formatValues(List<String> out, Map<String, String> attrs) {
    String mask = attrs.get("mask");
    if (mask != null) {
      out.replaceAll(v -> Mask.apply(mask, v));
    }
    String caseName = attrs.get("case");
    if (caseName != null && Transforms.isCaseTransform(caseName)) {
      out.replaceAll(v -> Transforms.applyCase(caseName, v));
    }
    return out;
  }

  /**
   * A column drawn from a named distribution.
   *
   * <p>Each row spends the same number of uniforms whatever the value turns out to be, which is
   * what keeps a row computable from its index. Rejection sampling would be simpler to write and
   * would break that.
   */
  private static List<String> distribute(
      Map<String, String> attrs,
      int count,
      Prng.Sfc32 prng,
      Siblings siblings,
      java.util.function.IntUnaryOperator rowAt) {
    List<String> dynamic = DistParams.expressionParams(attrs);
    Distribution.Spec fixed = dynamic.isEmpty() ? Distribution.parse(attrs) : null;
    List<String> out = new ArrayList<>(count);
    for (int i = 0; i < count; i++) {
      DistParams.Resolved resolved = null;
      if (fixed == null) {
        int row = rowAt == null ? i : rowAt.applyAsInt(i);
        resolved =
            DistParams.resolve(
                attrs,
                dynamic,
                row,
                name -> siblings != null && siblings.has().test(name),
                name -> siblings == null ? null : siblings.at().apply(name, row));
      }
      // Nothing to draw from, so nothing is drawn: the row comes out empty, which is what
      // `<gen type="formula">` does with the same input. One rule for "the source said nothing",
      // wherever the source is read.
      if (resolved != null && resolved.empty()) {
        // The uniforms are spent anyway. Otherwise blanking one cell would slide every value
        // after it, and a `parent=` filter would quietly rewrite the rest of the column.
        for (int d = 0; d < DistParams.draws(attrs); d++) {
          prng.next();
        }
        out.add("");
        continue;
      }
      Distribution.Spec spec =
          fixed != null ? fixed : Distribution.parse(resolved == null ? attrs : resolved.attrs());
      double[] uniforms = new double[spec.draws()];
      for (int d = 0; d < spec.draws(); d++) {
        uniforms[d] = Distribution.openUnit(prng.next());
      }
      out.add(Distribution.format(Distribution.sample(spec, uniforms), spec));
    }
    return out;
  }


  /**
   * One row link's plan: which line of the file each output row reads.
   *
   * <p>{@code lineAt} is asked by the ABSOLUTE row. A field under {@code parent=} or in a {@code
   * <mix>} case is still on that output row, so it reads the line its siblings read there. {@code
   * position} is the field's own index, read only by a plan drawn off a PRNG; {@code drawn} is set
   * then, to the number of positions every field on the link must hold.
   */
  private record RowLinkPlan(String sourceKey, LineAt lineAt, Integer drawn) {}

  /** The file line of an output row, given the row and the field's own position. */
  private interface LineAt {
    int at(int row, int position);
  }

  /**
   * What {@code missing_when=} reads when it names another column, and which row of the run
   * each position of the build sits on.
   *
   * <p>It rides the {@link Siblings} seam the distribution parameters already use, so the
   * in-memory engine answers from the columns it has built and the streaming engine from its
   * lazy registry, with neither learning about the other. {@code rows} of {@code null} means
   * the position IS the row, which is the whole-column case.
   */
  record Neighbours(Siblings siblings, java.util.function.IntUnaryOperator rows) {
    int rowAt(int position) {
      return rows == null ? position : rows.applyAsInt(position);
    }
  }

  /**
   * Is this row eligible to go missing? {@code true} for every row when there is no condition,
   * so an MCAR column costs no evaluation at all.
   *
   * <p>The scope is deliberately the one {@code if=} gets, plus a single reserved name.
   * {@code _value} is what this generator produced for the row, which is what MNAR means: the
   * chance of a hole depends on what the hole would hide. Everything else resolves through the
   * sibling reader, so this reaches another column exactly as far as the rest of the language
   * does and no further — a column declared LATER is not there to read, on either engine.
   */
  static boolean missingRowEligible(String when, Siblings siblings, int row, String value) {
    if (when == null) {
      return true;
    }
    return Evaluate.asCondition(
        when,
        new Evaluate.Scope() {
          @Override
          public boolean has(String name) {
            return Imperfections.MISSING_VALUE_NAME.equals(name)
                || (siblings != null && siblings.has().test(name));
          }

          @Override
          public String value(String name) {
            if (Imperfections.MISSING_VALUE_NAME.equals(name)) {
              return value;
            }
            if (siblings == null) {
              return "";
            }
            String found = siblings.at().apply(name, row);
            return found == null ? "" : found;
          }
        });
  }

  /** The blanking pass's eligibility test for one build, or {@code null} when there is none. */
  private static Imperfections.Eligible eligibleOf(
      Imperfections.Missing missing, Neighbours cols) {
    if (missing == null || missing.when() == null) {
      return null;
    }
    return (i, value) ->
        missingRowEligible(
            missing.when(), cols == null ? null : cols.siblings(),
            cols == null ? i : cols.rowAt(i), value);
  }

  /**
   * A {@code <data>} inside a {@code <case>}, resolved for ONE row.
   *
   * <p>{@code has} is asked separately from the value for the reason {@link Siblings} states: an
   * ABSENT name is not an empty one. A name nobody declared leaves its {@code ${{…}}} as written
   * — which the validator has already refused.
   */
  private static String caseText(
      String text, Config config, Map<String, String[]> columns, int row) {
    if (columns == null) {
      return text;
    }
    return Interpolate.apply(
        text,
        config.inject(),
        new Interpolate.Lookup() {
          @Override
          public boolean has(String name) {
            return columns.containsKey(name);
          }

          @Override
          public String value(String name) {
            String[] column = columns.get(name);
            String found = column != null && row < column.length ? column[row] : null;
            return found == null ? "" : found;
          }
        });
  }

  /**
   * Where a per-row expression reads the columns beside it.
   *
   * <p>{@code has} is separate from {@code at} because an ABSENT name is not an empty one: an
   * unresolved bare word evaluates to the WORD, the way {@code if="Tier == hi"} reads {@code hi},
   * and only a name the registry KNOWS can mark the row empty. It is the same seam the reference
   * calls {@code ctx.valueAt}.
   */
  record Siblings(
      java.util.function.Predicate<String> has,
      java.util.function.BiFunction<String, Integer, String> at,
      /** A list column's elements on a row, for the list functions; null where there are none. */
      java.util.function.BiFunction<String, Integer, List<String>> items) {

    Siblings(
        java.util.function.Predicate<String> has,
        java.util.function.BiFunction<String, Integer, String> at) {
      this(has, at, (name, row) -> null);
    }

    /**
     * The finished columns, as the seam.
     *
     * <p>Safe because TDC240 refuses a parameter that names a column not declared ABOVE it: what
     * it reads is finished by the time the column that reads it is built.
     */
    static Siblings of(Map<String, String[]> columns) {
      return new Siblings(
          columns::containsKey,
          (name, row) -> {
            String[] column = columns.get(name);
            return column != null && row < column.length ? column[row] : null;
          },
          (name, row) -> itemsAt(columns, name, row));
    }
  }

  /**
   * {@code row="key"} — every sequence on the same key reads the same row of the file.
   *
   * <p>The first sequence to use a key draws the plan — one line per output row — and every later
   * one follows it. That is the whole point: a city and its postcode taken from one real record
   * are consistent, where two independent draws produce a pairing no validator would accept.
   *
   * <p>Because only the first draws, adding a second field to an existing link consumes no
   * further randomness and leaves every other column exactly where it was.
   */
  private static List<String> linkedFileValues(
      String rowKey,
      Map<String, String> attrs,
      int count,
      Path baseDir,
      List<Path> roots,
      String seed,
      Map<String, RowLinkPlan> rowLinks,
      Prng.Sfc32 prng,
      java.util.function.IntUnaryOperator rowAt) {
    FileGen.RowSource source = FileGen.loadRows(attrs, baseDir, roots);
    RowLinkPlan plan = rowLinks.get(rowKey);

    if (plan == null) {
      plan = linkedRowPlan(source, rowKey, attrs, count, prng, seed);
      rowLinks.put(rowKey, plan);
    } else {
      if (!plan.sourceKey().equals(source.sourceKey())) {
        throw new IllegalStateException(
            "sequence: row link \"" + rowKey + "\" cannot mix different file sources");
      }
      if (plan.drawn() != null && plan.drawn() != count) {
        throw new IllegalStateException(
            "sequence: row link \"" + rowKey + "\" cannot be reused with a different row count");
      }
    }

    List<String> out = new ArrayList<>(count);
    for (int i = 0; i < count; i++) {
      int row = rowAt == null ? i : rowAt.applyAsInt(i);
      out.add(FileGen.cellAt(source, plan.lineAt().at(row, i)));
    }
    return out;
  }

  /**
   * Which line of the file each output row of a {@code row="K"} link reads.
   *
   * <p>With {@code weight=} the lines are dealt from a deck of the weight column (every linked
   * field then follows those same lines); without it they are uniform. Neither draws from the
   * stream the rest of the config shares. A plain link takes each row's line from the link's own
   * stream keyed by the row — the very draw the streaming engines make, so all three agree. A
   * weighted one deals card {@code row} of a deck keyed by a stream of its own, so the columns
   * around it do not move it and a longer run deals the same lines to the same rows.
   *
   * <p>Keyed by the ABSOLUTE row, never by a field's position in its subset: a field under {@code
   * parent=} is on the same output row as its unfiltered siblings and must read the same line they
   * do. Keyed by position it read other lines than the streaming engines, and could not share a
   * link with an unfiltered field at all, because the two held different numbers of positions.
   *
   * <p>A build with no seed has nothing to key by and draws the lines off its PRNG, one per
   * position.
   */
  private static RowLinkPlan linkedRowPlan(
      FileGen.RowSource source,
      String rowKey,
      Map<String, String> attrs,
      int count,
      Prng.Sfc32 prng,
      String seed) {
    String stream = "filerowlink|" + rowKey;
    FileGen.Weighted weighted = FileGen.weightedRows(attrs, source);
    if (weighted != null) {
      Deck deck =
          Deck.of(
              weighted.weights(),
              seed == null ? (int) PerRow.drawnKey(prng) : Permute.key(seed, stream + "|weight"));
      List<String> lines = weighted.values();
      return new RowLinkPlan(
          source.sourceKey(), (row, position) -> Integer.parseInt(lines.get(deck.categoryAt(row))),
          null);
    }
    int size = source.rows().size();
    if (seed == null) {
      int[] lines = new int[count];
      for (int i = 0; i < count; i++) {
        lines[i] = io.github.nickliapin.tdc.prng.Random.nextInt(prng, 0, size);
      }
      return new RowLinkPlan(
          source.sourceKey(),
          (row, position) -> position < lines.length ? lines[position] : 0,
          count);
    }
    return new RowLinkPlan(
        source.sourceKey(), (row, position) -> Seekable.nextInt(seed, stream, row, size), null);
  }

  private static String trimToNull(String value) {
    if (value == null) {
      return null;
    }
    String trimmed = value.trim();
    if (trimmed.isEmpty()) {
      throw new IllegalArgumentException("sequence: file row link must not be empty");
    }
    return trimmed;
  }

  /**
   * A {@code value="a, b, c"} list.
   *
   * <p>Trimmed, matching the reference: a config writes the space after the comma because that
   * is how a person writes a list, and the space is formatting rather than part of the value.
   */
  private static List<String> splitText(String value) {
    List<String> parts = new ArrayList<>();
    for (String part : value.split(",", -1)) {
      parts.add(part.trim());
    }
    return parts;
  }

  /**
   * Element {@code index mod N}, or a refusal once the data runs out under {@code cycle="false"}.
   *
   * <p>Looping is the default because a short list walked over many rows is the ordinary case —
   * twelve months across a year of daily records. {@code cycle="false"} is for when running out
   * is a mistake worth hearing about rather than something to paper over by starting again.
   */
  /**
   * Which of {@code size} positions row {@code index} reads, wrapping unless {@code
   * cycle="false"}.
   *
   * <p>Split out of {@link #pickSequential} because a walked date range has positions without
   * having a list: its values are computed from an index, and only this part applies.
   */
  static long sequentialIndex(long size, long index, boolean cycle) {
    if (size <= 0) {
      return 0;
    }
    if (!cycle && index >= size) {
      throw new IllegalStateException(
          "order=\"sequential\" cycle=\"false\": the source has only "
              + size
              + " values, so row "
              + (index + 1)
              + " has none — shorten count= or lengthen the source");
    }
    return index % size;
  }

  private static String pickSequential(List<String> list, int index, boolean cycle) {
    if (list.isEmpty()) {
      return "";
    }
    return list.get((int) sequentialIndex(list.size(), index, cycle));
  }

  /**
   * The values of ONE row when a fixed {@code repeat="N"} rides {@code order="sequential"}.
   *
   * <p>Element k of row r takes source index {@code r * N + k}: the walk carries on across rows
   * rather than restarting, which is what makes {@code repeat="1"} mean exactly what {@code
   * order="sequential"} alone has always meant. A row is still a function of its own number, so
   * this resolves the same way on every engine.
   *
   * <p>Only a FIXED repeat reaches here. A ranged one has no stride, and the validator refuses it
   * ({@code TDC254}) rather than inventing one.
   */
  static List<String> sequentialRow(List<String> list, int row, int n, boolean cycle) {
    List<String> out = new ArrayList<>(n);
    for (int k = 0; k < n; k++) {
      int at = row * n + k;
      // The bound is checked here rather than in sequentialIndex, because with a repeat the
      // number that ran out is a position in the walk and not a row — and a message naming the
      // wrong one sends a reader to the wrong attribute.
      if (!cycle && !list.isEmpty() && at >= list.size()) {
        throw new IllegalStateException(
            "order=\"sequential\" cycle=\"false\": the source has only "
                + list.size()
                + " values, so row "
                + (row + 1)
                + " runs out at element "
                + (k + 1)
                + " — shorten count=, shorten repeat=, or lengthen the source");
      }
      out.add(pickSequential(list, at, true));
    }
    return out;
  }

  /**
   * Pack bodies parse once per body text and are then reused; a pack does not change mid-run.
   *
   * <p>Keyed by the text rather than the address: one relative address names a different pack
   * under every locale, so {@code person.male.fullName} read under {@code hu} and then under
   * {@code es} in the same process handed the Spanish column the Hungarian body.
   */
  private static final Map<String, Object> PACK_BODIES = new java.util.concurrent.ConcurrentHashMap<>();

  /** How many redraws a {@code <valid>} constraint gets before the generator is called impossible. */
  private static final int VALID_FUSE = 100;

  /**
   * Attributes on a {@code <gen type="template">} that steer the CALL rather than parameterise
   * the pack behind it. Everything else may replace a same-named local sequence.
   */
  private static final java.util.Set<String> RESERVED_TEMPLATE_ATTRS =
      java.util.Set.of(
          "type", "value", "local", "name", "if", "comment", "anomaly", "anomaly_factor",
          "anomaly_flag", "missing", "missing_as", "mask", "case", "order", "cycle");

  /**
   * A pack generator's BODY, built for a column: one value per position, read at the position's
   * population index.
   *
   * <p>The streaming engine resolves a body's own sequences at the population index of the cell it
   * is asked for, so this builds the body over every index up to the largest one the column
   * reaches and reads each position's own. For a column over the whole run that is just the run;
   * under a filter it is the parent's ranks, which is what keeps a body inside a {@code parent=}
   * child or a {@code <mix>} case identical on every engine and stable as the run grows.
   *
   * <p>{@code runTotal} is the run's row count: the body's {@code _total} and {@code _last} speak
   * for the run, whatever span the body is built over.
   */
  private static List<String> packBodyValues(
      DataPacks.Entry entry,
      String path,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      Config config,
      long nowMillis,
      Path baseDir,
      Map<String, RowLinkPlan> rowLinks,
      Map<String, String> callerAttrs,
      boolean oneRow,
      PerRow.Stream stream,
      int runTotal) {
    boolean ranked = stream != null && stream.pops() != null;
    int span = count;
    if (ranked) {
      span = 0;
      for (int i = 0; i < count; i++) {
        span = Math.max(span, stream.popAt(i) + 1);
      }
    }
    List<String> built =
        runPackGenerator(
            entry, path, span, prng, packs, config, nowMillis, baseDir, rowLinks, callerAttrs,
            oneRow, runTotal);
    if (!ranked) {
      return built;
    }
    List<String> out = new ArrayList<>(count);
    for (int i = 0; i < count; i++) {
      int at = stream.popAt(i);
      out.add(at < built.size() ? built.get(at) : "");
    }
    return out;
  }

  private static List<String> runPackGenerator(
      DataPacks.Entry entry,
      String path,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      Config config,
      long nowMillis,
      Path baseDir,
      Map<String, RowLinkPlan> rowLinks,
      Map<String, String> callerAttrs,
      // The body is being built for ONE row of the column that named it. The row is already
      // folded into the body seed; a body that ALSO planned per row would draw from a stream
      // the salt never meant.
      boolean oneRow,
      int runTotal) {
    Object body =
        PACK_BODIES.computeIfAbsent(
            entry.generator(),
            source ->
                // A body holding <sequence> or <data> is composed; anything else is a lone <gen>.
                source.contains("<sequence") || source.contains("<data")
                    ? ConfigBuilder.parsePackBody(source)
                    : ConfigBuilder.parseGenTag(source));

    if (body instanceof Config.Gen gen) {
      if (entry.generator() != null && packs.needsWholeColumn(path, packLocaleOf(callerAttrs, config))) {
        // A lone <gen> that apportions a share is built as the one-sequence body the streaming
        // engine builds from it — one unnamed part of a sequence called `value` — so its deck is
        // keyed the same on every engine.
        return columnValues(
            gen, count, prng, packs, config, nowMillis, baseDir, rowLinks,
            bodyStream(config.seed(), "value#p0", count, oneRow), new boolean[count],
            new LinkedHashMap<>(), null);
      }
      return generate(gen, count, prng, packs, config, nowMillis, baseDir, rowLinks);
    }

    ConfigBuilder.PackGenerator pack = (ConfigBuilder.PackGenerator) body;
    Map<String, String[]> local = new LinkedHashMap<>();
    Map<String, String> pinned = new LinkedHashMap<>();
    // The built-in positional columns, as every sequence build has them. `_total` and `_last`
    // describe the RUN: a body built over a subset's span still says how many rows the run has
    // and which of them is its last.
    String[] counts = new String[count];
    String[] first = new String[count];
    String[] last = new String[count];
    String[] total = new String[count];
    for (int i = 0; i < count; i++) {
      counts[i] = String.valueOf(i + 1);
      first[i] = i == 0 ? "true" : "false";
      last[i] = i == runTotal - 1 ? "true" : "false";
      total[i] = String.valueOf(runTotal);
    }
    local.put("_count", counts);
    local.put("_first", first);
    local.put("_last", last);
    local.put("_total", total);
    for (Config.SequenceSpec spec : pack.sequences()) {
      // A caller attribute whose name matches this local sequence replaces it with a constant
      // column: `<gen type="template" value="common.internet.email" domain="example.test"/>` is
      // how a pack is parameterised. It draws nothing, so the rest of the body's deterministic
      // stream is exactly where it would otherwise be.
      String overridden =
          callerAttrs == null || RESERVED_TEMPLATE_ATTRS.contains(spec.name())
              ? null
              : callerAttrs.get(spec.name());
      if (overridden != null) {
        String[] constant = new String[count];
        java.util.Arrays.fill(constant, overridden);
        local.put(spec.name(), constant);
        pinned.put(spec.name(), overridden);
        continue;
      }
      local.putAll(
          materializeLocal(
              spec, count, prng, packs, config, nowMillis, baseDir, rowLinks, local, oneRow));
    }

    if (pack.validate() != null) {
      enforceValid(
          pack, local, count, prng, packs, config, nowMillis, baseDir, rowLinks, pinned);
    }

    List<String> out = new ArrayList<>(count);
    for (int row = 0; row < count; row++) {
      out.add(Interpolate.apply(pack.output(), config.inject(), lookup(local, row)));
    }
    return out;
  }

  /** A stream for one sequence of a pack body, carrying whether the body is a single row. */
  private static PerRow.Stream bodyStream(String seed, String id, int count, boolean oneRow) {
    PerRow.Stream stream = new PerRow.Stream(seed, id, allRows(count));
    return oneRow ? stream.forOneRow() : stream;
  }

  /** The locale a pack named by a caller's attributes resolves in — see {@link #packLocale}. */
  private static String packLocaleOf(Map<String, String> attrs, Config config) {
    String local = attrs == null ? null : attrs.get("local");
    return local == null || local.isBlank() ? config.locale() : local;
  }

  /**
   * One local sequence of a pack body, as the column or columns it contributes.
   *
   * <p>A COMPOUND sequence contributes one column per field, named {@code sequence.field} — the
   * same shape it has in a config, because the reference runs a pack body through the very
   * sequence builder a config goes through. Every {@code .tdc} pack that ships is written this
   * way.
   */
  private static Map<String, String[]> materializeLocal(
      Config.SequenceSpec spec,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      Config config,
      long nowMillis,
      Path baseDir,
      Map<String, RowLinkPlan> rowLinks,
      Map<String, String[]> local,
      boolean oneRow) {
    Map<String, String[]> produced = new LinkedHashMap<>();
    if (spec.isComputed()) {
      String[] values = new String[count];
      for (int i = 0; i < count; i++) {
        values[i] = computeRow(spec, local, i);
      }
      produced.put(spec.name(), values);
      return produced;
    }
    if (spec.fields() != null) {
      // Each field keyed by its own name, exactly as a config's compound field is. The body
      // used to be a nested build with no stream of its own, so its fields drew one after
      // another off the shared prng — and no whole-column layout could fire inside one.
      Map<String, List<String>> byField = new LinkedHashMap<>();
      for (Config.Field field : spec.fields()) {
        List<String> values =
            columnValues(
                field.gen(),
                count,
                prng,
                packs,
                config,
                nowMillis,
                baseDir,
                rowLinks,
                bodyStream(config.seed(), spec.name() + "." + field.name(), count, oneRow),
                new boolean[count],
                new LinkedHashMap<>(),
                null,
                null);
        byField.put(field.name(), new ArrayList<>(values));
      }
      // After every field exists, never during: a group's members must all be there before the
      // constraint between them means anything.
      if (spec.distinctGroups() != null) {
        enforceDistinct(
            spec, byField, count, prng, packs, config, nowMillis, baseDir, rowLinks, List.of(),
            true);
      }
      for (Config.Field field : spec.fields()) {
        produced.put(
            spec.name() + "." + field.name(), byField.get(field.name()).toArray(new String[0]));
      }
      return produced;
    }
    if (spec.isMix()) {
      // A `<mix percent>` is how a pack declares a share of its OWN — 60% of Spanish surnames
      // are two words. The '#switch' suffix is the key the streaming engine spells, and a pack
      // body is built there too: the two engines have to agree on the key or they disagree on
      // the value. Without this branch the sequence was not built at all, and the `spec.gen()`
      // below took the run down with a null dereference.
      List<String> mixed =
          mixValues(
              spec.mix(), count, prng, packs, config, nowMillis, baseDir, rowLinks,
              new boolean[count],
              bodyStream(config.seed(), spec.name() + "#switch", count, oneRow),
              new LinkedHashMap<>());
      produced.put(spec.name(), mixed.toArray(new String[0]));
      return produced;
    }
    List<String> values =
        columnValues(
            spec.gen(),
            count,
            prng,
            packs,
            config,
            nowMillis,
            baseDir,
            rowLinks,
            bodyStream(config.seed(), spec.name(), count, oneRow),
            new boolean[count],
            new LinkedHashMap<>(),
            null,
            null);
    produced.put(spec.name(), values.toArray(new String[0]));
    return produced;
  }

  /** Every row of a body's own column, which covers the whole of it. */
  private static List<Integer> allRows(int count) {
    List<Integer> rows = new ArrayList<>(count);
    for (int i = 0; i < count; i++) {
      rows.add(i);
    }
    return rows;
  }

  private static String computeRow(Config.SequenceSpec spec, Map<String, String[]> local, int row) {
    return Compute.evaluateRow(
        spec.name(),
        (TDCParser.OpenCloseElementContext) spec.compute(),
        row,
        name -> {
          String[] column = local.get(name);
          return column == null ? null : column[row];
        });
  }

  /**
   * Reject and redraw until the pack's {@code <valid>} predicate holds.
   *
   * <p>Some identifiers have combinations that were never issued — a region code that does not
   * exist, a date inside a national ID that never happened. Redrawing appends to the stream, so
   * the result stays deterministic; the fuse is there because a constraint no draw can satisfy
   * would otherwise hang the run rather than report itself.
   */
  private static void enforceValid(
      ConfigBuilder.PackGenerator pack,
      Map<String, String[]> local,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      Config config,
      long nowMillis,
      Path baseDir,
      Map<String, RowLinkPlan> rowLinks,
      Map<String, String> pinned) {
    // A PINNED sequence is never redrawn. A caller parameter replaces a local sequence with a
    // constant, and redrawing it threw that constant away: a config asking for a particular base
    // got values with nothing to do with it and no word of complaint. When the pin is all the
    // guard reads there is nothing left to re-roll either, so the answer is fixed before the
    // first attempt and saying so at once beats a hundred no-ops per row.
    boolean redrawable =
        pack.sequences().stream()
            .anyMatch(s -> !s.isComputed() && !pinned.containsKey(s.name()));

    for (int row = 0; row < count; row++) {
      int attempts = 0;
      if (!redrawable && !holds(pack, local, row)) {
        StringBuilder named = new StringBuilder();
        for (Map.Entry<String, String> e : pinned.entrySet()) {
          if (named.length() > 0) {
            named.append(", ");
          }
          named.append(e.getKey()).append("=\"").append(e.getValue()).append('"');
        }
        throw new IllegalStateException(
            "pack generator <valid> rejects the value built from "
                + (named.length() == 0 ? "the pinned parameters" : named)
                + ", and every sequence the guard reads is pinned, so there is nothing left to"
                + " redraw. Pass a value the pack accepts, or drop the parameter and let the pack"
                + " draw its own.");
      }
      while (!holds(pack, local, row)) {
        if (attempts >= VALID_FUSE) {
          throw new IllegalStateException(
              "pack generator <valid> constraint could not be satisfied for row "
                  + row
                  + " after "
                  + VALID_FUSE
                  + " attempts — the base cannot produce a valid value");
        }
        attempts++;
        for (Config.SequenceSpec spec : pack.sequences()) {
          // A pinned sequence keeps its constant.
          if (spec.isComputed() || pinned.containsKey(spec.name())) {
            continue;
          }
          if (spec.gen() == null) {
            throw new IllegalStateException(
                "pack generator <valid> requires simple <gen> base sequences; sequence \""
                    + spec.name()
                    + "\" is not supported");
          }
          List<String> one =
              finish(
                  generate(spec.gen(), 1, prng, packs, config, nowMillis, baseDir, rowLinks),
                  spec.gen().attrs(),
                  prng,
                  new boolean[1]);
          local.get(spec.name())[row] = one.get(0);
        }
        // Derived values follow their inputs, in declaration order.
        for (Config.SequenceSpec spec : pack.sequences()) {
          if (spec.isComputed()) {
            local.get(spec.name())[row] = computeRow(spec, local, row);
          }
        }
      }
    }
  }

  private static boolean holds(
      ConfigBuilder.PackGenerator pack, Map<String, String[]> local, int row) {
    return Compute.evaluatePredicate(
        pack.validate(),
        name -> {
          String[] column = local.get(name);
          return column == null ? null : column[row];
        });
  }


  /** Which rows a column applies to. */
  private static boolean[] parentMask(
      Config.SequenceSpec spec, Map<String, String[]> columns, int count) {
    boolean[] mask = new boolean[count];
    // parent= as written, never trimmed — the streaming engine reads it the same way. Empty is no
    // parent at all, as the reference's builder drops it.
    if (spec.parent() == null || spec.parent().isEmpty()) {
      Arrays.fill(mask, true);
      return mask;
    }
    int dot = spec.parent().indexOf('.');
    String parentName = dot < 0 ? spec.parent() : spec.parent().substring(0, dot);
    String parentValue = dot < 0 ? null : spec.parent().substring(dot + 1);

    String[] parent = columns.get(parentName);
    if (parent == null) {
      throw new IllegalArgumentException(
          "sequence \""
              + spec.name()
              + "\" references unknown parent \""
              + parentName
              + "\". Parent sequences must be declared before their children.");
    }
    for (int i = 0; i < count; i++) {
      mask[i] = parentValue == null ? parent[i] != null : parentValue.equals(parent[i]);
    }
    return mask;
  }

  /** Lay dense produced values back over the full row range, leaving filtered rows null. */
  /** A {@code <gen type="template">} whose address interpolates a field, resolved per row. */
  static boolean isDynamicTemplate(Config.Gen gen) {
    return gen != null && "template".equals(gen.type()) && gen.attr("value", "").contains("${{");
  }

  /**
   * Row {@code row} of a template whose address names another column, in the column {@code
   * column}.
   *
   * <p>The row decides where its value comes from: a car's model list depends on its make, a
   * region's cities on its country. That is the difference between data that is merely plausible
   * per column and data that holds together across a record.
   *
   * <p>One row at a time, necessarily — the address changes with it — and only on the rows the
   * parent selected, so a filtered-out row draws nothing rather than drawing from whatever
   * address an empty interpolation happens to produce. The row draws from the column's own
   * stream keyed by the row, like every other drawn column: a row's value does not depend on how
   * many draws the columns above it made, and the streaming engines build the row alone with
   * this same call, so the bytes are the same.
   */
  static String dynamicTemplateRow(
      Config.Gen gen,
      String column,
      int row,
      java.util.function.Predicate<String> has,
      java.util.function.Function<String, String> valueOf,
      DataPacks packs,
      Config config,
      long nowMillis,
      Path baseDir) {
    String template = gen.attr("value", "");
    String locale = gen.attrs().getOrDefault("local", config.locale());
    if (locale.isBlank()) {
      locale = config.locale();
    }
    Prng.Sfc32 prng = Seekable.generator(config.seed(), column, row);
    String address =
        Interpolate.apply(
            template,
            config.inject(),
            new Interpolate.Lookup() {
              @Override
              public boolean has(String name) {
                return has.test(name);
              }

              @Override
              public String value(String name) {
                String v = valueOf.apply(name);
                return v == null ? "" : v;
              }
            });
    DataPacks.Entry listed = dynamicListedEntry(address, locale, packs);
    if (listed != null && listed.weighted()) {
      return weightedPick(prng, listed.values(), listed.percents());
    }
    // A plain pack is ONE uniform pick here. The address is not known until the row is, so there
    // is no column to deal a deck over — and a deck keyed by this one draw would be a pick with
    // extra steps that no other implementation takes.
    if (listed != null) {
      return listed.values().get((int) Math.floor(prng.next() * listed.values().size()));
    }
    Config.Gen resolved = new Config.Gen("template", withValue(gen.attrs(), address));
    List<String> built =
        generate(resolved, 1, prng, packs, config, nowMillis, baseDir, new LinkedHashMap<>());
    return built.isEmpty() ? "" : built.get(0);
  }

  /**
   * The stream a WHOLE-COLUMN draw takes — {@code uniq="true"} without replacement: its own,
   * named after the column. It used to be the stream this engine threads through the whole
   * config, so a ranged date offset declared above moved every value of it. Inside a pool the
   * seed is the pool's own.
   */
  private static Prng.Sfc32 ownStream(Config config, String column) {
    return Prng.create(config.seed() + "|" + column + "|uniq");
  }

  /**
   * A list pack — weighted or plain — behind an interpolated address, or {@code null} when this
   * is not one.
   *
   * <p>A weighted pack keeps its weights here. The address is not known until the row is, so
   * there is no column to lay an exact quota over — but the shares are still the shares, and a
   * per-row draw can honour them. Sent through the generic build at a count of ONE it went the
   * other way entirely: the exact layout planned a single slot and gave it to the heaviest
   * value, so {@code person.${{Sex}}.firstName} was {@code Mary} and {@code James} on every row,
   * on 389 shipped packs that declare {@code weighted: true}, while the SAME file read by a
   * FIXED address was exact to the row.
   */
  private static DataPacks.Entry dynamicListedEntry(
      String address, String locale, DataPacks packs) {
    if (address.isEmpty() || packs == null || !packs.exists(address, locale)) {
      return null;
    }
    DataPacks.Entry entry;
    try {
      entry = packs.load(address, locale);
    } catch (RuntimeException e) {
      return null;
    }
    return entry.isGenerator() || entry.values().isEmpty() ? null : entry;
  }

  /**
   * One value from a weighted list, on ONE draw.
   *
   * <p>A running subtraction rather than a cumulative table: the same arithmetic in the same
   * order in all five implementations, so one seed gives one row everywhere. Shares that sum to
   * zero fall back to a uniform pick rather than to the last value.
   */
  private static String weightedPick(Prng.Sfc32 prng, List<String> values, double[] percents) {
    if (values.isEmpty()) {
      return "";
    }
    double total = 0;
    for (double p : percents) {
      total += p;
    }
    if (!(total > 0)) {
      return values.get((int) (prng.next() * values.size()));
    }
    double r = prng.next() * total;
    for (int i = 0; i < values.size(); i++) {
      r -= i < percents.length ? percents[i] : 0;
      if (r < 0) {
        return values.get(i);
      }
    }
    return values.get(values.size() - 1);
  }

  /** The same attributes with {@code value} replaced by an address already resolved. */
  private static Map<String, String> withValue(Map<String, String> attrs, String value) {
    Map<String, String> out = new LinkedHashMap<>(attrs);
    out.put("value", value);
    return out;
  }

  private static String[] spread(List<Integer> rows, List<String> produced, int count) {
    String[] values = new String[count];
    for (int at = 0; at < rows.size(); at++) {
      values[rows.get(at)] = at < produced.size() ? produced.get(at) : null;
    }
    return values;
  }

  /**
   * One generator's values.
   *
   * <p>Shared with the streaming engine, which calls it with a count of one and a generator
   * private to the row. Two copies of this dispatch would be two places for the languages to
   * drift apart from each other and from themselves.
   */
  static List<String> generate(
      Config.Gen gen,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      Config config,
      long nowMillis,
      Path baseDir,
      Map<String, RowLinkPlan> rowLinks) {
    return generate(gen, count, prng, packs, config, nowMillis, baseDir, rowLinks, null, null, null);
  }

  /**
   * One generator's values, optionally keeping the instants behind a date column.
   *
   * <p>Threaded rather than derived afterwards because a date's cell is a RENDERING —
   * {@code 02/03/2026} in an en locale, {@code 03.02.2026} in a ru one — and reading a date back
   * out of that is a guess. The column that produced it keeps what it generated, and an offset
   * measures from THAT.
   */
  static List<String> generate(
      Config.Gen gen,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      Config config,
      long nowMillis,
      Path baseDir,
      Map<String, RowLinkPlan> rowLinks,
      List<Long> instants) {
    return generate(
        gen, count, prng, packs, config, nowMillis, baseDir, rowLinks, instants, null, null);
  }

  /**
   * The same, with the seam a distribution parameter written as an EXPRESSION reads through.
   *
   * <p>{@code rowAt} says which absolute row each position is; {@code null} means the positions
   * ARE the rows — the whole-column build of an unfiltered sequence.
   */
  static List<String> generate(
      Config.Gen gen,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      Config config,
      long nowMillis,
      Path baseDir,
      Map<String, RowLinkPlan> rowLinks,
      List<Long> instants,
      Siblings siblings,
      java.util.function.IntUnaryOperator rowAt) {
    return generate(
        gen, count, prng, packs, config, nowMillis, baseDir, rowLinks, instants, siblings, rowAt,
        "", false);
  }

  /**
   * The same, told which COLUMN it is building.
   *
   * <p>Only one thing reads it: a pack generator, whose body is seeded from the column's
   * identity. Everything else keys off the prng it was handed, which the caller already derived
   * from that same identity.
   */
  static List<String> generate(
      Config.Gen gen,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      Config config,
      long nowMillis,
      Path baseDir,
      Map<String, RowLinkPlan> rowLinks,
      List<Long> instants,
      Siblings siblings,
      java.util.function.IntUnaryOperator rowAt,
      String streamId,
      // This build is ONE ROW of a bigger one. A count of one does not say so on its own: a
      // pack that needs the WHOLE column, in a run of count="1", is a column-wide build that
      // happens to hold a single row, and salting its body's seed with that row made engine 1
      // answer differently from engines 2 and 3.
      boolean perRow) {
    return generate(
        gen, count, prng, packs, config, nowMillis, baseDir, rowLinks, instants, siblings, rowAt,
        streamId, perRow, null);
  }

  /**
   * The same, over a column's own {@code stream} when it has one.
   *
   * <p>The stream is what a value DEALT rather than drawn reads: a counter, a walk and a pack body
   * read each position's population index, and an advanced_regex keys its weighted choices by the
   * column. {@code null} is a build with no column of its own — an inline generator, one row of a
   * bigger build — and every deal below is then keyed by a draw of {@code prng}.
   */
  static List<String> generate(
      Config.Gen gen,
      int count,
      Prng.Sfc32 prng,
      DataPacks packs,
      Config config,
      long nowMillis,
      Path baseDir,
      Map<String, RowLinkPlan> rowLinks,
      List<Long> instants,
      Siblings siblings,
      java.util.function.IntUnaryOperator rowAt,
      String streamId,
      boolean perRow,
      PerRow.Stream stream) {
    String locale = config.locale();
    // The population index of a position: what a walk, a counter and a pack body read.
    java.util.function.IntUnaryOperator popAt = stream == null ? i -> i : stream::popAt;

    // order="sequential" comes before everything else: it replaces the draw entirely, so the
    // percent= and the random pick below never happen. Row i is element i mod N.
    //
    // Only text and file, matching the reference. A sequential regex or date would have to mean
    // something invented here, and inventing it is how two implementations stop agreeing.
    if (("text".equals(gen.type()) || "file".equals(gen.type()))
        && "sequential".equals(gen.attrs().get("order"))) {
      List<String> list =
          "file".equals(gen.type())
              ? FileGen.load(gen.attrs(), baseDir, packs.dataRoots())
              : splitText(gen.attr("value", ""));
      boolean cycle = !"false".equals(gen.attrs().get("cycle"));
      List<String> out = new ArrayList<>(count);
      for (int i = 0; i < count; i++) {
        out.add(pickSequential(list, popAt.applyAsInt(i), cycle));
      }
      return out;
    }

    // The same rule over a date range: row i is the i-th step from the start. The axis is
    // arithmetic rather than a list, so a long range costs nothing to walk.
    if ("date".equals(gen.type()) && "sequential".equals(gen.attrs().get("order"))) {
      DateGen.Axis axis = DateGen.dateAxis(gen.attrs(), locale, nowMillis);
      boolean cycle = !"false".equals(gen.attrs().get("cycle"));
      List<String> out = new ArrayList<>(count);
      for (int i = 0; i < count; i++) {
        // An OPEN axis has no size and never wraps: row i is simply the i-th step.
        int at = popAt.applyAsInt(i);
        long k = axis.size() == null ? at : sequentialIndex(axis.size(), at, cycle);
        // A WALKED date keeps its instant too. It is the pairing a real record asks for most —
        // orders march down the calendar, delivery is a few days after its own order — and this
        // branch returns before the drawn-date one, so without this the sink stayed empty and
        // the offset read every row as "this row has no date". A silent empty column, from a
        // config that was right.
        if (instants != null) {
          instants.add(io.github.nickliapin.tdc.date.Calendar.toEpochMillis(axis.valueAt(k)));
        }
        out.add(axis.at(k));
      }
      return out;
    }

    switch (gen.type()) {
      case "increment", "decrement" -> {
        // Counted by population index: inside a subset that is the row's rank in the parent's
        // deck, which is what the streaming engine counts by too. A child's counter can skip a
        // number where the parent's last window is only partly dealt; it never renumbers a row
        // that was already written when the run grows.
        boolean ascending = "increment".equals(gen.type());
        List<String> out = new ArrayList<>(count);
        for (int i = 0; i < count; i++) {
          out.add(Counter.valueAt(gen.attrs(), popAt.applyAsInt(i), ascending));
        }
        return out;
      }
      case "number" -> {
        String distribution = gen.attrs().get("distribution");
        if (distribution != null && !distribution.isBlank()) {
          return distribute(gen.attrs(), count, prng, siblings, rowAt);
        }
        List<NumberGen.LengthChoice> lengths = NumberGen.weightedLengthChoices(gen.attrs());
        if (lengths != null) {
          // A build with no column of its own deals the length groups from a deck keyed by a
          // draw, as a named column deals them on its own `#lenpct` stream (see columnValues),
          // and builds each value pinned to its group.
          PerRow.Draws draws = PerRow.layoutDraws(null, count, prng);
          Deck deck =
              Deck.of(
                  Deck.percentWeights(gen.attrs().get("percent"), lengths.size()),
                  Permute.key(draws.seed(), draws.id() + "#lenpct"));
          List<String> out = new ArrayList<>(count);
          for (int i = 0; i < count; i++) {
            NumberGen.LengthChoice group = lengths.get(deck.categoryAt(i));
            out.add(
                NumberGen.generate(NumberGen.pinLength(gen.attrs(), group), 1, prng).get(0));
          }
          return out;
        }
        return NumberGen.generate(gen.attrs(), count, prng);
      }
      case "timeseries" -> {
        return Timeseries.generate(gen.attrs(), count, prng);
      }
      case "file" -> {
        // `read="quantile"` reads the SAME file as a distribution rather than a bag: sorted
        // once, a row lands anywhere on it, and the values between observations appear on their
        // own. One uniform per row and nothing shared, so this needs no branch of its own on the
        // streaming engine — it arrives here a row at a time and answers the same way. The EXACT
        // sweep is a plan over the whole column and lives where the stream is.
        if (Quantile.isQuantile(gen.attrs()) && Quantile.isExactSample(gen.attrs()) && stream != null) {
          // `sample="exact"` deals the distribution's strata instead of drawing from it, keyed by
          // the column and read at each position's population index. An inline build has no
          // column to key the deck by, and draws as below.
          Quantile.Source source =
              Quantile.read(
                  FileGen.load(gen.attrs(), baseDir, packs.dataRoots()),
                  gen.attr("src", "").trim());
          int sweepDecimals = Quantile.decimalsFor(gen.attrs(), source);
          List<String> swept = new ArrayList<>(count);
          for (int i = 0; i < count; i++) {
            swept.add(
                Quantile.exactAt(
                    source, sweepDecimals, stream.seed(), stream.id(), popAt.applyAsInt(i)));
          }
          return swept;
        }
        if (Quantile.isQuantile(gen.attrs())) {
          Quantile.Source source =
              Quantile.read(
                  FileGen.load(gen.attrs(), baseDir, packs.dataRoots()),
                  gen.attr("src", "").trim());
          int quantileDecimals = Quantile.decimalsFor(gen.attrs(), source);
          List<String> drawn = new ArrayList<>(count);
          for (int i = 0; i < count; i++) {
            drawn.add(
                Quantile.render(
                    Quantile.at(source.sorted(), Seekable.openUnit(prng.next())),
                    quantileDecimals));
          }
          return drawn;
        }
        String rowKey = trimToNull(gen.attrs().get("row"));
        if (rowKey != null) {
          return linkedFileValues(
              rowKey, gen.attrs(), count, baseDir, packs.dataRoots(), config.seed(), rowLinks, prng,
              rowAt);
        }
        // `weight=` takes the proportions from a column of the file and honours them exactly —
        // dealt from the same deck percent= is, not a weighted coin flip.
        FileGen.Weighted weighted = FileGen.loadWeighted(gen.attrs(), baseDir, packs.dataRoots());
        if (weighted != null) {
          return PerRow.exactTextLayout(
              weighted.values(), weighted.weights(), count, stream, null, prng);
        }
        // A plain file list takes the same road as a plain text list and a plain pack: dealt
        // from a deck of equal weights, not picked row by row.
        List<String> plain = FileGen.load(gen.attrs(), baseDir, packs.dataRoots());
        return PerRow.exactTextLayout(
            plain, Deck.equalWeights(plain.size()), count, stream, null, prng);
      }
      case "pattern" -> {
        return PatternGen.generate(gen.attrs(), count, baseDir, prng);
      }
      case "http" -> {
        // The build waits here for the service, exactly where the column is built, so everything
        // declared below — an if= that reads the answer, a second http with in= on it, a case
        // that prints it — sees the real value. Row i of the column is answer i of the RUN,
        // wherever this generator sits; `rowAt` names which rows this build is for.
        HttpColumn.Session session = HttpColumn.Session.current();
        if (session == null) {
          throw new IllegalStateException(
              "gen type \"http\" makes a network call, and this render was started without an"
                  + " http session");
        }
        String in = gen.attrs().get("in");
        String inName = in == null || in.trim().isEmpty() ? null : in.trim();
        int[] rows = new int[count];
        for (int i = 0; i < count; i++) {
          rows[i] = rowAt == null ? i : rowAt.applyAsInt(i);
        }
        try {
          // Keyed by the COLUMN the reader wrote — `Name`, or `Name.field` — not by the stream a
          // branch draws from (`Name#if0`): X-TDC-Seed is derived from it, and an internal stream
          // name would change a service's answers whenever the engine renamed one.
          String sequence = streamId == null ? "" : streamId.split("#", -1)[0];
          HttpColumn column = session.column(gen, gen.attrs(), sequence, session.total());
          java.util.function.IntFunction<String> inputAt =
              row -> {
                if (inName == null) {
                  return "";
                }
                if (siblings != null) {
                  String value = siblings.at().apply(inName, row);
                  return value == null ? "" : value;
                }
                return session.read(inName, row);
              };
          // One row is a reader walking forward — the streaming engines, a branch built row by
          // row — so the batches after this one go on the wire while it works. Several rows are
          // a whole column or a subset of one, known in full: only their batches are asked for.
          if (rows.length == 1) {
            return new ArrayList<>(List.of(column.valueAt(rows[0], inputAt)));
          }
          return column.valuesAt(rows, inputAt);
        } catch (HttpColumn.ColumnException e) {
          throw new IllegalStateException(e.getMessage(), e);
        }
      }
      case "regex" -> {
        return RegexGen.generate(gen.attrs(), count, config.regexMaxLength(), prng);
      }
      case "advanced_regex" -> {
        // A column of its own is walked one row at a time, each row off its own stream and each
        // weighted choice dealing from a deck keyed by the column. One row, or no column, is one
        // bucket drawn from the PRNG.
        if (stream != null && !(stream.oneRow() && count == 1)) {
          return AdvancedRegexGen.generateDealt(
              gen.attrs(),
              count,
              config.regexMaxLength(),
              stream.seed(),
              stream.id(),
              i -> Seekable.generator(stream.seed(), stream.id(), stream.rowAt(i)));
        }
        return AdvancedRegexGen.generate(gen.attrs(), count, config.regexMaxLength(), prng);
      }
      case "symbol" -> {
        return SymbolGen.generate(gen.attrs(), count, prng);
      }
      case "date" -> {
        return DateGen.generate(gen.attrs(), locale, nowMillis, count, prng, instants);
      }
      case "text" -> {
        // No `percent=` simply means equal weights, and either way the values are dealt from a
        // deck — the streaming engine has no separate uniform path, and neither does this.
        List<String> values = splitText(gen.attr("value", ""));
        return PerRow.exactTextLayout(
            values,
            Deck.percentWeights(gen.attr("percent", ""), values.size()),
            count,
            stream,
            null,
            prng);
      }
      case "template" -> {
        String path = gen.attr("value", "");
        // Two template paths are generators rather than lists. They are resolved before the
        // pack registry is consulted, which is why no pack file is named after them.
        if ("person.b_day".equals(path)) {
          List<String> out = new ArrayList<>(count);
          for (int i = 0; i < count; i++) {
            out.add(DateGen.birthDay(gen.attrs(), locale, nowMillis, prng));
          }
          return out;
        }
        if ("date.range".equals(path)) {
          return DateGen.legacyRange(gen.attrs(), locale, nowMillis, count, prng);
        }
        DataPacks.Entry entry = packs.load(path, packLocale(gen, config));
        if (entry.isGenerator()) {
          // The pack ships a rule rather than a list. Two shapes: a lone <gen>, or local
          // sequences feeding an output template — which is how an identifier with a check
          // digit is expressed as editable data instead of as engine code.
          /*
           * The body gets a SEED and a stream identity, like every other sequence.
           *
           * It used to get neither, and the body's local sequences drew off the prng they were
           * handed. So a weighted pack column MOVED when an unrelated sequence was added in
           * front of it, the same pack in two columns drew alike, and with no stream identity
           * the body could not be planned over a column at all — which is why every
           * share-declaring pack went to this engine.
           *
           * The ROW is part of the salt when the body is being built for ONE row, and that is
           * not a detail: a pack that does not need the whole column is built per row, and
           * handed a column-wide seed at count 1 the body's own exact-layout machinery plans one
           * slot and gives it to one value, so every row would draw the same.
           */
          String bodySeed =
              config.seed()
                  + "|"
                  + streamId
                  + (perRow && count == 1 && rowAt != null ? "|" + rowAt.applyAsInt(0) : "");
          return packBodyValues(
              entry,
              path,
              count,
              prng,
              packs,
              config.override(null, bodySeed, null),
              nowMillis,
              baseDir,
              rowLinks,
              gen.attrs(),
              perRow && count == 1 && rowAt != null,
              stream,
              config.count());
        }
        // A weighted pack is dealt from a deck of its line counts as written; a plain one from a
        // deck of equal weights, exactly as a text list without percent= is. One mechanism for
        // both kinds of pack, one output on every engine, and the seed decides order, never fate.
        return PerRow.exactTextLayout(
            entry.values(),
            entry.weighted() ? entry.weights() : Deck.equalWeights(entry.values().size()),
            count,
            stream,
            null,
            prng);
      }
      // Whole columns by nature. The validator keeps them out of every place that reaches here —
      // a <case>, an if= branch, a part or a field (TDC295, TDC268).
      case "running", "stat", "pool" -> throw new IllegalStateException(
          "<gen type=\"" + gen.type() + "\"> is a whole column, so it has to be a <sequence> of "
              + "its own");
      default -> throw new UnsupportedOperationException(
          "generator type \"" + gen.type() + "\" is not ported yet");
    }
  }

  /**
   * Evaluate an {@code if} against one row.
   *
   * <p>A column that has no value on this row reads as empty rather than as missing, so a
   * condition on a child column is false on the rows its parent did not select — which is what
   * a config expects when it asks about a field that only some records have.
   */
  private static boolean condition(String expr, Map<String, String[]> columns, int row) {
    return Evaluate.asCondition(
        expr,
        new Evaluate.Scope() {
          @Override
          public boolean has(String name) {
            return columns.containsKey(name);
          }

          @Override
          public String value(String name) {
            String[] column = columns.get(name);
            return column == null || column[row] == null ? "" : column[row];
          }

          @Override
          public List<String> list(String name) {
            return itemsAt(columns, name, row);
          }
        });
  }

  /**
   * One line — or, with {@code each="NAME"}, one line per element of that list or pool record.
   *
   * <p>Returns the text with its newline already attached, because a line with {@code each} may
   * produce several and a list with nothing in it must produce none at all: a customer with no
   * orders leaves no blank row behind.
   */
  private static List<String> renderLine(
      Config.Line line,
      Map<String, String[]> columns,
      int row,
      String inject,
      Map<String, Repeat.Spec> eachInfo,
      Map<String, Pool.Table> pools) {
    if (line.isGroup()) {
      return Each.renderGroup(
          line, row, inject, eachInfo, poolsAt(columns, pools, row), lookup(columns, row));
    }
    String listName = line.each() == null ? null : line.each().trim();
    if (listName != null && !listName.isEmpty()) {
      return Each.render(
          line, listName, row, inject, eachInfo, poolsAt(columns, pools, row),
          lookup(columns, row));
    }
    StringBuilder text = new StringBuilder();
    for (Config.DataPart part : line.parts()) {
      if (part.ifExpr() == null || condition(part.ifExpr(), columns, row)) {
        text.append(part.text());
      }
    }
    return List.of(Interpolate.apply(text.toString(), inject, lookup(columns, row)) + "\n");
  }

  /** One row's view of the columns, shared by the interpolator and the {@code if} evaluator. */
  private static Interpolate.Lookup lookup(Map<String, String[]> columns, int row) {
    return new Interpolate.Lookup() {
      @Override
      public boolean has(String name) {
        return columns.containsKey(name);
      }

      @Override
      public String value(String name) {
        String[] column = columns.get(name);
        return column == null || column[row] == null ? "" : column[row];
      }

      @Override
      public List<String> items(String name) {
        return itemsAt(columns, name, row);
      }
    };
  }

  /**
   * Whether a composed body builds a value of its own.
   *
   * <p>A body of nothing but named items — fields and constants — has none.
   */
  static boolean composesOwnValue(List<Config.Item> items) {
    return items.stream()
        .anyMatch(item -> item.constantName() == null && (item.gen() != null || item.text() != null));
  }

  /** The same spec with its composed body's named gens spelled out as fields. */
  static Config.SequenceSpec withFieldsOf(Config.SequenceSpec spec) {
    List<Config.Field> fields = new ArrayList<>();
    for (Config.Item item : spec.items()) {
      if (item.field() != null) {
        fields.add(item.field());
      }
    }
    return new Config.SequenceSpec(
        spec.name(), spec.parent(), null, fields, spec.items(), null, null, null, null,
        spec.distinctGroups(), spec.uniq());
  }

}
