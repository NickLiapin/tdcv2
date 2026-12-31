package io.github.nickliapin.tdc.sequence;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.generators.Repeat;
import io.github.nickliapin.tdc.model.Config;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

/**
 * A list column's elements, beside its joined text.
 *
 * <p>A list cell is stored as text joined with its separator, because that is what a line prints.
 * The list functions of an expression — {@code sum}, {@code count}, {@code at} — want the
 * elements: {@code sum(Prices)} over the text adds up one string, and {@code count(Prices)} is 1
 * whatever the row holds. So a column that can hold a list keeps a second reader beside its text,
 * from the row to its elements, and those functions ask that one; everything else still reads the
 * text.
 *
 * <p>The rule: a value is a list when the ONE {@code <gen>} that made the whole of it repeats. A
 * value put together from several parts is a text. In a column where one branch or {@code <case>}
 * makes a list and another a single value, the single value is a list of one — whatever commas it
 * holds.
 *
 * <p>A per-row pool's fields carry their exact elements from the table itself. A {@code repeat=}
 * column can only split its own text — an element holding its separator is two elements here, as it
 * always was in a printed list.
 *
 * <p>A separator is the text that joins the list a row holds, and {@code null} when the row holds a
 * single value.
 */
public final class ListItems {

  private ListItems() {}

  /** The separator a generator joins its list with; {@code null} when it makes one value. */
  public static String separator(Config.Gen gen) {
    if (gen == null) {
      return null;
    }
    Repeat.Spec repeat = Repeat.parse(gen.attrs());
    return repeat == null ? null : repeat.separator();
  }

  /** The elements in a cell. An empty cell, or none, is an empty list. */
  public static List<String> ofCell(String cell, String separator) {
    if (cell == null || cell.isEmpty()) {
      return List.of();
    }
    return separator == null ? List.of(cell) : Repeat.split(cell, separator);
  }

  /** The generator that makes the whole of a composed sequence's own value, when it is just one. */
  public static Config.Gen soleItem(List<Config.Item> items) {
    Config.Gen sole = null;
    for (Config.Item item : items) {
      if (!Composed.isPart(item)) {
        continue;
      }
      if (sole != null || item.gen() == null) {
        return null;
      }
      sole = item.gen();
    }
    return sole;
  }

  /** Whether a part is the whole of its case's value. A {@code <data>} with no text adds nothing. */
  public static boolean isSolePart(Config.Case body, Config.CasePart part) {
    if (part.text() != null) {
      return false;
    }
    for (Config.CasePart other : body.parts()) {
      if (other != part && (other.text() == null || !other.text().isEmpty())) {
        return false;
      }
    }
    return true;
  }

  /** Whether a row this case fills can hold a list. */
  public static boolean caseHoldsList(Config.Case body) {
    for (Config.CasePart part : body.parts()) {
      if (!isSolePart(body, part)) {
        continue;
      }
      if (part.gen() != null) {
        return separator(part.gen()) != null;
      }
      return part.mix() != null ? mixHoldsList(part.mix()) : switchHoldsList(part.switchSpec());
    }
    return false;
  }

  public static boolean mixHoldsList(Config.Mix mix) {
    return mix.cases().stream().anyMatch(ListItems::caseHoldsList);
  }

  public static boolean switchHoldsList(Config.Switch sw) {
    return sw.entries().stream().anyMatch(entry -> caseHoldsList(entry.value()))
        || (sw.fallback() != null && caseHoldsList(sw.fallback()));
  }

  public static boolean branchesHoldList(List<Config.Branch> branches) {
    return branches.stream().anyMatch(branch -> separator(branch.gen()) != null);
  }

  /**
   * Whether a row of this sequence's own value can be a list. Its named fields are asked one by
   * one.
   */
  public static boolean specHoldsList(Config.SequenceSpec spec) {
    if (spec.gen() != null) {
      return separator(spec.gen()) != null;
    }
    if (spec.isComposed()) {
      return separator(soleItem(spec.items())) != null;
    }
    if (spec.isConditional()) {
      return branchesHoldList(spec.branches());
    }
    if (spec.isMix()) {
      return mixHoldsList(spec.mix());
    }
    return spec.isSwitch() && switchHoldsList(spec.switchSpec());
  }

  /** The most elements one generator puts in a row; one that does not repeat makes one. */
  private static int longestOf(Config.Gen gen) {
    Repeat.Spec repeat = Repeat.parse(gen.attrs());
    return repeat == null ? 1 : repeat.max();
  }

  private static int longestCase(Config.Case body) {
    for (Config.CasePart part : body.parts()) {
      if (!isSolePart(body, part)) {
        continue;
      }
      if (part.gen() != null) {
        return longestOf(part.gen());
      }
      return part.mix() != null ? longestMix(part.mix()) : longestSwitch(part.switchSpec());
    }
    return 1;
  }

  private static int longestMix(Config.Mix mix) {
    return mix.cases().stream().mapToInt(ListItems::longestCase).max().orElse(1);
  }

  private static int longestSwitch(Config.Switch sw) {
    int most = sw.fallback() == null ? 1 : longestCase(sw.fallback());
    for (Config.SwitchEntry entry : sw.entries()) {
      most = Math.max(most, longestCase(entry.value()));
    }
    return most;
  }

  /**
   * The most elements a row of this sequence's own value holds, whichever branch or case fills it.
   */
  private static int longestOwn(Config.SequenceSpec spec) {
    if (spec.gen() != null) {
      return longestOf(spec.gen());
    }
    if (spec.isComposed()) {
      return longestOf(soleItem(spec.items()));
    }
    if (spec.isConditional()) {
      return spec.branches().stream().mapToInt(branch -> longestOf(branch.gen())).max().orElse(1);
    }
    return spec.isMix() ? longestMix(spec.mix()) : longestSwitch(spec.switchSpec());
  }

  /**
   * Every list the rows hold, by the name they read it under, with the most elements a row of it
   * can have: a column's own value, its named fields, and the lists of the member a reference took.
   * In the order they are declared.
   *
   * @param pools the columns of each pool's members, by the pool's name.
   */
  public static Map<String, Integer> longestLists(
      List<Config.SequenceSpec> specs, Map<String, List<Config.SequenceSpec>> pools) {
    Map<String, Integer> lists = new LinkedHashMap<>();
    for (Config.SequenceSpec spec : specs) {
      if (spec.isRowPool()) {
        continue;
      }
      if (spec.gen() != null && "pool".equals(spec.gen().type())) {
        String pool = Whitespace.trim(spec.gen().attr("value", ""));
        longestLists(pools.getOrDefault(pool, List.of()), pools)
            .forEach((path, most) -> lists.put(spec.name() + "." + path, most));
        continue;
      }
      if (specHoldsList(spec)) {
        lists.put(spec.name(), longestOwn(spec));
      }
      for (Config.Field field : Composed.fields(spec)) {
        if (separator(field.gen()) != null) {
          lists.put(spec.name() + "." + field.name(), longestOf(field.gen()));
        }
      }
    }
    return lists;
  }
}
