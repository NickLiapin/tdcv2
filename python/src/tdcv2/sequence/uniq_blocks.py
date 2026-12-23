"""Making records unique when a value may not go to every row.

``uniq.arrange`` deals whole columns afresh, so it needs every value to be as good on one row as on
another. A value that answers a column of its row (``bound_columns``) is not: rows may trade it only
when they agree on that column. So the rows are cut into blocks that agree on every column asked
about, each block is arranged on its own, and what still repeats — between two blocks, or in one too
small to arrange — trades a value nothing binds with any other row.

Both kinds of ``uniq`` come here: a config-level ``<uniq>`` group and ``uniq="true"`` on a record of
several fields.
"""

from __future__ import annotations

import math
from collections.abc import Iterable, Mapping, Sequence
from dataclasses import dataclass

from ..model.config import Field
from . import uniq
from .bound_columns import columns_read_by

#: The most values × blocks a column is spread over; past it a value hardly repeats anyway.
_DEAL_LIMIT = 4_000_000

#: Joins the cells of a record: a generated value cannot contain it.
_JOIN = "\0"


def blocks_by(
    rows: Sequence[int], subjects: Iterable[str], columns: Mapping[str, Sequence[str | None]]
) -> list[list[int]]:
    """Positions of ``rows`` that hold the same in ``subjects``, in order of first appearance.

    A row with no subject and a row with an empty one take the same case, so they share a block.
    """
    read = [columns[name] for name in subjects]
    if not read:
        return [list(range(len(rows)))]
    blocks: dict[tuple[str, ...], list[int]] = {}
    for k, row in enumerate(rows):
        blocks.setdefault(tuple(column[row] or "" for column in read), []).append(k)
    return list(blocks.values())


@dataclass(frozen=True)
class UniqBlocks:
    """Which rows may trade with which, for the columns of one group or one record."""

    #: Positions of the rows that agree on every column asked about.
    blocks: list[list[int]]
    #: Whether each column may also go to a row of another block.
    free: list[bool]

    @staticmethod
    def of_record(
        fields: Sequence[Field],
        rows: Sequence[int],
        columns: Mapping[str, Sequence[str | None]],
    ) -> UniqBlocks:
        """The blocks of a record with ``uniq="true"``: by what its own fields read above it."""
        read = [columns_read_by(f.gen, columns.__contains__) for f in fields]
        subjects = dict.fromkeys(name for names in read for name in names)
        return UniqBlocks(blocks_by(rows, subjects, columns), [not names for names in read])

    def arrange(self, columns: list[list[str]]) -> uniq.Arrangement:
        """Rearrange ``columns`` so that no record repeats, each value staying where its block
        lets it. ``distinct`` is how many different records there are, or — short of all — how many
        the values allow."""
        blocks = self.blocks
        size = len(columns[0]) if columns else 0
        counts = [uniq.value_counts(column) for column in columns]
        # One block means nothing was cut, and spreading anyway is NOT a no-op: it regroups the
        # column by value, a different order for the arrangement to work from. Many small blocks
        # are left as drawn too: a block of three rows has no share of two hundred values to be
        # fair about.
        spread = len(blocks) > 1 and len(blocks) * 8 <= max(size, 64)
        sizes = [len(block) for block in blocks]
        dealt = [
            deal(column, sizes)
            if spread and self.free[c] and len(counts[c]) * len(blocks) <= _DEAL_LIMIT
            else None
            for c, column in enumerate(columns)
        ]
        in_block: list[list[list[str]]] = []
        for b, block in enumerate(blocks):
            cells = []
            for c, column in enumerate(columns):
                spread_out = dealt[c]
                cells.append([column[k] for k in block] if spread_out is None else spread_out[b])
            in_block.append(cells)

        # Every block is measured before any of them is refused, because the number the refusal
        # carries has to describe the run the user asked for: a shape that renders 23 rows was
        # refused at 24 saying "at most 11", which is what one of its two blocks holds.
        reach = sum(
            uniq.upper_bound([uniq.value_counts(column) for column in cells]) for cells in in_block
        )
        can_trade = len(blocks) > 1 and True in self.free
        if reach < size and (not can_trade or uniq.upper_bound(counts) < size):
            return uniq.Arrangement([], reach)

        records: list[tuple[str, ...]] = [()] * size
        for block, cells in zip(blocks, in_block, strict=True):
            arranged = cells if len(block) == 1 else uniq.arrange(cells).columns
            for k, record in zip(block, zip(*arranged, strict=True), strict=True):
                records[k] = record
        distinct = _trade_free(records, self.free)
        if distinct < size:
            distinct = max(distinct, reach if reach < size else 0)
        return uniq.Arrangement(
            [[record[c] for record in records] for c in range(len(columns))], distinct
        )


