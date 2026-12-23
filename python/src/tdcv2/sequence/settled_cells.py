"""What goes with a cell when a ``<distinct>`` draws it again or a ``<uniq>`` moves it to another
row: the elements of its list (``list_items.py``) and the date it was printed from
(``instants.py``).

Both groups are settled on the finished TEXTS, so both would leave what stands beside the text
behind. These hand it on, and only for a column that has any.
"""

from __future__ import annotations

from collections.abc import Callable, Iterable
from typing import NamedTuple

from ..generators.date_offset import Instant
from .list_items import Cell, Items, items_of_cell


class Drawn(NamedTuple):
    """One value drawn again for one row, and what is known of it beside the text."""

    value: str
    #: What joins it when it is a list; ``None`` for a single value.
    separator: str | None = None
    #: The date it was printed from; ``None`` for a text.
    instant: Instant = None


def redrawn_items(before: Items, after: Cell, redrawn_at: Callable[[int], Drawn | None]) -> Items:
    """The elements of a ``<distinct>`` member once its group settled it: a row the group left
    alone keeps its own, and a row it drew again has those of the new draw."""

    def items(row: int) -> list[str]:
        again = redrawn_at(row)
        return before(row) if again is None else items_of_cell(after(row), again.separator)

    return items


def redrawn_instants(
    before: Callable[[int], Instant], redrawn_at: Callable[[int], Drawn | None]
) -> Callable[[int], Instant]:
    """The dates of a ``<distinct>`` member once its group settled it, by the same rule."""

    def instant(row: int) -> Instant:
        again = redrawn_at(row)
        return before(row) if again is None else again.instant

    return instant


def source_of(
    before: Cell, after: Cell, moved: Callable[[], Iterable[int]]
) -> Callable[[int], int]:
    """Which row each cell of a ``<uniq>`` member came from, once its group moved them.

    ``moved`` names the rows whose cells may have changed, in row order; every other row kept its
    own. Worked out on the first read: a config that never reads what stands beside the text must
    not pay for the pairing.
    """
    found: list[dict[int, int]] = []

    def source(row: int) -> int:
        if not found:
            found.append(source_rows(before, after, moved()))
        return found[0].get(row, row)

    return source


def source_rows(before: Cell, after: Cell, rows: Iterable[int]) -> dict[int, int]:
    """Which row each moved cell came from, told by the texts alone.

    The group rearranges texts, so between ``rows`` the column holds the same ones as before. A row
    whose text did not change kept its cell. Each other row, in the order of the file, takes the
    first row, not taken yet, that lost its text. Two cells can print alike and differ in what
    stands beside them — two times of one day — and either answer is a cell that was drawn and is
    printed once, on a row that shows its text.
    """
    changed = [row for row in rows if (before(row) or "") != (after(row) or "")]
    holders: dict[str, list[int]] = {}
    for row in reversed(changed):
        holders.setdefault(before(row) or "", []).append(row)
    source: dict[int, int] = {}
    for row in changed:
        held = holders.get(after(row) or "")
        if held:
            source[row] = held.pop()
    return source
