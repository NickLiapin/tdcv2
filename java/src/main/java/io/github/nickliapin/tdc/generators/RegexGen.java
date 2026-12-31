package io.github.nickliapin.tdc.generators;

import io.github.nickliapin.tdc.lib.Numbers;
import io.github.nickliapin.tdc.prng.Prng;
import io.github.nickliapin.tdc.prng.Random;
import io.github.nickliapin.tdc.unicode.Alphabets;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;

/**
 * {@code <gen type="regex" value="..."/>} — a value that matches a pattern.
 *
 * <p>Deliberately not the platform's regular-expression engine. Two reasons, and both are about
 * the product rather than about convenience:
 *
 * <ul>
 *   <li>This runs a pattern <em>forwards</em>, producing a string, where an engine runs one
 *       backwards to test a string. Nothing in the JDK does the forward direction.
 *   <li>Every pattern here has a finite longest output, checked before a single value is made.
 *       {@code *} and {@code +} are rejected outright, and {@code .} means a printable ASCII
 *       character rather than "almost anything". A config that asked for an unbounded pattern
 *       would otherwise be a request for an arbitrarily large file.
 * </ul>
 *
 * <p>The subset is portable on purpose: no platform's dialect quirks, no Unicode property
 * classes, no lookaround. What is accepted produces the same string from the same seed in every
 * implementation of TDC.
 */
public final class RegexGen {

  public static final int DEFAULT_MAX_LENGTH = 32;

  /**
   * How many groups may stand inside one another. The parser calls itself for each, so a pattern
   * of brackets alone would run it out of stack. The same ceiling lives in every implementation.
   */
  static final int MAX_GROUP_NESTING = 32;

  static final List<String> DIGITS = Alphabets.between('0', '9');
  static final List<String> LOWER = Alphabets.between('a', 'z');
  static final List<String> UPPER = Alphabets.between('A', 'Z');
  static final List<String> PRINTABLE_ASCII = Alphabets.between(' ', '~');
  static final List<String> WORD = word();
  static final List<String> SPACES = List.of(" ", "\t");

  private static List<String> word() {
    List<String> out = new ArrayList<>(UPPER);
    out.addAll(LOWER);
    out.addAll(DIGITS);
    out.add("_");
    return List.copyOf(out);
  }

  // ── the tree ─────────────────────────────────────────────────────────────────────────────

  public sealed interface Node {}

  record Empty() implements Node {}

  record Literal(String value) implements Node {}

  record Chars(List<String> chars) implements Node {}

  record Sequence(List<Node> parts) implements Node {}

  record Alternation(List<Node> choices) implements Node {}

  record Repeat(Node node, int min, int max) implements Node {}

  record Capture(int index, Node node, long maxLength) implements Node {}

  record Backref(int index) implements Node {}

  /**
   * {@code (?(area)yes|no)} — the branch follows a group, not chance, and draws nothing of its
   * own.
   */
  record Conditional(int index, Node yes, Node no) implements Node {}

  private RegexGen() {}

  public static List<String> generate(
      Map<String, String> attrs, int count, int documentMaxLength, Prng.Sfc32 prng) {
    // A limit on the tag itself wins over the document's. That is how a pack can ship a UUID
    // pattern — 36 characters, well past the default 32 — without every config having to
    // raise its own ceiling to accommodate it.
    int limit =
        attrs.get("regex_max_length") != null
            ? parseMaxLength(attrs.get("regex_max_length"))
            : documentMaxLength;
    Node root = compiled(attrs.getOrDefault("value", ""), limit);
    List<String> out = new ArrayList<>(count);
    for (int i = 0; i < count; i++) {
      out.add(render(root, new HashMap<>(), prng));
    }
    return out;
  }

  /**
   * The ceiling {@link #spaceSize} saturates at — 2^53 − 1, the largest integer all five
   * implementations hold exactly. Past it the only question asked of the count, is there room for
   * this many rows, has the same answer for every pattern.
   */
  public static final long SPACE_CAP = (1L << 53) - 1;

