package io.github.nickliapin.tdc.engine;

import java.util.ArrayList;
import java.util.Collection;
import java.util.List;
import java.util.function.Function;

/**
 * What a cell, or every cell of a group, answers to on its row — see {@link BoundColumns}.
 *
 * @param columns columns, by their value on the row
 * @param conditions conditions of {@code missing_when=}, by their truth on the row
 * @param tested the columns those conditions read
 * @param own the cell belongs to its row, whatever stands beside it
 */
record RowTies(List<String> columns, List<String> conditions, List<String> tested, boolean own) {

  /** What a row answers to one tie with; {@code k} is its place among the rows of the uniq. */
  interface Answer {
    String of(int row, int k);
  }

  /** Everything the ties of several cells name, each once. */
  static RowTies merged(Collection<RowTies> ties) {
    return new RowTies(
        once(ties, RowTies::columns),
        once(ties, RowTies::conditions),
        once(ties, RowTies::tested),
        ties.stream().anyMatch(RowTies::own));
  }

  private static List<String> once(
      Collection<RowTies> ties, Function<RowTies, List<String>> names) {
    return ties.stream().map(names).flatMap(List::stream).distinct().toList();
  }

  /** The same, answering to the column {@code name} as well. */
  RowTies with(String name) {
    List<String> more = new ArrayList<>(columns);
    if (!more.contains(name)) {
      more.add(name);
    }
    return new RowTies(more, conditions, tested, own);
  }

  /**
   * Which rows may trade: those of one key. {@code null} when there is nothing to agree on.
   *
   * <p>Each answer is written behind its length: a drawn value may hold any separator anyone could
   * pick, and no key can be mistaken for {@link ExactUniq#OUTSIDE_BLOCK}.
   *
   * @param beside answers of columns the registry does not hold yet
   */
  Answer key(MemoryEngine.Siblings registry, List<Answer> beside) {
    List<Answer> answers = new ArrayList<>();
    for (String name : columns) {
      answers.add((row, k) -> registry.at().apply(name, row));
    }
    for (String when : conditions) {
      answers.add(
          (row, k) -> String.valueOf(MemoryEngine.missingRowEligible(when, registry, row, "")));
    }
    answers.addAll(beside);
    if (answers.isEmpty()) {
      return null;
    }
    return (row, k) -> {
      StringBuilder key = new StringBuilder();
      for (Answer answer : answers) {
        // A row the column has no value on takes the branch an empty one takes, so the two stand in
        // one block.
        String text = answer.of(row, k);
        text = text == null ? "" : text;
        key.append(text.length()).append(':').append(text);
      }
      return key.toString();
    };
  }
}
