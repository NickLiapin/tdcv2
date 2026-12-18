"""Which ``if=`` branches are a single value's rows — the subset a ``<switch>`` case keyed on one
value, or ``parent="G.Male"``, names.

Such a branch can be numbered a row at a time, by the row's rank in the subject's deck, so a share
inside it is exact on every engine and still streams. Every other branch's rows are an intersection
or a union the streaming engines cannot number; a share there is counted in row order by the
in-memory engine, and the router sends the config to it.

The in-memory engine, the streaming engine and the router all ask this one function, so they
cannot disagree about which branch is which.
"""

from __future__ import annotations

from collections.abc import Callable, Sequence
from dataclasses import dataclass

from ..expr.evaluate import as_condition
from ..expr.parse import Binary, Bool, Member, Name, Node, Null, Num, Str, Unary, parse
from ..generators import advanced_regex
from ..model.config import Branch, Gen


@dataclass(frozen=True, slots=True)
class BranchKey:
    """The column a branch tests and the one value of it whose rows the branch takes."""

    on: str
    key: str


def if_branch_key(
    branches: Sequence[Branch],
    k: int,
    values_of: Callable[[str], Sequence[str] | None],
    is_column: Callable[[str], bool],
) -> BranchKey | None:
    """The value branch ``k`` is keyed on, or ``None`` when its rows are not one value's rows.

    Branch ``k`` and every branch before it must each test ONE column — the same one for all of
    them — against literals and bare words only: ``G == 'Male'``, ``G === Male``, ``G.Male``,
    ``G != 'Female'``. No function call, no second column. That column must be a list whose values
    ``values_of`` knows. The branch then takes the values for which no earlier condition holds and
    its own does; those are found by asking the conditions themselves, so every operator keeps its
    meaning (``'1' == '01'`` is true). Exactly one value, listed once, makes the branch rankable.

    ``is_column`` says which names are columns rather than bare words. Callers pass the columns
    declared before this one, as the in-memory engine sees them when it evaluates the conditions.
    """

    # A built-in (`_count`, `_first` …) changes from row to row like any column.
    def column_like(name: str) -> bool:
        return name.startswith("_") or is_column(name)

    on: str | None = None
    for j in range(k + 1):
        cond = branches[j].if_expr if j < len(branches) else None
        subject = _condition_subject(cond, column_like)
        if subject is None or (on is not None and subject != on):
            return None
        on = subject
    # A compound's field (`P.g`) is not a parent the streaming engine can rank by,
    # while the in-memory engine keeps a layout for it: ranking it here would make
    # the two engines deal the branch differently. It stays a whole-run branch.
    if on is None or "." in on:
        return None
    values = values_of(on)
    if values is None:
        return None

    column = on
    taken: list[str] = []
    for value in values:
        winner = -1
        try:
            for j in range(k + 1):
                if winner >= 0:
                    break
                if as_condition(
                    branches[j].if_expr or "",
                    lambda name: name == column,
                    lambda _name, value=value: value,
                ):
                    winner = j
        except (ValueError, ArithmeticError, RecursionError):
            # A condition that fails on a value (`G % 0 == 1`) fails on the rows too,
            # where the error is reported; here it only means "not one value's rows".
            return None
        if winner == k and value not in taken:
            taken.append(value)
    if len(taken) != 1:
        return None
    key = taken[0]
    # A value listed twice is two sub-populations, each ranked from zero.
    if list(values).count(key) != 1:
        return None
    return BranchKey(column, key)


def _condition_subject(cond: str | None, is_column: Callable[[str], bool]) -> str | None:
    """The one column a condition reads, or ``None`` when it reads none, several, or calls a
    function."""
    if cond is None:
        return None
    try:
        node = parse(cond)
    except (ValueError, RecursionError):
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
        return _collect_columns(node.left, is_column, out) and _collect_columns(
            node.right, is_column, out
        )
    if isinstance(node, Unary):
        return _collect_columns(node.operand, is_column, out)
    return False


def gen_carries_share(gen: Gen) -> bool:
    """Does this branch's generator declare a share — a quota whose denominator has to be the
    branch's own rows? ``percent=``, or a weighted choice in an advanced_regex."""
    return gen_carries_percent(gen) or gen_has_weighted_choice(gen)


def gen_carries_percent(gen: Gen) -> bool:
    """``percent=`` on the generator — the share the streaming engines refuse over a subset they
    cannot number."""
    return gen.attr("percent").strip() != ""


def gen_has_weighted_choice(gen: Gen | None) -> bool:
    """A weighted choice ``(?%{…})`` in an advanced_regex."""
    return (
        gen is not None
        and gen.type == "advanced_regex"
        and advanced_regex.has_weighted_choice(gen.attr("value"))
    )
