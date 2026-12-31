"""The cumulative tables ``poisson`` and ``zipf`` are drawn through, kept between values.

A table depends on the parameters alone, and one over ten thousand ranks takes milliseconds to work
out. An engine that makes a row at a time reads the parameters again for every row, so without this
it built the whole table for each value.
"""

from __future__ import annotations

from array import array
from collections.abc import Callable, Iterable
from threading import Lock

#: How many tables are kept: a parameter that reads a column asks for a new one on many rows.
_MOST_TABLES = 64

#: How many numbers the kept tables may hold together; the largest table alone fits.
_MOST_NUMBERS = 1 << 24

#: Oldest first, which is the order a ``dict`` keeps.
_kept: dict[tuple[str, tuple[float, ...]], array[float]] = {}
_keeping = Lock()


def table_of(
    name: str, params: tuple[float, ...], build: Callable[[], Iterable[float]]
) -> array[float]:
    """The table of this distribution and these parameters, worked out the first time it is asked
    for."""
    key = (name, params)
    known = _kept.get(key)
    if known is not None:
        return known
    table = array("d", build())
    with _keeping:
        _kept[key] = table
        numbers = sum(map(len, _kept.values()))
        while len(_kept) > _MOST_TABLES or numbers > _MOST_NUMBERS:
            numbers -= len(_kept.pop(next(iter(_kept))))
    return table
