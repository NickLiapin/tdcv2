package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.generators.HttpColumn;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.output.AtomicFile;
import io.github.nickliapin.tdc.packs.DataPacks;
import io.github.nickliapin.tdc.sequence.Composed;
import java.io.BufferedOutputStream;
import java.io.IOException;
import java.io.OutputStream;
import java.io.UncheckedIOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.concurrent.BlockingQueue;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.LinkedBlockingQueue;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicLongArray;
import java.util.function.Supplier;

/**
 * One run split across threads.
 *
 * <p>A TDC run is the easy case for this. The streaming engine keys every draw by {@code
 * seed|stream|index}, so row nine million is a function of its own number and needs to know nothing
 * about row eight million. A block of rows can therefore be computed with no coordination at all —
 * which is the entire reason the seekable generator exists.
 *
 * <p>The run is cut into small blocks dealt in turn to the workers: worker k renders blocks k, k +
 * N, k + 2N, … and hands each one over, and the thread that started the run writes them to the
 * destination IN ORDER as they arrive. Each worker builds its engine once and renders every one of
 * its blocks from it. That the blocks join into exactly the bytes one thread would have written is
 * a property of {@link StreamEngine#renderRows}, not of luck: the opening and closing fixtures
 * belong to the blocks that hold the first and last row, and the between-blocks delimiter is keyed
 * to the global row number.
 *
 * <p>Nothing goes to disk. The first block is written while the others are still being made, and a
 * worker never runs more than a few blocks ahead of the writer, so a run of any size holds a few
 * megabytes and its output can go straight into a pipe. It used to be N contiguous ranges, each
 * rendered to a temp file and copied out at the end: the whole output on disk twice, nothing
 * written until the last worker had finished, and the files left behind when the run was killed.
 *
 * <p>Each worker also gets its OWN {@link DataPacks}. Packs cache what they load in a plain map,
 * and a map being filled from several threads at once is a data race — one that would show up as a
 * corrupted value in one row of a hundred million, which is the worst kind of bug to go looking
 * for. Loading a pack twice is cheap; finding that bug is not.
 *
 * <p>Only the streaming engine qualifies. The in-memory engine holds the whole run anyway, so
 * splitting it would multiply the memory rather than the throughput, and the exact engine carries
 * state across rows that a block cannot reconstruct. Both fall back to one thread, which is a
 * slower answer and never a wrong one.
 */
public final class Parallel {

  /**
   * The bounded repair cannot arrange this run: only the whole table in memory can.
   *
   * <p>Thrown instead of splitting, so the caller can render single-threaded — ONCE — through
   * the same door {@code writeFile(target, 1)} uses. Splitting anyway would take the in-memory
   * fallback once per worker: measured on a 2,000,000-row run, twelve whole tables at once.
   */
  public static final class NeedsWholeTable extends RuntimeException {
    NeedsWholeTable(Throwable cause) {
      super(cause.getMessage(), cause);
    }
  }

  /**
   * Below this, a thread costs more to start than its rows cost to generate.
   *
   * <p>Threads are cheaper than the processes Python needs, but a worker still parses the config
   * and loads its packs before it renders anything.
   */
  public static final int MIN_ROWS = 100_000;

  /**
   * One thread for this many rows, until every spare core has one.
   *
   * <p>Each thread builds its own engine and loads its own packs, and in a run of half a second
   * the JVM is still compiling the code they all share. Measured on twelve cores, 100,000 rows of
   * five fields: 0.65 s on one thread, 0.53 s on four, 0.66 s on eleven.
   */
  static final int ROWS_PER_WORKER = 25_000;

  private Parallel() {}

  /** One worker per core bar one, so the machine stays usable while a run is going. */
  public static int defaultWorkers() {
    return Math.max(1, Runtime.getRuntime().availableProcessors() - 1);
  }

  /**
   * How many workers to actually use.
   *
   * <p>Safe to decide from the hardware because the worker count NEVER changes the output — unlike
   * the engine, which has to be chosen from the config.
   */
  public static int resolveWorkers(Integer explicit, boolean canSplit, int count) {
    return resolveWorkers(explicit, canSplit, count, defaultWorkers());
  }

