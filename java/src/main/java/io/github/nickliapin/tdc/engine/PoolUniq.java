package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.sequence.DistinctRepair;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;

/**
 * {@code <uniq>} around references to one pool: no two rows take the same combination of members.
 *
 * <p>A pick holds no share, so a row that repeats an earlier one may take any other members that
 * the {@code filter=} of each reference lets through there. The picks used to trade rows, as the
 * values of a list do, and a row was handed a member its own filter had refused.
 *
 * <ol>
 *   <li>A row that repeats an earlier one draws again, a thousand times at most.
 *   <li>By then nearly everything it may have is taken. It gets the first combination that is still
 *       free, or the one of a row that can move on to another (an augmenting path of a bipartite
 *       matching). So a run is refused only when there are too few combinations for its rows.
 * </ol>
 *
 * <p>A combination is the member each reference takes on the row, -1 where it has none.
 */
final class PoolUniq {

  /** The rows of a group, and what each of them may have. */
  interface Rows {

    int count();

    /**
     * What row {@code k} draws, attempt 0 being its plain draw; null when a filter lets none
     * through.
     */
    List<Integer> draw(int k, int attempt);

    /** Every combination row {@code k} may have. */
    List<List<Integer>> every(int k);

    /** Rows of one kind may have the same combinations. */
    Object kind(int k);
  }

  /**
   * What the rows of one kind may have, and the place of the first that nobody holds. Nothing taken
   * is ever given back, so the place only grows.
   */
  private static final class Kind {
    final List<List<Integer>> every;
    int next;

    Kind(List<List<Integer>> every) {
      this.every = every;
    }
  }

  private final Rows rows;
  private final List<List<Integer>> picks = new ArrayList<>();
  private final Map<List<Integer>, Integer> holders = new HashMap<>();
  private final Map<Object, Kind> kinds = new HashMap<>();

  /** The kinds that hold everything they may have, as does every row they could ask to move on. */
  private final Set<Object> full = new HashSet<>();

  private int placed;

  PoolUniq(Rows rows) {
    this.rows = rows;
    List<Integer> repeated = new ArrayList<>();
    for (int k = 0; k < rows.count(); k++) {
      List<Integer> first = rows.draw(k, 0);
      picks.add(first);
      if (holders.putIfAbsent(first, k) != null) {
        repeated.add(k);
      }
    }
    placed = rows.count() - repeated.size();
    for (int k : repeated) {
      if (!full.contains(rows.kind(k)) && (drawAgain(k) || makeRoom(k))) {
        placed++;
      }
    }
  }

  List<Integer> of(int k) {
    return picks.get(k);
  }

  /** How many rows have a combination of their own: all of them, or as many as there can be. */
  int placed() {
    return placed;
  }

  private void take(int k, List<Integer> taken) {
    picks.set(k, taken);
    holders.put(taken, k);
  }

  private boolean drawAgain(int k) {
    for (int attempt = 1; attempt <= DistinctRepair.FUSE; attempt++) {
      List<Integer> drawn = rows.draw(k, attempt);
      if (drawn != null && !holders.containsKey(drawn)) {
        take(k, drawn);
        return true;
      }
    }
    return false;
  }

  private boolean makeRoom(int k) {
    // Which row would take a combination, were it given up.
    Map<List<Integer>, Integer> askedBy = new HashMap<>();
    Set<Object> seen = new HashSet<>();
    List<Integer> queue = new ArrayList<>(List.of(k));
    for (int at = 0; at < queue.size(); at++) {
      int asked = queue.get(at);
      Object name = rows.kind(asked);
      if (full.contains(name) || !seen.add(name)) {
        continue;
      }
      Kind kind = kinds.computeIfAbsent(name, unknown -> new Kind(rows.every(asked)));
      while (kind.next < kind.every.size() && holders.containsKey(kind.every.get(kind.next))) {
        kind.next++;
      }
      if (kind.next < kind.every.size()) {
        handOn(k, asked, kind.every.get(kind.next), askedBy);
        return true;
      }
      for (List<Integer> one : kind.every) {
        if (askedBy.putIfAbsent(one, asked) == null) {
          queue.add(holders.get(one));
        }
      }
    }
    full.addAll(seen);
    return false;
  }

  /** Each row on the way hands what it held to the one that asked for it. */
  private void handOn(int k, int from, List<Integer> free, Map<List<Integer>, Integer> askedBy) {
    int row = from;
    List<Integer> given = free;
    while (true) {
      List<Integer> held = picks.get(row);
      take(row, given);
      if (row == k) {
        return;
      }
      row = askedBy.get(held);
      given = held;
    }
  }
}
