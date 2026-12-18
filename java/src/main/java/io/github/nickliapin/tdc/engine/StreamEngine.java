package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.expr.MatchKey;
import io.github.nickliapin.tdc.date.DateFormatter;
import io.github.nickliapin.tdc.date.DateGen;
import io.github.nickliapin.tdc.date.DateStep;
import io.github.nickliapin.tdc.date.PlainDateTime;
import io.github.nickliapin.tdc.distribution.Deck;
import io.github.nickliapin.tdc.expr.Evaluate;
import io.github.nickliapin.tdc.format.Interpolate;
import io.github.nickliapin.tdc.format.Mask;
import io.github.nickliapin.tdc.format.Transforms;
import io.github.nickliapin.tdc.generators.HttpColumn;
import io.github.nickliapin.tdc.generators.Counter;
import io.github.nickliapin.tdc.generators.DateOffset;
import io.github.nickliapin.tdc.generators.AdvancedRegexGen;
import io.github.nickliapin.tdc.generators.FileGen;
import io.github.nickliapin.tdc.generators.Formula;
import io.github.nickliapin.tdc.generators.Quantile;
import io.github.nickliapin.tdc.generators.Imperfections;
import io.github.nickliapin.tdc.generators.NumberGen;
import io.github.nickliapin.tdc.generators.Repeat;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.packs.DataPacks;
import io.github.nickliapin.tdc.pattern.PatternGen;
import io.github.nickliapin.tdc.prng.Permute;
import io.github.nickliapin.tdc.prng.Prng;
import io.github.nickliapin.tdc.prng.Seekable;
import io.github.nickliapin.tdc.sequence.Assertions;
import io.github.nickliapin.tdc.sequence.Pool;
import io.github.nickliapin.tdc.stats.Timeseries;
import java.io.IOException;
import java.io.UncheckedIOException;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.IntFunction;

/**
 * The streaming engine: a row is computed from its own index, and nothing else is kept.
 *
 * <p>The in-memory engine materializes every column before writing a byte, so a run costs memory
 * proportional to its size. That is the right trade for a thousand rows and impossible for a
 * billion. Here each value is a function of the row number, so memory is proportional to the
 * width of one row and a file of any length costs the same.
 *
 * <p>Two things make that possible, and both live in {@code prng}: draws keyed by
 * {@code seed | stream | index} instead of taken in order, and a permutation that can be
 * evaluated at one position. The second is what keeps an exact {@code percent=} exact — the
 * quota is laid out and then shuffled by a bijection nobody has to materialize. The same trick
 * carries everything that divides a column into shares: {@code <mix>}, weighted packs, weighted
 * file columns, {@code repeat=} lengths, and the length groups of a weighted number.
 *
 * <p>What this engine will not do, it refuses by name rather than approximating. A weighted
 * choice inside {@code advanced_regex}, a percent-weighted {@code uniq}, a running total: each
 * needs the whole column at once, and answering from one row would produce data that looks right
 * and is not. Those configs belong to another engine, and the router sends them there.
 */
public final class StreamEngine {

  /** A column that answers per row. {@code null} means the row is outside a parent filter. */
  public interface Column {
    String valueAt(int row);
  }

  /** What a column has to expose to be a parent: its values and a child's rank. */
  private interface ParentCapable {
    boolean hasValue(String value);

    /**
     * The list's values, in order — what an {@code if=} condition on this column is asked about
     * to learn which value's rows a branch takes (see {@link IfBranchKey}). {@code null} when the
     * column does not list them.
     */
    default List<String> values() {
      return null;
    }

    /**
     * Row {@code row}'s rank within {@code value}'s sub-population — its rank in the parent's
     * deck — or {@code null} if the row is not in it.
     */
    Integer childRankAt(int row, String value);

    /**
     * The rows dealt {@code value}, numbered densely: how many there are, and a rank's place among
     * them. A uniq member under this parent is dealt whole-run over exactly those rows, so it
     * needs both. {@code null} where neither can be answered a row at a time — the in-memory
     * engine then runs the config.
     */
    default DenseRanks denseOf(String value) {
      return null;
    }
  }

  /** A value's rows numbered {@code 0 … size − 1}, from the ranks the parent deals them. */
  private record DenseRanks(int size, java.util.function.IntUnaryOperator at) {}

  /**
   * Where a sequence's population index for a row comes from.
   *
   * <p>There is deliberately no size here. A layout dealt over a domain reads the population
   * index and nothing else — a deck has no use for the number of rows it will be asked about, and
   * a layout that read it would move every row the moment the run grew.
   *
   * <p>{@code wholeRun} is set when the column takes part in a uniq: its layouts are then dealt
   * whole-run over this many rows, and {@code popIndexAt} hands out exactly {@code 0 … wholeRun −
   * 1}. The one place a size is a layout input.
   */
  private record Domain(IntFunction<Integer> popIndexAt, Integer wholeRun) {
    Domain(IntFunction<Integer> popIndexAt) {
      this(popIndexAt, null);
    }
  }

  /** The whole run: every row is its own population index. */
  private static final Domain FULL_DOMAIN = new Domain(row -> row);

  /** One generator's contribution: its column, whether a child may filter on it, and its flag. */
  private record Built(Column column, ParentCapable parent, String flagName, Column flag) {
    Built(Column column) {
      this(column, null, null, null);
    }
  }

  /**
   * Raised for a config this engine cannot answer row by row; the router picks another.
   *
   * <p>The message is carried verbatim. A prefix added here would reach the user only because of
   * which package they installed, and would land on refusals that already word themselves fully —
   * which is how one refusal came to read four ways across the five implementations.
   */
  public static final class Unsupported extends RuntimeException {

    private static final long serialVersionUID = 1L;

    Unsupported(String message) {
      super(message);
    }
  }

  /** The one refusal sentence, worded as the reference words it. */
  private static Unsupported unsupported(String feature, String name) {
    return new Unsupported(
        "stream mode: "
            + feature
            + " (\""
            + name
            + "\") is not supported yet — use mode=\"disk\" instead "
            + "(the router then picks an engine that can), or remove it.");
  }

  /** Types whose value is built here and whose modifiers therefore apply here too. */
  private static final Set<String> INLINE_TYPES =
      Set.of("text", "increment", "decrement", "timeseries", "pattern");

  /**
   * How many redraws {@code <distinct>} gets before it gives up.
   *
   * <p>A fuse, not a tuning knob. Without one, three fields over a pool of two values would loop
   * for as long as the run lasts and look like a hang rather than the impossible request it is.
   */
  private static final int DISTINCT_FUSE = 64;


  private final Config config;
  private final DataPacks packs;
  private final long nowMillis;
  private final Path baseDir;
  private final String seed;
  private final int count;
  private final Map<String, Column> columns = new LinkedHashMap<>();
  private final Map<String, ParentCapable> parents = new LinkedHashMap<>();
  private final boolean exactUniq;
  private final Progress onProgress;
  /** Every {@code type="http"} column of the run, fetched batch by batch as rows are read. */
  private final HttpColumn.Session http;
  /** Arrangements worked out elsewhere, keyed by the group's label. */
  private final Map<String, Map<Integer, List<String>>> uniqPlan;
  /** Where an arrangement worked out HERE goes, so the others need not repeat it. */
  private final java.util.function.BiConsumer<String, Map<Integer, List<String>>> onUniqPlan;
  private Map<String, Pool.Table> poolTables = Map.of();
  /** A list column's elements by row — a per-row pool's field, a {@code repeat=} sequence. */
  private final Map<String, IntFunction<List<String>>> items = new LinkedHashMap<>();
  /** Every per-row pool by name: the table a row builds when it is read. */
  private final Map<String, RowPools.Walk> rowPools = new LinkedHashMap<>();
  /**
   * The instants of the date columns some offset measures from, row by row. The in-memory engine
   * keeps them in an array beside the text; a streaming column has none, so it answers per row.
   */
  private final Map<String, IntFunction<Long>> instants = new LinkedHashMap<>();
  /** The columns some date offset measures from, wherever the offset stands. */
  private Set<String> offsetSources = Set.of();

  private StreamEngine(
      Config config,
      DataPacks packs,
      long nowMillis,
      Path baseDir,
      boolean exactUniq,
      Progress onProgress,
      Map<String, Map<Integer, List<String>>> uniqPlan,
      java.util.function.BiConsumer<String, Map<Integer, List<String>>> onUniqPlan) {
    this.uniqPlan = uniqPlan;
    this.onUniqPlan = onUniqPlan;
    this.config = config;
    this.packs = packs;
    this.nowMillis = nowMillis;
    this.baseDir = baseDir;
    this.seed = config.seed();
    this.count = config.count();
    this.exactUniq = exactUniq;
    this.onProgress = onProgress;
    // A column checked for repeats is read twice — once to check, once to write — and the service
    // must be asked once, so then its answers are kept on disk.
    this.http =
        HttpColumn.Session.detached(
            seed, baseDir, count, this::valueAt, !HttpUniq.sequences(config).isEmpty());
  }

  /**
   * Render straight to a sink, one record at a time.
   *
   * <p>Nothing accumulates: the caller can hand this a file writer and the run's memory stays
   * flat however many records it produces.
   */
  public static void render(
      Config config, DataPacks packs, long nowMillis, Path baseDir, Appendable out) {
    StreamEngine engine = new StreamEngine(config, packs, nowMillis, baseDir, false, null, null, null);
    engine.buildColumns();
    engine.write(out, 0, engine.count);
  }

  /**
   * Rows {@code [start, stop)} of the same run, and nothing else.
   *
   * <p>This is what lets a run be split across threads. Every value here is a function of its own
   * row number — that is what the seekable generator buys — so a shard needs to know nothing about
   * the rows before it. The opening fixture belongs to whoever owns row zero and the closing one to
   * whoever owns the last row; the between-blocks delimiter is keyed to the GLOBAL row number, so
   * the piece that ends at row k-1 still emits it and the piece that starts at k does not repeat
   * it. Concatenating the pieces in order therefore gives exactly the bytes one thread would have
   * written — a property of this method, not of luck.
   */
  public static void renderRows(
      Config config,
      DataPacks packs,
      long nowMillis,
      Path baseDir,
      Appendable out,
      int start,
      int stop) {
    renderRows(config, packs, nowMillis, baseDir, out, start, stop, null);
  }

  /** The same, reporting the rows of ITS OWN range as it writes them. */
  public static void renderRows(
      Config config,
      DataPacks packs,
      long nowMillis,
      Path baseDir,
      Appendable out,
      int start,
      int stop,
      Progress onProgress) {
    renderRows(config, packs, nowMillis, baseDir, out, start, stop, onProgress, false, null);
  }

  /**
   * The same again, on the engine the config asks for and holding an arrangement it was
   * given rather than working one out.
   *
   * <p>Both matter for a {@code <uniq>} group. Such a config runs on engine 3, so a worker
   * has to be told to build it exactly; and deciding which rows the group moves where is a
   * pass over every row, so a worker that repeated it would make splitting the file slower
   * than not splitting it. The coordinator works it out once and hands it down.
   */
  public static void renderRows(
      Config config,
      DataPacks packs,
      long nowMillis,
      Path baseDir,
      Appendable out,
      int start,
      int stop,
      Progress onProgress,
      boolean exactUniq,
      Map<String, Map<Integer, List<String>>> uniqPlan) {
    StreamEngine engine =
        new StreamEngine(config, packs, nowMillis, baseDir, exactUniq, onProgress, uniqPlan, null);
    engine.buildColumns();
    engine.http.restrict(start, Math.min(stop, engine.count));
    engine.write(out, start, Math.min(stop, engine.count));
  }

  /**
   * One engine built for a worker of a split run, which renders several separate spans of it.
   *
   * <p>A split run deals its blocks in turn to the workers, so a worker owns every {@code
   * stride}-th block rather than one range. Building the columns is the expensive half of a run —
   * packs loaded, an arrangement read in — and every block reads the same ones, so it is done once
   * here and each block is then only rendered. The spans must be asked for in increasing order.
   */
  public static final class Prepared {
    private final StreamEngine engine;

    private Prepared(StreamEngine engine) {
      this.engine = engine;
    }

    /** Rows {@code [start, stop)}, with the fixtures that belong to them — see {@link #renderRows}. */
    public void writeRows(Appendable out, int start, int stop) {
      engine.write(out, start, Math.min(stop, engine.count));
    }
  }

  /**
   * Build the engine for the worker that owns blocks {@code offset}, {@code offset + stride}, …
   * of {@code blockSize} rows each.
   *
   * <p>The blocks go with it so that an http column reads ahead into this worker's blocks and never
   * into another's: the batch in the block between two of its own belongs to the next worker, and
   * asking for it here would send it twice. {@code blockSize} is a whole number of batches, so no
   * batch lies in two blocks.
   */
  public static Prepared prepare(
      Config config,
      DataPacks packs,
      long nowMillis,
      Path baseDir,
      Progress onProgress,
      boolean exactUniq,
      Map<String, Map<Integer, List<String>>> uniqPlan,
      int blockSize,
      int stride,
      int offset) {
    StreamEngine engine =
        new StreamEngine(config, packs, nowMillis, baseDir, exactUniq, onProgress, uniqPlan, null);
    engine.buildColumns();
    engine.http.restrict(0, engine.count, blockSize, stride, offset);
    return new Prepared(engine);
  }

  /**
   * Work out every env-level {@code <uniq>} arrangement and produce not one row.
   *
   * <p>Building the columns IS the analysis — that is where the collisions are found and the
   * rearrangement decided — so this costs exactly one pass and hands each answer to
   * {@code onUniqPlan} as it lands.
   */
  public static void planUniq(
      Config config,
      DataPacks packs,
      long nowMillis,
      Path baseDir,
      boolean exactUniq,
      Progress onProgress,
      java.util.function.BiConsumer<String, Map<Integer, List<String>>> onUniqPlan) {
    StreamEngine engine =
        new StreamEngine(config, packs, nowMillis, baseDir, exactUniq, onProgress, null, onUniqPlan);
    engine.buildColumns();
  }



  /** The same run collected into a string — for a result small enough to want one. */
  public static String renderToString(Config config, DataPacks packs, long nowMillis, Path baseDir) {
    StringBuilder out = new StringBuilder();
    render(config, packs, nowMillis, baseDir, out);
    return out.toString();
  }

  /**
   * The run as addressable records, computed on demand.
   *
   * <p>Iterating this holds one row at a time, so a caller can walk a run far larger than memory
   * and read the same values the in-memory engine would have given them.
   */
  public static RowSource rows(Config config, DataPacks packs, long nowMillis, Path baseDir) {
    return rows(config, packs, nowMillis, baseDir, false, null);
  }

  /** The same, reporting what it is doing as it goes. */
  public static RowSource rows(
      Config config, DataPacks packs, long nowMillis, Path baseDir, Progress onProgress) {
    return rows(config, packs, nowMillis, baseDir, false, onProgress);
  }

  /**
   * The same, with {@code exactUniq} deciding how a {@code uniq="true"} sequence is built.
   *
   * <p>False gives uniform distinct combinations, which is all this engine can promise on its
   * own. True builds each column to its exact quota instead and verifies the result on disk —
   * what the exact engine asks for, and the one place the two differ.
   */
  static RowSource rows(
      Config config,
      DataPacks packs,
      long nowMillis,
      Path baseDir,
      boolean exactUniq,
      Progress onProgress) {
    StreamEngine engine = new StreamEngine(config, packs, nowMillis, baseDir, exactUniq, onProgress, null, null);
    engine.buildColumns();
    return new RowSource() {
      @Override
      public int count() {
        return config.count();
      }

      @Override
      public List<String> sequenceNames() {
        List<String> out = new ArrayList<>();
        for (String name : engine.columns.keySet()) {
          if (!name.startsWith("_")) {
            out.add(name);
          }
        }
        return out;
      }

      @Override
      public String value(String column, int row) {
        return engine.valueAt(column, row);
      }

      @Override
      public boolean has(String column) {
        return engine.columns.containsKey(column);
      }

      @Override
      public List<String> items(String column, int row) {
        return engine.itemsAt(column, row);
      }

      @Override
      public String text() {
        StringBuilder out = new StringBuilder();
        engine.write(out, 0, engine.count);
        return out.toString();
      }

      @Override
      public void writeTo(Appendable out) {
        engine.write(out, 0, engine.count);
      }
    };
  }

