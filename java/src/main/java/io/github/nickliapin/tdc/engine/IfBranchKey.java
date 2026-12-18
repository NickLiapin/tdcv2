package io.github.nickliapin.tdc.engine;

import io.github.nickliapin.tdc.expr.Evaluate;
import io.github.nickliapin.tdc.expr.Expr;
import io.github.nickliapin.tdc.generators.AdvancedRegexGen;
import io.github.nickliapin.tdc.model.Config;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Set;
import java.util.function.Function;
import java.util.function.Predicate;

/**
 * Which {@code if=} branches are a single value's rows — the subset a {@code <switch>} case keyed
 * on one value, or {@code parent="G.Male"}, names.
 *
 * <p>Such a branch can be numbered a row at a time, by the row's rank in the subject's deck, so a
 * share inside it is exact on every engine and still streams. Every other branch's rows are an
 * intersection or a union the streaming engines cannot number; a share there is counted in row
 * order by the in-memory engine, and the router sends the config to it.
 *
 * <p>The in-memory engine, the streaming engine and the router all ask this one class, so they
 * cannot disagree about which branch is which. The port of the reference's {@code
 * sequence/if-branch-key.ts}.
 */
final class IfBranchKey {

  private IfBranchKey() {}

  /** The column a branch tests and the one value of it whose rows the branch takes. */
  record Key(String on, String key) {}

  /**
   * The value branch {@code k} is keyed on, or {@code null} when its rows are not one value's rows.
   *
   * <p>Branch {@code k} and every branch before it must each test ONE column — the same one for
   * all of them — against literals and bare words only: {@code G == 'Male'}, {@code G === Male},
   * {@code G.Male}, {@code G != 'Female'}. No function call, no second column. That column must be
   * a list whose values {@code valuesOf} knows. The branch then takes the values for which no
   * earlier condition holds and its own does; those are found by asking the conditions themselves,
   * so every operator keeps its meaning ({@code '1' == '01'} is true). Exactly one value, listed
   * once, makes the branch rankable.
   *
   * <p>{@code isColumn} says which names are columns rather than bare words. Callers pass the
   * columns declared before this one, as the in-memory engine sees them when it evaluates the
   * conditions.
   */
  static Key of(
      List<Config.Branch> branches,
      int k,
      Function<String, List<String>> valuesOf,
      Predicate<String> isColumn) {
    // A built-in (`_count`, `_first` …) changes from row to row like any column.
    Predicate<String> columnLike = name -> name.startsWith("_") || isColumn.test(name);
    String on = null;
    for (int j = 0; j <= k; j++) {
      String subject =
          j < branches.size() ? conditionSubject(branches.get(j).ifExpr(), columnLike) : null;
      if (subject == null || (on != null && !subject.equals(on))) {
        return null;
      }
      on = subject;
    }
    // A compound's field (`P.g`) is not a parent the streaming engines can rank by, while the
    // in-memory engine keeps a layout for it: ranking it here would make the two engines deal the
    // branch differently. It stays a whole-run branch.
    if (on == null || on.contains(".")) {
      return null;
    }
    List<String> values = valuesOf.apply(on);
    if (values == null) {
      return null;
    }

    String column = on;
    Set<String> taken = new LinkedHashSet<>();
    for (String value : values) {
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
          if (Evaluate.asCondition(condition == null ? "" : condition, scope)) {
            winner = j;
          }
        }
      } catch (RuntimeException e) {
        // A condition that fails on a value (`G % 0 == 1`) fails on the rows too, where the error
        // is reported; here it only means "not one value's rows".
        return null;
      }
      if (winner == k) {
        taken.add(value);
      }
    }
    if (taken.size() != 1) {
      return null;
    }
    String key = taken.iterator().next();
    // A value listed twice is two sub-populations, each ranked from zero.
    if (values.indexOf(key) != values.lastIndexOf(key)) {
      return null;
    }
    return new Key(column, key);
  }

  /** The one column a condition reads, or null when it reads none, several, or calls a function. */
  private static String conditionSubject(String condition, Predicate<String> isColumn) {
    if (condition == null) {
      return null;
    }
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
      return collectColumns(binary.left(), isColumn, out)
          && collectColumns(binary.right(), isColumn, out);
    }
    if (node instanceof Expr.Unary unary) {
      return collectColumns(unary.operand(), isColumn, out);
    }
    return false;
  }

  /**
   * Does this branch's generator declare a share — a quota whose denominator has to be the
   * branch's own rows? {@code percent=}, or a weighted choice in an advanced_regex.
   */
  static boolean genCarriesShare(Config.Gen gen) {
    return genCarriesPercent(gen) || genHasWeightedChoice(gen);
  }

  /**
   * {@code percent=} on the generator — the share the streaming engines refuse over a subset they
   * cannot number.
   */
  static boolean genCarriesPercent(Config.Gen gen) {
    String percent = gen == null ? null : gen.attrs().get("percent");
    return percent != null && !percent.trim().isEmpty();
  }

  /** A weighted choice {@code (?%{…})} in an advanced_regex. */
  static boolean genHasWeightedChoice(Config.Gen gen) {
    return gen != null
        && "advanced_regex".equals(gen.type())
        && AdvancedRegexGen.hasWeightedChoice(gen.attr("value", ""));
  }
}
