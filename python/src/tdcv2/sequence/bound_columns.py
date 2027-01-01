"""What a cell answers to on its row: move the cell to another row and it no longer fits there.

``uniq`` makes its records unique by trading values between rows. A ``<switch>`` answers the
subject of its own row, so it may only trade with rows of the same subject — and so does a
``<switch>`` nested in a ``<case>``, a ``<data>`` there that prints a column, and every generator
that reads one: ``person.${{Gender}}.firstName`` moved to another row is a man's name beside
``female``, and a number drawn around ``mean="Base"`` is drawn around the Base of a row it no
longer stands on.

Two things are not answered by the value of a column:

- **The row itself.** A cell of a ``row=`` link is one cell of a line, a walked list and a time
  series are a course down the file, and a counter counts the rows. Such a column answers to
  itself: it never changes place, and the columns beside it do the moving.
- **A ``missing_when=``.** All that matters is whether the condition holds, so the rows where it
  does may trade, whatever the columns it reads say. By their values, ``Id % 2 == 0`` left every
  row with nobody to trade with, and a run that has a solution stopped.

A ``parent=`` and an ``if=`` leave a cell blank on its row, and a blank never moves
(``FilledCells`` in ``uniq_blocks``). Here they only name the fellow member that decided it: that
member may not leave the rows where the answer is the same.
"""

from __future__ import annotations

import re
from collections.abc import Callable, Iterable, Iterator
from dataclasses import dataclass

from ..format.interpolate import DEFAULT_INJECT, names_in
from ..generators.imperfections import MISSING_VALUE_NAME, parse_missing
from ..lib.text import trim
from ..model.config import Case, Gen, Mix, SequenceSpec, Switch
from ..stats.dist_params import expression_params

#: Is there a column of this name?
IsColumn = Callable[[str], bool]


@dataclass(frozen=True)
class RowTies:
    """What a cell, or every cell of a group, answers to."""

    #: Columns, by their value on the row.
    columns: tuple[str, ...] = ()
    #: Conditions of ``missing_when=``, by their truth on the row.
    conditions: tuple[str, ...] = ()
    #: The columns those conditions read.
    tested: tuple[str, ...] = ()
    #: The cell belongs to its row, whatever stands beside it.
    own: bool = False


def merged_ties(ties: Iterable[RowTies]) -> RowTies:
    """Everything the ties of several cells name, each once."""
    every = list(ties)
    return RowTies(
        tuple(dict.fromkeys(name for tie in every for name in tie.columns)),
        tuple(dict.fromkeys(when for tie in every for when in tie.conditions)),
        tuple(dict.fromkeys(name for tie in every for name in tie.tested)),
        any(tie.own for tie in every),
    )


def reads_own_value(when: str | None) -> bool:
    """Does this ``missing_when=`` ask about the very value it may blank?"""
    return when is not None and any(_columns_in(when, MISSING_VALUE_NAME.__eq__))


def ties_of_gen(gen: Gen, is_column: IsColumn, moves: IsColumn) -> RowTies:
    """What one generator answers to. ``moves`` names the columns the same ``uniq`` rearranges."""
    columns = _columns_read_by(gen, is_column)
    when = _condition_of(gen)
    tested = [] if when is None else list(_columns_in(when, is_column))
    # `_value` is the cell itself, so the truth is about the pair of them, and only the same values
    # beside it keep it. A fellow column that moves too keeps the truth by its value, unless it is
    # the only thing the condition reads: then the truth goes with it.
    by_value = reads_own_value(when)
    if by_value:
        held = tested
    else:
        held = [name for name in tested if moves(name)] if len(set(tested)) > 1 else []
    return RowTies(
        (*columns, *held),
        (when,) if when is not None and tested and not by_value else (),
        tuple(tested),
        belongs_to_its_row(gen),
    )


