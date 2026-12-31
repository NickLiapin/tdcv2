"""Which ``if=`` branches are decided by the values of one list.

``<gen if="G == 'Male'">`` takes the rows a ``<case is="Male">`` would, and ``if="G != 'a'"`` the
rows of ``is="b|c"``. Such a branch's rows are counted from the subject's deck, one window at a
time, which is what lets a run split over ``--jobs`` start in the middle. Every other branch — a
condition on two columns, on a number, a function call — has its rows counted from the first one.
Both give the same numbers; only the cost differs.
"""

from __future__ import annotations

from collections.abc import Callable, Sequence
from dataclasses import dataclass

from ..expr.chain import chain_of
from ..expr.evaluate import as_condition
from ..expr.parse import Binary, Bool, Member, Name, Node, Null, Num, Str, Unary, parse
from ..model.config import Branch


@dataclass(frozen=True, slots=True)
class BranchValues:
    """The column that decides a branch, and the values of it whose rows the branch takes."""

    on: str
    values: frozenset[str]


def if_branch_values(
    branches: Sequence[Branch],
    k: int,
    values_of: Callable[[str], Sequence[str] | None],
    is_column: Callable[[str], bool],
) -> BranchValues | None:
    """The values branch ``k`` takes, or ``None`` when no single list decides it.

    Branch ``k`` and every branch before it must each test ONE column — the same one for all of
    them — against literals and bare words only: ``G == 'Male'``, ``G === Male``, ``G.Male``,
    ``G != 'Female'``. No function call, no second column. A branch with no ``if=`` tests nothing
    and takes what the ones before it left. The column must be a list whose values ``values_of``
    knows. The branch then takes the values for which no earlier condition holds and its own does;
    those are found by asking the conditions themselves, so every operator keeps its meaning
    (``'1' == '01'`` is true).

    ``is_column`` says which names are columns rather than bare words: the columns declared before
    this one.
    """

    # A built-in (`_count`, `_first` …) changes from row to row like any column.
    def column_like(name: str) -> bool:
        return name.startswith("_") or is_column(name)

    conditions = [branch.if_expr for branch in branches[: k + 1]]
    on: str | None = None
    for cond in conditions:
        if cond is None:
            continue
        subject = _condition_subject(cond, column_like)
        if subject is None or (on is not None and subject != on):
            return None
        on = subject
    values = None if on is None else values_of(on)
    if on is None or values is None:
        return None

    column = on
    taken: set[str] = set()
    for value in dict.fromkeys(values):
        try:
            winner = next(
                (
                    j
                    for j, cond in enumerate(conditions)
                    if cond is None
                    or as_condition(
                        cond, lambda name: name == column, lambda _name, value=value: value
                    )
                ),
                -1,
            )
        except (ValueError, ArithmeticError):
            # A condition that fails on a value (`G % 0 == 1`) fails on the rows too, where the
            # error is reported.
            return None
        if winner == k:
            taken.add(value)
    return BranchValues(column, frozenset(taken))


def _condition_subject(cond: str, is_column: Callable[[str], bool]) -> str | None:
    """The one column a condition reads, or ``None`` when it reads none, several, or calls a
    function."""
    try:
        node = parse(cond)
    except ValueError:
        return None
    columns: set[str] = set()
    if not _collect_columns(node, is_column, columns) or len(columns) != 1:
        return None
    return next(iter(columns))


def _collect_columns(node: Node, is_column: Callable[[str], bool], out: set[str]) -> bool:
    """Add every column ``node`` reads to ``out``. False for anything but literals, names, dotted
    names and operators — a function call, a list, a ternary.

    A dotted name is a column of its own when one is declared by that name (a compound's field);
    otherwise it is ``Base.Value``, which reads ``Base``.
    """
    if isinstance(node, (Num, Str, Bool, Null)):
        return True
    if isinstance(node, Name):
        if is_column(node.value):
            out.add(node.value)
        return True
    if isinstance(node, Member):
        name = node.dotted
        base = name[: name.find(".")]
        if is_column(name):
            out.add(name)
        elif is_column(base):
            out.add(base)
        return True
    if isinstance(node, Binary):
        first, operators = chain_of(node)
        return _collect_columns(first, is_column, out) and all(
            _collect_columns(each.right, is_column, out) for each in operators
        )
    if isinstance(node, Unary):
        return _collect_columns(node.operand, is_column, out)
    return False