  static int resolveWorkers(Integer explicit, boolean canSplit, int count, int spare) {
    if (explicit != null) {
      return canSplit ? Math.max(1, explicit) : 1;
    }
    if (!canSplit || count < MIN_ROWS) {
      return 1;
    }
    return Math.min(spare, count / ROWS_PER_WORKER);
  }

  /** Whether this run can be split at all — see {@link #blockReason}. */
  public static boolean canSplit(Config config, DataPacks packs) {
    return blockReason(config, packs) == null;
  }

  /**
   * Why this run cannot be split, in the words the command line prints, or {@code null} when it
   * can.
   *
   * <p>Engine 1 holds the whole run and has nothing to split. Everything else resolves a row
   * from its own number — that is what the seekable generator buys — EXCEPT {@code uniq="true"}
   * on a sequence, which rearranges the generators inside one compound column: a worker
   * resolving a row on its own cannot reproduce that. A counter asks for no arrangement, so it
   * splits like any other column. A web service is the other exception: only a worker that sees
   * every answer can tell a repeat, and see {@link HttpGroups}.
   *
   * <p>An env-level {@code <uniq>} group is not in that class and used to be excluded anyway,
   * because this asked for engine 2 and every uniq routes to engine 3. It splits now: the
   * coordinator works the arrangement out once and hands it to the workers.
   */
  public static String blockReason(Config config, DataPacks packs) {
    if (EngineRouter.resolve(config, packs) == 1) {
      return "--jobs needs an engine that resolves each row on its own; this config uses the "
          + "in-memory engine";
    }
    for (Config.SequenceSpec spec : config.sequences()) {
      if (Composed.uniqNeedsColumn(spec)) {
        return "--jobs can't split this config: the config has uniq=\"true\" on a sequence, which "
            + "rearranges the generators inside one compound column — a worker resolving a row on "
            + "its own cannot reproduce that";
      }
    }
    for (Config.SequenceSpec spec : config.sequences()) {
      if (spec.uniq() && spec.gen() != null && "http".equals(spec.gen().type())) {
        return "--jobs can't split this config: the config has uniq=\"true\" on a type=\"http\" "
            + "sequence, and only a thread that sees every answer of the service can tell a repeat";
      }
    }
    if (HttpGroups.countsRowsBesideHttp(config.sequences())) {
      return "--jobs can't split this config: the config asks a web service and picks rows by "
          + "something other than a plain list, so a worker would ask the service again for every "
          + "row above its own";
    }
    // An `each=` assertion used to be excluded here: its message names the FIRST failing row, and
    // workers raced to report theirs. It splits now, because the run reports the failure of the
    // earliest BLOCK that failed, which is the row one thread stops on — see claimFailure.
    return null;
  }

  /**
   * Thrown inside a worker that stopped because an earlier block already failed.
   *
   * <p>Never the run's answer: the block that superseded it comes before it, and the coordinator
   * writes the blocks in order and stops at the first one that failed.
   */
  static final class SupersededByEarlierBlock extends RuntimeException {
    private static final long serialVersionUID = 1L;

    SupersededByEarlierBlock() {
      super("stopped: an earlier block already failed", null, false, false);
    }
  }

  /**
   * Record that block {@code index} failed, unless an earlier one already has.
   *
   * <p>A worker renders its blocks in order and every block's rows in order, so the first row that
   * fails in the whole file is the first failure of the EARLIEST block that has one. {@code flag}
   * holds the index of the earliest block known to have failed (the number of blocks while none
   * has): a worker lowers it the moment it fails, so the others see it without a message having to
   * travel. A compare-and-set loop, because two workers may fail at once and the lower index must
   * win whichever writes last.
   */
  static void claimFailure(AtomicInteger flag, int index) {
    int current = flag.get();
    while (index < current) {
      if (flag.compareAndSet(current, index)) {
        return;
      }
      current = flag.get();
    }
  }

