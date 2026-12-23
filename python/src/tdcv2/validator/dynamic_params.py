"""The parameters of a pack address with a column in it: ``person.${{Gender}}.firstName``.

Which pack a row takes is known only when the row is, so nobody asked whether an attribute means
anything there: ``decimals="2"`` did nothing and said nothing, while on ``person.male.firstName``
it is refused. The packs such an address CAN name are known now. An attribute that none of them
takes is refused in the same words. One that some take and others do not is left alone: the rows
that name the first kind get what the config asks for.
"""

from __future__ import annotations

import re
from collections.abc import Mapping, Sequence

from ..packs import DataPacks
from ..packs.data_packs import base_locale

_COLUMN = re.compile(r"\$\{\{[^}]*\}\}")


def _fits(text: str, pieces: Sequence[str]) -> bool:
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


def _packs_named(packs: DataPacks, pieces: Sequence[str], locale: str) -> list[str]:
    """Every loaded pack the address can name, as the run looks one up: whole, or behind a locale.

    Sorted, because the order packs were found in is the file system's.
    """
    base = base_locale(locale)
    prefixes = [f"{name}." for name in (locale, base) if name is not None]
    return sorted(
        address
        for address in packs.addresses()
        if _fits(address, pieces)
        or any(address.startswith(p) and _fits(address[len(p) :], pieces) for p in prefixes)
    )


def params_of(
    packs: DataPacks, address: str, locale: str, builtins: Mapping[str, Sequence[str]]
) -> tuple[list[str], dict[str, int]] | None:
    """What the packs ``address`` can name take between them, and the widths they all agree on.

    ``None`` when there is no pack to ask, or one nobody can read: that says nothing about its
    parameters, and the run names the address itself.
    """
    pieces = _COLUMN.split(address)
    named = _packs_named(packs, pieces, locale)
    if not named:
        return None
    declared = dict.fromkeys(p for name in builtins if _fits(name, pieces) for p in builtins[name])
    widths: dict[str, set[int | None]] = {}
    for pack in named:
        params = packs.parameter_names(pack, locale)
        if params is None:
            return None
        proven = packs.parameter_widths(pack, locale)
        for name in params:
            declared[name] = None
            widths.setdefault(name, set()).add(proven.get(name))
    # A width is a fact here only when every pack that takes the parameter has the same one.
    agreed = {
        name: w for name, seen in widths.items() if len(seen) == 1 and (w := next(iter(seen)))
    }
    return list(declared), agreed