  /**
   * The most different strings a pattern can make — what {@code uniq="true"} checks a count
   * against before it draws.
   *
   * <p>A class counts its distinct characters, a sequence multiplies, an alternation adds and
   * {@code {m,n}} adds every length it allows. Exact for literals, classes and repeats; an upper
   * bound otherwise, never a lower one: {@code (a|ab)(c|bc)} reaches {@code abc} two ways and is
   * counted twice, a conditional counts both branches, and a back-reference counts once because
   * the group it repeats was already counted. Pinned for all five in {@code regex-space.json}.
   */
  public static long spaceSize(String pattern, int regexMaxLength) {
    return space(compile(pattern, regexMaxLength));
  }

  /** The length limit a gen runs under: its own {@code regex_max_length=}, else the document's. */
  public static int limitOf(Map<String, String> attrs, int documentMaxLength) {
    return attrs.get("regex_max_length") != null
        ? parseMaxLength(attrs.get("regex_max_length"))
        : documentMaxLength;
  }

  /** One value per call, compiled once — the walk {@link #generate} takes for each row. */
  public static java.util.function.Function<Prng.Sfc32, String> drawer(
      Map<String, String> attrs, int documentMaxLength) {
    Node root = compile(attrs.getOrDefault("value", ""), limitOf(attrs, documentMaxLength));
    return prng -> render(root, new HashMap<>(), prng);
  }

  private static long times(long a, long b) {
    if (a == 0 || b == 0) {
      return 0;
    }
    return a > SPACE_CAP / b ? SPACE_CAP : Math.min(a * b, SPACE_CAP);
  }

  private static long plus(long a, long b) {
    return Math.min(a + b, SPACE_CAP);
  }

  private static long space(Node node) {
    if (node instanceof Empty || node instanceof Literal || node instanceof Backref) {
      return 1;
    }
    if (node instanceof Chars c) {
      return new java.util.HashSet<>(c.chars()).size();
    }
    if (node instanceof Sequence s) {
      long total = 1;
      for (Node part : s.parts()) {
        total = times(total, space(part));
      }
      return total;
    }
    if (node instanceof Alternation a) {
      long total = 0;
      for (Node choice : a.choices()) {
        total = plus(total, space(choice));
      }
      return total;
    }
    if (node instanceof Capture c) {
      return space(c.node());
    }
    if (node instanceof Conditional c) {
      return plus(space(c.yes()), space(c.no()));
    }
    Repeat r = (Repeat) node;
    long inner = space(r.node());
    long term = 1;
    for (int i = 0; i < r.min(); i++) {
      term = times(term, inner);
    }
    long total = 0;
    for (int i = r.min(); i <= r.max(); i++) {
      total = plus(total, term);
      term = times(term, inner);
    }
    return total;
  }

  /** Can the pattern make an empty text? Asked of a column's type: such a cell is a blank. */
  public static boolean canBeEmpty(String pattern) {
    return canBeEmpty(compiled(pattern, Integer.MAX_VALUE));
  }

  private static boolean canBeEmpty(Node node) {
    if (node instanceof Literal l) {
      return l.value().isEmpty();
    }
    if (node instanceof Sequence s) {
      return s.parts().stream().allMatch(RegexGen::canBeEmpty);
    }
    if (node instanceof Alternation a) {
      return a.choices().stream().anyMatch(RegexGen::canBeEmpty);
    }
    if (node instanceof Capture c) {
      return canBeEmpty(c.node());
    }
    if (node instanceof Conditional c) {
      return canBeEmpty(c.yes()) || canBeEmpty(c.no());
    }
    if (node instanceof Repeat r) {
      return r.min() == 0 || canBeEmpty(r.node());
    }
    // The group a backref repeats may sit under a `?` and never have been taken.
    return node instanceof Empty || node instanceof Backref;
  }

  // Keyed by the limit, a colon, then the pattern: the limit is digits only, so the first colon
  // always ends it, whatever the pattern holds. See TextMemo for why a parse is kept.
  private static final io.github.nickliapin.tdc.lib.TextMemo<Node> COMPILED =
      new io.github.nickliapin.tdc.lib.TextMemo<>(
          key -> {
            int colon = key.indexOf(':');
            return compile(key.substring(colon + 1), Integer.parseInt(key.substring(0, colon)));
          });