  /**
   * Whether a block before {@code index} has failed, so block {@code index} can no longer matter.
   *
   * <p>A block AFTER the failing one can never reach the output, so its worker stops: a run whose
   * third row breaks the claim should not keep eleven threads busy rendering the rest of the file
   * for nobody. A block BEFORE it must finish — it may still fail itself, earlier in the file.
   */
  static boolean supersededAt(AtomicInteger flag, int index) {
    return flag.get() < index;
  }

  /**
   * The most rows one block of a split run holds.
   *
   * <p>A worker renders a block, hands it over, and the coordinator writes blocks in order as they
   * come. Small enough that a few blocks per worker in flight stay a few megabytes even for long
   * records (an HL7 message is about 3 KB a row), large enough that handing one over costs nothing
   * next to rendering it.
   */
  public static final int STREAM_BLOCK_ROWS = 1_000;

  /**
   * How many blocks each worker gets, at least, when the run is small enough that full-size blocks
   * would leave some workers with one or none.
   */
  private static final int BLOCKS_PER_JOB = 8;

  /** How a split run is cut: blocks of {@code size} rows, {@code blocks} of them. */
  public record BlockPlan(int size, int blocks) {}

  /**
   * Cut {@code [0, count)} into blocks for {@code jobs} workers.
   *
   * <p>The block size is never above {@link #STREAM_BLOCK_ROWS}, and smaller on a short run so that
   * every worker still gets several blocks — which is also what lets a test of a few hundred rows
   * reach the seams a run of millions has. With {@code align} above 1 the size is a whole number of
   * {@code align} rows, so every seam falls on a batch boundary and no http batch is fetched by two
   * workers. The rule is pinned in {@code fixtures/cross-language/block-plan.json}: the cut decides
   * nothing about the bytes, but it decides how much a run holds while it waits for a slow block.
   */
  public static BlockPlan planBlocks(int count, int jobs, int align) {
    long unit = Math.max(1, align);
    long rows = Math.max(0, count);
    long perJob = (long) Math.max(1, jobs) * BLOCKS_PER_JOB;
    long wanted = Math.min(STREAM_BLOCK_ROWS, Math.max(1, ceilDiv(rows, perJob)));
    long size = ceilDiv(wanted, unit) * unit;
    return new BlockPlan((int) size, (int) Math.max(1, ceilDiv(rows, size)));
  }

  /** Rows {@code [start, end)} of block {@code b}. */
  public static int[] blockSpan(BlockPlan plan, int count, int b) {
    long size = plan.size();
    return new int[] {(int) Math.min(count, b * size), (int) Math.min(count, (b + 1) * size)};
  }

  /** {@code ceil(a / b)} for a non-negative {@code a} and a positive {@code b}. */
  private static long ceilDiv(long a, long b) {
    return (a + b - 1) / b;
  }

  /**
   * Contiguous, balanced ranges covering {@code [0, count)}; the first few get one extra row.
   *
   * <p>How a split run used to be cut, one range per worker. A run is cut into blocks now (see
   * {@link #planBlocks}); this stays for callers that want whole ranges.
   */
  public static List<int[]> shards(int count, int workers) {
    return shards(count, workers, 1);
  }

  /**
   * The same, with every seam on a multiple of {@code align} (the last range ends at {@code
   * count}), balanced in whole units of {@code align} rows. An http column cut into batches of
   * that size then has no batch shared by two workers, so the service is asked for each once.
   */
  public static List<int[]> shards(int count, int workers, int align) {
    long unit = Math.max(1, align);
    long units = (count + unit - 1) / unit;
    int n = (int) Math.max(1, Math.min(workers, Math.max(1, units)));
    long base = units / n;
    long remainder = units % n;
    List<int[]> out = new ArrayList<>(n);
    int start = 0;
    for (int i = 0; i < n; i++) {
      int end = (int) Math.min(count, (start / unit + base + (i < remainder ? 1 : 0)) * unit);
      out.add(new int[] {start, end});
      start = end;
    }
    return out;
  }

