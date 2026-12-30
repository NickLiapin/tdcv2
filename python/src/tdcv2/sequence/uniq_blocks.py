"""Making records unique when a value may not go to every row.

``uniq.arrange`` deals whole columns afresh, so it needs every value to be as good on one row as on
another. A value that answers to something on its row (``bound_columns``) is not: rows may trade it
only when they give the same answer. So the rows are cut into blocks that agree on everything asked
about, and each block is arranged on its own.

What still repeats — between two blocks, or in one too small to arrange — trades one column at a
time. A column asks less than the block does: only what it answers to itself. Beside a list that is
walked down the file every block is one value of the list, while a number drawn around ``M`` may
stand on any row of the same ``M``, and a column nothing binds on any row at all. The blocks a
column may cross are its CLASS.

Both kinds of ``uniq`` come here: a config-level ``<uniq>`` group and ``uniq="true"`` on a record of
several fields.
"""

from __future__ import annotations

import math
from collections.abc import Callable, Collection, Hashable, Mapping, Sequence
from dataclasses import dataclass, replace

from ..model.config import Field, SequenceSpec
from . import uniq
from .bound_columns import RowTies, merged_ties, ties_of, ties_of_gen

#: The most values × blocks a column is spread over; past it a value hardly repeats anyway.
_DEAL_LIMIT = 4_000_000

#: Joins the cells of a record: a generated value cannot contain it.
_JOIN = "\x01"

#: A record as one text, which no two different records share.
record_key = _JOIN.join


#: What a row answers to its ties with: the row, and its place among the rows of the ``uniq``. A
#: tuple rather than a joined text, so that no answer is mistaken for the mark of another kind of
#: row.
RowKey = Callable[[int, int], Hashable]


@dataclass(frozen=True)
class RowReader:
    """The columns of a run, as an engine holds them."""

    #: Is there a column of this name?
    is_column: Callable[[str], bool]
    #: The value of a column on a row.
    value_at: Callable[[str, int], str | None]
    #: Does this ``missing_when=`` hold on the row?
    holds: Callable[[str, int], bool]


def block_key(ties: RowTies, read: RowReader, own: Sequence[RowKey] = ()) -> RowKey | None:
    """Which rows may trade: those of one key. ``None`` when there is nothing to agree on."""
    if not ties.columns and not ties.conditions and not own:
        return None

    def key(row: int, k: int) -> Hashable:
        return (
            *(read.value_at(name, row) or "" for name in ties.columns),
            *(read.holds(when, row) for when in ties.conditions),
            *(answer(row, k) for answer in own),
        )

    return key


@dataclass(frozen=True)
class GroupTies:
    """What the members of a ``<uniq>`` group answer to."""

    #: Everything the rows of one block agree on.
    all: RowTies
    #: For each member, what two rows have to agree on to trade its value.
    each: list[RowTies]
    #: The members another member reads: the blocks are cut by their values, so they keep to them.
    read: Collection[str]


def ties_of_group(
    members: Sequence[str],
    by_name: Mapping[str, SequenceSpec],
    inject: str,
    is_column: Callable[[str], bool],
) -> GroupTies:
    drawn = [
        ties_of(by_name.get(name), inject, is_column, members.__contains__) for name in members
    ]
    asked = merged_ties(drawn)
    read = {name for name in (*asked.columns, *asked.tested) if name in members}
    # A member that belongs to its row answers to itself.
    ties = [
        replace(tie, columns=tuple(dict.fromkeys((*tie.columns, name)))) if tie.own else tie
        for name, tie in zip(members, drawn, strict=True)
    ]
    whole = merged_ties(ties)
    return GroupTies(
        whole,
        [whole if name in read else tie for name, tie in zip(members, ties, strict=True)],
        read,
    )


#: Whether each member of a group has a value on a row; ``None`` for a member that has one on every
#: row.
#:
#: A blank is a value of the record, so a row where one member is blank repeats like any other. It
#: is not a value to give away: ``parent=``, ``if=`` or a ``<switch>`` left the cell empty on that
#: row and no other, so a member trades only among the rows it fills.
FilledCells = Sequence[Callable[[int], bool] | None]


def group_keys(
    ties: GroupTies, read: RowReader, filled: FilledCells
) -> tuple[RowKey | None, list[RowKey | None]]:
    """The keys of a ``<uniq>`` group: the one its blocks are cut by, and one for each member."""

    def answers(has: Callable[[int], bool] | None) -> list[RowKey]:
        return [] if has is None else [lambda row, _k: has(row)]

    own = [answers(has) for has in filled]
    whole = block_key(ties.all, read, [answer for beside in own for answer in beside])
    # A member another one reads answers to all of it, the blanks of its fellows too.
    return whole, [
        whole if tie is ties.all else block_key(tie, read, beside)
        for tie, beside in zip(ties.each, own, strict=True)
    ]


