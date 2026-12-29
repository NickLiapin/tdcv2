package io.github.nickliapin.tdc.validator;

import io.github.nickliapin.tdc.errors.Diagnostic;
import io.github.nickliapin.tdc.format.Whitespace;
import io.github.nickliapin.tdc.parser.generated.TDCParser;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;

/**
 * The {@code <compute>} tree, checked before it runs.
 *
 * <p>Compute is a small language of its own, and its mistakes are the quiet kind: a
 * {@code <use>} nobody bound reads as empty, a {@code <choose>} with no fallback produces nothing
 * when every branch misses, a second {@code <result>} silently wins over the first. None of that
 * stops a run — it produces a check digit that is wrong, in a file of a million records that all
 * look plausible.
 *
 * <p>So the whole tree is walked here: unknown tags, bindings, arity, encodings, and the wrapper
 * children each construct needs. Diagnostics TDC180 through TDC189.
 */
final class ComputeCheck {

  private static final Set<String> ENCODINGS =
      Set.of("base36", "ascii", "unicode", "hex", "binary", "octal");
  /**
   * The four tags that answer TRUE or FALSE rather than producing a value.
   *
   * <p>They are compute tags, so the unknown-tag check waves them through wherever they
   * appear; this set is what keeps a predicate out of a value position, where the evaluator's
   * own complaint arrived only at render time and named no file, line or code.
   */
  private static final java.util.Set<String> PREDICATE_TAGS =
      java.util.Set.of("equals", "greater_than", "less_than", "is_digit");

  /**
   * The two {@code <field>} names that arrive as NUMBERS rather than text.
   *
   * <p>Everything else a {@code <field>} can name is a rendered value, which is text until
   * {@code <to_number>} says otherwise. These two are counts, so they go straight into
   * {@code <add>} or {@code <mod>} — and, for the same reason, they are not something
   * {@code <is_digit>} can answer about. Their type is known before the run, which is what
   * makes a refusal a proof here and impossible for a {@code <field>} in general.
   */
  private static final java.util.Set<String> NUMERIC_BUILTIN_FIELDS =
      java.util.Set.of("_count", "_total");


  /**
   * Tags that used to be called something else.
   *
   * <p>Without this a renamed tag falls through to "unknown compute tag", which tells a reader
   * their spelling is wrong and not what the right one is. The rename is the one moment when the
   * engine knows exactly what was meant, so it says so.
   */
  private static final Map<String, String[]> RENAMED_TAGS = Map.of(
      "var", new String[] {
        "use",
        "It never declared anything — <let> binds a name and this reads it back, which is what "
            + "the new name says. Rename the tag; the name= attribute is unchanged."
      });

  /** A list of allowed names, truncated the way every long list in a diagnostic is. */
  private static String candidates(java.util.Collection<String> names) {
    final int most = 6;
    if (names.size() <= most) {
      return String.join(", ", names);
    }
    List<String> all = new ArrayList<>(names);
    return String.join(", ", all.subList(0, most)) + ", … (" + (all.size() - most) + " more)";
  }

  /**
   * Every tag of the compute language, and the attributes each one reads — the same table as the
   * reference's {@code compute/attributes.ts}, in the same order, because the order is the order a
   * near name is looked for in. A name not listed for its tag is refused (TDC015): nothing checked
   * these names before, and {@code <join seperator="-">} quietly joined with nothing.
   */
  private static final Map<String, List<String>> ATTRIBUTES = attributeTable();

  private static Map<String, List<String>> attributeTable() {
    Map<String, List<String>> t = new LinkedHashMap<>();
    // literals and references
    t.put("int", List.of("v"));
    t.put("str", List.of("v"));
    t.put("list", List.of("v"));
    t.put("field", List.of("name"));
    t.put("use", List.of("name"));
    for (String tag : List.of("current", "current_index", "acc")) {
      t.put(tag, List.of());
    }
    // binding
    t.put("let", List.of("name"));
    // collections
    t.put("each", List.of());
    t.put("reduce", List.of());
    t.put("join", List.of("sep"));
    t.put("split", List.of("sep"));
    t.put("at", List.of("default"));
    t.put("length", List.of());
    // arithmetic
    for (String tag : List.of("add", "subtract", "multiply", "divide", "mod")) {
      t.put(tag, List.of());
    }
    // encoding and conversion
    t.put("encode", List.of("as"));
    t.put("to_number", List.of());
    t.put("pad", List.of("width", "fill"));
    for (String tag : List.of("concat", "upper", "lower", "capitalize", "title")) {
      t.put(tag, List.of());
    }
    t.put("mask", List.of("pattern"));
    t.put("slice", List.of("from", "to"));
    t.put("replace", List.of("from", "to"));
    t.put("trim", List.of());
    t.put("group", List.of("size", "sep"));
    // conditionals and the role wrappers
    for (String tag :
        List.of("choose", "when", "otherwise", "test", "then", "result", "over", "do", "init", "in",
            "index")) {
      t.put(tag, List.of());
    }
    // predicates
    for (String tag : List.of("equals", "greater_than", "less_than", "is_digit")) {
      t.put(tag, List.of());
    }
    return java.util.Collections.unmodifiableMap(t);
  }

