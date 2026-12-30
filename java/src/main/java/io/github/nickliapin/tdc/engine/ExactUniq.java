package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.distribution.Deck;
import io.github.nickliapin.tdc.sequence.Uniq;
import java.io.IOException;
import java.io.UncheckedIOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.HashSet;
import java.util.Iterator;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.NoSuchElementException;
import java.util.Set;
import java.util.function.IntFunction;

/**
 * Exact percentages and uniqueness at the same time, past the size of memory.
 *
 * <p>The streaming engine can give unique combinations, but only uniform ones: its mixed-radix
 * index spreads rows evenly over the combination space by construction. It can give exact
 * percentages too. It cannot give both, because the arrangement that satisfies one is not free to
 * satisfy the other. The in-memory engine does both by holding the whole table and repairing
 * collisions, which is precisely what stops working at scale.
 *
 * <p>So: build each column with its exact quota the seekable way, then ask whether the tuples
 * happen to be distinct — a question a sort on disk can answer with bounded memory. Usually they
 * are, because a run of a million rows over a space of billions collides by birthday odds, which
 * is to say rarely. Then nothing more is needed and the whole run stays O(1) in memory.
 *
 * <p>When there are collisions there are few of them, so they can be repaired in RAM: gather the
 * colliding rows plus enough neighbours to give them somewhere to move, learn which tuples
 * already exist inside that small value space, and rearrange the pool to avoid them. Only the
 * pool's rows move, and only among the pool's own values, so every column's totals come out
 * exactly as declared. A pool too tight to solve hands the config back to the in-memory engine
 * rather than shipping data that is nearly unique.
 */
final class ExactUniq {

  /** Separates a tuple's columns. Control characters cannot appear in a generated value. */
  static final char JOIN = 1;

  /** The block of the rows that are not in the group at all: they give nothing and take nothing. */
  static final String OUTSIDE_BLOCK = "\u0000";

  /** Separates a key from its row index in a sortable record. NUL sorts below everything. */
  private static final char SEP = 0;

  /** Enough digits for any run: the index is padded so byte order is also numeric order. */
  private static final int INDEX_WIDTH = 16;

  /** The pool repair is quadratic; past this many collisions, the config is pathological. */
  /** Anything that can answer "is this tuple taken?" — an exact set, or the disk ledger. */
  public interface Membership {
    boolean has(String key);
  }

  /** The small-run answer: every in-space tuple, held exactly. */
  private record ExactMembership(Set<String> keys) implements Membership {
    @Override
    public boolean has(String key) {
      return keys.contains(key);
    }
  }

  /**
   * How many colliding rows the bounded repair takes on, for a run of {@code count}.
   *
   * <p>A flat cap was written when the repair was quadratic in its pool. It is not any more, and
   * collisions grow as the SQUARE of the run — so a flat cap doomed every sufficiently large run.
   * A thousandth of the rows keeps the repair pool in tens of megabytes at any size, and the floor
   * keeps small runs as permissive as they were.
   */
  private static int maxRepairRowsFor(int count) {
    return Math.max(20_000, count / 1000);
  }

  /**
   * How many colliding rows may be drawn again, for a run of {@code count}.
   *
   * <p>A row drawn again ({@link UniqRedraw}) costs a few draws and one number to remember, against
   * the nine rows held as tuples that a rearranged one needs.
   */
  private static int maxRedrawnRowsFor(int count) {
    return Math.max(200_000, count / 50);
  }

  /**
   * Rows past which the in-memory engine is NOT a fallback. Past this it cannot hold the table at
   * all, so falling back is not failing fast — it is failing after a long materialisation with
   * nothing written.
   */
  public static final int IN_MEMORY_FALLBACK_MAX_ROWS = 20_000_000;

  /**
   * The exact construction collided and the bounded repair could not place every row.
   *
   * <p>Two audiences, one sentence. A caller that CHOSE a bounded-memory engine for the user
   * catches this and falls back to the in-memory engine, which has the whole table to work with. A
   * caller the user forced into stream mode lets it through instead: holding the whole table is
   * the one thing that user asked not to happen, so the text says what to change rather than
   * claiming a fallback that did not occur.
   */
  static final class RepairNeeded extends RuntimeException {

