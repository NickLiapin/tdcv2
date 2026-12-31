package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.compute.Compute;
import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.expr.MatchKey;
import io.github.nickliapin.tdc.date.DateFormatter;
import io.github.nickliapin.tdc.date.DateGen;
import io.github.nickliapin.tdc.date.DateStep;
import io.github.nickliapin.tdc.date.KeptDate;
import io.github.nickliapin.tdc.date.PlainDateTime;
import io.github.nickliapin.tdc.distribution.Deck;
import io.github.nickliapin.tdc.engine.StreamDomain.Domain;
import io.github.nickliapin.tdc.engine.StreamDomain.ParentCapable;
import io.github.nickliapin.tdc.engine.StreamDomain.Partition;
import io.github.nickliapin.tdc.expr.Evaluate;
import io.github.nickliapin.tdc.format.Interpolate;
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
import io.github.nickliapin.tdc.packs.DynamicAddress;
import io.github.nickliapin.tdc.pattern.PatternGen;
import io.github.nickliapin.tdc.prng.Prng;
import io.github.nickliapin.tdc.prng.Seekable;
import io.github.nickliapin.tdc.sequence.Assertions;
import io.github.nickliapin.tdc.sequence.Composed;
import io.github.nickliapin.tdc.sequence.DistinctRepair;
import io.github.nickliapin.tdc.sequence.ListItems;
import io.github.nickliapin.tdc.sequence.Pool;
import io.github.nickliapin.tdc.sequence.RowLinkScope;
import io.github.nickliapin.tdc.stats.CorrelatedNoise;
import io.github.nickliapin.tdc.stats.Timeseries;
import java.io.IOException;
import java.io.UncheckedIOException;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.Collections;
import java.util.HashMap;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.Objects;
import java.util.Set;
import java.util.function.IntFunction;
import java.util.function.LongFunction;
import java.util.function.Predicate;
import java.util.function.Supplier;
import java.util.stream.IntStream;
import java.util.stream.LongStream;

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

  /**
   * One generator's contribution: its column, whether a child may filter on it, its flag, the
   * elements by row when the column can hold a list (null when it cannot — see {@link ListItems}),
   * the date behind each row when the column can print one (null when it cannot — see {@link
   * Instants}), what a deck chose for a row before its value was drawn: the case of a mix, the
   * length group of a number, the length of a list (null when no deck did), what the elements of
   * the cell were dealt beside that ({@link HeldElements}; null when nothing), and what each part of
   * a row's cell was dealt ({@link DealtParts}), for a mix and a switch.
   */
  record Built(
      Column column,
      ParentCapable parent,
      String flagName,
      Column flag,
      IntFunction<List<String>> items,
      IntFunction<Long> dates,
      IntFunction<Integer> pickAt,
      IntFunction<List<Config.HeldElement>> heldAt,
      IntFunction<List<DealtParts.Dealt>> dealtAt) {

    Built(Column column) {
      this(column, null, null, null);
    }

    Built(Column column, ParentCapable parent, String flagName, Column flag) {
      this(column, parent, flagName, flag, null, null);
    }

    Built(
        Column column,
        ParentCapable parent,
        String flagName,
        Column flag,
        IntFunction<List<String>> items,
        IntFunction<Long> dates) {
      this(column, parent, flagName, flag, items, dates, null, null, null);
    }

    /** The same contribution, with the date each of its rows was printed from. */
    Built datedBy(IntFunction<Long> of) {
      return new Built(column, parent, flagName, flag, items, of, pickAt, heldAt, dealtAt);
    }

    /** The same contribution, with what a deck chose for each row before its value was drawn. */
    Built pickedBy(IntFunction<Integer> of) {
      return new Built(column, parent, flagName, flag, items, dates, of, heldAt, dealtAt);
    }

    /** The same contribution, with what the elements of each row's cell were dealt. */
    Built heldBy(IntFunction<List<Config.HeldElement>> of) {
      return new Built(column, parent, flagName, flag, items, dates, pickAt, of, dealtAt);
    }

    /** The same contribution, with what each part of a row's cell was dealt. */
    Built dealtBy(IntFunction<List<DealtParts.Dealt>> of) {
      return new Built(column, parent, flagName, flag, items, dates, pickAt, heldAt, of);
    }

    /** What a {@code <gen>} of a case was dealt on a row. */
    List<DealtParts.Dealt> genDealtAt(int row) {
      Integer pick = pickAt == null ? null : pickAt.apply(row);
      return List.of(
          new DealtParts.Dealt(
              pick,
              nullToEmpty(column.valueAt(row)),
              heldAt == null ? null : () -> heldAt.apply(row)));
    }

    /** The same contribution, its column cut into the elements {@code separator} joined. */
    Built cutBy(String separator) {
      // Read twice on a row that prints the list and adds it up.
      Column read = rememberLastRow(column);
      return new Built(
          read, parent, flagName, flag, row -> ListItems.ofCell(read.valueAt(row), separator),
          null, pickAt, heldAt, dealtAt);
    }

    /** The elements on a row: its list, or its single value as a list of one. */
    List<String> elementsAt(int row) {
      return items != null ? items.apply(row) : ListItems.ofCell(column.valueAt(row), null);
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
  static Unsupported unsupported(String feature, String name) {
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
  private final Map<String, ExactUniq.Arrangement> uniqPlan;
  /** Where an arrangement worked out HERE goes, so the others need not repeat it. */
  private final java.util.function.BiConsumer<String, ExactUniq.Arrangement> onUniqPlan;
  private Map<String, Pool.Table> poolTables = Map.of();
  /** The elements by row of every column that can hold a list, and of a per-row pool's fields. */
  private final Map<String, IntFunction<List<String>>> items = new LinkedHashMap<>();
  /** Every per-row pool by name: the table a row builds when it is read. */
  private final Map<String, RowPools.Walk> rowPools = new LinkedHashMap<>();
  /**
   * The date behind each cell of the columns that can print one, row by row. The in-memory engine
   * keeps them in an array beside the text; a streaming column has none, so it answers per row and
   * only when an offset asks: a drawn date rebuilds the row's draw with the date kept, a walked axis
   * reads its own step, a pack body asks the column it prints.
   */
  private final Map<String, IntFunction<Long>> instants = new LinkedHashMap<>();
  /** What a deck chose for a row before its value was drawn, by column ({@link Built#pickAt}). */
  private final Map<String, IntFunction<Integer>> picks = new HashMap<>();
  /** What the elements of its cells were dealt beside that ({@link Built#heldAt}). */
  private final Map<String, IntFunction<List<Config.HeldElement>>> held = new HashMap<>();
  /** What each part of a row's cell was dealt, by column ({@link Built#dealtAt}). */
  private final Map<String, IntFunction<List<DealtParts.Dealt>>> dealt = new HashMap<>();
  /** The decks dealt together, by stream ({@link DistinctShares}). */
  private Map<String, Deck> joint = Map.of();
  /** The run's own columns, each as the last pass left it. */
  private final StreamReads live = new StreamReads(columns::get, instants::get, items::get);
  /**
   * Where the sequence being built reads the columns beside it: {@link #live}, but for a member of
   * an env-level {@code <distinct>} or {@code <uniq>}. A builder takes it when it makes a column,
   * not when the column is read — by then another sequence's stands here.
   */
  private StreamReads reads = live;

  /** The columns are built to learn whether they can be, and nothing is read from them. */
  private boolean buildOnly;

  /**
   * Set when the body of a pack is built to draw a cell of it again ({@link PackRedraw}). A builder
   * takes it when it makes a column, as it takes {@link #reads}.
   */
  private PackRedraw.DrawnAgain again;

  /**
   * Set with it, and for the columns it leaves alone too: a weighted choice in a pattern, which the
   * streaming engines refuse, is walked from the first row on.
   */
  private boolean walksChoices;

  /**
   * The columns of a pack's body, built over the run.
   *
   * @param run with the config of the body
   * @param again what to draw again; null for the body as it is
   */
  static StreamEngine ofBody(
      PackGenerator.Run run, PackRedraw.DrawnAgain again, boolean walksChoices) {
    StreamEngine engine =
        new StreamEngine(
            run.config(), run.packs(), run.nowMillis(), run.baseDir(), false, null, null, null);
    engine.again = again;
    engine.walksChoices = walksChoices;
    engine.buildColumns();
    return engine;
  }

  /**
   * Build the columns and stop there: no row is read, and no service is asked.
   *
   * <p>What {@code check} asks of a config that names this engine. A column this engine cannot
   * build throws {@link Unsupported} here, in the words the run would have used.
   */
  public static void buildOnly(Config config, DataPacks packs, long nowMillis, Path baseDir) {
    StreamEngine engine =
        new StreamEngine(config, packs, nowMillis, baseDir, false, null, null, null);
    engine.buildOnly = true;
    engine.buildColumns();
  }

  private StreamEngine(
      Config config,
      DataPacks packs,
      long nowMillis,
      Path baseDir,
      boolean exactUniq,
      Progress onProgress,
      Map<String, ExactUniq.Arrangement> uniqPlan,
      java.util.function.BiConsumer<String, ExactUniq.Arrangement> onUniqPlan) {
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
    // must be asked once, so then its answers are kept.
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
      Map<String, ExactUniq.Arrangement> uniqPlan) {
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
      Map<String, ExactUniq.Arrangement> uniqPlan,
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
      java.util.function.BiConsumer<String, ExactUniq.Arrangement> onUniqPlan) {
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
    return rows(config, packs, nowMillis, baseDir, false, null, false);
  }

  /** The same, reporting what it is doing as it goes. */
  public static RowSource rows(
      Config config, DataPacks packs, long nowMillis, Path baseDir, Progress onProgress) {
    return rows(config, packs, nowMillis, baseDir, false, onProgress, false);
  }

  /**
   * The same, with {@code exactUniq} deciding how a {@code uniq="true"} sequence is built.
   *
   * <p>False gives uniform distinct combinations, which is all this engine can promise on its
   * own. True builds each column to its exact quota instead and verifies the result on disk —
   * what the exact engine asks for, and the one place the two differ.
   *
   * <p>{@code readAgain} keeps the answers of a web service, for rows that will be read more than
   * once.
   */
  public static RowSource rows(
      Config config,
      DataPacks packs,
      long nowMillis,
      Path baseDir,
      boolean exactUniq,
      Progress onProgress,
      boolean readAgain) {
    StreamEngine engine = new StreamEngine(config, packs, nowMillis, baseDir, exactUniq, onProgress, null, null);
    if (readAgain) {
      engine.http.keepAnswers();
    }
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
          if (!name.startsWith("_") && !DrawnValues.isInternal(name)) {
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

    columns.put("_count", row -> String.valueOf(row + 1));
    columns.put("_first", row -> row == 0 ? "true" : "false");
    columns.put("_last", row -> row == count - 1 ? "true" : "false");
    columns.put("_total", row -> String.valueOf(count));

    Map<String, Config.SequenceSpec> byName = new LinkedHashMap<>();
    for (Config.SequenceSpec spec : config.sequences()) {
      byName.put(spec.name(), spec);
    }
    Set<String> uniqMembers = new HashSet<>();
    config.envUniqGroups().forEach(uniqMembers::addAll);
    joint = DistinctShares.jointDecks(config, uniqMembers, lists(), Long.MAX_VALUE);
    // A column declared below a `<distinct>` or `<uniq>` group reads the values the group left
    // behind, so the deck a member was dealt from no longer says which row holds which value.
    DrawnValues.Settling groups = new DrawnValues.Settling(config);
    PackRedraw.DrawnAgain redraw = again;
    // A sequence that decides which rows the others stand on is not drawn again with them.
    Set<Config.SequenceSpec> firm =
        redraw == null ? Set.of() : PackRedraw.rowDeciders(config.sequences());
    for (int index = 0; index < config.sequences().size(); index++) {
      Config.SequenceSpec spec = config.sequences().get(index);
      groups.before(
          index,
          name -> {
            parents.remove(name);
            columns.remove(DrawnValues.nameOf(name));
          });
      reads = readsOf(spec);
      again = firm.contains(spec) ? null : redraw;
      // A pool built again for every row: read lazily, one row's table at a time.
      if (spec.isRowPool()) {
        registerRowPool(spec.rowPool());
        continue;
      }
      // An http column's uniq is a check of its answers, not an arrangement — see HttpUniq.
      // A counter never repeats, so there is nothing to arrange either.
      if (Composed.uniqNeedsColumn(spec)) {
        buildUniq(spec);
        continue;
      }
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
        // `parent=` as a question about the row, asked of the lazy registry: a formula draws
        // nothing, so its rows need no numbers.
        StreamReads from = reads;
        java.util.function.IntPredicate keeps = DrawnValues.rowFilter(spec, reads);
        columns.put(
            spec.name(),
            row -> {
              if (keeps != null && !keeps.test(row)) {
                return null;
              }
              return Formula.valueAtRow(
                  formulaSource,
                  formulaDecimals,
                  row,
                  from::has,
                  name -> from.valueAt(name, row),
                  null,
                  name -> from.itemsAt(name, row));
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

      // A reference to a <pool>. The table was computed before the run, so only the per-row PICK
      // happens here — and it is seekable, so it costs the streaming engines nothing.
      if (spec.gen() != null && "pool".equals(spec.gen().type())) {
        // A `<uniq>` over references compares the picks of every row, and gives a row that
        // repeats another combination: it needs all of them at once.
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
        StreamReads from = reads;
        java.util.function.IntPredicate keeps = DrawnValues.rowFilter(spec, reads);
        columns.put(
            spec.name(),
            row -> {
              if (keeps != null && !keeps.test(row)) {
                return null;
              }
              return io.github.nickliapin.tdc.compute.Compute.evaluateRow(
                  computed.name(),
                  (io.github.nickliapin.tdc.parser.generated.TDCParser.OpenCloseElementContext)
                      computed.compute(),
                  row,
                  // An empty cell is empty text; null means there is no such column.
                  name ->
                      from.has(name)
                          ? Objects.requireNonNullElse(from.valueAt(name, row), "")
                          : null);
            });
        continue;
      }
      if (spec.isMix()) {
        // "#switch" is what the reference keys a top-level mix by — the construct was named
        // that before it was named <mix>, and the stream id is part of the seed contract.
        register(spec.name(), buildMix(spec.name() + "#switch", spec.mix(), domainOf(spec)));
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
      Domain domain = domainOf(spec);
      register(spec.name(), buildGen(spec.name(), spec.gen(), domain));
      // What the column drew, for the children that ask about it: the same draws, without what
      // changes a cell afterwards.
      Config.Gen drawn = DrawnValues.drawnGen(spec, config.sequences());
      if (drawn != null) {
        columns.put(
            DrawnValues.nameOf(spec.name()), buildGen(spec.name(), drawn, domain).column());
      }
    }

    reads = live;
    if (redraw != null) {
      // Every read of a cell tells what it was made by, so none is kept.
      return;
    }

    for (List<String> group : config.envDistinctGroups()) {
      applyEnvDistinct(membersOf(group, byName));
    }

    // Env-level <uniq> comes last, for the same reason <distinct> comes second-to-last: the
    // constraint is about a tuple, so every member has to exist before it can be looked at.
    // Finding the tuples that repeat is a pass over every row, which is the run's to make.
    if (!buildOnly) {
      for (List<String> group : config.envUniqGroups()) {
        applyEnvUniq(membersOf(group, byName), byName);
      }
    }

    // A row asks for one column more than once: `if="Hash == ''"` and the line both read Hash,
    // and each read drew it from scratch. Every column is a function of the row alone, so the
    // last answer is kept and a second read on the same row is free.
    columns.replaceAll((name, column) -> rememberLastRow(column));
    io.github.nickliapin.tdc.generators.HttpColumn.inputWindows(config, count)
        .forEach((name, window) -> columns.computeIfPresent(name, (n, c) -> rememberRows(c, window)));

    // A service's answers marked uniq="true" are checked first, before a row is written.
    for (String name : HttpUniq.sequences(config)) {
      if (columns.containsKey(name)) {
        HttpUniq.check(name, row -> valueAt(name, row), count);
      }
    }
    if (count == 0) {
      columns.replaceAll((name, column) -> row -> NoRows.cell(name));
      items.clear();
      rowPools.clear();
    }
    // The same check the in-memory engine makes, on the same finished run: an assertion that only
    // held on one engine would be a check that depends on how the file was produced.
    Assertions.check(config, this::valueAt, this::itemsAt, columns::containsKey);
  }

  /**
   * Where a sequence reads the columns beside it. A member of an env-level {@code <distinct>} or
   * {@code <uniq>} reads its fellow members as they were drawn: a settled cell is worked out from
   * every member, this one included.
   */
  private StreamReads readsOf(Config.SequenceSpec spec) {
    for (List<List<String>> groups : List.of(config.envDistinctGroups(), config.envUniqGroups())) {
      for (List<String> group : groups) {
        if (group.contains(spec.name())) {
          return live.beforeTheGroup(group);
        }
      }
    }
    return live;
  }

  /**
   * Put a group's finished column in place of what the member drew, with what stands beside each
   * cell the group left in the row.
   *
   * @param elements the finished column's elements; null when the member never holds a list
   * @param dates the date behind each finished cell; null when the member never prints one
   */
  private void settle(
      String name,
      Column finished,
      IntFunction<List<String>> elements,
      IntFunction<Long> dates) {
    columns.put(name, finished);
    if (elements != null) {
      items.put(name, elements);
    }
    if (dates != null) {
      instants.put(name, dates);
    }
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
   * bounded memory, then draws their free cells again and rearranges the few offenders that have
   * none in RAM. Its own refusal hands a
   * pathologically tight config back to the in-memory engine, so nothing is lost when the space
   * really is too small.
   *
   * <p><b>This changes the arrangement.</b> A repaired dataset is not the one the in-memory engine
   * produced from the same seed. Both are correct — every tuple distinct, every column's multiset
   * untouched, so the percentages hold — but they are different arrangements.
   */
  private void applyEnvUniq(
      List<GroupMembers.Member> group, Map<String, Config.SequenceSpec> byName) {
    List<String> members = group.stream().map(GroupMembers.Member::name).toList();
    if (members.size() < 2) {
      return;
    }
    String label = String.join(" × ", members);

    // A row where one member has no value — outside a parent= child's rows, or where no branch
    // fired — is a record like any other, and the blank stays on its row (`GroupTies.keys`). A row
    // where EVERY member is blank holds no record, exactly as the in-memory engine leaves it. Such
    // a row is given a tuple of its own, so it never repeats, and a block of its own, so it is
    // never taken to donate a value. Only a group with a member that can be empty pays for it.
    //
    // The private tuple rides on one member that can be empty — never on a switch subject,
    // because a switch reads its subject back from the registry while the row is being asked
    // about, and the subject would then ask about the row again.
    GroupTies ties = GroupTies.of(members, byName, config.inject(), columns::containsKey);
    String carrier = null;
    // The columns as drawn, captured before the repaired ones replace them.
    List<Column> drawn = new ArrayList<>();
    List<java.util.function.IntPredicate> filled = new ArrayList<>();
    for (String name : members) {
      Column column = columns.get(name);
      boolean empty = canBeEmpty(byName.get(name));
      filled.add(empty ? row -> column.valueAt(row) != null : null);
      if (empty) {
        drawn.add(column);
        if (carrier == null && !ties.read().contains(name)) {
          carrier = name;
        }
      }
    }
    if (drawn.size() < members.size()) {
      carrier = null;
    }
    java.util.function.IntPredicate outside =
        carrier == null
            ? null
            : row -> drawn.stream().allMatch(column -> column.valueAt(row) == null);

    List<ExactUniq.Resolver> resolvers = new ArrayList<>(members.size());
    for (String name : members) {
      Column column = columns.get(name);
      boolean carries = name.equals(carrier);
      resolvers.add(
          row -> {
            if (carries && outside.test(row)) {
              return ExactUniq.OUTSIDE_BLOCK + row;
            }
            String value = column.valueAt(row);
            return value == null ? "" : value;
          });
    }

    // What the members answer to (`BoundColumns`), asked of what they drew: a member is replaced
    // below. Nothing for an ordinary group, and then every row may trade with every other.
    MemoryEngine.Siblings before = live.beforeTheGroup(members).siblings();
    GroupTies.Keys keys = ties.keys(before, filled);
    RowTies.Answer key = keys.all();
    IntFunction<String> blockOf = key == null ? null : row -> key.of(row, row);
    if (outside != null) {
      blockOf =
          row -> {
            if (outside.test(row)) {
              return ExactUniq.OUTSIDE_BLOCK;
            }
            return key == null ? "" : key.of(row, row);
          };
    }

    UniqRedraw.Cells cells = GroupMembers.uniqCells(group, row -> row);

    // Told rather than worked out, when a coordinator already did it — and told back when
    // this IS the coordinator. The label is the key on both sides.
    ExactUniq.Arrangement preset = uniqPlan == null ? null : uniqPlan.get(label);
    // Which rows the group changed, kept for what stands beside a member's text.
    java.util.concurrent.atomic.AtomicReference<ExactUniq.Arrangement> arrangement =
        new java.util.concurrent.atomic.AtomicReference<>(
            preset == null ? ExactUniq.Arrangement.NONE : preset);
    ExactUniq.Plan plan =
        new ExactUniq.Plan(
            preset,
            settled -> {
              arrangement.set(settled);
              if (onUniqPlan != null) {
                onUniqPlan.accept(label, settled);
              }
            });
    Map<String, ExactUniq.Resolver> repaired =
        ExactUniq.repair(
            members,
            resolvers,
            count,
            "\"" + label + "\"",
            blockOf,
            onProgress,
            plan,
            0,
            key == null ? null : keys.each(),
            cells);
    Map<Integer, Integer> redrawn = arrangement.get().drawn();
    int[] moved = arrangement.get().moved().keySet().stream().mapToInt(row -> row).sorted().toArray();
    for (int at = 0; at < members.size(); at++) {
      int m = at;
      String name = members.get(m);
      ExactUniq.Resolver resolver = repaired.get(name);
      Column original = columns.get(name);
      Column settled = resolver::valueAt;
      if (canBeEmpty(byName.get(name))) {
        // A blank row is handed its blank back: the carrier may hold a private tuple there, and
        // every other member that can be empty holds "" — which is a value, where the row has none.
        // A blank is never moved, so what the member drew is still what the row holds.
        settled =
            row -> {
              String value = resolver.valueAt(row);
              boolean mayBeBlank =
                  value == null || value.isEmpty() || value.startsWith(ExactUniq.OUTSIDE_BLOCK);
              return mayBeBlank && original.valueAt(row) == null ? null : value;
            };
      }
      columns.put(name, settled);
      if (!items.containsKey(name) && !instants.containsKey(name)) {
        continue;
      }
      // What stands beside a cell follows it twice: from the draw it was given, then to the row it
      // moved to.
      IntFunction<SettledCells.Drawn> redrawnAt =
          row -> UniqRedraw.redrawnCellAt(cells, m, redrawn, row);
      IntFunction<String> between =
          row -> {
            SettledCells.Drawn again = redrawnAt.apply(row);
            return again == null ? original.valueAt(row) : again.value();
          };
      followRedraws(name, between, redrawnAt);
      java.util.function.IntUnaryOperator sourceOf =
          SettledCells.sourceOf(between, settled::valueAt, () -> moved);
      items.computeIfPresent(
          name, (n, elements) -> row -> elements.apply(sourceOf.applyAsInt(row)));
      instants.computeIfPresent(name, (n, dates) -> row -> dates.apply(sourceOf.applyAsInt(row)));
    }
  }

  /**
   * What stands beside the cells of a member once some were drawn again.
   *
   * @param after the column with the new cells in it
   */
  private void followRedraws(
      String name, IntFunction<String> after, IntFunction<SettledCells.Drawn> redrawnAt) {
    IntFunction<SettledCells.Became> became =
        row -> SettledCells.Became.drawn(redrawnAt.apply(row));
    items.computeIfPresent(name, (n, before) -> SettledCells.itemsOf(before, after, became));
    instants.computeIfPresent(name, (n, before) -> SettledCells.instantsOf(before, became));
  }

  /** Can this member of a uniq group have no value on a row? */
  private boolean canBeEmpty(Config.SequenceSpec spec) {
    return spec != null
        && (!parentOf(spec).isEmpty() || spec.isConditional() || spec.switchSpec() != null);
  }

  /**
   * Env-level {@code <distinct>}: the named sequences differ from each other on every row.
   *
   * <p>Layered over the columns already built rather than folded into them, because the constraint
   * is between sequences that are otherwise independent. Members dealt from decks were dealt
   * together already ({@link DistinctShares}); a row that still repeats a value is settled by {@link
   * DistinctRepair#settleRow}, each redraw on a fresh stream, so every implementation repairs the
   * same row the same way.
   */
  private void applyEnvDistinct(List<GroupMembers.Member> members) {
    if (members.size() < 2) {
      return;
    }
    List<DistinctMember> cells = new ArrayList<>();
    for (GroupMembers.Member member : members) {
      cells.add(
          (value, row) ->
              new DistinctRepair.RowCell<>(
                  nullToEmpty(value),
                  member.firmnessAt().apply(row),
                  member.missed(),
                  member.keepsAt().apply(row),
                  (attempt, keep) -> member.redraw().at(row, "ed" + attempt, keep),
                  attempts ->
                      new IllegalStateException(
                          "stream mode: <distinct> across sequences: could not find a value"
                              + " for sequence \""
                              + member.name()
                              + "\" different from the others after "
                              + attempts
                              + " attempts — its source likely has too few distinct"
                              + " values.")));
    }
    List<String> names = members.stream().map(GroupMembers.Member::name).toList();
    RowRepair repair = RowRepair.of(names, names.stream().map(columns::get).toList(), cells);

    for (String name : names) {
      Column settled = repair.over(name, columns.get(name));
      columns.put(name, settled);
      followRedraws(name, settled::valueAt, row -> repair.at(row).redrawn().get(name));
    }
  }

  /**
   * The members of an env-level group, drawing as the in-memory engine draws them. A redraw may read
   * a fellow member too: {@code missing_when=}, a template's address, a switch's subject.
   */
  private List<GroupMembers.Member> membersOf(
      List<String> group, Map<String, Config.SequenceSpec> byName) {
    StreamReads drawing = live.beforeTheGroup(group);
    return GroupMembers.of(
        group,
        byName,
        name -> {
          Column column = drawing.column(name);
          return column == null ? null : column::valueAt;
        },
        config.inject(),
        lists(),
        spec -> dealtRowsOf(spec.name()),
        new GroupMembers.Drawing() {
          @Override
          public SettledCells.Drawn cell(
              Config.SequenceSpec spec, String stream, int row, DistinctShares.Stays stays) {
            return drawAgain(
                () ->
                    MemoryEngine.oneScalar(
                        spec, packs, config, nowMillis, baseDir, drawing.siblings(),
                        oneRow(stream, row), stays));
          }

          @Override
          public SettledCells.Drawn parts(
              DealtParts.Cell cell, Predicate<Config.Gen> holds, String stream, int row) {
            return drawAgain(
                () ->
                    MemoryEngine.loosestAgain(
                        cell, holds, packs, config, nowMillis, baseDir, drawing.siblings(),
                        oneRow(stream, row)));
          }

          @Override
          public IntFunction<List<DealtParts.Dealt>> dealtOf(String name) {
            return dealt.get(name);
          }

          private PerRow.Stream oneRow(String stream, int row) {
            return PerRow.Stream.oneRow(seed, stream, row).withInstants(drawing::instantsOf);
          }
        });
  }

  /** The lists this run reads. */
  private DistinctShares.Lists lists() {
    return new DistinctShares.Lists(packs, config, baseDir);
  }

  /**
   * One fresh value for a member of a group, whatever its shape: the in-memory
   * engine's own redraw, on the same stream, so the two engines repair a row alike.
   */
  private SettledCells.Drawn drawAgain(Supplier<SettledCells.Drawn> redraw) {
    // A member may call a service from inside a branch or a case, so the session is made current
    // for the draw.
    HttpColumn.Session.Scope current = http.enter();
    try {
      return redraw.get();
    } finally {
      current.close();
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
      Map<String, List<Integer>> buckets,
      java.util.function.IntPredicate keeps,
      StreamReads from) {

    /**
     * Whether row {@code row} gets a member at all: {@code parent=} narrows a reference to the
     * rows its parent selected.
     */
    boolean covers(int row) {
      return keeps == null || keeps.test(row);
    }
  }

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
      String wanted = p.from().valueAt(p.equality()[1], row);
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
            p.expression(), new StreamMemberScope(p.table(), m, row, read, p.from()))) {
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
      // A row this reference does not cover prints nothing, so it takes nothing: counting it
      // would let an absent column narrow a present one.
      if (!p.covers(row)) {
        continue;
      }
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
      String otherPool = Whitespace.trim(other.gen().attr("value", ""));
      Pool.Table otherTable = poolTables.get(otherPool);
      if (otherTable == null || otherTable.count() < 1) {
        continue;
      }
      String otherExpr = Whitespace.trim(other.gen().attr("filter", ""));
      String[] otherEq =
          otherExpr.isEmpty()
              ? null
              : Pool.parseEqualityFilter(otherExpr, otherTable, columns::containsKey);
      Map<String, List<Integer>> otherBuckets =
          otherEq == null ? null : Pool.bucketByField(otherTable, otherEq[0]);
      members.add(
          new RefParams(
              name, otherPool, otherTable, otherExpr, otherEq, otherBuckets,
              DrawnValues.rowFilter(other, reads),
              reads));
    }
    return members.size() < 2 ? null : members;
  }

  private void buildPoolReference(Config.SequenceSpec spec) {
    String poolName = Whitespace.trim(spec.gen().attr("value", ""));
    RowPools.Walk lived = rowPools.get(poolName);
    if (lived != null && lived.group()) {
      buildGroupPoolReference(spec, poolName, lived);
      return;
    }
    Pool.Table table = poolTables.get(poolName);
    if (table == null || table.count() < 1) {
      return; // unknown pool — the validator reports it
    }

    String expression = Whitespace.trim(spec.gen().attr("filter", ""));
    String[] equality =
        expression.isEmpty()
            ? null
            : Pool.parseEqualityFilter(expression, table, columns::containsKey);
    Map<String, List<Integer>> buckets =
        equality == null ? null : Pool.bucketByField(table, equality[0]);

    RefParams params =
        new RefParams(
            spec.name(), poolName, table, expression, equality, buckets,
            DrawnValues.rowFilter(spec, reads),
            reads);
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
      String path = spec.name() + "." + field;
      List<String> column = table.columns().getOrDefault(field, List.of());
      columns.put(
          path,
          row -> {
            if (!params.covers(row)) {
              return null;
            }
            int m = memberAt.apply(row);
            return m < column.size() ? column.get(m) : "";
          });
      IntFunction<List<String>> list = table.lists().get(field);
      if (list != null) {
        items.put(
            path, row -> params.covers(row) ? list.apply(memberAt.apply(row)) : List.of());
      }
      // And the member's own date, whatever the pool printed it as.
      if (table.instants().containsKey(field)) {
        instants.put(
            path,
            row -> params.covers(row) ? table.instant(field, memberAt.apply(row)) : null);
      }
    }
  }

  /**
   * A reference to a pool shared by a group of rows: each row takes one member of its group's
   * table, by the ordinary pick over that table — see GroupPools#members. A row with no group, or
   * a group with no members, reads blank.
   */
  private void buildGroupPoolReference(
      Config.SequenceSpec spec, String poolName, RowPools.Walk lived) {
    String expression = Whitespace.trim(spec.gen().attr("filter", ""));
    StreamReads from = reads;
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
                      equality == null ? null : Pool.bucketByField(table, equality[0]),
                      null,
                      from);
              return row -> poolCandidates(params, row);
            });
    java.util.function.IntPredicate keeps = DrawnValues.rowFilter(spec, reads);
    IntFunction<GroupPools.Member> coveredAt =
        keeps == null ? memberAt : row -> keeps.test(row) ? memberAt.apply(row) : null;
    for (String field : lived.fields()) {
      String path = spec.name() + "." + field;
      columns.put(
          path,
          row -> {
            GroupPools.Member member = coveredAt.apply(row);
            return member == null ? null : member.field(field);
          });
      if (lived.listFields().contains(field)) {
        items.put(
            path,
            row -> {
              GroupPools.Member member = coveredAt.apply(row);
              return member == null ? List.of() : member.items(field);
            });
      }
      if (lived.measured().contains(field)) {
        instants.put(
            path,
            row -> {
              GroupPools.Member member = coveredAt.apply(row);
              return member == null ? null : member.instant(field);
            });
      }
    }
  }

  /** A candidate member's fields first, then the row's columns. */
  private final class StreamMemberScope implements Evaluate.Scope {

    private final Pool.Table table;
    private final int member;
    private final int row;
    /** The ROW columns the filter read, and what they held — see Pool.rowValuesDetail. */
    private final Map<String, String> read;
    private final StreamReads from;

    StreamMemberScope(
        Pool.Table table, int member, int row, Map<String, String> read, StreamReads from) {
      this.table = table;
      this.member = member;
      this.row = row;
      this.read = read;
      this.from = from;
    }

    @Override
    public boolean has(String name) {
      return field(name) != null || from.has(name);
    }

    @Override
    public String value(String name) {
      String found = field(name);
      if (found != null) {
        return found;
      }
      String value = from.valueAt(name, row);
      String text = value == null ? "" : value;
      if (from.has(name)) {
        read.put(name, text);
      }
      return text;
    }

    /**
     * The same places, asked for the elements. The row's column is read as text too, so that the
     * refusal for "nobody matched" can say what it held.
     */
    @Override
    public List<String> list(String name) {
      String key = fieldKey(name);
      if (table.columns().containsKey(key)) {
        return table.items(key, member);
      }
      List<String> list = from.itemsAt(name, row);
      if (list != null) {
        value(name);
      }
      return list;
    }

    private String fieldKey(String name) {
      String prefix = table.name() + ".";
      return name.startsWith(prefix) ? name.substring(prefix.length()) : name;
    }

    private String field(String name) {
      List<String> column = table.columns().get(fieldKey(name));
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
            this::itemsAt,
            config,
            packs,
            nowMillis,
            baseDir,
            poolTables);
    rowPools.put(
        pool.name(),
        new RowPools.Walk(
            access::tableAt, access.maxMembers(), access.fields(), access.listFields(),
            access.measured(), false));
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
            this::itemsAt,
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
        new RowPools.Walk(
            access::tableAt, access.maxMembers(), access.fields(), access.listFields(),
            access.measured(), true));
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

  /** {@code name}'s elements on {@code row} when it can hold a list; {@code null} otherwise. */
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

  /** Put a column under its name, with its elements and its dates when it can hold them. */
  private void put(String name, Built built) {
    settle(name, built.column(), built.items(), built.dates());
    if (built.pickAt() != null) {
      picks.put(name, built.pickAt());
    }
    if (built.heldAt() != null) {
      held.put(name, built.heldAt());
    }
    if (built.dealtAt() != null) {
      dealt.put(name, built.dealtAt());
    }
  }

  /** A column {@code gen} alone made: a list column when that generator repeats. */
  private static Built drawnBy(Config.Gen gen, Column column) {
    String separator = ListItems.separator(gen);
    Built built = new Built(column);
    return separator == null ? built : built.cutBy(separator);
  }

  private void register(String name, Built built) {
    put(name, built);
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
    Domain domain = domainOf(spec);
    List<Object> parts = new ArrayList<>();
    Map<String, Column> fields = new LinkedHashMap<>();
    int unnamed = 0;
    // A named field that draws, read only when no unnamed part does. It answers the one question
    // the literals cannot — whether this row is inside the parent's filter — so the ordinary path
    // costs nothing.
    Column witness = null;
    // Every named field that can number a child, by its dotted name — see
    // StreamDomain#advertiseFields.
    Map<String, ParentCapable> fieldParents = new LinkedHashMap<>();
    // The one part that makes the whole of the value, when there is just one, and its dates.
    Config.Gen sole = ListItems.soleItem(spec.items());
    IntFunction<Long> dates = null;
    IntFunction<Integer> pickAt = null;
    IntFunction<List<Config.HeldElement>> heldAt = null;

    for (Config.Item item : spec.items()) {
      if (item.constantName() != null) {
        String constant = item.text() == null ? "" : item.text();
        columns.put(
            spec.name() + "." + item.constantName(),
            row -> domain.has(row) ? constant : null);
        continue;
      }
      if (item.text() != null) {
        parts.add(item.text());
        continue;
      }
      if (item.field() != null) {
        String fieldId = spec.name() + "." + item.field().name();
        Built built = buildGen(fieldId, item.field().gen(), domain);
        put(fieldId, built);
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
      // A member of a `<distinct>` or a `<uniq>` has one unnamed generator.
      pickAt = built.pickAt();
      heldAt = built.heldAt();
      if (item.gen() == sole) {
        dates = built.dates();
      }
    }

    applyDistinct(MemoryEngine.withFieldsOf(spec), fields);
    StreamDomain.advertiseFields(spec, fieldParents, parents);

    if (!Composed.composesOwnValue(spec.items())) {
      return;
    }

    int drawn = unnamed;
    Column applicable = witness;
    Column own =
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
        };
    put(spec.name(), drawnBy(sole, own).datedBy(dates).pickedBy(pickAt).heldBy(heldAt));
  }

  private void buildCompound(Config.SequenceSpec spec) {
    Domain domain = domainOf(spec);
    Map<String, Column> fields = new LinkedHashMap<>();
    Map<String, ParentCapable> fieldParents = new LinkedHashMap<>();
    for (Config.Field field : spec.fields()) {
      // A field's column, and the deck it was dealt from for a branch keyed on it (see
      // StreamDomain#advertiseFields). A `parent=` or an `anomaly_flag=` pointing at a field is not something
      // the reference offers.
      String fieldId = spec.name() + "." + field.name();
      Built built = buildGen(fieldId, field.gen(), domain);
      put(fieldId, built);
      fields.put(field.name(), built.column());
      if (built.parent() != null) {
        fieldParents.put(fieldId, built.parent());
      }
    }
    applyDistinct(spec, fields);
    StreamDomain.advertiseFields(spec, fieldParents, parents);
  }

  /**
   * The rows a sequence is built over — see {@link StreamDomain#domainOf} — dealt whole-run when it
   * is a member of a config-level {@code <uniq>}, as the in-memory engine deals it.
   */
  private Domain domainOf(Config.SequenceSpec spec) {
    return StreamDomain.domainOf(spec, parents, reads, count, uniqMember(spec.name()));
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

  // ── date offsets ─────────────────────────────────────────────────────────────────────────

  /**
   * A whole-column date offset, read a row at a time.
   *
   * <p>{@code parent=} is a question about the row, asked of the lazy registry — the filter the
   * in-memory engine applies to the finished column.
   */
  private void registerOffset(Config.SequenceSpec spec) {
    // A distance drawn from a range is drawn again; a fixed one is what it is.
    boolean fixed = PackRedraw.offsetLooseness(spec.gen()) == DistinctRepair.Firmness.FIXED;
    PackRedraw.DrawnAgain redraw = fixed ? null : again;
    DateOffset.Lazy lazy =
        DateOffset.lazy(
            spec.name(),
            spec.gen().attrs(),
            redraw == null ? seed : seed + "|" + redraw.stream(),
            config.locale(),
            reads::has,
            reads::valueAt,
            reads::instantsOf,
            DrawnValues.rowFilter(spec, reads));
    columns.put(
        spec.name(),
        row -> {
          if (redraw != null) {
            redraw.met().accept(DistinctRepair.Firmness.DRAWN);
          }
          return lazy.text().apply(row);
        });
    // An offset is itself a date, so a THIRD column may measure from it.
    instants.put(spec.name(), lazy.instant());
  }

  /** The instant behind {@code name}'s date on {@code row}, or null when it keeps none. */
  Long instantAt(String name, int row) {
    IntFunction<Long> reader = instants.get(name);
    return reader == null ? null : reader.apply(row);
  }

  /**
   * The dates behind an independently drawn column, or {@code null} when its cells are never dates.
   *
   * <p>Row {@code i} comes from the very build the column's value came out of — same stream, same
   * row — so the instant is the date whose text the row printed. A template is asked as well: a
   * pack may print a date, and only its build knows.
   */
  private IntFunction<Long> drawnDates(
      Config.Gen gen, String streamId, Domain domain, StreamReads from) {
    if (!"date".equals(gen.type()) && !"template".equals(gen.type())) {
      return null;
    }
    return row -> {
      if (!domain.has(row)) {
        return null;
      }
      List<Long> dates = new ArrayList<>(1);
      genValues(gen, Seekable.generator(seed, streamId, row), null, row, streamId, from, dates);
      return Instants.only(dates);
    };
  }

  /**
   * An inline column whose rows read their value by population index, with the date of its {@code
   * r}-th value beside it, blanked where {@code missing=} blanks the cell.
   */
  private Built datedBuilt(
      Modifier mod,
      IntFunction<String> valueOf,
      IntFunction<Long> dateOf,
      String streamId,
      Config.Gen gen,
      Domain domain) {
    Column raw =
        row -> {
          int r = domain.popIndexAt(row);
          return r < 0 ? null : valueOf.apply(r);
        };
    Built built = inlineBuilt(mod, raw, streamId, gen, domain);
    if (dateOf == null) {
      return built;
    }
    BlankedRow blanked = blankedRow(streamId, gen);
    return built.datedBy(
        row -> {
          int r = domain.popIndexAt(row);
          Long date = r < 0 ? null : dateOf.apply(r);
          return date != null && blanked != null && blanked.test(row, nullToEmpty(raw.valueAt(row)))
              ? (Long) DateOffset.NO_DATE
              : date;
        });
  }

  /**
   * A date offset standing in a branch — the measurement the in-memory engine's branch builder
   * makes, with the same draw: the branch's stream keyed by the row. A row with nothing to measure
   * is an empty part.
   */
  private Built branchOffset(Config.Gen gen, String streamId, Domain domain) {
    String written = Whitespace.trim(gen.attr("format", ""));
    String format = written.isEmpty() ? "L" : written;
    String printIn = gen.attrs().getOrDefault("local", config.locale());
    StreamReads from = reads;
    return new Built(
            row -> {
              if (!domain.has(row)) {
                return null;
              }
              PlainDateTime landed = branchOffsetAt(gen.attrs(), streamId, row, from);
              return landed == null ? "" : DateFormatter.format(landed, format, printIn);
            })
        .datedBy(
            row -> {
              PlainDateTime landed =
                  domain.has(row) ? branchOffsetAt(gen.attrs(), streamId, row, from) : null;
              return landed == null
                  ? null
                  : (Long) KeptDate.of(landed, KeptDate.partsOf(format));
            });
  }

  /** The date row {@code row} of a branch's offset lands on, or null when it has none. */
  private PlainDateTime branchOffsetAt(
      Map<String, String> attrs, String streamId, int row, StreamReads from) {
    String of = DateOffset.sourceOf(attrs);
    DateStep.OffsetResult parsed = DateStep.parseOffset(attrs.get("plus"));
    DateStep.ColumnOffset byColumn =
        parsed.ok() ? null : DateStep.parseColumnOffset(attrs.get("plus"));
    // An unknown column or a bad plus= is a diagnostic, not a crash.
    if (!from.has(of)
        || (byColumn == null && !parsed.ok())
        || (byColumn != null && !from.has(byColumn.column()))) {
      return null;
    }
    String column = streamId.split("#", -1)[0];
    String text = from.valueAt(of, row);
    if (text == null || Whitespace.trim(text).isEmpty()) {
      return null;
    }
    PlainDateTime start = DateOffset.startOfRow(column, attrs, from.instantsOf(of), row, text);
    if (start == null) {
      return null;
    }
    PlainDateTime landed;
    if (byColumn != null) {
      Long steps =
          DateOffset.stepsFromColumn(column, byColumn, from.valueAt(byColumn.column(), row), row);
      if (steps == null) {
        return null;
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
    return landed;
  }

  // ── one generator ────────────────────────────────────────────────────────────────────────

  /** One generator over its rows, and the elements it makes there when it repeats. */
  private Built buildGen(String streamId, Config.Gen gen, Domain domain) {
    if (again != null) {
      DistinctRepair.Firmness looseness = PackRedraw.loosenessOf(gen, lists());
      if (looseness.compareTo(DistinctRepair.Firmness.DEALT) > 0) {
        return drawnAgain(streamId, gen, domain, looseness);
      }
    }
    IntFunction<List<Config.HeldElement>> heldAt = heldAt(streamId, gen, domain);
    IntFunction<Integer> lengthAt = lengthAt(streamId, gen, domain);
    boolean walked =
        walksChoices
            && "advanced_regex".equals(gen.type())
            && AdvancedRegexGen.hasWeightedChoice(gen.attr("value", ""));
    Built built =
        (walked ? walkedChoices(streamId, gen, heldAt, lengthAt) : buildCells(streamId, gen, domain))
            .heldBy(heldAt);
    if (lengthAt != null) {
      built = built.pickedBy(lengthAt);
    }
    String separator = ListItems.separator(gen);
    return separator == null ? built : built.cutBy(separator);
  }

  /**
   * Which of the lengths its cells may have each row of a list was dealt; null for one length.
   */
  private IntFunction<Integer> lengthAt(String streamId, Config.Gen gen, Domain domain) {
    Repeat.Spec repeat = DistinctShares.lengthsOfList(gen);
    if (repeat == null) {
      return null;
    }
    Supplier<Repeat.Deal> dealAt =
        domain.lengths() != null ? domain::lengths : once(() -> Repeat.deal(repeat, seed, streamId));
    return row -> {
      int p = domain.popIndexAt(row);
      return p < 0 ? null : dealAt.get().keepAt(p) - repeat.min();
    };
  }

  /** A column of a pack's body whose cells are drawn again ({@link PackRedraw}). */
  private Built drawnAgain(
      String streamId, Config.Gen gen, Domain domain, DistinctRepair.Firmness looseness) {
    PackRedraw.DrawnAgain redraw = again;
    again = null;
    Built was = buildGen(streamId, gen, domain);
    again = redraw;
    IntFunction<Config.Gen> drawnAt = PackRedraw.redrawnGen(gen, was, looseness, redraw);
    String key = streamId + "#" + redraw.stream();
    StreamReads from = reads;
    Column column =
        row -> {
          Config.Gen drawn = drawnAt.apply(row);
          return drawn == null
              ? was.column().valueAt(row)
              : first(genValues(drawn, Seekable.generator(seed, key, row), null, row, key, from));
        };
    IntFunction<Long> dates =
        row -> {
          Config.Gen drawn = drawnAt.apply(row);
          if (drawn == null) {
            return was.dates().apply(row);
          }
          List<Long> made = new ArrayList<>(1);
          genValues(drawn, Seekable.generator(seed, key, row), null, row, key, from, made);
          return Instants.only(made);
        };
    String separator = ListItems.separator(gen);
    return new Built(
        column,
        null,
        null,
        null,
        separator == null ? null : row -> ListItems.ofCell(column.valueAt(row), separator),
        was.dates() == null ? null : dates);
  }

  /**
   * A pattern with a weighted choice, whose branches are dealt to the rows one after another.
   */
  private Built walkedChoices(
      String streamId,
      Config.Gen gen,
      IntFunction<List<Config.HeldElement>> heldAt,
      IntFunction<Integer> lengthAt) {
    StreamReads from = reads;
    java.util.function.BiFunction<Integer, List<String>, String> drawn =
        (row, labels) -> {
          List<Config.HeldElement> held = heldAt.apply(row);
          if (held == null) {
            return null;
          }
          // The first draw along the branches the row was dealt, off the stream the walk itself was
          // drawn on: one row of the column the in-memory engine builds whole.
          Integer length = lengthAt == null ? null : lengthAt.apply(row);
          Config.Gen dealt = DistinctShares.keeping(gen, new DistinctShares.Stays(length, held));
          PerRow.Stream own =
              PerRow.Stream.of(seed, streamId, List.of(row), false)
                  .withInstants(from::instantsOf);
          Prng.Sfc32 prng = Seekable.generator(seed, streamId, row);
          Repeat.Spec repeat = Repeat.parse(dealt.attrs());
          if (repeat != null) {
            return MemoryEngine.repeatValues(
                    dealt, repeat, 1, prng, packs, config, nowMillis, baseDir,
                    new LinkedHashMap<>(), own, from.siblings(), labels)
                .get(0);
          }
          boolean[] spiked = new boolean[1];
          List<String> value =
              MemoryEngine.columnValues(
                  dealt, 1, prng, packs, config, nowMillis, baseDir, new LinkedHashMap<>(), own,
                  spiked, from.siblings());
          if (labels != null) {
            labels.add(String.valueOf(spiked[0]));
          }
          return value.get(0);
        };
    return new Built(
        row -> drawn.apply(row, null),
        null,
        anomalyFlagName(gen.attrs()),
        row -> {
          List<String> labels = new ArrayList<>(1);
          return drawn.apply(row, labels) == null ? null : labels.get(0);
        });
  }

  /** What the elements of each cell were dealt, by row; null when they are dealt nothing. */
  private IntFunction<List<Config.HeldElement>> heldAt(
      String streamId, Config.Gen gen, Domain domain) {
    IntFunction<List<Config.HeldElement>> heldOf =
        HeldElements.of(
            gen,
            new HeldElements.Column(
                seed,
                streamId,
                new PackGenerator.Run(config, packs, nowMillis, baseDir),
                StreamDomain.rowsInTurn(domain),
                domain.lengths()));
    if (heldOf == null) {
      return null;
    }
    return row -> {
      int p = domain.popIndexAt(row);
      return p < 0 ? null : heldOf.apply(p);
    };
  }

  /** A supplier that asks {@code from} on its first use only. */
  private static <T> Supplier<T> once(Supplier<T> from) {
    return new Supplier<>() {
      private volatile T made;

      @Override
      public T get() {
        T found = made;
        if (found == null) {
          found = from.get();
          made = found;
        }
        return found;
      }
    };
  }

  private Built buildCells(String streamId, Config.Gen gen, Domain domain) {
    Map<String, String> attrs = gen.attrs();
    String type = gen.type();
    StreamReads from = reads;

    if (DynamicAddress.isDynamicTemplate(gen)) {
      return byAddress(streamId, gen, domain);
    }
    if ("advanced_regex".equals(type)
        && AdvancedRegexGen.hasWeightedChoice(attrs.getOrDefault("value", ""))) {
      throw StreamRefusals.weightedChoice(streamId);
    }
    // A date offset inside a `<case>` or an `if=` branch reads only its own row, as the
    // whole-column one does: the same measurement, asked only for the rows the branch holds.
    if (DateOffset.isOffset(gen)) {
      return branchOffset(gen, streamId, domain);
    }
    // A formula in a branch reads only its own row: the same lazy column a whole-column formula
    // is, asked only for the rows the branch holds.
    if ("formula".equals(type)) {
      String formulaSource = Formula.expressionOf(attrs);
      Integer formulaDecimals = Formula.decimalsOf(attrs);
      // An empty answer is an empty part, as it is in the reference's branch build.
      return new Built(
          row -> {
            if (!domain.has(row)) {
              return null;
            }
            String answer =
                Formula.valueAtRow(
                    formulaSource,
                    formulaDecimals,
                    row,
                    from::has,
                    name -> from.valueAt(name, row),
                    null,
                    name -> from.itemsAt(name, row));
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
    // With `repeat=` the body is read at the elements' slots instead of the rows' numbers, so its
    // share holds over the elements. Under `distinct="true"` a cell chooses its values, and each is
    // drawn off the row's own `#e{k}` stream below, as on any other generator pack.
    Repeat.Spec repeat = Repeat.parse(attrs);
    Modifier mod = modifierFor(streamId, attrs, repeat == null ? 1 : repeat.max());
    if ((repeat == null || !repeat.distinct()) && wholeColumnTemplatePack(gen)) {
      // …unless this engine can plan the body over the column itself, which it now can: the
      // body's own sequences are built by a nested engine over the run and read at the cell's
      // population index, so the share is dealt from the body's own decks exactly as a
      // top-level `percent=` sequence is.
      // The cell then takes `missing=`, `anomaly=`, `mask=` and `case=` exactly as any other
      // column built here does: on the row's own `#anom` and `#miss` streams, over the value
      // the body assembled.
      Built planned = wholeColumnPackBody(gen, streamId, domain, mod, repeat);
      if (planned != null) {
        return planned;
      }
      throw StreamRefusals.rejecting(attrs.getOrDefault("value", ""));
    }

    String weightColumn = "file".equals(type) ? trimToNull(attrs.get("weight")) : null;
    if (weightColumn != null && trimToNull(attrs.get("row")) != null) {
      throw new Unsupported(
          "weight= combined with row= needs an exact quota over the whole file; the in-memory "
              + "engine handles it (run without a forced streaming engine)");
    }
    FileGen.Weighted weightedPack = weightedTemplatePack(gen);

    // The lengths of a repeating cell are dealt from a deck of their own, before any value
    // exists, so a row's slice follows from its own population index and nothing else.
    Repeat.Deal repeatDeal = repeat == null ? null : lengthsOver(domain, repeat, streamId);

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
              : MemoryEngine.splitText(attrs.getOrDefault("value", ""));
      boolean cycle = !"false".equals(attrs.get("cycle"));
      return inlineBuilt(
          mod,
              row -> {
                int r = domain.popIndexAt(row);
                return r < 0 ? null : pickSequential(list, r, cycle);
              },
          streamId,
          gen,
          domain);
    }

    // The same rule over a date range. The axis is arithmetic rather than a list, which is what
    // lets this stay seekable and bounded however long the range is.
    if ("date".equals(type) && "sequential".equals(attrs.get("order"))) {
      DateGen.Axis axis = DateGen.dateAxis(attrs, localeOf(attrs), nowMillis);
      boolean cycle = !"false".equals(attrs.get("cycle"));
      // An OPEN axis has no size and never wraps: row r is simply the r-th step.
      java.util.function.IntToLongFunction stepAt =
          r -> axis.size() == null ? r : MemoryEngine.sequentialIndex(axis.size(), r, cycle);
      return datedBuilt(
          mod,
          r -> axis.at(stepAt.applyAsLong(r)),
          r ->
              KeptDate.of(
                  axis.valueAt(stepAt.applyAsLong(r)), KeptDate.partsOf(attrs.get("format"))),
          streamId,
          gen,
          domain);
    }

    if ("increment".equals(type) || "decrement".equals(type)) {
      boolean up = "increment".equals(type);
      return inlineBuilt(
          mod,
              row -> {
                int r = domain.popIndexAt(row);
                return r < 0 ? null : Counter.valueAt(attrs, r, up);
              },
          streamId,
          gen,
          domain);
    }

    if ("timeseries".equals(type)) {
      Timeseries.Spec spec = Timeseries.parse(attrs);
      CorrelatedNoise.Draw noise =
          Timeseries.noiseAt(
              spec,
              r -> {
                double[] u = Seekable.uniforms(seed, streamId + ":ts", r, 2);
                return Timeseries.standardNormal(u[0], u[1]);
              });
      return inlineBuilt(
          mod,
              // The value is read at the ROW, not at the population index a subset hands out: the
              // time axis is the run's, so a `<mix>` case or a `parent=` child continues the
              // same wave.
              row ->
                  domain.has(row)
                      ? format(Timeseries.valueAt(spec, row, noise.at(row)), spec.decimals())
                      : null,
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
                if (!domain.has(row)) {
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
              Whitespace.trim(attrs.getOrDefault("src", "")));
      int quantileDecimals = Quantile.decimalsFor(attrs, quantileSource);
      return inlineBuilt(
          mod,
              row -> {
                int r = domain.popIndexAt(row);
                // Read at the population index, which for a filtered column is its number among
                // the rows it has — the index the in-memory engine reads the deck at.
                return r < 0
                    ? null
                    : Quantile.exactAt(quantileSource, quantileDecimals, seed, streamId, r);
              },
          streamId,
          gen,
          domain);
    }

    // A row-linked file: every field on the key must land on the same record for a given row,
    // and a different one per row. The in-memory engine plans that for the whole column; here
    // the line is read off a deck keyed by the LINK, so the fields agree without one.
    if ("file".equals(type) && weightColumn == null && trimToNull(attrs.get("row")) != null) {
      String rowKey = trimToNull(attrs.get("row"));
      FileGen.RowSource source = FileGen.loadRows(attrs, baseDir, packs.dataRoots());
      java.util.function.IntUnaryOperator lineAt =
          MemoryEngine.plainLinkLines(
              source.rows().size(),
              MemoryEngine.plainLinkKey(seed, MemoryEngine.rowLinkStream(rowKey)));
      // A link that stays in one group of rows is counted over that group.
      boolean byGroup = RowLinkScope.countsByGroup(attrs);
      return inlineBuilt(
          mod,
          row -> {
            int at = byGroup ? domain.popIndexAt(row) : domain.has(row) ? row : -1;
            return at < 0 ? null : FileGen.cellAt(source, lineAt.applyAsInt(at));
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
        values = MemoryEngine.splitText(attrs.getOrDefault("value", ""));
        weights = Deck.percentWeights(attrs.get("percent"), values.size());
      }
      return listedColumn(streamId, values, weights, domain, repeat, repeatDeal, mod, gen);
    }

    // `length="2,10-12" percent="85,15"`: the LENGTH GROUP is dealt from a deck on `#lenpct` at
    // the row's population index; the digits still come from the row's own seekable draw,
    // through the per-row builder handed a spec pinned to that one group. The in-memory engine
    // deals it the same way.
    // With `repeat=` the deck is read at the elements' slots, below.
    List<NumberGen.LengthChoice> lengthChoices =
        repeat == null ? NumberGen.weightedLengthChoices(attrs) : null;
    if (lengthChoices != null) {
      long[] lengthWeights = Deck.percentWeights(attrs.get("percent"), lengthChoices.size());
      java.util.function.Supplier<Deck> lengthDeck =
          StreamDomain.deckOver(domain, lengthWeights, seed, streamId + "#lenpct");
      IntFunction<Integer> groupAt =
          row -> {
            int r = domain.popIndexAt(row);
            return r < 0 ? null : lengthDeck.get().categoryAt(r);
          };
      return inlineBuilt(
          mod,
              row -> {
                Integer group = groupAt.apply(row);
                if (group == null) {
                  return null;
                }
                Config.Gen pinned =
                    new Config.Gen(type, NumberGen.pinLength(attrs, lengthChoices.get(group)));
                return first(
                    genValues(
                        pinned, Seekable.generator(seed, streamId, row), null, row, streamId,
                        from));
              },
          streamId,
          gen,
          domain)
          .pickedBy(groupAt);
    }

    // With `repeat`, each element of the cell is an independent draw on a stream of its own, so
    // the cell is reproducible without the row ever knowing what its neighbours produced.
    if (repeat != null) {
      Config.Gen single = new Config.Gen(type, Repeat.without(attrs));
      LongFunction<Config.Gen> groupAt = RepeatShares.lengthGroupAt(single, seed, streamId);
      // The generator that draws each element of a row: the number held to the length group its
      // slot was dealt, or the same one all along.
      IntFunction<List<Config.Gen>> elementsAt =
          p -> {
            if (groupAt == null) {
              return Collections.nCopies(repeatDeal.keepAt(p), single);
            }
            Repeat.Slots slots = repeatDeal.at(p);
            return LongStream.range(slots.start(), slots.start() + slots.keep())
                .mapToObj(groupAt)
                .toList();
          };
      Column column =
          row -> {
            int r = domain.popIndexAt(row);
            if (r < 0) {
              return null;
            }
            List<Config.Gen> elements = elementsAt.apply(r);
            List<String> parts = new ArrayList<>();
            for (int k = 0; k < elements.size(); k++) {
              final int at = k;
              // A drawn generator has no pool to draw down, so `distinct` is rejection sampling
              // on fresh sub-streams — the same ids the reference uses, so the two agree value
              // for value.
              java.util.function.Function<String, String> drawAt =
                  suffix ->
                      first(
                          genValues(
                              elements.get(at),
                              Seekable.generator(seed, streamId + "#e" + at + suffix, row),
                              null,
                              row,
                              streamId + "#e" + at + suffix,
                              from));
              parts.add(
                  repeat.distinct()
                      ? Repeat.redrawUntilFresh(parts, gen, drawAt)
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
            int r = domain.popIndexAt(row);
            if (r < 0) {
              return null;
            }
            // Under `distinct` the surviving value may have come off `#e{k}r3` rather than
            // the first attempt, so the flag has to be resolved on the SAME sub-stream.
            // Replaying the draw is what finds out which one won; asking the first attempt
            // would flag a value that was thrown away.
            List<String> flags = new ArrayList<>();
            List<String> seen = new ArrayList<>();
            List<Config.Gen> elements = elementsAt.apply(r);
            for (int k = 0; k < elements.size(); k++) {
              String suffix = "";
              if (repeat.distinct()) {
                final int at = k;
                java.util.function.Function<String, String> drawAt =
                    s2 ->
                        first(
                            genValues(
                                elements.get(at),
                                Seekable.generator(seed, streamId + "#e" + at + s2, row),
                                null,
                                row,
                                streamId + "#e" + at + s2,
                                from));
                String[] won = Repeat.redrawUntilFreshAt(seen, gen, drawAt);
                seen.add(won[0]);
                suffix = won[1];
              }
              boolean[] spiked = new boolean[1];
              genValues(
                  elements.get(k), Seekable.generator(seed, streamId + "#e" + k + suffix, row),
                  spiked, row, streamId + "#e" + k + suffix, from);
              flags.add(String.valueOf(spiked[0]));
            }
            return String.join(repeat.separator(), flags);
          });
    }

    // Everything else draws independently, from a generator private to the row. Those types
    // apply their own modifiers inside, so this path must not wrap them again.
    Column column =
        row ->
            domain.has(row)
                ? first(
                    genValues(
                        gen, Seekable.generator(seed, streamId, row), null, row, streamId, from))
                : null;
    return new Built(
            column, null, anomalyFlagName(attrs), anomalyFlagColumn(streamId, gen, domain))
        .datedBy(drawnDates(gen, streamId, domain, from));
  }

  /** The lengths of a repeating column: its own, unless something wider than it dealt them. */
  private Repeat.Deal lengthsOver(Domain domain, Repeat.Spec repeat, String streamId) {
    return domain.lengths() != null ? domain.lengths() : Repeat.deal(repeat, seed, streamId);
  }

  /**
   * A template whose address a column completes: the rows of each address are a column of their
   * own. See {@link DynamicTemplate}.
   */
  private Built byAddress(String streamId, Config.Gen gen, Domain domain) {
    StreamRefusals.refuseIfAnAddressIs(gen, streamId, packs, config.locale());
    StreamReads from = reads;
    return DynamicTemplate.streamed(
        streamId,
        gen,
        domain,
        seed,
        count,
        new DynamicTemplate.Addresses(gen, config.locale(), packs, from.siblings()),
        parents::get,
        (id, one, rows) -> cellsReading(from, id, one, rows));
  }

  /**
   * {@link #buildCells} for a column built once the rows are being read, when {@link #reads} no
   * longer says what its sequence reads. Under a lock, for the threads that share a finished run.
   */
  private synchronized Built cellsReading(
      StreamReads from, String streamId, Config.Gen gen, Domain domain) {
    StreamReads now = reads;
    reads = from;
    try {
      return buildCells(streamId, gen, domain);
    } finally {
      reads = now;
    }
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
    SpikedRow spike = spikedRow(streamId, gen);
    BlankedRow blanked = blankedRow(streamId, gen);
    StreamReads from = reads;
    return row -> {
      if (!domain.has(row)) {
        return null;
      }
      if (inline) {
        // Selection is only half of it: a spike replaces a NUMBER, so a selected word is left
        // exactly as it was, and so is a 0 or anything at a factor of 1 — the printed value did
        // not move, so there is no outlier to label. `raw` is the value BEFORE the modifiers ran,
        // because once `missing=` has blanked a cell a word and a spiked number look alike.
        // And a cell `missing=` blanked has no spike left to label.
        String before = raw == null ? "" : nullToEmpty(raw.valueAt(row));
        return String.valueOf(
            raw != null
                && spike.of(row, before) != null
                && (blanked == null || !blanked.test(row, before)));
      }
      boolean[] spiked = new boolean[1];
      genValues(gen, Seekable.generator(seed, streamId, row), spiked, row, streamId, from);
      return String.valueOf(spiked[0]);
    };
  }

  /** What {@code anomaly=} made of a row's value, off the keyed draw; null when nothing. */
  private interface SpikedRow {
    String of(int row, String raw);
  }

  /** Whether {@code missing=} blanked a row whose generator made the given value. */
  private interface BlankedRow {
    boolean test(int row, String raw);
  }

  /** The spikes of a column built here: the one helper every road spikes by, so a label agrees. */
  private SpikedRow spikedRow(String streamId, Config.Gen gen) {
    Imperfections.Anomaly anomaly = Imperfections.parseAnomaly(gen.attrs());
    return (row, raw) ->
        anomaly != null
                && Seekable.uniforms(seed, streamId + "#anom", row, 1)[0] < anomaly.probability()
            ? Imperfections.spikeOf(raw, anomaly.factor())
            : null;
  }

  /**
   * The rows of a column built here that {@code missing=} blanks, off the same draws the column's
   * modifier makes. Null when the generator has no {@code missing=}.
   *
   * <p>{@code missing_when=} narrows WHICH rows can be blanked, and reads the value the blanking
   * pass would see — after the spike, exactly as the in-memory pass does.
   */
  private BlankedRow blankedRow(String streamId, Config.Gen gen) {
    Imperfections.Missing missing = Imperfections.parseMissing(gen.attrs());
    if (missing == null || missing.probability() <= 0) {
      return null;
    }
    SpikedRow spike = spikedRow(streamId, gen);
    StreamReads from = reads;
    return (row, raw) -> {
      String outlier = spike.of(row, raw);
      return missingEligible(missing, row, outlier == null ? raw : outlier, from)
          && Seekable.uniforms(seed, streamId + "#miss", row, 1)[0] < missing.probability();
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
   * One row's worth of an independently-drawn generator, the values and then the modifiers off
   * {@code prng} — see {@link MemoryEngine#oneRowValues}.
   *
   * @param streamId the stream {@code prng} came from: a pack generator seeds its body from it
   * @param from where the generator reads the columns beside it, for a distribution's parameter, a
   *     {@code missing_when=} or an address
   */
  private List<String> genValues(
      Config.Gen gen,
      Prng.Sfc32 prng,
      boolean[] flagsOut,
      int row,
      String streamId,
      StreamReads from) {
    return genValues(gen, prng, flagsOut, row, streamId, from, null);
  }

  /** The same, putting the date the value was printed from into {@code dates} when it is one. */
  private List<String> genValues(
      Config.Gen gen,
      Prng.Sfc32 prng,
      boolean[] flagsOut,
      int row,
      String streamId,
      StreamReads from,
      List<Long> dates) {
    // An http generator reads the run's session, which only this engine holds; it is made
    // current for the one call. Nothing else reads it, so nothing else pays for it.
    if ("http".equals(gen.type())) {
      HttpColumn.Session.Scope current = http.enter();
      try {
        return genValuesHere(gen, prng, flagsOut, row, streamId, from, dates);
      } finally {
        current.close();
      }
    }
    return genValuesHere(gen, prng, flagsOut, row, streamId, from, dates);
  }

  private List<String> genValuesHere(
      Config.Gen gen,
      Prng.Sfc32 prng,
      boolean[] flagsOut,
      int row,
      String streamId,
      StreamReads from,
      List<Long> dates) {
    return MemoryEngine.oneRowValues(
        gen, prng, packs, config, nowMillis, baseDir, from.siblings(),
        PerRow.Stream.oneRow(seed, streamId, row).withInstants(from::instantsOf), flagsOut, dates);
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
   * its number among the subset's rows, the index the in-memory engine reads the body at too, so
   * {@code _total} and {@code _last} inside the body describe the whole run on both. Returns null for the one shape still
   * left to memory: a body carrying its own {@code <valid>}, where rejecting a row and redrawing it
   * is a whole-column decision with no lazy form yet.
   */
  private Built wholeColumnPackBody(
      Config.Gen gen, String streamId, Domain domain, Modifier mod, Repeat.Spec repeat) {
    PackRedraw.Body body = PackRedraw.bodyOf(gen, lists());
    if (body == null || body.guard() != null) {
      return null;
    }
    String output = body.output();
    String inject = body.inject();
    StreamEngine inner =
        ofBody(
            new PackGenerator.Run(
                PackGenerator.bodyConfig(config, seed + "|" + streamId, inject, body.sequences()),
                packs,
                nowMillis,
                baseDir),
            again,
            walksChoices);
    IntFunction<String> cellAt = at -> Interpolate.apply(output, inject, inner.lookup(at));
    // With `repeat=` a cell of the body belongs to an ELEMENT: a row reads the slots its length
    // deal gave it.
    if (repeat != null) {
      Repeat.Deal deal = lengthsOver(domain, repeat, streamId);
      return laidOutRepeat(
          streamId,
          gen,
          repeat,
          mod,
          row -> {
            int p = domain.popIndexAt(row);
            if (p < 0) {
              return null;
            }
            Repeat.Slots slots = deal.at(p);
            int from = Math.toIntExact(slots.start());
            return IntStream.range(from, from + slots.keep()).mapToObj(cellAt).toList();
          });
    }
    // A body that prints one column and nothing else prints that column's date.
    String printed = Interpolate.soleReference(output, inject);
    return datedBuilt(
        mod,
        cellAt,
        printed == null ? null : inner.instants.get(printed),
        streamId,
        gen,
        domain);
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
    return packs.needsWholeColumn(address, locale, config.locale());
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
        && (gen.attrs().get("row") == null || Whitespace.trim(gen.attrs().get("row")).isEmpty())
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
          int r = domain.popIndexAt(row);
          return r < 0 ? null : elementsAt.apply(r);
        };
    return laidOutRepeat(streamId, gen, repeat, mod, rawsAt);
  }

  /**
   * A repeating column whose elements are laid out rather than drawn.
   *
   * <p>{@code rawsAt} answers with the elements a row was dealt, before any modifier touched them,
   * or null when the row is filtered out. Each takes the column's modifier, and its {@code
   * anomaly_flag} label off the same draws the in-memory engine reads: one label for the row could
   * not say which element spiked, and a blanked element has no spike left to label. A repeating
   * column holds a LIST ("a,b,c"), so parent="Name.value" has nothing coherent to match against and
   * it is not published as a parent.
   */
  private Built laidOutRepeat(
      String streamId,
      Config.Gen gen,
      Repeat.Spec repeat,
      Modifier mod,
      IntFunction<List<String>> rawsAt) {
    RepeatKeyed.Modifier modify =
        mod == null ? null : (row, value, k) -> nullToEmpty(mod.apply(row, value, k));
    Column column =
        row -> {
          List<String> raws = rawsAt.apply(row);
          return raws == null
              ? null
              : Repeat.join(RepeatKeyed.modified(raws, row, modify), repeat);
        };
    RepeatKeyed.ElementFlag flag = RepeatKeyed.elementFlag(gen.attrs(), repeat, seed, streamId);
    if (flag == null) {
      return new Built(column, null, null, null);
    }
    return new Built(
        column,
        null,
        Whitespace.trim(gen.attrs().get("anomaly_flag")),
        row -> {
          List<String> raws = rawsAt.apply(row);
          return raws == null ? null : RepeatKeyed.marks(raws, row, flag, repeat);
        });
  }

  /**
   * A LISTED column — a {@code text} list, a weighted or plain pack, a weighted or plain file —
   * dealt from a deck, with or without {@code repeat=}.
   *
   * <p>Without {@code repeat}, a row is dealt the card at its number in the domain, and the column
   * is published as a parent: the deck that deals its values also says which rows a {@code
   * parent=} child, a {@code <switch>} branch or an {@code if=} branch takes, and how many of them
   * stand above a row. With {@code repeat}, the row reads the value slots its length deal gave it — or, under {@code distinct}, chooses from the list off its own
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
    java.util.function.Supplier<Deck> deckAt =
        StreamDomain.deckOver(
            repeat == null ? domain : StreamDomain.dealtAs(domain, false),
            weights,
            seed,
            streamId,
            repeat == null ? joint : Map.of());

    if (repeat == null) {
      // The value a row was dealt, or null when the row is filtered out.
      Column raw =
          row -> {
            int r = domain.popIndexAt(row);
            return r < 0 ? null : values.get(deckAt.get().categoryAt(r));
          };
      // The anomaly_flag beside it is decided off the raw value and the same keyed draws the
      // modifier spent, as for every column built here — so a cell `missing=` blanked is never
      // labelled a spike, and a spiked one never left unlabelled.
      return new Built(
          wrap(mod, raw),
          new ParentCapable(deckAt, domain, values, mod == null),
          anomalyFlagName(gen.attrs()),
          anomalyFlagColumn(streamId, gen, domain, raw));
    }

    // The elements a row was dealt, before any modifier touched them, or null when the row is
    // filtered out.
    java.util.function.IntFunction<List<String>> rawsAt =
        row -> {
          int r = domain.popIndexAt(row);
          if (r < 0) {
            return null;
          }
          // `distinct`: one uniform per pick off the row's own `#dist` stream, budgeted at the
          // maximum length, so the row still resolves alone and the in-memory engine lands on the
          // same values.
          if (repeat.distinct()) {
            double[] draws = Seekable.uniforms(seed, streamId + "#dist", row, repeat.max());
            int[] at = {0};
            return Repeat.drawDistinct(
                values,
                RepeatKeyed.asDoubles(weights),
                repeatDeal.keepAt(r),
                () -> at[0] < draws.length ? draws[at[0]++] : 1.0,
                "the value list");
          }
          Repeat.Slots slots = repeatDeal.at(r);
          List<String> raws = new ArrayList<>(slots.keep());
          for (int k = 0; k < slots.keep(); k++) {
            raws.add(values.get(deckAt.get().categoryAt(slots.start() + k)));
          }
          return raws;
        };
    return laidOutRepeat(streamId, gen, repeat, mod, rawsAt);
  }

  // ── mix, switch, conditional ─────────────────────────────────────────────────────────────

  /**
   * {@code <mix>}: several ways to build one value, in stated proportions.
   *
   * <p>The same shape as a weighted text column — a case is dealt to the row from a deck at its
   * number in the domain — with one addition: each case gets a domain of its own, the rows dealt
   * that case numbered in file order. So a share inside a case is a share of its rows, a counter
   * counts them, and exact percentages nest to any depth.
   */
  private Built buildMix(String streamId, Config.Mix mix, Domain domain) {
    List<Config.Case> cases = mix.cases();
    String flagName = trimToNull(mix.flag());

    if (cases.isEmpty()) {
      Column empty = row -> domain.has(row) ? "" : null;
      Column flag = row -> domain.has(row) ? "false" : null;
      return new Built(empty, null, flagName, flagName == null ? null : flag);
    }

    long[] weights = Deck.percentWeights(mix.percent(), cases.size());
    int[] ownPart = new int[cases.size()];
    for (int c = 0; c < ownPart.length; c++) {
      ownPart[c] = c;
    }
    Partition dealt =
        StreamDomain.dealtPartition(
            StreamDomain.deckOver(domain, weights, seed, streamId, joint),
            domain,
            cases.size(),
            ownPart);

    List<CaseResolver> resolvers = new ArrayList<>();
    for (int c = 0; c < cases.size(); c++) {
      resolvers.add(caseResolver(cases.get(c), streamId + "#c" + c, dealt.domain(c)));
    }

    Column column =
        row -> {
          int c = dealt.partAt(row);
          return c < 0 ? null : resolvers.get(c).valueAt(row);
        };
    IntFunction<List<String>> elements =
        ListItems.mixHoldsList(mix)
            ? row -> {
              int c = dealt.partAt(row);
              return c < 0 ? List.of() : resolvers.get(c).itemsAt(row);
            }
            : null;
    IntFunction<Long> dates = datesOfPart(dealt, resolvers);
    IntFunction<Integer> caseAt =
        row -> {
          int c = dealt.partAt(row);
          return c < 0 ? null : c;
        };
    IntFunction<List<DealtParts.Dealt>> dealtTo =
        row -> {
          int c = dealt.partAt(row);
          if (c < 0) {
            return null;
          }
          List<DealtParts.Dealt> parts = new ArrayList<>();
          parts.add(new DealtParts.Dealt(c, ""));
          parts.addAll(resolvers.get(c).dealtAt(row));
          return parts;
        };
    if (flagName == null) {
      return new Built(column, null, null, null, elements, dates, caseAt, null, dealtTo);
    }
    // The label reads the SAME deal the value does, so the two cannot disagree on any row — that
    // is the point of a ground-truth column.
    return new Built(
        column,
        null,
        flagName,
        row -> {
          int c = dealt.partAt(row);
          return c < 0 ? null : String.valueOf(cases.get(c).anomaly());
        },
        elements,
        dates,
        caseAt,
        null,
        dealtTo);
  }

  /**
   * A case body assembled from its pieces — literal text, a generator, a nested mix or switch: the
   * value it gives a row, the elements in it, and the date it was printed from.
   */
  private interface CaseResolver {
    String valueAt(int row);

    List<String> itemsAt(int row);

    /** The date behind each row, or null when the case can never print one. */
    IntFunction<Long> dates();

    /** What each part of the cell was dealt. */
    List<DealtParts.Dealt> dealtAt(int row);
  }

  /**
   * The date behind each row of a column whose rows are divided among {@code cases}, or null when
   * none of them can print one.
   */
  private static IntFunction<Long> datesOfPart(Partition rows, List<CaseResolver> cases) {
    if (cases.stream().allMatch(c -> c.dates() == null)) {
      return null;
    }
    return row -> {
      int c = rows.partAt(row);
      IntFunction<Long> dates = c < 0 ? null : cases.get(c).dates();
      return dates == null ? null : dates.apply(row);
    };
  }

  private CaseResolver caseResolver(Config.Case caseSpec, String streamId, Domain domain) {
    StreamReads from = reads;
    List<Column> parts = new ArrayList<>();
    List<IntFunction<List<DealtParts.Dealt>>> dealtTo = new ArrayList<>();
    // The part that is the whole value, when one is: its elements are the case's.
    Built sole = null;
    for (int p = 0; p < caseSpec.parts().size(); p++) {
      Config.CasePart part = caseSpec.parts().get(p);
      if (part.text() != null) {
        // `${{Name}}` in a case body reads the row the case is on, through the same lookup the
        // output line uses — so the two engines answer one question the same way.
        String text = part.text();
        parts.add(row -> Interpolate.apply(text, config.inject(), lookup(row, from)));
        continue;
      }
      String partId = streamId + "#p" + p;
      Built built;
      if (part.gen() != null) {
        built = buildGen(partId, part.gen(), domain);
      } else if (part.mix() != null) {
        // A nested mix contributes its value only; `flag=` is a top-level idea.
        built = buildMix(partId, part.mix(), domain);
      } else {
        built = nestedSwitch(partId, part.switchSpec(), domain);
      }
      parts.add(built.column());
      dealtTo.add(part.gen() != null ? built::genDealtAt : built.dealtAt());
      if (ListItems.isSolePart(caseSpec, part)) {
        sole = built;
      }
    }
    Built whole = sole;
    return new CaseResolver() {
      @Override
      public String valueAt(int row) {
        StringBuilder out = new StringBuilder();
        for (Column part : parts) {
          out.append(nullToEmpty(part.valueAt(row)));
        }
        return out.toString();
      }

      @Override
      public List<String> itemsAt(int row) {
        return whole != null ? whole.elementsAt(row) : ListItems.ofCell(valueAt(row), null);
      }

      @Override
      public IntFunction<Long> dates() {
        return whole == null ? null : whole.dates();
      }

      @Override
      public List<DealtParts.Dealt> dealtAt(int row) {
        List<DealtParts.Dealt> all = new ArrayList<>();
        for (IntFunction<List<DealtParts.Dealt>> at : dealtTo) {
          List<DealtParts.Dealt> part = at.apply(row);
          if (part != null) {
            all.addAll(part);
          }
        }
        return all;
      }
    };
  }

  /**
   * {@code if=} branches: the first whose condition holds — or the one with no condition — gives
   * the row its value, and none matching leaves it empty. Each branch draws over the rows it takes.
   */
  private void buildConditional(Config.SequenceSpec spec) {
    StreamReads from = reads;
    // `parent=` is asked first, as MemoryEngine#conditional asks it: a question about the row, put
    // to the lazy registry. Outside the parent's rows no branch fires, and the flags and the
    // constant fields are empty too.
    java.util.function.IntPredicate keeps = DrawnValues.rowFilter(spec, reads);
    StreamPartitions.Conditional rows =
        new StreamPartitions.Conditional(
            spec.branches(),
            keeps,
            (expression, row) -> condition(expression, row, from),
            columns,
            parents,
            count,
            uniqMember(spec.name()));
    List<Built> branches = new ArrayList<>();
    List<String> flagNames = new ArrayList<>();
    List<Column> flagColumns = new ArrayList<>();
    for (int b = 0; b < spec.branches().size(); b++) {
      Built made =
          buildGen(
              spec.name() + "#if" + b, spec.branches().get(b).gen(), rows.domainOfBranch(b));
      branches.add(made);
      flagNames.add(made.flagName());
      flagColumns.add(made.flag());
    }
    columns.put(
        spec.name(),
        row -> {
          int winner = rows.winnerAt(row);
          return winner < 0 ? null : branches.get(winner).column().valueAt(row);
        });
    // The branch a row took says whether the row holds a list, and what joins it.
    if (ListItems.branchesHoldList(spec.branches())) {
      items.put(
          spec.name(),
          row -> {
            int winner = rows.winnerAt(row);
            return winner < 0 ? List.of() : branches.get(winner).elementsAt(row);
          });
    }
    // And which date the row was printed from.
    if (branches.stream().anyMatch(branch -> branch.dates() != null)) {
      instants.put(
          spec.name(),
          row -> {
            int winner = rows.winnerAt(row);
            IntFunction<Long> dates = winner < 0 ? null : branches.get(winner).dates();
            return dates == null ? null : dates.apply(row);
          });
    }
    // And what a deck chose for it there.
    picks.put(
        spec.name(),
        row -> {
          int winner = rows.winnerAt(row);
          IntFunction<Integer> pickAt = winner < 0 ? null : branches.get(winner).pickAt();
          return pickAt == null ? null : pickAt.apply(row);
        });
    if (branches.stream().anyMatch(branch -> branch.heldAt() != null)) {
      held.put(
          spec.name(),
          row -> {
            int winner = rows.winnerAt(row);
            IntFunction<List<Config.HeldElement>> heldAt =
                winner < 0 ? null : branches.get(winner).heldAt();
            return heldAt == null ? null : heldAt.apply(row);
          });
    }

    // A branch carrying anomaly_flag="NAME" mints the companion ground-truth column. It
    // answers over the SAME conditions: the row's flag comes from whichever branch produced
    // the row's value. A branch that did not declare this name answers "false" — not empty —
    // because the row IS covered and "no outlier" is the truth about it; a row no branch
    // matched gets null, masking the flag exactly like the value.
    List<String> declared = new ArrayList<>();
    for (String name : flagNames) {
      if (name != null && !Whitespace.trim(name).isEmpty() && !declared.contains(Whitespace.trim(name))) {
        declared.add(Whitespace.trim(name));
      }
    }
    for (String flagName : declared) {
      columns.put(
          flagName,
          row -> {
            int winner = rows.winnerAt(row);
            if (winner < 0) {
              return null;
            }
            Column flag = flagColumns.get(winner);
            if (flag == null || !flagName.equals(Whitespace.trim(String.valueOf(flagNames.get(winner))))) {
              return "false";
            }
            String value = flag.valueAt(row);
            return value == null ? "false" : value;
          });
    }

    // A constant field is the same on every row, whichever branch fired or none, exactly as
    // MemoryEngine#conditional fills it — and empty outside the parent's rows.
    if (spec.constants() != null) {
      for (Config.Constant constant : spec.constants()) {
        String text = constant.text();
        columns.put(
            spec.name() + "." + constant.name(),
            row -> keeps == null || keeps.test(row) ? text : null);
      }
    }
  }

  /**
   * A {@code <switch>} written inside a {@code <case>}: each branch over the rows of the case that
   * chose it.
   */
  private Built nestedSwitch(String streamId, Config.Switch sw, Domain domain) {
    SwitchBranches branches = new SwitchBranches(sw);
    StreamReads from = reads;
    Partition rows =
        StreamPartitions.ofNestedSwitch(branches, row -> from.valueAt(sw.on(), row), domain, count);
    return switched(sw, branches, streamId, rows);
  }

  /**
   * A {@code <switch>} sequence: the FIRST entry whose keys hold the subject's value gives the row
   * its value; no match falls to {@code <default>}, else the row is empty.
   *
   * <p>Each branch draws over THE ROWS THAT CHOSE IT, not over the whole run. Drawn over the run, a
   * {@code <mix percent="20,80">} inside {@code <case is="Male">} handed its 20% out over all the
   * rows, and the ones that landed on female rows were lost.
   */
  private void buildSwitch(Config.SequenceSpec spec) {
    Config.Switch sw = spec.switchSpec();
    SwitchBranches branches = new SwitchBranches(sw);
    StreamReads from = reads;
    Partition rows =
        StreamPartitions.ofSwitch(
            branches,
            parents.get(sw.on()),
            row -> from.valueAt(sw.on(), row),
            count,
            uniqMember(spec.name()));
    put(spec.name(), switched(sw, branches, spec.name(), rows));
  }

  /** One resolver per branch, each over its own rows, read by the branch a row takes. */
  private Built switched(
      Config.Switch sw, SwitchBranches branches, String streamId, Partition rows) {
    List<CaseResolver> resolvers = new ArrayList<>();
    for (int k = 0; k < branches.all().size(); k++) {
      SwitchBranches.Branch branch = branches.all().get(k);
      resolvers.add(caseResolver(branch.body(), streamId + branch.id(), rows.domain(k)));
    }
    Column column =
        row -> {
          int k = rows.partAt(row);
          return k < 0 ? null : resolvers.get(k).valueAt(row);
        };
    IntFunction<List<String>> elements =
        ListItems.switchHoldsList(sw)
            ? row -> {
              int k = rows.partAt(row);
              return k < 0 ? List.of() : resolvers.get(k).itemsAt(row);
            }
            : null;
    return new Built(column, null, null, null, elements, datesOfPart(rows, resolvers))
        .dealtBy(
            row -> {
              int k = rows.partAt(row);
              return k < 0 ? null : resolvers.get(k).dealtAt(row);
            });
  }

  // ── distinct ─────────────────────────────────────────────────────────────────────────────

  /**
   * {@code <distinct>}: fields of one record that must not repeat each other.
   *
   * <p>Two independent draws from the same pool collide about as often as chance says they
   * should, which reads as a bug in a record where a person cannot be their own manager. Fields
   * dealt from decks were dealt together already ({@link DistinctShares}). A row that still repeats
   * a value is settled by {@link DistinctRepair#settleRow}, which needs nothing but the row, and
   * every implementation redraws in the same order on the same streams.
   */
  private void applyDistinct(Config.SequenceSpec spec, Map<String, Column> fields) {
    if (spec.distinctGroups() == null) {
      return;
    }
    Map<String, Config.Gen> genByField = new LinkedHashMap<>();
    for (Config.Field field : spec.fields()) {
      genByField.put(field.name(), field.gen());
    }
    for (List<String> group : spec.distinctGroups()) {
      List<String> present =
          group.stream()
              .filter(field -> fields.containsKey(field) && genByField.containsKey(field))
              .toList();
      if (present.size() >= 2) {
        settleFields(spec.name(), present, fields, genByField);
      }
    }
  }

  /** What the rows of a column were dealt before anything in them was drawn. */
  private DistinctShares.DealtRows dealtRowsOf(String name) {
    return new DistinctShares.DealtRows(
        picks.getOrDefault(name, row -> null), held.get(name));
  }

  /** The fields of one {@code <distinct>}, each read through the row the group settled. */
  private void settleFields(
      String sequence,
      List<String> group,
      Map<String, Column> fields,
      Map<String, Config.Gen> genByField) {
    List<DistinctMember> cells = new ArrayList<>();
    for (String fieldName : group) {
      Config.Gen gen = genByField.get(fieldName);
      String id = sequence + "." + fieldName;
      DistinctRepair.Firmness firmness = DistinctShares.firmnessOf(gen, lists());
      Predicate<String> missed = DistinctRepair.missingTextOf(List.of(gen));
      DistinctShares.DealtRows dealtRows = dealtRowsOf(id);
      cells.add(
          (value, row) ->
              new DistinctRepair.RowCell<>(
                  nullToEmpty(value),
                  firmness,
                  missed,
                  dealtRows.any(row)
                      ? DistinctRepair.Keep.PICK
                      : DistinctRepair.Keep.NOTHING,
                  (attempt, keep) -> {
                    String key = id + "#d" + attempt;
                    Config.Gen kept =
                        keep == DistinctRepair.Keep.NOTHING
                            ? gen
                            : DistinctShares.keeping(gen, dealtRows.at(row));
                    List<Long> date = new ArrayList<>(1);
                    String drawn =
                        first(
                            genValues(
                                kept, Seekable.generator(seed, key, row), null, row, key, live,
                                date));
                    return new SettledCells.Drawn(drawn, null, Instants.only(date));
                  },
                  attempts ->
                      new IllegalStateException(
                          "stream mode: <distinct> in sequence \""
                              + sequence
                              + "\": could not find a value for field \""
                              + fieldName
                              + "\" different from the others after "
                              + attempts
                              + " attempts — its source likely has too few distinct"
                              + " values.")));
    }
    RowRepair repair = RowRepair.of(group, group.stream().map(fields::get).toList(), cells);

    for (String fieldName : group) {
      String path = sequence + "." + fieldName;
      put(
          path,
          drawnBy(genByField.get(fieldName), repair.over(fieldName, fields.get(fieldName)))
              .datedBy(
                  instants.get(path) == null
                      ? null
                      : SettledCells.instantsOf(
                          instants.get(path),
                          row ->
                              SettledCells.Became.drawn(
                                  repair.at(row).redrawn().get(fieldName)))));
    }
  }

  /** One member of a {@code <distinct>}: its cell on a row that holds {@code value}. */
  private interface DistinctMember {
    DistinctRepair.RowCell<SettledCells.Drawn> cellOf(String value, int row);
  }

  /**
   * What one row's repair drew again, kept for as long as that row is the one being asked about:
   * the members of a row are read one after another, and the row is settled once.
   */
  private static final class RowRepair {

    /**
     * One row's answer, kept whole so a reader never sees one row's number beside another's values.
     *
     * @param redrawn each value the repair drew again, by member
     */
    record Repaired(int row, Map<String, SettledCells.Drawn> redrawn) {}

    private final IntFunction<Map<String, SettledCells.Drawn>> compute;
    private volatile Repaired last = new Repaired(-1, Map.of());

    private RowRepair(IntFunction<Map<String, SettledCells.Drawn>> compute) {
      this.compute = compute;
    }

    /** The repair of the rows of a group: {@code base} is what each member drew. */
    static RowRepair of(List<String> names, List<Column> base, List<DistinctMember> members) {
      return new RowRepair(
          row -> {
            // Null on a row the member's parent filtered out: nothing to settle there.
            List<String> values = new ArrayList<>(base.size());
            base.forEach(column -> values.add(column.valueAt(row)));
            if (!DistinctRepair.repeatsOnRow(values)) {
              return Map.of();
            }
            List<DistinctRepair.RowCell<SettledCells.Drawn>> cells = new ArrayList<>();
            for (int m = 0; m < members.size(); m++) {
              cells.add(members.get(m).cellOf(values.get(m), row));
            }
            List<SettledCells.Drawn> drawn = DistinctRepair.settleRow(cells);
            Map<String, SettledCells.Drawn> redrawn = new HashMap<>();
            for (int m = 0; m < names.size(); m++) {
              if (drawn.get(m) != null) {
                redrawn.put(names.get(m), drawn.get(m));
              }
            }
            return redrawn;
          });
    }

    /** The column of {@code member} as the repair leaves it. */
    Column over(String member, Column drawn) {
      return row -> {
        SettledCells.Drawn again = at(row).redrawn().get(member);
        return again == null ? drawn.valueAt(row) : again.value();
      };
    }

    Repaired at(int row) {
      Repaired seen = last;
      if (seen.row() != row) {
        seen = new Repaired(row, compute.apply(row));
        last = seen;
      }
      return seen;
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
    if (Composed.uniqFields(spec).isEmpty()) {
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
    for (Config.Field field : Composed.uniqFields(spec)) {
      Config.Gen gen = field.gen();
      if (!"text".equals(gen.type())) {
        throw unsupported(
            "uniq field \"" + field.name() + "\" of type \"" + gen.type() + "\" (only text lists)",
            spec.name());
      }
      if ("sequential".equals(gen.attr("order", ""))) {
        throw unsupported(
            "uniq field \"" + field.name() + "\" with order=\"sequential\"", spec.name());
      }
      List<String> values =
          new ArrayList<>(new LinkedHashSet<>(MemoryEngine.splitText(gen.attrs().getOrDefault("value", ""))));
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
            fields, count, seed, "\"" + spec.name() + "\"", onProgress);
    for (Map.Entry<String, ExactUniq.Resolver> entry : built.entrySet()) {
      ExactUniq.Resolver resolver = entry.getValue();
      columns.put(entry.getKey(), resolver::valueAt);
    }
    if (!spec.isComposed()) {
      return;
    }
    // Constants and literals beside the fields say the same on every row, whatever moved.
    StringBuilder literals = new StringBuilder();
    for (Config.Item item : spec.items()) {
      if (item.constantName() != null) {
        String constant = nullToEmpty(item.text());
        columns.put(spec.name() + "." + item.constantName(), row -> constant);
      } else if (item.text() != null) {
        literals.append(item.text());
      }
    }
    if (Composed.composesOwnValue(spec.items())) {
      String own = literals.toString();
      columns.put(spec.name(), row -> own);
    }
  }

  // ── writing ──────────────────────────────────────────────────────────────────────────────

  private void write(Appendable out, int from, int to) {
    Config.Fixtures fx = config.fixtures();
    Map<String, Integer> eachInfo = Each.lists(config);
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
        Assertions.checkRow(config, this::valueAt, this::itemsAt, columns::containsKey, row);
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
        emit(out, fx.after(), Math.max(count - 1, 0), eachInfo);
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

  private void emit(
      Appendable out, List<Config.Line> lines, int row, Map<String, Integer> eachInfo)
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
      Config.Line line, int row, Map<String, Integer> eachInfo) {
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

  /** The columns on a row, for a {@code <compute>}: empty text where one has nothing. */
  Compute.Fields fieldsOf(int row) {
    return name -> columns.containsKey(name) ? nullToEmpty(valueAt(name, row)) : null;
  }

  Interpolate.Lookup lookup(int row) {
    return lookup(row, live);
  }

  private static Interpolate.Lookup lookup(int row, StreamReads from) {
    return new Interpolate.Lookup() {
      @Override
      public boolean has(String name) {
        return from.has(name);
      }

      @Override
      public String value(String name) {
        return nullToEmpty(from.valueAt(name, row));
      }

      @Override
      public List<String> items(String name) {
        return from.itemsAt(name, row);
      }
    };
  }

  private boolean condition(String expression, int row) {
    return condition(expression, row, live);
  }

  private static boolean condition(String expression, int row, StreamReads from) {
    return io.github.nickliapin.tdc.expr.Evaluate.asCondition(
        expression,
        new io.github.nickliapin.tdc.expr.Evaluate.Scope() {
          @Override
          public boolean has(String name) {
            return from.has(name);
          }

          @Override
          public String value(String name) {
            return nullToEmpty(from.valueAt(name, row));
          }

          @Override
          public List<String> list(String name) {
            return from.itemsAt(name, row);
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
    StreamReads from = reads;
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
          && missingEligible(missing, row, out, from)
          && Seekable.uniforms(seed, streamId + "#miss", row, elementDraws)[element]
              < missing.probability()) {
        out = missing.token();
      }
      return Transforms.formatCell(mask, caseName, out);
    };
  }

  /**
   * Is this row eligible to go missing? {@code true} when there is no {@code missing_when=}.
   *
   * <p>Handed to the in-memory engine's own test with {@code from}, this engine's lazy columns, as
   * the reader, so the two cannot drift apart.
   */
  private static boolean missingEligible(
      Imperfections.Missing missing, int row, String value, StreamReads from) {
    return MemoryEngine.missingRowEligible(missing.when(), from.siblings(), row, value);
  }

  private static Column wrap(Modifier mod, Column column) {
    return mod == null ? column : row -> mod.apply(row, column.valueAt(row), 0);
  }

  // ── small helpers ────────────────────────────────────────────────────────────────────────

  private String localeOf(Map<String, String> attrs) {
    return attrs.getOrDefault("local", config.locale());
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
    if (raw == null || Whitespace.trim(raw).isEmpty()) {
      return fallback;
    }
    return Long.parseLong(Whitespace.trim(raw));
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
    String trimmed = Whitespace.trim(value);
    return trimmed.isEmpty() ? null : trimmed;
  }
}
