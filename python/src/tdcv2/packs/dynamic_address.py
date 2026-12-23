"""Which packs an address with a column in it — ``person.${{Gender}}.firstName`` — CAN name.

The pack a row takes is known only when the row is. Some questions come before the first row: does
any of them take this parameter, and can any of them not be built a row at a time?
"""

from __future__ import annotations

import re
from collections.abc import Iterable, Sequence
from typing import TYPE_CHECKING

from .data_packs import base_locale

if TYPE_CHECKING:  # pragma: no cover - typing only
    from ..model.config import Gen

_COLUMN = re.compile(r"\$\{\{[^}]*\}\}")


def is_dynamic_template(gen: Gen) -> bool:
    """A ``<gen type="template">`` whose address a column completes."""
    return gen.type == "template" and "${{" in gen.attrs.get("value", "")


def address_pieces(address: str) -> list[str]:
    """The text around the columns of the address."""
    return _COLUMN.split(address)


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
    prefixes = [f"{name}." for name in (locale, base_locale(locale)) if name is not None]
    return sorted(
        address
        for address in addresses
        if fits(address, pieces)
        or any(address.startswith(p) and fits(address[len(p) :], pieces) for p in prefixes)
    )