    private static final long serialVersionUID = 1L;

    RepairNeeded(int collisions, String label) {
      this(collisions, label, false);
    }

    /**
     * {@code atLeast} says the count is a floor, not a total.
     *
     * <p>The scan that finds repeats stops as soon as it is past the cap, because nothing it
     * could find afterwards changes the answer. What it gives up is the exact figure, and a
     * number that is quietly 20,001 where the truth is 1,618,803 is worse than no number: it
     * invites someone to widen a column by a little.
     */
    RepairNeeded(int collisions, String label, boolean atLeast) {
      super(
          "uniq "
              + label
              + " is too tight to repair without holding the whole table ("
              + (atLeast ? "more than " + collisions + " rows" : collisions + " row(s)")
              + " couldn't be placed) — run without mode=\"stream\" so the in-memory "
              + "engine can arrange it.");
    }
  }

  /** One uniq column: where it lands in the registry, its values, and the weights of its deck. */
  record Field(String id, List<String> values, long[] weights) {}

  /**
   * How a uniq group was settled, as it travels between threads, by row. Only the rows that changed
   * are in it.
   *
   * @param drawn the attempt that gave a row a new record ({@link UniqRedraw})
   * @param moved the members' values of each row that moved
   */
  record Arrangement(Map<Integer, Integer> drawn, Map<Integer, List<String>> moved) {
    static final Arrangement NONE = new Arrangement(Map.of(), Map.of());
  }

  /**
   * How an arrangement travels between the thread that works it out and the ones that do not.
   *
   * <p>Deciding which rows a uniq group moves where is a pass over every row to find the
   * collisions and a second to learn which tuples are taken — the expensive half of a uniq run,
   * and the same answer every time for a given config and seed. {@code onComputed} hands the
   * result out; {@code preset} hands it back in, and a worker holding one skips the analysis
   * entirely. That is what lets several threads render different row ranges of one uniq config
   * instead of each repeating the whole hunt.
   *
   * <p>The result is small — only the rows that actually moved — so it crosses a thread boundary
   * for nothing.
   */
  record Plan(Arrangement preset, java.util.function.Consumer<Arrangement> onComputed) {}

  /** A column of the finished arrangement: the value it gives a row. */
  interface Resolver {
    String valueAt(int row);
  }

  private ExactUniq() {}

  /**
   * Build the uniq columns with exact shares, and make sure the tuples really are distinct.
   *
   * @return one resolver per field, in the order they were given
   */
  static Map<String, Resolver> arrange(
      List<Field> fields, int count, String seed, String label, Path tmpDir, Progress onProgress) {
    return arrange(fields, count, seed, label, tmpDir, onProgress, null);
  }

  /** The same, with an arrangement handed in or handed out — see {@link Plan}. */
  static Map<String, Resolver> arrange(
      List<Field> fields,
      int count,
      String seed,
      String label,
      Path tmpDir,
      Progress onProgress,
      Plan plan) {
    // Whole-run, as every column of a uniq is dealt: each share exact over the run, the same
    // columns the in-memory engine builds.
    List<List<Integer>> columnCounts = new ArrayList<>();
    List<int[]> counts = new ArrayList<>();
    List<Deck> decks = new ArrayList<>();
    for (Field field : fields) {
      Deck deck = Deck.forWholeRun(count, field.weights(), seed, field.id());
      decks.add(deck);
      int[] c = deck.q();
      counts.add(c);
      List<Integer> boxed = new ArrayList<>(c.length);
      for (int value : c) {
        boxed.add(value);
      }
      columnCounts.add(boxed);
    }

    int upper = Uniq.upperBound(columnCounts);
    if (count > upper) {
      throw new IllegalStateException(
          "uniq "
              + label
              + " is infeasible — its data supports at most "
              + upper
              + " distinct rows, but "
              + count
              + " were requested. Widen a column's values or lower count.");
    }

    List<Resolver> resolvers = new ArrayList<>();
    for (int j = 0; j < fields.size(); j++) {
      Deck deck = decks.get(j);
      List<String> values = fields.get(j).values();
      resolvers.add(row -> values.get(deck.categoryAt(row)));
    }

    // If any column uses each of its values at most once, the tuple is unique by that column
    // alone. Worth checking: it turns the whole verification pass into an inspection of a
    // handful of integers, and a serial-number column makes it true.
    for (int[] c : counts) {
      boolean injective = true;
      for (int value : c) {
        if (value > 1) {
          injective = false;
          break;
        }
      }
      if (injective) {
        // Nothing moves, and a worker waiting to be told must hear that rather than wait.
        if (plan != null && plan.onComputed() != null) {
          plan.onComputed().accept(Arrangement.NONE);
        }
        return registryOf(idsOf(fields), resolvers);
      }
    }
    return repair(idsOf(fields), resolvers, count, label, tmpDir, null, onProgress, plan);
  }

