package io.github.nickliapin.tdc.expr;

import io.github.nickliapin.tdc.format.Whitespace;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Deque;
import java.util.List;
import java.util.Map;

/**
 * The tiny expression language behind {@code if="..."}.
 *
 * <p>Comparison ({@code == != < > <= >=}), logic ({@code && || !}) and arithmetic ({@code + - *
 * /}) over sequence values, numbers and quoted strings.
 *
 * <p>The reference parses these with jsep, a JavaScript expression parser, so the precedence
 * table below is jsep's rather than one chosen here. Reproducing it matters: an expression like
 * {@code a == b && c} has to bind the same way in both implementations or the two engines
 * disagree about which rows appear, which is the kind of difference no test of a single value
 * would catch.
 *
 * <p>A bare word that names no sequence is its own value: {@code Gender == Male} works without
 * quoting "Male", which is how configs have always been written.
 */
public sealed interface Expr {

  /** What the parser says when an expression is complete and the input is not — {@code A B}, {@code A , B}, {@code A ;}. Agreed beside the only place that writes it, so the validator gives the same sentence the other four implementations give without matching prose. */
  String NOT_ONE_EXPRESSION = "this is not a single expression";

  record Num(double value) implements Expr {}

  /**
   * A literal written as a whole number, kept as one.
   *
   * <p>Forcing it to double at parse time would lose the argument before anything could protect
   * it: 9007199254740993 becomes 9007199254740992, and no later care puts the digit back.
   */
  record Int(long value) implements Expr {}

  record Str(String value) implements Expr {}

  record Bool(boolean value) implements Expr {}

  record Null() implements Expr {}

  record Name(String value) implements Expr {}

  /** A dotted reference: a compound field, a value test, or a literal — resolved at evaluation. */
  record Member(String dotted) implements Expr {}

  record Binary(String op, Expr left, Expr right) implements Expr {}

  record Unary(String op, Expr operand) implements Expr {}

  /** {@code abs(x)} — a call on a bare name, with its arguments already parsed. */
  record Call(String callee, java.util.List<Expr> args) implements Expr {}

  /** {@code [US, CA, MX]} — only ever the right side of {@code in}. */
  record Arr(java.util.List<Expr> items) implements Expr {}

  /** {@code a ? b : c} — picks a VALUE, which is then compared like any other. */
  record Conditional(Expr test, Expr consequent, Expr alternate) implements Expr {}

  /**
   * {@code x[0]} — subscripting, which the evaluator does not implement.
   *
   * <p>Parsed rather than rejected so the complaint can name what is unsupported. A parser
   * stricter than the reference's turns "computed member access is not supported" into "syntax
   * error", and the second says nothing about what to write instead.
   */
  record Computed(Expr object) implements Expr {}

  /**
   * jsep's binary precedence, verbatim. Higher binds tighter.
   *
   * <p>The bitwise and shift operators are here even though the engine implements none of them,
   * and that is the point: the reference parses whatever jsep parses and then refuses the operator
   * BY NAME. A table that stopped at the supported set answered {@code x & 1} with a syntax error
   * pointing at the ampersand, which tells the reader nothing about what to write instead.
   */
  Map<String, Integer> PRECEDENCE =
      Map.ofEntries(
          Map.entry("||", 1),
          Map.entry("&&", 2),
          Map.entry("|", 3),
          Map.entry("^", 4),
          Map.entry("&", 5),
          Map.entry("<<", 8),
          Map.entry(">>", 8),
          Map.entry(">>>", 8),
          Map.entry("==", 6),
          Map.entry("!=", 6),
          Map.entry("===", 6),
          Map.entry("!==", 6),
          Map.entry("<", 7),
          Map.entry(">", 7),
          Map.entry("<=", 7),
          Map.entry(">=", 7),
          Map.entry("+", 9),
          Map.entry("-", 9),
          Map.entry("*", 10),
          Map.entry("/", 10),
          Map.entry("%", 10),
          // A word operator rather than a symbol; peekOperator keeps it from
          // swallowing a sequence called "index".
          Map.entry("in", 7));

