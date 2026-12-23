"""``<line/>`` is ``<line></line>``: a tag that holds other tags and holds none.

The grammar has two productions for an element, with a body and without one, and everything after
the parser asks for the one with a body — so an empty container written the short way was nobody's.
In ``<block>`` it was refused beside a note that says a ``<line>`` belongs there; in a fixture, or
as a ``<mix/>`` or a ``<pool/>`` under ``<env>``, it vanished without a word. Rewriting it once,
right after the parse, is what keeps every later reader from having to know that there are two
spellings.

Not rewritten, because they have an answer of their own: ``<env/>`` and ``<block/>`` (TDC014),
``<sequence/>`` (TDC036), and ``<gen/>``, which is a leaf. A ``<compute>`` is not entered — its tags
are a language of their own. The formatter reads tokens and prints the spelling the author chose.
"""

from __future__ import annotations

from antlr4 import ParserRuleContext

from .generated.TDCParser import TDCParser

#: The tags whose self-closing form means the same as an empty body.
_CONTAINERS = frozenset(
    {"line", "group", "case", "default", "mix", "switch", "pool", "uniq", "distinct"}
)


def open_empty_tags(root: ParserRuleContext) -> None:
    """Give every self-closed container under ``root`` an empty body."""
    for i, child in enumerate(root.children or ()):
        if isinstance(child, TDCParser.SelfClosingElementContext):
            if child.name is not None and child.name.text in _CONTAINERS:
                root.children[i] = _opened(child, root)
        elif isinstance(child, ParserRuleContext) and not _is_compute(child):
            open_empty_tags(child)


def _is_compute(node: ParserRuleContext) -> bool:
    return (
        isinstance(node, TDCParser.OpenCloseElementContext)
        and node.name is not None
        and node.name.text == "compute"
    )


def _opened(tag, parent: ParserRuleContext):
    """The same tag at the same place in the source, as an element with nothing in it."""
    element = TDCParser.OpenCloseElementContext(tag.parser, parent, tag.invokingState)
    element.name = tag.name
    element.start, element.stop = tag.start, tag.stop
    content = TDCParser.ContentContext(tag.parser, element, tag.invokingState)
    content.start = content.stop = tag.stop
    element.children = [*(tag.children or ()), content]
    return element