  private static final Set<String> KNOWN_TAGS = ATTRIBUTES.keySet();

  /** Accepted on every compute tag and read by none: a note for the reader, as on every tag. */
  private static final String ANY_TAG_ATTRIBUTE = "comment";

  /**
   * Common spellings of an attribute under another name, and the one the tag reads. Offered only
   * when the tag does read it: {@code separator=} is what {@code <gen>} calls it, so it is what a
   * hand used to {@code <gen>} writes on a {@code <join>}.
   */
  private static final Map<String, String> OTHER_SPELLINGS =
      Map.of("separator", "sep", "seperator", "sep", "delimiter", "sep", "value", "v", "val", "v");

  /**
   * Tags the compute spec describes but this version does not ship, so the diagnostic explains
   * the gap instead of reading like a typo.
   */
  private static final Map<String, String> HINTS_BY_TAG =
      Map.of(
          "param",
          "<param> belongs to the compute-def/use feature, which is not implemented yet. "
              + "An inline <compute> takes no parameters — read the value with <field name=\"…\"/> instead.");

  /** One node of the tree, flattened out of the two shapes the grammar produces. */
  private record Node(
      String name, Map<String, String> attrs, List<TDCParser.ElementContext> children, int line,
      int column) {}

  /** What is visible where: the bound variables, and which bodies we are inside. */
  /**
   * {@code lostBinding}: a {@code <let>} above lost its {@code name=} to a misspelled attribute,
   * so an unbound {@code <use>} may well be the one it meant. The misspelling is reported on the
   * {@code <let>}; blaming the {@code <use>} as well points one tag too far down.
   */
  private record Scope(
      Set<String> vars, boolean inIteration, boolean inReduce, Set<String> knownFields,
      boolean lostBinding) {

    Scope withVars(Set<String> newVars) {
      return new Scope(newVars, inIteration, inReduce, knownFields, lostBinding);
    }

    Scope losing(boolean lost) {
      return new Scope(vars, inIteration, inReduce, knownFields, lost);
    }

    Scope iterating(boolean reduce) {
      return new Scope(vars, true, reduce || inReduce, knownFields, lostBinding);
    }
  }

  private final List<Diagnostic> diagnostics;

  ComputeCheck(List<Diagnostic> diagnostics) {
    this.diagnostics = diagnostics;
  }

  /**
   * Check one {@code <compute>}.
   *
   * @param knownFields the names {@code <field>} may read, or {@code null} when the caller does
   *     not know them — a pack generator's body is checked without the run's sequences in view.
   */
  void check(TDCParser.OpenCloseElementContext computeEl, Set<String> knownFields) {
    Scope scope = new Scope(Set.of(), false, false, knownFields, false);

    // <compute> itself reads no attribute, so it is judged against an empty list.
    for (TDCParser.AttrContext attr : computeEl.attr()) {
      unreadAttribute("compute", List.of(), attr);
    }
    attributeNames(computeEl.content().element());

    // Documented as "at most once". A second one silently wins and the first is discarded, so a
    // config can compute something entirely different from what its author read top to bottom.
    boolean seenResult = false;
    for (TDCParser.ElementContext child : computeEl.content().element()) {
      Node node = node(child);
      if (node == null || !"result".equals(node.name())) {
        continue;
      }
      if (seenResult) {
        report(node, "TDC189", "<compute> has more than one <result>",
            "Only the last one would be used and the earlier ones silently dropped. "
                + "Keep a single <result>.");
      }
      seenResult = true;
    }

    // <result> is documented as the single exit of a <compute>, and it was not authoritative: the
    // block kept the LAST value-producing child whatever its tag, so a stray sibling written after
    // <result> silently overrode it — the very fault TDC189 exists to prevent between two
    // <result>s.
    //
    // A <compute> with NO <result> is left alone on purpose: a body that is simply the
    // value-producing tree is a shape the docs teach and the shared cases use.
    if (seenResult) {
      for (TDCParser.ElementContext child : computeEl.content().element()) {
        Node node = node(child);
        if (node == null || "result".equals(node.name()) || "let".equals(node.name())) {
          continue;
        }
        report(node, "TDC189", "<" + node.name() + "> sits beside <result> in the same <compute>",
            "The value comes from <result>, and a sibling written after it used to override that "
                + "in silence. Move this inside <result>, bind it with <let>, or delete it.");
      }
    }

    Node owner =
        new Node("compute", Map.of(), List.of(), computeEl.getStart().getLine(),
            computeEl.getStart().getCharPositionInLine());
    walkSlot(computeEl.content().element(), scope, owner, seenResult);
  }

