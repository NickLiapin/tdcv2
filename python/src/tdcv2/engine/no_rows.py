"""A run of 0 rows, as ``<before>``, ``<after>`` and ``<assert that=>`` read it.

Those are the only readers such a run has, and there is no row for them to read: every column is
blank. Without this a streaming column answered for row 1, which the run does not have, and a
column held in memory had no cell to give at all.
"""

from __future__ import annotations

from collections.abc import Callable, Iterable

# What the built-ins say of it: nothing was counted, and no row is the first.
_BUILT_INS = {"_count": "0", "_first": "false", "_last": "false", "_total": "0"}


def cells(names: Iterable[str]) -> dict[str, list[str | None]]:
    """The columns of the in-memory engine."""
    return {name: [_BUILT_INS.get(name)] for name in names}


def columns(names: Iterable[str]) -> dict[str, Callable[[int], str | None]]:
    """The columns of the streaming engine."""
    return {name: _saying(_BUILT_INS.get(name)) for name in names}


def _saying(value: str | None) -> Callable[[int], str | None]:
    return lambda row: value