  /**
   * A hard ceiling on nesting. The parser recurses per '(', so a generated "((((...))))" is a stack
   * overflow for the price of a text file. Real expressions nest a handful. The scan is linear and
   * quote-aware; the same ceiling lives in every implementation.
   */
  static final int MAX_EXPR_NESTING = 32;

  /**
   * How deep the expression goes. A level is a bracket, the middle of {@code ? :}, and every sign
   * after the first in a row of them, {@code !!!V}. Terms side by side are not nested, however many
   * there are, and neither is a {@code ? :} after another one's colon.
   */
  private static int nestingOf(String source) {
    // The levels each bracket and each '?' still open has added.
    Deque<Integer> open = new ArrayDeque<>();
    int depth = 0;
    int deepest = 0;
    int signs = 0;
    char inString = 0;
    boolean escaped = false;
    for (int i = 0; i < source.length(); i++) {
      char ch = source.charAt(i);
      if (escaped) {
        escaped = false;
        continue;
      }
      if (inString != 0) {
        if (ch == '\\') {
          escaped = true;
        } else if (ch == inString) {
          inString = 0;
        }
        continue;
      }
      if (Whitespace.isSpace(ch)) {
        continue;
      }
      if ("!-+~".indexOf(ch) >= 0) {
        signs++;
        deepest = Math.max(deepest, depth + signs - 1);
        continue;
      }
      if (ch == '\'' || ch == '"') {
        inString = ch;
      } else if (ch == '(' || ch == '[' || ch == '?') {
        int levels = Math.max(1, signs);
        open.push(levels);
        depth += levels;
        deepest = Math.max(deepest, depth);
      } else if ((ch == ')' || ch == ']' || ch == ':') && !open.isEmpty()) {
        depth -= open.pop();
      }
      signs = 0;
    }
    return deepest;
  }

  static Expr parse(String source) {
    if (nestingOf(source) > MAX_EXPR_NESTING) {
      throw new IllegalArgumentException(
          "nests deeper than " + MAX_EXPR_NESTING + " levels");
    }
    // Nothing at all is not one expression either: the reference's parser reads it as an empty
    // list of expressions, and says so in the words it uses for two side by side.
    if (Whitespace.trim(source).isEmpty()) {
      throw new IllegalArgumentException(NOT_ONE_EXPRESSION);
    }
    Parser parser = new Parser(source);
    Expr result;
    try {
      result = parser.ternary(0);
      parser.skipSpace();
      if (!parser.done()) {
        // More text after a complete expression. Read on, `;` and `,` between them skipped, so
        // what cannot be read is named: only when the rest reads too is it "not one expression".
        while (!parser.done()) {
          if (parser.at(';') || parser.at(',')) {
            parser.pos++;
          } else {
            parser.ternary(0);
          }
          parser.skipSpace();
        }
        throw new IllegalArgumentException(NOT_ONE_EXPRESSION);
      }
    } catch (Parser.Unreadable e) {
      // A character no value can start with, said as the reference's parser says it.
      throw new IllegalArgumentException(
          "Unexpected \"" + source.charAt(e.at) + "\" at character " + e.at);
    }
    return result;
  }

  /** Precedence climbing over a hand-written tokenizer. */
  final class Parser {
    private final String src;
    private int pos;

    Parser(String src) {
      this.src = src;
    }

    boolean done() {
      return pos >= src.length();
    }

    String rest() {
      return src.substring(pos);
    }

    void skipSpace() {
      while (pos < src.length() && Whitespace.isSpace(src.charAt(pos))) {
        pos++;
      }
    }

