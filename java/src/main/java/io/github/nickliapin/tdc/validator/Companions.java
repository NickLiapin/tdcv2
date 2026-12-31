package io.github.nickliapin.tdc.validator;

import io.github.nickliapin.tdc.format.Whitespace;
import java.util.Map;
import java.util.function.Predicate;

/**
 * An attribute that says something about another one, written without that other one.
 *
 * <p>{@code missing_as="N/A"} is what an empty cell prints, and with no {@code missing=} no cell is
 * empty; {@code oldest="30"} bounds the age of a birthday, and no birthday is drawn beside {@code
 * from=} and {@code to=}. Each of these was accepted by {@code check} and read by nobody, so the
 * column came out as if it had not been written. They are refused with the attribute they wait for.
 */
final class Companions {

  /** What to say about an attribute nobody reads. */
  record Unread(String message, String hint) {}

  /**
   * @param type the one type the rule is about; every type when it is null
   * @param holds whether the attribute it waits for is there
   */
  private record Companion(
      String type, Predicate<Map<String, String>> holds, String why, String hint) {}

  /** Where the values of a generator come from, for the types that do not read {@code value=}. */
  private static final Map<String, String> VALUE_COMES_FROM =
      Map.of(
          "file", "The values are the lines of the file src= names.",
          "formula", "The value is what expr= computes.",
          "http", "The values are what the service at src= answers.",
          "pattern", "The shape is drawn by points=, src=, or upper= and lower=.",
          "running", "The total is built from the column of= names.",
          "stat", "The statistic is taken over the column of= names.",
          "timeseries",
              "The series is built from base=, trend=, period=, amplitude= and noise=.");

  private static final Companion BIRTH =
      new Companion(
          "date",
          // Beside `of=` TDC264 refuses both ages with the rest of what bounds a draw.
          attrs -> "birth".equals(text(attrs, "value")) || written(attrs, "of"),
          "has no value=\"birth\" on the same <gen> — no birthday is drawn",
          "oldest= and youngest= bound the age in value=\"birth\". The bounds of any other date are "
              + "from= and to=.");

  private static final Map<String, Companion> COMPANIONS =
      Map.of(
          "missing_as",
          new Companion(
              null,
              attrs -> written(attrs, "missing"),
              "has no missing= on the same <gen> — no cell is left empty",
              "missing_as= is what an empty cell prints. Add missing=\"0.1\" to empty one cell in "
                  + "ten, or remove missing_as=."),
          "anomaly_factor",
          new Companion(
              null,
              attrs -> written(attrs, "anomaly"),
              "has no anomaly= on the same <gen> — no value becomes an outlier",
              "anomaly_factor= is how far an outlier is pushed. Add anomaly=\"0.05\" to push one "
                  + "value in twenty, or remove anomaly_factor=."),
          "oldest",
          BIRTH,
          "youngest",
          BIRTH,
          "precision",
          new Companion(
              "date",
              Companions::isDrawnDate,
              "has nothing to round — this date is not drawn from a range",
              "precision= is the step of a date drawn from a range. One fixed date is printed as it "
                  + "is, and a range walked by order=\"sequential\" moves by step=."),
          "decimals",
          new Companion(
              "file",
              attrs -> "quantile".equals(text(attrs, "read")),
              "has no read=\"quantile\" on the same <gen> — a line is printed as the file has it",
              "decimals= rounds the numbers read=\"quantile\" computes between the lines of the "
                  + "file. Add read=\"quantile\", or remove decimals=."),
          "delimiter",
          new Companion(
              "file",
              attrs -> written(attrs, "column"),
              "has no column= on the same <gen> — every line is one whole value",
              "delimiter= splits a line of a CSV file into columns. Add column= to read one of "
                  + "them, or remove delimiter=."),
          "period",
          new Companion(
              "timeseries",
              attrs -> written(attrs, "amplitude") || !hasWave(attrs.get("period")),
              "has no amplitude= on the same <gen> — the wave has no height",
              "Add amplitude= (how far the wave rises above the level), or remove period=."),
          "amplitude",
          new Companion(
              "timeseries",
              // Beside `peak_at=` TDC253 already asks for the period.
              attrs ->
                  written(attrs, "period")
                      || written(attrs, "peak_at")
                      || !hasWave(attrs.get("amplitude")),
              "has no period= on the same <gen> — the wave has no length",
              "Add period= (the length of one season, in rows), or remove amplitude=."));

  private Companions() {}

  private static String text(Map<String, String> attrs, String name) {
    return Whitespace.trim(attrs.getOrDefault(name, ""));
  }

  private static boolean written(Map<String, String> attrs, String name) {
    return !text(attrs, name).isEmpty();
  }

  /** A date the run draws: not one fixed day or moment, and not a range it walks. */
  private static boolean isDrawnDate(Map<String, String> attrs) {
    if ("sequential".equals(text(attrs, "order"))) {
      return false;
    }
    String value = text(attrs, "value");
    if (value.isEmpty() || "birth".equals(value) || value.contains("..")) {
      return true;
    }
    return attrs.containsKey("from") || attrs.containsKey("to") || attrs.containsKey("range");
  }

  /** Blank reads as absent, and {@code 0} on its own says "no wave" outright. */
  private static boolean hasWave(String list) {
    for (String entry : (list == null ? "" : list).split(",", -1)) {
      String period = Whitespace.trim(entry);
      if (!period.isEmpty() && !"0".equals(period)) {
        return true;
      }
    }
    return false;
  }

  /** Why nobody reads {@code name} on a {@code <gen>} of this type, or null when somebody does. */
  static Unread unread(String name, String type, Map<String, String> attrs) {
    if ("value".equals(name)) {
      String source = type == null ? null : VALUE_COMES_FROM.get(type);
      return source == null
          ? null
          : new Unread("a type=\"" + type + "\" generator does not read value=", source);
    }
    Companion rule = COMPANIONS.get(name);
    if (rule == null
        || (rule.type() != null && !rule.type().equals(type))
        || rule.holds().test(attrs)) {
      return null;
    }
    return new Unread(
        name + "=\"" + attrs.getOrDefault(name, "") + "\" " + rule.why(), rule.hint());
  }
}
