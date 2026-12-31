package io.github.nickliapin.tdc.expr;

import java.util.List;
import java.util.function.Predicate;
import java.util.stream.Stream;

/**
 * Can an expression leave its cell empty on some row? Asked by a typed output, before the first
 * row, about a {@code formula} and about a distribution parameter.
 *
 * <p>Two ways lead there. A column the expression reads is empty on the row: the answer is then
 * empty too, whatever the rest says — unless {@code is_empty()} asked first, as {@code
 * is_empty(Age) ? 0 : Age} does. Or the answer is itself an empty text: {@code Age > 65 ? 'senior'
 * : ''}, and {@code at} and {@code join}, which answer so past the end of a list.
 */
public final class BlankExpr {

  /**
   * What an expression's names stand for.
   *
   * @param blank can the column of this name be empty? A word that is no column cannot
   * @param list does the column hold a list? The list functions read its elements, not its text
   */
  public record Columns(Predicate<String> blank, Predicate<String> list) {}

  private BlankExpr() {}

  /** Can a column that {@code source} reads be empty on some row? */
  public static boolean readsBlank(String source, Columns columns) {
    return reads(Expr.parse(source), columns);
  }

  /** The same, or can the answer itself be an empty text? */
  public static boolean canBeBlank(String source, Columns columns) {
    Expr node = Expr.parse(source);
    return reads(node, columns) || answersEmpty(node);
  }

  private static boolean reads(Expr node, Columns columns) {
    if (node instanceof Expr.Name n) {
      return columns.blank().test(n.value());
    }
    if (node instanceof Expr.Member m) {
      // `Gender.Male` asks whether the column Gender holds Male, so it reads Gender.
      int dot = m.dotted().indexOf('.');
      return columns.blank().test(m.dotted())
          || (dot > 0 && columns.blank().test(m.dotted().substring(0, dot)));
    }
    if (node instanceof Expr.Call c) {
      if (Evaluate.asksAboutCell(c)) {
        return false;
      }
      // `prev(X, 700)` answers with 700 where the row before had nothing.
      if ("prev".equals(c.callee())) {
        return initial(c).stream().anyMatch(arg -> reads(arg, columns));
      }
      boolean lists = Evaluate.takesList(c.callee());
      Predicate<Expr> isList =
          arg -> lists && nameOf(arg) != null && columns.list().test(nameOf(arg));
      if (c.args().stream().anyMatch(arg -> !isList.test(arg) && reads(arg, columns))) {
        return true;
      }
      // `sum` of no elements is 0; `max` of none has no answer, and the cell stays empty.
      return Evaluate.needsElement(c.callee())
          && c.args().stream()
              .allMatch(arg -> isList.test(arg) && columns.blank().test(nameOf(arg)));
    }
    if (node instanceof Expr.Binary b) {
      Chain chain = Chain.of(b);
      if (reads(chain.first(), columns)) {
        return true;
      }
      // The cells that hold something where the chain so far came out true, and where false.
      List<String> held = filledWhen(chain.first(), true);
      List<String> failed = filledWhen(chain.first(), false);
      for (Expr.Binary next : chain.operators()) {
        // The right side of these two is read only when the left has not settled the answer.
        boolean and = "&&".equals(next.op());
        boolean or = "||".equals(next.op());
        if (reads(next.right(), without(columns, and ? held : or ? failed : List.of()))) {
          return true;
        }
        held = and ? joined(held, filledWhen(next.right(), true)) : List.of();
        failed = or ? joined(failed, filledWhen(next.right(), false)) : List.of();
      }
      return false;
    }
    if (node instanceof Expr.Unary u) {
      return reads(u.operand(), columns);
    }
    if (node instanceof Expr.Conditional t) {
      List<String> seen = List.of();
      Expr rest = t;
      while (rest instanceof Expr.Conditional arm) {
        List<String> here = joined(seen, filledWhen(arm.test(), true));
        if (reads(arm.test(), without(columns, seen))
            || reads(arm.consequent(), without(columns, here))) {
          return true;
        }
        seen = joined(seen, filledWhen(arm.test(), false));
        rest = arm.alternate();
      }
      return reads(rest, without(columns, seen));
    }
    return node instanceof Expr.Arr a && a.items().stream().anyMatch(i -> reads(i, columns));
  }

  /** The cells that hold something on a row where {@code test} came out as {@code held}. */
  private static List<String> filledWhen(Expr test, boolean held) {
    if (test instanceof Expr.Unary u) {
      return "!".equals(u.op()) ? filledWhen(u.operand(), !held) : List.of();
    }
    if (test instanceof Expr.Binary b) {
      Chain chain = Chain.of(b);
      List<String> cells = filledWhen(chain.first(), held);
      for (Expr.Binary next : chain.operators()) {
        // Any other operator says nothing of the cells below it.
        cells =
            next.op().equals(held ? "&&" : "||")
                ? joined(cells, filledWhen(next.right(), held))
                : List.of();
      }
      return cells;
    }
    return !held && test instanceof Expr.Call c && Evaluate.asksAboutCell(c)
        ? List.of(nameOf(c.args().get(0)))
        : List.of();
  }

  /** Each cell once: a long expression asks about the same few columns again and again. */
  private static List<String> joined(List<String> known, List<String> more) {
    return known.containsAll(more)
        ? known
        : Stream.concat(known.stream(), more.stream()).distinct().toList();
  }

  /** The columns as they stand where these cells hold something, and the records they are of. */
  private static Columns without(Columns columns, List<String> filled) {
    if (filled.isEmpty()) {
      return columns;
    }
    Predicate<String> holds =
        name -> filled.stream().anyMatch(cell -> cell.equals(name) || cell.startsWith(name + "."));
    return new Columns(holds.negate().and(columns.blank()), columns.list());
  }

  /** Is the value this expression hands back an empty text on some row? */
  private static boolean answersEmpty(Expr node) {
    if (node instanceof Expr.Str s) {
      return s.value().isEmpty();
    }
    if (node instanceof Expr.Conditional t) {
      Expr rest = t;
      while (rest instanceof Expr.Conditional arm) {
        if (answersEmpty(arm.consequent())) {
          return true;
        }
        rest = arm.alternate();
      }
      return answersEmpty(rest);
    }
    if (node instanceof Expr.Call c) {
      return "prev".equals(c.callee())
          ? initial(c).stream().anyMatch(BlankExpr::answersEmpty)
          : "at".equals(c.callee()) || "join".equals(c.callee());
    }
    return false;
  }

  /** The first-row value of a {@code prev(Column, initial)}. */
  private static List<Expr> initial(Expr.Call prev) {
    return prev.args().stream().skip(1).toList();
  }

  /** The column a node names, {@code Age} or {@code Doctor.age}; {@code null} for any other node. */
  private static String nameOf(Expr node) {
    if (node instanceof Expr.Name n) {
      return n.value();
    }
    return node instanceof Expr.Member m ? m.dotted() : null;
  }
}
