package io.github.nickliapin.tdc.validator;

import io.github.nickliapin.tdc.errors.Diagnostic;
import io.github.nickliapin.tdc.expr.Chain;
import io.github.nickliapin.tdc.expr.Expr;
import java.util.ArrayList;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.stream.Stream;

/**
 * What an expression reads: which of its words are columns, and which are just words.
 *
 * <p>TDC lets a bare word stand for its own text — {@code if="Gender == Male"}, {@code expr="BMI >
 * 25 ? over : normal"} — so an unknown name is not an error everywhere. WHERE it stands decides.
 * Arithmetic, a function's argument, the left of a comparison, the test of a ternary: a NAME, and
 * one that is no column is a typo. The right of a comparison and the branches of a ternary: a WORD,
 * when no column has that name.
 *
 * <p>The second half is what the checks here watch. {@code N > 5 ? Pricee : 0} prints the word
 * "Pricee" on half the rows, which is right if it is a label and wrong if it is a typo for {@code
 * Price}; TDC330 says which reading the run takes. And a record — a compound, a pool reference, a
 * pool with a lifetime — is never a word: {@code LP.zz} where LP has no such field used to be read
 * as the five characters "LP.zz", and {@code count()} of them is one.
 */
final class ExprReads {

  /**
   * One name or word of an expression.
   *
   * @param text as it is written: {@code Price}, {@code Lines.total}
   * @param beside the column this word is compared with, when there is exactly that on the other
   *     side
   * @param matched a bare word right of {@code ==} or {@code !=}: the text to match, whatever else
   *     has that name
   */
  record Read(String text, String beside, boolean matched) {
    Read(String text, String beside) {
      this(text, beside, false);
    }

    /** The part before the first dot. */
    String root() {
      int dot = text.indexOf('.');
      return dot < 0 ? text : text.substring(0, dot);
    }
  }

  /**
   * The names an expression can see, and what is known about them.
   *
   * @param declared every declared name, fields included, in the order declared
   * @param records of those, the ones that have fields and no value of their own
   * @param finiteValues the columns whose values the config writes down
   */
  record VisibleNames(
      List<String> declared, Set<String> records, Map<String, List<String>> finiteValues) {

    /** The fields of {@code root} when it is a record; null for a column, a word, an unknown name. */
    List<String> fieldsOf(String root) {
      // A pool with a lifetime is no sequence: only its fields are declared, never its name.
      if (!records.contains(root) && declared.contains(root)) {
        return null;
      }
      String prefix = root + ".";
      List<String> fields =
          declared.stream()
              .filter(n -> n.startsWith(prefix))
              .map(n -> n.substring(prefix.length()))
              .distinct()
              .toList();
      return fields.isEmpty() ? null : fields;
    }
  }

  /** Where a complaint about a read goes, and the attribute as the message names it. */
  record Site(String attribute, int line, int column) {}

  /** The names an expression reads, and the words that stand where text may be meant. */
  record Reads(List<Read> names, List<Read> words) {}

  /**
   * What became of a read.
   *
   * @param settled a record's name or field, its own field included: nothing else is asked about it
   * @param complaint what is wrong with it, or null
   */
  record Outcome(boolean settled, Diagnostic complaint) {}

  private ExprReads() {}

  /** Operators whose right side may be a bare word rather than a name. */
  static boolean isComparison(String op) {
    return switch (op) {
      case "==", "!=", "===", "!==", "<", ">", "<=", ">=" -> true;
      default -> false;
    };
  }

  /** The name a node spells, or null when it spells none ({@code a.b[0]} is TDC103's business). */
  static Read of(Expr node, String beside) {
    if (node instanceof Expr.Name n) {
      return new Read(n.value(), beside);
    }
    return node instanceof Expr.Member m ? new Read(m.dotted(), beside) : null;
  }

  /** The bare word an equality matches a value of the row with, or null when there is none. */
  static Read matchedWord(Expr.Binary b) {
    boolean equality = List.of("==", "!=", "===", "!==").contains(b.op());
    // A number written out is never equal to a word.
    boolean reads =
        b.left() instanceof Expr.Name
            || b.left() instanceof Expr.Member
            || b.left() instanceof Expr.Call;
    return equality && reads && b.right() instanceof Expr.Name n
        ? new Read(n.value(), comparedColumn(b.left()), true)
        : null;
  }

  /** The plain column name on the other side of a comparison. */
  static String comparedColumn(Expr node) {
    return node instanceof Expr.Name n ? n.value() : null;
  }

  /**
   * Every name and word of an expression whose VALUE is wanted — {@code expr=} and a distribution's
   * parameters. A condition sorts its own: there {@code starts_with(Name, Pan)} has a word in it.
   */
  static Reads in(Expr root) {
    Reads found = new Reads(new ArrayList<>(), new ArrayList<>());
    walk(root, false, null, found);
    return found;
  }

