"""``missing=``, ``anomaly=`` and the formatting for the streaming engines: a column finished a row
at a time, with its ``anomaly_flag=`` and its dates beside it.

The decks are the ones the in-memory engine deals from (``modifiers.py``). What a row needs beside
them is a number: its own in the group of rows the column has, or, under ``missing_when=``, how many
of the rows above it the condition picked. That one is counted from the first row, as the rows of an
``if=`` branch are, unless a deck answers it.

The port of the reference's ``stream-modifiers.ts``.
"""

from __future__ import annotations

from collections.abc import Callable, Mapping, Sequence
from dataclasses import dataclass, replace
from typing import NamedTuple, TypeVar

from ..distribution import tally
from ..generators import repeat as repeat_gen
from ..generators.date_offset import NO_DATE, Instant
from ..model.config import Branch, Fate, Gen
from ..sequence.bound_columns import reads_own_value
from . import modifiers
from .if_branch_key import if_branch_values
from .stream_domain import Column, Domain, ParentCapable

T = TypeVar("T")

#: The date behind each row's cell: what a streaming column answers in place of the in-memory
#: engine's list.
Dates = Callable[[int], Instant]


@dataclass(frozen=True, slots=True)
class RawColumn:
    """A column as it is drawn: single values, or the lists of a column with ``repeat=``."""

    column: Column | None = None
    list_at: Callable[[int], modifiers.RawList | None] | None = None
    parent: ParentCapable | None = None
    dates: Dates | None = None
    #: See ``pick_at`` of the streaming engine's ``Built``.
    pick_at: Callable[[int], int | None] | None = None


@dataclass(frozen=True, slots=True)
class FinishedColumn:
    """A column as it is printed."""

    column: Column
    flag_name: str | None = None
    flag: Column | None = None
    dates: Dates | None = None
    #: Which rows ``missing_when=`` picked, where it asks about the value: ``Fate.eligible``.
    eligible: Callable[[int], bool | None] | None = None


@dataclass(frozen=True, slots=True)
class ColumnPlace:
    """Where a column stands: its stream, its rows, and the columns beside it."""

    stream_id: str
    seed: str
    domain: Domain
    columns: Mapping[str, Column]
    dealt: Mapping[str, ParentCapable]
    lists: dict[str, Callable[[int], list[str]]] | None


def finish_column(gen: Gen, raw: RawColumn, place: ColumnPlace) -> FinishedColumn:
    """The column ``raw`` with everything its generator does to a value once it is drawn."""
    own = modifiers.modifiers_of(gen)
    spec = repeat_gen.parse(gen.attrs)
    if spec is not None:
        return _finished_lists(gen, spec, own, raw, place)
    drawn_at = raw.column
    assert drawn_at is not None
    if own is None:
        return FinishedColumn(drawn_at, dates=raw.dates)
    if own.anomaly is None and own.missing is None:
        spelled = own.format
        assert spelled is not None

        def spelled_at(row: int) -> str | None:
            text = drawn_at(row)
            return None if text is None else spelled(text)

        return FinishedColumn(spelled_at, dates=raw.dates)
    return _finished_values(gen, own, drawn_at, raw.dates, place)


class _Dealt(NamedTuple):
    """One value and what it was dealt."""

    raw: str
    fate: Fate


def _finished_values(
    gen: Gen,
    own: modifiers.Modifiers,
    raw_at: Column,
    date_of: Dates | None,
    place: ColumnPlace,
) -> FinishedColumn:
    anomaly, missing = own.anomaly, own.missing
    decks = modifiers.fate_decks(own, lambda: (place.seed, place.stream_id))
    number_of = place.domain.pop_index_at
    # A condition on the value asks for it before the cell does.
    raw_at = _last_row(raw_at)

    def is_spiked(row: int) -> bool:
        return anomaly is not None and decks.spiked(number_of(row) or 0)

    def spiked_at(row: int) -> str | None:
        text = raw_at(row)
        return None if text is None else modifiers.after_spike(text, own, is_spiked(row))

    when = None if missing is None else missing.when
    picked = None if when is None else _picked_rows(when, place, spiked_at)

    def deal(row: int) -> _Dealt | None:
        text = raw_at(row)
        if text is None:
            return None  # a row with no value has none to lose
        blank = False
        if missing is not None:
            number = number_of(row) if picked is None else picked(row)
            blank = number is not None and decks.blank(number)
        return _Dealt(text, Fate(is_spiked(row), blank))

    dealt_at = _last_row(deal)

    def column(row: int) -> str | None:
        dealt = dealt_at(row)
        return None if dealt is None else modifiers.printed(dealt.raw, own, dealt.fate)

    def flag(row: int) -> str | None:
        dealt = dealt_at(row)
        if dealt is None:
            return None
        return modifiers.label(modifiers.is_outlier(dealt.raw, own, dealt.fate))

    def dates(row: int) -> Instant:
        assert date_of is not None
        date = date_of(row)
        if date is None:
            return None
        dealt = dealt_at(row)
        return NO_DATE if dealt is not None and dealt.fate.blank else date

    name = modifiers.flag_name_of(gen)
    return FinishedColumn(
        column,
        name,
        None if name is None else flag,
        None if date_of is None else dates,
        (lambda row: picked(row) is not None)
        if picked is not None and reads_own_value(when)
        else None,
    )


