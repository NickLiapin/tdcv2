"""Which branch of a ``<switch>`` a row takes — one answer for every engine."""

from __future__ import annotations

from collections.abc import Callable

from ..model.config import Case, Switch


def branch_of(sw: Switch) -> Callable[[str], int]:
    """The entry a subject's value falls to: the first whose keys hold it, then ``<default>``,
    else -1."""
    entry_of: dict[str, int] = {}
    for k, entry in enumerate(sw.entries):
        for key in entry.keys:
            entry_of.setdefault(key, k)
    none = -1 if sw.fallback is None else len(sw.entries)
    return lambda value: entry_of.get(value, none)


def branch_bodies(sw: Switch) -> list[tuple[str, Case]]:
    """Every branch's body with the tail of its stream id, ``<default>`` being the last."""
    out = [(f"sw{k}", entry.value) for k, entry in enumerate(sw.entries)]
    if sw.fallback is not None:
        out.append(("swdef", sw.fallback))
    return out