  /**
   * A slot: {@code <let>} prefixes bind for the siblings after them, and the last child is the
   * value.
   */
  private void walkSlot(List<TDCParser.ElementContext> children, Scope scope, Node owner) {
    walkSlot(children, scope, owner, false);
  }

  /**
   * A slot holds ONE value, and the evaluator honours that literally: it computes every child and
   * keeps the last. So a second value did not fail — it replaced the first, in silence ({@code
   * <result><str v="a"/><str v="b"/></result>} printed {@code b}), and a slot with no value passed
   * check and stopped the run. Both are refused here, on the tag that owns the slot. {@code
   * extrasReported} is set where the extra values already have a refusal of their own.
   */
  private void walkSlot(
      List<TDCParser.ElementContext> children, Scope scope, Node owner, boolean extrasReported) {
    Set<String> bound = new LinkedHashSet<>(scope.vars());
    boolean lostBinding = scope.lostBinding();
    List<Node> values = new ArrayList<>();
    boolean rawText = false;
    for (TDCParser.ElementContext child : children) {
      Node node = node(child);
      if (node == null) {
        rawText = true;
        continue;
      }
      if (!"let".equals(node.name())) {
        values.add(node);
      }
      if ("let".equals(node.name()) && writtenUnderAnotherName(node, "name")) {
        lostBinding = true;
        walkSlot(node.children(), scope.withVars(new LinkedHashSet<>(bound)), node);
        continue;
      }
      if ("let".equals(node.name())) {
        String name = node.attrs().getOrDefault("name", "");
        if (bound.contains(name)) {
          report(node, "TDC185",
              "<let name=\"" + name + "\"> shadows an outer binding of the same name", null);
        }
        walkSlot(node.children(), scope.withVars(new LinkedHashSet<>(bound)), node);
        bound.add(name);
      } else {
        walkExpr(child, scope.withVars(new LinkedHashSet<>(bound)).losing(lostBinding));
      }
    }
    // Raw text in the slot has its own refusal (TDC180); "holds no value" would be its echo.
    if (values.isEmpty()) {
      if (!rawText) {
        report(owner, "TDC187", "<" + owner.name() + "> holds no value",
            "It needs one value inside it, after any <let>s. With nothing there the run would "
                + "stop on the first row.");
      }
    } else if (!extrasReported) {
      Node last = values.get(values.size() - 1);
      for (Node dropped : values.subList(0, values.size() - 1)) {
        report(dropped, "TDC189",
            "<" + dropped.name() + "> is dropped — <" + owner.name()
                + "> holds one value, and only the last is used",
            "This one would be computed and thrown away, and <" + last.name()
                + "> after it would win. Keep one value here: name the others with <let>, or "
                + "join them with <concat>.");
      }
    }
  }

  /**
   * Refuse every attribute a compute tag does not read — the TDC015 {@code <gen>} has always had.
   *
   * <p>A pass of its own over the whole subtree rather than a check inside the walk: the walk
   * deliberately skips what it cannot judge — a misspelled slot, an unknown tag, a predicate out of
   * place — and an attribute inside one of those is no less misspelled for it. An unknown tag is
   * TDC180's; there is no list to hold its attributes against.
   */
  private void attributeNames(List<TDCParser.ElementContext> children) {
    for (TDCParser.ElementContext child : children) {
      TDCParser.OpenCloseElementContext open = child.openCloseElement();
      TDCParser.SelfClosingElementContext self = child.selfClosingElement();
      String tag = open != null ? open.name.getText() : self != null ? self.name.getText() : null;
      if (tag == null) {
        rawText(child);
        continue;
      }
      List<String> known = ATTRIBUTES.get(tag);
      if (known != null) {
        for (TDCParser.AttrContext attr : open != null ? open.attr() : self.attr()) {
          unreadAttribute(tag, known, attr);
        }
      }
      if (open != null) {
        attributeNames(open.content().element());
      }
    }
  }

