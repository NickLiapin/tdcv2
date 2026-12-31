package io.github.nickliapin.tdc.validator;

import io.github.nickliapin.tdc.date.Calendar;
import io.github.nickliapin.tdc.date.DateFormatter;
import io.github.nickliapin.tdc.date.PlainDateTime;
import io.github.nickliapin.tdc.expr.Chain;
import io.github.nickliapin.tdc.expr.Evaluate;
import io.github.nickliapin.tdc.expr.Expr;
import io.github.nickliapin.tdc.expr.Moment;
import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.generators.Imperfections;
import io.github.nickliapin.tdc.parser.generated.TDCParser;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.Optional;
import java.util.Set;

/**
 * TDC344: {@code <}, {@code >}, {@code <=} or {@code >=} between values that have no order.
 *
 * <p>The four compare numbers, and dates written year first ({@link Moment}). Between anything else
 * they are false on every row, and nothing in the output says why: {@code Paid > Ordered} over
 * dates printed as {@code 05/13/2024} marked no order as paid. What the config shows of that is
 * said here — the format a column prints its dates in, and a value written into the expression
 * itself.
 */
final class Ordering {

  private static final Set<String> ORDERINGS = Set.of("<", ">", "<=", ">=");

  /** Every part of it is told apart from every other, so a day in the month's place shows. */
  private static final PlainDateTime SAMPLE = new PlainDateTime(2034, 11, 25, 13, 46, 58, 0);

  /** The two template paths the engine draws a date for itself. */
  private static final Set<String> DATE_TEMPLATES = Set.of("person.b_day", "date.range");

  /**
   * A column that prints dates: what one looks like, and whether dates like it can be compared.
   */
  private record PrintedDate(String sample, boolean yearFirst) {}

  /** A name, and the dates printed under it; null for a column that prints something else. */
  private record Named(String name, PrintedDate date) {}

  /** What TDC344 says of one comparison. */
  record Complaint(String message, String hint) {}

  /** The columns that print dates, by every name an expression can read them under. */
  private final Map<String, Optional<PrintedDate>> dates = new HashMap<>();

  /** Knows no columns, until the {@code <env>} is reached. */
  Ordering() {}

  /** Every column of the config that prints dates, read from the row, from a pool or inside one. */
  Ordering(TDCParser.OpenCloseElementContext env, String locale) {
    Map<String, List<Named>> byPool = new HashMap<>();
    for (TDCParser.ElementContext child : env.content().element()) {
      TDCParser.OpenCloseElementContext pool = child.openCloseElement();
      if (pool == null || !"pool".equals(pool.name.getText())) {
        continue;
      }
      List<Named> fields = new ArrayList<>();
      for (TDCParser.OpenCloseElementContext member : Validator.memberNodes(pool)) {
        fields.addAll(datesOf(member, byPool, locale));
      }
      byPool.put(ListNames.nameOf(pool), fields);
      for (Named field : fields) {
        add(field.name(), field.date());
        add(ListNames.nameOf(pool) + "." + field.name(), field.date());
      }
    }
    for (TDCParser.OpenCloseElementContext column : Validator.memberNodes(env)) {
      datesOf(column, byPool, locale).forEach(named -> add(named.name(), named.date()));
    }
  }

  /** One name for two columns, a pool's field and the row's own, says nothing about either. */
  private void add(String name, PrintedDate date) {
    dates.merge(name, Optional.ofNullable(date), (known, again) -> Optional.empty());
  }

  /** The names one column is read by: its own, and one for each field. */
  private static List<Named> datesOf(
      TDCParser.OpenCloseElementContext column, Map<String, List<Named>> byPool, String locale) {
    String name = ListNames.nameOf(column);
    if (name.isEmpty()) {
      return List.of();
    }
    if (!"sequence".equals(column.name.getText())) {
      return List.of(new Named(name, null));
    }
    List<Named> names = new ArrayList<>();
    String drawn = Validator.memberPoolRef(column);
    if (drawn != null) {
      names.add(new Named(name, null));
      for (Named field : byPool.getOrDefault(drawn, List.of())) {
        names.add(new Named(name + "." + field.name(), field.date()));
      }
      return names;
    }
    List<Map<String, String>> own = new ArrayList<>();
    for (TDCParser.ElementContext part : ListNames.bodyOf(column)) {
      Map<String, String> attrs = ListNames.attributesOf(part);
      String field = Whitespace.trim(attrs.getOrDefault("name", ""));
      if (field.isEmpty()) {
        own.add(attrs);
      } else {
        names.add(new Named(name + "." + field, printedDate(attrs, locale)));
      }
    }
    // Several parts are written one after another, and what they make is a text.
    boolean whole = own.size() == 1 && !own.get(0).containsKey("if");
    names.add(new Named(name, whole ? printedDate(own.get(0), locale) : null));
    return names;
  }

