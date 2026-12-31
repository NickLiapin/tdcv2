"""The date behind a cell's text, for every shape that can print one.

A date's cell is a RENDERING: ``March 2`` has lost the year, ``2026-01-19`` has lost the time. So
a column some ``<gen type="date" of="…">`` measures from keeps the instant it generated beside the
text, and the offset reads that. This holds whatever produced the cell — a plain column, a field of
a compound, a branch, a case, a member of a pool, a pack — because each builder hands on the
instant of the one ``<gen>`` that made the whole of the value, the way ``list_items.py`` hands on a
list's elements. A value put together from several parts is a text, not a date.

An instant is ``None`` when no date generator made the cell — its text is all there is to read —
and ``NO_DATE`` when one did and the cell holds no date.

Only a column that is measured from keeps anything (:func:`measured_columns`). A streaming column
keeps nothing at all: it draws the row again when it is asked.
"""

from __future__ import annotations

from collections.abc import Iterable
from typing import NamedTuple

from ..generators import date_offset as date_offset_gen
from ..generators.date_offset import Instant
from ..lib.text import trim
from ..model.config import Case, Config, Gen, RowPoolSpec, SequenceSpec, Switch


def measured_columns(sequences: Iterable[SequenceSpec]) -> set[str]:
    """Every column some date offset measures from, wherever the offset stands — a whole column,
    a ``<case>`` at any depth, an ``if=`` branch, a member of a pool built inside the rows."""
    measured: set[str] = set()

    def visit(gen: Gen | None) -> None:
        if date_offset_gen.is_offset(gen):
            measured.add(date_offset_gen.source_of(gen.attrs))

    def visit_case(case: Case) -> None:
        for part in case.parts:
            if part.gen is not None:
                visit(part.gen)
            elif part.mix is not None:
                for inner in part.mix.cases:
                    visit_case(inner)
            elif part.switch is not None:
                visit_switch(part.switch)

    def visit_switch(sw: Switch) -> None:
        for entry in sw.entries:
            visit_case(entry.value)
        if sw.fallback is not None:
            visit_case(sw.fallback)

    for spec in sequences:
        visit(spec.gen)
        for branch in spec.branches or []:
            visit(branch.gen)
        if spec.mix is not None:
            for case in spec.mix.cases:
                visit_case(case)
        if spec.switch_spec is not None:
            visit_switch(spec.switch_spec)
        # A member of a per-row pool may measure from a column of its row — the visit after the
        # patient's own admission — so that column has to keep its instants too.
        if spec.row_pool is not None:
            measured |= measured_columns(spec.row_pool.sequences)
    return measured


def measured_fields(pool: str, sequences: Iterable[SequenceSpec], measured: set[str]) -> set[str]:
    """The fields of ``pool`` that ``measured`` reads through the references among ``sequences``:
    with ``<gen type="pool" value="Doctors"/>`` named ``Doc``, the column ``Doc.hired`` is the
    field ``hired``."""
    fields: set[str] = set()
    for spec in sequences:
        gen = spec.gen
        if gen is None or gen.type != "pool" or trim(gen.attrs.get("value") or "") != pool:
            continue
        prefix = f"{spec.name}."
        fields.update(name[len(prefix) :] for name in measured if name.startswith(prefix))
    return fields


def measured_pool_fields(config: Config) -> dict[str, set[str]]:
    """For each run-wide pool, the fields measured from by the rows, by the pools built inside the
    rows, and by the pools declared below it. Worked from the last pool up, because a pool sees
    only the ones above it."""
    in_rows = measured_columns(config.sequences)
    readers = [(config.sequences, in_rows)]
    for spec in config.sequences:
        if spec.row_pool is not None:
            inner = spec.row_pool.sequences
            own = measured_columns(inner)
            own |= measured_fields(spec.row_pool.name, config.sequences, in_rows)
            readers.append((inner, own))
    wanted: dict[str, set[str]] = {}
    for pool in reversed(config.pools):
        fields: set[str] = set()
        for sequences, measured in readers:
            fields |= measured_fields(pool.name, sequences, measured)
        wanted[pool.name] = fields
        readers.append((pool.sequences, measured_columns(pool.sequences) | fields))
    return wanted


class RowPoolDates(NamedTuple):
    """The dates a pool and its rows measure from in each other. Worked out once for the pool, not
    once for each table."""

    #: The row's columns a member measures from.
    read: frozenset[str]
    #: The pool's fields a row measures from, through a reference to a group pool.
    kept: frozenset[str]


def row_pool_dates(spec: RowPoolSpec, sequences: list[SequenceSpec]) -> RowPoolDates:
    return RowPoolDates(
        frozenset(measured_columns(spec.sequences)),
        frozenset(measured_fields(spec.name, sequences, measured_columns(sequences))),
    )


def fill(instants: list[Instant] | None, count: int) -> None:
    """One instant per value built: a builder that made no date wrote none, and its cells are
    texts."""
    if instants is not None and len(instants) < count:
        instants.extend([None] * (count - len(instants)))


def only(one: list[Instant] | None) -> Instant:
    """The one instant a build of one value kept, or ``None`` when it kept none."""
    return one[0] if one else None


class DateKeeper:
    """Where the builder of one sequence puts the dates of its cells: those of the sequence's own
    value and of each named field, and only of the ones measured from."""

    __slots__ = ("_columns", "_measured", "_name", "_value", "fields")

    def __init__(self, columns: dict[str, list[Instant]], measured: set[str], name: str) -> None:
        self._columns = columns
        self._measured = measured
        self._name = name
        self._value: list[Instant] | None = None
        #: The dates of each named field that keeps them, one per row built.
        self.fields: dict[str, list[Instant]] = {}

    @property
    def wanted(self) -> bool:
        """Does somebody measure from the sequence's own value?"""
        return self._name in self._measured

    def of_value(self) -> list[Instant] | None:
        """The list to hand the generator that makes the sequence's own value; ``None`` to keep
        nothing."""
        self._value = [] if self.wanted else None
        return self._value

    def of_field(self, field: str) -> list[Instant] | None:
        """The list to hand a named field's generator; ``None`` to keep nothing."""
        if f"{self._name}.{field}" not in self._measured:
            return None
        self.fields[field] = []
        return self.fields[field]

    def whole(self, dates: list[Instant] | None) -> None:
        """The dates of the sequence's own value when they were built over every row of the run."""
        if dates is not None:
            self._columns[self._name] = dates

    def publish(self, rows: list[int], count: int) -> None:
        """Lay what was kept over the real rows, exactly as the values are: a filtered column
        builds compacted and is spread afterwards, and an offset must not measure row 3 from row
        1's date."""
        if self._value is not None:
            self._columns[self._name] = _over(rows, self._value, count)
        for field, dates in self.fields.items():
            self._columns[f"{self._name}.{field}"] = _over(rows, dates, count)


def _over(rows: list[int], built: list[Instant], count: int) -> list[Instant]:
    out: list[Instant] = [None] * count
    for row, instant in zip(rows, built, strict=False):
        out[row] = instant
    return out