  /**
   * {@code <data>} or {@code <map>} inside a {@code <compute>}. They hold raw text, and the compute
   * language has no text — every value is a tag. The walk skipped them, so check called the config
   * valid and the run then stopped on the first row, naming no file and no line.
   */
  private void rawText(TDCParser.ElementContext element) {
    String tag = element.dataElement() != null ? "data" : "map";
    diagnostics.add(
        Diagnostic.error(
            "TDC180",
            "<" + tag + "> is not part of the compute language",
            "Inside <compute> every value is a tag, and raw text is never read — the run would "
                + "stop on it. A literal is <str v=\"…\"/>; a column is <field name=\"…\"/>.",
            element.getStart().getLine(),
            element.getStart().getCharPositionInLine()));
  }

  private void unreadAttribute(String tag, List<String> known, TDCParser.AttrContext attr) {
    String name = attr.attrName.getText();
    if (ANY_TAG_ATTRIBUTE.equals(name) || known.contains(name)) {
      return;
    }
    String suggestion = Diagnostic.closestMatch(name, known);
    if (suggestion.isEmpty() && known.contains(OTHER_SPELLINGS.getOrDefault(name, ""))) {
      suggestion = OTHER_SPELLINGS.get(name);
    }
    String listed =
        known.isEmpty()
            ? "<" + tag + "> takes no attributes."
            : "Attributes of <" + tag + ">: " + candidates(new java.util.TreeSet<>(known)) + ".";
    String text = attr.attrValue.getText();
    boolean quoted = io.github.nickliapin.tdc.parser.AttrQuote.isQuoted(text);
    diagnostics.add(
        Diagnostic.error(
                "TDC015",
                "<" + tag + "> has no \"" + name + "\" attribute",
                listed
                    + " Any other name would be ignored, and the value computed as if it were not"
                    + " written.",
                attr.attrValue.getLine(),
                attr.attrValue.getCharPositionInLine() + (quoted ? 1 : 0))
            .suggesting(Diagnostic.didYouMean(suggestion)));
  }

  /**
   * Whether {@code node} lacks {@code attr} because it was written under a name the tag does not
   * read. The checks that complain about a MISSING value stand down for such a tag: the misspelling
   * has been reported, on the tag it belongs to, and the missing value is only its echo. {@code
   * <int val="7"/>} was refused as {@code <int v="">} — a spelling nobody wrote.
   */
  private static boolean writtenUnderAnotherName(Node node, String attr) {
    if (node.attrs().containsKey(attr)) {
      return false;
    }
    List<String> known = ATTRIBUTES.getOrDefault(node.name(), List.of());
    return node.attrs().keySet().stream()
        .anyMatch(a -> !ANY_TAG_ATTRIBUTE.equals(a) && !known.contains(a));
  }

  /** A construct that needs one named wrapper child, like {@code <each><over>…</over></each>}. */
  private void walkWrapper(Node node, String wrapper, Scope scope) {
    for (TDCParser.ElementContext child : node.children()) {
      Node inner = node(child);
      if (inner != null && wrapper.equals(inner.name())) {
        walkSlot(inner.children(), scope, inner);
        return;
      }
    }
    report(node, "TDC187", "<" + node.name() + "> requires a <" + wrapper + "> child", null);
  }

