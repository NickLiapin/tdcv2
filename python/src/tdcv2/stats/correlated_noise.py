"""Noise that remembers — a first-order autoregression any row of which can be computed on its own.

``noise_correlation="ρ"`` promises that a row and the row h later correlate at exactly ρ^h, for
every h and every ρ in (−1, 1), and that each row has the spread ``noise=`` names. The textbook way
is a recurrence, ``e(t) = ρ·e(t−1) + √(1−ρ²)·z(t)``, and a seekable engine cannot run one: row
900,000 would have to replay 900,000 rows. Cutting its memory off after 64 rows is not a way out —
at ρ = 0.999 the weight of the 64th row back is still 0.94, and rows 32 apart came out correlated at
0.50 instead of 0.97.

The process is Markov: given the values at two rows, everything between them is independent of
everything outside. So it is built from the ends inwards. The rows are cut into blocks of B, a power
of two so large that ρ^B is below the last bit of a double; rows a whole block apart are independent
as far as any double can tell, so each block boundary simply takes its own draw. Inside a block, the
row halfway between two known ones is ::

    e(mid) = a·(e(left) + e(right)) + s·z(mid)
    a = r/(1 + r²),   s = √((1 − r²)/(1 + r²)),   r = ρ^(half the distance)

which is the exact distribution of the middle given the ends. Halving again and again reaches any
row in log₂B steps — 16 for ρ = 0.999. Every row spends its own one draw, keyed by its own number,
so a value depends on the seed, the column, the row and ρ, and on nothing else.

Every line mirrors ``typescript/src/generators/correlated-noise.ts`` in the same order.
"""

from __future__ import annotations

import math
from collections.abc import Callable

#: ρ^B below this is nothing: half the last bit of 1.
_NO_CORRELATION = 1.1102230246251565e-16

#: The deepest halving, a block of 2^40 rows. Reached only by a ρ within 3e-11 of ±1, which is still
#: correlated with itself a trillion rows later. Such a run is one block long, so the far end is
#: drawn GIVEN the near one, and the promise holds there as well.
_DEEPEST = 40


def correlated_noise(rho: float, draw: Callable[[int], float]) -> Callable[[int], float]:
    """The correlated noise of one column, ``row → e(row)``; ``draw(row)`` is the row's own
    standard normal.

    The last path down the block is kept, so walking forward costs one draw a row however strong the
    correlation; a jump costs log₂B of them and cannot give a different number.
    """
    # r = ρ^h and 1 − r² for h = 1, 2, 4, …, by squaring. The second is carried on its own: next to
    # ρ = 1 the subtraction would have no digits left to give.
    steps: list[tuple[int, float, float]] = []
    r = rho
    gap = 1 - abs(rho)
    block = 1
    while abs(r) > _NO_CORRELATION and len(steps) < _DEEPEST:
        squared = r * r
        gap_squared = gap * (2 - gap)
        steps.append((block, r / (1 + squared), math.sqrt(gap_squared / (1 + squared))))
        r = squared
        gap = gap_squared
        block *= 2
    steps.reverse()
    if not steps:
        return draw
    # The ends of a block are independent, unless ρ is too close to 1 for one.
    ends_pull = r if abs(r) > _NO_CORRELATION else 0.0
    ends_spread = math.sqrt(gap * (2 - gap))

    start = -1
    first = 0.0
    last = 0.0
    path_row = [-1] * len(steps)
    path_value = [0.0] * len(steps)

    def noise(row: int) -> float:
        nonlocal start, first, last
        at = row - row % block
        if at != start:
            first = last if start >= 0 and at == start + block else draw(at)
            far = draw(at + block)
            last = far if ends_pull == 0 else ends_pull * first + ends_spread * far
            start = at
        if row == at:
            return first
        left = first
        right = last
        left_row = at
        for level, (half, pull, spread) in enumerate(steps):
            middle = left_row + half
            if path_row[level] != middle:
                path_value[level] = pull * (left + right) + spread * draw(middle)
                path_row[level] = middle
            value = path_value[level]
            if row == middle:
                return value
            if row < middle:
                right = value
            else:
                left = value
                left_row = middle
        return left

    return noise


def correlated_walk(rho: float, draw: Callable[[], float]) -> Callable[[], float]:
    """The same process where there is no row to key by — a generator called through the library on
    a shared stream of random numbers. Values are only ever asked for in order there, so the
    textbook recurrence serves."""
    spread = math.sqrt((1 - rho) * (1 + rho))
    before: float | None = None

    def step() -> float:
        nonlocal before
        z = draw()
        before = z if before is None else rho * before + spread * z
        return before

    return step