    /**
     * {@code a ? b : c}, which binds looser than every binary operator.
     *
     * <p>Wrapping the binary loop rather than living inside it is what makes {@code x > 1 ? a : b}
     * read as {@code (x > 1) ? a : b} and not {@code x > (1 ? a : b)}.
     */
    Expr ternary(int minPrecedence) {
      Expr last = expression(minPrecedence);
      // One arm after another: a ladder of `? :` is as long as its writer needs, and a call per
      // arm would end the process on a long one.
      List<Expr[]> arms = new ArrayList<>();
      skipSpace();
      while (!done() && src.charAt(pos) == '?') {
        pos++;
        Expr consequent = ternary(0);
        skipSpace();
        if (done() || src.charAt(pos) != ':') {
          // Named by what is missing and where, like every other parse failure.
          throw new IllegalArgumentException("Expected : at character " + pos);
        }
        pos++;
        arms.add(new Expr[] {last, consequent});
        last = expression(0);
        skipSpace();
      }
      for (int i = arms.size() - 1; i >= 0; i--) {
        last = new Conditional(arms.get(i)[0], arms.get(i)[1], last);
      }
      return last;
    }

    Expr expression(int minPrecedence) {
      Expr left = unary();
      while (true) {
        skipSpace();
        String op = peekOperator();
        if (op == null) {
          return left;
        }
        int precedence = PRECEDENCE.get(op);
        if (precedence < minPrecedence) {
          return left;
        }
        pos += op.length();
        // Left-associative: the right operand stops at anything this loop can handle itself.
        //
        // A missing right operand is named by the OPERATOR it is missing after: a reader with
        // `if="A >= "` needs to know which half is gone, not merely that something ended. A
        // character that cannot start a value where the operand should begin is the same
        // absence — `A ==== a` reads `===` and then finds no operand at `=` — and the reference
        // words it the same way.
        skipSpace();
        int operand = pos;
        Expr right;
        try {
          right = expression(precedence + 1);
        } catch (RanOut e) {
          throw new IllegalArgumentException(
              "Expected expression after " + op + " at character " + e.at);
        } catch (Unreadable e) {
          if (e.at != operand) {
            throw e;
          }
          throw new IllegalArgumentException(
              "Expected expression after " + op + " at character " + e.at);
        }
        left = new Binary(op, left, right);
      }
    }

    private Expr unary() {
      skipSpace();
      if (pos < src.length()) {
        char c = src.charAt(pos);
        if (c == '!' && !src.startsWith("!=", pos)) {
          pos++;
          return new Unary("!", unary());
        }
        if (c == '+' || (c == '-' && !isNumberStart())) {
          pos++;
          return new Unary(String.valueOf(c), unary());
        }
        // `~` parses and then fails validation, rather than failing to parse. The reference's
        // expression library accepts it too, and both have to refuse the same configs for the
        // same stated reason — "unsupported operator" says more than "syntax error" does.
        if (c == '~') {
          pos++;
          return new Unary("~", unary());
        }
      }
      return primary();
    }

    /** 0 to 9: {@code Character.isDigit} also takes the digits of other scripts. */
    private static boolean isDigit(char c) {
      return c >= '0' && c <= '9';
    }

    /**
     * A letter, {@code _}, {@code $}, or anything outside ASCII that is no space: every script's
     * letters and the marks written on them, without asking a table of letters that each language
     * keeps its own edition of.
     */
    private static boolean beginsName(char c) {
      return (c >= 'a' && c <= 'z')
          || (c >= 'A' && c <= 'Z')
          || c == '_'
          || c == '$'
          || (c >= 0x80 && !Whitespace.isSpace(c));
    }

    private static boolean isWordChar(char c) {
      return beginsName(c) || isDigit(c);
    }

    /** A leading {@code -} belongs to the number when a digit follows it directly. */
    private boolean isNumberStart() {
      return pos + 1 < src.length() && isDigit(src.charAt(pos + 1));
    }

    /**
     * The expression ended where a value was expected, and WHERE it ended.
     *
     * <p>An {@code IllegalArgumentException} like every other parse failure, so nothing above the
     * parser has to know about it: escaping uncaught still produces the same diagnostic. Callers
     * that know what the value was missing after — a binary operator, an open paren — catch it and
     * say so; on its own it is still an answer.
     */
    private static final class RanOut extends IllegalArgumentException {
      private static final long serialVersionUID = 1L;
      final int at;