  private static Map<String, Resolver> registryOf(List<String> ids, List<Resolver> resolvers) {
    Map<String, Resolver> out = new LinkedHashMap<>();
    for (int j = 0; j < ids.size(); j++) {
      out.put(ids.get(j), resolvers.get(j));
    }
    return out;
  }

  private static List<String> idsOf(List<Field> fields) {
    List<String> ids = new ArrayList<>(fields.size());
    for (Field field : fields) {
      ids.add(field.id());
    }
    return ids;
  }

  /**
   * Verify, and repair what the construction left colliding.
   *
   * <p>The repair moves a small pool of rows and nothing else. That is what keeps the percentages
   * exact: a value only ever changes hands between two rows of the pool, so every column ends the
   * pass with the multiset it started with.
   *
   * <p>{@code blockOf} names which rows may trade values with each other. A {@code <switch>}
   * member draws from a different list depending on another column, so a male row's first name is
   * not a value a female row is allowed to hold; without this the repair would keep the tuple
   * unique and stop the record making sense. {@code null} means one block holding everything,
   * which is the ordinary case.
   */
  static Map<String, Resolver> repair(
      List<String> ids,
      List<Resolver> resolvers,
      int count,
      String label,
      Path tmpDir,
      IntFunction<String> blockOf,
      Progress onProgress) {
    return repair(ids, resolvers, count, label, tmpDir, blockOf, onProgress, null);
  }

  /** The same, with an arrangement handed in or handed out — see {@link Plan}. */
  static Map<String, Resolver> repair(
      List<String> ids,
      List<Resolver> resolvers,
      int count,
      String label,
      Path tmpDir,
      IntFunction<String> blockOf,
      Progress onProgress,
      Plan plan) {
    return repair(ids, resolvers, count, label, tmpDir, blockOf, onProgress, plan, 0, null, null);
  }

