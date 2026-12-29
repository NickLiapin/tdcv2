package io.github.nickliapin.tdc.format;

/**
 * A text the way it reads, whichever editor saved it: no byte order mark, lines ending in {@code
 * \n}.
 *
 * <p>One config and one seed are one output. An editor on Windows ends lines with {@code \r\n}
 * and may put a byte order mark in front, neither of which anybody typed or can see. The {@code
 * \r} went into the output wherever a {@code <data>} or a quoted CSV field spanned lines, and the
 * mark made a config that looks perfect fail at its first character.
 */
public final class PlainText {

  private PlainText() {}

  public static String of(String raw) {
    String text = raw.startsWith("\uFEFF") ? raw.substring(1) : raw;
    return text.replace("\r\n", "\n");
  }
}