def ties_of(
    spec: SequenceSpec | None, inject: str, is_column: IsColumn, moves: IsColumn
) -> RowTies:
    """What a scalar column answers to, in all the places its value can come from."""
    ties: list[RowTies] = []
    if spec is None:
        return RowTies()

    def read(names: Iterable[str]) -> None:
        ties.append(RowTies(tuple(name for name in names if is_column(name))))

    def in_gen(gen: Gen | None) -> None:
        if gen is not None:
            ties.append(ties_of_gen(gen, is_column, moves))

    def in_mix(mix: Mix | None) -> None:
        if mix is None:
            return
        # The flag says which case the row took, so the case stays beside it.
        read([trim(mix.flag or "")])
        for case in mix.cases:
            in_case(case)

    def in_switch(sw: Switch | None) -> None:
        if sw is None:
            return
        read([sw.on])
        for entry in sw.entries:
            in_case(entry.value)
        in_case(sw.fallback)

    def in_case(case: Case | None) -> None:
        for part in [] if case is None else case.parts:
            in_gen(part.gen)
            in_mix(part.mix)
            in_switch(part.switch)
            if part.text is not None:
                read(names_in(part.text, inject))

    in_switch(spec.switch_spec)
    in_mix(spec.mix)
    in_gen(spec.gen)
    for item in spec.items or []:
        in_gen(item.gen)
    for branch in spec.branches or []:
        in_gen(branch.gen)
    for filled in [spec.parent, *(branch.if_expr for branch in spec.branches or [])]:
        tested = list(_columns_in(filled or "", is_column))
        fellows = tuple(name for name in tested if moves(name))
        # One name answers with the truth, as in `ties_of_gen`; beside another it keeps its value.
        ties.append(RowTies(fellows if len(set(tested)) > 1 else (), tested=fellows))
    return merged_ties(ties)


#: The types `order="sequential"` walks.
_WALKED = frozenset({"text", "file", "date"})

#: The types that say something about the order of the rows.
_COURSES = frozenset({"timeseries", "pattern", "increment", "decrement"})


def belongs_to_its_row(gen: Gen) -> bool:
    """Is what this generator makes decided by the row it stands on — see the top of this file?"""
    return (
        (gen.type == "file" and trim(gen.attrs.get("row") or "") != "")
        or (gen.type in _WALKED and gen.attrs.get("order") == "sequential")
        or gen.type in _COURSES
    )


def _condition_of(gen: Gen) -> str | None:
    """The ``missing_when=`` that decides whether a cell may be blank, when any may."""
    missing = parse_missing(gen.attrs)
    return missing.when if missing is not None and missing.probability > 0 else None


#: The attributes that hold an expression over the columns of the row, whatever the type.
_EXPRESSIONS = ("expr", "filter")


def _columns_read_by(gen: Gen, is_column: IsColumn) -> list[str]:
    """The columns one generator reads on its row, and the flag column that describes its value."""
    attrs = gen.attrs
    found: list[str] = []
    if gen.type == "template":
        found += [n for n in names_in(attrs.get("value", ""), DEFAULT_INJECT) if is_column(n)]
    parameters = expression_params(attrs) if "distribution" in attrs else []
    for name in (*parameters, *_EXPRESSIONS):
        found += _columns_in(attrs.get(name) or "", is_column)
    # `plus="Term days"` names its column first, and `plus="3 days"` names none.
    if "of" in attrs:
        found += _columns_in(attrs["of"], is_column)
        found += _columns_in(attrs.get("plus") or "", is_column)
    flag = trim(attrs.get("anomaly_flag") or "")
    if is_column(flag):
        found.append(flag)
    return found


_QUOTED = re.compile(r"\"[^\"]*\"|'[^']*'")
_NAME = re.compile(r"[^\W\d]\w*(?:\.[^\W\d]\w*)*")


def _columns_in(expression: str, is_column: IsColumn) -> Iterator[str]:
    """The columns an expression names: ``Doctor.dept``, and ``Gender`` of a ``Gender.Male``."""
    for word in _NAME.findall(_QUOTED.sub(" ", expression)):
        name = word
        while not is_column(name) and "." in name:
            name = name.rpartition(".")[0]
        if is_column(name):
            yield name
