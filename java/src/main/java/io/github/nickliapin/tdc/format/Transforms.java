package io.github.nickliapin.tdc.format;

import java.util.ArrayList;
import java.util.List;
import java.util.Locale;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * Text transforms applied to a finished value.
 *
 * <p>Shared by three places that all mean the same thing: the {@code case=} attribute on a
 * {@code <gen>}, the compute tags, and the {@code ${{Name|upper}}} interpolation filters. One
 * implementation, so the three cannot drift apart.
 */
public final class Transforms {

  public static final List<String> CASE_TRANSFORMS = List.of("upper", "lower", "capitalize", "title");

  /** Every name accepted after a {@code |} inside an interpolation. */
  public static final List<String> FILTER_NAMES =
      List.of(
          "upper", "lower", "capitalize", "title", "mask", "slice", "replace", "trim", "group",
          "compact", "csv", "sql", "json");

  private Transforms() {}

  public static boolean isCaseTransform(String name) {
    return CASE_TRANSFORMS.contains(name);
  }

  public static boolean isFilterName(String name) {
    return FILTER_NAMES.contains(name);
  }

  /**
   * Apply one interpolation filter.
   *
   * <p>An unknown filter passes the value through untouched. Filters are lenient by design and
   * the validator is where a typo gets named; failing here would turn a misspelling into a dead
   * run rather than a visible oddity in the output.
   */
  public static String applyFilter(String kind, String arg, String value) {
    String a = arg == null ? "" : arg;
    return switch (kind) {
      case "mask" -> Mask.apply(a, value);
      case "slice" -> {
        String[] parts = a.split(",", -1);
        Integer to = parts.length < 2 || parts[1].isEmpty() ? null : intOr(parts[1], null);
        yield slice(value, parts.length > 0 ? intOr(parts[0], 0) : 0, to);
      }
      case "replace" -> {
        int comma = a.indexOf(',');
        String from = comma < 0 ? a : a.substring(0, comma);
        String to = comma < 0 ? "" : a.substring(comma + 1);
        yield from.isEmpty() ? value : value.replace(from, to);
      }
      case "trim" -> Whitespace.trim(value);
      case "group" -> {
        int comma = a.indexOf(',');
        String size = Whitespace.trim(comma < 0 ? a : a.substring(0, comma));
        String sep = comma < 0 ? " " : a.substring(comma + 1);
        yield group(value, size.isEmpty() ? 3 : intOr(size, 3), sep);
      }
      case "compact" -> compact(value, a.isEmpty() ? 36 : intOr(a, 36));
      case "csv" -> csv(value);
      case "sql" -> sql(value);
      case "json" -> json(value, arg == null || arg.isEmpty() ? null : arg);
      case "upper", "lower", "capitalize", "title" -> applyCase(kind, value);
      default -> value;
    };
  }

  /** A substring by code-point index, {@code [from, to)}; a missing {@code to} means the end. */
  public static String slice(String s, int from, Integer to) {
    List<String> cp = Mask.codePoints(s);
    int n = cp.size();
    // Negative counts from the END, which is what the reference's Array.slice does and what
    // Python's own slicing does. Clamping a negative to zero — as this used to — turned
    // `slice:-3` from "the last three characters" into "all of them", quietly, in one
    // implementation out of three.
    int f = from < 0 ? Math.max(0, n + from) : Math.min(from, n);
    int t = to == null ? n : (to < 0 ? Math.max(0, n + to) : Math.min(to, n));
    if (t <= f) {
      return "";
    }
    return String.join("", cp.subList(f, t));
  }

  /** Group characters from the <em>right</em>, so a number's last group stays whole. */
  public static String group(String s, int size, String sep) {
    if (size <= 0 || s.isEmpty()) {
      return s;
    }
    // A number is grouped where a person groups one: the digits BEFORE the point, and neither the
    // fraction nor the sign. Chunking the whole string from the right put the space in the fraction
    // — 1234.56 came out "1 234 .56" — and counted the minus as a digit, so -123 came out "-,123".
    // Plain digits read the same either way: group:4 on a card number gives the blocks it was
    // written for, and any other string is chunked whole.
    Matcher number = NUMBER.matcher(s);
    if (number.matches()) {
      String fraction = number.group(3) == null ? "" : number.group(3);
      return number.group(1) + chunkFromRight(number.group(2), size, sep) + fraction;
    }
    return chunkFromRight(s, size, sep);
  }

  private static final Pattern NUMBER = Pattern.compile("([+-]?)(\\d+)(\\.\\d+)?");

  private static String chunkFromRight(String s, int size, String sep) {
    List<String> cp = Mask.codePoints(s);
    if (cp.isEmpty()) {
      return s;
    }
    List<String> out = new ArrayList<>();
    for (int end = cp.size(); end > 0; end -= size) {
      out.add(0, String.join("", cp.subList(Math.max(0, end - size), end)));
    }
    return String.join(sep, out);
  }

  /**
   * Write a whole number in a shorter alphabet: {@code 1000000} becomes {@code lfls}.
   *
   * <p>The point is a unique suffix that stays readable at scale. A row id appended to a
   * generated address keeps it unique, but {@code john.smith2000000000@} is nobody's email; in
   * base 36 the same id is six characters and covers two billion rows.
   *
   * <p>Lowercase only, and deliberately. Base 62 would be shorter, but many systems fold the
   * local part of an address to lower case, so {@code aB} and {@code Ab} would merge and quietly
   * reintroduce the duplicates the suffix exists to prevent.
   */
  public static String compact(String value, int base) {
    String text = Whitespace.trim(value);
    if (!text.matches("^-?\\d+$") || base < 2 || base > 36) {
      return value;
    }
    try {
      return Long.toString(Long.parseLong(text), base);
    } catch (NumberFormatException e) {
      return value;
    }
  }

