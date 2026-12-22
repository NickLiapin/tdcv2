"""Whole numbers drawn from ranges — exact over the whole signed 64-bit domain.

Drawing with doubles, ``floor(u * (max + 1 - min) + min)``, skips integers above 2^53 and rounds
the sum below it: a narrow range high up (``10000000000..10000000099``) could round up onto the
number after its last.

So the offset is drawn on its own and added to an integer. While the range holds no more than 2^53
numbers the offset is ``floor(u * size)``, which every implementation computes in one
multiplication. Beyond it the draw is taken as the integer it is — ``u`` is always ``k / 2^32`` —
and ``k * size / 2^32`` is done in integers.
"""

from __future__ import annotations

import math

from ..prng.prng import Sfc32

_TWO_32 = 2.0**32
_TWO_53 = 2**53


class SpanSet:
    """Several ranges, both ends included, drawn from as ONE set: every number is as likely."""

    __slots__ = ("_spans", "_total")

    def __init__(self, spans: list[tuple[int, int]]) -> None:
        self._spans = [(low, high - low + 1) for low, high in spans]
        self._total = sum(size for _, size in self._spans)

    def draw(self, prng: Sfc32) -> int:
        """One number of the set, from one draw."""
        u = prng.next()
        if self._total <= _TWO_53:
            k = math.floor(u * self._total)
        else:
            k = (math.floor(u * _TWO_32) * self._total) >> 32
        for low, size in self._spans:
            if k < size:
                return low + k
            k -= size
        return 0  # an empty set is refused before anything is drawn from it
