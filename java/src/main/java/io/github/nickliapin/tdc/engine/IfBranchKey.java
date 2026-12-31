package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.expr.Chain;
import io.github.nickliapin.tdc.expr.Evaluate;
import io.github.nickliapin.tdc.expr.Expr;
import io.github.nickliapin.tdc.model.Config;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Set;
import java.util.function.Function;
import java.util.function.Predicate;

/**
 * Which {@code if=} branches are decided by the values of one list. The port of the reference's
 * {@code sequence/if-branch-key.ts}.
 *
 * <p>{@code <gen if="G == 'Male'">} takes the rows a {@code <case is="Male">} would, and {@code
 * if="G != 'a'"} the rows of {@code is="b|c"}. Such a branch's rows are counted from the subject's
 * deck, one window at a time, which is what lets a run split over {@code --jobs} start in the
 * middle. Every other branch — a condition on two columns, on a number, a function call — has its
 * rows counted from the first one. Both give the same numbers; only the cost differs.
 */
final class IfBranchKey {

  private IfBranchKey() {}

  /** The column that decides a branch, and the values of it whose rows the branch takes. */
  record Taken(String on, Set<String> values) {}

  /**
   * The values branch {@code k} takes, or {@code null} when no single list decides it.
   *
   * <p>Branch {@code k} and every branch before it must each test ONE column — the same one for
   * all of them — against literals and bare words only: {@code G == 'Male'}, {@code G === Male},
   * {@code G.Male}, {@code G != 'Female'}. No function call, no second column. A branch with no
   * {@code if=} tests nothing and takes what the ones before it left. The column must be a list
   * whose values {@code valuesOf} knows. The branch then takes the values for which no earlier
   * condition holds and its own does; those are found by asking the conditions themselves, so
   * every operator keeps its meaning ({@code '1' == '01'} is true).
   *
   * <p>{@code isColumn} says which names are columns rather than bare words: the columns declared
   * before this one.
   */
  static Taken valuesTaken(
      List<Config.Branch> branches,
      int k,
      Function<String, List<String>> valuesOf,
      Predicate<String> isColumn) {
    // A built-in (`_count`, `_first` …) changes from row to row like any column.
    Predicate<String> columnLike = name -> name.startsWith("_") || isColumn.test(name);
    String on = null;
    for (int j = 0; j <= k; j++) {
      String condition = branches.get(j).ifExpr();
      if (condition == null) {
        continue;
      }
      String subject = conditionSubject(condition, columnLike);
      if (subject == null || (on != null && !subject.equals(on))) {
        return null;
      }
      on = subject;
    }
    if (on == null) {
      return null;
    }
    List<String> values = valuesOf.apply(on);
    if (values == null) {
      return null;
    }

    String column = on;
    Set<String> taken = new LinkedHashSet<>();
    for (String value : new LinkedHashSet<>(values)) {
      Evaluate.Scope scope =
          new Evaluate.Scope() {
            @Override
            public boolean has(String name) {
              return name.equals(column);
            }

            @Override
            public String value(String name) {
              return value;
            }
          };
      int winner = -1;
      try {
        for (int j = 0; j <= k && winner < 0; j++) {
          String condition = branches.get(j).ifExpr();
          if (condition == null || Evaluate.asCondition(condition, scope)) {
            winner = j;
          }
        }
      } catch (RuntimeException e) {
        // A condition that fails on a value (`G % 0 == 1`) fails on the rows too, where the error
        // is reported.
        return null;
      }
      if (winner == k) {
        taken.add(value);
      }
    }
    return new Taken(column, taken);
  }

  /** The one column a condition reads, or null when it reads none, several, or calls a function. */
  private static String conditionSubject(String condition, Predicate<String> isColumn) {
    Expr node;
    try {
      node = Expr.parse(condition);
    } catch (RuntimeException e) {
      return null;
    }
    Set<String> columns = new LinkedHashSet<>();
    if (!collectColumns(node, isColumn, columns) || columns.size() != 1) {
      return null;
    }
    return columns.iterator().next();
  }

  /**
   * Add every column {@code node} reads to {@code out}. False for anything but literals, names,
   * dotted names and operators — a function call, a list, a ternary, a subscript.
   *
   * <p>A dotted name is a column of its own when one is declared by that name (a compound's
   * field); otherwise it is {@code Base.Value}, which reads {@code Base}.
   */
  private static boolean collectColumns(Expr node, Predicate<String> isColumn, Set<String> out) {
    if (node instanceof Expr.Num
        || node instanceof Expr.Int
        || node instanceof Expr.Str
        || node instanceof Expr.Bool
        || node instanceof Expr.Null) {
      return true;
    }
    if (node instanceof Expr.Name name) {
      if (isColumn.test(name.value())) {
        out.add(name.value());
      }
      return true;
    }
    if (node instanceof Expr.Member member) {
      String name = member.dotted();
      int dot = name.indexOf('.');
      String base = dot < 0 ? name : name.substring(0, dot);
      if (isColumn.test(name)) {
        out.add(name);
      } else if (isColumn.test(base)) {
        out.add(base);
      }
      return true;
    }
    if (node instanceof Expr.Binary binary) {
      Chain chain = Chain.of(binary);
      return collectColumns(chain.first(), isColumn, out)
          && chain.operators().stream()
              .allMatch(next -> collectColumns(next.right(), isColumn, out));
    }
    if (node instanceof Expr.Unary unary) {
      return collectColumns(unary.operand(), isColumn, out);
    }
    return false;
  }
}