@dataclass(frozen=True)
class UniqBlocks:
    """Which rows may trade with which, for the columns of one group or one record."""

    #: Positions of the rows that agree on everything asked about, in order of first appearance.
    blocks: list[list[int]]
    #: For each column, the class of each block: a value may go to any block of the same class.
    classes: list[list[int]]
    #: Whether each column of a record belongs to its row, and is not drawn again either.
    kept: list[bool] | None = None

    @staticmethod
    def cut(rows: Sequence[int], key: RowKey | None, each: Sequence[RowKey | None]) -> UniqBlocks:
        """Cut ``rows`` by the key they all have to agree on, and say how far each column may go.
        ``each`` is one key for a column, a part of the whole one; a column without a key goes
        anywhere."""
        by_key: dict[Hashable, list[int]] = {}
        for k, row in enumerate(rows):
            by_key.setdefault("" if key is None else key(row, k), []).append(k)
        blocks = list(by_key.values())
        classes = []
        for of_column in each:
            ids: dict[Hashable, int] = {}
            classes.append(
                [
                    ids.setdefault(
                        "" if of_column is None else of_column(rows[block[0]], block[0]), len(ids)
                    )
                    for block in blocks
                ]
            )
        return UniqBlocks(blocks, classes)

    @staticmethod
    def of_record(
        fields: Sequence[Field],
        rows: Sequence[int],
        read: RowReader,
        produced: Mapping[str, Sequence[str]],
    ) -> UniqBlocks:
        """The blocks of a record with ``uniq="true"``: by what its own fields answer to above
        it."""
        ties = [ties_of_gen(f.gen, read.is_column, lambda _name: False) for f in fields]

        # The record is not among the columns yet, so a field that belongs to its row is asked here.
        def answers(name: str) -> list[RowKey]:
            return [lambda _row, k: produced[name][k]]

        own = [answers(f.name) if tie.own else [] for f, tie in zip(fields, ties, strict=True)]
        cut = UniqBlocks.cut(
            rows,
            block_key(merged_ties(ties), read, [answer for each in own for answer in each]),
            [block_key(tie, read, mine) for tie, mine in zip(ties, own, strict=True)],
        )
        return replace(cut, kept=[tie.own for tie in ties])

    def arrange(
        self, columns: list[list[str]], taken: Callable[[str], bool] | None = None
    ) -> uniq.Arrangement:
        """Rearrange ``columns`` so that no record repeats, and none is ``taken`` — asked by its
        cells joined with SOH — each value staying where its class lets it. ``distinct`` is how
        many different records there are that are not taken, or — short of all — how many the values
        allow.

        From a fair deal first. A fair share can be more than a block has a use for — beside one
        value of a walked list it is one of a kind — so a deal that does not come out is followed by
        the values where they were drawn.
        """
        size = len(columns[0]) if columns else 0
        dealt = [
            _deal_by_class(column, self.blocks, class_of)
            for column, class_of in zip(columns, self.classes, strict=True)
        ]
        fair = self._arrange_from(columns, dealt, taken)
        if fair.distinct == size or not any(part is not None for one in dealt for part in one):
            return fair
        drawn = self._arrange_from(columns, [[None] * len(self.blocks) for _ in columns], taken)
        return drawn if drawn.distinct > fair.distinct else fair

    def _arrange_from(
        self,
        columns: list[list[str]],
        dealt: list[list[list[str] | None]],
        taken: Callable[[str], bool] | None,
    ) -> uniq.Arrangement:
        """``arrange`` from one start: ``dealt`` holds the values of a column for a block, if
        any."""
        blocks = self.blocks
        size = len(columns[0]) if columns else 0
        in_block: list[list[list[str]]] = []
        for b, block in enumerate(blocks):
            cells = []
            for column, spread_out in zip(columns, dealt, strict=True):
                part = spread_out[b]
                cells.append([column[k] for k in block] if part is None else part)
            in_block.append(cells)

        # Every block is measured before any of them is refused, because the number the refusal
        # carries has to describe the run the user asked for: a shape that renders 23 rows was
        # refused at 24 saying "at most 11", which is what one of its two blocks holds.
        reach = sum(
            uniq.upper_bound([uniq.value_counts(column) for column in cells]) for cells in in_block
        )
        crosses = [len(set(class_of)) < len(blocks) for class_of in self.classes]
        if reach < size and (
            True not in crosses
            or uniq.upper_bound([uniq.value_counts(column) for column in columns]) < size
        ):
            return uniq.Arrangement([], reach)

        records: list[tuple[str, ...]] = [()] * size
        for block, cells in zip(blocks, in_block, strict=True):
            arranged = cells if len(block) == 1 else uniq.arrange(cells).columns
            for k, record in zip(block, zip(*arranged, strict=True), strict=True):
                records[k] = record
        # The columns that may leave their block first: they have the most rows to choose from.
        order = sorted(range(len(columns)), key=lambda c: not crosses[c])
        distinct = self._trade_repeats(records, order, taken)
        if distinct < size:
            distinct = max(distinct, reach if reach < size else 0)
        return uniq.Arrangement(
            [[record[c] for record in records] for c in range(len(columns))], distinct
        )

    def _trade_repeats(
        self,
        records: list[tuple[str, ...]],
        order: Sequence[int],
        taken: Callable[[str], bool] | None,
    ) -> int:
        """Give each repeated or taken record a value from another row of the column's class, and
        that row its own — only when both records come out new. ``order`` is the columns, the first
        to be tried first. Says how many different records that are not taken there are in the end.

        The number of rows looked at is bounded: past it the values are spent, and the search would
        only confirm it.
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
            count(record_key(record), 1)

        def is_taken(key: str) -> bool:
            return taken is not None and taken(key)

        def free() -> int:
            return len(held) if taken is None else sum(1 for key in held if not taken(key))

        if free() == size:
            return size

        block_at = [0] * size
        for b, block in enumerate(self.blocks):
            for k in block:
                block_at[k] = b
        # The rows of every class of every column, and where the last search among them stopped.
        mates: list[dict[int, list[int]]] = []
        for class_of in self.classes:
            by_class: dict[int, list[int]] = {}
            for k in range(size):
                by_class.setdefault(class_of[block_at[k]], []).append(k)
            mates.append(by_class)
        start: dict[tuple[int, int], int] = {}
        tries = 64 * size + 100_000

        def trade(i: int, c: int) -> bool:
            nonlocal tries
            mate = self.classes[c][block_at[i]]
            among = mates[c][mate]
            first = start.get((c, mate), 0)
            mine = records[i]
            for step in range(len(among)):
                if tries <= 0:
                    break
                at = (first + step) % len(among)
                j = among[at]
                theirs = records[j]
                tries -= 1
                if theirs[c] == mine[c]:
                    continue
                one = (*mine[:c], theirs[c], *mine[c + 1 :])
                other = (*theirs[:c], mine[c], *theirs[c + 1 :])
                one_key, other_key = record_key(one), record_key(other)
                if one_key == other_key or one_key in held or other_key in held:
                    continue
                if is_taken(one_key) or is_taken(other_key):
                    continue
                count(record_key(mine), -1)
                count(record_key(theirs), -1)
                count(one_key, 1)
                count(other_key, 1)
                records[i], records[j] = one, other
                start[(c, mate)] = (at + 1) % len(among)
                return True
            return False

        for i in range(size):
            key = record_key(records[i])
            if held.get(key, 0) < 2 and not is_taken(key):
                continue
            for c in order:
                if trade(i, c):
                    break
        return free()


def _deal_by_class(
    column: list[str], blocks: list[list[int]], class_of: Sequence[int]
) -> list[list[str] | None]:
    """The values of one column for each block, spread fairly over the blocks of each class;
    ``None`` where a block keeps what was drawn on it.

    One block means nothing was cut, and spreading anyway is NOT a no-op: it regroups the column by
    value, a different order for the arrangement to work from. Many small blocks are left as drawn
    too: a block of three rows has no share of two hundred values to be fair about.
    """
    out: list[list[str] | None] = [None] * len(blocks)
    held: dict[int, list[int]] = {}
    for b, mate in enumerate(class_of):
        held.setdefault(mate, []).append(b)
    for members in held.values():
        rows = sorted(k for b in members for k in blocks[b])
        if len(members) < 2 or len(members) * 8 > max(len(rows), 64):
            continue
        values = [column[k] for k in rows]
        if len(set(values)) * len(members) > _DEAL_LIMIT:
            continue
        for b, part in zip(members, deal(values, [len(blocks[b]) for b in members]), strict=True):
            out[b] = part
    return out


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
    # Walked again while anything is left: a claim takes one unit at a time, and with many blocks a
    # value can be owed several and find every block but one full. What was left over used to be
    # dropped, and the rows it belonged to came out empty.
    while any(leftover):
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
