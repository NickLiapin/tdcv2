package io.github.nickliapin.tdc.engine;

import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;

/**
 * Where the builder of one sequence puts the dates of its cells: those of the sequence's own value
 * and of each named field, and only of the ones measured from (see {@link Instants}).
 */
final class DateKeeper {

  private final Set<String> columns;
  private final String name;
  private List<Long> value;
  private final Map<String, List<Long>> fields = new LinkedHashMap<>();

  DateKeeper(Set<String> columns, String name) {
    this.columns = columns;
    this.name = name;
  }

  /** The list to hand the generator that makes the sequence's own value; null to keep nothing. */
  List<Long> ofValue() {
    value = Instants.collect(columns.contains(name));
    return value;
  }

  /** The list to hand a named field's generator; null to keep nothing. */
  List<Long> ofField(String field) {
    if (!columns.contains(name + "." + field)) {
      return null;
    }
    List<Long> dates = new ArrayList<>();
    fields.put(field, dates);
    return dates;
  }

  /** The dates of each named field that keeps them, one per row built. */
  Map<String, List<Long>> fields() {
    return fields;
  }

  /** Publish what was kept beside the columns of the rows built. */
  void publish(Map<String, Long[]> instants, List<Integer> rows, int count) {
    if (value != null) {
      instants.put(name, Instants.over(rows, value, count));
    }
    fields.forEach(
        (field, dates) -> instants.put(name + "." + field, Instants.over(rows, dates, count)));
  }
}
