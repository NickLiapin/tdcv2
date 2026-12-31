package io.github.nickliapin.tdc.validator;

import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.parser.ConfigBuilder;
import io.github.nickliapin.tdc.parser.generated.TDCParser;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;

/**
 * The names an expression's list functions read as elements, so {@code at(Prices, 0)} is a question
 * with an answer rather than TDC260.
 *
 * <p>The rule is the engine's own ({@link io.github.nickliapin.tdc.sequence.ListItems}): a value is
 * a list when the one {@code <gen>} that made the whole of it repeats. A name is here when SOME row
 * of it can hold a list — one branch, one {@code <case>} — because the other rows are then lists of
 * one.
 *
 * <p>A column publishes its lists under paths: {@code ""} for its own value, a field by its name.
 */
final class ListNames {

  private ListNames() {}

  /** Per pool, the fields that hold a list on one member: {@code tags}, {@code product.tags}. */
  static Map<String, List<String>> inPools(TDCParser.OpenCloseElementContext env) {
    // Pools stand in declaration order and a member draws from a pool above, so one pass settles
    // what each pool hands to a reference.
    Map<String, List<String>> byPool = new LinkedHashMap<>();
    for (TDCParser.ElementContext child : env.content().element()) {
      TDCParser.OpenCloseElementContext pool = child.openCloseElement();
      if (pool == null || !"pool".equals(pool.name.getText())) {
        continue;
      }
      List<String> fields = new ArrayList<>();
      for (TDCParser.OpenCloseElementContext member : Validator.memberNodes(pool)) {
        fields.addAll(namesOfLists(member, byPool));
      }
      byPool.put(nameOf(pool), fields);
    }
    return byPool;
  }

  /**
   * Every name of the run's own columns that is a list, and every name a pool's fields are read by:
   * a member by its bare name inside the pool and in a filter, and as {@code Pool.member} inside an
   * {@code each} over it.
   */
  static Set<String> inColumns(
      TDCParser.OpenCloseElementContext env, Map<String, List<String>> byPool) {
    Set<String> lists = new LinkedHashSet<>();
    byPool.forEach(
        (pool, fields) -> {
          for (String field : fields) {
            lists.add(field);
            lists.add(pool + "." + field);
          }
        });
    lists.addAll(ofRows(env, byPool));
    return lists;
  }

  /** The lists among the columns of the rows, under the names the rows read them by. */
  static List<String> ofRows(
      TDCParser.OpenCloseElementContext env, Map<String, List<String>> byPool) {
    List<String> lists = new ArrayList<>();
    for (TDCParser.OpenCloseElementContext column : Validator.memberNodes(env)) {
      lists.addAll(namesOfLists(column, byPool));
    }
    return lists;
  }

  /**
   * The lists a gen can name from where it stands: in the rows, or among the members of {@code
   * pool} — which see the row's own only when {@code seesRow}.
   *
   * <p>Exact, where {@link #inColumns} only lets a name through: outside its pool, the bare name of
   * a member that repeats is another column's.
   */
  static Set<String> inReach(
      TDCParser.OpenCloseElementContext env,
      Map<String, List<String>> byPool,
      String pool,
      boolean seesRow) {
    Set<String> names = new LinkedHashSet<>();
    if (pool != null) {
      names.addAll(byPool.getOrDefault(pool, List.of()));
    }
    if (pool == null || seesRow) {
      names.addAll(ofRows(env, byPool));
    }
    return names;
  }

  /** The names of one column that are lists, the record of a pool it draws included. */
  private static List<String> namesOfLists(
      TDCParser.OpenCloseElementContext column, Map<String, List<String>> byPool) {
    String name = nameOf(column);
    if (name.isEmpty()) {
      return List.of();
    }
    String drawn =
        "sequence".equals(column.name.getText()) ? Validator.memberPoolRef(column) : null;
    List<String> paths =
        drawn == null ? listPaths(column) : byPool.getOrDefault(drawn, List.of());
    List<String> names = new ArrayList<>();
    for (String path : paths) {
      names.add(path.isEmpty() ? name : name + "." + path);
    }
    return names;
  }

  /** The {@code name=} of an element. */
  static String nameOf(TDCParser.OpenCloseElementContext node) {
    return Whitespace.trim(Validator.attributes(node.attr()).getOrDefault("name", ""));
  }