  private void walkExpr(TDCParser.ElementContext element, Scope scope) {
    Node node = node(element);
    if (node == null) {
      return;
    }
    // A predicate answers TRUE or FALSE, so it is not a value. It is a compute tag, so the
    // unknown-tag check below waves it through wherever it appears — and
    // <result><greater_than>…</greater_than></result> then passed check and died mid-run with
    // a message carrying no code, no line and no file.
    if (PREDICATE_TAGS.contains(node.name())) {
      report(node, "TDC180",
          "<" + node.name() + "> is a predicate, not a value — it is valid only inside <test>",
          "A predicate answers true or false, and this position wants something to print. "
              + "Wrap it: <choose><when><test><" + node.name() + ">…</" + node.name()
              + "></test></when><then>…</then></choose>.");
      return;
    }
    String[] renamed = RENAMED_TAGS.get(node.name());
    if (renamed != null) {
      report(node, "TDC288", "<" + node.name() + "> has been renamed to <" + renamed[0] + ">",
          renamed[1]);
      return;
    }
    if (!KNOWN_TAGS.contains(node.name())) {
      // The reference falls back to naming the tags a <compute> takes when the unknown one has no
      // note of its own. Without the fallback the refusal said only that the tag is unknown, and
      // left the reader to go and find the list -- on the one diagnostic whose whole job is to
      // point at it.
      String own = HINTS_BY_TAG.get(node.name());
      report(node, "TDC180", "unknown compute tag <" + node.name() + ">",
          own != null ? own
              : "Allowed inside <compute>: "
                  + candidates(new java.util.TreeSet<>(KNOWN_TAGS)) + ".");
      return;
    }

    switch (node.name()) {
      case "current", "current_index" -> {
        if (!scope.inIteration()) {
          report(node, "TDC181",
              "<" + node.name() + "/> is only valid inside a <do> iteration body", null);
        }
      }
      case "acc" -> {
        if (!scope.inReduce()) {
          report(node, "TDC181", "<acc/> is only valid inside a <reduce> <do> body", null);
        }
      }
      case "use" -> {
        String name = node.attrs().getOrDefault("name", "");
        if (!scope.lostBinding()
            && !writtenUnderAnotherName(node, "name")
            && !scope.vars().contains(name)) {
          report(node, "TDC182", "<use name=\"" + name + "\"> is not bound by an enclosing <let>",
              null);
        }
      }
      case "field" -> {
        String name = node.attrs().getOrDefault("name", "");
        if (!writtenUnderAnotherName(node, "name")
            && scope.knownFields() != null
            && !scope.knownFields().contains(name)) {
          report(node, "TDC182",
              "<field name=\"" + name + "\"> refers to a value that is not in scope", null);
        }
      }
      case "int" -> {
        String raw = Whitespace.trim(node.attrs().getOrDefault("v", ""));
        if (!raw.matches("^-?\\d+$") && !writtenUnderAnotherName(node, "v")) {
          report(node, "TDC188",
              "<int v=\"" + node.attrs().getOrDefault("v", "") + "\"> is not an integer",
              "Write a whole number, e.g. <int v=\"42\"/>. For text use <str v=\"…\"/>.");
        }
      }
      case "str" -> {
        // A literal string: nothing about it can be wrong here.
      }
      case "pad" -> {
        String width = node.attrs().get("width");
        if (width != null && !Whitespace.trim(width).matches("[0-9]+")) {
          report(node, "TDC188",
              "<pad width=\"" + width + "\"> is not a whole number of characters",
              "Write the length the value should reach, e.g. <pad width=\"6\" fill=\"0\">. A longer value is left as it is.");
        }
        walkSlot(node.children(), scope, node);
      }
      case "slice" -> {
        for (String name : List.of("from", "to")) {
          String raw = node.attrs().get(name);
          if (raw != null && !Whitespace.trim(raw).matches("-?[0-9]+")) {
            report(node, "TDC188",
                "<slice " + name + "=\"" + raw + "\"> is not a whole number",
                "Positions are whole numbers counted from zero, and to= is not included: <slice from=\"0\" to=\"3\"> keeps three characters. A negative one counts from the end. Leave to= out to keep the rest.");
          }
        }
        walkSlot(node.children(), scope, node);
      }
      case "group" -> {
        // A size the engine cannot use turns grouping OFF and says nothing, so the column comes
        // out looking like the tag was never written. size="2.5" is worse: measured "12 34 567",
        // grouped by neither 2 nor 3.
        String size = node.attrs().get("size");
        if (size != null && !Whitespace.trim(size).matches("[1-9][0-9]*")) {
          report(node, "TDC188",
              "<group size=\"" + Whitespace.trim(size) + "\"> is not a whole number of characters",
              "Write a positive whole number. A size the engine cannot use would turn grouping off and leave the value unchanged, with nothing to show why.");
        }
        walkSlot(node.children(), scope, node);
      }
      case "list", "add", "multiply", "concat" -> {
        // <list> has two spellings and reads only the first: with v= set the children are never
        // evaluated, so writing both keeps whichever the author was not looking at.
        if ("list".equals(node.name()) && node.attrs().get("v") != null && hasElementChild(node)) {
          report(node, "TDC189", "<list> has both v= and children", "Only v= is read; the children are silently dropped. Keep one spelling: v=\"1,2,3\" for a literal list, or child elements for a computed one.");
        }
        for (TDCParser.ElementContext child : node.children()) {
          walkExpr(child, scope);
        }
      }
      case "mod", "divide" -> {
        int count = countNodes(node);
        if (count != 2) {
          report(node, "TDC183",
              "<" + node.name() + "> requires exactly 2 children, found " + count, null);
        }
        for (TDCParser.ElementContext child : node.children()) {
          walkExpr(child, scope);
        }
      }
      case "subtract" -> {
        if (countNodes(node) < 1) {
          report(node, "TDC183", "<subtract> requires at least one child", null);
        }
        for (TDCParser.ElementContext child : node.children()) {
          walkExpr(child, scope);
        }
      }
      case "each" -> {
        checkSlotNames(node, "over", "do");
        walkWrapper(node, "over", scope);
        walkWrapper(node, "do", scope.iterating(false));
      }
      case "reduce" -> {
        checkSlotNames(node, "over", "init", "do");
        walkWrapper(node, "over", scope);
        walkWrapper(node, "init", scope);
        walkWrapper(node, "do", scope.iterating(true));
      }
      case "at" -> {
        checkSlotNames(node, "in", "index");
        walkWrapper(node, "in", scope);
        walkWrapper(node, "index", scope);
      }
      case "mask" -> {
        // The filter form of the same fault is TDC256 in Validator. A mask with no pattern has
        // nothing to keep, and the engine answered that literally: it returned the empty string.
        String pattern = Whitespace.trim(node.attrs().getOrDefault("pattern", ""));
        if (writtenUnderAnotherName(node, "pattern")) {
          // Reported as the misspelling it is; "needs a pattern=" would be its echo.
        } else if (pattern.isEmpty()) {
          report(node, "TDC256",
              "<mask> needs a pattern= — without one it returns the empty string", null);
        } else {
          // And the pattern itself. mask= on a gen and the mask: filter are both pre-checked; this
          // route was not, so the documented easy typo — x[1-2], a hyphen where the range wants
          // ".." — passed check and aborted the run with no code, no file and no line.
          try {
            io.github.nickliapin.tdc.format.Mask.check(pattern);
          } catch (RuntimeException e) {
            report(node, "TDC199", e.getMessage(),
                "Indices are 0-based; ranges use \"..\", e.g. pattern=\"x[0..3]\" or "
                    + "pattern=\"w[-1], w[0]\".");
          }
        }
        walkSlot(node.children(), scope, node);
      }
      case "encode" -> {
        String as = node.attrs().getOrDefault("as", "");
        if (!ENCODINGS.contains(as) && !writtenUnderAnotherName(node, "as")) {
          report(node, "TDC186", "<encode>: unknown encoding \"" + as + "\"", null);
        }
        numericBuiltinArgument(node.children(), "encode");
        walkSlot(node.children(), scope, node);
      }
      case "choose" -> walkChoose(node, scope);
      case "over" -> report(node, "TDC181", "<over> is only valid inside <each> or <reduce>",
          "It names the list being walked. Outside those tags there is nothing to walk.");
      case "when", "test" ->
          // A value position cannot hold either: the evaluator has no case for them outside the
          // <choose> that reads them, and stopped the run with "unknown compute tag <when>".
          report(node, "TDC181",
              "when".equals(node.name())
                  ? "<when> is only valid inside <choose>"
                  : "<test> is only valid inside <when>",
              "It is one branch of a <choose>, and outside one there is nothing to choose between."
                  + " Wrap it: <choose><when><test>…</test><then>…</then></when>"
                  + "<otherwise>…</otherwise></choose>.");
      case "let" ->
          // Reaching here means an operand position — a slot binds its <let>s before walking the
          // value. The evaluator stopped on it with no file and no line.
          report(node, "TDC180",
              "<let> is a binding, not a value — it is valid only ahead of the value in a slot",
              "A <let> names a value for the siblings after it, inside <result>, <then>, <do> and"
                  + " the like. Here it stands where a value is read. Move it up into the"
                  + " enclosing slot.");
      default -> walkSlot(node.children(), scope, node);
    }
  }

