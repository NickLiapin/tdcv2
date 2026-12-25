"""The order a window is dealt in: even from its first row, not only at its end.

**Why a plain shuffle is not enough.** A window of 100 cards shuffled as a whole holds 50/30/20
exactly at row 100 and nowhere before it. Its first twenty rows are twenty cards drawn blind:
10/6/4 came out for one seed in twenty, and the worst seeds were nine rows off. A file of twenty
rows IS those first twenty rows.

So the cards, which lie sorted by value, are cut into tenths, and every ten rows take one card
from each. A value that owns three tenths of the cards then gets three rows of every ten. Each
tenth is cut into tenths again, and those once more; the tenths of a tenth are taken from its two
halves in turn. Hence every 10 rows hold one card of each tenth (shares in 10% are exact), every
20 rows one of each half of a tenth (shares in 5%), every 100 one of each hundredth (shares in
1%), every 1,000 one of each thousandth.

What is left after three cuts, or sooner when there are fewer than ten cards, is walked by one step
close to the golden section of its size: however many of those cards are out, they lie evenly over
it. In a long window two or three more levels of tenths would do the same at twice the price.

Any other share ends inside a tenth, a hundredth and so on, and can miss by the card or two dealt
from there. Within ten rows the order is a shuffle, so nothing shows a pattern. What the window
holds in full does not change: this is still a bijection of its cards.

**When the cards do not divide.** With ``n = 10·F + T`` cards, ``T`` of the tenths are one card
longer. The first ``10·F`` rows take ``F`` cards from every tenth, and the last ``T`` rows take
the odd ones. Which cards are odd would then be fixed by arithmetic, and those cards would never
come early, so the whole circle of cards is turned by a keyed step — once, at the first level that
does not divide: under a turned circle no card has a fixed place at any level below.

All of it is integer arithmetic on 32-bit keys, pinned in ``deck-vectors.json``.
"""

from __future__ import annotations

import math
from dataclasses import dataclass
from functools import lru_cache

from ..prng.prng import MASK

# Set apart the draws that one key serves.
_TENTH = 0x5BD1E995
_TURN = 0x27D4EB2F
_ODD = 0x165667B1

#: How many times the cards are cut into tenths.
_LEVELS = 3

#: The steps at most ten cards are walked by, by their number. None is written for four and six:
#: every step that visits them all goes from a card to its neighbour, so they are shuffled.
_FEW_STEPS = (0, 1, 1, 1, 0, 3, 0, 4, 5, 5, 7)

#: Rows worked out together when single rows are asked for one after another: they share their keys.
_BLOCK = 1000

#: Fewer places than this are dealt one by one.
_FEW = 6


@dataclass(frozen=True, slots=True)
class EvenDeal:
    """The fixed part of an even deal: how many cards, and how a thousandth of them is walked."""

    #: Cards in the window.
    n: int
    #: The smaller of the two sizes a thousandth may have; the other is one card more.
    least: int
    #: The step each of the two sizes is walked by.
    steps: tuple[int, int]


@lru_cache(maxsize=1024)
def even_deal(n: int) -> EvenDeal:
    """Even deals of a window of ``n`` cards, ``n <= 2^30``."""
    least = n // 1000
    return EvenDeal(n, least, (_golden_step(least), _golden_step(least + 1)))


def _golden_step(m: int) -> int:
    """The first number from the golden section of ``m`` up that shares no divisor with ``m``."""
    if m <= 10:
        return 1  # _FEW_STEPS has theirs
    step = m * 618034 // 1000000
    while math.gcd(m, step) != 1:
        step += 1
    return step


def window_key(key: int, w: int) -> int:
    """The key window ``w`` is dealt with.

    A 32-bit avalanche of the deck's key and the window number, so consecutive windows are
    shuffled independently. ``w + 1`` is taken modulo 2^32, as JavaScript's ``Math.imul`` takes
    it, and every product is masked back to 32 bits for the same reason.
    """
    h = (key & MASK) ^ (((w + 1) & MASK) * 0x9E3779B1 & MASK)
    h = (h ^ (h >> 16)) * 0x85EBCA6B & MASK
    h = (h ^ (h >> 13)) * 0xC2B2AE35 & MASK
    return h ^ (h >> 16)