  /**
   * How many blocks per worker may be finished and waiting for their turn. Enough that a worker
   * whose block came out slow does not stall the others; few enough that what waits stays small.
   */
  private static final int BLOCKS_AHEAD_PER_JOB = 4;

  /**
   * Render the whole run into {@code target} using {@code workers} threads.
   *
   * @param packsFor builds a fresh {@link DataPacks} for a worker — see the note about caches above
   */
  public static void writeFile(
      Config config,
      Supplier<DataPacks> packsFor,
      long nowMillis,
      Path baseDir,
      Path target,
      int workers,
      int count) {
    writeFile(config, packsFor, nowMillis, baseDir, target, workers, count, null);
  }

  /**
   * The same, reporting the WHOLE file's progress as the workers advance.
   *
   * <p>Every worker reports the rows of its own blocks; this adds them up, so a watcher sees one
   * run rather than N. Without it a parallel run said nothing until the moment it ended — and above
   * a hundred thousand rows the command line chooses parallel by itself, which made silence the
   * ordinary case rather than the rare one.
   */
  public static void writeFile(
      Config config,
      Supplier<DataPacks> packsFor,
      long nowMillis,
      Path baseDir,
      Path target,
      int workers,
      int count,
      Progress onProgress) {
    writeFile(config, packsFor, nowMillis, baseDir, target, workers, count, onProgress, false);
  }

  /**
   * The same, told which engine the config asks for.
   *
   * <p>Engine 3 — {@code exactUniq} — is the one a {@code <uniq>} group needs, and it brings
   * the analysis with it. That is worked out here, once, and handed to every worker; eleven of
   * them each repeating it would make splitting the file slower than not splitting it.
   */
  public static void writeFile(
      Config config,
      Supplier<DataPacks> packsFor,
      long nowMillis,
      Path baseDir,
      Path target,
      int workers,
      int count,
      Progress onProgress,
      boolean exactUniq) {
    writeFile(
        config, packsFor, nowMillis, baseDir, target, workers, count, onProgress, exactUniq, false,
        null);
  }

  /**
   * The same, told whether the caller NAMED the engine.
   *
   * <p>Naming an engine is a promise about refusals: a uniq too tight for engine 3's bounded
   * repair must refuse under {@code --engine 3} exactly as it does single-threaded. The plan
   * below is the parallel run's registry build — the place that refusal fires — and it used to
   * surface the raw streaming message here, advice about a {@code mode="stream"} nobody wrote.
   */
  public static void writeFile(
      Config config,
      Supplier<DataPacks> packsFor,
      long nowMillis,
      Path baseDir,
      Path target,
      int workers,
      int count,
      Progress onProgress,
      boolean exactUniq,
      boolean named) {
    writeFile(
        config, packsFor, nowMillis, baseDir, target, workers, count, onProgress, exactUniq, named,
        null);
  }

  /**
   * The same, with an arrangement handed in rather than worked out here.
   *
   * <p>{@code null} — the ordinary case — means "work it out", which is what the coordinator does
   * before it starts anybody. Handing one in is for a caller that already has it, and for the test
   * that proves the workers actually OBEY it: told something false, the run has to come out
   * different, or the arrangement was never used.
   *
   * <p>Beside the destination and moved over it only once every block is in (see {@link
   * AtomicFile}): a run that fails leaves the previous file exactly as it was.
   */
  static void writeFile(
      Config config,
      Supplier<DataPacks> packsFor,
      long nowMillis,
      Path baseDir,
      Path target,
      int workers,
      int count,
      Progress onProgress,
      boolean exactUniq,
      boolean named,
      Map<String, Map<Integer, List<String>>> given) {
    try (AtomicFile file = AtomicFile.open(target)) {
      write(
          config, packsFor, nowMillis, baseDir, file.stream(), workers, count, onProgress,
          exactUniq, named, given);
      file.commit();
    } catch (IOException e) {
      throw new UncheckedIOException("cannot write " + target, e);
    }
  }