  /**
   * Quote a value for CSV, per RFC 4180.
   *
   * <p>{@code <data>} assembles text and knows nothing about the file being written, so a value
   * containing the delimiter silently splits the row — a product named {@code Knife set, 3 pcs}
   * turns one seven-field row into eight fields, with category landing in price and price in
   * quantity, and nothing anywhere reporting an error.
   *
   * <p>Quoted unconditionally rather than only when needed: a rule with no exceptions is one
   * nobody has to remember, every reader accepts redundant quotes, and "only when it contains a
   * comma" is exactly the reasoning that loses to a newline later.
   */
  public static String csv(String value) {
    return "\"" + value.replace("\"", "\"\"") + "\"";
  }

  /**
   * Escape a value for a single-quoted SQL literal by doubling apostrophes.
   *
   * <p>{@code O'Brien} closes the string early and the statement fails to parse — or worse, in
   * generated data, parses into something else. The body only, with no surrounding quotes, so
   * the config keeps writing {@code '${{Name|sql}}'} and the shape of the statement stays
   * visible where it is written.
   */
  /**
   * A value as a complete JSON value: a quoted, escaped string, or {@code null} when empty.
   *
   * <p>With a separator ({@code json:;}) the cell is a LIST — a {@code repeat=} column joined with
   * that separator — and comes out as an array of strings, {@code []} when empty. Elements are
   * trimmed, so the space of a {@code ", "} separator needs no writing. Written by hand:
   * the five implementations must agree byte for byte, and their JSON libraries do not.
   */
  public static String json(String value, String separator) {
    if (separator == null) return value.isEmpty() ? "null" : jsonString(value);
    if (value.isEmpty()) return "[]";
    StringBuilder out = new StringBuilder("[");
    int from = 0;
    while (true) {
      int at = value.indexOf(separator, from);
      String part = at < 0 ? value.substring(from) : value.substring(from, at);
      if (from > 0) out.append(", ");
      out.append(jsonString(Whitespace.trim(part)));
      if (at < 0) break;
      from = at + separator.length();
    }
    return out.append(']').toString();
  }

  /** {@code "…"}: quote, backslash and the control characters escaped; everything else as is. */
  private static String jsonString(String value) {
    StringBuilder out = new StringBuilder(value.length() + 2).append('"');
    for (int i = 0; i < value.length(); i++) {
      char ch = value.charAt(i);
      switch (ch) {
        case '"' -> out.append("\\\"");
        case '\\' -> out.append("\\\\");
        case '\n' -> out.append("\\n");
        case '\r' -> out.append("\\r");
        case '\t' -> out.append("\\t");
        case '\b' -> out.append("\\b");
        case '\f' -> out.append("\\f");
        default -> {
          if (ch < 0x20) out.append(String.format("\\u%04x", (int) ch));
          else out.append(ch);
        }
      }
    }
    return out.append('"').toString();
  }

  public static String sql(String value) {
    return value.replace("'", "''");
  }

  private static Integer intOr(String raw, Integer fallback) {
    try {
      return Integer.valueOf(Whitespace.trim(raw));
    } catch (NumberFormatException e) {
      return fallback;
    }
  }

  /**
   * A generator's {@code mask=} and then its {@code case=} on one cell; either may be absent.
   *
   * <p>An empty cell stays empty. A mask prints its own characters whatever it is handed, so a value
   * {@code missing=} took away used to come out as {@code -} or {@code () -}, and nothing downstream
   * could tell the hole from a value. A {@code missing_as} marker is a text like any other and is
   * masked.
   */
  public static String formatCell(String mask, String caseName, String value) {
    if (value.isEmpty()) {
      return value;
    }
    String masked = mask == null ? value : Mask.apply(mask, value);
    return caseName != null && isCaseTransform(caseName) ? applyCase(caseName, masked) : masked;
  }

  public static String applyCase(String name, String s) {
    return switch (name) {
      // ROOT, or a machine set to Turkish would write "İD" for "id".
      case "upper" -> s.toUpperCase(Locale.ROOT);
      case "lower" -> s.toLowerCase(Locale.ROOT);
      case "capitalize" -> upperFirst(s);
      // Only the first letter of each word moves; the rest is left as written, so an
      // already-correct "McDonald" is not flattened to "Mcdonald".
      case "title" -> titleCase(s);
      default -> throw new IllegalArgumentException("unknown case transform \"" + name + "\"");
    };
  }

  private static String titleCase(String s) {
    StringBuilder out = new StringBuilder(s.length());
    for (int i = 0; i < s.length(); ) {
      int end = i;
      while (end < s.length() && !Whitespace.isSpace(s.charAt(end))) {
        end++;
      }
      out.append(upperFirst(s.substring(i, end)));
      for (i = end; i < s.length() && Whitespace.isSpace(s.charAt(i)); i++) {
        out.append(s.charAt(i));
      }
    }
    return out.toString();
  }

  /** Uppercase the first character by code point, so a surrogate pair is not split. */
  private static String upperFirst(String word) {
    if (word.isEmpty()) {
      return word;
    }
    int first = word.codePointAt(0);
    int width = Character.charCount(first);
    return Character.toString(first).toUpperCase(Locale.ROOT) + word.substring(width);
  }
}
