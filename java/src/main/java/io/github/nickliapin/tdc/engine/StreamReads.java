package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.engine.StreamEngine.Column;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.function.BiFunction;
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
  private final BiFunction<String, String, List<String>> elementsOf;

  private final MemoryEngine.Siblings siblings;

  /**
   * @param items a list column's elements on a row, or {@code null} for any other column
   * @param elementsOf the same, taken out of the text of its cell
   */
  StreamReads(
      Function<String, Column> columns,
      Function<String, IntFunction<Long>> instants,
      BiFunction<String, Integer, List<String>> items,
      BiFunction<String, String, List<String>> elementsOf) {
    this.columns = columns;
    this.instants = instants;
    this.elementsOf = elementsOf;
    this.siblings = new MemoryEngine.Siblings(this::has, this::valueAt, items);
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
    for (String member : members) {
      for (String name : List.of(member, DrawnValues.nameOf(member))) {
        Column column = columns.apply(name);
        if (column != null) {
          drawn.put(name, column);
          dates.put(name, instants.apply(name));
        }
      }
    }
    return new StreamReads(
        name -> drawn.containsKey(name) ? drawn.get(name) : columns.apply(name),
        name -> drawn.containsKey(name) ? dates.get(name) : instants.apply(name),
        (name, row) ->
            drawn.containsKey(name)
                ? elementsOf.apply(name, drawn.get(name).valueAt(row))
                : siblings.items().apply(name, row),
        elementsOf);
  }
}
