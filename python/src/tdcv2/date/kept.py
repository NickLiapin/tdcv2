"""The date behind a cell, in one number: the instant that was drawn, and how much of it the cell
prints.

A column that another one measures from keeps this beside its text. Most readers want the instant.
A ``per="Day"`` pool wants what the cell prints and nothing it does not, and only the generator
that made the cell knows its format: a template, a branch and a pool's member each have one of
their own, so the answer travels with the date.
"""

from __future__ import annotations

from ..lib.text import trim
from .formatter import keep_parts, printed_parts
from .plain import PlainDateTime, from_epoch_millis, to_epoch_millis

#: ``printed_parts`` answers 0 to 7.
_PARTS = 8


def parts_of(fmt: str | None) -> int:
    """How much of a date a cell with this ``format=`` prints; without one it is ``L``."""
    return printed_parts(trim(fmt or "") or "L")


def keep_date(value: PlainDateTime, parts: int) -> int:
    """What a cell keeps of ``value`` when it prints the first ``parts`` parts of it."""
    return to_epoch_millis(value) * _PARTS + parts


def drawn_date(kept: int) -> PlainDateTime:
    """The date that was drawn, whole."""
    return from_epoch_millis(kept // _PARTS)


def as_printed(kept: int) -> int | None:
    """The same cell keeping only what it prints: midnight for ``YYYY-MM-DD``, the first of the
    month for ``YYYY-MM``. ``None`` when what it prints names no one date, as ``DD.MM`` does not."""
    parts = kept % _PARTS
    return None if parts == 0 else keep_date(keep_parts(drawn_date(kept), parts), parts)
