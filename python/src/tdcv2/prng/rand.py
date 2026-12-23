"""Drawing from a generator: an integer, an element, a shuffle.

Small on purpose, and shared rather than reimplemented per generator: the ORDER in which draws
are taken is part of the output. A second copy of "pick an element" that consumed a different
number of draws would silently shift every value after it.
"""

from __future__ import annotations

import math
from collections.abc import Iterable
from typing import TypeVar

from .prng import Sfc32

T = TypeVar("T")


def next_int(prng: Sfc32, minimum: int, maximum: int) -> int:
    """An integer in ``[minimum, maximum)``. The caller guarantees the range is non-empty."""
    return math.floor(prng.next() * (maximum - minimum) + minimum)


# How many values one draw can take: it is ``k / 2^32``.
_ONE_DRAW = 2**32


def draws_needed(size: int) -> int:
    """How many draws name every offset below ``size``: one for each 32 bits it takes."""
    return max(1, ((size - 1).bit_length() + 31) // 32)


def offset_of(size: int, draws: Iterable[int]) -> int:
    """The offset below ``size`` that several draws name together, each given as its ``k``.

    They are read as one integer and the first is the high end: it says about where in the range,
    the rest say exactly.
    """
    k = bits = 0
    for draw in draws:
        k = (k << 32) | draw
        bits += 32
    return (k * size) >> bits


def offset(prng: Sfc32, size: int) -> int:
    """An offset in ``[0, size)``, every one of them possible however large the size.

    One draw while it can name them all, and one more for every further 32 bits. A single draw over
    more than 2^32 numbers reached 2^32 of them and no more, evenly spaced: a number from
    ``1..9223372036854775807`` was even on every row.

    The caller's generator belongs to one value -- it is keyed by the column and the row -- so the
    extra draw moves nothing else.
    """
    if size <= _ONE_DRAW:
        return math.floor(prng.next() * size)
    return offset_of(size, [int(prng.next() * _ONE_DRAW) for _ in range(draws_needed(size))])


def pick(prng: Sfc32, items: list[T]) -> T:
    """A uniformly chosen element of a non-empty list."""
    return items[math.floor(prng.next() * len(items))]


def shuffle(prng: Sfc32, items: list[T]) -> list[T]:
    """Fisher-Yates, returning a new list and leaving the input untouched."""
    out = list(items)
    for i in range(len(out) - 1, 0, -1):
        j = math.floor(prng.next() * (i + 1))
        out[i], out[j] = out[j], out[i]
    return out