def _picked_rows(when: str, place: ColumnPlace, value_at: Column) -> Callable[[int], int | None]:
    """The rows ``missing_when=`` picks, numbered in the order of the file; ``None`` for the
    others."""
    domain, columns = place.domain, place.columns

    def plain_values(name: str) -> Sequence[str] | None:
        subject = place.dealt.get(name)
        return subject.values if subject is not None and subject.plain else None

    # A condition on one dealt list is answered by its deck, and nothing is counted.
    if domain.full:
        condition = Branch(when, Gen("", {}))
        taken = if_branch_values([condition], 0, plain_values, columns.__contains__)
        if taken is not None:
            values = taken.values
            dealt = place.dealt[taken.on]
            return dealt.split(lambda v: 0 if v in values else -1, 1).domain(0).pop_index_at

    own = reads_own_value(when)

    def asked(row: int) -> bool:
        if not domain.has(row):
            return False
        value = value_at(row) if own else ""
        return value is not None and modifiers.missing_row_eligible(
            when, columns.__contains__, lambda name, r: columns[name](r), row, value, place.lists
        )

    # Asked about every row, picked or not: the count keeps up with the reading, and a row is tested
    # once.
    counted = tally.Tally(
        1, lambda start, stop: [0 if asked(i) else -1 for i in range(start, stop)]
    )
    return counted.before


def _finished_lists(
    gen: Gen,
    spec: repeat_gen.Spec,
    own: modifiers.Modifiers | None,
    raw: RawColumn,
    place: ColumnPlace,
) -> FinishedColumn:
    """The lists of a column, whose elements are numbered by the slots its lengths deal gave the
    rows."""
    list_at, domain = raw.list_at, place.domain
    assert list_at is not None
    decks = modifiers.fate_decks(
        own or modifiers.NO_MODIFIERS, lambda: (place.seed, place.stream_id)
    )
    numbered = own is not None and (own.anomaly is not None or own.missing is not None)
    lengths = domain.lengths or repeat_gen.RepeatDeal(spec, place.seed, place.stream_id)

    def finish(row: int) -> modifiers.FinishedList | None:
        drawn = list_at(row)
        if drawn is None:
            return None
        start = lengths.at(domain.pop_index_at(row) or 0)[1] if numbered else 0
        return modifiers.finish_list(gen, spec, own, drawn, decks, start)

    finished_at = _last_row(finish)

    def column(row: int) -> str | None:
        finished = finished_at(row)
        return None if finished is None else repeat_gen.join(finished.texts, spec)

    def flag(row: int) -> str | None:
        finished = finished_at(row)
        return None if finished is None else finished.labels(spec.separator)

    name = modifiers.flag_name_of(gen)
    return FinishedColumn(column, name, None if name is None else flag)


def printing(column: FinishedColumn, chosen_at: Callable[[int], FinishedColumn]) -> FinishedColumn:
    """``column`` with the cell of each row, its label and its date read from the column that
    ``chosen_at`` names for the row."""

    def flag(row: int) -> str | None:
        read = chosen_at(row).flag
        return None if read is None else read(row)

    def dates(row: int) -> Instant:
        read = chosen_at(row).dates
        return None if read is None else read(row)

    return replace(
        column,
        column=lambda row: chosen_at(row).column(row),
        flag=None if column.flag is None else flag,
        dates=None if column.dates is None else dates,
    )


def _last_row(of: Callable[[int], T]) -> Callable[[int], T]:
    """``of``, answering a repeat question about the last row from memory: the value, its flag, its
    date. The row and the answer are swapped in one assignment, so a reader on another thread never
    sees one row's number beside another's answer."""
    last: list[tuple[int, T]] = []

    def at(row: int) -> T:
        if last:
            seen, answer = last[0]
            if seen == row:
                return answer
        answer = of(row)
        last[:] = [(row, answer)]
        return answer

    return at
