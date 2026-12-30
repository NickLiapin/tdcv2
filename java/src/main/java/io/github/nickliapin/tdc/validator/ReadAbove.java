package io.github.nickliapin.tdc.validator;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.expr.Expr;
import java.util.ArrayList;
import java.util.Collection;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.BiConsumer;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * What a column reads while it is being built has to be declared above it.
 *
 * <p>A {@code filter=}, a pack address with a <code>${{Field}}</code> in it and a {@code <data>}
 * inside a {@code <case>} are all answered while their own column is built. The in-memory engine
 * builds the columns in the order they are declared, so a name declared below does not exist yet: a
 * filter found no member, an address found no pack, and a case printed the braces. The streaming
 * engines build a column when it is asked for, so the same config worked there — and two filters
 * that read each other asked for each other until the stack ran out.
 *
 * <p>{@code if=} answers this with TDC308 and {@code running}, {@code stat}, {@code formula} and
 * {@code of=} with TDC240. The three places here take TDC240's words, on every engine, before a row
 * is drawn.
 */
final class ReadAbove {

  private static final Pattern ADDRESS_REF = Pattern.compile("\\$\\{\\{([^}]*)\\}\\}");

  private ReadAbove() {}

  /**
   * The names readable at one place, taken while the walk stands there.
   *
   * @param above declared above this place, so already built
   * @param all every name of the pool this place is in; null at the top level, where it is the
   *     run's
   * @param poolReferences of those, the ones that draw a member of another pool
   */
  record Scope(List<String> above, List<String> all, Collection<String> poolReferences) {}

  /** {@code Doctor.dept} is readable as itself, and {@code Gender.Male} through its column. */
  private static String rootOf(String name) {
    int dot = name.indexOf('.');
    return dot < 0 ? name : name.substring(0, dot);
  }

  private static boolean reads(List<String> names, String name) {
    return names.contains(name) || names.contains(rootOf(name));
  }

  /** Declared somewhere, but not above: the name as it should be reported, or null. */
  static String declaredBelow(String name, Scope scope, List<String> declared) {
    String root = rootOf(name);
    if (Checks.isRowBuiltin(root) || reads(scope.above(), name)) {
      return null;
    }
    List<String> all = scope.all() == null ? declared : scope.all();
    if (!reads(all, name)) {
      return null;
    }
    return all.contains(root) ? root : name;
  }

  /** The columns a pack address reads, in the order it names them, without repeats. */
  static Set<String> addressColumns(String address) {
    Set<String> names = new LinkedHashSet<>();
    Matcher m = ADDRESS_REF.matcher(address);
    while (m.find()) {
      String name = Whitespace.trim(m.group(1).split("\\|", -1)[0]);
      if (!name.isEmpty()) {
        names.add(name);
      }
    }
    return names;
  }

  /**
   * One name a {@code filter=} reads from the row.
   *
   * @param listed whether a function wants a list there: {@code count(Doctor)}
   */
  record FilterRead(String name, boolean listed) {}

  /**
   * The names {@code filter=} reads from the row rather than from the candidate member.
   *
   * <p>Which of them are columns is not known yet: a bare word no sequence has is text, and {@code
   * filter="clinic == North"} says "northern only". So every name is put aside and only one that
   * turns out to be declared BELOW, or to be a record read as if it were a value, is reported.
   */
  static List<FilterRead> filterReads(String expression, String pool, List<String> poolFields) {
    Expr parsed;
    try {
      parsed = Expr.parse(expression);
    } catch (IllegalArgumentException e) {
      return List.of(); // Already reported as TDC100.
    }
    Map<String, Boolean> found = new LinkedHashMap<>();
    walk(
        parsed,
        false,
        (name, listed) -> {
          String root = rootOf(name);
          if (!root.equals(pool) && !poolFields.contains(root) && !poolFields.contains(name)) {
            found.merge(name, listed, Boolean::logicalOr);
          }
        });
    return found.entrySet().stream()
        .map(read -> new FilterRead(read.getKey(), read.getValue()))
        .toList();
  }

  private static void walk(Expr node, boolean listed, BiConsumer<String, Boolean> read) {
    List<Expr> inner = new ArrayList<>();
    if (node instanceof Expr.Name n) {
      read.accept(n.value(), listed);
    } else if (node instanceof Expr.Member m) {
      read.accept(m.dotted(), listed);
    } else if (node instanceof Expr.Unary u) {
      inner.add(u.operand());
    } else if (node instanceof Expr.Binary b) {
      inner.add(b.left());
      inner.add(b.right());
    } else if (node instanceof Expr.Conditional c) {
      inner.add(c.test());
      inner.add(c.consequent());
      inner.add(c.alternate());
    } else if (node instanceof Expr.Call c) {
      // The name of a function being called is not a column.
      int subjects = PoolReads.listSubjects(c).size();
      for (int i = 0; i < c.args().size(); i++) {
        walk(c.args().get(i), i < subjects, read);
      }
    } else if (node instanceof Expr.Arr a) {
      inner.addAll(a.items());
    } else if (node instanceof Expr.Computed c) {
      inner.add(c.object());
    }
    inner.forEach(part -> walk(part, false, read));
  }
}
