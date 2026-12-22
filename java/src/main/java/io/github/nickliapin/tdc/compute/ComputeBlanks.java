package io.github.nickliapin.tdc.compute;

import io.github.nickliapin.tdc.format.Mask;
import io.github.nickliapin.tdc.format.Transforms;
import io.github.nickliapin.tdc.parser.generated.TDCParser;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.function.Predicate;

/**
 * Can a {@code <compute>} tree come out as an empty text on some row? Asked by a typed output, which
 * has to know before the first row whether the column holds blanks.
 */
public final class ComputeBlanks {

  /**
   * Tags that never hand on an empty text: a number, and the two that only choose — a {@code
   * <test>} between branches, an {@code <index>} into a list.
   */
  private static final Set<String> NEVER =
      Set.of(
          "int", "current_index", "length", "add", "multiply", "subtract", "mod", "divide",
          "to_number", "test", "index");

  private ComputeBlanks() {}

  /** Answered from the tree alone: {@code blank} says which columns can be empty. */
  public static boolean canBeBlank(
      TDCParser.OpenCloseElementContext computeEl, Predicate<String> blank) {
    return slot(Compute.elements(computeEl.content()), blank, Map.of());
  }

  /** What a tag holds: {@code <let>} bindings, then the expression that is its value, or its branches. */
  private static boolean slot(
      List<TDCParser.ElementContext> children, Predicate<String> blank, Map<String, Boolean> outer) {
    Map<String, Boolean> vars = new HashMap<>(outer);
    boolean result = false;
    for (TDCParser.ElementContext child : children) {
      if ("let".equals(Compute.nodeName(child))) {
        Compute.Node let = Compute.node(child);
        vars.put(let.attrs().getOrDefault("name", ""), slot(let.children(), blank, vars));
      } else if (tag(child, blank, vars)) {
        result = true;
      }
    }
    return result;
  }

  private static boolean tag(
      TDCParser.ElementContext element, Predicate<String> blank, Map<String, Boolean> vars) {
    String name = Compute.nodeName(element);
    if (name.isEmpty() || NEVER.contains(name)) {
      return false;
    }
    Compute.Node n = Compute.node(element);
    boolean inside = slot(n.children(), blank, vars);
    switch (name) {
      case "str":
        return n.attrs().getOrDefault("v", "").isEmpty();
      case "field":
        return blank.test(n.attrs().getOrDefault("name", ""));
      case "use":
        return vars.getOrDefault(n.attrs().getOrDefault("name", ""), false);
      case "concat":
        return n.children().stream().allMatch(child -> tag(child, blank, vars));
      case "pad":
        return Compute.intAttr(n, "width", 0) < 1 && inside;
      case "mask": {
        String pattern = n.attrs().getOrDefault("pattern", "");
        return (inside && Mask.apply(pattern, "").isEmpty()) || Mask.apply(pattern, "x").isEmpty();
      }
      case "slice": {
        Integer to = n.attrs().get("to") == null ? null : Compute.intAttr(n, "to", 0);
        return inside || Transforms.slice("x", Compute.intAttr(n, "from", 0), to).isEmpty();
      }
      case "replace":
        return inside || n.attrs().getOrDefault("to", "").isEmpty();
      // Everything else hands on what is inside it: a case, a list, a branch of a <choose>.
      default:
        return inside;
    }
  }
}