  private static Node compiled(String pattern, int regexMaxLength) {
    return COMPILED.get(regexMaxLength + ":" + pattern);
  }

  public static Node compile(String pattern, int regexMaxLength) {
    Parser parser = new Parser(pattern);
    Node root = parser.parse();
    long maxLength = maxLength(root, parser.captureMaxLengths);
    if (maxLength > regexMaxLength) {
      throw new IllegalArgumentException(
          "regex can produce "
              + maxLength
              + " characters, which exceeds regex_max_length="
              + regexMaxLength);
    }
    return root;
  }

  public static int parseMaxLength(String raw) {
    if (raw == null) {
      return DEFAULT_MAX_LENGTH;
    }
    int value;
    try {
      value = Numbers.whole(raw);
    } catch (NumberFormatException e) {
      throw new IllegalArgumentException(
          "regex_max_length must be a positive integer, got \"" + raw + "\"");
    }
    if (value <= 0) {
      throw new IllegalArgumentException(
          "regex_max_length must be a positive integer, got \"" + raw + "\"");
    }
    return value;
  }

  // ── generating ───────────────────────────────────────────────────────────────────────────

  private static String render(Node node, Map<Integer, String> captures, Prng.Sfc32 prng) {
    if (node instanceof Empty) {
      return "";
    }
    if (node instanceof Literal l) {
      return l.value();
    }
    if (node instanceof Chars c) {
      return Random.pick(prng, c.chars());
    }
    if (node instanceof Sequence s) {
      StringBuilder out = new StringBuilder();
      // In order, always. Each part may take draws, so a different order is different data.
      for (Node part : s.parts()) {
        out.append(render(part, captures, prng));
      }
      return out.toString();
    }
    if (node instanceof Alternation a) {
      return render(Random.pick(prng, a.choices()), captures, prng);
    }
    if (node instanceof Repeat r) {
      int times = Random.nextInt(prng, r.min(), r.max() + 1);
      StringBuilder out = new StringBuilder();
      for (int i = 0; i < times; i++) {
        out.append(render(r.node(), captures, prng));
      }
      return out.toString();
    }
    if (node instanceof Capture c) {
      String value = render(c.node(), captures, prng);
      captures.put(c.index(), value);
      return value;
    }
    if (node instanceof Backref b) {
      return captures.getOrDefault(b.index(), "");
    }
    if (node instanceof Conditional c) {
      // No draw of its own: the branch is already decided by the group.
      Node branch = captures.containsKey(c.index()) ? c.yes() : c.no();
      return render(branch, captures, prng);
    }
    throw new IllegalStateException("regex: unhandled node " + node);
  }

  /** The longest string the pattern can produce — computed before generating, never after. */
  private static long maxLength(Node node, Map<Integer, Long> captureMaxLengths) {
    if (node instanceof Empty) {
      return 0;
    }
    if (node instanceof Literal || node instanceof Chars) {
      return 1;
    }
    if (node instanceof Sequence s) {
      long total = 0;
      for (Node part : s.parts()) {
        total = guard(total + maxLength(part, captureMaxLengths));
      }
      return total;
    }
    if (node instanceof Alternation a) {
      long best = 0;
      for (Node choice : a.choices()) {
        best = Math.max(best, maxLength(choice, captureMaxLengths));
      }
      return best;
    }
    if (node instanceof Repeat r) {
      return guard(maxLength(r.node(), captureMaxLengths) * r.max());
    }
    if (node instanceof Capture c) {
      return c.maxLength();
    }
    if (node instanceof Backref b) {
      return captureMaxLengths.getOrDefault(b.index(), 0L);
    }
    if (node instanceof Conditional c) {
      return Math.max(
          maxLength(c.yes(), captureMaxLengths), maxLength(c.no(), captureMaxLengths));
    }
    throw new IllegalStateException("regex: unhandled node " + node);
  }

