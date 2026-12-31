package io.github.nickliapin.tdc.format;

/**
 * What counts as a space — one definition in all five, ECMAScript's.
 *
 * <p>{@code trim}, {@code title} and a mask's {@code w} all ask it, and Java answers it three ways,
 * none of them that one: {@code String.trim} takes everything up to U+0020, {@code strip} leaves
 * the no-break space a spreadsheet pads its cells with, and neither removes U+FEFF, the byte-order
 * mark it leaves at the head of a file.
 */
public final class Whitespace {

  /** One such character, for a pattern: {@code \\s} there is ASCII only. */
  public static final String CLASS = "[\\t-\\r\\p{Zs}\\u2028\\u2029\\uFEFF]";

  private Whitespace() {}

  public static boolean isSpace(int c) {
    return (c >= 0x09 && c <= 0x0D)
        || c == 0xFEFF
        || c == 0x2028
        || c == 0x2029
        || Character.getType(c) == Character.SPACE_SEPARATOR;
  }

  /** {@code String.prototype.trim}. */
  public static String trim(String s) {
    int from = 0;
    int to = s.length();
    while (from < to && isSpace(s.charAt(from))) {
      from++;
    }
    while (to > from && isSpace(s.charAt(to - 1))) {
      to--;
    }
    return s.substring(from, to);
  }
}
