package io.github.nickliapin.tdc.lib;

import java.util.ArrayList;
import java.util.List;

/** Every {@code ${{…}}} written in a text. */
public final class References {

  private static final String OPEN = "${{";

  private References() {}

  /** What stands between the braces, and where the whole of it does. */
  public record Written(String body, int start, int end) {}

  /**
   * The references of a text, left to right.
   *
   * <p>The first closing brace after the opening ends the body, and it is a reference when a second
   * one follows. Read by hand: the regular expression for it gives the same answer, but from every
   * opening that nothing closes it reads on to the end of the text, so a long run of them took the
   * square of its length.
   */
  public static List<Written> in(String text) {
    List<Written> found = new ArrayList<>();
    int start = text.indexOf(OPEN);
    while (start >= 0) {
      int close = text.indexOf('}', start + OPEN.length());
      if (close < 0) {
        break;
      }
      int next = close + 1;
      if (text.startsWith("}", next)) {
        next++;
        found.add(new Written(text.substring(start + OPEN.length(), close), start, next));
      }
      start = text.indexOf(OPEN, next);
    }
    return found;
  }
}
