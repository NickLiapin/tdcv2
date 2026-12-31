"""What a config-level ``<distinct>`` and a ``<uniq>`` need to know of a member to draw its cell
again.

Every engine and both kinds of group ask the same questions — may this cell be drawn again, on
which stream, held to which case — so they are answered here, once.
"""

from __future__ import annotations

from collections.abc import Callable, Hashable, Mapping, Sequence
from dataclasses import dataclass, replace
from typing import TYPE_CHECKING

from ..generators.date_offset import Instant
from ..lib.text import trim
from ..model.config import Gen, HeldElement, SequenceSpec
from ..sequence import instants, list_items
from ..sequence.composed import is_scalar_spec
from ..sequence.distinct_repair import (
    DEALT,
    DRAWN,
    FIXED,
    KEEP_DEALT,
    KEEP_NOTHING,
    KEEP_PICK,
    MissingText,
    cell_gens,
    missing_text_of,
)
from ..sequence.settled_cells import Drawn
from ..sequence.uniq_redraw import UniqCells
from . import dealt_parts, distinct_shares, memory
from .held_elements import HeldAt, held_key

if TYPE_CHECKING:  # pragma: no cover - typing only
    from .memory import _Run


@dataclass(frozen=True, slots=True)
class DealtRows:
    """What the rows of a member were dealt; a cell drawn again keeps it."""

    #: The case of a mix, the length group of a number or the length of a list.
    pick_at: Callable[[int], int | None]
    held_at: HeldAt | None = None


@dataclass(frozen=True, slots=True)
class GroupMember:
    """One member of a group: its column, and how a cell of it is drawn again."""

    name: str
    spec: SequenceSpec
    #: The column as it stood before the group; ``None`` on a row without a value.
    at: Callable[[int], str | None]
    #: Is this text what ``missing=`` leaves in its cell?
    missed: MissingText
    firmness_at: Callable[[int], int]
    #: The most a redraw of the cell can keep.
    keeps_at: Callable[[int], int]
    #: What the cell keeps when a ``<uniq>`` draws it again: cells alike in it have the same choice.
    kept_at: Callable[[int], Hashable]
    #: The cell of a row drawn again, on the stream the tag names, with as much kept.
    redraw: Callable[[int, str, int], Drawn]


@dataclass(frozen=True, slots=True)
class Drawing:
    """How a cell of a column is drawn again."""

    run: _Run
    #: The run of one row alone, off the stream of this name.
    one_row: Callable[[int, str], _Run]
    #: What the parts of a column's cells were dealt; ``None`` for a column that does not say.
    dealt_of: Callable[[str], dealt_parts.DealtAt | None] = lambda _name: None


def group_members(
    group: Sequence[str],
    by_name: Mapping[str | None, SequenceSpec],
    column_of: Callable[[str], Callable[[int], str | None] | None],
    drawing: Drawing,
    dealt_to: Callable[[SequenceSpec], DealtRows],
) -> list[GroupMember]:
    """The members of ``group`` that have a column, in the order of the config. ``column_of`` finds
    the columns a redraw reads, the members' own among them."""
    fellows = [by_name[name] for name in group if name in by_name]
    read = distinct_shares.read_by_fellows(fellows, drawing.run.config.inject)
    members = []
    for name in group:
        spec, column = by_name.get(name), column_of(name)
        if spec is not None and column is not None and is_scalar_spec(spec):
            rows = dealt_to(spec)
            members.append(_member(name, spec, column, name in read, column_of, drawing, rows))
    return members