  // ── columns ──────────────────────────────────────────────────────────────────────────────

  private void buildColumns() {
    // Pools are computed before anything streams — small, and off a derived seed, so the
    // bounded-memory promise is untouched and no other column moves.
    poolTables = MemoryEngine.buildPoolTables(config, packs, nowMillis, baseDir);
    offsetSources = BranchDerived.offsetSources(config);

    columns.put("_count", row -> String.valueOf(row + 1));
    columns.put("_first", row -> row == 0 ? "true" : "false");
    columns.put("_last", row -> row == count - 1 ? "true" : "false");
    columns.put("_total", row -> String.valueOf(count));

    Map<String, Config.SequenceSpec> byName = new LinkedHashMap<>();
    for (Config.SequenceSpec spec : config.sequences()) {
      byName.put(spec.name(), spec);
    }
    // A `repeat=` column is a list to the list functions: its cell split on its own separator,
    // read when asked, so the in-memory engine and this one hand `sum(Prices)` the same elements.
    for (Config.SequenceSpec spec : config.sequences()) {
      Repeat.Spec repeat =
          spec.gen() == null || "pool".equals(spec.gen().type())
              ? null
              : Repeat.parse(spec.gen().attrs());
      if (repeat != null) {
        String name = spec.name();
        items.put(name, row -> Repeat.split(valueAt(name, row), repeat.separator()));
      }
    }
    for (Config.SequenceSpec spec : config.sequences()) {
      // A pool built again for every row: read lazily, one row's table at a time.
      if (spec.isRowPool()) {
        registerRowPool(spec.rowPool());
        continue;
      }
      // An http column's uniq is a check of its answers, not an arrangement — see HttpUniq.
      if (spec.uniq() && !(spec.gen() != null && "http".equals(spec.gen().type()))) {
        buildUniq(spec);
        continue;
      }
      // A reference to a <pool>. The table was computed before the run, so only the per-row PICK
      // happens here — and it is seekable, so it costs the streaming engines nothing. A reference
      // under a parent needs the parent's materialised column to know which rows exist at all, so
      // that one goes to the in-memory engine rather than being guessed at.
      // A running total is the one construct that genuinely cannot be answered from a row
      // index: row 900,000,000 IS the sum of everything before it. That is not a gap in the
      // streaming builder, it is what "running" means — so it is refused by name and the router
      // hands the config to the in-memory engine.
      if (spec.gen() != null && "running".equals(spec.gen().type())) {
        throw new Unsupported(
            "a running total (\"" + spec.name() + "\") is the accumulation of every row before "
                + "it, so it cannot be computed one row at a time; the in-memory engine handles "
                + "it (run without a forced streaming engine)");
      }

      // Arithmetic over the columns beside it. Unlike the two refusals around it, a formula
      // reads only its OWN row, so the streaming engine answers it lazily exactly as it answers
      // a `<compute>`.
      if (spec.gen() != null && "formula".equals(spec.gen().type())) {
        String formulaSource = Formula.expressionOf(spec.gen().attrs());
        Integer formulaDecimals = Formula.decimalsOf(spec.gen().attrs());
        // `parent=` as a question about the row, asked of the lazy registry as the reference
        // does — not a quota of a finite parent, which a bare parent="Name" does not have.
        String parentRef = parentOf(spec);
        int parentDot = parentRef.indexOf('.');
        String parentName = parentDot < 0 ? parentRef : parentRef.substring(0, parentDot);
        String parentWanted = parentDot < 0 ? null : parentRef.substring(parentDot + 1);
        columns.put(
            spec.name(),
            row -> {
              if (!parentRef.isEmpty()) {
                String parentValue = valueAt(parentName, row);
                boolean kept =
                    parentWanted == null ? parentValue != null : parentWanted.equals(parentValue);
                if (!kept) {
                  return null;
                }
              }
              return Formula.valueAtRow(
                  formulaSource,
                  formulaDecimals,
                  row,
                  columns::containsKey,
                  name -> valueAt(name, row),
                  null,
                  name -> itemsAt(name, row));
            });
        continue;
      }

      // A statistic over the whole run is the stronger form of the same thing: it is not knowable
      // from the rows SO FAR either, because the rows after this one are part of the answer.
      if (spec.gen() != null && "stat".equals(spec.gen().type())) {
        throw new Unsupported(
            "a statistic (\"" + spec.name() + "\") is computed over every row of the run, "
                + "including the ones after this one, so it cannot be computed one row at a time; "
                + "the in-memory engine handles it (run without a forced streaming engine)");
      }

      // A date measured from another date streams for the same reason a formula does: row i
      // needs row i of its source and nothing else, and its draw is keyed by the row.
      if (DateOffset.isOffset(spec.gen())) {
        registerOffset(spec);
        continue;
      }

      if (spec.gen() != null && "pool".equals(spec.gen().type())) {
        if (!parentOf(spec).isEmpty()) {
          throw unsupported("a pool reference with parent=", spec.name());
        }
        // A `<uniq>` over references keeps its promise by REARRANGING the picks, and an
        // arrangement cannot be found a row at a time — it needs the whole column.
        // `<distinct>` is settled per row and streams fine; this one goes to memory, the same
        // way a running total does.
        for (List<String> g : config.envUniqGroups()) {
          if (g.contains(spec.name())) {
            throw unsupported("a pool reference inside a config-level <uniq>", spec.name());
          }
        }
        buildPoolReference(spec);
        continue;
      }
      if (spec.isConditional()) {
        buildConditional(spec);
        continue;
      }
      if (spec.isSwitch()) {
        buildSwitch(spec);
        continue;
      }
      if (spec.isComputed()) {
        // Derived from other columns and nothing else, so it resolves per row for free.
        Config.SequenceSpec computed = spec;
        columns.put(
            spec.name(),
            row ->
                io.github.nickliapin.tdc.compute.Compute.evaluateRow(
                    computed.name(),
                    (io.github.nickliapin.tdc.parser.generated.TDCParser.OpenCloseElementContext)
                        computed.compute(),
                    row,
                    name -> valueAt(name, row)));
        continue;
      }
      if (spec.isMix()) {
        // "#switch" is what the reference keys a top-level mix by — the construct was named
        // that before it was named <mix>, and the stream id is part of the seed contract.
        register(spec.name(), buildMix(spec.name() + "#switch", spec.mix(), domainFor(spec)));
        continue;
      }
      if (spec.isComposed()) {
        buildComposed(spec);
        continue;
      }
      if (spec.isCompound()) {
        buildCompound(spec);
        continue;
      }
      // A template whose address names another column: each row resolves its own address and
      // draws from the stream keyed by the row — the call the in-memory engine makes for the
      // same row. A row its parent filter leaves out has no value.
      if (MemoryEngine.isDynamicTemplate(spec.gen())) {
        Domain domain = domainFor(spec);
        Config.Gen gen = spec.gen();
        String name = spec.name();
        columns.put(
            name,
            row ->
                domain.popIndexAt().apply(row) == null
                    ? null
                    : MemoryEngine.dynamicTemplateRow(
                        gen, name, row, columns::containsKey, n -> valueAt(n, row), packs, config,
                        nowMillis, baseDir));
        continue;
      }
      Domain domain = domainFor(spec);
      register(spec.name(), buildGen(spec.name(), spec.gen(), domain));
      keepInstants(spec, domain);
    }

    for (List<String> group : config.envDistinctGroups()) {
      applyEnvDistinct(group, byName);
    }

    // Env-level <uniq> comes last, for the same reason <distinct> comes second-to-last: the
    // constraint is about a tuple, so every member has to exist before it can be looked at.
    for (List<String> group : config.envUniqGroups()) {
      applyEnvUniq(group, byName);
    }

    // A row asks for one column more than once: `if="Hash == ''"` and the line both read Hash,
    // and each read drew it from scratch. Every column is a function of the row alone, so the
    // last answer is kept and a second read on the same row is free.
    columns.replaceAll((name, column) -> rememberLastRow(column));
    io.github.nickliapin.tdc.generators.HttpColumn.inputWindows(config)
        .forEach((name, window) -> columns.computeIfPresent(name, (n, c) -> rememberRows(c, window)));

    // A service's answers marked uniq="true" are checked first, before a row is written.
    for (String name : HttpUniq.sequences(config)) {
      if (columns.containsKey(name)) {
        HttpUniq.check(name, row -> valueAt(name, row), count);
      }
    }
    // The same check the in-memory engine makes, on the same finished run: an assertion that only
    // held on one engine would be a check that depends on how the file was produced.
    Assertions.check(config, this::valueAt, columns::containsKey);
  }

  /**
   * Env-level {@code <uniq>}: the tuple of several sequences is unique across the run.
   *
   * <p>The in-memory engine draws the whole table, finds the repeated tuples and swaps values
   * until none is left. That is exact and it does not scale: repeats grow as the SQUARE of the row
   * count.
   *
   * <p>Here the columns stay seekable — each is already a function of the row number — and only
   * the repeats are touched. The repair streams every tuple through a sort to find them, which is
   * bounded memory, then rearranges the few offenders in RAM. Its own refusal hands a
   * pathologically tight config back to the in-memory engine, so nothing is lost when the space
   * really is too small.
   *
   * <p><b>This changes the arrangement.</b> A repaired dataset is not the one the in-memory engine
   * produced from the same seed. Both are correct — every tuple distinct, every column's multiset
   * untouched, so the percentages hold — but they are different arrangements.
   */
  private void applyEnvUniq(List<String> group, Map<String, Config.SequenceSpec> byName) {
    List<String> members = new ArrayList<>();
    for (String name : group) {
      if (columns.containsKey(name)) {
        members.add(name);
      }
    }
    if (members.size() < 2) {
      return;
    }
    String label = String.join(" × ", members);

    // A row where some member has no value — outside a parent= child's rows, or where no branch
    // fired — is not in the group at all, exactly as the in-memory engine leaves it (it takes only
    // the rows every member fills). Such a row is given a tuple of its own, so it never repeats,
    // and a block of its own, so it is never taken to donate a value: without both, an empty child
    // cell counted as a value and the repair moved a child's value onto a row its parent never
    // chose. Only a group with a member that can be empty pays for it.
    //
    // The private tuple rides on one member that can be empty — never on a switch subject,
    // because a switch reads its subject back from the registry while the row is being asked
    // about, and the subject would then ask about the row again.
    Set<String> subjectNames = new LinkedHashSet<>();
    for (String name : members) {
      Config.SequenceSpec spec = byName.get(name);
      if (spec != null && spec.switchSpec() != null) {
        subjectNames.add(spec.switchSpec().on());
      }
    }
    String carrier = null;
    // The columns as drawn, captured before the repaired ones replace them.
    List<Column> drawn = new ArrayList<>();
    for (String name : members) {
      if (canBeEmpty(byName.get(name))) {
        drawn.add(columns.get(name));
        if (carrier == null && !subjectNames.contains(name)) {
          carrier = name;
        }
      }
    }
    java.util.function.IntPredicate outside =
        carrier == null
            ? null
            : row -> {
              for (Column column : drawn) {
                if (column == null || column.valueAt(row) == null) {
                  return true;
                }
              }
              return false;
            };

    List<ExactUniq.Resolver> resolvers = new ArrayList<>(members.size());
    for (String name : members) {
      Column column = columns.get(name);
      boolean carries = name.equals(carrier);
      resolvers.add(
          row -> {
            if (carries && outside.test(row)) {
              return PRIVATE + row;
            }
            String value = column.valueAt(row);
            return value == null ? "" : value;
          });
    }

    // The columns a switch member is keyed by. Empty for an ordinary group, and then every row may
    // trade with every other, as it always could.
    List<Column> keyed = new ArrayList<>();
    for (String name : members) {
      Config.SequenceSpec spec = byName.get(name);
      if (spec == null || spec.switchSpec() == null) {
        continue;
      }
      String on = spec.switchSpec().on();
      Column subject = columns.get(on);
      if (subject != null && !keyed.contains(subject)) {
        keyed.add(subject);
      }
    }
    IntFunction<String> blockOf = null;
    if (!keyed.isEmpty()) {
      blockOf =
          row -> {
            // Any injective key groups the same rows; the separator cannot appear in a value.
            StringBuilder key = new StringBuilder();
            for (Column column : keyed) {
              if (key.length() > 0) {
                key.append(ExactUniq.JOIN);
              }
              String value = column.valueAt(row);
              key.append(value == null ? "" : value);
            }
            return key.toString();
          };
    }
    if (outside != null) {
      IntFunction<String> subjectOf = blockOf;
      blockOf =
          row -> {
            if (outside.test(row)) {
              return PRIVATE;
            }
            return subjectOf == null ? "" : subjectOf.apply(row);
          };
    }

    // Told rather than worked out, when a coordinator already did it — and told back when
    // this IS the coordinator. The label is the key on both sides.
    ExactUniq.Plan plan =
        uniqPlan == null && onUniqPlan == null
            ? null
            : new ExactUniq.Plan(
                uniqPlan == null ? null : uniqPlan.get(label),
                onUniqPlan == null ? null : moved -> onUniqPlan.accept(label, moved));
    Map<String, ExactUniq.Resolver> repaired =
        ExactUniq.repair(
            members, resolvers, count, "\"" + label + "\"", baseDir, blockOf, onProgress, plan);
    for (String name : members) {
      ExactUniq.Resolver resolver = repaired.get(name);
      Column original = columns.get(name);
      if (name.equals(carrier) && original != null) {
        // The carrier hands an outside row its own value back in place of the private tuple —
        // the only rows that hold one, since a unique tuple is never moved.
        columns.put(
            name,
            row -> {
              String value = resolver.valueAt(row);
              return value != null && value.startsWith(PRIVATE) ? original.valueAt(row) : value;
            });
      } else {
        columns.put(name, resolver::valueAt);
      }
    }
  }

  /** The prefix of a tuple no generated value can take: a row outside a uniq group carries it. */
  private static final String PRIVATE = "\u0000";

  /** Can this member of a uniq group have no value on a row? */
  private boolean canBeEmpty(Config.SequenceSpec spec) {
    return spec != null
        && (!parentOf(spec).isEmpty() || spec.isConditional() || spec.switchSpec() != null);
  }

  /**
   * Env-level {@code <distinct>}: the named sequences differ from each other on every row.
   *
   * <p>Layered over the columns already built rather than folded into them, because the
   * constraint is between sequences that are otherwise independent. A collision redraws on a
   * fresh stream, in a fixed order, so every implementation repairs the same row the same way.
   */
  private void applyEnvDistinct(List<String> group, Map<String, Config.SequenceSpec> byName) {
    List<String> members = new ArrayList<>();
    Map<String, Config.Gen> genByName = new LinkedHashMap<>();
    for (String name : group) {
      Config.SequenceSpec member = byName.get(name);
      if (member == null || !columns.containsKey(name)) {
        continue;
      }
      if (member.isMix()) {
        throw unsupported("<distinct> member \"" + name + "\" is a <mix>", name);
      }
      if (member.isSwitch()) {
        throw unsupported("<distinct> member \"" + name + "\" is a <switch>", name);
      }
      if (member.gen() == null) {
        throw unsupported("<distinct> member \"" + name + "\" (must be a simple sequence)", name);
      }
      members.add(name);
      genByName.put(name, member.gen());
    }
    if (members.size() < 2) {
      return;
    }

    Map<String, Column> base = new LinkedHashMap<>();
    for (String name : members) {
      base.put(name, columns.get(name));
    }

    RowRepair repair =
        new RowRepair(
            row -> {
              Map<String, String> values = new LinkedHashMap<>();
              for (String name : members) {
                values.put(name, base.get(name).valueAt(row));
              }
              Set<String> seen = new LinkedHashSet<>();
              for (String name : members) {
                String value = values.get(name);
                if (value == null) {
                  continue; // an inactive row, filtered out by its parent
                }
                int attempt = 0;
                while (seen.contains(value)) {
                  attempt++;
                  if (attempt > DISTINCT_FUSE) {
                    throw new IllegalStateException(
                        "stream mode: <distinct> across sequences: could not find a value for "
                            + "sequence \""
                            + name
                            + "\" different from the others after "
                            + DISTINCT_FUSE
                            + " attempts — its source likely has too few distinct values.");
                  }
                  value =
                      first(
                          genValues(
                              genByName.get(name),
                              Seekable.generator(seed, name + "#ed" + attempt, row),
                              null,
                              row));
                }
                values.put(name, value);
                seen.add(value);
              }
              return values;
            });

    for (String name : members) {
      columns.put(name, row -> repair.at(row).get(name));
    }
  }

