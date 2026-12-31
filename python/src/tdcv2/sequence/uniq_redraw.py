"""Making records unique by drawing cells again.

A list holds shares, so a ``uniq`` may only move its values between rows. A number, a date or a
pattern holds none: any other draw is as good (``DRAWN`` in ``distinct_repair.py``). Moved
like the rest, such a column made whole groups impossible: 60 rows of ``1..40`` beside three words
have 120 records to choose from, but a number that came up four times has only three words to stand
beside, and the run was refused.

So a row whose record an earlier row holds draws its free cells again, on streams of its own, until
the record is new. No other row changes. That leaves two kinds of rows:

  - **A row with no free cell** trades its values with other rows (``uniq_blocks.py``).
  - **A row that finds nothing new in a thousand draws.** Then nearly every record there is has been
    taken, and luck will not find the few that are left. The free columns are dealt evenly over all
    the values they can have, which leaves the arrangement the most room there is.
"""

from __future__ import annotations

from collections.abc import Callable, Hashable, Mapping, Sequence
from dataclasses import dataclass
from typing import NamedTuple

from .distinct_repair import DISTINCT_FUSE
from .settled_cells import Drawn
from .uniq_blocks import UniqBlocks, record_key

#: Draws of any kind for one row, as in ``distinct_repair.py``: a blank says nothing about the
#: source.
_ATTEMPTS = 100_000


#: Is there a record like this already? Asked by ``record_key``.
TakenRecords = Callable[[str], bool]


@dataclass(frozen=True, slots=True)
class UniqCells:
    """The cells of a group or of a record, by member and by place among its rows."""

    at: Callable[[int, int], str]
    #: May this cell be drawn again?
    free: Callable[[int, int], bool]
    #: What the cell was dealt and keeps when it is drawn again: its case, a length, a word beside
    #: it.
    kept: Callable[[int, int], Hashable]
    #: The cell of a member and a place drawn again, by the attempt; ``None`` when the draw left it
    #: blank.
    redraw: Callable[[int, int, int], Drawn | None]


class Origin(NamedTuple):
    """The draw a cell comes from: the place it was made for, and the attempt, 0 for the first
    draw."""

    k: int
    attempt: int


class Redraws(NamedTuple):
    """The attempt that gave each row a new record, and the rows that got none."""

    drawn: dict[int, int]
    #: The rows that still repeat.
    left: list[int]
    #: Did a row with a free cell find no new record?
    tight: bool


def redraw_repeats(
    repeated: Sequence[int], width: int, cells: UniqCells, taken: Callable[[], TakenRecords]
) -> Redraws:
    """Draw the free cells of each ``repeated`` row again until its record is new; none may be
    ``taken``. That is asked for once, and only when some cell is free: on a long run it reads
    every record."""
    drawn: dict[int, int] = {}
    left: list[int] = []
    placed: set[str] = set()
    records: TakenRecords | None = None

    def known(key: str) -> bool:
        nonlocal records
        if key in placed:
            return True
        if records is None:
            records = taken()
        return records(key)

    tight = False
    for k in repeated:
        record = [cells.at(m, k) for m in range(width)]
        free = [] if tight else [m for m in range(width) if cells.free(m, k)]
        attempt = _first_new(k, record, free, cells, known) if free else None
        if attempt is None:
            tight = tight or bool(free)
            left.append(k)
            continue
        drawn[k] = attempt
        placed.add(record_key(record))
    return Redraws(drawn, left, tight)


def _first_new(
    k: int, record: list[str], free: list[int], cells: UniqCells, known: Callable[[str], bool]
) -> int | None:
    """The first attempt that gives the row a new record, which ``record`` then holds."""
    tried = 0
    attempt = 1
    while attempt <= _ATTEMPTS and tried < DISTINCT_FUSE:
        again = [cells.redraw(m, k, attempt) for m in free]
        if None not in again:
            for m, cell in zip(free, again, strict=True):
                record[m] = "" if cell is None else cell.value
            if not known(record_key(record)):
                return attempt
            tried += 1
        attempt += 1
    return None


def redrawn_cell_at(cells: UniqCells, m: int, drawn: Mapping[int, int], k: int) -> Drawn | None:
    """The cell of row ``k`` as it was drawn again; ``None`` for a cell that stayed."""
    attempt = drawn.get(k)
    return cells.redraw(m, k, attempt) if attempt is not None and cells.free(m, k) else None


