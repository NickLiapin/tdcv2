package io.github.nickliapin.tdc.validator;

import io.github.nickliapin.tdc.errors.Diagnostic;
import io.github.nickliapin.tdc.expr.Expr;
import java.util.Collection;
import java.util.List;

/**
 * A pool named where a column belongs.
 *
 * <p>{@code <pool name="Doctors" count="30">} is a table the rows draw from. No row has a {@code
 * Doctors}, so an expression that names it reads the word: {@code count(Doctors)} and {@code
 * count(Doctors.age)} were one on every row, and the condition around them always true or always
 * false. A pool with a lifetime is different — its fields are columns of the row — and answers
 * through {@link ExprReads#settle}.
 *
 * <p>Only where a word cannot be meant: a dotted name, or the subject of a function that reads a
 * list. {@code Role == Doctors} may well be about the word.
 */
final class PoolReads {

  /** The functions whose first argument is a list. */
  private static final List<String> LIST_READING_FUNCTIONS =
      List.of("at", "count", "join", "mean", "median", "stddev", "sum");

  /** These range over a list given alone, and over loose values otherwise. */
  private static final List<String> LIST_OR_VALUES_FUNCTIONS = List.of("max", "min");

  private PoolReads() {}

  /** The argument a function reads as a list, or null when it reads none. */
  static Expr listSubject(Expr.Call call) {
    boolean reads =
        LIST_READING_FUNCTIONS.contains(call.callee())
            || (LIST_OR_VALUES_FUNCTIONS.contains(call.callee()) && call.args().size() == 1);
    return reads && !call.args().isEmpty() ? call.args().get(0) : null;
  }

  /**
   * TDC215 for such a name, in the words a condition has for any name nobody declared; or null.
   *
   * @param listed whether a function wants a list there: {@code count(Doctors)}
   * @param tables the pools built once for the run
   */
  static Diagnostic tableRead(
      ExprReads.Read read, boolean listed, Collection<String> tables, ExprReads.Site site) {
    String text = read.text();
    String root = read.root();
    if (!tables.contains(root) || (text.equals(root) && !listed)) {
      return null;
    }
    return Diagnostic.error(
        "TDC215",
        "\"" + text + "\" is not a declared sequence — the condition reads it as the literal text \""
            + text + "\"",
        "\"" + root + "\" is a pool, a table the rows draw from. Draw a member in a <sequence> with "
            + "<gen type=\"pool\" value=\"" + root + "\"/>, and read a field of that sequence.",
        site.line(),
        site.column());
  }
}