  /**
   * The same, with the pile count named instead of worked out from {@code count}.
   *
   * <p>{@code 0} means work it out, which is what every production caller passes. A test names it,
   * because otherwise the fingerprint carrier is unreachable below a MILLION rows — and that left
   * the whole on-disk duplicate hunt, the part engine 3 leans on for exactly the runs nobody can
   * hold in memory, with no test at all in this port. The reference has carried the same knob for
   * the same reason since the carrier was written.
   *
   * @param each with {@code blockOf}, what two rows of different blocks must agree on to trade each
   *     column; {@code null} when every value stays in its block
   * @param cells the cells of the columns, by row, when some may be drawn again; then only the
   *     others move
   */
  static Map<String, Resolver> repair(
      List<String> ids,
      List<Resolver> resolvers,
      int count,
      String label,
      Path tmpDir,
      IntFunction<String> blockOf,
      Progress onProgress,
      Plan plan,
      int fingerprintBuckets,
      List<RowTies.Answer> each,
      UniqRedraw.Cells cells) {
    // Told rather than worked out: the whole point of a plan. Nothing below this line runs.
    if (plan != null && plan.preset() != null) {
      Arrangement told = plan.preset();
      return applyOverride(
          ids, redrawnResolvers(resolvers, cells, told.drawn()), told.moved());
    }

    // How the duplicates are hunted: by fingerprint on a large run, by tuple text on a small one.
    // The carrier is all that differs — the rows found are the same either way, because a matching
    // fingerprint is verified against the true tuples before it is believed.
    RepairReport report = new RepairReport(onProgress);
    int drawnCap = cells == null ? maxRepairRowsFor(count) : maxRedrawnRowsFor(count);
    FingerprintScan scan =
        fingerprintScan(
            resolvers, count, tmpDir, onProgress, report, fingerprintBuckets, drawnCap);
    try {
      List<Integer> repeated = new ArrayList<>();
      if (scan != null) {
        repeated.addAll(scan.excess());
      } else {
        // Keep the first row of every colliding group; the rest have to change.
        Iterator<List<Integer>> groups = duplicateGroups(resolvers, count, tmpDir);
        while (groups.hasNext()) {
          List<Integer> group = groups.next();
          repeated.addAll(group.subList(1, group.size()));
        }
      }
      if (repeated.size() > drawnCap) {
        // The fingerprint path stops counting once it is past the cap, so its figure is a floor.
        // Said as a floor; everywhere else it is exact.
        boolean partial = scan != null && scan.partial();
        throw new RepairNeeded(partial ? drawnCap : repeated.size(), label, partial);
      }
      java.util.Collections.sort(repeated);

      Arrangement settled = Arrangement.NONE;
      if (!repeated.isEmpty()) {
        settled =
            settle(resolvers, count, repeated, label, blockOf, each, cells, scan, report);
        report.finish();
      }
      if (plan != null && plan.onComputed() != null) {
        plan.onComputed().accept(settled);
      }
      return applyOverride(
          ids, redrawnResolvers(resolvers, cells, settled.drawn()), settled.moved());
    } finally {
      if (scan != null) {
        scan.drop();
      }
    }
  }

  /**
   * What the {@code repeated} rows become: drawn again where a cell of theirs is free, and given
   * other values among the rest.
   */
  private static Arrangement settle(
      List<Resolver> drawnFirst,
      int count,
      List<Integer> repeated,
      String label,
      IntFunction<String> blockOf,
      List<RowTies.Answer> each,
      UniqRedraw.Cells cells,
      FingerprintScan scan,
      RepairReport report) {
    Map<Integer, Integer> drawn = Map.of();
    List<Integer> excess = repeated;
    if (cells != null) {
      UniqRedraw.Redraws again = redraw(drawnFirst, count, repeated, cells, scan);
      if (again.tight() || again.left().size() > maxRepairRowsFor(count)) {
        throw new RepairNeeded(again.left().size(), label);
      }
      drawn = again.drawn();
      excess = again.left();
    }
    if (excess.isEmpty()) {
      return new Arrangement(drawn, Map.of());
    }
    Run run = new Run(redrawnResolvers(drawnFirst, cells, drawn), count, drawn, blockOf, scan);

    // The colliding rows on their own often lack the variety to move — a lone duplicate can only
    // re-form the tuple it already has. So the pool takes in donor rows sampled across the run,
    // which gives the arrangement room without letting any value leave the pool.
    int donorTarget = Math.min(count - excess.size(), 8 * excess.size() + 24);
    Set<Integer> inPool = new HashSet<>(excess);
    if (donorTarget > 0 && blockOf == null) {
      int stride = Math.max(1, count / donorTarget);
      for (int i = 0; i < count && inPool.size() - excess.size() < donorTarget; i += stride) {
        inPool.add(i);
      }
    } else if (donorTarget > 0) {
      // Donors have to come from the row's OWN block, or they arrive holding values it is not
      // allowed to take. Wanted per block, in proportion to how many of its rows have to move.
      Map<String, Integer> wanted = new LinkedHashMap<>();
      for (int row : excess) {
        wanted.merge(blockOf.apply(row), 8, Integer::sum);
      }
      for (Map.Entry<String, Integer> entry : wanted.entrySet()) {
        entry.setValue(entry.getValue() + 24);
      }
      int stride = Math.max(1, count / Math.max(1, donorTarget));
      for (int i = 0; i < count; i += stride) {
        if (inPool.contains(i)) {
          continue;
        }
        String block = blockOf.apply(i);
        Integer left = wanted.get(block);
        if (left == null || left <= 0) {
          continue;
        }
        wanted.put(block, left - 1);
        inPool.add(i);
      }
    }

    Map<Integer, List<String>> moved = run.settle(UniqPool::eachBlock, inPool, report);
    if (moved == null && blockOf != null && each != null) {
      // The rows of a block have nothing left to trade, and a column may ask less than the block
      // does: its value may come from any row of its class. Every row is looked at when the even
      // walk does not meet enough of them: the children of one parent value can be a few rows of
      // thousands.
      int stride = Math.max(1, count / Math.max(1, donorTarget));
      int left = donorTarget;
      for (int first = 0; first < stride && left > 0; first++) {
        for (int i = first; i < count && left > 0; i += stride) {
          if (!inPool.contains(i) && !OUTSIDE_BLOCK.equals(blockOf.apply(i))) {
            inPool.add(i);
            left--;
          }
        }
      }
      moved = run.settle(UniqPool.acrossBlocks(each), inPool, report);
    }
    if (moved == null) {
      throw new RepairNeeded(excess.size(), label);
    }
    return new Arrangement(drawn, moved);
  }

