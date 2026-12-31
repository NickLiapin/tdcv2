package io.github.nickliapin.tdc.format;

import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import java.util.Optional;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;
import java.util.function.Predicate;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * {@code ${{Name}}} and {@code ${{Name|upper|mask:xxx}}} inside a {@code <data>}.
 *
 * <p>The marker itself is configurable through {@code <env inject="...">}: the {@code %} in it
 * stands for the name, and everything around it is the delimiter. A config generating shell
 * scripts can set {@code inject="<<%>>"} and stop fighting with dollar signs.
 *
 * <p>A name that matches no sequence is left exactly as it was written, marker and all. Replacing
 * it with an empty string would hide a typo inside data that still looks well-formed; leaving
 * {@code ${{Gendre}}} in the output makes it obvious on the first row.
 */
public final class Interpolate {

  /** Reads the {@code inject} attribute; the greedy group picks the rightmost usable {@code %}. */
  private static final Pattern INJECT_SHAPE = Pattern.compile("(.+)%(.+)");

  // Optional, not a nullable value: a ConcurrentHashMap cannot cache "this inject has no
  // slot" as null, so it would recompile that pattern on every single line.
  private static final Map<String, Optional<Pattern>> PATTERN_CACHE = new ConcurrentHashMap<>();

  /** What a name resolves to on the row being rendered. */
  public interface Lookup {
    boolean has(String name);

    String value(String name);

    /**
     * {@code name}'s elements when it is a list column, for a condition's list functions;
     * {@code null} for anything else. Interpolation itself prints the text.
     */
    default java.util.List<String> items(String name) {
      return null;
    }
  }

  private Interpolate() {}

  public static String apply(String text, String inject, Lookup lookup) {
    Pattern pattern = pattern(inject);
    if (pattern == null) {
      // An inject with no `%` names nothing, so there is nothing to substitute.
      return text;
    }

    Matcher m = pattern.matcher(text);
    StringBuilder out = new StringBuilder();
    int last = 0;
    while (m.find()) {
      out.append(text, last, m.start());
      Reference ref = parseReference(m.group(1));
      if (!lookup.has(ref.name())) {
        out.append(m.group());
      } else {
        out.append(filtered(lookup.value(ref.name()), ref));
      }
      last = m.end();
    }
    out.append(text.substring(last));
    return out.toString();
  }

  /** The names a text refers to, in the order it reads, for a check that they exist. */
  public static List<String> namesIn(String text, String inject) {
    Pattern pattern = pattern(inject);
    return pattern == null
        ? List.of()
        : pattern.matcher(text).results().map(m -> parseReference(m.group(1)).name()).toList();
  }

  /**
   * What is wrong with an {@code inject} pattern, in words, or {@code null} when it can be used.
   *
   * <p>The renderer splits it on {@code (.+)%(.+)}, so it needs one {@code %} with text on BOTH
   * sides. A pattern that cannot be split stops interpolation altogether, and every reference
   * reaches the output as it is written. Asked of {@code <env inject=>} and of a pack header's
   * {@code inject:} alike.
   */
  public static String injectFault(String pattern) {
    int holes = 0;
    for (int i = 1; i + 1 < pattern.length(); i++) {
      if (pattern.charAt(i) == '%') {
        holes++;
      }
    }
    if (holes == 1) {
      return null;
    }
    String named = "inject pattern \"" + pattern + "\"";
    if (holes > 1) {
      return named + " marks " + holes + " holes — one marker has room for one";
    }
    return pattern.contains("%")
        ? named
            + " has nothing on both sides of its \"%\" — interpolation will never match"
        : named + " has no \"%\" placeholder — interpolation will never match";
  }

  /**
   * Can the template come out with nothing in it, when {@code blank} says which columns can be
   * empty?
   *
   * <p>Any text outside a reference is there on every row. A filter may turn an empty cell into
   * something ({@code csv} prints its quotes, a mask its own characters) and a value into nothing: a
   * {@code slice} past its end, a {@code replace} that takes a word away.
   */
  public static boolean canPrintNothing(String text, String inject, Predicate<String> blank) {
    Pattern pattern = pattern(inject);
    if (pattern == null) {
      return text.isEmpty();
    }
    Matcher m = pattern.matcher(text);
    int last = 0;
    while (m.find()) {
      Reference ref = parseReference(m.group(1));
      boolean nothing =
          m.start() == last
              && ((blank.test(ref.name()) && filtered("", ref).isEmpty())
                  || filtered("x", ref).isEmpty()
                  || ref.filters().stream().anyMatch(Interpolate::erases));
      if (!nothing) {
        return false;
      }
      last = m.end();
    }
    return last == text.length();
  }

