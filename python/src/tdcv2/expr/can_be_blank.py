"""Can an expression leave its cell empty on some row?

Asked by a typed output, before the first row, about a ``formula`` and about a distribution
parameter. Two ways lead there. A column the expression reads is empty on the row: the answer is
then empty too, whatever the rest says — unless ``is_empty()`` asked first, as
``is_empty(Age) ? 0 : Age`` does. Or the answer is itself an empty text: ``Age > 65 ? 'senior' :
''``, and ``at`` and ``join``, which answer so past the end of a list.
"""

from __future__ import annotations

from collections.abc import Callable
from dataclasses import dataclass

from .evaluate import LIST_TAKING, NEEDS_AN_ELEMENT, asks_about_cell
from .parse import Array, Binary, Call, Conditional, Member, Name, Node, Str, Unary, parse


@dataclass(frozen=True, slots=True)
class Columns:
    #: Can the column of this name be empty? A word that is no column cannot.
    blank: Callable[[str], bool]
    #: Does the column hold a list? The list functions read its elements, not its text.
    list: Callable[[str], bool]


def reads_blank(source: str, columns: Columns) -> bool:
    """Can a column that ``source`` reads be empty on some row?"""
    return _reads(parse(source), columns)


def can_be_blank(source: str, columns: Columns) -> bool:
    """The same, or can the answer itself be an empty text?"""
    node = parse(source)
    return _reads(node, columns) or _answers_empty(node)


def _reads(node: Node, columns: Columns) -> bool:
    if isinstance(node, Name):
        return columns.blank(node.value)
    if isinstance(node, Member):
        # `Gender.Male` asks whether the column Gender holds Male, so it reads Gender.
        return columns.blank(node.dotted) or columns.blank(node.dotted.partition(".")[0])
    if isinstance(node, Call):
        if asks_about_cell(node):
            return False
        # `prev(X, 700)` answers with 700 where the row before had nothing.
        if node.name == "prev":
            return any(_reads(arg, columns) for arg in node.args[1:])
        return any(_argument(node.name, i, arg, columns) for i, arg in enumerate(node.args))
    if isinstance(node, Binary):
        # The right side of these two is read only when the left has not settled the answer.
        known = _filled_when(node.left, node.op == "&&") if node.op in ("&&", "||") else []
        return _reads(node.left, columns) or _reads(node.right, _without(columns, known))
    if isinstance(node, Unary):
        return _reads(node.operand, columns)
    if isinstance(node, Conditional):
        return (
            _reads(node.test, columns)
            or _reads(node.consequent, _without(columns, _filled_when(node.test, True)))
            or _reads(node.alternate, _without(columns, _filled_when(node.test, False)))
        )
    return isinstance(node, Array) and any(_reads(item, columns) for item in node.items)


def _filled_when(test: Node, held: bool) -> list[str]:
    """The cells that hold something on a row where ``test`` came out as ``held``."""
    if isinstance(test, Unary):
        return _filled_when(test.operand, not held) if test.op == "!" else []
    if isinstance(test, Binary):
        if test.op != ("&&" if held else "||"):
            return []
        return _filled_when(test.left, held) + _filled_when(test.right, held)
    if held or not isinstance(test, Call) or not asks_about_cell(test):
        return []
    cell = _name_of(test.args[0])
    return [] if cell is None else [cell]


def _without(columns: Columns, filled: list[str]) -> Columns:
    """The columns as they stand where these cells hold something, and the records they are of."""
    if not filled:
        return columns

    def blank(name: str) -> bool:
        holds = any(cell == name or cell.startswith(f"{name}.") for cell in filled)
        return not holds and columns.blank(name)

    return Columns(blank, columns.list)


def _argument(function: str, index: int, arg: Node, columns: Columns) -> bool:
    """Can this argument leave the function's answer empty?"""
    name = _name_of(arg) if function in LIST_TAKING else None
    if name is None or not columns.list(name):
        return _reads(arg, columns)
    # `sum` of no elements is 0; `max` of none has no answer, and the cell stays empty.
    return index == 0 and function in NEEDS_AN_ELEMENT and columns.blank(name)


def _answers_empty(node: Node) -> bool:
    """Is the value this expression hands back an empty text on some row?"""
    if isinstance(node, Str):
        return node.value == ""
    if isinstance(node, Conditional):
        return _answers_empty(node.consequent) or _answers_empty(node.alternate)
    if isinstance(node, Call):
        if node.name == "prev":
            return any(_answers_empty(arg) for arg in node.args[1:])
        return node.name in ("at", "join")
    return False


def _name_of(node: Node) -> str | None:
    """The column a node names, ``Tags`` or ``Lines.qty``; ``None`` for any other node."""
    if isinstance(node, Name):
        return node.value
    return node.dotted if isinstance(node, Member) else None
