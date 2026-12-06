package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.packs.DataPacks;
import java.io.BufferedWriter;
import java.io.IOException;
import java.io.OutputStream;
import java.io.OutputStreamWriter;
import java.io.UncheckedIOException;
import java.io.Writer;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import java.util.concurrent.ExecutionException;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.Future;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicInteger;

/**
 * One run split across threads.
 *
 * <p>A TDC run is the easy case for this. The streaming engine keys every draw by {@code
 * seed|stream|index}, so row nine million is a function of its own number and needs to know nothing
 * about row eight million. A shard can therefore be computed with no coordination at all — which is
 * the entire reason the seekable generator exists.
 *
 * <p>Each worker builds its own engine from the same config and writes rows {@code [start, stop)}
 * to its own temporary file; the caller's file then receives them in order. That the pieces join
 * into exactly the bytes one thread would have written is a property of {@link
 * StreamEngine#renderRows}, not of luck: the opening and closing fixtures belong to the shards that
 * own the first and last row, and the between-blocks delimiter is keyed to the global row number.
 *
 * <p>Each worker also gets its OWN {@link DataPacks}. Packs cache what they load in a plain map,
 * and a map being filled from several threads at once is a data race — one that would show up as a
 * corrupted value in one row of a hundred million, which is the worst kind of bug to go looking
 * for. Loading a pack twice is cheap; finding that bug is not.
 *
 * <p>Only the streaming engine qualifies. The in-memory engine holds the whole run anyway, so
 * splitting it would multiply the memory rather than the throughput, and the exact engine carries
 * state across rows that a shard cannot reconstruct. Both fall back to one thread, which is a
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
    if (explicit != null) {
      return canSplit ? Math.max(1, explicit) : 1;
    }
    if (!canSplit || count < MIN_ROWS) {
      return 1;
    }
    return defaultWorkers();
  }

  /**
   * Whether this run can be split at all.
   *
   * <p>Engine 1 holds the whole run and has nothing to split. Everything else resolves a row
   * from its own number — that is what the seekable generator buys — EXCEPT {@code uniq="true"}
   * on a sequence, which rearranges the generators inside one compound column: a worker
   * resolving a row on its own cannot reproduce that.
   *
   * <p>An env-level {@code <uniq>} group is not in that class and used to be excluded anyway,
   * because this asked for engine 2 and every uniq routes to engine 3. It splits now: the
   * coordinator works the arrangement out once and hands it to the workers.
   */
  public static boolean canSplit(Config config, DataPacks packs) {
    if (EngineRouter.resolve(config, packs) == 1) {
      return false;
    }
    for (Config.SequenceSpec spec : config.sequences()) {
      if (spec.uniq()) {
        return false;
      }
    }
    // An `each=` assertion used to be excluded here: its message names the FIRST failing row, and
    // workers raced to report theirs. It splits now, because the run reports the failure of the
    // earliest RANGE that failed, which is the row one thread stops on — see claimFailure.
    return true;
  }

  /**
   * Thrown inside a worker that stopped because an earlier range already failed.
   *
   * <p>Never the run's answer: the range that superseded it comes before it, and the coordinator
   * reads the outcomes in range order.
   */
  static final class SupersededByEarlierRange extends RuntimeException {
    private static final long serialVersionUID = 1L;

    SupersededByEarlierRange() {
      super("stopped: an earlier range already failed", null, false, false);
    }
  }

  /**
   * Record that range {@code index} failed, unless an earlier one already has.
   *
   * <p>A worker owns a contiguous range and renders it in order, so the first row that fails in
   * the whole file is the first failure of the EARLIEST range that has one. {@code flag} holds the
   * index of the earliest range known to have failed (the number of ranges while none has): a
   * worker lowers it the moment it fails, so the others see it without a message having to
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
   * Whether a range before {@code index} has failed, so range {@code index} can no longer matter.
   *
   * <p>A range AFTER the failing one can never change the answer, so its worker stops: a run
   * whose third row breaks the claim should not keep eleven threads busy rendering the rest of
   * the file for nobody. A range BEFORE it must finish — it may still fail itself, earlier in the
   * file.
   */
  static boolean supersededAt(AtomicInteger flag, int index) {
    return flag.get() < index;
  }

  /** Contiguous, balanced ranges covering {@code [0, count)}; the first few get one extra row. */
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
   * Render the whole run into {@code target} using {@code workers} threads.
   *
   * @param packsFor builds a fresh {@link DataPacks} for a worker — see the note about caches above
   */
  public static void writeFile(
      Config config,
      java.util.function.Supplier<DataPacks> packsFor,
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
   * <p>Every worker reports the rows of its own range; this adds them up, so a watcher sees one run
   * rather than N. Without it a parallel run said nothing until the moment it ended — and above a
   * hundred thousand rows the command line chooses parallel by itself, which made silence the
   * ordinary case rather than the rare one.
   */
  public static void writeFile(
      Config config,
      java.util.function.Supplier<DataPacks> packsFor,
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
      java.util.function.Supplier<DataPacks> packsFor,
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
      java.util.function.Supplier<DataPacks> packsFor,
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
   */
  static void writeFile(
      Config config,
      java.util.function.Supplier<DataPacks> packsFor,
      long nowMillis,
      Path baseDir,
      Path target,
      int workers,
      int count,
      Progress onProgress,
      boolean exactUniq,
      boolean named,
      Map<String, Map<Integer, List<String>>> given) {
    // Seams on http batch boundaries, so no batch is fetched by two workers.
    List<int[]> ranges =
        shards(count, workers, io.github.nickliapin.tdc.generators.HttpColumn.alignment(config));
    // Worked out ONCE, before a single worker exists. Empty for the configs that have no
    // env-level group, which is most of them, and then this costs one build of the columns.
    Map<String, Map<Integer, List<String>>> uniqPlan = new java.util.LinkedHashMap<>();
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
    // One slot per worker, so a later report REPLACES that worker's earlier one instead of being
    // added to it. Reporting deltas would lose ground the moment a report went missing.
    java.util.concurrent.atomic.AtomicLongArray rendered =
        new java.util.concurrent.atomic.AtomicLongArray(ranges.size());
    Path scratch;
    try {
      scratch = Files.createTempDirectory("tdcv2-shards-");
    } catch (IOException e) {
      throw new UncheckedIOException("cannot create a scratch directory for parallel output", e);
    }

    // The earliest range known to have failed, shared by every worker; ranges.size() while none
    // has. See claimFailure.
    AtomicInteger failures = new AtomicInteger(ranges.size());

    // Shut down by hand rather than with try-with-resources: ExecutorService only became
    // AutoCloseable in Java 19, and this has to build on the version the project targets.
    ExecutorService pool = Executors.newFixedThreadPool(ranges.size());
    try {
      List<Future<Path>> pending = new ArrayList<>(ranges.size());
      for (int i = 0; i < ranges.size(); i++) {
        int[] range = ranges.get(i);
        int slot = i;
        Path piece = scratch.resolve("part-" + i);
        // Installed whether or not anyone watches: the report is also where a worker learns that
        // an earlier range has failed, and stops — nothing it renders from there reaches the
        // output.
        Progress perWorker =
            (phase, done, unusedTotal) -> {
              if (onProgress != null) {
                rendered.set(slot, done);
                long sum = 0;
                for (int k = 0; k < rendered.length(); k++) {
                  sum += rendered.get(k);
                }
                onProgress.report("render", (int) sum, count);
              }
              if (supersededAt(failures, slot)) {
                throw new SupersededByEarlierRange();
              }
            };
        pending.add(
            pool.submit(
                () -> {
                  try (Writer out =
                      new BufferedWriter(
                          new OutputStreamWriter(
                              Files.newOutputStream(piece), StandardCharsets.UTF_8),
                          1 << 16)) {
                    StreamEngine.renderRows(
                        config,
                        packsFor.get(),
                        nowMillis,
                        baseDir,
                        out,
                        range[0],
                        range[1],
                        perWorker,
                        exactUniq,
                        uniqPlan);
                  } catch (Throwable e) {
                    // A row failed — its own assertion, or anything else. Claim it, so the ranges
                    // after this one stop; a superseded worker claims nothing.
                    if (!(e instanceof SupersededByEarlierRange)) {
                      claimFailure(failures, slot);
                    }
                    throw e;
                  }
                  return piece;
                }));
      }

      // Moved over the destination only once every piece is in (see output.AtomicFile).
      //
      // The outcomes are read IN RANGE ORDER, never in the order they arrive: the failure
      // reported is the earliest range's, which is the row a single thread stops on. A worker
      // that reported first from a later range would name a different row on every run of the
      // same config and seed. Every range before the failing one is waited for, since it may
      // still fail earlier in the file; a superseded worker always sits behind the range that
      // superseded it, so its outcome is never the one read.
      try (io.github.nickliapin.tdc.output.AtomicFile file =
              io.github.nickliapin.tdc.output.AtomicFile.open(target);
          OutputStream out = new java.io.BufferedOutputStream(file.stream(), 1 << 16)) {
        for (Future<Path> future : pending) {
          Files.copy(future.get(), out);
        }
        out.flush();
        file.commit();
      } catch (IOException e) {
        throw new UncheckedIOException("cannot write " + target, e);
      } catch (InterruptedException e) {
        Thread.currentThread().interrupt();
        throw new IllegalStateException("interrupted while generating", e);
      } catch (ExecutionException e) {
        // A worker's failure is the run's failure; unwrap it so the caller sees the real cause.
        Throwable cause = e.getCause();
        if (cause instanceof RuntimeException runtime) {
          throw runtime;
        }
        throw new IllegalStateException("a worker failed", cause);
      }
    } finally {
      // Whatever ended the run, every worker still going is now rendering for nobody: supersede
      // them all, and let them stop before their pieces are deleted from under them.
      failures.set(-1);
      pool.shutdownNow();
      try {
        pool.awaitTermination(10, TimeUnit.SECONDS);
      } catch (InterruptedException e) {
        Thread.currentThread().interrupt();
      }
      deleteTree(scratch);
    }
  }

  private static void deleteTree(Path root) {
    try (var walk = Files.walk(root)) {
      walk.sorted(java.util.Comparator.reverseOrder()).forEach(Parallel::deleteQuietly);
    } catch (IOException ignored) {
      // A leftover scratch directory in the system temp folder is not worth failing a finished run.
    }
  }

  private static void deleteQuietly(Path path) {
    try {
      Files.deleteIfExists(path);
    } catch (IOException ignored) {
      // Same reasoning as above.
    }
  }
}