  private static String filtered(String value, Reference ref) {
    String out = value;
    for (Filter f : ref.filters()) {
      out = Transforms.applyFilter(f.kind(), f.arg(), out);
    }
    return out;
  }

  /** A {@code replace:from,to} with nothing after the comma, or no comma at all. */
  private static boolean erases(Filter f) {
    String arg = f.arg() == null ? "" : f.arg();
    return "replace".equals(f.kind()) && (!arg.contains(",") || arg.endsWith(","));
  }

  /**
   * The one column {@code text} prints and nothing else — <code>${{Name}}</code>, filters and all —
   * or {@code null} when it holds anything more.
   */
  public static String soleReference(String text, String inject) {
    Pattern pattern = pattern(inject);
    Matcher only = pattern == null ? null : pattern.matcher(text);
    return only != null && only.lookingAt() && only.end() == text.length()
        ? parseReference(only.group(1)).name()
        : null;
  }

  private record Filter(String kind, String arg) {}

  private record Reference(String name, List<Filter> filters) {}

  /**
   * The filters of a reference as they are written, for the renderer and the validator alike.
   *
   * <p>A space is part of an argument — {@code replace:_, } puts one in — except the one that
   * only lays the reference out: one before the next {@code |}, and one before the closing braces
   * when the reference opens with a space too, as <code>${{ Name | upper }}</code> does.
   */
  public static List<String> filterTexts(String raw) {
    if (raw.indexOf('|') < 0) {
      return List.of();
    }
    String[] parts = raw.split("\\|", -1);
    List<String> out = new ArrayList<>();
    for (int i = 1; i < parts.length; i++) {
      String piece = parts[i];
      boolean spaced = i < parts.length - 1 || raw.startsWith(" ");
      out.add(spaced && piece.endsWith(" ") ? piece.substring(0, piece.length() - 1) : piece);
    }
    return out;
  }

  /** Filters whose argument is text, where a space is a character like any other. */
  private static final Set<String> TEXT_ARGUMENT = Set.of("mask", "replace", "group");

  /**
   * {@code NAME ( "|" filter )*}, where a filter is a bare word or {@code word:arg}. The argument
   * runs to the next {@code |}, which is why a mask pattern may contain anything but a pipe.
   */
  private static Reference parseReference(String raw) {
    int bar = raw.indexOf('|');
    String name = Whitespace.trim(bar < 0 ? raw : raw.substring(0, bar));
    List<Filter> filters = new ArrayList<>();
    for (String piece : filterTexts(raw)) {
      int colon = piece.indexOf(':');
      if (colon < 0) {
        String kind = Whitespace.trim(piece);
        if (!kind.isEmpty()) {
          filters.add(new Filter(kind, null));
        }
      } else {
        String kind = Whitespace.trim(piece.substring(0, colon));
        if (!kind.isEmpty()) {
          String arg = piece.substring(colon + 1);
          filters.add(new Filter(kind, TEXT_ARGUMENT.contains(kind) ? arg : Whitespace.trim(arg)));
        }
      }
    }
    return new Reference(name, filters);
  }

  /** Empty when the inject has no {@code %} slot at all. */
  private static Pattern pattern(String inject) {
    String key = inject == null || inject.isEmpty() ? "${{%}}" : inject;
    return PATTERN_CACHE
        .computeIfAbsent(
            key,
            k -> {
              Matcher shape = INJECT_SHAPE.matcher(k);
              if (!shape.matches()) {
                return Optional.empty();
              }
              return Optional.of(
                  Pattern.compile(
                      Pattern.quote(shape.group(1)) + "([^\\n\\r\\u2028\\u2029]+?)" + Pattern.quote(shape.group(2))));
            })
        .orElse(null);
  }
}