  /**
   * A row with a cell that may be drawn again needs no other row: its record is asked for until it
   * is new, which is told by the records as they were drawn — the fingerprints on a large run.
   */
  private static UniqRedraw.Redraws redraw(
      List<Resolver> resolvers,
      int count,
      List<Integer> repeated,
      UniqRedraw.Cells cells,
      FingerprintScan scan) {
    if (scan == null) {
      return UniqRedraw.redrawRepeats(
          repeated,
          resolvers.size(),
          cells,
          () -> {
            Set<String> records = new HashSet<>();
            for (int row = 0; row < count; row++) {
              records.add(keyAt(resolvers, row));
            }
            return new ExactMembership(records);
          });
    }
    try (Fingerprint.Ledger ledger = new Fingerprint.Ledger(scan.sortedPaths(), Set.of())) {
      return UniqRedraw.redrawRepeats(repeated, resolvers.size(), cells, () -> ledger);
    }
  }

  private static String keyAt(List<Resolver> resolvers, int row) {
    StringBuilder key = new StringBuilder();
    for (int j = 0; j < resolvers.size(); j++) {
      if (j > 0) {
        key.append(JOIN);
      }
      key.append(resolvers.get(j).valueAt(row));
    }
    return key.toString();
  }

  /** The columns with the free cells of some rows drawn again, each row on its attempt. */
  private static List<Resolver> redrawnResolvers(
      List<Resolver> resolvers, UniqRedraw.Cells cells, Map<Integer, Integer> drawn) {
    if (cells == null || drawn.isEmpty()) {
      return resolvers;
    }
    List<Resolver> out = new ArrayList<>();
    for (int j = 0; j < resolvers.size(); j++) {
      int m = j;
      Resolver base = resolvers.get(j);
      out.add(
          row -> {
            SettledCells.Drawn again = UniqRedraw.redrawnCellAt(cells, m, drawn, row);
            return again == null ? base.valueAt(row) : again.value();
          });
    }
    return out;
  }

