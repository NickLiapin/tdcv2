"""What a build says about each of its cells beside the text: what joins the list the cell holds
(``list_items.py``), the date it was printed from (``instants.py``), and what each part of it was
dealt (``engine/dealt_parts.py``).

A ``<mix>`` and a ``<switch>`` hand their cells up through as many levels as the config nests them,
and the notes travel the same way. The first two belong to a cell only when ONE part made the whole
of it; the last collects every part. A note nobody asked for is not collected — its list is
``None``.
"""

from __future__ import annotations

from collections.abc import Callable, Sequence
from typing import NamedTuple

from ..generators.date_offset import Instant
from ..model.config import Gen, HeldElement
from .list_items import list_separator


class DealtPart(NamedTuple):
    """What one part of a cell was dealt: a ``<mix>`` its case, a ``<gen>`` what it made there."""

    #: The case, the length group of a number or the length of a list; ``None`` when none was dealt.
    pick: int | None
    #: What the generator printed; empty for a mix.
    text: str
    #: What its elements were dealt; worked out when asked.
    held: Callable[[], Sequence[HeldElement] | None] | None = None


class CellNotes:
    """The notes of ``count`` cells, empty until a build fills them."""

    __slots__ = ("dealt", "instants", "separators")

    def __init__(self, count: int, *, lists: bool, dates: bool, parts: bool = False) -> None:
        self.separators: list[str | None] | None = [None] * count if lists else None
        self.instants: list[Instant] | None = [None] * count if dates else None
        self.dealt: list[list[DealtPart]] | None = [[] for _ in range(count)] if parts else None

    def of_part(self, sole: bool) -> CellNotes | None:
        """The notes for one part of these cells: all of them for the ``sole`` part of the value;
        any other says only what it was dealt."""
        if sole:
            return self
        if self.dealt is None:
            return None
        notes = CellNotes(0, lists=False, dates=False)
        notes.dealt = self.dealt
        return notes

    def made(self, gen: Gen, dates: list[Instant] | None) -> None:
        """Say of every cell that ``gen`` made it, alone, from the date in ``dates``."""
        if self.separators is not None:
            self.separators[:] = [list_separator(gen)] * len(self.separators)
        if self.instants is not None and dates is not None:
            self.instants[: len(dates)] = dates


def notes_of(count: int, *, lists: bool, dates: bool, parts: bool = False) -> CellNotes | None:
    """Notes of the kinds asked for; ``None`` when none is."""
    asked = lists or dates or parts
    return CellNotes(count, lists=lists, dates=dates, parts=parts) if asked else None


def notes_like(notes: CellNotes | None, count: int) -> CellNotes | None:
    """Empty notes of the same kinds over another number of cells."""
    if notes is None:
        return None
    return CellNotes(
        count,
        lists=notes.separators is not None,
        dates=notes.instants is not None,
        parts=notes.dealt is not None,
    )


def move_note(source: CellNotes | None, i: int, to: CellNotes | None, at: int) -> None:
    """What ``source`` says of its cell ``i`` is what ``to`` says of its cell ``at``."""
    if source is None or to is None:
        return
    if to.separators is not None and source.separators is not None:
        to.separators[at] = source.separators[i]
    if to.instants is not None and source.instants is not None:
        to.instants[at] = source.instants[i]
    if to.dealt is not None and source.dealt is not None:
        to.dealt[at] += source.dealt[i]