  /**
   * Render the whole run to {@code destination} as UTF-8, using {@code workers} threads.
   *
   * <p>The blocks are written in order as they are finished, so a reader at the other end of a pipe
   * has the first records while the rest are still being made. {@code destination} is flushed when
   * the run ends, and also when a row fails: the whole rows before it are with the reader by the
   * time the error reaches the caller, exactly as when one thread writes the run. The caller keeps
   * {@code destination} and closes it.
   *
   * @param exactUniq whether the config runs on engine 3 — see {@link #writeFile(Config, Supplier,
   *     long, Path, Path, int, int, Progress, boolean)}
   * @param named whether the caller NAMED that engine — see {@link #writeFile(Config, Supplier,
   *     long, Path, Path, int, int, Progress, boolean, boolean)}
   * @throws NeedsWholeTable before anything is written, when only one thread can render the run
   */
  public static void write(
      Config config,
      Supplier<DataPacks> packsFor,
      long nowMillis,
      Path baseDir,
      OutputStream destination,
      int workers,
      int count,
      Progress onProgress,
      boolean exactUniq,
      boolean named) {
    write(
        config, packsFor, nowMillis, baseDir, destination, workers, count, onProgress, exactUniq,
        named, null);
  }

  static void write(
      Config config,
      Supplier<DataPacks> packsFor,
      long nowMillis,
      Path baseDir,
      OutputStream destination,
      int workers,
      int count,
      Progress onProgress,
      boolean exactUniq,
      boolean named,
      Map<String, Map<Integer, List<String>>> given) {
    // Is the config even possible, before the arrangement is worked out? The check counts what
    // each member can produce from its spec, no row generated, and it is the first thing a single
    // thread asks too. Left until after the analysis, a group of ten by ten values over a billion
    // rows hashed every one of them for an answer that could never exist.
    MemoryEngine.checkEnvUniqCapacity(config, count);
    // Worked out ONCE, before a single worker exists. Empty for the configs that have no
    // env-level group, which is most of them, and then this costs one build of the columns.
    Map<String, Map<Integer, List<String>>> uniqPlan = new LinkedHashMap<>();
    if (given != null) {
      uniqPlan.putAll(given);
    } else if (!config.envUniqGroups().isEmpty()) {
      try {
        StreamEngine.planUniq(
            config, packsFor.get(), nowMillis, baseDir, exactUniq, onProgress, uniqPlan::put);
      } catch (ExactUniq.RepairNeeded e) {
        // The named refusal (and the past-the-fallback-cap one) must not change wording just
        // because the run went parallel; the single-threaded path words both in DiskEngine.
        DiskEngine.refuseIfItMust(e, config.count(), named);
        throw new NeedsWholeTable(e);
      }
    }

    // Seams on http batch boundaries, so no batch is fetched by two workers.
    BlockPlan plan = planBlocks(count, workers, HttpColumn.alignment(config));
    Run run = new Run(plan, count, Math.max(1, Math.min(workers, plan.blocks())), onProgress);

    // Shut down by hand rather than with try-with-resources: ExecutorService only became
    // AutoCloseable in Java 19, and this has to build on the version the project targets.
    ExecutorService pool = Executors.newFixedThreadPool(run.jobs);
    try {
      for (int k = 0; k < run.jobs; k++) {
        int slot = k;
        pool.submit(
            () -> {
              try {
                renderBlocks(
                    run,
                    slot,
                    progress ->
                        StreamEngine.prepare(
                            config,
                            packsFor.get(),
                            nowMillis,
                            baseDir,
                            progress,
                            exactUniq,
                            uniqPlan,
                            plan.size(),
                            run.jobs,
                            slot));
              } finally {
                run.arrivals.add(FINISHED);
              }
            });
      }
      writeInOrder(run, destination);
      // The workers' last reports add up to the whole run, but they come from several threads and
      // may reach the watcher out of order; the end of the phase is said once more, from here.
      if (onProgress != null) {
        onProgress.report("render", count, count);
      }
    } finally {
      // Whatever ended the run, every worker still going is now rendering for nobody: supersede
      // them all, wake the ones waiting for room, and let them stop before this returns.
      run.failures.set(-1);
      synchronized (run.turn) {
        run.turn.notifyAll();
      }
      pool.shutdownNow();
      try {
        pool.awaitTermination(10, TimeUnit.SECONDS);
      } catch (InterruptedException e) {
        Thread.currentThread().interrupt();
      }
    }
  }

