package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.distribution.Deck;
import io.github.nickliapin.tdc.generators.Repeat;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.prng.Permute;
import io.github.nickliapin.tdc.prng.Prng;
import io.github.nickliapin.tdc.prng.Seekable;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.Function;
import java.util.function.IntFunction;

/**
 * How the in-memory engine derives a column the way the streaming engine does.
 *
 * <p>The two engines were built on different ideas of randomness. Engine 1 threaded one PRNG
 * through every sequence in declaration order, so a column's values depended on how many draws the
 * columns before it had made; engines 2 and 3 derive each cell from {@code (seed, streamId, row)}
 * and are independent of one another. Two architectures, and no seed could ever make them agree.
 *
 * <p>This is engine 1 adopting the second scheme — the port of the reference's {@code
 * sequence/per-row.ts}, with the same names so the two can be read side by side. A column's
 * identity travels beside it as a {@link Stream}; absent, everything falls back to the sequential
 * PRNG, which is what an inline generator or a nested pack body wants.
 */
final class PerRow {

  /**
   * Generators whose value for a row depends on nothing but that row.
   *
   * <p>A generator is off this list when its column is a PLAN rather than a series of draws. {@code
   * text} is the clearest case: even an UNWEIGHTED list is dealt from a deck of equal weights,
   * never picked independently per row, so {@link #exactTextLayout} handles it instead.
   * The rest are conditional and checked in {@link #perRowBuildable}.
   */
  static final Set<String> PER_ROW_TYPES =
      Set.of("number", "regex", "symbol", "date", "template", "file", "advanced_regex");

  /**
   * Types the streaming engine builds INLINE — it reads the row's position rather than deriving a
   * value from the row — and whose {@code anomaly=}/{@code missing=} draws it therefore takes from
   * dedicated {@code #anom} and {@code #miss} streams instead of from the generator's own.
   */
  static final Set<String> INLINE_ANOMALY_TYPES =
      Set.of("text", "increment", "decrement", "timeseries", "pattern");

  private PerRow() {}

  /**
   * Whether a build takes its {@code anomaly=}/{@code missing=} draws off the column's {@code
   * #anom} and {@code #miss} streams, keyed by the row, rather than off the PRNG it was handed.
   *
   * <p>The inline types always do. So does every column built WHOLE — a pack, a file, a share
   * declared inside a pack body, a number's length groups, a walk in order — because the streaming
   * engines lay those out and then apply both modifiers on the keyed streams, a row at a time.
   * Drawn off the running PRNG here instead, one seed blanked and spiked different rows depending
   * on the engine. Only a one-row build draws them off its own PRNG: that PRNG is the row's
   * seekable stream, which is exactly what the streaming engines hand the same build.
   *
   * <p>An http column is the exception that is not laid out: the streaming engines resolve it a
   * row at a time through the one-row build, so its modifiers follow that build's stream.
   */
  static boolean keysModifierDraws(Config.Gen gen, Stream stream) {
    if (stream == null || stream.seed() == null || stream.id() == null) {
      return false;
    }
    if (INLINE_ANOMALY_TYPES.contains(gen.type())) {
      return true;
    }
    return !stream.oneRow() && !"http".equals(gen.type());
  }

  /**
   * What every stream of one sequence shares: the seed, and how the build it belongs to lays values
   * out.
   *
   * @param wholeRun the sequence takes part in a {@code uniq}, so it is dealt over the whole run
   * @param oneRow the build is ONE ROW of a bigger one: the body of a pack generator, asked for a
   *     single row of the column that names it
   * @param joint the decks dealt together, by the stream each belongs to ({@link DistinctShares})
   */
  record Keys(String seed, boolean wholeRun, boolean oneRow, Map<String, Deck> joint) {

    Stream stream(String id, List<Integer> rows) {
      return new Stream(seed, id, rows, oneRow, null, wholeRun, null, null, joint);
    }
  }