def _member(
    name: str,
    spec: SequenceSpec,
    column: Callable[[int], str | None],
    read: bool,
    column_of: Callable[[str], Callable[[int], str | None] | None],
    drawing: Drawing,
    rows: DealtRows,
) -> GroupMember:
    firmness = distinct_shares.firmness_of(spec, read, drawing.run)
    firmness_in = _firmness_by_gen(drawing.run)
    dealt_at = drawing.dealt_of(name) if dealt_parts.tells_parts(spec) else None

    def subject_on(row: int) -> Callable[[str], str]:
        def subject(other: str) -> str:
            at = column_of(other)
            return (None if at is None else at(row)) or ""

        return subject

    def pick_at(row: int) -> int | None:
        return None if column(row) is None else rows.pick_at(row)

    def held_at(row: int) -> Sequence[HeldElement] | None:
        return None if rows.held_at is None or column(row) is None else rows.held_at(row)

    # The parts of the last cell asked for: a cell is drawn again many times.
    last: tuple[int, dealt_parts.CellParts | None] = (-1, None)

    def cell_at(row: int) -> dealt_parts.CellParts | None:
        nonlocal last
        if last[0] != row:
            dealt = None if dealt_at is None else dealt_at(row)
            last = (
                row,
                None if dealt is None else dealt_parts.parts_of_cell(spec, dealt, subject_on(row)),
            )
        return last[1]

    def firmness_at(row: int) -> int:
        cell = cell_at(row)
        if cell is None or read:
            return firmness(distinct_shares.RowChoice(pick_at(row), subject_on(row)))
        # Which case a mix deals is a share, whatever stands in the case.
        return max(cell.loosest(firmness_in), DEALT if cell.cases else FIXED)

    def keeps_at(row: int) -> int:
        cell = cell_at(row)
        if cell is not None:
            return KEEP_DEALT if cell.loosest(firmness_in) > FIXED else KEEP_NOTHING
        pick = pick_at(row)
        if pick is None:
            return KEEP_NOTHING if rows.held_at is None else KEEP_PICK
        literal = spec.mix is not None and all(
            part.gen is None for part in spec.mix.cases[pick].parts
        )
        return KEEP_NOTHING if literal else KEEP_PICK

    def kept_at(row: int) -> Hashable:
        cell = cell_at(row)
        if cell is not None:
            return cell.kept(firmness_in)
        return pick_at(row), held_key(held_at(row))

    def redraw(row: int, tag: str, keep: int) -> Drawn:
        one_row = drawing.one_row(row, f"{name}#{tag}")
        cell = cell_at(row) if keep == KEEP_DEALT else None
        if cell is not None:
            return _redraw_loosest(cell, firmness_in, one_row, row)
        if keep == KEEP_NOTHING:
            return memory.one_scalar(spec, one_row)
        return memory.one_scalar(spec, one_row, pick_at(row), held_at(row))

    missed = missing_text_of(cell_gens(spec))
    return GroupMember(name, spec, column, missed, firmness_at, keeps_at, kept_at, redraw)


def _firmness_by_gen(run: _Run) -> Callable[[Gen], int]:
    """``firmness_of_gen``, asked once of each generator."""
    known: dict[int, int] = {}

    def firmness(gen: Gen) -> int:
        found = known.get(id(gen))
        if found is None:
            found = known[id(gen)] = distinct_shares.firmness_of_gen(gen, run)
        return found

    return firmness


def _redraw_loosest(
    cell: dealt_parts.CellParts, firmness_of: Callable[[Gen], int], run: _Run, row: int
) -> Drawn:
    """A cell with its loosest generators drawn again, and the others as they were."""
    loose = cell.loosest(firmness_of)
    value = ""
    separator: str | None = None
    made: list[Instant] = []
    for part in cell.parts:
        if part.gen is None:
            read = memory.case_data_reader(part.text, run)
            value += part.text if read is None else read(row)
        elif firmness_of(part.gen) < loose:
            value += part.text
        else:
            gen = distinct_shares.keeping_pick(
                part.gen, part.dealt and part.dealt.pick, part.held()
            )
            value += memory.one_value(gen, run, None, made if part.sole else None)
            if part.sole:
                separator = list_items.list_separator(gen)
    return Drawn(value, separator, instants.only(made))


