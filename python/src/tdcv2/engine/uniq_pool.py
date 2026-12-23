"""Arranging the repair pool of ``exact_uniq``: the few rows taken out of a run so that no two
records of it are the same.

The rows of one block may trade every value and are arranged by themselves. That is not enough when
the blocks are small. A line of a file linked by ``row=`` stands on a handful of rows, and a handful
of rows has no value to spare — while the column beside it, which nothing binds, may take one from
any row of the run. So a pool that cannot be settled block by block is settled a second time, wider,
by the rule of the in-memory engine: each column trades within its own class (``uniq_blocks``).
"""

from __future__ import annotations

from collections.abc import Callable, Hashable
from typing import Protocol

from ..sequence import uniq as uniq_lib
from ..sequence.uniq_blocks import RowKey, UniqBlocks

# Separates a tuple's columns. Control characters cannot appear in a generated value.
JOIN = "\x01"

# Sweeps of swap repair before the pool is judged unsolvable.
MAX_SWEEPS = 32

BlockOf = Callable[[int], Hashable]


class Membership(Protocol):
    """Anything that can answer "is this tuple taken?" — an exact set, or the disk ledger."""

    def has(self, key: str) -> bool: ...


class _TakenToo:
    """What the run already holds, and what the repair has handed out so far."""

    def __init__(self, held: Membership, placed: set[str]) -> None:
        self._held = held
        self._placed = placed

    def has(self, key: str) -> bool:
        return key in self._placed or self._held.has(key)


#: The pool's columns, its rows, the block of a row, the tuples taken outside it and the progress
#: report; back come the columns with their values moved, or ``None`` when they are not distinct.
ArrangePool = Callable[
    [list[list[str]], list[int], "BlockOf | None", Membership, object], "list[list[str]] | None"
]


def _cut(rows: list[int], block_of: BlockOf | None, each: list[RowKey | None]) -> UniqBlocks:
    return UniqBlocks.cut(rows, None if block_of is None else lambda row, _k: block_of(row), each)


def arrange_each_block(
    columns: list[list[str]],
    rows: list[int],
    block_of: BlockOf | None,
    taken: Membership,
    report,
) -> list[list[str]] | None:
    """One block at a time: values only ever move among rows that were allowed to hold them."""
    blocks = _cut(rows, block_of, []).blocks
    out = [list(column) for column in columns]
    # What the blocks before it were given is taken too: two blocks can hold the same values, and
    # arranged without a word of each other they handed out one record twice.
    placed: set[str] = set()
    used = _TakenToo(taken, placed)
    for positions in blocks:
        cells = [[column[m] for m in positions] for column in columns]
        arranged = _arrange_avoiding(cells, used, len(positions), report)
        if arranged is None:
            return None
        for at, m in enumerate(positions):
            for c, column in enumerate(arranged):
                out[c][m] = column[at]
            if len(blocks) > 1:
                placed.add(JOIN.join(column[at] for column in arranged))
    return out


def arrange_across_blocks(each: list[RowKey | None]) -> ArrangePool:
    """All blocks together, each column trading between the rows that agree on what it answers
    to."""

    def arrange(columns, rows, block_of, taken, report) -> list[list[str]] | None:
        cut = _cut(rows, block_of, each)
        start = cut.arrange(columns).columns
        if not start:
            return None
        block_at = [0] * len(rows)
        for b, positions in enumerate(cut.blocks):
            for m in positions:
                block_at[m] = b

        def may_trade(col: int, i: int, j: int) -> bool:
            class_of = cut.classes[col]
            return class_of[block_at[i]] == class_of[block_at[j]]

        return _arrange_avoiding(columns, taken, len(rows), report, start, may_trade)

    return arrange