  /**
   * The column a build belongs to: the seed it derives from, its name on the wire, and — when it
   * does not cover every row — the ABSOLUTE row each drawn position belongs to.
   *
   * <p>The rows come in the order of the file, so a position IS the row's number in its group:
   * what a deck deals by, a counter counts by, a walk steps by. The streaming engines count the
   * same rows to the same number ({@link StreamDomain}), and a longer run only extends the list.
   *
   * <p>{@code wholeRun} is set while building a column that takes part in a {@code uniq}: its
   * layouts are then dealt over the positions being built as one whole-run deck rather than in
   * windows (see {@link #layoutDeck}).
   *
   * <p>{@code id} is null for a build off a PRNG of its own: one row — see {@link #oneRow(String,
   * String, int)}, where {@code column} says which stream that PRNG came from — or a column drawn
   * again, see {@link #redrawn}.
   *
   * <p>{@code lengths} are the lengths of a {@code repeat=} column, by position, when something
   * wider than this build dealt them: the rows of one address of a <code>${{…}}</code> template
   * share the lengths of the whole column. Null otherwise, and no other build inherits them.
   *
   * <p>{@code joint} are the decks a {@code <distinct>} dealt together, by stream: a layout on one
   * of those streams is dealt from the deck here.
   */
  record Stream(
      String seed,
      String id,
      List<Integer> rows,
      boolean oneRow,
      Function<String, IntFunction<Long>> instants,
      boolean wholeRun,
      String column,
      Repeat.Deal lengths,
      Map<String, Deck> joint) {

    private Stream(
        String seed,
        String id,
        List<Integer> rows,
        boolean oneRow,
        Function<String, IntFunction<Long>> instants,
        boolean wholeRun,
        String column) {
      this(seed, id, rows, oneRow, instants, wholeRun, column, null, Map.of());
    }

    /** A stream over a whole column — the ordinary case. */
    Stream(String seed, String id, List<Integer> rows) {
      this(seed, id, rows, false, null, false, null);
    }

    /** A sequence's own stream over the rows it builds. */
    static Stream of(String seed, String id, List<Integer> rows, boolean wholeRun) {
      return new Stream(seed, id, rows, false, null, wholeRun, null);
    }

    /**
     * One value on one row, drawn off a PRNG the caller took from the stream {@code column}: the
     * cell of a streaming column, or the replacement a {@code <distinct>} redraws.
     *
     * <p>It has no name of its own, so nothing is laid out over a column of one — a deck keyed by
     * the column would hand back the very value being replaced. The row stays named, because a
     * generator may read other columns on it ({@code missing_when=}, a distribution's parameter),
     * and so does the stream, because a pack generator seeds its body from it.
     */
    static Stream oneRow(String seed, String column, int row) {
      return new Stream(seed, null, List.of(row), true, null, false, column);
    }

    /**
     * A whole column of a {@code uniq} drawn afresh, off a PRNG the caller holds.
     *
     * <p>It has no name either: keyed by the column, every redraw would lay out the arrangement
     * that has just been refused. What it keeps is that its shares are exact over the run, as
     * they were in the first draw — windowed, they are exact only on each window, and a run that
     * ends inside one can miss a combination the config allows. It keeps its rows too: a field
     * that reads a column reads it there, not on the first rows of the run.
     */
    static Stream redrawn(List<Integer> rows) {
      return new Stream(null, null, rows, false, null, true, null);
    }

    /** A build with no column of its own, over positions that are the rows. */
    static Stream unnamed() {
      return new Stream(null, null, null, false, null, false, null);
    }

    /**
     * The rows of one address of a <code>${{…}}</code> template: {@code other} is the stream they
     * are drawn on, {@code dealt} what the whole column dealt them of its lengths.
     */
    Stream ofAddress(String other, List<Integer> rowsAt, Repeat.Deal dealt) {
      return new Stream(seed, other, rowsAt, oneRow, instants, wholeRun, column, dealt, joint);
    }

    /** What a pack body is seeded from and a message names: the column this build is for. */
    String builtFor() {
      return column != null ? column : id;
    }

    /** The same stream under a different name, keeping the row list. */
    Stream named(String other) {
      return new Stream(seed, other, rows, oneRow, instants, wholeRun, column, null, joint);
    }

    /** Part {@code p} of a {@code <case>}: a stream of its own, where the case has a name. */
    Stream part(int p) {
      return id == null ? this : named(id + "#p" + p);
    }

    /**
     * The same stream under another name, over {@code rowsAt} — a {@code <mix>} case, a {@code
     * <switch>} branch, an {@code if=} branch.
     */
    Stream over(String other, List<Integer> rowsAt) {
      return new Stream(seed, other, rowsAt, oneRow, instants, wholeRun, column, null, joint);
    }

    /**
     * The same stream, marked as ONE ROW of a bigger build — a pack generator's body, built for
     * a single row of the column that names it.
     */
    Stream forOneRow() {
      return new Stream(seed, id, rows, true, instants, wholeRun, column, null, joint);
    }

    /**
     * The same stream, able to read the instants behind the date columns some offset measures
     * from — what a date offset inside a {@code <case>} or an {@code if=} branch reads.
     */
    Stream withInstants(Function<String, IntFunction<Long>> kept) {
      return new Stream(seed, id, rows, oneRow, kept, wholeRun, column, null, joint);
    }

    /**
     * The absolute row a drawn position belongs to.
     *
     * <p>Random draws are keyed by the row, and so is a time axis (timeseries, a pattern
     * stretched over the run), whose row 7 is row 7 of the run whichever subset produced it.
     */
    int rowAt(int position) {
      if (rows == null) {
        return position;
      }
      return position < rows.size() ? rows.get(position) : position;
    }
  }