@dataclass(frozen=True, slots=True)
class Settled:
    """What became of the records of a group."""

    #: Where the cells of a row drawn again come from, by member; ``None`` for a cell that stayed.
    drawn: dict[int, list[Origin | None]]
    #: The columns after that and, when ``moved``, after their values changed rows.
    columns: list[list[str]]
    moved: bool
    #: How many different records there are, or — short of all — how many the values allow.
    distinct: int

    def origin(self, m: int, k: int) -> Origin:
        """The draw the cell of member ``m`` at place ``k`` came from, before anything moved."""
        row = self.drawn.get(k)
        return (None if row is None else row[m]) or Origin(k, 0)


def settle_records(
    columns: Sequence[list[str]], cells: UniqCells, cut: Callable[[], UniqBlocks]
) -> Settled:
    """Make every record of ``columns`` different: draw again where that is free, move values
    elsewhere."""
    held: set[str] = set()
    repeated: list[int] = []
    for k, record in enumerate(zip(*columns, strict=True)):
        key = record_key(record)
        if key in held:
            repeated.append(k)
        else:
            held.add(key)
    size = len(columns[0]) if columns else 0
    drawn, left, tight = redraw_repeats(repeated, len(columns), cells, lambda: held.__contains__)
    settled = [list(column) for column in columns]
    origins: dict[int, list[Origin | None]] = {}
    for k, attempt in drawn.items():
        row: list[Origin | None] = [None] * len(columns)
        for m, column in enumerate(settled):
            again = redrawn_cell_at(cells, m, drawn, k)
            if again is not None:
                column[k] = again.value
                row[m] = Origin(k, attempt)
        origins[k] = row
    if not left:
        return Settled(origins, settled, False, size)
    reached = 0
    if not tight:
        arranged = cut().arrange(settled)
        if arranged.distinct == size:
            return Settled(origins, arranged.columns, True, size)
        reached = arranged.distinct
    blocks = cut()
    dealt, even = _deal_evenly(columns, cells, blocks)
    if not tight and not dealt and not drawn:
        # Not one cell is free, so this is what was arranged above.
        return Settled(origins, settled, True, reached)
    arranged = blocks.arrange(even)
    return Settled(dealt, arranged.columns, True, max(reached, arranged.distinct))


def _deal_evenly(
    columns: Sequence[list[str]], cells: UniqCells, blocks: UniqBlocks
) -> tuple[dict[int, list[Origin | None]], list[list[str]]]:
    """Every free column dealt evenly over the values it can have, among the cells that keep the
    same: a cell keeps what was drawn while its value is owed to a row, and takes a value still owed
    after."""
    drawn: dict[int, list[Origin | None]] = {}
    out = [list(column) for column in columns]
    block_at = [0] * (len(columns[0]) if columns else 0)
    for b, block in enumerate(blocks.blocks):
        for k in block:
            block_at[k] = b
    for m, column in enumerate(out):
        groups: dict[tuple[int, Hashable], list[int]] = {}
        for k in range(len(column)):
            if cells.free(m, k):
                name = (blocks.classes[m][block_at[k]], cells.kept(m, k))
                groups.setdefault(name, []).append(k)
        for rows in groups.values():
            values = _values_of(m, rows, cells)
            each, spare = divmod(len(rows), len(values))
            owed = {value: each + (n < spare) for n, value in enumerate(values)}
            waiting: list[int] = []
            for k in rows:
                if owed.get(column[k], 0) > 0:
                    owed[column[k]] -= 1
                else:
                    waiting.append(k)
            given = [value for value, due in owed.items() for _ in range(due)]
            for k, value in zip(waiting, given, strict=True):
                drawn.setdefault(k, [None] * len(columns))[m] = values[value]
                column[k] = value
    return drawn, out


def _values_of(m: int, rows: list[int], cells: UniqCells) -> dict[str, Origin]:
    """The values these cells can have, each with the draw it was first seen in, up to one for a
    row. They are drawn until nothing new has come up for eight times as many draws as there are
    values."""
    seen: dict[str, Origin] = {}
    for k in rows:
        seen.setdefault(cells.at(m, k), Origin(k, 0))
    since = 0
    n = 0
    while len(seen) < len(rows) and since < 64 + 8 * len(seen):
        k = rows[n % len(rows)]
        attempt = 1 + n // len(rows)
        again = cells.redraw(m, k, attempt)
        n += 1
        since += 1
        if again is not None and again.value not in seen:
            seen[again.value] = Origin(k, attempt)
            since = 0
    return seen
