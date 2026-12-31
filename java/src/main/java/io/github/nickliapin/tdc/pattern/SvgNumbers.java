package io.github.nickliapin.tdc.pattern;

/**
 * Numbers as SVG writes them inside an attribute: in a path, a list of points, a transform, a
 * {@code viewBox}, a length.
 *
 * <p>Read one character at a time, because the grammar leans on it: {@code 10-5} is two numbers,
 * {@code .5.5} is two, and the flags of an arc are one character each and need nothing after them,
 * so {@code 01100} is {@code 0}, {@code 1}, {@code 100} there. What does not fit is refused with
 * the place it was met at.
 */
final class SvgNumbers {

  /** How much of the text an error quotes. */
  private static final int QUOTED = 20;

  private final String text;

  /** What the text is, for an error. */
  private final String what;

  /** Where the reading stands. */
  private int at;

  SvgNumbers(String text, String what) {
    this.text = text;
    this.what = what;
  }

  static boolean isSpace(char c) {
    return c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '\f';
  }

  /**
   * The text without the spaces around it. The spaces are the ones SVG knows: what else a
   * language's own trim removes differs from one to the next.
   */
  static String trimmed(String text) {
    int from = 0;
    int to = text.length();
    while (from < to && isSpace(text.charAt(from))) {
      from++;
    }
    while (to > from && isSpace(text.charAt(to - 1))) {
      to--;
    }
    return text.substring(from, to);
  }

  int at() {
    return at;
  }

  boolean done() {
    return at >= text.length();
  }

  void space() {
    while (!done() && isSpace(text.charAt(at))) {
      at++;
    }
  }

  /** Spaces with at most one comma among them; whether the comma was there. */
  boolean comma() {
    space();
    if (!take(',')) {
      return false;
    }
    space();
    return true;
  }

  boolean take(char c) {
    if (done() || text.charAt(at) != c) {
      return false;
    }
    at++;
    return true;
  }

  /** The next character when it is one of these, or 0. */
  char oneOf(String chars) {
    if (done() || chars.indexOf(text.charAt(at)) < 0) {
      return 0;
    }
    return text.charAt(at++);
  }

  /** Latin letters, as many as follow. */
  String word() {
    int from = at;
    while (!done() && isLetter(text.charAt(at))) {
      at++;
    }
    return text.substring(from, at);
  }

  static boolean isLetter(char c) {
    return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
  }

  boolean atNumber() {
    return end() >= 0;
  }

  /** The number that begins here; null when none does or it is too large to hold. */
  Double tryNumber() {
    int end = end();
    double value = end < 0 ? Double.NaN : Double.parseDouble(text.substring(at, end));
    if (!Double.isFinite(value)) {
      return null;
    }
    at = end;
    return value;
  }

  double number() {
    Double value = tryNumber();
    if (value == null) {
      throw broken();
    }
    return value;
  }

  /** A flag of an arc: one character, {@code 0} or {@code 1}. */
  boolean flag() {
    char c = oneOf("01");
    if (c == 0) {
      throw broken();
    }
    return c == '1';
  }

  IllegalArgumentException broken() {
    return broken(at);
  }

  /** The error for text that cannot be read from {@code from} on. */
  IllegalArgumentException broken(int from) {
    StringBuilder rest = new StringBuilder();
    int length = 0;
    boolean spaced = false;
    for (int i = from; i < text.length() && length <= QUOTED; ) {
      int c = text.codePointAt(i);
      i += Character.charCount(c);
      boolean space = c < 128 && isSpace((char) c);
      if (space && spaced) {
        continue;
      }
      spaced = space;
      length++;
      if (length <= QUOTED) {
        rest.appendCodePoint(space ? ' ' : c);
      }
    }
    if (length == 0) {
      return new IllegalArgumentException("pattern: the " + what + " of the SVG ends too early");
    }
    return new IllegalArgumentException(
        "pattern: the "
            + what
            + " of the SVG cannot be read from \""
            + rest
            + (length > QUOTED ? "…" : "")
            + "\" on");
  }

  private boolean digitAt(int i) {
    return i < text.length() && text.charAt(i) >= '0' && text.charAt(i) <= '9';
  }

  private boolean signAt(int i) {
    return i < text.length() && (text.charAt(i) == '+' || text.charAt(i) == '-');
  }

  /** Where the number that begins here ends, or −1 when none does. */
  private int end() {
    int i = signAt(at) ? at + 1 : at;
    int whole = i;
    while (digitAt(i)) {
      i++;
    }
    int digits = i - whole;
    if (i < text.length() && text.charAt(i) == '.') {
      int fraction = ++i;
      while (digitAt(i)) {
        i++;
      }
      digits += i - fraction;
    }
    if (digits == 0) {
      return -1;
    }
    if (i < text.length() && (text.charAt(i) == 'e' || text.charAt(i) == 'E')) {
      int k = signAt(i + 1) ? i + 2 : i + 1;
      if (digitAt(k)) {
        i = k;
        while (digitAt(i)) {
          i++;
        }
      }
    }
    return i;
  }
}