  /**
   * A child in a SLOT position that names no slot this tag has.
   *
   * <p>{@code <choose>}, {@code <when>}, {@code <each>}, {@code <reduce>} and {@code <at>} do not
   * evaluate their children in order — each looks up the slots it knows by name and ignores
   * everything else. So a misspelled slot name was never walked, never validated, and never run.
   * Measured on the compute overview's own Luhn example with {@code <when>} spelled {@code <wen>}:
   * the {@code <otherwise>} won every row and every card number came out invalid, while
   * {@code check} called the config valid.
   *
   * <p>The stray part is deliberately NOT walked: what the author meant is unknown, so every rule
   * applied inside is a guess about the intended shape.
   */
  private boolean hasElementChild(Node node) {
    for (TDCParser.ElementContext child : node.children()) {
      if (node(child) != null) {
        return true;
      }
    }
    return false;
  }

  private void checkSlotNames(Node node, String... slots) {
    java.util.Set<String> known = java.util.Set.of(slots);
    for (TDCParser.ElementContext child : node.children()) {
      Node inner = node(child);
      if (inner == null || known.contains(inner.name())) {
        continue;
      }
      StringBuilder allowed = new StringBuilder();
      for (int i = 0; i < slots.length; i++) {
        if (i > 0) {
          allowed.append(" and ");
        }
        allowed.append('<').append(slots[i]).append('>');
      }
      report(
          inner,
          "TDC180",
          "<" + node.name() + "> has no <" + inner.name() + "> part",
          "Inside <" + node.name() + "> only " + allowed
              + " are read; anything else is silently ignored, so a misspelling here changes the"
              + " result without any other sign.");
    }
  }