def _trade_free(records: list[tuple[str, ...]], free: list[bool]) -> int:
    """Give each repeated record a value from another row, wherever that row stands, and that row
    its own — only values nothing binds, and only when both records come out new. Says how many
    different records there are in the end.

    The number of rows looked at is bounded: past it the values are spent, and the search would only
    confirm it.
    """
    size = len(records)
    held: dict[str, int] = {}

    def count(key: str, by: int) -> None:
        now = held.get(key, 0) + by
        if now == 0:
            del held[key]
        else:
            held[key] = now

    for record in records:
        count(_JOIN.join(record), 1)
    if len(held) == size:
        return size

    tries = 64 * size + 100_000
    start = 0

    def trade(i: int, c: int) -> bool:
        nonlocal tries, start
        mine = records[i]
        for step in range(size):
            if tries <= 0:
                break
            j = (start + step) % size
            theirs = records[j]
            tries -= 1
            if theirs[c] == mine[c]:
                continue
            one = (*mine[:c], theirs[c], *mine[c + 1 :])
            other = (*theirs[:c], mine[c], *theirs[c + 1 :])
            one_key, other_key = _JOIN.join(one), _JOIN.join(other)
            if one_key == other_key or one_key in held or other_key in held:
                continue
            count(_JOIN.join(mine), -1)
            count(_JOIN.join(theirs), -1)
            count(one_key, 1)
            count(other_key, 1)
            records[i], records[j] = one, other
            start = (j + 1) % size
            return True
        return False

    for i in range(size):
        if held.get(_JOIN.join(records[i]), 0) < 2:
            continue
        for c, is_free in enumerate(free):
            if is_free and trade(i, c):
                break
    return len(held)


def deal(column: list[str], block_sizes: list[int]) -> list[list[str]]:
    """Spread one column's values across the blocks before anything is arranged inside them.

    Two phases, both global. FLOORS first: value v owes block b ``floor(want*size/total)``, and
    the floors of one block can never exceed its size, because the exact shares of one block sum
    to the size itself. Then the LEFTOVER UNITS: every claim a value holds on a block — its
    fractional remainder there — goes into one list, sorted by remainder, ties by value order
    then block order, and the walk assigns a unit wherever the value still has copies to place
    and the block still has room.

    Assigning per VALUE was tried twice and starved a block both times. With equal blocks every
    remainder is a tie, and "ties to block 0" filled it before the last value arrived — [1,4]
    where a fair split is [2,3]. A room tie-break cured the ties and left the non-ties: an ODD
    count cuts blocks 13/12, every value's remainder favours the 13 (.6 against .4), block 0
    filled after four values again, and the fifth landed [1,4] — measured, the whole difference
    between "count 25 collects" and "at most 24". The global walk cannot starve anyone: it hands
    out exactly each block's deficit, and a filled block simply stops winning claims.
    """
    order: list[str] = []
    counts: dict[str, int] = {}
    for value in column:
        if value not in counts:
            order.append(value)
        counts[value] = counts.get(value, 0) + 1

    total = len(column)
    if total == 0:
        return [[] for _ in block_sizes]

    floors: list[list[int]] = []
    leftover: list[int] = []
    room = list(block_sizes)
    for value in order:
        want = counts[value]
        row: list[int] = []
        placed = 0
        for b, size in enumerate(block_sizes):
            f = math.floor(want * size / total)
            row.append(f)
            placed += f
            room[b] -= f
        floors.append(row)
        leftover.append(want - placed)

    claims: list[tuple[float, int, int]] = []
    for v, value in enumerate(order):
        want = counts[value]
        for b, size in enumerate(block_sizes):
            claims.append((-(want * size / total - floors[v][b]), v, b))
    claims.sort()
    for _neg_rem, v, b in claims:
        if leftover[v] > 0 and room[b] > 0:
            floors[v][b] += 1
            leftover[v] -= 1
            room[b] -= 1

    out: list[list[str]] = [[] for _ in block_sizes]
    for b in range(len(block_sizes)):
        for v, value in enumerate(order):
            out[b].extend([value] * floors[v][b])
    return out
