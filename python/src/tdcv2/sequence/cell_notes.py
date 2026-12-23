"""What a build says about each of its cells beside the text: what joins the list the cell holds
(``list_items.py``) and the date it was printed from (``instants.py``).

A ``<mix>`` and a ``<switch>`` hand their cells up through as many levels as the config nests them,
and both notes travel the same way: a note belongs to a cell only when ONE part made the whole of
it. A note nobody asked for is not collected — its list is ``None``.
"""

from __future__ import annotations

from ..generators.date_offset import Instant
from ..model.config import Gen
from .list_items import list_separator


class CellNotes:
    """The notes of ``count`` cells, empty until a build fills them."""

    __slots__ = ("instants", "separators")

    def __init__(self, count: int, *, lists: bool, dates: bool) -> None:
        self.separators: list[str | None] | None = [None] * count if lists else None
        self.instants: list[Instant] | None = [None] * count if dates else None

    def made(self, gen: Gen, dates: list[Instant] | None) -> None:
        """Say of every cell that ``gen`` made it, alone, from the date in ``dates``."""
        if self.separators is not None:
            self.separators[:] = [list_separator(gen)] * len(self.separators)
        if self.instants is not None and dates is not None:
            self.instants[: len(dates)] = dates


def notes_of(count: int, *, lists: bool, dates: bool) -> CellNotes | None:
    """Notes of the kinds asked for; ``None`` when neither is."""
    return CellNotes(count, lists=lists, dates=dates) if lists or dates else None


def notes_like(notes: CellNotes | None, count: int) -> CellNotes | None:
    """Empty notes of the same kinds over another number of cells."""
    if notes is None:
        return None
    return CellNotes(count, lists=notes.separators is not None, dates=notes.instants is not None)


def move_note(source: CellNotes | None, i: int, to: CellNotes | None, at: int) -> None:
    """What ``source`` says of its cell ``i`` is what ``to`` says of its cell ``at``."""
    if source is None or to is None:
        return
    if to.separators is not None and source.separators is not None:
        to.separators[at] = source.separators[i]
    if to.instants is not None and source.instants is not None:
        to.instants[at] = source.instants[i]