  private void walkChoose(Node node, Scope scope) {
    checkSlotNames(node, "when", "otherwise");
    boolean hasOtherwise = false;
    for (TDCParser.ElementContext child : node.children()) {
      Node inner = node(child);
      if (inner == null) {
        continue;
      }
      if ("when".equals(inner.name())) {
        walkWhen(inner, scope);
      } else if ("otherwise".equals(inner.name())) {
        hasOtherwise = true;
        walkSlot(inner.children(), scope, inner);
      }
    }
    if (!hasOtherwise) {
      // Without it, a row matching no branch computes nothing at all — and an empty check digit
      // is indistinguishable from a value that happens to be blank.
      report(node, "TDC184", "<choose> requires an <otherwise> branch", null);
    }
  }

  private void walkWhen(Node node, Scope scope) {
    checkSlotNames(node, "test", "then");
    Node test = null;
    for (TDCParser.ElementContext child : node.children()) {
      Node inner = node(child);
      if (inner != null && "test".equals(inner.name())) {
        test = inner;
        break;
      }
    }
    if (test == null) {
      report(node, "TDC187", "<when> requires a <test> child", null);
    } else {
      // One question, read first. An empty <test> passed check and stopped the run; a second
      // predicate was never asked, and the branch was taken on the first alone. Neither is walked
      // further: nothing will ever run them.
      List<Node> predicates = new ArrayList<>();
      for (TDCParser.ElementContext child : test.children()) {
        Node predicate = node(child);
        if (predicate != null) {
          predicates.add(predicate);
        }
      }
      if (predicates.isEmpty()) {
        report(test, "TDC187", "<test> holds no predicate",
            "It needs one question to answer — <equals>, <greater_than>, <less_than> or "
                + "<is_digit>. With nothing there the run would stop on the first row.");
      } else {
        walkPredicate(predicates.get(0), scope);
      }
      for (Node extra : predicates.subList(Math.min(1, predicates.size()), predicates.size())) {
        report(extra, "TDC189",
            "<" + extra.name() + "> is never asked — <test> holds one predicate, and only the "
                + "first is read",
            "The branch is taken on the first predicate alone. To ask two things, put a second "
                + "<choose> inside <then>.");
      }
    }
    walkWrapper(node, "then", scope);
  }

  /**
   * {@code <is_digit>} and {@code <encode>} both want ONE CHARACTER OF TEXT, and both took a
   * number without a word said.
   *
   * <p>The two failures look nothing alike, which is why only one of them was ever noticed.
   * {@code <is_digit>} answered "no" on every row — including rows 1 to 9, where the count
   * plainly is a digit — and check called the config valid. {@code <encode>} did stop the run,
   * but with "expected a single-character string" and no file, no line and no code, on a config
   * check had also called valid. Same cause, so one refusal covers both.
   */
  /**
   * A {@code <str>} literal under a comparison, holding something that is not a number.
   *
   * <p>The three comparisons work on NUMBERS. A string of digits is accepted and read as one —
   * {@code <equals><str v="7"/><int v="7"/></equals>} is true — so the tag is not "integers
   * only", and refusing every {@code <str>} would break a config that works. What cannot work is
   * a {@code <str>} whose text is not a number: measured, the run stopped with "expected an
   * integer in &lt;equals&gt;, got the string \"ab\"", naming no file, no line and no code, on a
   * config check had called valid.
   *
   * <p>Only a LITERAL is checked. What a {@code <field>} or a {@code <use>} will hold is not
   * known before the run, and a refusal here has to be a proof.
   */
  private void comparisonLiterals(Node node) {
    for (TDCParser.ElementContext child : node.children()) {
      Node inner = node(child);
      if (inner == null || !"str".equals(inner.name())) {
        continue;
      }
      String raw = inner.attrs().getOrDefault("v", "");
      if (Whitespace.trim(raw).matches("^-?\\d+$")) {
        continue;
      }
      report(
          inner,
          "TDC287",
          "<" + node.name() + "> compares numbers, and <str v=\"" + raw + "\"> is not one",
          "A <str> holding digits is read as the number it spells, so <str v=\"7\"/> is fine. "
              + "This one is not a number, so the run would stop on the first row. Use <int>, "
              + "or <to_number> around the value you meant to compare.");
    }
  }

