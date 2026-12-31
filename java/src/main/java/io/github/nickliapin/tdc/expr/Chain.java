package io.github.nickliapin.tdc.expr;

import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Deque;
import java.util.List;
import java.util.function.Consumer;

/**
 * {@code a + b - c}: the first term, and the operators in the order they are worked out, {@code a
 * + b} and then {@code … - c}. The right side of each is the term it brings in.
 *
 * <p>A sum is flat to the eye and deep in the tree: the parser hangs every term under the next one,
 * and a ladder of {@code ? :} grows the same way on its other side. A walk that calls itself for
 * each of them takes a stack frame per term, and a long enough one ends the process. So a walk goes
 * along the chain in a loop and calls itself only for what is really inside: a bracket, an
 * argument, the middle of {@code ? :} — and the ceiling in {@link Expr} limits how deep those go.
 */
public record Chain(Expr first, List<Expr.Binary> operators) {

  public static Chain of(Expr.Binary last) {
    List<Expr.Binary> operators = new ArrayList<>(List.of(last));
    Expr first = last.left();
    while (first instanceof Expr.Binary binary) {
      operators.add(binary);
      first = binary.left();
    }
    Collections.reverse(operators);
    return new Chain(first, operators);
  }

  /** Every node of an expression, in the order it is written. */
  public static void eachNode(Expr root, Consumer<Expr> visit) {
    Deque<Expr> left = new ArrayDeque<>(List.of(root));
    while (!left.isEmpty()) {
      Expr node = left.pop();
      visit.accept(node);
      List<Expr> parts = partsOf(node);
      for (int i = parts.size() - 1; i >= 0; i--) {
        left.push(parts.get(i));
      }
    }
  }

  private static List<Expr> partsOf(Expr node) {
    if (node instanceof Expr.Unary u) {
      return List.of(u.operand());
    }
    if (node instanceof Expr.Binary b) {
      return List.of(b.left(), b.right());
    }
    if (node instanceof Expr.Conditional t) {
      return List.of(t.test(), t.consequent(), t.alternate());
    }
    if (node instanceof Expr.Call c) {
      return c.args();
    }
    if (node instanceof Expr.Arr a) {
      return a.items();
    }
    return node instanceof Expr.Computed c ? List.of(c.object()) : List.of();
  }
}
