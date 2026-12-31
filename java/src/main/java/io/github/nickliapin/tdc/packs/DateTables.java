package io.github.nickliapin.tdc.packs;

import io.github.nickliapin.tdc.date.DateFormatter.DateLocale;
import io.github.nickliapin.tdc.date.DateLocales;
import io.github.nickliapin.tdc.format.PlainText;
import java.io.UncheckedIOException;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;

/**
 * The date words each locale ships — {@code DATE_LOCALE.json} beside its name lists.
 *
 * <p>Months (with the in-a-date form every shipped file carries), weekdays, and the {@code L}/
 * {@code LL} layouts. {@code LLL}/{@code LLLL} are taken when the file writes them and derived
 * otherwise — {@code LL} plus the time, the weekday in front — because a derived long form in the
 * right language beats a fully English date.
 */
final class DateTables {

  private static final Map<String, Integer> LISTS = new LinkedHashMap<>();

  static {
    LISTS.put("months", 12);
    LISTS.put("monthsShort", 12);
    LISTS.put("weekdays", 7);
    LISTS.put("weekdaysShort", 7);
    LISTS.put("monthsInDate", 12);
  }

  /** Sources already harvested, by their own description — see the note inside. */
  private static final Set<String> SOURCES = ConcurrentHashMap.newKeySet();

  private DateTables() {}

  /**
   * What is wrong with a file is kept for a date that needs its table. Said here, while the packs
   * are listed, it would stop runs that print no date at all.
   */
  static void register(PackSource source) {
    // Once per SOURCE IDENTITY, not per construction: tests build thousands of DataPacks over
    // the same folder, and re-reading seventy files each time is what turned a one-minute
    // suite into twenty.
    if (!SOURCES.add(source.toString())) {
      return;
    }
    for (String name : source.listTopLevelNames()) {
      String file = name + "/DATE_LOCALE.json";
      if (source.has(file)) {
        register(source, file, name);
      }
    }
  }

  private static void register(PackSource source, String file, String name) {
    byte[] bytes;
    try {
      bytes = source.readBytes(file);
    } catch (UncheckedIOException e) {
      return;
    }
    String found = source.locate(file);
    String path = found == null ? file : found;
    String text = PlainText.decodeOrNull(bytes);
    if (text == null) {
      DateLocales.registerFault(name, "data-pack file " + PlainText.notUtf8(path));
      return;
    }
    Map<?, ?> table;
    try {
      table = fields(Json.parse(PlainText.of(text)));
    } catch (RuntimeException e) {
      DateLocales.registerFault(name, "data-pack file \"" + path + "\" is not valid JSON");
      return;
    }
    Map<?, ?> formats = fields(table.get("formats"));
    String fault = fault(table, formats);
    if (fault != null) {
      DateLocales.registerFault(name, "data-pack file \"" + path + "\" has no " + fault);
      return;
    }
    String ll = (String) formats.get("LL");
    DateLocales.registerPackLocale(
        name,
        new DateLocale(
            names(table, "months"),
            names(table, "monthsShort"),
            names(table, "weekdays"),
            names(table, "weekdaysShort"),
            Map.of(
                "L", (String) formats.get("L"),
                "LL", ll,
                "LLL", formats.get("LLL") instanceof String v ? v : ll + " HH:mm",
                "LLLL", formats.get("LLLL") instanceof String v ? v : "dddd, " + ll + " HH:mm"),
            names(table, "monthsInDate")));
  }

  /** The first field the table cannot do without, or that is there and unreadable; or null. */
  private static String fault(Map<?, ?> table, Map<?, ?> formats) {
    for (Map.Entry<String, Integer> list : LISTS.entrySet()) {
      String key = list.getKey();
      if (key.equals("monthsInDate") && !table.containsKey(key)) {
        continue;
      }
      boolean whole =
          table.get(key) instanceof List<?> values
              && values.size() == list.getValue()
              && values.stream().allMatch(String.class::isInstance);
      if (!whole) {
        return "list of " + list.getValue() + " names in \"" + key + "\"";
      }
    }
    for (String key : List.of("L", "LL")) {
      if (!(formats.get(key) instanceof String)) {
        return "\"" + key + "\" in \"formats\"";
      }
    }
    return null;
  }

  private static List<String> names(Map<?, ?> table, String key) {
    return table.get(key) instanceof List<?> values
        ? values.stream().map(String.class::cast).toList()
        : null;
  }

  private static Map<?, ?> fields(Object value) {
    return value instanceof Map<?, ?> map ? map : Map.of();
  }
}