  /** One finished block on its way to the coordinator: its bytes, and the error that ended it. */
  private record Piece(int block, byte[] bytes, Throwable error) {}

  /** What a worker sends last, after every block it rendered. */
  private static final Piece FINISHED = new Piece(-1, new byte[0], null);

  /** What the coordinator and its workers share while a split run goes on. */
  private static final class Run {
    final BlockPlan plan;
    final int count;
    final int jobs;
    /** How far past what has been written a worker may run before it waits. */
    final int window;
    /** The earliest block known to have failed; the number of blocks while none has. */
    final AtomicInteger failures;
    /** Finished blocks, in the order they were finished, and one FINISHED per worker done. */
    final BlockingQueue<Piece> arrivals = new LinkedBlockingQueue<>();
    /** Guards {@link #written}; a worker waiting for room waits on it. */
    final Object turn = new Object();
    /** Blocks written to the destination so far. */
    int written;
    /** Rows each worker has rendered, so the watcher hears of the whole run rather than N. */
    final AtomicLongArray rendered;
    final Progress onProgress;

    Run(BlockPlan plan, int count, int jobs, Progress onProgress) {
      this.plan = plan;
      this.count = count;
      this.jobs = jobs;
      this.window = jobs * BLOCKS_AHEAD_PER_JOB;
      this.failures = new AtomicInteger(plan.blocks());
      this.rendered = new AtomicLongArray(jobs);
      this.onProgress = onProgress;
    }
  }

  /** Builds a worker's engine, reporting through the progress it is handed. */
  @FunctionalInterface
  private interface Preparer {
    StreamEngine.Prepared prepare(Progress progress);
  }

  /**
   * One worker: build the engine once, then render blocks {@code slot}, {@code slot + jobs}, …
   * and hand each one over.
   *
   * <p>A failing row ends this worker at its block. Every chunk the engine appends is one whole
   * row, and the failing row never is, so the block's text at that moment is the complete rows
   * before it: they travel with the error, and the coordinator writes them when the block's turn
   * comes, as a single thread would have printed them.
   */
  private static void renderBlocks(Run run, int slot, Preparer preparer) {
    // Installed whether or not anyone watches: the report is also where a worker learns that an
    // earlier block has failed, and stops — nothing it renders from there reaches the output.
    int[] block = {slot};
    long[] before = {0};
    Progress perWorker =
        (phase, done, total) -> {
          if (run.onProgress != null && "render".equals(phase)) {
            // One worker at a time, from its own rows to the report. Added up side by side, two
            // workers could each take a sum and hand them over the other way round, and the
            // watcher's number went down.
            synchronized (run.rendered) {
              run.rendered.set(slot, before[0] + done);
              long sum = 0;
              for (int k = 0; k < run.rendered.length(); k++) {
                sum += run.rendered.get(k);
              }
              run.onProgress.report("render", (int) sum, run.count);
            }
          }
          if (supersededAt(run.failures, block[0])) {
            throw new SupersededByEarlierBlock();
          }
        };

    StreamEngine.Prepared engine;
    try {
      engine = preparer.prepare(perWorker);
    } catch (SupersededByEarlierBlock e) {
      return;
    } catch (Throwable e) {
      // Every worker builds the same engine, so whatever stops this one stops the others too. It
      // is charged to this worker's first block, which makes the error the run reports the one
      // worker 0 met — the same one, whichever thread got there first.
      fail(run, slot, new StringBuilder(), e);
      return;
    }

    for (int b = slot; b < run.plan.blocks(); b += run.jobs) {
      if (!waitForTurn(run, b)) {
        return;
      }
      block[0] = b;
      int[] span = blockSpan(run.plan, run.count, b);
      StringBuilder text = new StringBuilder();
      try {
        engine.writeRows(text, span[0], span[1]);
      } catch (SupersededByEarlierBlock e) {
        return;
      } catch (Throwable e) {
        fail(run, b, text, e);
        return;
      }
      before[0] += span[1] - span[0];
      // Encoded here rather than by the writer, so the one thread that writes does nothing else.
      run.arrivals.add(new Piece(b, text.toString().getBytes(StandardCharsets.UTF_8), null));
    }
  }