  /** The absolute rows a mask lets through, in row order. */
  static List<Integer> rowsOf(boolean[] mask) {
    List<Integer> rows = new ArrayList<>();
    for (int i = 0; i < mask.length; i++) {
      if (mask[i]) {
        rows.add(i);
      }
    }
    return rows;
  }

  /**
   * Can this generator be built row by row?
   *
   * <p>A one-row build is refused, and only that: {@code oneRow} says we are ALREADY inside one,
   * not that this column happens to hold a single row. The test used to be {@code count <= 1},
   * which refused a genuine one-row column too — a run of {@code count="1"}, or a {@code <mix>}
   * case whose quota came to a single row. Those fell back to the threaded PRNG while the
   * streaming engines drew from the seekable stream, so one config produced two different
   * datasets depending on which engine ran it.
   *
   * <p>{@code weighted} and {@code wholeColumn} are decided by the caller, which is the only place
   * that can reach the pack registry without this class depending on it.
   */
  static boolean perRowBuildable(
      Config.Gen gen, int count, boolean weighted, boolean wholeColumn, boolean oneRow) {
    // `sample="exact"` on a quantile read is a PLAN too: every row takes its own point on the
    // sorted sample, and which point follows from a scatter over the whole column. Built a row at
    // a time it would see a count of one and hand every row the median.
    if ("exact".equals(Whitespace.trim(gen.attrs().getOrDefault("sample", "")))) {
      return false;
    }
    if (count == 0 || oneRow || !PER_ROW_TYPES.contains(gen.type())) {
      return false;
    }
    Map<String, String> attrs = gen.attrs();

    // order="sequential" reads the position, never the randomness.
    if ("sequential".equals(attrs.get("order"))) {
      return false;
    }
    // A weighted file column and a pack that declares shares are both exact quotas over the whole
    // column: the streaming engine lays them out the way it lays out weighted text.
    if (attrs.containsKey("weight") || weighted || wholeColumn) {
      return false;
    }
    // `row=` links several columns to ONE row of a file. That choice belongs to the row as a
    // whole, not to any single column reading from it.
    String row = attrs.get("row");
    if (row != null && !Whitespace.trim(row).isEmpty()) {
      return false;
    }
    // `percent=` on ANY type, not just text: a number can apportion its LENGTH groups the same
    // exact way (length="2,10-12" percent="85,15").
    if (attrs.containsKey("percent")) {
      return false;
    }
    // `repeat=` apportions the LENGTHS exactly across the column. That plan is separate, and
    // taking this path would skip it.
    return !attrs.containsKey("repeat");
  }

