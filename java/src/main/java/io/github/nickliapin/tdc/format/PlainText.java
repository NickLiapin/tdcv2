package io.github.nickliapin.tdc.format;

import java.io.IOException;
import java.nio.ByteBuffer;
import java.nio.charset.CharacterCodingException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;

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

  /**
   * The text of a file in the one encoding TDC reads.
   *
   * <p>Decoded anyway, a file in another encoding loses every letter outside ASCII, so it is
   * refused by name, in the same words in all five implementations.
   */
  public static String read(Path path) throws IOException {
    return decode(Files.readAllBytes(path), path);
  }

  /** The same for a file that has been read already. */
  public static String decode(byte[] bytes, Path path) {
    String text = decodeOrNull(bytes);
    if (text == null) {
      throw new IllegalArgumentException(notUtf8(path.toString()));
    }
    return of(text);
  }

  /** The text of the bytes, or null when they are in another encoding. */
  public static String decodeOrNull(byte[] bytes) {
    try {
      return StandardCharsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(bytes)).toString();
    } catch (CharacterCodingException e) {
      return null;
    }
  }

  /** The same words in all five implementations. */
  public static String notUtf8(String path) {
    return "\"" + path + "\" is not UTF-8 text — save it as UTF-8 and run again";
  }

  public static String of(String raw) {
    String text = raw.startsWith("\uFEFF") ? raw.substring(1) : raw;
    return text.replace("\r\n", "\n");
  }
}