def _stir(k: int) -> list[int]:
    """One pass over ten places seen as two halves of five: swap, turn each half, swap."""
    halves: list[list[int]] = []
    for half in (0, 1):
        step = 1 + ((k >> (5 + 2 * half)) & 3)
        place = (k >> (9 + 9 * half)) & 511
        turned: list[int] = []
        for _ in range(5):
            place %= 5
            turned.append(5 * (half ^ ((k >> (27 + place)) & 1)) + place)
            place += step
        halves.append(turned)
    swaps = [(k >> place) & 1 for place in range(5)]
    first = [halves[swap][place] for place, swap in enumerate(swaps)]
    return first + [halves[1 - swap][place] for place, swap in enumerate(swaps)]


def _shuffle_ten(key: int) -> list[int]:
    """A shuffle of ``0 … 9``, the ten places at once.

    The Feistel walk of ``permute`` is not used here: on a domain this small it favours some
    orders, and it costs ten times as much.
    """
    again = _stir((key ^ (key >> 15)) * 0x2C1B3C6D & MASK)
    return [again[(3 * x + 1) % 10] for x in _stir(key)]


def _shuffle_few(n: int, key: int) -> list[int]:
    """A shuffle of ``0 … n-1``, for ``n <= 10``, all the places at once."""
    if n <= 1:
        return [0]
    ten = _shuffle_ten(key)
    out: list[int] = []
    for x in ten[:n]:
        while x >= n:
            x = ten[x]
        out.append(x)
    return out


def _alternate(key: int) -> list[int]:
    """The order in which a tenth gives out its own tenths, the ten places at once.

    Every two in a row come from different halves, and each half is walked in steps of two or
    three, so that no stretch of it waits long.
    """
    low = key & 4095
    high = (key >> 12) & 4095
    low_step = 2 + ((key >> 24) & 1)
    high_step = 2 + ((key >> 30) & 1)
    out: list[int] = []
    for pair in range(5):
        lower = low % 5
        upper = 5 + high % 5
        out += (upper, lower) if (key >> (25 + pair)) & 1 else (lower, upper)
        low += low_step
        high += high_step
    return out