  /** A group name starts with a letter or {@code _} and holds letters, digits and {@code _}. */
  private static boolean isGroupName(String name) {
    if (name.isEmpty()) {
      return false;
    }
    char first = name.charAt(0);
    if (!((first >= 'A' && first <= 'Z') || (first >= 'a' && first <= 'z') || first == '_')) {
      return false;
    }
    for (int i = 1; i < name.length(); i++) {
      char ch = name.charAt(i);
      boolean ok =
          (ch >= 'A' && ch <= 'Z')
              || (ch >= 'a' && ch <= 'z')
              || (ch >= '0' && ch <= '9')
              || ch == '_';
      if (!ok) {
        return false;
      }
    }
    return true;
  }

  private static long guard(long value) {
    if (value < 0 || value > Integer.MAX_VALUE) {
      throw new IllegalArgumentException("regex: maximum length is too large");
    }
    return value;
  }

  // ── parsing ──────────────────────────────────────────────────────────────────────────────

  static final class Parser {
    /**
     * The pattern by character, not by UTF-16 unit: 😀 is one of them, to a class and a quantifier.
     */
    private final List<String> chars;
    private int pos;
    private int openGroups;
    private int captureCount;
    private int closedCaptureCount;
    final Map<Integer, Long> captureMaxLengths = new HashMap<>();
    /** Every name written down, so a repeat is caught even when nested. */
    private final Set<String> declaredNames = new LinkedHashSet<>();
    /** Names of groups that have CLOSED — the only ones a reference may reach. */
    private final Map<String, Integer> closedNames = new HashMap<>();

    Parser(String pattern) {
      this.chars = RegexEscape.characters(pattern);
    }

    Node parse() {
      Node node = alternation();
      if (!atEnd()) {
        throw error("unexpected \"" + peek() + "\"");
      }
      return node;
    }

    private Node alternation() {
      List<Node> choices = new ArrayList<>();
      choices.add(sequence());
      while ("|".equals(peek())) {
        pos++;
        choices.add(sequence());
      }
      return choices.size() == 1 ? choices.get(0) : new Alternation(List.copyOf(choices));
    }

    private Node sequence() {
      List<Node> parts = new ArrayList<>();
      while (!atEnd()) {
        String ch = peek();
        if (")".equals(ch) || "|".equals(ch)) {
          break;
        }
        parts.add(repeatedAtom());
      }
      if (parts.isEmpty()) {
        return new Empty();
      }
      return parts.size() == 1 ? parts.get(0) : new Sequence(List.copyOf(parts));
    }

    private Node repeatedAtom() {
      Node atom = atom();
      String ch = peek();
      if (ch == null) {
        return atom;
      }
      switch (ch) {
        case "?":
          pos++;
          return finishRepeat(atom, 0, 1);
        case "*":
          throw error("unbounded \"*\" quantifier is not allowed; use \"{0,n}\"");
        case "+":
          throw error("unbounded \"+\" quantifier is not allowed; use \"{1,n}\"");
        case "{":
          return boundedRepeat(atom);
        default:
          return atom;
      }
    }

    private Node finishRepeat(Node node, int min, int max) {
      if (max < min) {
        throw error("invalid quantifier bounds {" + min + "," + max + "}");
      }
      String next = peek();
      if ("?".equals(next)) {
        throw error("lazy quantifiers are not supported");
      }
      if ("*".equals(next) || "+".equals(next) || "{".equals(next)) {
        throw error("stacked quantifiers are not supported");
      }
      return new Repeat(node, min, max);
    }

    private Node boundedRepeat(Node node) {
      expect("{");
      String minText = digits();
      if (minText.isEmpty()) {
        throw error("quantifier must start with a number");
      }
      int min = safeInt(minText);
      if ("}".equals(peek())) {
        pos++;
        return finishRepeat(node, min, min);
      }
      expect(",");
      String maxText = digits();
      if (maxText.isEmpty()) {
        throw error("unbounded \"{n,}\" quantifier is not allowed; use \"{n,m}\"");
      }
      int max = safeInt(maxText);
      expect("}");
      return finishRepeat(node, min, max);
    }

