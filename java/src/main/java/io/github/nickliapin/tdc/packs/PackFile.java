package io.github.nickliapin.tdc.packs;

import io.github.nickliapin.tdc.format.PlainText;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;

/**
 * One pack file as written: the {@code ---} header, if it has one, and the lines under it.
 *
 * <p>The address scan and the loader used to read the header each in its own way, and disagreed
 * about it: one lowercased the keys and skipped comments, the other did not. There is one reader
 * now, and it reads as the reference does: keys in any case, {@code #} comments and blank lines
 * skipped, blank lines before the first fence allowed, every body line trimmed and the blank ones
 * left out. A header that is never closed takes the whole file, and the body is then empty.
 *
 * @param strayLine the first header line nothing reads, or null: its key is not in {@link #KEYS}, or
 *     it has none. An indented line is the rest of the value above it, and is never one.
 * @param utf8 false when the bytes are in another encoding: the header says where the pack belongs,
 *     and the rest is lost
 */
record PackFile(
    boolean hasHeader,
    Map<String, String> header,
    String strayLine,
    List<String> values,
    boolean utf8) {

  private static final String FENCE = "---";

  /** Every key a header may hold. */
  static final List<String> KEYS =
      List.of(
          "address",
          "column",
          "delimiter",
          "description",
          "file",
          "generator",
          "header",
          "inject",
          "locale",
          "weight",
          "weighted");

  String key(String name) {
    return header.get(name);
  }

  static PackFile parse(byte[] bytes) {
    String text = PlainText.decodeOrNull(bytes);
    return text == null
        ? parse(new String(bytes, StandardCharsets.UTF_8), false)
        : parse(text, true);
  }

  private static PackFile parse(String text, boolean utf8) {
    List<String> lines = List.of(text.split("\n", -1));
    int at = 0;
    while (at < lines.size() && trim(lines.get(at)).isEmpty()) {
      at++;
    }
    if (at >= lines.size() || !trim(lines.get(at)).equals(FENCE)) {
      return new PackFile(false, Map.of(), null, body(lines, 0), utf8);
    }
    Map<String, String> header = new HashMap<>();
    String stray = null;
    for (int i = at + 1; i < lines.size(); i++) {
      String line = trim(lines.get(i));
      if (line.equals(FENCE)) {
        return new PackFile(true, header, stray, body(lines, i + 1), utf8);
      }
      if (line.isEmpty() || line.startsWith("#")) {
        continue;
      }
      int colon = line.indexOf(':');
      String key = colon < 0 ? "" : trim(line.substring(0, colon)).toLowerCase(Locale.ROOT);
      if (stray == null && !KEYS.contains(key) && !isSpace(lines.get(i).charAt(0))) {
        stray = line;
      }
      if (!key.isEmpty()) {
        header.put(key, trim(line.substring(colon + 1)));
      }
    }
    return new PackFile(true, header, stray, List.of(), utf8);
  }

  private static List<String> body(List<String> lines, int from) {
    List<String> body = new ArrayList<>(Math.max(0, lines.size() - from));
    for (int i = from; i < lines.size(); i++) {
      String line = trim(lines.get(i));
      if (!line.isEmpty()) {
        body.add(line);
      }
    }
    return body;
  }

  /**
   * Without the spaces at either end, as the reference counts spaces: the no-break ones and the
   * byte-order mark a Windows editor leaves are among them, and {@code strip()} keeps both.
   */
  static String trim(String text) {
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

  private static boolean isSpace(char c) {
    return Character.isSpaceChar(c) || (c >= '\t' && c <= '\r') || c == '\uFEFF';
  }
}
