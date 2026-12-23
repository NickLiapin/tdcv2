"""The parameters of a pack address with a column in it: ``person.${{Gender}}.firstName``.

Which pack a row takes is known only when the row is, so nobody asked whether an attribute means
anything there: ``decimals="2"`` did nothing and said nothing, while on ``person.male.firstName``
it is refused. The packs such an address CAN name are known now. An attribute that none of them
takes is refused in the same words. One that some take and others do not is left alone: the rows
that name the first kind get what the config asks for.
"""

from __future__ import annotations

from collections.abc import Mapping, Sequence

from ..packs import DataPacks
from ..packs.dynamic_address import address_pieces, fits, packs_named


def params_of(
    packs: DataPacks, address: str, locale: str, builtins: Mapping[str, Sequence[str]]
) -> tuple[list[str], dict[str, int]] | None:
    """What the packs ``address`` can name take between them, and the widths they all agree on.

    ``None`` when there is no pack to ask, or one nobody can read: that says nothing about its
    parameters, and the run names the address itself.
    """
    pieces = address_pieces(address)
    named = packs_named(packs.addresses(), pieces, locale)
    if not named:
        return None
    declared = dict.fromkeys(p for name in builtins if fits(name, pieces) for p in builtins[name])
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