      RanOut(int at) {
        super("Expected expression at character " + at);
        this.at = at;
      }
    }

    /** A character no value can start with, and where it stands. */
    private static final class Unreadable extends IllegalArgumentException {
      private static final long serialVersionUID = 1L;
      final int at;

      Unreadable(String message, int at) {
        super(message);
        this.at = at;
      }
    }

    private Expr primary() {
      skipSpace();
      if (done()) {
        throw new RanOut(pos);
      }
      char c = src.charAt(pos);

      if (c == '[') {
        pos++;
        return new Arr(listed(']'));
      }

      if (c == '(') {
        pos++;
        Expr inner;
        try {
          inner = ternary(0);
        } catch (RanOut e) {
          throw new IllegalArgumentException("Unclosed ( at character " + src.length());
        }
        skipSpace();
        if (done()) {
          throw new IllegalArgumentException("Unclosed ( at character " + src.length());
        }
        if (src.charAt(pos) != ')') {
          throw new IllegalArgumentException("Expected ) at character " + pos);
        }
        pos++;
        return inner;
      }

      if (c == '\'' || c == '"') {
        return string(c);
      }

      if (isDigit(c) || c == '.' || (c == '-' && isNumberStart())) {
        return number();
      }

      if (beginsName(c)) {
        Expr value = word();
        skipSpace();
        // A call, but only on a bare name: `abs(x)` and never `obj.method(x)`. The reference
        // restricts it the same way, and the validator says so with a position.
        if (value instanceof Name named && !done() && src.charAt(pos) == '(') {
          pos++;
          List<Expr> args = listed(')');
          skipSpace();
          return new Call(named.value(), args);
        }
        // A subscript parses and then fails validation, so the complaint can say which
        // construct is unsupported rather than only where the parser stopped.
        while (!done() && src.charAt(pos) == '[') {
          pos++;
          expression(0);
          skipSpace();
          if (done() || src.charAt(pos) != ']') {
            throw new IllegalArgumentException("Unclosed [ at character " + pos);
          }
          pos++;
          skipSpace();
          value = new Computed(value);
        }
        return value;
      }

      throw new Unreadable(
          "if expression: cannot read \"" + src.substring(pos) + "\" in \"" + src + "\"", pos);
    }

    /**
     * The character {@code \\c} writes inside a string: a tab, a line break and the rest of the
     * reference's list, and any other character for itself.
     */
    private static char escaped(char c) {
      return switch (c) {
        case 'n' -> '\n';
        case 'r' -> '\r';
        case 't' -> '\t';
        case 'b' -> '\b';
        case 'f' -> '\f';
        case 'v' -> (char) 0x0B;
        default -> c;
      };
    }

    private Expr string(char quote) {
      pos++;
      StringBuilder out = new StringBuilder();
      while (pos < src.length() && src.charAt(pos) != quote) {
        char c = src.charAt(pos);
        if (c == '\\' && pos + 1 < src.length()) {
          pos++;
          c = escaped(src.charAt(pos));
        }
        out.append(c);
        pos++;
      }
      if (done()) {
        throw new IllegalArgumentException("Unclosed quote after \"" + out + "\" at character " + pos);
      }
      pos++;
      return new Str(out.toString());
    }

    /** The values up to {@code close}, a comma between every two. */
    private List<Expr> listed(char close) {
      List<Expr> values = new ArrayList<>();
      skipSpace();
      if (at(close)) {
        pos++;
        return values;
      }
      while (true) {
        skipSpace();
        if (done()) {
          throw new IllegalArgumentException("Expected " + close + " at character " + pos);
        }
        int first = pos;
        try {
          values.add(ternary(0));
        } catch (Unreadable e) {
          if (e.at != first) {
            throw e;
          }
          throw new IllegalArgumentException(
              "Unexpected \"" + src.charAt(first) + "\" at character " + first);
        }
        skipSpace();
        if (done()) {
          throw new IllegalArgumentException("Expected " + close + " at character " + pos);
        }
        if (!at(',') && !at(close)) {
          throw new IllegalArgumentException("Expected comma at character " + pos);
        }
        pos++;
        if (src.charAt(pos - 1) == close) {
          return values;
        }
      }
    }