def _arrange_avoiding(
    columns: list[list[str]],
    forbidden: Membership,
    size: int,
    report=None,
    start: list[list[str]] | None = None,
    may_trade: Callable[[int, int, int], bool] | None = None,
) -> list[list[str]] | None:
    """The pool's columns rearranged so its tuples are distinct and none is already taken.

    Each column is permuted WITHIN itself, never added to or taken from, so the pool's totals
    survive the pass. What changes is which values meet each other.

    ``start`` and ``may_trade`` are for rows of several blocks: what to start from, and which cells
    — a column and two rows — may change places.
    """
    k = len(columns)
    if size == 0 or k == 0:
        return list(columns)

    # Said BEFORE the first deal: `uniq_lib.arrange` below is itself seconds of work on a large
    # pool, and a watcher that only heard from the sweep loop would sit on a stale `uniq-sort`
    # throughout it. The phase NAME is the part that answers "what is it doing".
    if report is not None:
        report.step(size)
    arranged = uniq_lib.arrange(columns).columns if start is None else start
    rows = [[column[i] for column in arranged] for i in range(size)]

    report_every = max(1, size // 200)
    for sweep in range(MAX_SWEEPS):
        # Each sweep is another `size` units taken on, so the scale grows with the work instead
        # of the counter restarting inside the phase.
        if sweep > 0 and report is not None:
            report.step(size)
        tally: dict[str, int] = {}
        for row in rows:
            key = JOIN.join(row)
            tally[key] = tally.get(key, 0) + 1
        improved = False

        for i in range(size):
            if report is not None and i % report_every == 0:
                report.at(i)
            ri = rows[i]
            key_i = JOIN.join(ri)
            if tally.get(key_i, 0) <= 1 and not forbidden.has(key_i):
                continue
            done = False
            for col in range(k):
                if done:
                    break
                for j in range(size):
                    rj = rows[j]
                    if j == i or ri[col] == rj[col]:
                        continue
                    if may_trade is not None and not may_trade(col, i, j):
                        continue
                    ni = list(ri)
                    nj = list(rj)
                    ni[col] = rj[col]
                    nj[col] = ri[col]
                    key_j = JOIN.join(rj)
                    new_i = JOIN.join(ni)
                    new_j = JOIN.join(nj)

                    # Row i is known bad — that is why a partner is being looked for at all.
                    before = 1 + (1 if _is_bad(tally, forbidden, key_j) else 0)
                    # A swap moves two rows, so only four tallies can change. Computing the delta
                    # beats copying the whole table inside the innermost loop, which is what makes
                    # a large pool finish rather than hang.
                    bad_i = _is_bad_after(tally, forbidden, new_i, key_i, key_j, new_i, new_j)
                    bad_j = _is_bad_after(tally, forbidden, new_j, key_i, key_j, new_i, new_j)
                    after = (1 if bad_i else 0) + (1 if bad_j else 0)
                    if after < before:
                        rows[i] = ni
                        rows[j] = nj
                        tally[key_i] = tally.get(key_i, 0) - 1
                        tally[key_j] = tally.get(key_j, 0) - 1
                        tally[new_i] = tally.get(new_i, 0) + 1
                        tally[new_j] = tally.get(new_j, 0) + 1
                        improved = True
                        done = True
                        break
        if not improved:
            break

    final: dict[str, int] = {}
    for row in rows:
        key = JOIN.join(row)
        final[key] = final.get(key, 0) + 1
    for row in rows:
        if _is_bad(final, forbidden, JOIN.join(row)):
            return None

    return [[row[j] for row in rows] for j in range(k)]


def _is_bad(tally: dict[str, int], forbidden: Membership, key: str) -> bool:
    return tally.get(key, 0) > 1 or forbidden.has(key)


def _is_bad_after(tally, forbidden, key, old_i, old_j, new_i, new_j) -> bool:
    """The verdict on ``key`` as it would stand after the two rows swapped."""
    after = (
        tally.get(key, 0)
        + (1 if key == new_i else 0)
        + (1 if key == new_j else 0)
        - (1 if key == old_i else 0)
        - (1 if key == old_j else 0)
    )
    return after > 1 or forbidden.has(key)
