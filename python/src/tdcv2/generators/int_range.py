"""Whole numbers drawn from ranges — exact over the whole signed 64-bit domain.

Drawing with doubles, ``floor(u * (max + 1 - min) + min)``, skips integers above 2^53 and rounds
the sum below it: a narrow range high up (``10000000000..10000000099``) could round up onto the
number after its last.

So the offset is drawn on its own (:func:`tdcv2.prng.rand.offset`) and added to an integer.
"""

from __future__ import annotations

from ..prng import rand
from ..prng.prng import Sfc32


class SpanSet:
    """Several ranges, both ends included, drawn from as ONE set: every number is as likely."""

    __slots__ = ("_spans", "_total")

    def __init__(self, spans: list[tuple[int, int]]) -> None:
        self._spans = [(low, high - low + 1) for low, high in spans]
        self._total = sum(size for _, size in self._spans)

    def draw(self, prng: Sfc32) -> int:
        """One number of the set."""
        k = rand.offset(prng, self._total)
        for low, size in self._spans:
            if k < size:
                return low + k
            k -= size
        return 0  # an empty set is refused before anything is drawn from it
