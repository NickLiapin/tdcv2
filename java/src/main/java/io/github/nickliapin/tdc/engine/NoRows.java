package io.github.nickliapin.tdc.engine;

import java.util.LinkedHashMap;
import java.util.Map;

/**
 * A run of 0 rows, as {@code <before>}, {@code <after>} and {@code <assert that=>} read it.
 *
 * <p>Those are the only readers such a run has, and there is no row for them to read: every column
 * is blank. Without this a streaming column answered for row 1, which the run does not have, and a
 * column held in memory had no cell to give at all.
 */
final class NoRows {

  /** What the built-ins say of it: nothing was counted, and no row is the first. */
  private static final Map<String, String> BUILT_INS =
      Map.of("_count", "0", "_first", "false", "_last", "false", "_total", "0");

  private NoRows() {}

  /** The cell a column shows where a fixture or an assertion asks for one. */
  static String cell(String name) {
    return BUILT_INS.get(name);
  }

  /** The columns of the in-memory engine; none of them is a list. */
  static Map<String, String[]> cells(Iterable<String> names) {
    Map<String, String[]> out = new LinkedHashMap<>();
    for (String name : names) {
      out.put(name, new String[] {cell(name)});
    }
    return out;
  }
}