  private static void walk(Expr node, boolean word, String beside, Reads found) {
    Read read = of(node, beside);
    if (read != null) {
      add(word ? found.words() : found.names(), read);
    } else if (node instanceof Expr.Binary b) {
      Chain chain = Chain.of(b);
      walk(chain.first(), false, null, found);
      for (Expr.Binary next : chain.operators()) {
        boolean compare = isComparison(next.op());
        Read matched = matchedWord(next);
        if (matched != null) {
          add(found.words(), matched);
        } else {
          // What stands on the left of an operator is a value, even where a word is wanted.
          boolean asWord = compare || (word && next == b);
          walk(next.right(), asWord, compare ? comparedColumn(next.left()) : null, found);
        }
      }
    } else if (node instanceof Expr.Unary u) {
      walk(u.operand(), word, null, found);
    } else if (node instanceof Expr.Conditional t) {
      Expr rest = t;
      while (rest instanceof Expr.Conditional arm) {
        walk(arm.test(), false, null, found);
        walk(arm.consequent(), true, null, found);
        rest = arm.alternate();
      }
      walk(rest, true, null, found);
    } else if (node instanceof Expr.Call c) {
      for (Expr arg : c.args()) {
        walk(arg, false, null, found);
      }
    }
    // The elements of a [list] are values by definition: nothing in one is a typo.
  }

  /** Each spelling once, where it first stood and beside what it last did. */
  private static void add(List<Read> reads, Read read) {
    for (int i = 0; i < reads.size(); i++) {
      if (reads.get(i).text().equals(read.text())) {
        reads.set(i, read);
        return;
      }
    }
    reads.add(read);
  }

  /** TDC215 for a record read as if it were a value, or by a field it does not have. */
  static Outcome settle(Read read, VisibleNames names, Site site) {
    if (names.declared().contains(read.text()) && !names.records().contains(read.text())) {
      return new Outcome(true, null);
    }
    String root = read.root();
    List<String> fields = names.fieldsOf(root);
    if (fields == null) {
      return new Outcome(false, null);
    }
    if (read.text().equals(root)) {
      // `Gender == Male` beside a record called Male asks about the word, and reads it. Only a
      // column known never to hold it leaves the record as what was meant.
      var held = read.beside() == null ? null : names.finiteValues().get(read.beside());
      if (read.matched() && (held == null || held.contains(read.text()))) {
        return new Outcome(true, null);
      }
      return new Outcome(
          true,
          Diagnostic.error(
              "TDC215",
              "\"" + root + "\" in " + site.attribute()
                  + "= has no value of its own — it is a group of fields",
              "Read one of them: "
                  + String.join(", ", fields.stream().map(f -> root + "." + f).toList())
                  + ".",
              site.line(),
              site.column()));
    }
    String near = Diagnostic.closestMatch(read.text().substring(root.length() + 1), fields);
    return new Outcome(
        true,
        Diagnostic.error(
                "TDC215",
                "\"" + read.text() + "\" in " + site.attribute() + "= is not a field of \"" + root
                    + "\"",
                "Fields of \"" + root + "\": " + String.join(", ", fields) + ".",
                site.line(),
                site.column())
            .suggesting(Diagnostic.didYouMean(near.isEmpty() ? "" : root + "." + near)));
  }

  /**
   * TDC330: a word read as text that looks like a column misspelled, or null. A warning — it may be
   * a label.
   */
  static Diagnostic nearColumnWarning(Read read, VisibleNames names, Site site) {
    // Where the other side's values are written down they answer the question: the word is one of
    // them, or TDC216 says it never comes up.
    if (read.beside() != null && names.finiteValues().containsKey(read.beside())) {
      return null;
    }
    String near = nearColumn(read.text(), names);
    if (near.isEmpty()) {
      return null;
    }
    return Diagnostic.warning(
            "TDC330",
            "\"" + read.text() + "\" in " + site.attribute()
                + "= names no column, so it is read as the text \"" + read.text() + "\"",
            "For the column, write " + near + ". If the word itself is meant, quote it — '"
                + read.text() + "' — and this warning goes away.",
            site.line(),
            site.column())
        .suggesting(Diagnostic.didYouMean(near));
  }

  /**
   * The column a word is one slip away from, or "".
   *
   * <p>Closer than the usual "did you mean", which is asked about a name already known to be wrong
   * and may guess freely. Here the word is probably right: three edits turn {@code Male} into
   * {@code Age}, and one turns {@code Mc} into nothing like {@code N}. So one slip for a short word
   * — a letter too many, too few or wrong, or two neighbours swapped — two for a longer one, and in
   * a word of one or two letters only the case.
   */
  private static String nearColumn(String word, VisibleNames names) {
    List<String> known =
        Stream.concat(names.declared().stream(), Checks.ROW_BUILTIN_ORDER.stream()).toList();
    if (known.contains(word)) {
      return "";
    }
    boolean dotted = word.contains(".");
    List<String> columns =
        known.stream()
            .filter(n -> n.contains(".") == dotted && !names.records().contains(n))
            .toList();
    if (word.length() < 3) {
      String lower = word.toLowerCase(Locale.ROOT);
      return columns.stream()
          .filter(n -> n.toLowerCase(Locale.ROOT).equals(lower))
          .findFirst()
          .orElse("");
    }
    return columns.stream()
        .filter(n -> neighboursSwapped(word, n))
        .findFirst()
        .orElseGet(() -> Diagnostic.closestMatch(word, columns, word.length() < 5 ? 1 : 2));
  }

  private static boolean neighboursSwapped(String a, String b) {
    int i = 0;
    while (i < a.length() && i < b.length() && a.charAt(i) == b.charAt(i)) {
      i++;
    }
    return i + 1 < a.length()
        && i + 1 < b.length()
        && a.charAt(i) == b.charAt(i + 1)
        && a.charAt(i + 1) == b.charAt(i)
        && a.substring(i + 2).equals(b.substring(i + 2));
  }
}