  /**
   * A pool reference as LAZY columns.
   *
   * <p>A pool is small and computed before the run starts, so it never threatens the streaming
   * engines' bounded memory: what streams is the two thousand patients, not the thirty doctors.
   * And because the member pick is seekable by row, row 900,000 gets its doctor without the
   * 899,999 before it existing.
   */
  /** Everything one reference needs to answer "which member for this row". */
  private record RefParams(
      String name,
      String pool,
      Pool.Table table,
      String expression,
      String[] equality,
      Map<String, List<Integer>> buckets) {}

  /** The members row {@code row} may draw from: all of them, or what a filter leaves. */
  private List<Integer> poolCandidates(RefParams p, int row) {
    if (p.expression().isEmpty()) {
      List<Integer> all = new ArrayList<>(p.table().count());
      for (int m = 0; m < p.table().count(); m++) {
        all.add(m);
      }
      return all;
    }
    List<Integer> eligible;
    String detail;
    if (p.equality() != null) {
      String wanted = valueAt(p.equality()[1], row);
      if (wanted == null) {
        wanted = "";
      }
      eligible = p.buckets().getOrDefault(MatchKey.of(wanted), List.of());
      detail = " (" + p.equality()[1] + "=\"" + wanted + "\")";
    } else {
      eligible = new ArrayList<>();
      Map<String, String> read = new java.util.LinkedHashMap<>();
      for (int m = 0; m < p.table().count(); m++) {
        if (Evaluate.asCondition(
            p.expression(), new StreamMemberScope(p.table(), m, row, read))) {
          eligible.add(m);
        }
      }
      detail = Pool.rowValuesDetail(read);
    }
    if (eligible.isEmpty()) {
      throw new IllegalStateException(
          Pool.noCandidateMessage(p.pool(), p.expression(), row, detail));
    }
    return eligible;
  }

  /**
   * Draw one of {@code candidates} for {@code row}, on the reference's own stream.
   *
   * <p>Attempt 0 is the plain stream, so a reference in no group produces exactly what it always
   * did. A repair draw is a NEW stream named for the attempt — both names are contract.
   */
  private int drawFrom(String refName, List<Integer> candidates, int row, int attempt) {
    String stream =
        attempt == 0 ? Pool.refStream(refName) : Pool.refStream(refName) + "#ed" + attempt;
    int slot = Seekable.nextInt(seed, stream, row, candidates.size());
    return slot < candidates.size() ? candidates.get(slot) : 0;
  }

