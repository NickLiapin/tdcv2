package io.github.nickliapin.tdc.packs;

import io.github.nickliapin.tdc.errors.Diagnostic;
import io.github.nickliapin.tdc.format.PlainText;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.stream.Collectors;

/**
 * What is wrong with a pack before its body is read: the encoding of the file, a line of the header
 * nothing reads, or a key this pack has no use for.
 *
 * <p>Such a line used to pass without a word, and the pack ran as if it had not been written: a
 * misspelt {@code wieght:} drew a uniform list, and {@code weighted: yes} drew the counts with the
 * values.
 */
final class HeaderFault {

  /** What a key works on. Without one of these it does nothing. */
  private static final Map<String, List<String>> WORKS_ON = new LinkedHashMap<>();

  static {
    WORKS_ON.put("column", List.of("file"));
    WORKS_ON.put("weight", List.of("file"));
    WORKS_ON.put("header", List.of("file"));
    WORKS_ON.put("delimiter", List.of("file", "weighted"));
    WORKS_ON.put("inject", List.of("generator"));
  }

  private static final Map<String, String> SHOWN =
      Map.of(
          "file", "\"file:\"",
          "weighted", "\"weighted: true\"",
          "generator", "\"generator:\"");

  private HeaderFault() {}

  /**
   * {@code weighted:} as a flag, read the way {@code header:} is, or null when it is no flag at all.
   */
  static Boolean weightedFlag(String value) {
    return switch (value == null ? "false" : value.toLowerCase(Locale.ROOT)) {
      case "true", "1" -> Boolean.TRUE;
      case "false", "0" -> Boolean.FALSE;
      default -> null;
    };
  }

  /** The sentence for the entry, or null when the file is text and its whole header is read. */
  static String of(String file, PackFile read) {
    if (!read.utf8()) {
      return "data-pack file " + PlainText.notUtf8(file);
    }
    String said = "data-pack file \"" + file + "\" has ";
    if (read.strayLine() != null) {
      return said + stray(read.strayLine());
    }
    Boolean weighted = weightedFlag(read.key("weighted"));
    if (weighted == null) {
      return said
          + "\"weighted: "
          + read.key("weighted")
          + "\" in its header — write true or false";
    }
    // A generator reads its body and nothing else; a table is read from its file.
    if (has(read, "generator")) {
      for (String key : List.of("file", "weighted", "column", "weight", "header", "delimiter")) {
        if (has(read, key)) {
          return said + nothing(key, "beside " + SHOWN.get("generator"));
        }
      }
    }
    if (has(read, "file") && weighted) {
      return said + nothing("weighted", "beside " + SHOWN.get("file"));
    }
    for (Map.Entry<String, List<String>> rule : WORKS_ON.entrySet()) {
      if (has(read, rule.getKey()) && rule.getValue().stream().noneMatch(on -> has(read, on))) {
        return said
            + nothing(
                rule.getKey(),
                "without "
                    + rule.getValue().stream().map(SHOWN::get).collect(Collectors.joining(" or ")));
      }
    }
    return null;
  }

  private static boolean has(PackFile read, String key) {
    return key.equals("weighted")
        ? Boolean.TRUE.equals(weightedFlag(read.key(key)))
        : read.key(key) != null;
  }

  private static String nothing(String key, String why) {
    return "the header key \"" + key + "\", which does nothing " + why;
  }

  private static String stray(String line) {
    int colon = line.indexOf(':');
    if (colon < 0) {
      return "a header line that is not \"key: value\": \"" + line + "\"";
    }
    String key = PackFile.trim(line.substring(0, colon));
    String near = Diagnostic.closestMatch(key.toLowerCase(Locale.ROOT), PackFile.KEYS);
    return "an unknown header key \""
        + key
        + "\" — "
        + (near.isEmpty()
            ? "a pack reads "
                + String.join(", ", PackFile.KEYS)
                + "; start a note with # and indent the rest of a long value"
            : "did you mean \"" + near + "\"?");
  }
}