  /** A run whose free cells are settled, and the rows of it that still have to trade values. */
  private record Run(
      List<Resolver> resolvers,
      int count,
      Map<Integer, Integer> drawn,
      IntFunction<String> blockOf,
      FingerprintScan scan) {

    /** The new values of the pool's rows, or {@code null} when no arrangement was found. */
    Map<Integer, List<String>> settle(
        UniqPool.Arranger arranger, Set<Integer> inPool, RepairReport report) {
      List<Integer> pool = new ArrayList<>(inPool);
      java.util.Collections.sort(pool);
      report.step(pool.size());
      List<List<String>> poolColumns = new ArrayList<>();
      for (Resolver resolver : resolvers) {
        List<String> column = new ArrayList<>(pool.size());
        for (int row : pool) {
          column.add(resolver.valueAt(row));
        }
        poolColumns.add(column);
      }
      List<List<String>> arranged = arrange(arranger, poolColumns, pool, inPool, report);
      if (arranged == null) {
        return null;
      }
      Map<Integer, List<String>> moved = new HashMap<>();
      for (int m = 0; m < pool.size(); m++) {
        List<String> record = new ArrayList<>(arranged.size());
        for (List<String> column : arranged) {
          record.add(column.get(m));
        }
        moved.put(pool.get(m), record);
      }
      return moved;
    }

    private List<List<String>> arrange(
        UniqPool.Arranger arranger,
        List<List<String>> poolColumns,
        List<Integer> pool,
        Set<Integer> inPool,
        RepairReport report) {
      // "Is this tuple taken?" — answered one of two ways.
      //
      // Large run: no structure at all. The sorted fingerprint piles on disk ARE the ledger, and a
      // query is a binary search. Small run: derive every row's tuple once more and hold the ones
      // inside the pool's value space in an exact set, exactly as before.
      if (scan == null) {
        Membership taken = takenOutside(resolvers, count, inPool, poolColumns);
        return arranger.arrange(poolColumns, pool, blockOf, taken, report);
      }
      // A row drawn again left the record its fingerprint was taken of, and holds another.
      Set<Integer> moving = new HashSet<>(inPool);
      moving.addAll(drawn.keySet());
      Set<String> again = new HashSet<>();
      for (int row : drawn.keySet()) {
        if (!inPool.contains(row)) {
          again.add(keyAt(resolvers, row));
        }
      }
      try (Fingerprint.Ledger ledger = new Fingerprint.Ledger(scan.sortedPaths(), moving)) {
        return arranger.arrange(
            poolColumns, pool, blockOf, key -> again.contains(key) || ledger.has(key), report);
      }
    }
  }

  /** The records of the rows outside the pool that the pool's own values could make, held exactly. */
  private static Membership takenOutside(
      List<Resolver> resolvers, int count, Set<Integer> inPool, List<List<String>> poolColumns) {
    List<Set<String>> poolSpace = new ArrayList<>();
    poolColumns.forEach(column -> poolSpace.add(new HashSet<>(column)));
    Set<String> exact = new HashSet<>();
    for (int i = 0; i < count; i++) {
      if (inPool.contains(i)) {
        continue;
      }
      StringBuilder key = new StringBuilder();
      boolean inSpace = true;
      for (int j = 0; j < resolvers.size(); j++) {
        String value = resolvers.get(j).valueAt(i);
        if (!poolSpace.get(j).contains(value)) {
          inSpace = false;
          break;
        }
        if (j > 0) {
          key.append(JOIN);
        }
        key.append(value);
      }
      if (inSpace) {
        exact.add(key.toString());
      }
    }
    return new ExactMembership(exact);
  }

  /**
   * Columns that answer from the override where there is one and from the original resolver
   * everywhere else — which is all a repaired uniq column IS.
   */
  private static Map<String, Resolver> applyOverride(
      List<String> ids, List<Resolver> resolvers, Map<Integer, List<String>> override) {
    if (override.isEmpty()) {
      return registryOf(ids, resolvers);
    }
    Map<String, Resolver> out = new LinkedHashMap<>();
    for (int j = 0; j < ids.size(); j++) {
      int column = j;
      Resolver base = resolvers.get(j);
      out.put(
          ids.get(j),
          row -> {
            List<String> replaced = override.get(row);
            return replaced == null ? base.valueAt(row) : replaced.get(column);
          });
    }
    return out;
  }

  /**
   * The groups of rows whose tuples are identical, in bounded memory.
   *
   * <p>Sorting is what makes this affordable: equal keys end up adjacent, so the scan holds one
   * group rather than a set of every tuple seen. The row index is padded to a fixed width and
   * appended after a NUL, which makes plain byte order the same as ordering by key and then by
   * row — no record has to be parsed to be compared.
   */
  /** What the fingerprint hunt produced: the sorted piles, their home, and the verified rows. */
  /** {@code partial} is true when the verify stopped at the cap, so {@code excess} is a floor. */
  private record FingerprintScan(
      List<Path> sortedPaths, Path directory, List<Integer> excess, boolean partial) {
    void drop() {
      for (Path path : sortedPaths) {
        try {
          Files.deleteIfExists(path);
        } catch (IOException ignored) {
          // A leftover pile in a temp directory is not worth failing a run over.
        }
      }
      try {
        Files.deleteIfExists(directory);
      } catch (IOException ignored) {
        // Same.
      }
    }
  }

