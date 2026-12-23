package io.github.nickliapin.tdc.validator;

import io.github.nickliapin.tdc.packs.DataPacks;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.Objects;
import java.util.Set;
import java.util.regex.Pattern;
import java.util.stream.Stream;

/**
 * The parameters of a pack address with a column in it: <code>person.${{Gender}}.firstName</code>.
 *
 * <p>Which pack a row takes is known only when the row is, so nobody asked whether an attribute
 * means anything there: {@code decimals="2"} did nothing and said nothing, while on {@code
 * person.male.firstName} it is refused. The packs such an address CAN name are known now. An
 * attribute that none of them takes is refused in the same words. One that some take and others do
 * not is left alone: the rows that name the first kind get what the config asks for.
 */
final class DynamicParams {

  private static final Pattern COLUMN = Pattern.compile("\\$\\{\\{[^}]*\\}\\}");

  private DynamicParams() {}

  /** What the packs an address can name take between them, and the widths they all agree on. */
  record Taken(Set<String> declared, Map<String, Integer> widths) {}

  /** Whether {@code text} is the address with something, or nothing, where each column stands. */
  private static boolean fits(String text, String[] pieces) {
    String last = pieces[pieces.length - 1];
    if (!text.startsWith(pieces[0])) {
      return false;
    }
    int at = pieces[0].length();
    for (int i = 1; i < pieces.length - 1; i++) {
      int hit = text.indexOf(pieces[i], at);
      if (hit < 0) {
        return false;
      }
      at = hit + pieces[i].length();
    }
    return text.length() - last.length() >= at && text.endsWith(last);
  }

  /**
   * Every loaded pack the address can name, as the run looks one up: whole, or behind a locale.
   * Sorted, because the order packs were found in is the file system's.
   */
  private static List<String> packsNamed(DataPacks packs, String[] pieces, String locale) {
    List<String> prefixes =
        Stream.of(locale, Objects.requireNonNullElse(DataPacks.baseLocale(locale), locale))
            .map(name -> name + ".")
            .toList();
    return packs.addressList().stream()
        .filter(
            address ->
                fits(address, pieces)
                    || prefixes.stream()
                        .anyMatch(
                            prefix ->
                                address.startsWith(prefix)
                                    && fits(address.substring(prefix.length()), pieces)))
        .sorted()
        .toList();
  }

  /**
   * Null when there is no pack to ask, or one nobody can read: that says nothing about its
   * parameters, and the run names the address itself.
   */
  static Taken taken(
      DataPacks packs, String address, String locale, Map<String, Set<String>> builtins) {
    String[] pieces = COLUMN.split(address, -1);
    List<String> named = packsNamed(packs, pieces, locale);
    if (named.isEmpty()) {
      return null;
    }
    Set<String> declared = new LinkedHashSet<>();
    builtins.forEach(
        (name, params) -> {
          if (fits(name, pieces)) {
            declared.addAll(params);
          }
        });
    Map<String, List<Integer>> seen = new LinkedHashMap<>();
    for (String pack : named) {
      Set<String> params = packs.parameterNames(pack, locale);
      if (params == null) {
        return null;
      }
      Map<String, Integer> proven = packs.parameterWidths(pack, locale);
      for (String name : params) {
        declared.add(name);
        seen.computeIfAbsent(name, k -> new ArrayList<>()).add(proven.get(name));
      }
    }
    // A width is a fact here only when every pack that takes the parameter has the same one.
    Map<String, Integer> widths = new LinkedHashMap<>();
    seen.forEach(
        (name, each) -> {
          if (each.get(0) != null && each.stream().allMatch(each.get(0)::equals)) {
            widths.put(name, each.get(0));
          }
        });
    return new Taken(declared, widths);
  }
}