    private Node atom() {
      String ch = peek();
      if (ch == null) {
        return new Empty();
      }
      switch (ch) {
        case "(":
          if (openGroups == MAX_GROUP_NESTING) {
            throw error("groups nest deeper than " + MAX_GROUP_NESTING + " levels");
          }
          openGroups++;
          Node group = group();
          openGroups--;
          return group;
        case "[":
          return charClass();
        case "\\":
          return escape();
        case ".":
          pos++;
          return chars(PRINTABLE_ASCII);
        case "^":
        case "$":
          // Anchors match a position rather than a character, and a generated value is the
          // whole string, so both are already true. They contribute nothing.
          pos++;
          return new Empty();
        case "*":
        case "+":
        case "?":
        case "{":
          throw error("quantifier \"" + ch + "\" has no target");
        default:
          pos++;
          return new Literal(ch);
      }
    }

    private Node group() {
      expect("(");
      boolean capturing = true;
      String name = null;
      if ("?".equals(peek())) {
        if (startsHere("?:")) {
          pos += 2;
          capturing = false;
        } else if (startsHere("?(")) {
          pos += 2;
          return conditional();
        } else if (startsHere("?<") && !atLookbehind()) {
          pos += 2;
          name = groupName();
        } else {
          throw error(
              "lookaround groups are not supported: they inspect text that already exists, and"
                  + " nothing here is matching anything");
        }
      }

      int index = 0;
      if (capturing) {
        index = ++captureCount;
      }

      Node node = alternation();
      expect(")");

      if (!capturing) {
        return node;
      }
      // A backreference is only legal once its group has closed, which is what this tracks.
      closedCaptureCount = Math.max(closedCaptureCount, index);
      long groupMax = maxLength(node, captureMaxLengths);
      captureMaxLengths.put(index, groupMax);
      if (name != null) {
        closedNames.put(name, index);
      }
      return new Capture(index, node, groupMax);
    }

    /** {@code (?<=} and {@code (?<!} are lookbehind, not a group whose name begins with "=". */
    private boolean atLookbehind() {
      return startsHere("?<=") || startsHere("?<!");
    }

    /** The {@code name} of {@code (?<name>…)}, up to the closing {@code >}. */
    private String groupName() {
      int start = pos;
      while (!atEnd() && !">".equals(peek())) {
        pos++;
      }
      String name = textFrom(start);
      expect(">");
      if (name.isEmpty()) {
        throw error("a named group needs a name: (?<area>...)");
      }
      if (!isGroupName(name)) {
        throw error(
            "group name \""
                + name
                + "\" must start with a letter or \"_\" and hold only letters, digits and \"_\"");
      }
      // Checked where the name is WRITTEN, not where the group closes, so a repeat is caught
      // even when one named group sits inside another.
      if (declaredNames.contains(name)) {
        throw error("group name \"" + name + "\" is already used");
      }
      declaredNames.add(name);
      return name;
    }

    /** {@code (?(area)yes|no)} — the {@code (?(} is already consumed. */
    private Node conditional() {
      int start = pos;
      while (!atEnd() && !")".equals(peek())) {
        pos++;
      }
      String test = textFrom(start);
      expect(")");
      int index = conditionalTest(test);

      Node yes = sequence();
      Node no = new Empty();
      if ("|".equals(peek())) {
        pos++;
        no = sequence();
      }
      if ("|".equals(peek())) {
        throw error(
            "a conditional group takes at most two branches: (?(area)yes|no). Group a choice of"
                + " its own: (?(area)(?:x|y)|z)");
      }
      expect(")");
      return new Conditional(index, yes, no);
    }

    private int conditionalTest(String test) {
      if (test.isEmpty()) {
        throw error("a conditional group needs a group to test: (?(area)yes|no)");
      }
      if (isDigit(test.substring(0, 1))) {
        int index = safeInt(test);
        if (index <= 0 || index > closedCaptureCount) {
          throw error(
              "conditional group \"(?("
                  + test
                  + ")...)\" tests group "
                  + test
                  + ", which is not generated yet");
        }
        return index;
      }
      Integer index = closedNames.get(test);
      if (index == null) {
        throw error(
            "conditional group \"(?("
                + test
                + ")...)\" tests group \""
                + test
                + "\", which is not generated yet");
      }
      return index;
    }

