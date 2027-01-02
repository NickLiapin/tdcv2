"""Which packs an address with a column in it — ``person.${{Gender}}.firstName`` — CAN name.

The pack a row takes is known only when the row is. Some questions come before the first row: does
any of them take this parameter, and can any of them not be built a row at a time?
"""

from __future__ import annotations

from collections.abc import Iterable, Sequence
from typing import TYPE_CHECKING

from ..lib.references import references_in
from .data_packs import locale_steps

if TYPE_CHECKING:  # pragma: no cover - typing only
    from ..model.config import Gen


def is_dynamic_template(gen: Gen) -> bool:
    """A ``<gen type="template">`` whose address a column completes."""
    return gen.type == "template" and "${{" in gen.attrs.get("value", "")


def address_pieces(address: str) -> list[str]:
    """The text around the columns of the address."""
    pieces = []
    at = 0
    for _, start, end in references_in(address):
        pieces.append(address[at:start])
        at = end
    return [*pieces, address[at:]]


def fits(text: str, pieces: Sequence[str]) -> bool:
    """Whether ``text`` is the address with something, or nothing, written where each column is."""
    first, *middle, last = pieces
    if not text.startswith(first):
        return False
    at = len(first)
    for piece in middle:
        hit = text.find(piece, at)
        if hit < 0:
            return False
        at = hit + len(piece)
    return len(text) - len(last) >= at and text.endswith(last)


def packs_named(addresses: Iterable[str], pieces: Sequence[str], locale: str) -> list[str]:
    """Every loaded pack the address can name, as the run looks one up: whole, or behind a locale.

    Sorted, because the order packs were found in is the file system's.
    """
    prefixes = [f"{step}." for step in locale_steps(locale)]
    return sorted(
        address
        for address in addresses
        if fits(address, pieces)
        or any(address.startswith(p) and fits(address[len(p) :], pieces) for p in prefixes)
    )