  /**
   * Hunt duplicates by fingerprint, or return null to leave the text path in charge.
   *
   * <p>Every row's tuple is hashed into a 13-byte record routed straight to its pile; each pile is
   * sorted as raw bytes; groups sharing a hash are CANDIDATES. Verification then recomputes the
   * true tuples for those few rows, so a 64-bit collision costs one recomputation and never a
   * false duplicate — the rows returned are exactly the ones the text sort would name.
   */
  private static FingerprintScan fingerprintScan(
      List<Resolver> resolvers,
      int count,
      Path tmpDir,
      Progress onProgress,
      RepairReport report,
      int bucketsNamed,
      int stopAfter) {
    int buckets =
        bucketsNamed > 0
            ? bucketsNamed
            : Fingerprint.bucketCountFor(count, Runtime.getRuntime().availableProcessors());
    if (buckets < 2) {
      return null;
    }
    Path directory;
    try {
      directory =
          tmpDir == null
              ? Files.createTempDirectory("tdc-fp-")
              : Files.createTempDirectory(tmpDir, "tdc-fp-");
    } catch (IOException e) {
      throw new UncheckedIOException(e);
    }

    List<java.util.function.IntFunction<String>> asFunctions = new ArrayList<>();
    for (Resolver resolver : resolvers) {
      asFunctions.add(resolver::valueAt);
    }
    List<Path> rawPaths =
        Fingerprint.writePiles(
            asFunctions, 0, count, directory, "raw", buckets, String.valueOf(JOIN), onProgress);

    List<Path> sortedPaths = new ArrayList<>();
    List<List<Long>> candidates = new ArrayList<>();
    for (int b = 0; b < buckets; b++) {
      if (onProgress != null) {
        onProgress.report("uniq-sort", b, buckets);
      }
      Path out = directory.resolve("sorted-" + b);
      Fingerprint.sortFiles(List.of(rawPaths.get(b)), out, directory);
      try {
        Files.deleteIfExists(rawPaths.get(b));
      } catch (IOException ignored) {
        // The sorted copy is what matters; a stale raw pile costs a temp file.
      }
      sortedPaths.add(out);
      candidates.addAll(Fingerprint.candidateGroups(out));
    }
    // Past the cap the caller refuses whatever the exact figure is, so the verify is told where
    // the answer stops mattering.
    List<Integer> excess = verify(resolvers, candidates, report, stopAfter);
    return new FingerprintScan(sortedPaths, directory, excess, excess.size() > stopAfter);
  }

  /**
   * One rising scale for the whole {@code uniq-repair} phase.
   *
   * <p>The repair is several steps with different units: candidate groups to check here, pool rows
   * to prepare there, then a deal repeated per sweep. Reported straight, each step would restart
   * the counter at zero, and a bar drawn from the phase would jump backwards every time one ended
   * — which reads as a bug, not as progress.
   *
   * <p>So the steps are added up. Each declares its size, the phase's total grows to hold it, and
   * {@code done} only ever rises. The total is not known in advance and is not meant to be: it is
   * what has been taken on so far.
   */
  // Package-private, not private: the rising scale is a promise to whoever draws a bar from
  // this channel, and a promise is worth a test of its own.
  static final class RepairReport {
    private final Progress onProgress;
    private long base;
    private long size;

    RepairReport(Progress onProgress) {
      this.onProgress = onProgress;
    }

    private void emit(long done) {
      if (onProgress != null) {
        onProgress.report("uniq-repair", fits(done), fits(base + size));
      }
    }

    /**
     * The channel carries {@code int}s and the scale is a SUM, so it could in principle outgrow
     * one where a row count never does. Held at the ceiling rather than wrapped: a bar that stops
     * at full is wrong by a little, a bar that goes negative is wrong by everything.
     */
    private static int fits(long value) {
      return value > Integer.MAX_VALUE ? Integer.MAX_VALUE : (int) value;
    }

    /** Take on a step of {@code size} units. Ends the previous one. */
    void step(long next) {
      base += size;
      size = next;
      emit(base);
    }

    /** {@code done} units into the current step. */
    void at(long done) {
      emit(base + done);
    }

