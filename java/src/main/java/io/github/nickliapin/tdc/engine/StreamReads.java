package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.engine.StreamEngine.Column;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.function.Function;
import java.util.function.IntFunction;

/**
 * Where a streaming build reads the columns beside it, by name and row: the registry of the run, or
 * a view of it for the member of a {@code <distinct>} or a {@code <uniq>}.
 *
 * <p>Every answer is looked up when a row asks, so a column a later pass repairs is read as that
 * pass left it.
 */
final class StreamReads {

  private final Function<String, Column> columns;
  private final Function<String, IntFunction<Long>> instants;
  private final Function<String, IntFunction<List<String>>> items;

  private final MemoryEngine.Siblings siblings;

  /**
   * @param items the elements by row of a column that can hold a list, or {@code null} for any
   *     other column
   */
  StreamReads(
      Function<String, Column> columns,
      Function<String, IntFunction<Long>> instants,
      Function<String, IntFunction<List<String>>> items) {
    this.columns = columns;
    this.instants = instants;
    this.items = items;
    this.siblings = new MemoryEngine.Siblings(this::has, this::valueAt, this::itemsAt);
  }

  boolean has(String name) {
    return columns.apply(name) != null;
  }

  Column column(String name) {
    return columns.apply(name);
  }

  String valueAt(String name, int row) {
    Column column = columns.apply(name);
    return column == null ? null : column.valueAt(row);
  }

  /** {@code name}'s elements on a row when it can hold a list, or {@code null}. */
  private List<String> itemsAt(String name, int row) {
    IntFunction<List<String>> elements = items.apply(name);
    return elements == null ? null : elements.apply(row);
  }

  /** The instants behind {@code name}'s dates, or {@code null} when it keeps none. */
  IntFunction<Long> instantsOf(String name) {
    return instants.apply(name);
  }

  /** The same reads, as the seam the in-memory engine's builders take. */
  MemoryEngine.Siblings siblings() {
    return siblings;
  }

  /**
   * The registry as a member of an env-level {@code <distinct>} or {@code <uniq>} reads it: its
   * fellow members as they stand now, before the group moves or repairs them, and every other
   * column as it is when asked. A settled cell is worked out from all the members, so a member that
   * read a settled one would wait for itself.
   */
  StreamReads beforeTheGroup(List<String> members) {
    Map<String, Column> drawn = new HashMap<>();
    Map<String, IntFunction<Long>> dates = new HashMap<>();
    Map<String, IntFunction<List<String>>> elements = new HashMap<>();
    for (String member : members) {
      for (String name : List.of(member, DrawnValues.nameOf(member))) {
        Column column = columns.apply(name);
        if (column != null) {
          drawn.put(name, column);
          dates.put(name, instants.apply(name));
          elements.put(name, items.apply(name));
        }
      }
    }
    return new StreamReads(
        name -> drawn.containsKey(name) ? drawn.get(name) : columns.apply(name),
        name -> drawn.containsKey(name) ? dates.get(name) : instants.apply(name),
        name -> drawn.containsKey(name) ? elements.get(name) : items.apply(name));
  }
}
