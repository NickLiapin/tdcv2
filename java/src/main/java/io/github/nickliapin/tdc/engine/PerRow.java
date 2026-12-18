package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.distribution.Deck;
import io.github.nickliapin.tdc.model.Config;
import io.github.nickliapin.tdc.prng.Permute;
import io.github.nickliapin.tdc.prng.Prng;
import io.github.nickliapin.tdc.prng.Seekable;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.IntToLongFunction;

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
   * What a column's deck gave each row — kept so a child can be numbered the way the streaming
   * engine numbers it: a child's population index inside its parent's subset is its RANK among the
   * rows dealt the same value, not its ordinal among the matching rows.
   */
  record ExactLayout(List<String> values, Map<Integer, Integer> rankByRow) {}

  /**
   * The column a build belongs to: the seed it derives from, its name on the wire, and — when it
   * does not cover every row — the ABSOLUTE row each drawn position belongs to.
   *
   * <p>{@code pops} is the POPULATION index of each drawn position, parallel to {@code rows}, when
   * it is not the position itself — see {@link #popAt}. {@code wholeRun} is set while building a
   * column that takes part in a {@code uniq}: its layouts are then dealt over the positions being
   * built as one whole-run deck rather than in windows (see {@link #layoutDeal}).
   */
  record Stream(
      String seed,
      String id,
      List<Integer> rows,
      boolean oneRow,
      Set<Integer> kept,
      Map<String, Long[]> instants,
      List<Integer> pops,
      boolean wholeRun) {

    /** A stream over a whole column — the ordinary case. */
    Stream(String seed, String id, List<Integer> rows) {
      this(seed, id, rows, false, null, null, null, false);
    }

    Stream(String seed, String id, List<Integer> rows, boolean oneRow) {
      this(seed, id, rows, oneRow, null, null, null, false);
    }

    /** A sequence's own stream over the rows it builds, with their population indices. */
    static Stream of(String seed, String id, Ordered ordered, boolean wholeRun) {
      return new Stream(seed, id, ordered.rows(), false, null, null, ordered.pops(), wholeRun);
    }

    /** The same stream under a different name, keeping the row list and its population indices. */
    Stream named(String other) {
      return new Stream(seed, other, rows, oneRow, kept, instants, pops, wholeRun);
    }

    /**
     * The same stream under another name, over {@code rowsAt} with their population indices — a
     * {@code <mix>} case, a {@code <switch>} branch, a child under a parent. {@code null} pops mean
     * the positions are their own population indices.
     */
    Stream over(String other, List<Integer> rowsAt, List<Integer> popsAt) {
      return new Stream(seed, other, rowsAt, oneRow, kept, instants, popsAt, wholeRun);
    }

    /**
     * The same stream, marked as ONE ROW of a bigger build — a pack generator's body, built for
     * a single row of the column that names it.
     */
    Stream forOneRow() {
      return new Stream(seed, id, rows, true, kept, instants, pops, wholeRun);
    }

    /** The same stream, dealing its layouts whole-run — a column that takes part in a uniq. */
    Stream asWholeRun() {
      return new Stream(seed, id, rows, oneRow, kept, instants, pops, true);
    }

    /**
     * The same stream, keeping only {@code keep} of what it builds — narrowed, never widened.
     *
     * <p>A {@code <switch>} branch that cannot be numbered, a nested switch and an {@code if=}
     * branch are built over the whole run and picked from. A formula or a date offset draws
     * nothing that depends on the other rows, but it CAN fail on one — {@code Y / X} where X is
     * zero — and a refusal on a row nobody keeps is one the streaming engine never raises. So
     * those two compute only these rows. Nothing else reads it.
     */
    Stream keeping(Iterable<Integer> keep) {
      Set<Integer> narrowed = new java.util.HashSet<>();
      for (Integer row : keep) {
        if (kept == null || kept.contains(row)) {
          narrowed.add(row);
        }
      }
      return new Stream(seed, id, rows, oneRow, narrowed, instants, pops, wholeRun);
    }

    /** The same stream, keeping what {@code outer} keeps and reading the instants it reads. */
    Stream inside(Stream outer) {
      return outer == null
          ? this
          : new Stream(seed, id, rows, oneRow, outer.kept, outer.instants, pops, wholeRun);
    }

    /**
     * The same stream, able to read the instants behind the date columns some offset measures
     * from — what a date offset inside a {@code <case>} or an {@code if=} branch reads.
     */
    Stream withInstants(Map<String, Long[]> kept) {
      return new Stream(seed, id, rows, oneRow, this.kept, kept, pops, wholeRun);
    }

    /** Will this build keep {@code row}? */
    boolean keeps(int row) {
      return kept == null || kept.contains(row);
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

    /**
     * The POPULATION index of a drawn position — what a layout deals from, what a counter counts
     * and what a walk steps through.
     *
     * <p>For a column over every row it is the row's position. Inside a subset — a {@code
     * parent=} child, a {@code <mix>} case, a {@code <switch>} branch — it is the row's rank in the
     * deck that chose it, exactly what the streaming engine hands the same cell. Ranks are not the
     * positions 0, 1, 2 … of a compacted subset: the last partial window of the parent's deck
     * leaves gaps, and reading the position instead would make a child's values move whenever the
     * run grew.
     */
    int popAt(int position) {
      if (pops == null) {
        return position;
      }
      return position < pops.size() ? pops.get(position) : position;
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
    if ("exact".equals(gen.attrs().getOrDefault("sample", "").trim())) {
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
    if (row != null && !row.trim().isEmpty()) {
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
    if (stream != null && !(stream.oneRow() && count == 1)) {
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
   * Each position's index in population ORDER, 0 … count − 1: the rank of its population index
   * among all of them. A whole-run deck has exactly {@code count} cards, so it is read at these
   * rather than at the population indices themselves, which skip numbers wherever a windowed
   * parent's last window was only partly dealt. Under a whole-run parent the population indices
   * already are 0 … count − 1, and this returns them unchanged.
   */
  static int[] denseIndexes(List<Integer> pops) {
    Integer[] order = new Integer[pops.size()];
    for (int i = 0; i < order.length; i++) {
      order[i] = i;
    }
    Arrays.sort(
        order,
        (x, y) -> {
          int byPop = Integer.compare(pops.get(x), pops.get(y));
          return byPop != 0 ? byPop : Integer.compare(x, y);
        });
    int[] out = new int[pops.size()];
    for (int rank = 0; rank < order.length; rank++) {
      out[order[rank]] = rank;
    }
    return out;
  }

  /** A deck, and the index each position of a build reads it at. */
  record Deal(Deck deck, IntToLongFunction at) {}

  /**
   * The deck a layout over {@code count} positions deals from, and the index each position reads
   * it at.
   *
   * <p>Windowed, at the population index, everywhere but inside a uniq; there, whole-run over the
   * positions, at their dense index (see {@link #dealsWholeRun}). A listed column, a {@code <mix>}
   * and a number's length groups take their deck from here, so each has one road whichever kind it
   * gets. A weighted choice inside an advanced_regex, repeat lengths and exact quantile sweeps stay
   * windowed even inside a uniq, as in the reference.
   */
  static Deal layoutDeal(Stream stream, int count, long[] weights, Draws draws) {
    if (!dealsWholeRun(stream, count)) {
      return new Deal(
          Deck.of(weights, Permute.key(draws.seed(), draws.id())),
          i -> stream == null ? i : stream.popAt(i));
    }
    int[] dense = stream.pops() != null ? denseIndexes(stream.pops()) : null;
    return new Deal(
        Deck.forWholeRun(count, weights, draws.seed(), draws.id()),
        dense != null ? i -> dense[i] : i -> i);
  }

  /**
   * A list of values dealt from a deck, the way the streaming engine deals it.
   *
   * <p>{@code weights} are the deck's integer weights — a mask's, a pack's line counts, equal ones
   * for a plain list. Row {@code i} gets the value its population index is dealt (see {@link
   * Deck}), so nothing here reads {@code count} except to know how many positions to fill: a
   * longer run deals the same cards to the same rows and more after them.
   *
   * <p>The rank each row got is remembered in {@code layouts} for any child that filters on this
   * column: it is the child's population index, and the streaming engine hands a child exactly that
   * number. Only a column's own deck is remembered — a key drawn from the PRNG names no column.
   */
  static List<String> exactTextLayout(
      List<String> values,
      long[] weights,
      int count,
      Stream stream,
      Map<String, ExactLayout> layouts,
      Prng.Sfc32 prng) {
    List<String> out = new ArrayList<>(Math.max(0, count));
    if (count <= 0) {
      return out;
    }
    Draws draws = layoutDraws(stream, count, prng);
    Deal deal = layoutDeal(stream, count, weights, draws);
    Map<Integer, Integer> rankByRow =
        layouts != null && stream != null && draws.id().equals(stream.id())
            ? new HashMap<>()
            : null;
    for (int i = 0; i < count; i++) {
      Deck.Dealt dealt = deal.deck().rankAt(deal.at().applyAsLong(i));
      out.add(dealt.v() < values.size() ? values.get(dealt.v()) : "");
      if (rankByRow != null) {
        rankByRow.put(stream.rowAt(i), (int) dealt.r());
      }
    }
    if (rankByRow != null) {
      layouts.put(draws.id(), new ExactLayout(List.copyOf(values), rankByRow));
    }
    return out;
  }

  /** A parented column's rows in row order, and each row's population index when it has one. */
  record Ordered(List<Integer> rows, List<Integer> pops) {}

  /**
   * The rows a sequence builds, and the population index of each.
   *
   * <p>For an unparented column that is simply every row, each its own index. For a child it is
   * the rows the parent selected, in row order, each numbered by its RANK in the parent's deck —
   * the number the streaming engine hands the same cell, and one that does not move when the run
   * grows.
   *
   * <p>{@code pops} is left out when the parent kept no deck — a bare {@code parent="Name"} with
   * no value, or a parent the streaming engine would refuse as a parent anyway — and the child is
   * then numbered by its ordinal in row order, which a longer run only extends.
   */
  static Ordered orderedRows(String parent, boolean[] mask, Map<String, ExactLayout> layouts) {
    List<Integer> rows = rowsOf(mask);
    if (parent == null) {
      return new Ordered(rows, null);
    }
    int dot = parent.indexOf('.');
    if (dot < 0) {
      return new Ordered(rows, null);
    }
    ExactLayout plan = layouts.get(parent.substring(0, dot));
    if (plan == null || !plan.values().contains(parent.substring(dot + 1))) {
      return new Ordered(rows, null);
    }
    return new Ordered(rows, subsetRanks(rows, plan));
  }

  /**
   * Drop the decks a compound's fields were dealt from once {@code <distinct>} or {@code
   * uniq="true"} has rearranged them: a deck no longer says which row holds which value, so a
   * {@code <switch on="P.g">} must not be numbered by it. The streaming engine never advertises
   * such a field as a parent either ({@code StreamEngine#advertiseFields}).
   */
  static void forgetFieldLayouts(
      Config.SequenceSpec spec, Iterable<String> fieldNames, Map<String, ExactLayout> layouts) {
    if (layouts == null || (spec.distinctGroups() == null && !spec.uniq())) {
      return;
    }
    for (String name : fieldNames) {
      layouts.remove(spec.name() + "." + name);
    }
  }

  /** Each row's rank in a deck, or {@code null} when the deck never dealt one of them. */
  static List<Integer> subsetRanks(List<Integer> rows, ExactLayout plan) {
    List<Integer> pops = new ArrayList<>(rows.size());
    for (int row : rows) {
      Integer rank = plan.rankByRow().get(row);
      if (rank == null) {
        return null;
      }
      pops.add(rank);
    }
    return pops;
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
