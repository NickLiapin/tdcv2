package io.github.nickliapin.tdc.packs;

import io.github.nickliapin.tdc.lib.References;
import io.github.nickliapin.tdc.model.Config;
import java.util.ArrayList;
import java.util.List;

/**
 * Which packs an address with a column in it — <code>person.${{Gender}}.firstName</code> — CAN
 * name.
 *
 * <p>The pack a row takes is known only when the row is. Some questions come before the first row:
 * does any of them take this parameter, and can any of them not be built a row at a time?
 */
public final class DynamicAddress {

  private DynamicAddress() {}

  /** A {@code <gen type="template">} whose address a column completes. */
  public static boolean isDynamicTemplate(Config.Gen gen) {
    return "template".equals(gen.type()) && gen.attr("value", "").contains("${{");
  }

  /** The text around the columns of the address. */
  public static String[] pieces(String address) {
    List<String> pieces = new ArrayList<>();
    int from = 0;
    for (References.Written written : References.in(address)) {
      pieces.add(address.substring(from, written.start()));
      from = written.end();
    }
    pieces.add(address.substring(from));
    return pieces.toArray(new String[0]);
  }

  /** Whether {@code text} is the address with something, or nothing, where each column stands. */
  public static boolean fits(String text, String[] pieces) {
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
  public static List<String> packsNamed(DataPacks packs, String[] pieces, String locale) {
    List<String> prefixes =
        DataPacks.localeSteps(locale).stream().map(step -> step + ".").toList();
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
}
