package io.github.nickliapin.tdc.parser;

import io.github.nickliapin.tdc.parser.generated.TDCParser;
import java.util.ArrayList;
import java.util.Set;
import org.antlr.v4.runtime.ParserRuleContext;
import org.antlr.v4.runtime.tree.ParseTree;

/**
 * {@code <line/>} is {@code <line></line>}: a tag that holds other tags and holds none.
 *
 * <p>The grammar has two productions for an element, with a body and without one, and everything
 * after the parser asks for the one with a body — so an empty container written the short way was
 * nobody's. In {@code <block>} it was refused beside a note that says a {@code <line>} belongs
 * there; in a fixture, or as a {@code <mix/>} or a {@code <pool/>} under {@code <env>}, it vanished
 * without a word. Rewriting it once, right after the parse, is what keeps every later reader from
 * having to know that there are two spellings.
 *
 * <p>Not rewritten, because they have an answer of their own: {@code <env/>} and {@code <block/>}
 * (TDC014), {@code <sequence/>} (TDC036), and {@code <gen/>}, which is a leaf. A {@code <compute>}
 * is not entered — its tags are a language of their own. The formatter reads tokens and prints the
 * spelling the author chose.
 */
final class EmptyTags {

  /** The tags whose self-closing form means the same as an empty body. */
  private static final Set<String> CONTAINERS =
      Set.of("line", "group", "case", "default", "mix", "switch", "pool", "uniq", "distinct");

  private EmptyTags() {}

  /** Give every self-closed container under {@code root} an empty body. */
  static void open(ParserRuleContext root) {
    if (root.children == null) {
      return;
    }
    for (int i = 0; i < root.children.size(); i++) {
      ParseTree child = root.children.get(i);
      if (child instanceof TDCParser.SelfClosingElementContext tag
          && root instanceof TDCParser.ElementContext parent) {
        if (tag.name != null && CONTAINERS.contains(tag.name.getText())) {
          root.children.set(i, opened(tag, parent));
        }
      } else if (child instanceof ParserRuleContext inner
          && !(child instanceof TDCParser.OpenCloseElementContext open
              && open.name != null
              && "compute".equals(open.name.getText()))) {
        open(inner);
      }
    }
  }

  /** The same tag at the same place in the source, as an element with nothing in it. */
  private static TDCParser.OpenCloseElementContext opened(
      TDCParser.SelfClosingElementContext tag, TDCParser.ElementContext parent) {
    var open = new TDCParser.OpenCloseElementContext(parent, tag.invokingState);
    open.name = tag.name;
    open.start = tag.start;
    open.stop = tag.stop;
    open.children = new ArrayList<>(tag.children);
    var body = new TDCParser.ContentContext(open, tag.invokingState);
    body.start = tag.stop;
    body.stop = tag.stop;
    open.addChild(body);
    return open;
  }
}