  /** The seed and stream a layout is keyed by. */
  record Draws(String seed, String id) {}

  /**
   * The seed and stream a layout is keyed by.
   *
   * <p>A column's own, when the build has one and covers more than a single row — the same pair
   * the streaming engine keys the same column by, so both deal the same deck. A build that has no
   * column of its own (an inline generator inside a pack body) or that is building ONE row draws a
   * key from its own PRNG instead.
   *
   * <p>The one-row case is the one that matters. A per-row build hands every row the column's
   * identity and a count of one; keyed by the column, every row would read card 0 of the same
   * window and get the same value. Drawn from the row's own stream, the key is the row's, and a
   * deck dealt once is an exactly weighted pick. An sfc32 draw is a 32-bit integer over 2^32, so
   * the drawn seed is that integer exactly.
   */
  static Draws layoutDraws(Stream stream, int count, Prng.Sfc32 prng) {
    if (stream != null && stream.id() != null && !(stream.oneRow() && count == 1)) {
      return new Draws(stream.seed(), stream.id());
    }
    return new Draws(Long.toString(drawnKey(prng)), "#drawn");
  }

  /** One draw as the 32-bit integer behind it — a deck key taken from a PRNG. */
  static long drawnKey(Prng.Sfc32 prng) {
    return (long) Math.floor(prng.next() * 4294967296.0);
  }

  /**
   * Whether a layout over {@code count} positions of this build is dealt whole-run: only inside a
   * uniq, and never for a ONE-ROW build — a row built on its own is a pick, and a whole-run deck of
   * one card would hand every such row the largest share.
   */
  static boolean dealsWholeRun(Stream stream, int count) {
    return stream != null && stream.wholeRun() && !(stream.oneRow() && count == 1);
  }

  /**
   * The deck a layout over {@code count} positions deals from, read at the positions.
   *
   * <p>Windowed everywhere but inside a uniq; there, whole-run over the positions (see {@link
   * #dealsWholeRun}). A member of a {@code <distinct>} takes the deck its group was dealt. A listed
   * column, a {@code <mix>} and a number's length groups take their deck from here, so each has one
   * road whichever kind it gets. A weighted choice inside an advanced_regex, repeat lengths and
   * exact quantile sweeps stay windowed even inside a uniq, as in the reference.
   */
  static Deck layoutDeck(Stream stream, int count, long[] weights, Draws draws) {
    if (dealsWholeRun(stream, count)) {
      return Deck.forWholeRun(count, weights, draws.seed(), draws.id());
    }
    Deck joint = stream == null ? null : stream.joint().get(draws.id());
    return joint != null ? joint : Deck.of(weights, Permute.key(draws.seed(), draws.id()));
  }

  /**
   * A list of values dealt from a deck, the way the streaming engine deals it.
   *
   * <p>{@code weights} are the deck's integer weights — a mask's, a pack's line counts, equal ones
   * for a plain list. Position {@code i} gets the card its number is dealt (see {@link Deck}), so
   * nothing here reads {@code count} except to know how many positions to fill: a longer run deals
   * the same cards to the same rows and more after them.
   */
  static List<String> exactTextLayout(
      List<String> values, long[] weights, int count, Stream stream, Prng.Sfc32 prng) {
    List<String> out = new ArrayList<>(Math.max(0, count));
    if (count <= 0) {
      return out;
    }
    Deck deck = layoutDeck(stream, count, weights, layoutDraws(stream, count, prng));
    for (int i = 0; i < count; i++) {
      int v = deck.categoryAt(i);
      out.add(v < values.size() ? values.get(v) : "");
    }
    return out;
  }

  /** The uniform of {@code row} on one of the column's own purpose streams ({@code #anom}, {@code #miss}). */
  static double purposeDraw(Stream stream, String purpose, int row) {
    return Seekable.uniforms(stream.seed(), stream.id() + purpose, row, 1)[0];
  }

  /** The generator a single row draws from. */
  static Prng.Sfc32 rowGenerator(Stream stream, int row) {
    return Seekable.generator(stream.seed(), stream.id(), row);
  }
}
