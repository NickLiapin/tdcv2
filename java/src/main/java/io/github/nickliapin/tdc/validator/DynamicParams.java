package io.github.nickliapin.tdc.validator;

import io.github.nickliapin.tdc.packs.DataPacks;
import io.github.nickliapin.tdc.packs.DynamicAddress;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;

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

  private DynamicParams() {}

  /** What the packs an address can name take between them, and the widths they all agree on. */
  record Taken(Set<String> declared, Map<String, Integer> widths) {}

  /**
   * Null when there is no pack to ask, or one nobody can read: that says nothing about its
   * parameters, and the run names the address itself.
   */
  static Taken taken(
      DataPacks packs, String address, String locale, Map<String, Set<String>> builtins) {
    String[] pieces = DynamicAddress.pieces(address);
    List<String> named = DynamicAddress.packsNamed(packs, pieces, locale);
    if (named.isEmpty()) {
      return null;
    }
    Set<String> declared = new LinkedHashSet<>();
    builtins.forEach(
        (name, params) -> {
          if (DynamicAddress.fits(name, pieces)) {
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