  /** Block {@code b} failed: claim it, so the blocks after it stop, and send what it has. */
  private static void fail(Run run, int b, StringBuilder text, Throwable error) {
    claimFailure(run.failures, b);
    run.arrivals.add(new Piece(b, text.toString().getBytes(StandardCharsets.UTF_8), error));
    // Workers waiting for room past this block will never get it; wake them to find that out.
    synchronized (run.turn) {
      run.turn.notifyAll();
    }
  }

  /**
   * Wait until block {@code b} is within the window of what has been written.
   *
   * @return false when the block can no longer matter — an earlier one failed, or the run is over
   */
  private static boolean waitForTurn(Run run, int b) {
    synchronized (run.turn) {
      while (b >= run.written + run.window && !supersededAt(run.failures, b)) {
        try {
          // Woken after every block written and on every failure; the timeout only guards
          // against a wake-up that nothing sends.
          run.turn.wait(1_000);
        } catch (InterruptedException e) {
          Thread.currentThread().interrupt();
          return false;
        }
      }
    }
    return !supersededAt(run.failures, b);
  }

  /**
   * The coordinator: write every block that is next in line, in order, as they come.
   *
   * <p>Settled by BLOCK, never by arrival: the failure written is the earliest block's, which is
   * the row a single thread stops on. A worker that failed first in a later block would name a
   * different row on every run of the same config and seed. Every block before the failing one is
   * waited for, since it may still fail earlier in the file; a block after it is never written.
   */
  private static void writeInOrder(Run run, OutputStream destination) {
    OutputStream out = new BufferedOutputStream(destination, 1 << 16);
    Map<Integer, Piece> pending = new HashMap<>();
    int running = run.jobs;
    int next = 0;
    try {
      while (next < run.plan.blocks()) {
        Piece piece = pending.remove(next);
        if (piece == null) {
          // A worker sends FINISHED after every block it rendered, so once all of them have, every
          // block there will ever be is already here.
          if (running == 0) {
            throw new IllegalStateException(
                "workers finished with block " + next + " of " + run.plan.blocks() + " unwritten");
          }
          Piece arrived = run.arrivals.take();
          if (arrived == FINISHED) {
            running--;
          } else {
            pending.put(arrived.block(), arrived);
          }
          continue;
        }
        if (piece.error() != null) {
          throw failed(piece, out);
        }
        out.write(piece.bytes());
        next++;
        synchronized (run.turn) {
          run.written = next;
          run.turn.notifyAll();
        }
      }
      out.flush();
    } catch (IOException e) {
      // The destination refused a write — a reader that closed the pipe, a full disk. The run is
      // over; the workers have nobody to write for.
      throw new UncheckedIOException("cannot write the generated data", e);
    } catch (InterruptedException e) {
      Thread.currentThread().interrupt();
      throw new IllegalStateException("interrupted while generating", e);
    }
  }

  /**
   * The failing block's whole rows, written and flushed, and its error as the run's answer.
   *
   * <p>A write that fails here is not the news: the destination may be what broke, and the row
   * error is the one worth telling, with the other attached.
   */
  private static RuntimeException failed(Piece piece, OutputStream out) {
    Throwable cause = piece.error();
    RuntimeException error =
        cause instanceof RuntimeException runtime
            ? runtime
            : new IllegalStateException("a worker failed", cause);
    try {
      out.write(piece.bytes());
      out.flush();
    } catch (IOException | RuntimeException secondary) {
      error.addSuppressed(secondary);
    }
    return error;
  }
}