@dataclass(frozen=True, slots=True)
class RecordField:
    """One field of a record, on the rows the record has: how a cell of it is drawn again."""

    name: str
    missed: MissingText
    firmness: int
    #: By the place among the record's rows, as in ``GroupMember``.
    keeps_at: Callable[[int], int]
    #: What the cell keeps when it is drawn again; cells alike in it have the same choice.
    kept_at: Callable[[int], Hashable]
    redraw: Callable[[int, str, int], Drawn]
    flagged: bool


def record_field(
    record: str | None, name: str, gen: Gen, rows: Sequence[int], drawing: Drawing
) -> RecordField:
    field_id = f"{record}.{name}"
    pick = distinct_shares.pick_deck_of_gen(gen, field_id)
    pick_at = distinct_shares.picks_of(pick, len(rows), drawing.run)
    held_at = distinct_shares.held_in_column(
        gen, field_id, len(rows), replace(drawing.run, rows=list(rows))
    )

    def held(k: int) -> Sequence[HeldElement] | None:
        return None if held_at is None else held_at(k)

    def redraw(k: int, tag: str, keep: int) -> Drawn:
        kept = gen
        if keep != KEEP_NOTHING:
            kept = distinct_shares.keeping_pick(gen, pick_at(k), held(k))
        made: list[Instant] = []
        value = memory.one_value(kept, drawing.one_row(rows[k], f"{field_id}#{tag}"), None, made)
        return Drawn(value, list_items.list_separator(gen), instants.only(made))

    return RecordField(
        name,
        missing_text_of([gen]),
        distinct_shares.firmness_of_gen(gen, drawing.run),
        lambda k: KEEP_NOTHING if pick_at(k) is None and held_at is None else KEEP_PICK,
        lambda k: (pick_at(k), held_key(held(k))),
        redraw,
        _has_flag(gen),
    )


def _has_flag(gen: Gen) -> bool:
    """A cell with a flag column beside it stays: the flag says whether THIS draw was an
    anomaly."""
    return bool(trim(gen.attrs.get("anomaly_flag") or ""))


def uniq_cells(members: Sequence[GroupMember], rows: Sequence[int] | None = None) -> UniqCells:
    """The cells of a ``<uniq>`` group; ``rows`` names the row of each place, which is the row
    itself when it is left out."""
    flagged = [any(_has_flag(gen) for gen in cell_gens(member.spec)) for member in members]

    def row_of(k: int) -> int:
        return k if rows is None else rows[k]

    def at(m: int, k: int) -> str:
        return members[m].at(row_of(k)) or ""

    def free(m: int, k: int) -> bool:
        value = at(m, k)
        if value == "" or flagged[m] or members[m].missed(value):
            return False
        return members[m].firmness_at(row_of(k)) == DRAWN

    def redraw(m: int, k: int, attempt: int) -> Drawn | None:
        member = members[m]
        return _unless_blank(member.redraw(row_of(k), f"uq{attempt}", KEEP_DEALT), member.missed)

    return UniqCells(at, free, lambda m, k: members[m].kept_at(row_of(k)), redraw)


def record_cells(
    fields: Sequence[RecordField], columns: Sequence[Sequence[str]], kept: Sequence[bool] | None
) -> UniqCells:
    """The cells of a record under ``uniq="true"``; ``kept`` marks the fields that belong to their
    rows."""
    may_change = [
        field.firmness == DRAWN and not field.flagged and not (kept is not None and kept[m])
        for m, field in enumerate(fields)
    ]

    def free(m: int, k: int) -> bool:
        value = columns[m][k]
        return may_change[m] and value != "" and not fields[m].missed(value)

    def redraw(m: int, k: int, attempt: int) -> Drawn | None:
        return _unless_blank(fields[m].redraw(k, f"uq{attempt}", KEEP_PICK), fields[m].missed)

    return UniqCells(lambda m, k: columns[m][k], free, lambda m, k: fields[m].kept_at(k), redraw)


def _unless_blank(cell: Drawn, missed: MissingText) -> Drawn | None:
    return None if cell.value == "" or missed(cell.value) else cell
