"""What a config-level ``<distinct>`` and a ``<uniq>`` need to know of a member to draw its cell
again.

Every engine and both kinds of group ask the same questions — may this cell be drawn again, on
which stream, held to which case — so they are answered here, once.
"""

from __future__ import annotations

from collections.abc import Callable, Mapping, Sequence
from dataclasses import dataclass
from typing import TYPE_CHECKING

from ..generators.date_offset import Instant
from ..model.config import Gen, SequenceSpec
from ..sequence import instants, list_items
from ..sequence.composed import is_scalar_spec
from ..sequence.distinct_repair import MissingText, cell_gens, missing_text_of
from ..sequence.settled_cells import Drawn
from ..sequence.uniq_redraw import UniqCells
from . import distinct_shares, memory

if TYPE_CHECKING:  # pragma: no cover - typing only
    from .memory import _Run

#: The case, or the length group, a row was dealt.
Picks = Callable[[int], "int | None"]


@dataclass(frozen=True, slots=True)
class GroupMember:
    """One member of a group: its column, and how a cell of it is drawn again."""

    name: str
    spec: SequenceSpec
    #: The column as it stood before the group; ``None`` on a row without a value.
    at: Callable[[int], str | None]
    #: Is this text what ``missing=`` leaves in its cell?
    missed: MissingText
    pick_at: Picks
    firmness_at: Callable[[int], int]
    #: May a ``<uniq>`` draw this cell again?
    free_at: Callable[[int], bool]
    #: The cell of a row drawn again, on the stream the tag names. The last argument holds it to
    #: what the row was dealt, so that the redraw moves no share.
    redraw: Callable[[int, str, bool], Drawn]


@dataclass(frozen=True, slots=True)
class Drawing:
    """How a cell of a column is drawn again."""

    run: _Run
    #: The run of one row alone, off the stream of this name.
    one_row: Callable[[int, str], _Run]


def group_members(
    group: Sequence[str],
    by_name: Mapping[str | None, SequenceSpec],
    column_of: Callable[[str], Callable[[int], str | None] | None],
    drawing: Drawing,
    picks_of_member: Callable[[SequenceSpec], Picks],
) -> list[GroupMember]:
    """The members of ``group`` that have a column, in the order of the config. ``column_of`` finds
    the columns a redraw reads, the members' own among them."""
    fellows = [by_name[name] for name in group if name in by_name]
    read = distinct_shares.read_by_fellows(fellows, drawing.run.config.inject)
    members = []
    for name in group:
        spec, column = by_name.get(name), column_of(name)
        if spec is not None and column is not None and is_scalar_spec(spec):
            picks = picks_of_member(spec)
            members.append(_member(name, spec, column, name in read, column_of, drawing, picks))
    return members


def _member(
    name: str,
    spec: SequenceSpec,
    column: Callable[[int], str | None],
    read: bool,
    column_of: Callable[[str], Callable[[int], str | None] | None],
    drawing: Drawing,
    picks: Picks,
) -> GroupMember:
    firmness = distinct_shares.firmness_of(spec, read, drawing.run)
    free = distinct_shares.free_to_redraw(spec, read, drawing.run)

    def pick_at(row: int) -> int | None:
        return None if column(row) is None else picks(row)

    def choice_at(row: int) -> distinct_shares.RowChoice:
        def subject(other: str) -> str:
            at = column_of(other)
            return (None if at is None else at(row)) or ""

        return distinct_shares.RowChoice(pick_at(row), subject)

    def redraw(row: int, tag: str, keep: bool) -> Drawn:
        one_row = drawing.one_row(row, f"{name}#{tag}")
        return memory.one_scalar(spec, one_row, pick_at(row) if keep else None)

    missed = missing_text_of(cell_gens(spec))
    return GroupMember(
        name,
        spec,
        column,
        missed,
        pick_at,
        lambda row: firmness(choice_at(row)),
        lambda row: free(choice_at(row)),
        redraw,
    )


@dataclass(frozen=True, slots=True)
class RecordField:
    """One field of a record, on the rows the record has: how a cell of it is drawn again."""

    name: str
    missed: MissingText
    firmness: int
    #: May a ``uniq="true"`` draw its cells again?
    free: bool
    #: By the place among the record's rows, as in ``GroupMember``.
    pick_at: Picks
    redraw: Callable[[int, str, bool], Drawn]
    flagged: bool


def record_field(
    record: str | None, name: str, gen: Gen, rows: Sequence[int], drawing: Drawing
) -> RecordField:
    field_id = f"{record}.{name}"
    pick = distinct_shares.pick_deck_of_gen(gen, field_id)
    pick_at = distinct_shares.picks_of(pick, len(rows), drawing.run)

    def redraw(k: int, tag: str, keep: bool) -> Drawn:
        kept = distinct_shares.keeping_pick(gen, pick_at(k) if keep else None)
        made: list[Instant] = []
        value = memory.one_value(kept, drawing.one_row(rows[k], f"{field_id}#{tag}"), None, made)
        return Drawn(value, list_items.list_separator(gen), instants.only(made))

    return RecordField(
        name,
        missing_text_of([gen]),
        distinct_shares.firmness_of_gen(gen, drawing.run),
        distinct_shares.free_gen(gen, drawing.run) is True,
        pick_at,
        redraw,
        _has_flag(gen),
    )


def _has_flag(gen: Gen) -> bool:
    """A cell with a flag column beside it stays: the flag says whether THIS draw was an
    anomaly."""
    return bool((gen.attrs.get("anomaly_flag") or "").strip())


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
        return members[m].free_at(row_of(k))

    def redraw(m: int, k: int, attempt: int) -> Drawn | None:
        member = members[m]
        return _unless_blank(member.redraw(row_of(k), f"uq{attempt}", True), member.missed)

    return UniqCells(at, free, lambda m, k: members[m].pick_at(row_of(k)), redraw)


def record_cells(
    fields: Sequence[RecordField], columns: Sequence[Sequence[str]], kept: Sequence[bool] | None
) -> UniqCells:
    """The cells of a record under ``uniq="true"``; ``kept`` marks the fields that belong to their
    rows."""
    may_change = [
        field.free and not field.flagged and not (kept is not None and kept[m])
        for m, field in enumerate(fields)
    ]

    def free(m: int, k: int) -> bool:
        value = columns[m][k]
        return may_change[m] and value != "" and not fields[m].missed(value)

    def redraw(m: int, k: int, attempt: int) -> Drawn | None:
        return _unless_blank(fields[m].redraw(k, f"uq{attempt}", True), fields[m].missed)

    return UniqCells(lambda m, k: columns[m][k], free, lambda m, k: fields[m].pick_at(k), redraw)


def _unless_blank(cell: Drawn, missed: MissingText) -> Drawn | None:
    return None if cell.value == "" or missed(cell.value) else cell