    private boolean at(char c) {
      return pos < src.length() && src.charAt(pos) == c;
    }

    private void digits() {
      while (pos < src.length() && isDigit(src.charAt(pos))) {
        pos++;
      }
    }

    /** A number: digits, one point, an exponent. What stands against it has to be no name. */
    private Expr number() {
      int start = pos;
      if (at('-')) {
        pos++;
      }
      int digitsFrom = pos;
      digits();
      if (at('.')) {
        pos++;
        digits();
      }
      if (src.substring(digitsFrom, pos).equals(".")) {
        throw new IllegalArgumentException("Unexpected period at character " + pos);
      }
      if (at('e') || at('E')) {
        pos++;
        if (at('+') || at('-')) {
          pos++;
        }
        int exponentFrom = pos;
        digits();
        if (pos == exponentFrom) {
          throw new IllegalArgumentException(
              "Expected exponent (" + upToHere(digitsFrom) + ") at character " + pos);
        }
      }
      if (!done() && beginsName(src.charAt(pos))) {
        throw new IllegalArgumentException(
            "Variable names cannot start with a number ("
                + upToHere(digitsFrom) + ") at character " + pos);
      }
      if (at('.')) {
        throw new IllegalArgumentException("Unexpected period at character " + pos);
      }
      String literal = src.substring(start, pos);
      // Digits and an optional sign, nothing else: a point or an exponent means
      // the author wrote a fraction and meant one.
      String body =
          !literal.isEmpty() && (literal.charAt(0) == '+' || literal.charAt(0) == '-')
              ? literal.substring(1)
              : literal;
      if (!body.isEmpty() && body.chars().allMatch(Character::isDigit)) {
        try {
          return new Int(Long.parseLong(literal));
        } catch (NumberFormatException outsideTheDomain) {
          // Wider than i64: fall through and let it be a double, which is the
          // only thing left that can hold it at all.
        }
      }
      return new Num(Double.parseDouble(literal));
    }

    /** The text from {@code start} to the character that could not be read, with it. */
    private String upToHere(int start) {
      return src.substring(start, Math.min(src.length(), pos + 1));
    }

    private Expr word() {
      List<String> parts = new ArrayList<>();
      parts.add(identifier());
      while (pos < src.length() && src.charAt(pos) == '.') {
        pos++;
        parts.add(identifier());
      }
      if (parts.size() == 1) {
        String name = parts.get(0);
        return switch (name) {
          case "true" -> new Bool(true);
          case "false" -> new Bool(false);
          case "null" -> new Null();
          default -> new Name(name);
        };
      }
      return new Member(String.join(".", parts));
    }

    private String identifier() {
      int start = pos;
      if (done() || !beginsName(src.charAt(pos))) {
        throw new IllegalArgumentException(
            "Unexpected " + upToHere(start) + " at character " + pos);
      }
      while (pos < src.length() && isWordChar(src.charAt(pos))) {
        pos++;
      }
      return src.substring(start, pos);
    }

    private String peekOperator() {
      // `in` is a WORD, so it counts only when what surrounds it cannot continue an identifier —
      // otherwise a sequence called "index" would be read as the operator followed by "dex".
      if (src.startsWith("in", pos)) {
        boolean afterOk = pos + 2 >= src.length() || !isWordChar(src.charAt(pos + 2));
        boolean beforeOk = pos == 0 || !isWordChar(src.charAt(pos - 1));
        if (afterOk && beforeOk) {
          return "in";
        }
      }
      // Longest first, so `<=` is never read as `<` followed by a stray `=`, and `&&` never as
      // two `&`.
      for (String op :
          List.of(">>>", "===", "!==", "==", "!=", "<=", ">=", "&&", "||", "<<", ">>", "<", ">",
              "+", "-", "*", "/", "%", "&", "|", "^")) {
        if (src.startsWith(op, pos)) {
          return op;
        }
      }
      return null;
    }
  }
}