def _longer_tenth(t: int, odd: int) -> int:
    """Of the tenths that are one card longer, ``odd`` out of ten, the ``t``-th."""
    return -(-(t + 1) * 10 // odd) - 1


def _slot(o: int, n: int, key: int, level: int, turned: bool, deal: EvenDeal) -> int:
    """The card that place ``o`` is dealt of the ``n`` cards still in question at ``level``."""
    base = circle = start = turn = 0
    while level < _LEVELS and n >= 10:
        each = n // 10
        odd = n - 10 * each
        times = min(o // 10, each)
        at = o - 10 * times
        if times == each:
            j = _longer_tenth(_shuffle_few(odd, key ^ _ODD)[at], odd)
        elif level == 0:
            j = _shuffle_ten(window_key(key, times))[at]
        else:
            order = window_key(key, times)
            pair = at >> 1
            upper = (at & 1) ^ ((order >> (25 + pair)) & 1)
            if upper:
                j = 5 + (((order >> 12) & 4095) + (2 + ((order >> 30) & 1)) * pair) % 5
            else:
                j = ((order & 4095) + (2 + ((order >> 24) & 1)) * pair) % 5
        if odd and not turned:
            turned = True
            circle, start = n, base
            turn = window_key(key ^ _TURN, 0) % n
        before = j * odd // 10
        base += j * each + before
        o = times
        n = each + (j + 1) * odd // 10 - before
        key = window_key(key ^ _TENTH, j)
        level += 1
    step = _FEW_STEPS[n] if n <= 10 else deal.steps[n - deal.least]
    if n == 1:
        card = base
    elif step == 0:
        card = base + _shuffle_few(n, key)[o]
    else:
        inside = (key % n + o * step) % n
        card = base + (n - 1 - inside if key >> 31 else inside)
    return start + (card - start + turn) % circle if circle else card


def _run(
    first: int, stop: int, n: int, key: int, level: int, turned: bool, deal: EvenDeal
) -> list[int]:
    """``_slot`` for the places ``[first, stop)``: ten of them share one key, and so does a tenth.

    A few places are dealt one by one. Whole tens would be worked out for them at every level, ten
    times as many as at the level above.
    """
    if stop - first < _FEW:
        return [_slot(o, n, key, level, turned, deal) for o in range(first, stop)]
    if n < 10 or level == _LEVELS:
        step = _FEW_STEPS[n] if n <= 10 else deal.steps[n - deal.least]
        if step == 0:
            return _shuffle_few(n, key)[first:stop]
        origin = key % n
        if key >> 31:
            return [n - 1 - (origin + o * step) % n for o in range(first, stop)]
        return [(origin + o * step) % n for o in range(first, stop)]
    each, odd = divmod(n, 10)
    begin = first // 10
    end = min((stop + 9) // 10, each)
    out: list[int] = []
    if begin < end:
        order = _shuffle_ten if level == 0 else _alternate
        orders = [order(window_key(key, times)) for times in range(begin, end)]
        if n == 10:
            out = orders[0]
        else:
            tenths: list[list[int]] = []
            for j in range(10):
                before = j * odd // 10
                size = each + (j + 1) * odd // 10 - before
                base = j * each + before
                inside = _run(
                    begin,
                    end,
                    size,
                    window_key(key ^ _TENTH, j),
                    level + 1,
                    turned or odd > 0,
                    deal,
                )
                tenths.append([base + card for card in inside])
            out = [tenths[j][i] for i, ten in enumerate(orders) for j in ten]
        if odd and not turned:
            turn = window_key(key ^ _TURN, 0) % n
            out = [(card + turn) % n for card in out]
        out = out[first - 10 * begin : stop - 10 * begin]
    # The last rows of the window take the odd cards, at most nine of them.
    out += [_slot(o, n, key, level, turned, deal) for o in range(max(first, 10 * each), stop)]
    return out


def even_slot(o: int, deal: EvenDeal, key: int) -> int:
    """The card position ``o`` of a window is dealt, under the window's key."""
    return _slot(o, deal.n, key & MASK, 0, False, deal)


def even_run(start: int, stop: int, deal: EvenDeal, key: int) -> list[int]:
    """The cards of positions ``[start, stop)`` — ``even_slot`` for a run of rows of one window."""
    return _run(start, stop, deal.n, key & MASK, 0, False, deal)


# Blocks of rows already asked for: None after the first question, the whole block from the second
# on. A deck that is read at one row only — a pack body built for a single row — never pays for
# the other rows of its block.
_BLOCKS: dict[tuple[int, int, int], list[int] | None] = {}
_BLOCKS_LIMIT = 512


def even_slot_at(idx: int, deal: EvenDeal, key: int) -> int:
    """The card row ``idx`` is dealt from windows of ``deal.n`` cards, each under its own key."""
    n = deal.n
    w, o = divmod(idx, n)
    block, at = divmod(o, _BLOCK)
    asked = (idx - at, n, key)
    slots = _BLOCKS.get(asked)
    if slots is not None:
        return slots[at]
    window = window_key(key, w)
    if asked not in _BLOCKS:
        if len(_BLOCKS) >= _BLOCKS_LIMIT:
            _BLOCKS.clear()
        _BLOCKS[asked] = None
        return even_slot(o, deal, window)
    start = block * _BLOCK
    slots = _BLOCKS[asked] = even_run(start, min(start + _BLOCK, n), deal, window)
    return slots[at]