    /** Close the phase full, so a watcher sees it end rather than stall. */
    void finish() {
      emit(base + size);
    }
  }

  /**
   * Verification on its own, for a caller holding candidate groups of its own making.
   *
   * <p>At test sizes a real 64-bit collision never happens, so the only way to prove this step
   * does anything is to forge one: rows whose tuples DIFFER, handed over as if their hashes had
   * matched. Nothing may come back.
   */
  static List<Integer> verifyCandidates(List<Resolver> resolvers, List<List<Long>> candidates) {
    return verify(resolvers, candidates, new RepairReport(null), Integer.MAX_VALUE);
  }

  /** Keep only the rows whose tuples GENUINELY repeat, lowest row of each group spared. */
  private static List<Integer> verify(
      List<Resolver> resolvers, List<List<Long>> candidates, RepairReport report, int stopAfter) {
    List<Integer> excess = new ArrayList<>();
    report.step(candidates.size());
    // Reported, because this is where a large run goes quiet: every candidate group costs a
    // tuple recomputed per row to tell a real duplicate from a hash collision, and there can be
    // a hundred thousand of them — tens of seconds between the last sort and the first row.
    int reportEvery = Math.max(1, candidates.size() / 200);
    int done = 0;
    for (List<Long> group : candidates) {
      if (done % reportEvery == 0) {
        report.at(done);
      }
      done++;
      Map<String, List<Integer>> byKey = new HashMap<>();
      for (long row : group) {
        byKey
            .computeIfAbsent(keyAt(resolvers, (int) row), ignored -> new ArrayList<>())
            .add((int) row);
      }
      for (List<Integer> rows : byKey.values()) {
        if (rows.size() < 2) {
          continue; // a hash collision, not a duplicate
        }
        java.util.Collections.sort(rows);
        excess.addAll(rows.subList(1, rows.size()));
      }
      // Past the cap the run falls back to the in-memory engine whatever the exact figure is,
      // and finding it out costs a tuple recomputed per row for every remaining group. On a
      // config that misses the cap by two orders of magnitude — 1,618,803 rows against 20,000 —
      // the reference measured 6.79 s to finish counting against 0.08 s to stop here.
      if (excess.size() > stopAfter) {
        break;
      }
    }
    java.util.Collections.sort(excess);
    return excess;
  }

  private static Iterator<List<Integer>> duplicateGroups(
      List<Resolver> resolvers, int count, Path tmpDir) {
    Iterator<String> records =
        new Iterator<>() {
          private int row;

          @Override
          public boolean hasNext() {
            return row < count;
          }

          @Override
          public String next() {
            if (row >= count) {
              throw new NoSuchElementException();
            }
            int i = row++;
            StringBuilder key = new StringBuilder();
            for (int j = 0; j < resolvers.size(); j++) {
              if (j > 0) {
                key.append(JOIN);
              }
              key.append(resolvers.get(j).valueAt(i));
            }
            key.append(SEP);
            String index = String.valueOf(i);
            key.append("0".repeat(INDEX_WIDTH - index.length())).append(index);
            return key.toString();
          }
        };

    Iterator<String> sorted = ExternalSort.sort(records, 0, tmpDir);
    return new Iterator<>() {
      private String currentKey;
      private List<Integer> group = new ArrayList<>();
      private List<Integer> ready;

      @Override
      public boolean hasNext() {
        while (ready == null && sorted.hasNext()) {
          String record = sorted.next();
          int split = record.lastIndexOf(SEP);
          String key = record.substring(0, split);
          int index = Integer.parseInt(record.substring(split + 1).replaceFirst("^0+(?=\\d)", ""));
          if (!key.equals(currentKey)) {
            if (group.size() >= 2) {
              ready = group;
            }
            group = new ArrayList<>();
            currentKey = key;
          }
          group.add(index);
        }
        if (ready == null && !sorted.hasNext() && group.size() >= 2) {
          ready = group;
          group = new ArrayList<>();
        }
        return ready != null;
      }

      @Override
      public List<Integer> next() {
        if (!hasNext()) {
          throw new NoSuchElementException();
        }
        List<Integer> out = ready;
        ready = null;
        return out;
      }
    };
  }
}