    /** {@code \k<area>} — the {@code \k} is already consumed. */
    private Node namedBackref() {
      if (!"<".equals(peek())) {
        throw error("a named backreference is written \"\\k<area>\"");
      }
      pos++;
      int start = pos;
      while (!atEnd() && !">".equals(peek())) {
        pos++;
      }
      String name = textFrom(start);
      expect(">");
      Integer index = closedNames.get(name);
      if (index == null) {
        throw error(
            "named backreference \"\\k<"
                + name
                + ">\" points to a group that is not generated yet");
      }
      return new Backref(index);
    }

    private Node charClass() {
      expect("[");
      boolean negated = "^".equals(peek());
      if (negated) {
        pos++;
      }

      List<String> collected = new ArrayList<>();
      boolean sawAtom = false;
      while (!atEnd() && !"]".equals(peek())) {
        sawAtom = true;
        ClassAtom start = classAtom();
        if ("-".equals(peek()) && peekNext() != null && !"]".equals(peekNext())) {
          pos++;
          ClassAtom end = classAtom();
          if (start.single == null || end.single == null) {
            throw error("character class ranges must use single-character endpoints");
          }
          int lo = start.single.codePointAt(0);
          int hi = end.single.codePointAt(0);
          if (lo > hi) {
            throw error("invalid character range \"" + start.single + "-" + end.single + "\"");
          }
          collected.addAll(Alphabets.between(lo, hi));
        } else {
          collected.addAll(start.chars);
        }
      }

      expect("]");
      if (!sawAtom) {
        throw error("empty character classes are not supported");
      }

      Set<String> unique = new LinkedHashSet<>(collected);
      List<String> finalChars;
      if (negated) {
        finalChars = new ArrayList<>();
        for (String ch : PRINTABLE_ASCII) {
          if (!unique.contains(ch)) {
            finalChars.add(ch);
          }
        }
      } else {
        finalChars = new ArrayList<>(unique);
      }
      if (finalChars.isEmpty()) {
        throw error("character class has no available characters");
      }
      return chars(finalChars);
    }

    private record ClassAtom(List<String> chars, String single) {}

    private ClassAtom classAtom() {
      String ch = peek();
      if (ch == null) {
        throw error("unterminated character class");
      }
      if ("\\".equals(ch)) {
        return classEscape();
      }
      pos++;
      return new ClassAtom(List.of(ch), ch);
    }

    private ClassAtom classEscape() {
      expect("\\");
      String ch = escapedChar();
      switch (ch) {
        case "d":
          return new ClassAtom(DIGITS, null);
        case "D":
          return new ClassAtom(inverse(DIGITS), null);
        case "w":
          return new ClassAtom(WORD, null);
        case "W":
          return new ClassAtom(inverse(WORD), null);
        case "s":
          return new ClassAtom(SPACES, null);
        case "S":
          return new ClassAtom(inverse(SPACES), null);
        case "a":
          return new ClassAtom(namedAlphabet(), null);
        case "n":
        case "r":
          throw error("multiline escapes are not supported");
        case "t":
          return new ClassAtom(List.of("\t"), "\t");
        case "p":
        case "P":
          throw error("Unicode property classes are not supported");
        case "x":
        case "u":
          {
            String code = RegexEscape.hexEscape(ch, this::nextRaw, this::error);
            return new ClassAtom(List.of(code), code);
          }
        default:
          {
            String literal = RegexEscape.escapedLiteral(ch, this::error);
            return new ClassAtom(List.of(literal), literal);
          }
      }
    }

