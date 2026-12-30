"""``<uniq>`` around references to one pool: no two rows take the same combination of members.

A pick holds no share, so a row that repeats an earlier one may take any other members that the
``filter=`` of each reference lets through there. The picks used to trade rows, as the values of a
list do, and a row was handed a member its own filter had refused.

1. A row that repeats an earlier one draws again, a thousand times at most.
2. By then nearly everything it may have is taken. It gets the first combination that is still free,
   or the one of a row that can move on to another (an augmenting path of a bipartite matching). So
   a run is refused only when there are too few combinations for its rows.
"""

from __future__ import annotations

from collections.abc import Callable, Hashable
from dataclasses import dataclass

from .distinct_repair import DISTINCT_FUSE

#: The member each reference takes on one row; -1 where it has none.
Picks = tuple[int, ...]


@dataclass(frozen=True, slots=True)
class PickedRows:
    """The rows of a group, and what each of them may have."""

    count: int
    #: What row ``k`` draws, attempt 0 being its plain draw; None when a filter lets none through.
    draw: Callable[[int, int], Picks | None]
    #: Every combination row ``k`` may have.
    every: Callable[[int], list[Picks]]
    #: Rows of one kind may have the same combinations.
    kind: Callable[[int], Hashable]


def different_picks(rows: PickedRows) -> tuple[list[Picks], int]:
    """The picks of each row, and how many rows have a combination of their own: all of them, or as
    many as there can be."""
    settling = _Settling(rows)
    return settling.picks, rows.count - settling.repeated + settling.settle()


class _Settling:
    __slots__ = ("_full", "_holders", "_kinds", "_repeats", "_rows", "picks", "repeated")

    def __init__(self, rows: PickedRows) -> None:
        self._rows = rows
        self.picks: list[Picks] = []
        self._holders: dict[Picks, int] = {}
        self._repeats: list[int] = []
        for k in range(rows.count):
            first = rows.draw(k, 0) or ()
            self.picks.append(first)
            if self._holders.setdefault(first, k) != k:
                self._repeats.append(k)
        self.repeated = len(self._repeats)
        #: What the rows of one kind may have, and the place of the first that nobody holds. Nothing
        #: taken is ever given back, so the place only grows.
        self._kinds: dict[Hashable, tuple[list[Picks], int]] = {}
        #: The kinds that hold all they may have, as does every row they could ask to move on.
        self._full: set[Hashable] = set()

    def settle(self) -> int:
        """Give the rows that repeat something else; how many got it."""
        settled = 0
        for k in self._repeats:
            if self._rows.kind(k) in self._full:
                continue
            again = self._draw_again(k)
            if again is not None:
                self._take(k, again)
            if again is not None or self._make_room(k):
                settled += 1
        return settled

    def _take(self, k: int, taken: Picks) -> None:
        self.picks[k] = taken
        self._holders[taken] = k

    def _draw_again(self, k: int) -> Picks | None:
        for attempt in range(1, DISTINCT_FUSE + 1):
            drawn = self._rows.draw(k, attempt)
            if drawn is not None and drawn not in self._holders:
                return drawn
        return None

    def _of_kind(self, kind: Hashable, k: int) -> tuple[list[Picks], int]:
        every, at = self._kinds.get(kind) or (self._rows.every(k), 0)
        while at < len(every) and every[at] in self._holders:
            at += 1
        self._kinds[kind] = (every, at)
        return every, at

    def _make_room(self, k: int) -> bool:
        #: Which row would take a combination, were it given up.
        asked_by: dict[Picks, int] = {}
        seen: set[Hashable] = set()
        queue = [k]
        for asked in queue:
            kind = self._rows.kind(asked)
            if kind in seen or kind in self._full:
                continue
            seen.add(kind)
            every, at = self._of_kind(kind, asked)
            if at < len(every):
                self._hand_on(k, asked, every[at], asked_by)
                return True
            for one in every:
                if one not in asked_by:
                    asked_by[one] = asked
                    queue.append(self._holders[one])
        self._full |= seen
        return False

    def _hand_on(self, k: int, row: int, given: Picks, asked_by: dict[Picks, int]) -> None:
        """Each row on the way hands what it held to the one that asked for it."""
        while True:
            held = self.picks[row]
            self._take(row, given)
            if row == k:
                return
            row, given = asked_by[held], held
