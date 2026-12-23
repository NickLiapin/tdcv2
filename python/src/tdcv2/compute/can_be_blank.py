"""Can a ``<compute>`` tree come out as an empty text on some row?

Asked by a typed output, which has to know before the first row whether the column holds blanks.
"""

from __future__ import annotations

from collections.abc import Callable

from ..format.mask import apply_mask
from ..format.transforms import apply_slice
from ..lib import numbers
from .evaluate import children_of, name_of, node_of

#: Tags that never hand on an empty text: a number, and the two that only choose — a ``<test>``
#: between branches, an ``<index>`` into a list.
_NEVER = frozenset(
    {
        "int", "current_index", "length", "add", "multiply", "subtract", "mod", "divide",
        "to_number", "test", "index",
    }
)  # fmt: skip


def can_be_blank(compute_element, blank: Callable[[str], bool]) -> bool:
    """Answered from the tree alone: ``blank`` says which columns can be empty."""
    return _slot(children_of(compute_element), blank, {})


def _slot(children: list, blank: Callable[[str], bool], outer: dict[str, bool]) -> bool:
    """What a tag holds: ``<let>`` bindings, then the expression that is its value, or branches."""
    variables = dict(outer)
    result = False
    for child in children:
        if name_of(child) == "let":
            let = node_of(child)
            variables[let.attrs.get("name", "")] = _slot(let.children, blank, variables)
        else:
            result = _tag(child, blank, variables) or result
    return result


def _tag(element, blank: Callable[[str], bool], variables: dict[str, bool]) -> bool:
    name = name_of(element)
    if not name or name in _NEVER:
        return False
    node = node_of(element)
    attrs = node.attrs
    if name == "str":
        return attrs.get("v", "") == ""
    if name == "field":
        return blank(attrs.get("name", ""))
    if name == "use":
        return variables.get(attrs.get("name", ""), False)
    if name == "concat":
        return all(_tag(child, blank, variables) for child in node.children)
    # Everything else hands on what is inside it: a case, a list, a branch of a <choose>.
    inside = _slot(node.children, blank, variables)
    if name == "pad":
        return inside and numbers.parse(attrs.get("width", "0")) < 1
    if name == "mask":
        pattern = attrs.get("pattern", "")
        return (inside and apply_mask(pattern, "") == "") or apply_mask(pattern, "x") == ""
    if name == "slice":
        to = attrs.get("to")
        start = numbers.parse(attrs.get("from", "0"))
        return inside or apply_slice("x", start, None if to is None else numbers.parse(to)) == ""
    if name == "replace":
        return inside or attrs.get("to", "") == ""
    return inside