  /** Walk the group in declaration order; a member already taken is drawn again. */
  private int memberInGroup(List<RefParams> group, String wanted, int row) {
    List<Integer> taken = new ArrayList<>();
    for (RefParams p : group) {
      List<Integer> candidates = poolCandidates(p, row);
      int pick = drawFrom(p.name(), candidates, row, 0);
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
                  + p.name()
                  + "\" — the sequences in this group have taken every candidate the pool "
                  + "offers. A group of "
                  + group.size()
                  + " references needs "
                  + group.size()
                  + " members to choose from.");
        }
        pick = drawFrom(p.name(), free, row, 1);
      }
      if (p.name().equals(wanted)) {
        return pick;
      }
      taken.add(pick);
    }
    return 0;
  }

  /** The {@code <distinct>} group this reference belongs to, whole, or {@code null}. */
  private List<RefParams> poolGroup(Config.SequenceSpec spec, RefParams self) {
    List<String> group = null;
    for (List<String> g : config.envDistinctGroups()) {
      if (g.contains(spec.name())) {
        group = g;
        break;
      }
    }
    if (group == null) {
      return null;
    }
    List<RefParams> members = new ArrayList<>();
    for (String name : group) {
      if (name.equals(spec.name())) {
        members.add(self);
        continue;
      }
      Config.SequenceSpec other = null;
      for (Config.SequenceSpec s : config.sequences()) {
        if (name.equals(s.name())) {
          other = s;
          break;
        }
      }
      if (other == null || other.gen() == null || !"pool".equals(other.gen().type())) {
        continue;
      }
      String otherPool = other.gen().attr("value", "").trim();
      Pool.Table otherTable = poolTables.get(otherPool);
      if (otherTable == null || otherTable.count() < 1) {
        continue;
      }
      String otherExpr = other.gen().attr("filter", "").trim();
      String[] otherEq =
          otherExpr.isEmpty()
              ? null
              : Pool.parseEqualityFilter(otherExpr, otherTable, columns::containsKey);
      Map<String, List<Integer>> otherBuckets =
          otherEq == null ? null : Pool.bucketByField(otherTable, otherEq[0]);
      members.add(
          new RefParams(name, otherPool, otherTable, otherExpr, otherEq, otherBuckets));
    }
    return members.size() < 2 ? null : members;
  }

  private void buildPoolReference(Config.SequenceSpec spec) {
    String poolName = spec.gen().attr("value", "").trim();
    RowPools.Walk lived = rowPools.get(poolName);
    if (lived != null && lived.group()) {
      buildGroupPoolReference(spec, poolName, lived);
      return;
    }
    Pool.Table table = poolTables.get(poolName);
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

    RefParams params = new RefParams(spec.name(), poolName, table, expression, equality, buckets);
    // If a config-level `<distinct>` holds this reference, remember the whole group. Built from
    // the config, because a sibling's pick is not a column.
    List<RefParams> group = poolGroup(spec, params);

    IntFunction<Integer> memberAt =
        row ->
            // Inside a group the answer is not this reference's alone: the ones declared before
            // it have already taken members out of this row.
            group == null
                ? drawFrom(params.name(), poolCandidates(params, row), row, 0)
                : memberInGroup(group, params.name(), row);

    for (String field : table.fields()) {
      List<String> column = table.columns().getOrDefault(field, List.of());
      columns.put(
          spec.name() + "." + field,
          row -> {
            int m = memberAt.apply(row);
            return m < column.size() ? column.get(m) : "";
          });
    }
  }

  /**
   * A reference to a pool shared by a group of rows: each row takes one member of its group's
   * table, by the ordinary pick over that table — see GroupPools#members. A row with no group, or
   * a group with no members, reads blank.
   */
  private void buildGroupPoolReference(
      Config.SequenceSpec spec, String poolName, RowPools.Walk lived) {
    String expression = spec.gen().attr("filter", "").trim();
    IntFunction<GroupPools.Member> memberAt =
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
              RefParams params =
                  new RefParams(
                      spec.name(),
                      poolName,
                      table,
                      expression,
                      equality,
                      equality == null ? null : Pool.bucketByField(table, equality[0]));
              return row -> poolCandidates(params, row);
            });
    for (String field : lived.fields()) {
      columns.put(
          spec.name() + "." + field,
          row -> {
            GroupPools.Member member = memberAt.apply(row);
            return member == null ? null : member.field(field);
          });
    }
  }

  /** A candidate member's fields first, then the row's columns. */
  private final class StreamMemberScope implements Evaluate.Scope {

    private final Pool.Table table;
    private final int member;
    private final int row;
    /** The ROW columns the filter read, and what they held — see Pool.rowValuesDetail. */
    private final Map<String, String> read;

    StreamMemberScope(Pool.Table table, int member, int row, Map<String, String> read) {
      this.table = table;
      this.member = member;
      this.row = row;
      this.read = read;
    }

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
      String value = valueAt(name, row);
      String text = value == null ? "" : value;
      if (columns.containsKey(name)) {
        read.put(name, text);
      }
      return text;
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
   * {@code <pool per="row">} read lazily: each field resolves row {@code i} by building that row's
   * table — once, thanks to the last-row cache — and nothing is held for any other row.
   */
  private void registerRowPool(Config.RowPoolSpec pool) {
    List<String> above = new ArrayList<>();
    for (String name : columns.keySet()) {
      if (!name.startsWith("_")) {
        above.add(name);
      }
    }
    if (pool.lifetime() != null) {
      registerGroupPool(pool, above);
      return;
    }
    RowPools.Access access =
        new RowPools.Access(
            pool,
            config.sequences(),
            above,
            this::valueAt,
            // A member measuring a date from its row reads the instant behind the row's date, as
            // it does in memory — the value, not how format= spelled it.
            (name, row) -> instantAt(name, row),
            instants::containsKey,
            config,
            packs,
            nowMillis,
            baseDir,
            poolTables);
    rowPools.put(
        pool.name(),
        new RowPools.Walk(access::tableAt, access.maxMembers(), access.fields(), false));
    for (String field : access.fields()) {
      String path = pool.name() + "." + field;
      columns.put(
          path,
          row -> String.join(",", access.tableAt(row).columns().getOrDefault(field, List.of())));
      items.put(path, row -> access.tableAt(row).columns().getOrDefault(field, List.of()));
    }
    columns.put(pool.name() + "._length", row -> String.valueOf(access.tableAt(row).count()));
  }

  /**
   * A pool shared by a group of rows ({@code per="Day"}, {@code renew=}), read lazily: the same
   * names as a per-row pool, each row reading its group's table, and {@code G._renewed}. A
   * {@code --jobs} worker starting inside a group needs nothing from the others — its first row
   * walks back to where the group began (see GroupPools).
   */
  private void registerGroupPool(Config.RowPoolSpec pool, List<String> above) {
    Config.GroupLifetime lifetime = pool.lifetime();
    GroupPools.Access access =
        new GroupPools.Access(
            pool,
            config.sequences(),
            above,
            this::valueAt,
            (name, row) -> instantAt(name, row),
            instants::containsKey,
            row ->
                lifetime instanceof Config.GroupLifetime.Renew renew
                    && condition(renew.expr(), row),
            config,
            packs,
            nowMillis,
            baseDir,
            poolTables);
    rowPools.put(
        pool.name(),
        new RowPools.Walk(access::tableAt, access.maxMembers(), access.fields(), true));
    for (String field : access.fields()) {
      String path = pool.name() + "." + field;
      columns.put(
          path,
          row -> String.join(",", access.tableAt(row).columns().getOrDefault(field, List.of())));
      items.put(path, row -> access.tableAt(row).columns().getOrDefault(field, List.of()));
    }
    columns.put(pool.name() + "._length", row -> String.valueOf(access.tableAt(row).count()));
    columns.put(pool.name() + "._renewed", row -> String.valueOf(access.renewedAt(row)));
  }

  /** {@code name}'s elements on {@code row} when it is a list column; {@code null} otherwise. */
  private List<String> itemsAt(String name, int row) {
    IntFunction<List<String>> list = items.get(name);
    return list == null ? null : list.apply(row);
  }

  /** The pools an {@code each} may walk on {@code row} — see {@link Each.Pools}. */
  private Each.Pools poolsAt(int row) {
    return new Each.Pools() {
      @Override
      public Pool.Table table(String name) {
        RowPools.Walk walk = rowPools.get(name);
        return walk != null ? walk.tableAt().apply(row) : poolTables.get(name);
      }

      @Override
      public long keyBase(String name) {
        RowPools.Walk walk = rowPools.get(name);
        return walk == null ? 0 : (long) row * walk.maxMembers();
      }
    };
  }

  private void register(String name, Built built) {
    columns.put(name, built.column());
    if (built.parent() != null) {
      parents.put(name, built.parent());
    }
    if (built.flagName() != null && built.flag() != null) {
      columns.put(built.flagName(), built.flag());
    }
  }

  /**
   * A composed sequence: the body in declaration order, each part on a stream of its own.
   *
   * <p>Parts are numbered among the UNNAMED ones ({@code #p0}, {@code #p1}, …), so adding a
   * literal between two gens moves nothing. A row outside the parent's filter has no value in any
   * part, and the composed cell is absent rather than a string of bare literals.
   */
  private void buildComposed(Config.SequenceSpec spec) {
    Domain domain = domainFor(spec);
    List<Object> parts = new ArrayList<>();
    Map<String, Column> fields = new LinkedHashMap<>();
    int unnamed = 0;
    // A named field that draws, read only when no unnamed part does. It answers the one question
    // the literals cannot — whether this row is inside the parent's filter — so the ordinary path
    // costs nothing.
    Column witness = null;
    // Every named field that can number a child, by its dotted name — see advertiseFields.
    Map<String, ParentCapable> fieldParents = new LinkedHashMap<>();

    for (Config.Item item : spec.items()) {
      if (item.constantName() != null) {
        String constant = item.text() == null ? "" : item.text();
        columns.put(
            spec.name() + "." + item.constantName(),
            row -> domain.popIndexAt().apply(row) == null ? null : constant);
        continue;
      }
      if (item.text() != null) {
        parts.add(item.text());
        continue;
      }
      if (item.field() != null) {
        String fieldId = spec.name() + "." + item.field().name();
        Built built = buildGen(fieldId, item.field().gen(), domain);
        columns.put(fieldId, built.column());
        fields.put(item.field().name(), built.column());
        if (built.parent() != null) {
          fieldParents.put(fieldId, built.parent());
        }
        if (witness == null) {
          witness = built.column();
        }
        continue;
      }
      String partId = spec.name() + "#p" + unnamed++;
      Built built = buildGen(partId, item.gen(), domain);
      parts.add(built.column());
    }

    applyDistinct(MemoryEngine.withFieldsOf(spec), fields);
    advertiseFields(spec, fieldParents);

    if (!MemoryEngine.composesOwnValue(spec.items())) {
      return;
    }

    int drawn = unnamed;
    Column applicable = witness;
    columns.put(
        spec.name(),
        row -> {
          StringBuilder text = new StringBuilder();
          boolean active = false;
          for (Object part : parts) {
            if (part instanceof String literal) {
              text.append(literal);
              continue;
            }
            String value = ((Column) part).valueAt(row);
            if (value == null) {
              continue;
            }
            active = true;
            text.append(value);
          }
          if (drawn > 0) {
            return active ? text.toString() : null;
          }
          // Nothing unnamed draws here, so the value is the literals alone — constant, but still
          // absent on a row this sequence does not apply to. A named field draws for exactly those
          // rows and is asked instead.
          if (applicable != null && applicable.valueAt(row) == null) {
            return null;
          }
          return text.toString();
        });
  }

  private void buildCompound(Config.SequenceSpec spec) {
    Domain domain = domainFor(spec);
    Map<String, Column> fields = new LinkedHashMap<>();
    Map<String, ParentCapable> fieldParents = new LinkedHashMap<>();
    for (Config.Field field : spec.fields()) {
      // A field's column, and the deck it was dealt from for a branch keyed on it (see
      // advertiseFields). A `parent=` or an `anomaly_flag=` pointing at a field is not something
      // the reference offers.
      String fieldId = spec.name() + "." + field.name();
      Built built = buildGen(fieldId, field.gen(), domain);
      columns.put(fieldId, built.column());
      fields.put(field.name(), built.column());
      if (built.parent() != null) {
        fieldParents.put(fieldId, built.parent());
      }
    }
    applyDistinct(spec, fields);
    advertiseFields(spec, fieldParents);
  }

  /**
   * Advertise a compound's fields as parents under their dotted names ({@code P.g}), so a {@code
   * <switch on="P.g">} or an {@code if="P.g == 'M'"} branch is numbered by the field's deck — the
   * same ranks the in-memory engine keeps for the field. A compound with {@code <distinct>} or
   * {@code uniq="true"} rearranges its fields after the draw, so the deck no longer says which row
   * holds which value, and none of its fields is advertised. The in-memory engine forgets the same
   * decks ({@code PerRow#forgetFieldLayouts}).
   */
  private void advertiseFields(Config.SequenceSpec spec, Map<String, ParentCapable> fields) {
    if (spec.distinctGroups() != null || spec.uniq()) {
      return;
    }
    parents.putAll(fields);
  }

  /**
   * The rows a sequence covers.
   *
   * <p>A child of {@code parent="Gender.Male"} exists only on the male rows, and its own draws
   * are numbered within that subset — otherwise the values it produces would depend on how many
   * rows the parent happened to give it, which is not knowable one row at a time.
   */
  private Domain domainOf(Config.SequenceSpec spec) {
    String reference = parentOf(spec);
    if (reference.isEmpty()) {
      return FULL_DOMAIN;
    }
    int dot = reference.indexOf('.');
    if (dot < 0) {
      throw unsupported(
          "bare parent=\"" + reference + "\" (use parent=\"Name.Value\")", spec.name());
    }
    String parentName = reference.substring(0, dot);
    String parentValue = reference.substring(dot + 1);

    ParentCapable parent = parents.get(parentName);
    if (parent == null) {
      throw unsupported(
          "parent \"" + parentName + "\" (the parent must be a finite-value <sequence> declared earlier)",
          spec.name());
    }
    if (!parent.hasValue(parentValue)) {
      throw new IllegalStateException(
          "sequence \""
              + spec.name()
              + "\" filters on parent value \""
              + reference
              + "\", which the parent never produces.");
    }
    return new Domain(row -> parent.childRankAt(row, parentValue));
  }

  /** Does this sequence take part in a config-level {@code <uniq>}? */
  private boolean uniqMember(String name) {
    for (List<String> group : config.envUniqGroups()) {
      if (group.contains(name)) {
        return true;
      }
    }
    return false;
  }

  /**
   * The domain a sequence is dealt over: its ordinary one, or — for a member of a {@code <uniq>}
   * group — the same rows dealt whole-run, as the in-memory engine deals them.
   */
  private Domain domainFor(Config.SequenceSpec spec) {
    return uniqMember(spec.name()) ? wholeRunDomainOf(spec) : domainOf(spec);
  }

  /**
   * The domain of a column that takes part in a uniq: the same rows, dealt whole-run. Over the
   * whole run that is every row; under {@code parent="P.v"} it is the rows dealt {@code v},
   * numbered densely by the parent. A parent that cannot number them a row at a time is refused
   * rather than dealt from a deck of the wrong size, and the in-memory engine runs the config.
   */
  private Domain wholeRunDomainOf(Config.SequenceSpec spec) {
    String reference = parentOf(spec);
    if (reference.isEmpty()) {
      return new Domain(row -> row, count);
    }
    Domain domain = domainOf(spec);
    int dot = reference.indexOf('.');
    ParentCapable parent = parents.get(reference.substring(0, dot));
    DenseRanks dense = parent == null ? null : parent.denseOf(reference.substring(dot + 1));
    if (dense == null) {
      throw unsupported(
          "a uniq member under parent=\""
              + reference
              + "\", whose rows cannot be numbered a row at a time",
          spec.name());
    }
    return denseDomain(domain.popIndexAt(), dense);
  }

  /** A subset's rows renumbered {@code 0 … size − 1} and dealt whole-run over them. */
  private static Domain denseDomain(IntFunction<Integer> rankAt, DenseRanks dense) {
    return new Domain(
        row -> {
          Integer r = rankAt.apply(row);
          return r == null ? null : dense.at().applyAsInt(r);
        },
        dense.size());
  }

  // ── date offsets ─────────────────────────────────────────────────────────────────────────

  /**
   * A whole-column date offset, read a row at a time.
   *
   * <p>{@code parent=} is a question about the row, asked of the lazy registry — the filter the
   * in-memory engine applies to the finished column.
   */
  private void registerOffset(Config.SequenceSpec spec) {
    String parentRef = parentOf(spec);
    int parentDot = parentRef.indexOf('.');
    String parentName = parentDot < 0 ? parentRef : parentRef.substring(0, parentDot);
    String parentWanted = parentDot < 0 ? null : parentRef.substring(parentDot + 1);
    java.util.function.IntPredicate keeps =
        parentRef.isEmpty()
            ? null
            : row -> {
              String parentValue = valueAt(parentName, row);
              return parentWanted == null ? parentValue != null : parentWanted.equals(parentValue);
            };
    DateOffset.Lazy lazy =
        DateOffset.lazy(
            spec.name(),
            spec.gen().attrs(),
            seed,
            config.locale(),
            columns::containsKey,
            this::valueAt,
            instants::get,
            keeps);
    columns.put(spec.name(), lazy.text()::apply);
    // An offset is itself a date, so a THIRD column may measure from it.
    instants.put(spec.name(), lazy.instant());
  }

  /** The instant behind {@code name}'s date on {@code row}, or null when it keeps none. */
  private Long instantAt(String name, int row) {
    IntFunction<Long> reader = instants.get(name);
    return reader == null ? null : reader.apply(row);
  }

  /**
   * A date column some offset measures from answers its instants row by row: a drawn date
   * rebuilds the row's draw with the dates kept, a walked axis reads its own step. A cell
   * {@code missing=} blanked has no date, as in memory.
   */
  private void keepInstants(Config.SequenceSpec spec, Domain domain) {
    Config.Gen gen = spec.gen();
    String name = spec.name();
    if (gen == null
        || !"date".equals(gen.type())
        || !offsetSources.contains(name)
        || Repeat.parse(gen.attrs()) != null) {
      return;
    }
    Map<String, String> attrs = gen.attrs();
    java.util.function.IntPredicate blank = row -> nullToEmpty(valueAt(name, row)).isEmpty();
    if ("sequential".equals(attrs.get("order"))) {
      DateGen.Axis axis = DateGen.dateAxis(attrs, localeOf(attrs), nowMillis);
      boolean cycle = !"false".equals(attrs.get("cycle"));
      instants.put(
          name,
          row -> {
            Integer r = blank.test(row) ? null : domain.popIndexAt().apply(row);
            if (r == null) {
              return null;
            }
            long k = axis.size() == null ? r : MemoryEngine.sequentialIndex(axis.size(), r, cycle);
            return io.github.nickliapin.tdc.date.Calendar.toEpochMillis(axis.valueAt(k));
          });
      return;
    }
    instants.put(name, row -> blank.test(row) ? null : drawnInstant(gen, name, row));
  }

  /**
   * The date behind row {@code row} of a drawn date column, from the very build its text comes
   * from — same stream, same row — so the instant an offset measures from is the date the row
   * printed.
   */
  private Long drawnInstant(Config.Gen gen, String streamId, int row) {
    MemoryEngine.Siblings siblings =
        new MemoryEngine.Siblings(
            columns::containsKey, (n, at) -> valueAt(n, at), this::itemsAt);
    List<Long> kept = new ArrayList<>(1);
    MemoryEngine.generate(
        gen, 1, Seekable.generator(seed, streamId, row), packs, config, nowMillis, baseDir,
        new LinkedHashMap<>(), kept, siblings, position -> row, streamId, true);
    return kept.isEmpty() ? null : kept.get(0);
  }

  /**
   * Row {@code row} of a date offset standing in a branch — the measurement the in-memory
   * engine's branch builder makes, with the same draw: the branch's stream keyed by the row.
   * {@code ""} when the row has nothing to measure.
   */
  private String branchOffsetAt(Config.Gen gen, String streamId, int row) {
    Map<String, String> attrs = gen.attrs();
    String of = DateOffset.sourceOf(attrs);
    DateStep.OffsetResult parsed = DateStep.parseOffset(attrs.get("plus"));
    DateStep.ColumnOffset byColumn =
        parsed.ok() ? null : DateStep.parseColumnOffset(attrs.get("plus"));
    // An unknown column or a bad plus= is a diagnostic, not a crash.
    if (!columns.containsKey(of)
        || (byColumn == null && !parsed.ok())
        || (byColumn != null && !columns.containsKey(byColumn.column()))) {
      return "";
    }
    String format = gen.attr("format", "").trim();
    format = format.isEmpty() ? "L" : format;
    String printIn = attrs.getOrDefault("local", config.locale());
    String column = streamId.split("#", -1)[0];
    String text = valueAt(of, row);
    if (text == null || text.trim().isEmpty()) {
      return "";
    }
    PlainDateTime start = DateOffset.startOfRow(column, attrs, instants.get(of), row, text);
    if (start == null) {
      return "";
    }
    PlainDateTime landed;
    if (byColumn != null) {
      Long steps =
          DateOffset.stepsFromColumn(column, byColumn, valueAt(byColumn.column(), row), row);
      if (steps == null) {
        return "";
      }
      landed = DateStep.addStep(start, byColumn.unit(), steps);
    } else {
      DateStep.OffsetSpec offset = parsed.offset();
      landed =
          DateStep.applyOffset(
              start,
              offset,
              DateOffset.drawSteps(offset, Seekable.generator(seed, streamId, row)));
    }
    if (!io.github.nickliapin.tdc.date.Calendar.inPrintableYears(landed)) {
      throw DateOffset.outsideTheCalendar(column, row);
    }
    return DateFormatter.format(landed, format, printIn);
  }

  // ── one generator ────────────────────────────────────────────────────────────────────────

  private Built buildGen(String streamId, Config.Gen gen, Domain domain) {
    Map<String, String> attrs = gen.attrs();
    String type = gen.type();

    if ("advanced_regex".equals(type)
        && AdvancedRegexGen.hasWeightedChoice(attrs.getOrDefault("value", ""))) {
      // Its shares are exact over a whole column; a per-row draw would send every row to the
      // largest branch and look plausible doing it.
      throw unsupported("advanced_regex weighted choice \"(?%{…})\"", streamId);
    }
    if ("template".equals(type) && attrs.getOrDefault("value", "").contains("${{")) {
      throw new Unsupported(
          "template value \""
              + attrs.getOrDefault("value", "")
              + "\" interpolates a field; the in-memory engine resolves it per row");
    }
    // A date offset inside a `<case>` or an `if=` branch reads only its own row, as the
    // whole-column one does: the same measurement, asked only for the rows the branch holds.
    if (DateOffset.isOffset(gen)) {
      return new Built(
          row ->
              domain.popIndexAt().apply(row) == null ? null : branchOffsetAt(gen, streamId, row));
    }
    // A formula in a branch reads only its own row: the same lazy column a whole-column formula
    // is, asked only for the rows the branch holds.
    if ("formula".equals(type)) {
      String formulaSource = Formula.expressionOf(attrs);
      Integer formulaDecimals = Formula.decimalsOf(attrs);
      // An empty answer is an empty part, as it is in the reference's branch build.
      return new Built(
          row -> {
            String answer =
                Formula.valueAtRow(
                    formulaSource,
                    formulaDecimals,
                    row,
                    columns::containsKey,
                    name -> valueAt(name, row),
                    null,
                    name -> itemsAt(name, row));
            return answer == null ? "" : answer;
          });
    }
    // A whole-column quota INSIDE a pack generator — a `percent=` its body declares, or a weighted
    // list its body draws from. Resolved a row at a time the quota is computed over a column of
    // one and every row takes the largest share: six rows of `hu.person.male.fullName` came out as
    // six copies of "Nagy László", correct-looking and silently wrong.
    //
    // Refused here, while the column is being CONSTRUCTED, rather than at the row that reads it.
    // buildColumns() runs inside StreamEngine.rows(), which is what DiskEngine wraps in its
    // try/catch — so engine 3 falls back to memory for this the way it already does for the other
    // refusals, instead of handing the error to the caller after the fallback had finished.
    //
    // With `repeat=` the body is not built over the column: each element is drawn off the row's
    // own `#e{k}` stream below, as on any other generator pack. Taking this road with it dropped
    // the attribute without a word — one value a row, where the in-memory engine printed the list.
    if (Repeat.parse(attrs) == null && wholeColumnTemplatePack(gen)) {
      // …unless this engine can plan the body over the column itself, which it now can: the
      // body's own sequences are built by a nested engine over the run and read at the cell's
      // population index, so the share is dealt from the body's own decks exactly as a
      // top-level `percent=` sequence is.
      // The cell then takes `missing=`, `anomaly=`, `mask=` and `case=` exactly as any other
      // column built here does: on the row's own `#anom` and `#miss` streams, over the value
      // the body assembled.
      Built planned = wholeColumnPackBody(gen, streamId, domain, modifierFor(streamId, attrs, 1));
      if (planned != null) {
        return planned;
      }
      throw new Unsupported(
          "pack generator \""
              + attrs.getOrDefault("value", "")
              + "\" (\""
              + streamId
              + "\") has a value apportioned across the whole column — either a share its body "
              + "declares or a weighted list its body draws from — which cannot be resolved one "
              + "row at a time; the in-memory engine handles it (run without a forced streaming "
              + "engine)");
    }

    String weightColumn = "file".equals(type) ? trimToNull(attrs.get("weight")) : null;
    if (weightColumn != null && trimToNull(attrs.get("row")) != null) {
      throw new Unsupported(
          "weight= combined with row= needs an exact quota over the whole file; the in-memory "
              + "engine handles it (run without a forced streaming engine)");
    }
    FileGen.Weighted weightedPack = weightedTemplatePack(gen);

    Repeat.Spec repeat = Repeat.parse(attrs);
    Modifier mod = modifierFor(streamId, attrs, repeat == null ? 1 : repeat.max());

    // The lengths of a repeating cell are dealt from a deck of their own, before any value
    // exists, so a row's slice follows from its own population index and nothing else.
    Repeat.Deal repeatDeal = repeat == null ? null : Repeat.deal(repeat, seed, streamId);

    // order="sequential": row r takes element r mod N. Index-based, so it needs no draw.
    if (("text".equals(type) || "file".equals(type))
        && "sequential".equals(attrs.get("order"))
        && weightColumn == null) {
      // A fixed `repeat="N"` walks N values per row, element k of row r taking source index
      // r*N+k. Only a fixed one is walked; a ranged repeat has no stride and the validator
      // refuses it.
      Built walked = walkedColumn(streamId, gen, repeat, domain, mod);
      if (walked != null) {
        return walked;
      }
      List<String> list =
          "file".equals(type)
              ? FileGen.load(attrs, baseDir, packs.dataRoots())
              : splitText(attrs.getOrDefault("value", ""));
      boolean cycle = !"false".equals(attrs.get("cycle"));
      return inlineBuilt(
          mod,
              row -> {
                Integer r = domain.popIndexAt().apply(row);
                return r == null ? null : pickSequential(list, r, cycle);
              },
          streamId,
          gen,
          domain);
    }

    // The same rule over a date range. The axis is arithmetic rather than a list, which is what
    // lets this stay seekable and bounded however long the range is.
    if ("date".equals(type) && "sequential".equals(attrs.get("order"))) {
      DateGen.Axis axis =
          DateGen.dateAxis(attrs, localeOf(attrs), nowMillis);
      boolean cycle = !"false".equals(attrs.get("cycle"));
      return inlineBuilt(
          mod,
              row -> {
                Integer r = domain.popIndexAt().apply(row);
                if (r == null) {
                  return null;
                }
                // An OPEN axis has no size and never wraps: row r is simply the r-th step.
                return axis.size() == null
                    ? axis.at(r)
                    : axis.at(MemoryEngine.sequentialIndex(axis.size(), r, cycle));
              },
          streamId,
          gen,
          domain);
    }

    if ("increment".equals(type) || "decrement".equals(type)) {
      boolean up = "increment".equals(type);
      return inlineBuilt(
          mod,
              row -> {
                Integer r = domain.popIndexAt().apply(row);
                return r == null ? null : Counter.valueAt(attrs, r, up);
              },
          streamId,
          gen,
          domain);
    }

    if ("timeseries".equals(type)) {
      Timeseries.Spec spec = Timeseries.parse(attrs);
      boolean noisy = spec.hasNoise();
      return inlineBuilt(
          mod,
              // The value is read at the ROW, not at the population index a subset hands out: the
              // time axis is the run's, so a `<mix>` case or a `parent=` child continues the
              // same wave.
              row -> {
                if (domain.popIndexAt().apply(row) == null) {
                  return null;
                }
                double z = 0;
                if (noisy) {
                  // One row at a time and no state to keep between calls, so the window is read
                  // straight through: 64 draws when `noise_correlation` is set, one when it is
                  // not. The SUM is the in-memory engine's, term for term.
                  final int here = Math.max(0, row);
                  z =
                      Timeseries.correlatedNoise(
                          spec,
                          here,
                          k -> {
                            if (k > here) {
                              return 0;
                            }
                            double[] u = Seekable.uniforms(seed, streamId + ":ts", here - k, 2);
                            return Timeseries.standardNormal(u[0], u[1]);
                          });
                }
                return format(Timeseries.valueAt(spec, row, z), spec.decimals());
              },
          streamId,
          gen,
          domain);
    }

    if ("pattern".equals(type)) {
      PatternGen drawing = PatternGen.of(attrs, baseDir, packs.dataRoots());
      // Stretched across the run, inside a subset too: row `row` of `count` reads at
      // row/(count-1).
      double denom = count > 1 ? count - 1 : 1;
      return inlineBuilt(
          mod,
              row -> {
                if (domain.popIndexAt().apply(row) == null) {
                  return null;
                }
                double u =
                    drawing.draws() ? Seekable.uniforms(seed, streamId + ":pat", row, 1)[0] : 0;
                return drawing.valueAt(row / denom, u);
              },
          streamId,
          gen,
          domain);
    }

    // `sample="exact"` on a quantile read: the row's stratum is dealt from the column's deck,
    // which the generic per-row path has no key for. The file is read and sorted ONCE, here, so
    // a run of any length costs the sample and nothing more.
    if ("file".equals(type)
        && Quantile.isQuantile(attrs)
        && Quantile.isExactSample(attrs)) {
      Quantile.Source quantileSource =
          Quantile.read(
              FileGen.load(attrs, baseDir, packs.dataRoots()),
              attrs.getOrDefault("src", "").trim());
      int quantileDecimals = Quantile.decimalsFor(attrs, quantileSource);
      return inlineBuilt(
          mod,
              row -> {
                Integer r = domain.popIndexAt().apply(row);
                // Read at the population index, which for a filtered column is its rank among
                // the rows it has — the index the in-memory engine reads the deck at.
                return r == null
                    ? null
                    : Quantile.exactAt(quantileSource, quantileDecimals, seed, streamId, r);
              },
          streamId,
          gen,
          domain);
    }

    // A row-linked file: every field on the key must land on the same record for a given row,
    // and a different one per row. The in-memory engine plans that for the whole column; here
    // the index is re-derived from a stream keyed by the LINK, so the fields agree without one.
    if ("file".equals(type) && weightColumn == null && trimToNull(attrs.get("row")) != null) {
      String rowKey = trimToNull(attrs.get("row"));
      FileGen.RowSource source = FileGen.loadRows(attrs, baseDir, packs.dataRoots());
      String linkStream = "filerowlink|" + rowKey;
      return inlineBuilt(
          mod,
              row -> {
                Integer r = domain.popIndexAt().apply(row);
                if (r == null) {
                  return null;
                }
                int index = Seekable.nextInt(seed, linkStream, row, source.rows().size());
                return FileGen.cellAt(source, index);
              },
          streamId,
          gen,
          domain);
    }

    // A listed column: text, a weighted file column, a weighted pack, a PLAIN pack or a PLAIN
    // file list (equal weights, exactly as a plain text list). Each is dealt from a deck at the
    // row's population index. A quantile read is a distribution, not a bag, and keeps its own
    // path.
    List<String> plainList = plainList(gen, weightColumn != null);
    if ("text".equals(type) || weightColumn != null || weightedPack != null || plainList != null) {
      List<String> values;
      long[] weights;
      if (weightColumn != null) {
        FileGen.Weighted weighted = FileGen.loadWeighted(attrs, baseDir, packs.dataRoots());
        values = weighted.values();
        weights = weighted.weights();
      } else if (weightedPack != null) {
        values = weightedPack.values();
        weights = weightedPack.weights();
      } else if (plainList != null) {
        values = plainList;
        weights = Deck.equalWeights(plainList.size());
      } else {
        values = splitText(attrs.getOrDefault("value", ""));
        weights = Deck.percentWeights(attrs.get("percent"), values.size());
      }
      return listedColumn(streamId, values, weights, domain, repeat, repeatDeal, mod, gen);
    }

    // `length="2,10-12" percent="85,15"`: the LENGTH GROUP is dealt from a deck on `#lenpct` at
    // the row's population index; the digits still come from the row's own seekable draw,
    // through the per-row builder handed a spec pinned to that one group. The in-memory engine
    // deals it the same way.
    // With `repeat=` each element is drawn on its own stream below, as for any number. Taken here,
    // the attribute rode into the one-row build of the digits, and every element of a row came
    // out of the one length group the row was dealt.
    List<NumberGen.LengthChoice> lengthChoices =
        repeat == null ? NumberGen.weightedLengthChoices(attrs) : null;
    if (lengthChoices != null) {
      long[] lengthWeights = Deck.percentWeights(attrs.get("percent"), lengthChoices.size());
      Deck lengthDeck =
          domain.wholeRun() != null
              ? Deck.forWholeRun(domain.wholeRun(), lengthWeights, seed, streamId + "#lenpct")
              : Deck.of(lengthWeights, Permute.key(seed, streamId + "#lenpct"));
      return inlineBuilt(
          mod,
              row -> {
                Integer r = domain.popIndexAt().apply(row);
                if (r == null) {
                  return null;
                }
                NumberGen.LengthChoice group = lengthChoices.get(lengthDeck.categoryAt(r));
                Config.Gen pinned = new Config.Gen(type, NumberGen.pinLength(attrs, group));
                return first(genValues(pinned, Seekable.generator(seed, streamId, row), null, row, streamId));
              },
          streamId,
          gen,
          domain);
    }

    // With `repeat`, each element of the cell is an independent draw on a stream of its own, so
    // the cell is reproducible without the row ever knowing what its neighbours produced.
    if (repeat != null) {
      Config.Gen single = new Config.Gen(type, Repeat.without(attrs));
      Column column =
          row -> {
            Integer r = domain.popIndexAt().apply(row);
            if (r == null) {
              return null;
            }
            int keep = repeatDeal.at(r).keep();
            List<String> parts = new ArrayList<>();
            for (int k = 0; k < keep; k++) {
              final int at = k;
              // A drawn generator has no pool to draw down, so `distinct` is rejection sampling
              // on fresh sub-streams — the same ids the reference uses, so the two agree value
              // for value.
              java.util.function.Function<String, String> drawAt =
                  suffix ->
                      first(
                          genValues(
                              single,
                              Seekable.generator(seed, streamId + "#e" + at + suffix, row),
                              null,
                              row,
                              streamId + "#e" + at + suffix));
              parts.add(
                  repeat.distinct()
                      ? Repeat.redrawUntilFresh(parts, gen.type(), drawAt)
                      : drawAt.apply(""));
            }
            return Repeat.join(parts, repeat);
          };
      String flagName = trimToNull(attrs.get("anomaly_flag"));
      if (flagName == null || Imperfections.parseAnomaly(attrs) == null) {
        return new Built(column);
      }
      // With `repeat` the flag is a LIST parallel to the values: one boolean could not say
      // which element of the batch was the one that spiked.
      return new Built(
          column,
          null,
          flagName,
          row -> {
            Integer r = domain.popIndexAt().apply(row);
            if (r == null) {
              return null;
            }
            // Under `distinct` the surviving value may have come off `#e{k}r3` rather than
            // the first attempt, so the flag has to be resolved on the SAME sub-stream.
            // Replaying the draw is what finds out which one won; asking the first attempt
            // would flag a value that was thrown away.
            List<String> flags = new ArrayList<>();
            List<String> seen = new ArrayList<>();
            int keep = repeatDeal.at(r).keep();
            for (int k = 0; k < keep; k++) {
              String suffix = "";
              if (repeat.distinct()) {
                final int at = k;
                java.util.function.Function<String, String> drawAt =
                    s2 ->
                        first(
                            genValues(
                                single,
                                Seekable.generator(seed, streamId + "#e" + at + s2, row),
                                null,
                                row,
                                streamId + "#e" + at + s2));
                String[] won = Repeat.redrawUntilFreshAt(seen, gen.type(), drawAt);
                seen.add(won[0]);
                suffix = won[1];
              }
              boolean[] spiked = new boolean[1];
              genValues(
                  single, Seekable.generator(seed, streamId + "#e" + k + suffix, row), spiked,
                  row, streamId + "#e" + k + suffix);
              flags.add(String.valueOf(spiked[0]));
            }
            return String.join(repeat.separator(), flags);
          });
    }

    // Everything else draws independently, from a generator private to the row. Those types
    // apply their own modifiers inside, so this path must not wrap them again.
    Column column =
        row -> {
          Integer r = domain.popIndexAt().apply(row);
          return r == null
                    ? null
                    : first(
                        genValues(
                            gen, Seekable.generator(seed, streamId, row), null, row, streamId));
        };
    return new Built(
        column, null, anomalyFlagName(attrs), anomalyFlagColumn(streamId, gen, domain));
  }

  /** The companion column named by {@code anomaly_flag=}, or {@code null} when there is none. */
  private static String anomalyFlagName(Map<String, String> attrs) {
    return Imperfections.parseAnomaly(attrs) == null ? null : trimToNull(attrs.get("anomaly_flag"));
  }

  /**
   * The flag that marks which rows were spiked.
   *
   * <p>It has to agree with the value on every row, so it is decided exactly the way the value's
   * own outlier was: the seekable draw for the types built here, and a re-run of the row's own
   * build for the types that draw independently. Deciding it any other way would give a flag
   * that is right on average and wrong per row, which is worse than no flag at all.
   */
  private Column anomalyFlagColumn(String streamId, Config.Gen gen, Domain domain) {
    return anomalyFlagColumn(streamId, gen, domain, null);
  }

  private Column anomalyFlagColumn(
      String streamId, Config.Gen gen, Domain domain, Column raw) {
    Imperfections.Anomaly anomaly = Imperfections.parseAnomaly(gen.attrs());
    if (anomaly == null || trimToNull(gen.attrs().get("anomaly_flag")) == null) {
      return null;
    }
    // A column whose value went through the modifier here — every one that hands over its raw
    // value, not only the inline types — was spiked on the keyed `#anom` stream, so its flag is
    // decided off that same draw. Asking the one-row build instead read the generator's own
    // stream, which is not the draw that spiked the value: a pack body, a file or a length group
    // flagged rows its value never moved on, and left real spikes unflagged.
    boolean inline = INLINE_TYPES.contains(gen.type()) || raw != null;
    double p = anomaly.probability();
    // `missing_when=` narrows WHICH rows can be blanked, so the flag has to read the same
    // condition or it goes back to disagreeing with the value on every row the condition
    // excludes.
    Imperfections.Missing parsed = Imperfections.parseMissing(gen.attrs());
    Imperfections.Missing missing = parsed != null && parsed.probability() > 0 ? parsed : null;
    return row -> {
      if (domain.popIndexAt().apply(row) == null) {
        return null;
      }
      if (inline) {
        // Selection is only half of it: a spike replaces a NUMBER, so a selected word is left
        // exactly as it was, and so is a 0 or anything at a factor of 1 — the printed value did
        // not move, so there is no outlier to label. `raw` is the value BEFORE the modifiers ran,
        // because once `missing=` has blanked a cell a word and a spiked number look alike.
        String outlier =
            raw != null && Seekable.uniforms(seed, streamId + "#anom", row, 1)[0] < p
                ? Imperfections.spikeOf(raw.valueAt(row), anomaly.factor())
                : null;
        if (missing != null) {
          // The condition reads the value the blanking pass would see — after the spike,
          // exactly as the in-memory pass does. A cell `missing=` blanked has no spike to label.
          String before = raw == null ? "" : raw.valueAt(row);
          String value = outlier != null ? outlier : before == null ? "" : before;
          if (missingEligible(missing, row, value)
              && Seekable.uniforms(seed, streamId + "#miss", row, 1)[0] < missing.probability()) {
            return "false";
          }
        }
        return String.valueOf(outlier != null);
      }
      boolean[] spiked = new boolean[1];
      genValues(gen, Seekable.generator(seed, streamId, row), spiked, row, streamId);
      return String.valueOf(spiked[0]);
    };
  }

  /**
   * An inline column, plus the {@code anomaly_flag} column beside it when one is declared.
   *
   * <p>The types built here never route through the per-row builder, so the flag they would
   * otherwise inherit from it has to be attached explicitly. Leaving it off did not fail loudly:
   * the column simply did not exist, and the interpolation reached the output as literal text.
   */
  private Built inlineBuilt(
      Modifier mod, Column raw, String streamId, Config.Gen gen, Domain domain) {
    return new Built(
        wrap(mod, raw),
        null,
        anomalyFlagName(gen.attrs()),
        anomalyFlagColumn(streamId, gen, domain, raw));
  }

  /**
   * One row's worth of an independently-drawn generator.
   *
   * <p>The values and the modifiers come off the same generator, in that order, because that is
   * the order the in-memory engine takes them in. Splitting them across two streams would give a
   * different column for the same seed, which is the one thing neither engine may do.
   */
  private List<String> genValues(Config.Gen gen, Prng.Sfc32 prng, boolean[] flagsOut) {
    return genValues(gen, prng, flagsOut, 0);
  }

  /**
   * The same, told which row the value belongs to.
   *
   * <p>Only a distribution parameter written as an expression looks at it, and it reads the
   * columns beside it through the lazy registry — the streaming half of the seam the in-memory
   * engine fills from its finished columns. A forward reference cannot arrive here: TDC240 refuses
   * a parameter naming a column declared below it.
   */
  private List<String> genValues(Config.Gen gen, Prng.Sfc32 prng, boolean[] flagsOut, int row) {
    return genValues(gen, prng, flagsOut, row, "");
  }

  /**
   * The same, told which COLUMN it is building.
   *
   * <p>The in-memory engine's own one-row path carries the column's name, and anything derived
   * from it has to come out the same on both engines. A pack generator is the case that showed
   * it: its body is seeded from the column's identity, and without this the streaming side
   * seeded the body from an empty string while the in-memory side used the real one.
   */
  private List<String> genValues(
      Config.Gen gen, Prng.Sfc32 prng, boolean[] flagsOut, int row, String streamId) {
    MemoryEngine.Siblings siblings =
        new MemoryEngine.Siblings(
            columns::containsKey, (name, at) -> valueAt(name, at), this::itemsAt);
    // An http generator reads the run's session, which only this engine holds; it is made
    // current for the one call. Nothing else reads it, so nothing else pays for it.
    if ("http".equals(gen.type())) {
      HttpColumn.Session.Scope current = http.enter();
      try {
        return genValuesHere(gen, prng, flagsOut, row, streamId, siblings);
      } finally {
        current.close();
      }
    }
    return genValuesHere(gen, prng, flagsOut, row, streamId, siblings);
  }

  private List<String> genValuesHere(
      Config.Gen gen,
      Prng.Sfc32 prng,
      boolean[] flagsOut,
      int row,
      String streamId,
      MemoryEngine.Siblings siblings) {
    Repeat.Spec repeat = Repeat.parse(gen.attrs());
    if (repeat == null) {
      return MemoryEngine.finish(
          MemoryEngine.generate(
              gen, 1, prng, packs, config, nowMillis, baseDir, new LinkedHashMap<>(), null,
              siblings, position -> row, streamId, true),
          gen.attrs(),
          prng,
          flagsOut == null ? new boolean[1] : flagsOut,
          // One value, on THIS row — what `missing_when=` needs to read a sibling.
          new MemoryEngine.Neighbours(siblings, position -> row));
    }
    // One row on its own: the in-memory engine's repeat path over a one-row stream, which keys
    // both decks by a draw (a one-row build has no column of its own to key them by) and still
    // seeds each element at the row it belongs to.
    return MemoryEngine.repeatValues(
        gen,
        repeat,
        1,
        prng,
        packs,
        config,
        nowMillis,
        baseDir,
        new LinkedHashMap<>(),
        new PerRow.Stream(null, null, List.of(row), true),
        siblings,
        null);
  }

  /**
   * A {@code <gen type="template">} pointing at a pack GENERATOR whose value is a whole-column
   * quota. Its values are computed rather than listed, so there is no list to lay out and the
   * streaming engines have nothing to seek into.
   */
  /**
   * A share-declaring pack body, built here over the column rather than refused.
   *
   * <p>A nested engine over the body's own sequences, over the run's count and under a seed
   * salted with this column's name — the same seed the in-memory engine gives the body, so the
   * two assemble the same rows. The body is read at the cell's POPULATION index: inside a subset
   * its rank, the index the in-memory engine reads the body at too, so {@code _total} and {@code
   * _last} inside the body describe the whole run on both. Returns null for the one shape still
   * left to memory: a body carrying its own {@code <valid>}, where rejecting a row and redrawing it
   * is a whole-column decision with no lazy form yet.
   */
  private Built wholeColumnPackBody(
      Config.Gen gen, String streamId, Domain domain, Modifier mod) {
    String address = gen.attrs().getOrDefault("value", "");
    DataPacks.Entry entry;
    try {
      entry = packs.load(address, localeOf(gen.attrs()));
    } catch (RuntimeException e) {
      return null;
    }
    String source = entry.generator();
    if (source == null) {
      return null;
    }
    List<Config.SequenceSpec> sequences;
    String output;
    String inject;
    if (source.contains("<sequence") || source.contains("<data")) {
      io.github.nickliapin.tdc.parser.ConfigBuilder.PackGenerator body =
          io.github.nickliapin.tdc.parser.ConfigBuilder.parsePackBody(source);
      if (body.validate() != null) {
        return null;
      }
      sequences = body.sequences();
      output = body.output();
      inject = config.inject();
    } else {
      // A body that is ONE `<gen percent="…">` is built as one unnamed part of a sequence called
      // `value` — stream `value#p0`, the stream the in-memory engine deals the same share on — and
      // the cell is that sequence's own value. Refused here before, so engines 2 and 3 never
      // printed it while engine 1 did.
      Config.Gen lone = io.github.nickliapin.tdc.parser.ConfigBuilder.parseGenTag(source);
      sequences =
          List.of(
              Config.SequenceSpec.composed(
                  "value", null, List.of(Config.Item.ofGen(lone)), null, false));
      output = "${{value}}";
      inject = io.github.nickliapin.tdc.parser.ConfigBuilder.DEFAULT_INJECT;
    }

    StreamEngine inner =
        new StreamEngine(
            bodyConfig(config.override(null, seed + "|" + streamId, null), sequences),
            packs,
            nowMillis,
            baseDir,
            false,
            null,
            null,
            null);
    inner.buildColumns();
    Column raw =
        row -> {
          Integer r = domain.popIndexAt().apply(row);
          if (r == null) {
            return null;
          }
          int at = r;
          return Interpolate.apply(
              output,
              inject,
              new Interpolate.Lookup() {
                @Override
                public boolean has(String name) {
                  return inner.columns.containsKey(name);
                }

                @Override
                public String value(String name) {
                  Column column = inner.columns.get(name);
                  return column == null ? null : column.valueAt(at);
                }
              });
        };
    return inlineBuilt(mod, raw, streamId, gen, domain);
  }

  /** The same config with the pack body's sequences in place of the run's own. */
  private static Config bodyConfig(Config base, java.util.List<Config.SequenceSpec> sequences) {
    return new Config(
        base.count(),
        base.seed(),
        base.locale(),
        base.inject(),
        base.regexMaxLength(),
        sequences,
        base.block(),
        base.fixtures());
  }

  private boolean wholeColumnTemplatePack(Config.Gen gen) {
    if (!"template".equals(gen.type())) {
      return false;
    }
    String address = gen.attrs().getOrDefault("value", "");
    String locale = localeOf(gen.attrs());
    // A synthetic address (person.b_day and its kind) has no pack file behind it, so asking the
    // registry for it would throw rather than answer.
    if (address.isEmpty() || !packs.exists(address, locale)) {
      return false;
    }
    return packs.needsWholeColumn(address, locale);
  }

  /** A {@code <gen type="template">} pointing at a pack that carries its own shares. */
  /** The value list of a PLAIN pack or a PLAIN file — no weights, no rows, no quantile. */
  private List<String> plainList(Config.Gen gen, boolean hasWeight) {
    if ("template".equals(gen.type())) {
      String address = gen.attr("value", "");
      String locale = localeOf(gen.attrs());
      if (address.isEmpty() || !packs.exists(address, locale)) {
        return null;
      }
      DataPacks.Entry entry = packs.load(address, locale);
      if (entry.generator() != null || entry.weighted() || entry.values().isEmpty()) {
        return null;
      }
      return entry.values();
    }
    if ("file".equals(gen.type())
        && !hasWeight
        && !"sequential".equals(gen.attrs().get("order"))
        && (gen.attrs().get("row") == null || gen.attrs().get("row").trim().isEmpty())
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

  private FileGen.Weighted weightedTemplatePack(Config.Gen gen) {
    if (!"template".equals(gen.type())) {
      return null;
    }
    String address = gen.attrs().getOrDefault("value", "");
    String locale = localeOf(gen.attrs());
    // A synthetic address (person.b_day and its kind) is resolved inside the generator and has
    // no pack file behind it, so asking the registry for it would throw rather than answer.
    if (address.isEmpty() || !packs.exists(address, locale)) {
      return null;
    }
    DataPacks.Entry entry = packs.load(address, locale);
    return entry.weighted()
        ? new FileGen.Weighted(entry.values(), entry.percents(), entry.weights())
        : null;
  }

  /**
   * A fixed {@code repeat="N"} riding {@code order="sequential"}, on the streaming engines, or
   * {@code null} when this is not that column.
   *
   * <p>Each element takes the column's modifier and its own {@code anomaly_flag} label, as the
   * in-memory walk does. The modifier used to be applied to the joined cell, so a blank emptied the
   * whole cell and a spike never landed.
   */
  private Built walkedColumn(
      String streamId, Config.Gen gen, Repeat.Spec repeat, Domain domain, Modifier mod) {
    java.util.function.IntFunction<List<String>> elementsAt =
        MemoryEngine.walkedElements(gen, repeat, baseDir, packs);
    if (elementsAt == null) {
      return null;
    }
    // The elements a row walked to, before any modifier touched them, or null when the row is
    // filtered out.
    java.util.function.IntFunction<List<String>> rawsAt =
        row -> {
          Integer r = domain.popIndexAt().apply(row);
          return r == null ? null : elementsAt.apply(r);
        };
    Column column =
        row -> {
          List<String> raws = rawsAt.apply(row);
          if (raws == null) {
            return null;
          }
          List<String> parts = new ArrayList<>(raws.size());
          for (int k = 0; k < raws.size(); k++) {
            parts.add(mod == null ? raws.get(k) : nullToEmpty(mod.apply(row, raws.get(k), k)));
          }
          return Repeat.join(parts, repeat);
        };
    RepeatKeyed.ElementFlag flag = RepeatKeyed.elementFlag(gen.attrs(), repeat, seed, streamId);
    if (flag == null) {
      return new Built(column, null, null, null);
    }
    String flagName = gen.attrs().get("anomaly_flag").trim();
    return new Built(
        column,
        null,
        flagName,
        row -> {
          List<String> raws = rawsAt.apply(row);
          if (raws == null) {
            return null;
          }
          List<String> marks = new ArrayList<>(raws.size());
          for (int k = 0; k < raws.size(); k++) {
            marks.add(String.valueOf(flag.at(row, raws.get(k), k)));
          }
          return String.join(repeat.separator(), marks);
        });
  }

  /**
   * A LISTED column — a {@code text} list, a weighted or plain pack, a weighted or plain file —
   * dealt from a deck, with or without {@code repeat=}.
   *
   * <p>Without {@code repeat}, a row is dealt the card at its population index, and the column is
   * published as a parent: what it deals a row is also the rank that row holds inside its value's
   * sub-population, which is the population index a {@code parent=} child, a {@code <switch>}
   * branch and a {@code <mix>} case are numbered by. With {@code repeat}, the row reads the value
   * slots its length deal gave it — or, under {@code distinct}, chooses from the list off its own
   * stream, since a row that must not repeat itself cannot read a dealt slot.
   *
   * <p>Inside a uniq the deck is dealt whole-run over the domain's rows; a repeating column deals
   * its slots in windows either way.
   */
  private Built listedColumn(
      String streamId,
      List<String> values,
      long[] weights,
      Domain domain,
      Repeat.Spec repeat,
      Repeat.Deal repeatDeal,
      Modifier mod,
      Config.Gen gen) {
    Deck deck =
        domain.wholeRun() != null && repeat == null
            ? Deck.forWholeRun(domain.wholeRun(), weights, seed, streamId)
            : Deck.of(weights, Permute.key(seed, streamId));

    if (repeat == null) {
      // The value a row was dealt, or null when the row is filtered out.
      Column raw =
          row -> {
            Integer r = domain.popIndexAt().apply(row);
            return r == null ? null : values.get(deck.categoryAt(r));
          };
      Integer wholeRun = domain.wholeRun();
      // Only a column over every row of the run can number a value's rows densely from a
      // windowed deck: a filtered one does not know which population indexes it is asked about.
      Integer runCount = domain == FULL_DOMAIN ? count : null;
      Map<Integer, DenseRanks> denseCache = new java.util.HashMap<>();
      ParentCapable parent =
          new ParentCapable() {
            @Override
            public boolean hasValue(String value) {
              return values.contains(value);
            }

            @Override
            public List<String> values() {
              return values;
            }

            @Override
            public Integer childRankAt(int row, String value) {
              Integer r = domain.popIndexAt().apply(row);
              if (r == null) {
                return null;
              }
              Deck.Dealt dealt = deck.rankAt(r);
              return values.get(dealt.v()).equals(value) ? (int) dealt.r() : null;
            }

            @Override
            public DenseRanks denseOf(String value) {
              int at = values.indexOf(value);
              // A value listed twice is two values' worth of ranks, which never number its rows
              // densely.
              if (at < 0 || values.lastIndexOf(value) != at) {
                return null;
              }
              if (wholeRun != null) {
                return new DenseRanks(deck.q()[at], r -> r);
              }
              if (runCount == null) {
                return null;
              }
              return denseCache.computeIfAbsent(at, v -> windowedDense(deck, v, runCount));
            }
          };
      // The anomaly_flag beside it is decided off the raw value and the same keyed draws the
      // modifier spent, as for every column built here — so a cell `missing=` blanked is never
      // labelled a spike, and a spiked one never left unlabelled.
      return new Built(
          wrap(mod, raw),
          parent,
          anomalyFlagName(gen.attrs()),
          anomalyFlagColumn(streamId, gen, domain, raw));
    }

    // A repeating column holds a LIST ("a,b,c"), so parent="Name.value" has nothing coherent to
    // match against — it is not published as a parent.
    //
    // The elements a row was dealt, before any modifier touched them, or null when the row is
    // filtered out.
    java.util.function.IntFunction<List<String>> rawsAt =
        row -> {
          Integer r = domain.popIndexAt().apply(row);
          if (r == null) {
            return null;
          }
          Repeat.Slots slots = repeatDeal.at(r);
          // `distinct`: one uniform per pick off the row's own `#dist` stream, budgeted at the
          // maximum length, so the row still resolves alone and the in-memory engine lands on the
          // same values.
          if (repeat.distinct()) {
            double[] draws = Seekable.uniforms(seed, streamId + "#dist", row, repeat.max());
            int[] at = {0};
            return Repeat.drawDistinct(
                values,
                RepeatKeyed.asDoubles(weights),
                slots.keep(),
                () -> at[0] < draws.length ? draws[at[0]++] : 1.0,
                "the value list");
          }
          List<String> raws = new ArrayList<>(slots.keep());
          for (int k = 0; k < slots.keep(); k++) {
            raws.add(values.get(deck.categoryAt(slots.start() + k)));
          }
          return raws;
        };
    Column column =
        row -> {
          List<String> raws = rawsAt.apply(row);
          if (raws == null) {
            return null;
          }
          List<String> parts = new ArrayList<>(raws.size());
          for (int k = 0; k < raws.size(); k++) {
            parts.add(mod == null ? raws.get(k) : nullToEmpty(mod.apply(row, raws.get(k), k)));
          }
          return Repeat.join(parts, repeat);
        };

    // The label of each element, parallel to the values, as a drawn repeat labels its own and off
    // the same draws the in-memory engine reads. Without it the flag was decided for the element's
    // slot alone and came out `true` beside an element `missing=` had blanked.
    RepeatKeyed.ElementFlag flag = RepeatKeyed.elementFlag(gen.attrs(), repeat, seed, streamId);
    if (flag == null) {
      return new Built(column, null, null, null);
    }
    String flagName = gen.attrs().get("anomaly_flag").trim();
    return new Built(
        column,
        null,
        flagName,
        row -> {
          List<String> raws = rawsAt.apply(row);
          if (raws == null) {
            return null;
          }
          // A parallel list of true/false, never a running total, so it joins with the separator
          // alone.
          List<String> marks = new ArrayList<>(raws.size());
          for (int k = 0; k < raws.size(); k++) {
            marks.add(String.valueOf(flag.at(row, raws.get(k), k)));
          }
          return String.join(repeat.separator(), marks);
        });
  }

  /**
   * The rows of a windowed column over {@code [0, n)} that hold value {@code v}, numbered densely.
   * Every full window holds all {@code q_v} of its ranks, so a rank there keeps its number; the
   * last, partial window holds whichever of its ranks its rows were dealt, and those are counted
   * once — at most one window's rows — and numbered after the full windows in rank order, which
   * is the order the in-memory engine numbers the same rows in.
   */
  private static DenseRanks windowedDense(Deck deck, int v, int n) {
    long full = n / deck.window();
    long base = full * deck.q()[v];
    List<Long> tailList = new ArrayList<>();
    for (long idx = full * deck.window(); idx < n; idx++) {
      Deck.Dealt dealt = deck.rankAt(idx);
      if (dealt.v() == v) {
        tailList.add(dealt.r());
      }
    }
    long[] tail = new long[tailList.size()];
    for (int i = 0; i < tail.length; i++) {
      tail[i] = tailList.get(i);
    }
    Arrays.sort(tail);
    return new DenseRanks(
        (int) (base + tail.length),
        r -> {
          if (r < base) {
            return r;
          }
          int lo = 0;
          int hi = tail.length;
          while (lo < hi) {
            int mid = (lo + hi) >>> 1;
            if (tail[mid] < r) {
              lo = mid + 1;
            } else {
              hi = mid;
            }
          }
          return (int) (base + lo);
        });
  }

  // ── mix, switch, conditional ─────────────────────────────────────────────────────────────

  /**
   * {@code <mix>}: several ways to build one value, in stated proportions.
   *
   * <p>The same shape as a weighted text column — a case is dealt to the row from a deck at its
   * population index — with one addition: each case gets a domain of its own, numbering its rows
   * by their rank among the rows dealt that case, so a generator inside it is numbered within
   * them. Without that, two cases drawing from the same pack would take the same values in the
   * same order.
   */
  private Built buildMix(String streamId, Config.Mix mix, Domain domain) {
    List<Config.Case> cases = mix.cases();
    String flagName = trimToNull(mix.flag());

    if (cases.isEmpty()) {
      Column empty = row -> domain.popIndexAt().apply(row) == null ? null : "";
      Column flag = row -> domain.popIndexAt().apply(row) == null ? null : "false";
      return new Built(empty, null, flagName, flagName == null ? null : flag);
    }

    long[] weights = Deck.percentWeights(mix.percent(), cases.size());
    // Inside a uniq the cases are dealt whole-run, and each case's rows are then numbered
    // 0 … q_c − 1 — the whole-run domain its own body deals over.
    Deck deck =
        domain.wholeRun() != null
            ? Deck.forWholeRun(domain.wholeRun(), weights, seed, streamId)
            : Deck.of(weights, Permute.key(seed, streamId));
    IntFunction<Deck.Dealt> dealtAt =
        row -> {
          Integer r = domain.popIndexAt().apply(row);
          return r == null ? null : deck.rankAt(r);
        };

    List<CaseResolver> resolvers = new ArrayList<>();
    for (int c = 0; c < cases.size(); c++) {
      int index = c;
      Domain caseDomain =
          new Domain(
              row -> {
                Deck.Dealt dealt = dealtAt.apply(row);
                return dealt != null && dealt.v() == index ? (int) dealt.r() : null;
              },
              domain.wholeRun() == null ? null : deck.q()[index]);
      resolvers.add(caseResolver(cases.get(c), streamId + "#c" + c, caseDomain));
    }

    Column column =
        row -> {
          Deck.Dealt dealt = dealtAt.apply(row);
          return dealt == null ? null : resolvers.get(dealt.v()).valueAt(row);
        };
    if (flagName == null) {
      return new Built(column);
    }
    // The label reads the SAME deal the value does, so the two cannot disagree on any row — that
    // is the point of a ground-truth column.
    return new Built(
        column,
        null,
        flagName,
        row -> {
          Deck.Dealt dealt = dealtAt.apply(row);
          return dealt == null ? null : String.valueOf(cases.get(dealt.v()).anomaly());
        });
  }

  /** A case body assembled from its pieces: literal text, a generator, or a nested mix. */
  private interface CaseResolver {
    String valueAt(int row);
  }

  private CaseResolver caseResolver(Config.Case caseSpec, String streamId, Domain domain) {
    List<Column> parts = new ArrayList<>();
    for (int p = 0; p < caseSpec.parts().size(); p++) {
      Config.CasePart part = caseSpec.parts().get(p);
      if (part.text() != null) {
        // `${{Name}}` in a case body reads the row the case is on, through the same lookup the
        // output line uses — so the two engines answer one question the same way.
        String text = part.text();
        parts.add(row -> Interpolate.apply(text, config.inject(), lookup(row)));
      } else if (part.gen() != null) {
        parts.add(buildGen(streamId + "#p" + p, part.gen(), domain).column());
      } else if (part.mix() != null) {
        // A nested mix contributes its value only; `flag=` is a top-level idea.
        parts.add(buildMix(streamId + "#p" + p, part.mix(), domain).column());
      } else {
        parts.add(nestedSwitch(streamId + "#p" + p, part.switchSpec(), domain));
      }
    }
    return row -> {
      StringBuilder out = new StringBuilder();
      for (Column part : parts) {
        out.append(nullToEmpty(part.valueAt(row)));
      }
      return out.toString();
    };
  }

  private void buildConditional(Config.SequenceSpec spec) {
    // A branch with no subset of its own draws over every row — never over the parent's subset —
    // so inside a uniq it is dealt whole-run over the run.
    boolean wholeRun = uniqMember(spec.name());
    Domain full = wholeRun ? new Domain(row -> row, count) : FULL_DOMAIN;
    // `parent=` is asked first, as MemoryEngine#conditional asks it: a question about the row, put
    // to the lazy registry. Outside the parent's rows no branch fires, and the flags and the
    // constant fields are empty too.
    String parentRef = parentOf(spec);
    int parentDot = parentRef.indexOf('.');
    String parentName = parentDot < 0 ? parentRef : parentRef.substring(0, parentDot);
    String parentWanted = parentDot < 0 ? null : parentRef.substring(parentDot + 1);
    java.util.function.IntPredicate keeps =
        parentRef.isEmpty()
            ? row -> true
            : row -> {
              String parentValue = valueAt(parentName, row);
              return parentWanted == null ? parentValue != null : parentWanted.equals(parentValue);
            };
    List<Column> branches = new ArrayList<>();
    List<String> flagNames = new ArrayList<>();
    List<Column> flagColumns = new ArrayList<>();
    for (int b = 0; b < spec.branches().size(); b++) {
      Domain domain = ifBranchDomain(spec, b, wholeRun, full);
      Built made = buildGen(spec.name() + "#if" + b, spec.branches().get(b).gen(), domain);
      branches.add(made.column());
      flagNames.add(made.flagName());
      flagColumns.add(made.flag());
    }
    columns.put(
        spec.name(),
        row -> {
          if (!keeps.test(row)) {
            return null;
          }
          for (int b = 0; b < spec.branches().size(); b++) {
            String condition = spec.branches().get(b).ifExpr();
            if (condition == null || condition(condition, row)) {
              return branches.get(b).valueAt(row);
            }
          }
          return null;
        });

    // A branch carrying anomaly_flag="NAME" mints the companion ground-truth column. It
    // answers over the SAME conditions: the row's flag comes from whichever branch produced
    // the row's value. A branch that did not declare this name answers "false" — not empty —
    // because the row IS covered and "no outlier" is the truth about it; a row no branch
    // matched gets null, masking the flag exactly like the value.
    List<String> declared = new ArrayList<>();
    for (String name : flagNames) {
      if (name != null && !name.trim().isEmpty() && !declared.contains(name.trim())) {
        declared.add(name.trim());
      }
    }
    for (String flagName : declared) {
      columns.put(
          flagName,
          row -> {
            if (!keeps.test(row)) {
              return null;
            }
            for (int b = 0; b < spec.branches().size(); b++) {
              String condition = spec.branches().get(b).ifExpr();
              if (condition != null && !condition(condition, row)) {
                continue;
              }
              Column flag = flagColumns.get(b);
              if (flag == null || !flagName.equals(String.valueOf(flagNames.get(b)).trim())) {
                return "false";
              }
              String value = flag.valueAt(row);
              return value == null ? "false" : value;
            }
            return null;
          });
    }

    // A constant field is the same on every row, whichever branch fired or none, exactly as
    // MemoryEngine#conditional fills it — and empty outside the parent's rows.
    if (spec.constants() != null) {
      for (Config.Constant constant : spec.constants()) {
        String text = constant.text();
        columns.put(spec.name() + "." + constant.name(), row -> keeps.test(row) ? text : null);
      }
    }
  }

  /**
   * The rows an {@code if=} branch draws over.
   *
   * <p>A branch keyed on ONE value of a plain list takes that value's rows — the subset {@code
   * parent="G.Male"} names — and draws over them, numbered by their rank in the subject's deck,
   * as MemoryEngine#conditional numbers them. A share in any other branch needs the branch's rows
   * counted in row order, which no engine can do a row at a time: refused, and the router sends
   * it to memory. Every other branch draws over every row, and the condition decides which
   * branch's value is used.
   */
  private Domain ifBranchDomain(
      Config.SequenceSpec spec, int k, boolean wholeRun, Domain full) {
    Config.Branch branch = spec.branches().get(k);
    if (BranchDerived.isRowLocal(branch.gen())) {
      return full;
    }
    IfBranchKey.Key key =
        parentOf(spec).isEmpty()
            ? IfBranchKey.of(
                spec.branches(),
                k,
                name -> {
                  ParentCapable listed = parents.get(name);
                  return listed == null ? null : listed.values();
                },
                columns::containsKey)
            : null;
    ParentCapable subject = key == null ? null : parents.get(key.on());
    if (key != null && subject != null) {
      String value = key.key();
      IntFunction<Integer> popIndexAt = row -> subject.childRankAt(row, value);
      if (!wholeRun) {
        return new Domain(popIndexAt);
      }
      DenseRanks dense = subject.denseOf(value);
      if (dense == null) {
        throw unsupported(
            "a <uniq> member whose if= branch tests \""
                + key.on()
                + "\", whose rows cannot be numbered a row at a time",
            spec.name());
      }
      return denseDomain(popIndexAt, dense);
    }
    if (IfBranchKey.genCarriesPercent(branch.gen())) {
      String which =
          branch.ifExpr() == null
              ? "the branch with no if="
              : "the if= branch if=\"" + branch.ifExpr() + "\"";
      throw unsupported("a percentage inside " + which, spec.name());
    }
    return full;
  }

  /**
   * A {@code <switch>} written inside a {@code <case>} — the nested form.
   *
   * <p>Every branch resolves over the SAME domain as the case it sits in. A branch's own rows are
   * an intersection of two partitions — the enclosing branch's and the inner subject's — and
   * there is no O(1) rank inside an intersection, which is what an exact share would need. So a
   * nested branch that declares one is refused here and the router sends the config to the
   * in-memory engine. A branch that declares none needs no rank: the row decides which branch
   * answers, and both engines read the same row.
   */
  private Column nestedSwitch(String streamId, Config.Switch sw, Domain domain) {
    List<CaseResolver> resolvers = new ArrayList<>();
    List<List<String>> allKeys = new ArrayList<>();
    for (int e = 0; e < sw.entries().size(); e++) {
      Config.SwitchEntry entry = sw.entries().get(e);
      if (carriesPercent(entry.value())) {
        throw unsupported(
            "a percentage inside <case is=\""
                + String.join("|", entry.keys())
                + "\"> of a nested <switch on=\""
                + sw.on()
                + "\">",
            streamId);
      }
      allKeys.add(entry.keys());
      resolvers.add(caseResolver(entry.value(), streamId + "#sw" + e, domain));
    }
    if (carriesPercent(sw.fallback())) {
      throw unsupported(
          "a percentage inside <default> of a nested <switch on=\"" + sw.on() + "\">", streamId);
    }
    CaseResolver fallback =
        sw.fallback() == null ? null : caseResolver(sw.fallback(), streamId + "#swdef", domain);

    return row -> {
      String key = nullToEmpty(valueAt(sw.on(), row));
      for (int e = 0; e < allKeys.size(); e++) {
        if (allKeys.get(e).contains(key)) {
          return resolvers.get(e).valueAt(row);
        }
      }
      return fallback == null ? null : fallback.valueAt(row);
    };
  }

  /**
   * The rows that chose one branch, numbered within themselves, or null when they cannot be.
   *
   * <p>Every branch used to get the whole run, which made a {@code <mix percent="20,80">} inside
   * {@code <case is="Male">} apportion its 20% over ALL the rows; the ones that landed on female
   * rows were then discarded. The subset was never out of reach — a branch of
   * {@code <switch on="Gender">} keyed {@code Male} wants exactly the domain
   * {@code parent="Gender.Male"} already gets.
   *
   * <p>One key only. A multi-key entry ({@code US|CA|MX}) is the union of subsets, and ranks
   * across a union do not compose from the per-value ranks — the interleaving is what decides
   * them. Refused rather than approximated.
   */
  private Domain branchDomain(String name, String on, List<String> keys, boolean wholeRun) {
    if (keys.size() != 1) {
      return null;
    }
    String key = keys.get(0);
    ParentCapable parent = parents.get(on);
    if (parent == null || !parent.hasValue(key)) {
      return null;
    }
    IntFunction<Integer> popIndexAt = row -> parent.childRankAt(row, key);
    if (!wholeRun) {
      return new Domain(popIndexAt);
    }
    // Inside a uniq the branch is dealt whole-run over its rows, numbered densely.
    DenseRanks dense = parent.denseOf(key);
    if (dense == null) {
      throw unsupported(
          "a <uniq> member switched on \"" + on + "\", whose rows cannot be numbered a row at a time",
          name);
    }
    return denseDomain(popIndexAt, dense);
  }

  /** Does this branch declare a share that the domain has to be right for? */
  private static boolean carriesPercent(Config.Case body) {
    if (body == null) {
      return false;
    }
    for (Config.CasePart part : body.parts()) {
      if (part.mix() != null && !trimToEmpty(part.mix().percent()).isEmpty()) {
        return true;
      }
      if (part.gen() != null && !trimToEmpty(part.gen().attrs().get("percent")).isEmpty()) {
        return true;
      }
    }
    return false;
  }

  private static String trimToEmpty(String value) {
    return value == null ? "" : value.trim();
  }

  private void buildSwitch(Config.SequenceSpec spec) {
    Config.Switch sw = spec.switchSpec();
    boolean wholeRun = uniqMember(spec.name());
    Domain full = wholeRun ? new Domain(row -> row, count) : FULL_DOMAIN;
    List<CaseResolver> entries = new ArrayList<>();
    for (int e = 0; e < sw.entries().size(); e++) {
      Config.SwitchEntry entry = sw.entries().get(e);
      Domain domain = branchDomain(spec.name(), sw.on(), entry.keys(), wholeRun);
      if (domain == null && carriesPercent(entry.value())) {
        // Cannot be resolved lazily over the right subset, and resolving it over the wrong one
        // is what this change exists to stop. Refuse, and the run falls back to the in-memory
        // engine, which can.
        throw unsupported(
            "a percentage inside <case is=\""
                + String.join("|", entry.keys())
                + "\"> of <switch on=\""
                + sw.on()
                + "\">",
            spec.name());
      }
      entries.add(
          caseResolver(entry.value(), spec.name() + "#sw" + e, domain == null ? full : domain));
    }
    if (carriesPercent(sw.fallback())) {
      // <default> holds the rows no entry matched — a complement, which ParentCapable does not
      // enumerate. Same refusal, same fallback.
      throw unsupported(
          "a percentage inside <default> of <switch on=\"" + sw.on() + "\">", spec.name());
    }
    CaseResolver fallback =
        sw.fallback() == null ? null : caseResolver(sw.fallback(), spec.name() + "#swdef", full);

    columns.put(
        spec.name(),
        row -> {
          String key = nullToEmpty(valueAt(sw.on(), row));
          for (int e = 0; e < sw.entries().size(); e++) {
            if (sw.entries().get(e).keys().contains(key)) {
              return entries.get(e).valueAt(row);
            }
          }
          return fallback == null ? null : fallback.valueAt(row);
        });
  }

  // ── distinct ─────────────────────────────────────────────────────────────────────────────

  /**
   * {@code <distinct>}: fields of one record that must not repeat each other.
   *
   * <p>Two independent draws from the same pool collide about as often as chance says they
   * should, which reads as a bug in a record where a person cannot be their own manager. The
   * repair is per row and needs nothing else: a colliding field redraws on a fresh stream until
   * it differs, and every implementation redraws in the same order on the same streams.
   */
  private void applyDistinct(Config.SequenceSpec spec, Map<String, Column> fields) {
    if (spec.distinctGroups() == null) {
      return;
    }
    List<List<String>> groups = new ArrayList<>();
    for (List<String> group : spec.distinctGroups()) {
      List<String> present = new ArrayList<>();
      for (String field : group) {
        if (fields.containsKey(field)) {
          present.add(field);
        }
      }
      if (present.size() >= 2) {
        groups.add(present);
      }
    }
    if (groups.isEmpty()) {
      return;
    }

    Map<String, Config.Gen> genByField = new LinkedHashMap<>();
    for (Config.Field field : spec.fields()) {
      genByField.put(field.name(), field.gen());
    }

    // One row's repair, remembered: the fields of a row are asked for one after another, so a
    // single-entry memo turns N lookups into one repair rather than N.
    RowRepair repair =
        new RowRepair(
            row -> {
              Map<String, String> values = new LinkedHashMap<>();
              for (Map.Entry<String, Column> entry : fields.entrySet()) {
                values.put(entry.getKey(), entry.getValue().valueAt(row));
              }
              for (List<String> group : groups) {
                Set<String> seen = new LinkedHashSet<>();
                for (String fieldName : group) {
                  String value = values.get(fieldName);
                  if (value == null) {
                    continue; // an inactive row, filtered out by its parent
                  }
                  Config.Gen gen = genByField.get(fieldName);
                  int attempt = 0;
                  while (seen.contains(value) && gen != null) {
                    attempt++;
                    if (attempt > DISTINCT_FUSE) {
                      throw new IllegalStateException(
                          "stream mode: <distinct> in sequence \""
                              + spec.name()
                              + "\": could not find a value for field \""
                              + fieldName
                              + "\" different from the others after "
                              + DISTINCT_FUSE
                              + " attempts — its source likely has too few distinct values.");
                    }
                    String key = spec.name() + "." + fieldName + "#d" + attempt;
                    value = first(genValues(gen, Seekable.generator(seed, key, row), null, row));
                  }
                  values.put(fieldName, value);
                  seen.add(value);
                }
              }
              return values;
            });

    Set<String> repaired = new LinkedHashSet<>();
    for (List<String> group : groups) {
      repaired.addAll(group);
    }
    for (String fieldName : repaired) {
      columns.put(spec.name() + "." + fieldName, row -> repair.at(row).get(fieldName));
    }
  }

  /** One row's repaired values, kept for as long as that row is the one being asked about. */
  private static final class RowRepair {
    private final IntFunction<Map<String, String>> compute;
    private int cachedRow = -1;
    private Map<String, String> cached = Map.of();

    RowRepair(IntFunction<Map<String, String>> compute) {
      this.compute = compute;
    }

    Map<String, String> at(int row) {
      if (row != cachedRow) {
        cached = compute.apply(row);
        cachedRow = row;
      }
      return cached;
    }
  }

  // ── uniq ─────────────────────────────────────────────────────────────────────────────────

  /**
   * {@code uniq="true"}: no two records share the same combination.
   *
   * <p>The in-memory engine draws and then repairs collisions, which needs to see every row. Here
   * the combination space is treated as a number instead: the fields are the digits of a
   * mixed-radix counter, and the permutation turns row {@code i} into a distinct index in it. No
   * two rows can collide because no two indices can, and nothing has to be remembered.
   *
   * <p>The price is that the combinations come out uniform. Exact percentages and uniqueness at
   * the same time need the whole column, so a percent-weighted uniq is refused here rather than
   * quietly delivered as an even split.
   */
  private void buildUniq(Config.SequenceSpec spec) {
    if (!exactUniq) {
      // A group REARRANGES whole columns so each keeps its multiset — a promise about the
      // finished column, which no engine can keep a row at a time. This one could only offer
      // something else (a mixed-radix bijection over the combination space, uniform over
      // combinations, ignoring the values actually drawn), and one seed would then mean two
      // datasets. It says so instead. The router sends every uniq to the exact engine; this is
      // the backstop for a forced one.
      throw unsupported("uniq (a whole-column rearrangement)", spec.name());
    }
    if (!spec.isCompound() || spec.fields().isEmpty()) {
      throw unsupported("uniq on a simple sequence (a whole-column draw)", spec.name());
    }
    if (!parentOf(spec).isEmpty()) {
      throw unsupported("uniq combined with a parent", spec.name());
    }
    buildExactUniq(spec);
  }

  /**
   * The exact-engine version: each column built to its declared shares, then verified distinct.
   *
   * <p>Where the streaming version trades exact percentages for uniqueness, this one keeps both —
   * at the cost of a pass over the run to check, and a repair when the check finds collisions.
   * See {@link ExactUniq} for why that stays affordable.
   */
  private void buildExactUniq(Config.SequenceSpec spec) {
    List<ExactUniq.Field> fields = new ArrayList<>();
    for (Config.Field field : spec.fields()) {
      Config.Gen gen = field.gen();
      if (!"text".equals(gen.type())) {
        throw unsupported(
            "uniq field \"" + field.name() + "\" of type \"" + gen.type() + "\" (only text lists)",
            spec.name());
      }
      List<String> values =
          new ArrayList<>(new LinkedHashSet<>(splitText(gen.attrs().getOrDefault("value", ""))));
      if (values.isEmpty()) {
        throw unsupported("uniq field \"" + field.name() + "\" with an empty value list", spec.name());
      }
      fields.add(
          new ExactUniq.Field(
              spec.name() + "." + field.name(),
              values,
              Deck.percentWeights(gen.attrs().get("percent"), values.size())));
    }

    Map<String, ExactUniq.Resolver> built =
        ExactUniq.arrange(
            fields, count, seed, "\"" + spec.name() + "\"", baseDir, onProgress);
    for (Map.Entry<String, ExactUniq.Resolver> entry : built.entrySet()) {
      ExactUniq.Resolver resolver = entry.getValue();
      columns.put(entry.getKey(), resolver::valueAt);
    }
  }

  // ── writing ──────────────────────────────────────────────────────────────────────────────

  private void write(Appendable out, int from, int to) {
    Config.Fixtures fx = config.fixtures();
    Map<String, Repeat.Spec> eachInfo = eachInfo();
    try {
      if (from == 0) {
        emit(out, fx.before(), 0, eachInfo);
      }
      // About one report per half-percent: cheap enough to leave on always.
      int reportEvery = Math.max(1, (to - from) / 200);
      // A record is assembled whole and only then handed to `out`. A value can fail on any row —
      // a date pushed past year 9999 — and on stdout what was written stays written: the reader
      // must be left holding complete records, never the first half of the one that failed.
      StringBuilder record = new StringBuilder();
      for (int row = from; row < to; row++) {
        if (onProgress != null && (row - from) % reportEvery == 0) {
          onProgress.report("render", row - from, to - from);
        }
        // Before the row is written, not after: a row that fails its own config's claim should
        // not reach the file when the engine can still help it.
        Assertions.checkRow(config, this::valueAt, columns::containsKey, row);
        record.setLength(0);
        emit(record, fx.beforeBlock(), row, eachInfo);

        List<Config.Line> active = new ArrayList<>();
        for (Config.Line line : config.block()) {
          // An each= line asks its if= of every element instead, with the element in scope, and
          // a <group> decides its own if= as a whole.
          if (line.ifExpr() == null
              || line.each() != null
              || line.isGroup()
              || condition(line.ifExpr(), row)) {
            active.add(line);
          }
        }
        // The OUTPUT lines, not the <line> ELEMENTS — see the note in the in-memory engine.
        // The two must agree byte for byte, so they count the same thing.
        List<String> emitted = new ArrayList<>();
        for (Config.Line line : active) {
          emitted.addAll(renderLine(line, row, eachInfo));
        }
        for (int i = 0; i < emitted.size(); i++) {
          emit(record, fx.beforeLine(), row, eachInfo);
          record.append(emitted.get(i));
          emit(record, fx.afterLine(), row, eachInfo);
          if (i < emitted.size() - 1) {
            emit(record, fx.delimiterLine(), row, eachInfo);
          }
        }

        emit(record, fx.afterBlock(), row, eachInfo);
        if (row < count - 1) {
          emit(record, fx.delimiterBlock(), row, eachInfo);
        }
        out.append(record);
      }
      if (to == count) {
        emit(out, fx.after(), count - 1, eachInfo);
      }
      // Said at the end as well as along the way: a phase a watcher sees CLOSE is a phase it can
      // tell from a stall. The sweep above reports every half-percent and so stops short.
      if (onProgress != null) {
        onProgress.report("render", to - from, to - from);
      }
    } catch (IOException e) {
      throw new UncheckedIOException("cannot write the generated data", e);
    }
  }

  private Map<String, Repeat.Spec> eachInfo() {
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

  private void emit(
      Appendable out, List<Config.Line> lines, int row, Map<String, Repeat.Spec> eachInfo)
      throws IOException {
    for (Config.Line line : lines) {
      // Its if= is read on the row the fixture stands beside — see the in-memory engine.
      if (!line.isGroup()
          && line.each() == null
          && line.ifExpr() != null
          && !condition(line.ifExpr(), row)) {
        continue;
      }
      // A fixture line is one output line, and renderLine hands back the LINES.
      for (String text : renderLine(line, row, eachInfo)) {
        out.append(text);
      }
    }
  }

  private List<String> renderLine(
      Config.Line line, int row, Map<String, Repeat.Spec> eachInfo) {
    if (line.isGroup()) {
      return Each.renderGroup(line, row, config.inject(), eachInfo, poolsAt(row), lookup(row));
    }
    String listName = trimToNull(line.each());
    if (listName != null) {
      return Each.render(line, listName, row, config.inject(), eachInfo, poolsAt(row), lookup(row));
    }
    StringBuilder text = new StringBuilder();
    for (Config.DataPart part : line.parts()) {
      if (part.ifExpr() == null || condition(part.ifExpr(), row)) {
        text.append(part.text());
      }
    }
    return List.of(Interpolate.apply(text.toString(), config.inject(), lookup(row)) + "\n");
  }

  // ── row access ───────────────────────────────────────────────────────────────────────────

  /** One row's answer, kept whole so a reader never sees one row's number beside another's value. */
  private record LastRow(int row, String value) {}

  private static Column rememberLastRow(Column column) {
    return new Column() {
      private volatile LastRow last = new LastRow(-1, null);

      @Override
      public String valueAt(int row) {
        LastRow seen = last;
        if (seen.row() == row) {
          return seen.value();
        }
        String value = column.valueAt(row);
        last = new LastRow(row, value);
        return value;
      }
    };
  }

  /**
   * The column, keeping its last {@code window} rows — for a column an {@code http} sends as
   * {@code in=}. Row {@code i} lives in slot {@code i % window} until a row {@code window} away
   * takes it; a batch and the ones read ahead of it are consecutive rows inside the window, so
   * none pushes out another. Each slot holds one immutable record, so a reader on another thread
   * sees a whole answer or misses.
   */
  private static Column rememberRows(Column column, int window) {
    java.util.concurrent.atomic.AtomicReferenceArray<LastRow> slots =
        new java.util.concurrent.atomic.AtomicReferenceArray<>(window);
    return row -> {
      int slot = row % window;
      LastRow seen = slots.get(slot);
      if (seen != null && seen.row() == row) {
        return seen.value();
      }
      String value = column.valueAt(row);
      slots.set(slot, new LastRow(row, value));
      return value;
    };
  }

  private String valueAt(String name, int row) {
    Column column = columns.get(name);
    return column == null ? null : column.valueAt(row);
  }

  private Interpolate.Lookup lookup(int row) {
    return new Interpolate.Lookup() {
      @Override
      public boolean has(String name) {
        return columns.containsKey(name);
      }

      @Override
      public String value(String name) {
        return nullToEmpty(valueAt(name, row));
      }

      @Override
      public List<String> items(String name) {
        return itemsAt(name, row);
      }
    };
  }

  private boolean condition(String expression, int row) {
    return io.github.nickliapin.tdc.expr.Evaluate.asCondition(
        expression,
        new io.github.nickliapin.tdc.expr.Evaluate.Scope() {
          @Override
          public boolean has(String name) {
            return columns.containsKey(name);
          }

          @Override
          public String value(String name) {
            return nullToEmpty(valueAt(name, row));
          }

          @Override
          public List<String> list(String name) {
            return itemsAt(name, row);
          }
        });
  }

  // ── modifiers ────────────────────────────────────────────────────────────────────────────

  /** The per-row passes an inline-built value still needs: outliers, blanks, formatting. */
  private interface Modifier {
    String apply(int row, String value, int element);
  }

  private Modifier modifierFor(String streamId, Map<String, String> attrs, int elementDraws) {
    Imperfections.Anomaly anomaly = Imperfections.parseAnomaly(attrs);
    Imperfections.Missing missing = Imperfections.parseMissing(attrs);
    boolean hasAnomaly = anomaly != null && anomaly.probability() > 0;
    boolean hasMissing = missing != null && missing.probability() > 0;
    String mask = attrs.get("mask");
    String caseName = attrs.get("case");
    boolean hasFormat = mask != null || (caseName != null && Transforms.isCaseTransform(caseName));

    if (!hasAnomaly && !hasMissing && !hasFormat) {
      return null;
    }
    return (row, value, element) -> {
      if (value == null) {
        return null;
      }
      String out = value;
      // Each modifier draws on a stream of its own, so adding one never disturbs the values.
      // With `repeat` a row needs one draw per element, so the row's draws are pulled at once and
      // indexed — asking for one draw and asking for the first of many give the same number.
      if (hasAnomaly
          && Seekable.uniforms(seed, streamId + "#anom", row, elementDraws)[element]
              < anomaly.probability()) {
        out = Imperfections.spike(out, anomaly.factor());
      }
      // The eligibility test comes BEFORE the draw and reads the SPIKED value, both exactly as
      // the in-memory pass does — see `applyMissing`.
      if (hasMissing
          && missingEligible(missing, row, out)
          && Seekable.uniforms(seed, streamId + "#miss", row, elementDraws)[element]
              < missing.probability()) {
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

  /**
   * Is this row eligible to go missing? {@code true} when there is no {@code missing_when=}.
   *
   * <p>Handed to the in-memory engine's own test with this engine's lazy registry as the column
   * reader, so the two cannot drift apart.
   */
  private boolean missingEligible(Imperfections.Missing missing, int row, String value) {
    return MemoryEngine.missingRowEligible(
        missing.when(),
        new MemoryEngine.Siblings(
            columns::containsKey, (name, at) -> valueAt(name, at), this::itemsAt),
        row,
        value);
  }

  private static Column wrap(Modifier mod, Column column) {
    return mod == null ? column : row -> mod.apply(row, column.valueAt(row), 0);
  }

  // ── small helpers ────────────────────────────────────────────────────────────────────────

  private String localeOf(Map<String, String> attrs) {
    String local = attrs.get("local");
    return local == null || local.isBlank() ? config.locale() : local;
  }

  private static List<String> splitText(String value) {
    List<String> parts = new ArrayList<>();
    for (String part : value.split(",", -1)) {
      parts.add(part.trim());
    }
    return parts;
  }

  private static String first(List<String> values) {
    return values.isEmpty() ? "" : values.get(0);
  }

  private static String pickSequential(List<String> list, int index, boolean cycle) {
    if (list.isEmpty()) {
      return "";
    }
    if (!cycle && index >= list.size()) {
      throw new IllegalStateException(
          "order=\"sequential\" cycle=\"false\": the source has only "
              + list.size()
              + " values, so row "
              + (index + 1)
              + " has none — shorten count= or lengthen the source");
    }
    return list.get(index % list.size());
  }

  private static String format(double v, int decimals) {
    return io.github.nickliapin.tdc.lib.Fixed.toFixed(v, decimals);
  }

  private static long longAttr(String raw, long fallback) {
    if (raw == null || raw.isBlank()) {
      return fallback;
    }
    return Long.parseLong(raw.trim());
  }

  private static String nullToEmpty(String value) {
    return value == null ? "" : value;
  }

  /**
   * {@code parent=} as written, or empty when there is none. Read as the reference reads it: never
   * trimmed, so {@code parent=" G.M "} names no sequence here any more than the validator lets it
   * (TDC035) — the in-memory engine reads it the same way, and two engines guessing differently
   * at a padded name is what this rules out.
   */
  private static String parentOf(Config.SequenceSpec spec) {
    return spec.parent() == null ? "" : spec.parent();
  }

  private static String trimToNull(String value) {
    if (value == null) {
      return null;
    }
    String trimmed = value.trim();
    return trimmed.isEmpty() ? null : trimmed;
  }
}