  /**
   * A date printed with anything but digits in it.
   *
   * <p>{@code YYYY} and {@code YYYYMMDD} print numbers, and an anomaly multiplies those. A date
   * measured with {@code of=} refuses {@code anomaly=} for its own reason.
   */
  static boolean printsNoNumber(Map<String, String> attrs) {
    boolean drawn =
        "date".equals(attrs.get("type"))
            ? Whitespace.trim(attrs.getOrDefault("of", "")).isEmpty()
            : "template".equals(attrs.get("type"))
                && DATE_TEMPLATES.contains(attrs.getOrDefault("value", ""));
    String format = attrs.getOrDefault("format", "L");
    if (!drawn || Whitespace.trim(format).isEmpty()) {
      return false;
    }
    try {
      return Imperfections.spikeable(DateFormatter.format(SAMPLE, format, "en")) == null;
    } catch (IllegalArgumentException unprintable) {
      return false; // a format nobody can print has a diagnostic of its own
    }
  }

  /** What one date generator prints; null when it is no date, or prints one as a number. */
  private static PrintedDate printedDate(Map<String, String> attrs, String envLocale) {
    if (!"date".equals(attrs.get("type"))
        || attrs.containsKey("mask")
        || !Whitespace.trim(attrs.getOrDefault("repeat", "")).isEmpty()) {
      return null;
    }
    String format = Whitespace.trim(attrs.getOrDefault("format", ""));
    String local = Whitespace.trim(attrs.getOrDefault("local", ""));
    String sample;
    try {
      sample =
          DateFormatter.format(
              SAMPLE, format.isEmpty() ? "L" : format, local.isEmpty() ? envLocale : local);
    } catch (IllegalArgumentException unprintable) {
      return null; // a format nobody can print has a diagnostic of its own
    }
    // `YYYYMMDD`, `M` and `HH` print numbers, and numbers they are to a comparison.
    if (!Double.isNaN(Evaluate.jsNumber(sample))) {
      return null;
    }
    Moment moment = Moment.of(sample);
    long second = Calendar.toEpochMillis(SAMPLE) / 1000;
    long minute = second - SAMPLE.second();
    long day = minute - SAMPLE.minute() * 60L - SAMPLE.hour() * 3600L;
    boolean yearFirst = moment != null && List.of(day, minute, second).contains(moment.seconds());
    return new PrintedDate(sample, yearFirst);
  }

  /** The first thing in a comparison that has no order; null when there is nothing to say. */
  Complaint complaint(Expr.Binary comparison) {
    if (!ORDERINGS.contains(comparison.op())) {
      return null;
    }
    Complaint column = columnComplaint(comparison, comparison.left(), comparison.right());
    if (column == null) {
      column = columnComplaint(comparison, comparison.right(), comparison.left());
    }
    if (column != null) {
      return column;
    }
    Complaint word = wordComplaint(comparison.op(), comparison.left());
    return word != null ? word : wordComplaint(comparison.op(), comparison.right());
  }

  /** A column whose dates cannot be compared, or that is compared with a number. */
  private Complaint columnComplaint(Expr.Binary comparison, Expr side, Expr other) {
    String column =
        side instanceof Expr.Name n ? n.value() : side instanceof Expr.Member m ? m.dotted() : null;
    PrintedDate date =
        column == null ? null : dates.getOrDefault(column, Optional.empty()).orElse(null);
    if (date == null) {
      return null;
    }
    String op = comparison.op();
    if (!date.yearFirst()) {
      return new Complaint(
          "\"" + column + "\" prints dates like " + date.sample() + ", and \"" + op
              + "\" cannot put them in order",
          "Dates are compared when they are written year first: give \"" + column
              + "\" format=\"YYYY-MM-DD\", or \"YYYY-MM-DD HH:mm\" to keep the time. To print it as "
              + "it is, compare a second column: <gen type=\"date\" of=\"" + column
              + "\" plus=\"0d\" format=\"YYYY-MM-DD\"/>.");
    }
    if (isNumber(other)) {
      return new Complaint(
          "\"" + column + "\" prints dates, and here \"" + op + "\" compares it with a number",
          "Put the date in quotes: " + column + " " + op
              + " '2024-07-01'. Without them 2024-07-01 is a subtraction.");
    }
    return null;
  }

  /** A quoted text that is neither a number nor a date. */
  private static Complaint wordComplaint(String op, Expr side) {
    if (!(side instanceof Expr.Str word)
        || !Double.isNaN(Evaluate.jsNumber(word.value()))
        || Moment.of(word.value()) != null) {
      return null;
    }
    return new Complaint(
        "\"" + word.value() + "\" is neither a number nor a date, so \"" + op
            + "\" is false on every row",
        "\"<\", \">\", \"<=\" and \">=\" compare numbers, and dates written year first: "
            + "'2024-07-01' or '2024-07-01 10:30'. To compare texts, use \"==\" or \"===\".");
  }

  /** A number written out, or arithmetic over nothing but such numbers. */
  private static boolean isNumber(Expr node) {
    if (node instanceof Expr.Unary u) {
      return isNumber(u.operand());
    }
    if (node instanceof Expr.Binary b) {
      Chain chain = Chain.of(b);
      return isNumber(chain.first())
          && chain.operators().stream().allMatch(next -> isNumber(next.right()));
    }
    return node instanceof Expr.Num || node instanceof Expr.Int;
  }
}