  private void numericBuiltinArgument(List<TDCParser.ElementContext> children, String tag) {
    for (TDCParser.ElementContext child : children) {
      Node inner = node(child);
      String named =
          inner != null && "field".equals(inner.name())
              ? inner.attrs().getOrDefault("name", "")
              : "";
      if (!NUMERIC_BUILTIN_FIELDS.contains(named)) {
        continue;
      }
      String hint =
          "is_digit".equals(tag)
              ? "It would answer \"no\" on every row, including the rows where the count is a "
                  + "single digit. Compare the number itself with <equals> or <less_than>, or "
                  + "put the digit you mean into a <str>."
              : "The run would stop with \"expected a single-character string\", naming no file "
                  + "and no line. Wrap it in <concat> to turn the number into its digits — "
                  + "<encode> still needs exactly one of them — or put the character you mean "
                  + "into a <str>.";
      report(
          inner,
          "TDC286",
          "<" + tag + "> asks about one character of text, and <field name=\"" + named
              + "\"> is a number",
          hint);
    }
  }

  private void walkPredicate(Node node, Scope scope) {
    switch (node.name()) {
      case "equals", "greater_than", "less_than" -> {
        if (countNodes(node) != 2) {
          report(node, "TDC183", "<" + node.name() + "> requires exactly 2 children", null);
        }
        comparisonLiterals(node);
        for (TDCParser.ElementContext child : node.children()) {
          walkExpr(child, scope);
        }
      }
      case "is_digit" -> {
        // It reads its first child and nothing else: a second was never looked at, and none at
        // all stopped the run.
        int count = countNodes(node);
        if (count != 1) {
          report(node, "TDC183", "<is_digit> requires exactly 1 child, found " + count, null);
        }
        numericBuiltinArgument(node.children(), "is_digit");
        for (TDCParser.ElementContext child : node.children()) {
          walkExpr(child, scope);
        }
      }
      default -> report(node, "TDC180",
          "unknown predicate <" + node.name() + "> (valid only inside <test>)", null);
    }
  }

  // ── plumbing ─────────────────────────────────────────────────────────────────────────────

  private static Node node(TDCParser.ElementContext element) {
    TDCParser.OpenCloseElementContext open = element.openCloseElement();
    if (open != null) {
      return new Node(
          open.name.getText(),
          attributes(open.attr()),
          open.content().element(),
          open.getStart().getLine(),
          open.getStart().getCharPositionInLine());
    }
    TDCParser.SelfClosingElementContext self = element.selfClosingElement();
    if (self != null) {
      return new Node(
          self.name.getText(),
          attributes(self.attr()),
          List.of(),
          self.getStart().getLine(),
          self.getStart().getCharPositionInLine());
    }
    return null; // a <data> body, which carries no compute node
  }

  /** How many of a node's children are elements — a text body is not an argument. */
  private static int countNodes(Node node) {
    int count = 0;
    for (TDCParser.ElementContext child : node.children()) {
      if (node(child) != null) {
        count++;
      }
    }
    return count;
  }

  private static Map<String, String> attributes(List<TDCParser.AttrContext> attrs) {
    Map<String, String> out = new LinkedHashMap<>();
    for (TDCParser.AttrContext attr : attrs) {
      String raw = attr.attrValue.getText();
      out.put(attr.attrName.getText(), raw.substring(1, raw.length() - 1));
    }
    return out;
  }

  private void report(Node node, String code, String message, String hint) {
    diagnostics.add(
        Diagnostic.error(code, message, hint == null ? "" : hint, node.line(), node.column()));
  }
}