    private Node escape() {
      expect("\\");
      String ch = escapedChar();
      if (isDigit(ch)) {
        String indexText = ch + digits();
        int index = safeInt(indexText);
        if (index <= 0 || index > closedCaptureCount) {
          throw error(
              "backreference \"\\" + indexText + "\" points to a group that is not generated yet");
        }
        return new Backref(index);
      }

      switch (ch) {
        case "k":
          return namedBackref();
        case "d":
          return chars(DIGITS);
        case "D":
          return chars(inverse(DIGITS));
        case "w":
          return chars(WORD);
        case "W":
          return chars(inverse(WORD));
        case "s":
          return chars(SPACES);
        case "S":
          return chars(inverse(SPACES));
        case "a":
          return chars(namedAlphabet());
        case "n":
        case "r":
          throw error("multiline escapes are not supported");
        case "t":
          return new Literal("\t");
        case "p":
        case "P":
          throw error("Unicode property classes are not supported");
        case "x":
        case "u":
          return new Literal(RegexEscape.hexEscape(ch, this::nextRaw, this::error));
        default:
          return new Literal(RegexEscape.escapedLiteral(ch, this::error));
      }
    }

    /** {@code \a{name}} — a named alphabet, the escape that has no equivalent anywhere else. */
    private List<String> namedAlphabet() {
      // `\a` on its own is a letter with a backslash, and is refused as every other one is.
      if (!"{".equals(peek())) {
        RegexEscape.escapedLiteral("a", this::error);
      }
      expect("{");
      StringBuilder name = new StringBuilder();
      while (!atEnd() && !"}".equals(peek())) {
        name.append(peek());
        pos++;
      }
      expect("}");
      if (name.length() == 0) {
        throw error("alphabet escape \"\\a{...}\" requires a non-empty name");
      }
      if (!name.toString().matches("^[A-Za-z0-9._-]+$")) {
        throw error("invalid alphabet name \"" + name + "\"");
      }
      List<String> resolved = Alphabets.chars(name.toString());
      if (resolved == null) {
        throw error("unknown alphabet \"" + name + "\"");
      }
      return resolved;
    }

    /** One character of the pattern, consumed — null at the end. */
    private String nextRaw() {
      String ch = peek();
      if (ch != null) {
        pos++;
      }
      return ch;
    }

    private String escapedChar() {
      String ch = peek();
      if (ch == null) {
        throw error("dangling escape at end of pattern");
      }
      pos++;
      return ch;
    }

    private String digits() {
      StringBuilder out = new StringBuilder();
      while (!atEnd() && isDigit(peek())) {
        out.append(peek());
        pos++;
      }
      return out.toString();
    }

    private void expect(String expected) {
      String actual = peek();
      if (!expected.equals(actual)) {
        throw error(
            "expected \"" + expected + "\" but found \"" + (actual == null ? "end of pattern" : actual) + "\"");
      }
      pos++;
    }

    private boolean startsHere(String text) {
      return RegexEscape.standsAt(chars, pos, text);
    }

    private String textFrom(int start) {
      return String.join("", chars.subList(start, pos));
    }

    private boolean atEnd() {
      return pos >= chars.size();
    }

    private String peek() {
      return atEnd() ? null : chars.get(pos);
    }

    private String peekNext() {
      return pos + 1 >= chars.size() ? null : chars.get(pos + 1);
    }

    private int safeInt(String text) {
      try {
        int value = Integer.parseInt(text);
        if (value < 0) {
          throw error("invalid quantifier number \"" + text + "\"");
        }
        return value;
      } catch (NumberFormatException e) {
        throw error("invalid quantifier number \"" + text + "\"");
      }
    }

    private IllegalArgumentException error(String message) {
      return new IllegalArgumentException("regex: " + message + " at offset " + pos);
    }
  }

  static boolean isDigit(String ch) {
    return ch != null && ch.length() == 1 && ch.charAt(0) >= '0' && ch.charAt(0) <= '9';
  }

  private static Node chars(List<String> values) {
    return new Chars(List.copyOf(new LinkedHashSet<>(values)));
  }

  static List<String> inverse(List<String> excluded) {
    Set<String> exclude = new LinkedHashSet<>(excluded);
    List<String> out = new ArrayList<>();
    for (String ch : PRINTABLE_ASCII) {
      if (!exclude.contains(ch)) {
        out.add(ch);
      }
    }
    return out;
  }
}