  /** Which of a column's own value and named fields can be a list. */
  private static List<String> listPaths(TDCParser.OpenCloseElementContext column) {
    if (isChoice(column)) {
      return choiceHoldsList(column) ? List.of("") : List.of();
    }
    List<String> paths = new ArrayList<>();
    int parts = 0;
    boolean ownRepeats = false;
    boolean branches = false;
    for (TDCParser.ElementContext part : bodyOf(column)) {
      Map<String, String> attrs = attributesOf(part);
      String field = Whitespace.trim(attrs.getOrDefault("name", ""));
      if (!field.isEmpty()) {
        if (repeats(attrs)) {
          paths.add(field);
        }
        continue;
      }
      parts++;
      branches |= attrs.containsKey("if");
      ownRepeats |= repeats(attrs);
    }
    // One part makes the value alone, and so does the one branch of several a row takes.
    if (ownRepeats && (branches || parts == 1)) {
      paths.add("");
    }
    return paths;
  }

  /** Can some {@code <case>} of a {@code <mix>} or {@code <switch>} fill a row with a list? */
  private static boolean choiceHoldsList(TDCParser.OpenCloseElementContext choice) {
    for (TDCParser.ElementContext child : choice.content().element()) {
      TDCParser.OpenCloseElementContext body = child.openCloseElement();
      if (body == null) {
        continue;
      }
      List<TDCParser.ElementContext> parts = bodyOf(body);
      if (parts.size() != 1) {
        continue;
      }
      TDCParser.OpenCloseElementContext inner = parts.get(0).openCloseElement();
      if (repeats(attributesOf(parts.get(0)))
          || (inner != null && isChoice(inner) && choiceHoldsList(inner))) {
        return true;
      }
    }
    return false;
  }

  private static boolean isChoice(TDCParser.OpenCloseElementContext node) {
    String tag = node.name.getText();
    return "mix".equals(tag) || "switch".equals(tag);
  }

  /** The columns of the rows with a list beside other text, which makes it a part of that text. */
  static List<String> inText(TDCParser.OpenCloseElementContext env) {
    List<String> names = new ArrayList<>();
    for (TDCParser.OpenCloseElementContext column : Validator.memberNodes(env)) {
      if (joinsListWithText(column)) {
        names.add(nameOf(column));
      }
    }
    return names;
  }

  /**
   * Does a {@code repeat=} stand beside other parts of the value, in the column's body or in a case?
   */
  private static boolean joinsListWithText(TDCParser.OpenCloseElementContext column) {
    if (isChoice(column)) {
      for (TDCParser.ElementContext child : column.content().element()) {
        if (child.openCloseElement() != null && joinsListWithText(child.openCloseElement())) {
          return true;
        }
      }
      return false;
    }
    int parts = 0;
    boolean ownRepeats = false;
    for (TDCParser.ElementContext part : bodyOf(column)) {
      Map<String, String> attrs = attributesOf(part);
      if (!Whitespace.trim(attrs.getOrDefault("name", "")).isEmpty()) {
        continue;
      }
      parts++;
      ownRepeats |= repeats(attrs);
      TDCParser.OpenCloseElementContext inner = part.openCloseElement();
      if (inner != null && isChoice(inner) && joinsListWithText(inner)) {
        return true;
      }
    }
    return ownRepeats && parts > 1;
  }

  /** The gens and literals of a body, {@code <distinct>} looked through. */
  static List<TDCParser.ElementContext> bodyOf(TDCParser.OpenCloseElementContext node) {
    List<TDCParser.ElementContext> out = new ArrayList<>();
    for (TDCParser.ElementContext child : node.content().element()) {
      if (child.dataElement() != null) {
        // A constant field makes no part of the value and is never a list; neither is empty text.
        if (ConfigBuilder.constantFieldName(child.dataElement()) == null
            && !Validator.dataText(child.dataElement()).isEmpty()) {
          out.add(child);
        }
        continue;
      }
      TDCParser.OpenCloseElementContext open = child.openCloseElement();
      if (open != null && "distinct".equals(open.name.getText())) {
        out.addAll(bodyOf(open));
      } else if (open != null || child.selfClosingElement() != null) {
        out.add(child);
      }
    }
    return out;
  }

  private static boolean repeats(Map<String, String> attrs) {
    return !Whitespace.trim(attrs.getOrDefault("repeat", "")).isEmpty();
  }

  /** The attributes of one part of a body; a {@code <data>} has none here. */
  static Map<String, String> attributesOf(TDCParser.ElementContext part) {
    if (part.selfClosingElement() != null) {
      return Validator.attributes(part.selfClosingElement().attr());
    }
    return part.openCloseElement() == null
        ? Map.of()
        : Validator.attributes(part.openCloseElement().attr());
  }
}
