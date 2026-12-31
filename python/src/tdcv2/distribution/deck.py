"""Decks — how every exact share is laid out over rows.

**Why a deck, and not a quota over the run.** An exact share used to be planned over the whole
run: Hamilton quotas over ``count`` rows, then a keyed permutation of ``[0, count)`` deciding
which row got which slot. Both halves read ``count``, so growing the run moved every row. Row
7,510 got a different person while its card number — a formula of the row — stayed put, and a
10,000-row sample was not the head of the 10,000,000-row run.

A deck reads nothing about the run. It is a fixed multiset of ``W`` cards — the window — holding
each value exactly ``q_v`` times, and it is dealt in a fresh keyed order every ``W`` rows: row
``idx`` reads window ``w = idx // W`` at position ``o = idx % W`` and gets the card
``even_slot(o, W, window_key(key, w))``. So a row's value is a function of the weights, the seed,
the stream and its own index, and every run is byte for byte the prefix of every longer run.

A share is exact in every FULL window — at 100, 1,000, 10,000 rows for whole-number percents.
The last partial one is the head of a full window, and a window is dealt evenly
(``even_deal.py``): shares in 10% are exact at every ten rows, shares in 5% at every twenty, a
plain list of three at every thirty, any other share within a row or two.

A share inside a group — the rows ``parent=`` selects, a ``<mix>`` or ``<switch>`` case, an
``if=`` branch — is dealt from a deck of its own, read at the row's number among the group's rows.
Those rows are numbered 0, 1, 2 … in the order of the file, so the share is exact on every full
window of them: the in-memory engine counts the rows it holds, the streaming ones ask ``tally.py``.

**The arithmetic, which every implementation reproduces exactly.** Weights are non-negative
integers. They are reduced by their gcd; when their sum ``S`` is past 2^30 they are rescaled to
2^30 seats (largest remainders, ties to the lowest index) and reduced again. The window is
``lcm(S, 10)`` for ``S <= 100`` and ``S`` otherwise, so whole-number percents are exact at every
hundred rows. Nothing here touches a float except the decimal reading of typed shares, and that is
pinned in ``fixtures/cross-language/deck-vectors.json``.
"""

from __future__ import annotations

import math
from bisect import bisect_right
from collections.abc import Callable, Sequence
from dataclasses import dataclass

from ..lib.text import trim
from ..prng import permute
from ..prng.prng import MASK, create
from . import hamilton, percent_mask
from .even_deal import EvenDeal, even_deal, even_run, even_slot_at, window_key

#: The most seats a deck may have; a heavier one is rescaled to exactly this many.
MAX_SEATS = 2**30


@dataclass(frozen=True, slots=True)
class DeckShape:
    """A deck's fixed shape: the reduced weights and what one window holds."""

    #: The weights, reduced by their gcd (and rescaled when they were too heavy).
    a: tuple[int, ...]
    #: The sum of ``a``.
    S: int
    #: Rows per window.
    W: int
    #: How many cards of each value one window holds: ``a_v * W / S``.
    q: tuple[int, ...]
    #: Value ``v`` owns the window's slots ``[lo[v], hi[v])``.
    lo: tuple[int, ...]
    hi: tuple[int, ...]
    #: How the window is dealt evenly from its first row on. None for a list of more than a
    #: hundred equal values: it has no share to keep, so it is shuffled whole.
    even: EvenDeal | None


@dataclass(frozen=True, slots=True)
class Deck:
    """A deck and the key it is dealt with — ``permute.key(seed, stream_id)``."""

    a: tuple[int, ...]
    S: int
    W: int
    q: tuple[int, ...]
    lo: tuple[int, ...]
    hi: tuple[int, ...]
    even: EvenDeal | None
    key: int
    #: The card of a row, when the deck is dealt together with others (``joint_deal.py``).
    dealt: Callable[[int], int] | None = None


# Shapes already worked out. A pack's weights are one list for the life of a run, and a one-row
# build — a redraw, a pack body built for a single row — would otherwise redo the arithmetic over
# every one of a surname list's 160,000 values on every row. A short list is keyed by its values;
# a long one by its identity, with the list itself held so the identity cannot be reused.
_BY_VALUE: dict[tuple[int, ...], DeckShape] = {}
_BY_IDENTITY: dict[int, tuple[Sequence[int], DeckShape]] = {}
_CACHE_LIMIT = 4096
_SHORT = 64


def deck_shape(weights: Sequence[int]) -> DeckShape:
    """The fixed shape for these weights. Raises when no weight is positive."""
    if len(weights) <= _SHORT:
        value_key = tuple(weights)
        cached = _BY_VALUE.get(value_key)
        if cached is None:
            if len(_BY_VALUE) >= _CACHE_LIMIT:
                _BY_VALUE.clear()
            cached = _BY_VALUE[value_key] = _compute_shape(weights)
        return cached
    held = _BY_IDENTITY.get(id(weights))
    if held is not None and held[0] is weights:
        return held[1]
    shape = _compute_shape(weights)
    if len(_BY_IDENTITY) >= _CACHE_LIMIT:
        _BY_IDENTITY.clear()
    _BY_IDENTITY[id(weights)] = (weights, shape)
    return shape


def deck_of(weights: Sequence[int], key: int) -> Deck:
    """A deck over these weights, dealt with ``key``."""
    s = deck_shape(weights)
    return Deck(s.a, s.S, s.W, s.q, s.lo, s.hi, s.even, key & MASK)


def _compute_shape(weights: Sequence[int]) -> DeckShape:
    big: list[int] = []
    for w in weights:
        whole = _whole_weight(w)
        if whole is None:
            raise ValueError(f"deck: weight {w} is not a non-negative whole number")
        big.append(whole)
    g = _gcd_all(big)
    if g == 0:
        raise ValueError("deck: every weight is zero, so there is nothing to deal")
    big = [x // g for x in big]
    total = sum(big)
    if total > MAX_SEATS:
        big = _rescale(big, total)
        g = _gcd_all(big)
        big = [x // g for x in big]
        total = sum(big)

    # Rows are dealt by tens, so a light deck takes a whole number of tens. Whole-number percents
    # reduce to a sum dividing 100, and then the window divides 100 too: they are exact at every
    # hundred. A heavier deck is its own window.
    window = total * 10 // math.gcd(total, 10) if total <= 100 else total
    per = window // total
    q = tuple(x * per for x in big)
    lo: list[int] = []
    hi: list[int] = []
    acc = 0
    for c in q:
        lo.append(acc)
        acc += c
        hi.append(acc)
    even = even_deal(window) if total <= 100 or any(cards > 1 for cards in q) else None
    return DeckShape(tuple(big), total, window, q, tuple(lo), tuple(hi), even)


def _whole_weight(w: object) -> int | None:
    """``w`` as a non-negative int, or ``None`` when it is not one — a float counts if whole."""
    if isinstance(w, bool):
        return None
    if isinstance(w, int):
        return w if w >= 0 else None
    if isinstance(w, float) and w.is_integer() and w >= 0:
        return int(w)
    return None


def _rescale(weights: list[int], total: int) -> list[int]:
    """Exactly ``2^30`` seats in proportion to ``weights``.

    The whole part of each share first, then one more seat to each of the largest remainders,
    ties to the lowest index. Integer arithmetic throughout, so every implementation seats the
    same.
    """
    seats = [w * MAX_SEATS // total for w in weights]
    remainders = [w * MAX_SEATS % total for w in weights]
    leftover = MAX_SEATS - sum(seats)
    for i in sorted(range(len(weights)), key=lambda i: (-remainders[i], i)):
        if leftover == 0:
            break
        seats[i] += 1
        leftover -= 1
    return seats


def _gcd_all(values: list[int]) -> int:
    g = 0
    for v in values:
        if v != 0:
            g = math.gcd(v, g)
    return g


def deck_for_whole_run(n: int, weights: Sequence[int], seed: str, stream_id: str) -> Deck:
    """A deck dealt ONCE over a whole population of ``n`` rows — a column inside a ``uniq``.

    ``uniq`` is the one place a run is allowed to look at itself whole: a compound
    ``uniq="true"`` and a ``<uniq>`` group rearrange rows by finding the tuples that repeat across
    the entire run. Their columns keep the guarantee they had before decks, which is what makes a
    small group feasible at all — every share exact over the run, so a 2×2×3 group fills its
    twelve rows on every seed. Dealt in windows of 100, the twelve rows would be the head of each
    deck, a sample, and a sample of a tight pool often cannot be arranged.

    It is still a deck — the same reading functions apply — with one window the size of the
    population: ``W = n``, the counts are Hamilton quotas of ``n`` (ties broken by the
    ``<seed>|<stream>|pct`` generator they have always used), and row ``o`` holds the card
    ``permute(o, n, window_key(key, 0))``. The shares are the deck's own weights read as percents,
    ``a_v * 100 / S``. Such a column reads ``n``, so it is NOT the prefix of a longer run: that is
    the exception uniq has always been.
    """
    shape = deck_shape(weights)
    if n <= 0:
        # Nothing to deal. The apportionment would divide by the empty population.
        q: tuple[int, ...] = tuple(0 for _ in shape.a)
    else:
        q = tuple(
            hamilton.counts_per_value(
                n, [x * 100 / shape.S for x in shape.a], create(f"{seed}|{stream_id}|pct")
            )
        )
    lo: list[int] = []
    hi: list[int] = []
    acc = 0
    for c in q:
        lo.append(acc)
        acc += c
        hi.append(acc)
    key = permute.key(seed, stream_id)
    return Deck(shape.a, shape.S, n, q, tuple(lo), tuple(hi), None, key)


def slot_at(deck: Deck, idx: int) -> int:
    """The slot of its window that row ``idx`` is dealt, under ``window_key(key, w)``."""
    if deck.even is not None:
        return even_slot_at(idx, deck.even, deck.key)
    w = idx // deck.W
    return permute.permute(idx - w * deck.W, deck.W, window_key(deck.key, w))


def category_at(deck: Deck, idx: int) -> int:
    """The value row ``idx`` is dealt — never a value with no cards."""
    if deck.dealt is not None:
        return deck.dealt(idx)
    return bisect_right(deck.hi, slot_at(deck, idx))


def categories(deck: Deck, start: int, stop: int) -> list[int]:
    """The values rows ``[start, stop)`` are dealt: ``category_at`` for a run of rows, with each
    window's key worked out once."""
    if deck.dealt is not None:
        return [deck.dealt(idx) for idx in range(start, stop)]
    out: list[int] = []
    hi = deck.hi
    rows = deck.W
    while start < stop:
        w = start // rows
        base = w * rows
        end = min(stop, base + rows)
        key = window_key(deck.key, w)
        if deck.even is None:
            slots = permute.permute_run(start - base, end - base, rows, key)
        else:
            slots = even_run(start - base, end - base, deck.even, key)
        out += [bisect_right(hi, slot) for slot in slots]
        start = end
    return out


_EQUAL: dict[int, tuple[int, ...]] = {}


def equal_weights(n: int) -> tuple[int, ...]:
    """One weight per value — a plain list, where every value is as likely as any other.

    The same tuple for the same length, so a plain list's deck shape is worked out once per run
    rather than once per row of every one-row build that deals from it.
    """
    weights = _EQUAL.get(n)
    if weights is None:
        weights = _EQUAL[n] = (1,) * n
    return weights


def _js_round(x: float) -> int:
    """JavaScript's ``Math.round``: the nearest integer, a half going up.

    Python's ``round`` sends a half to the even neighbour, which reads ``2.5`` as ``2`` where
    every other implementation reads ``3``.
    """
    f = math.floor(x)
    return f + 1 if x - f >= 0.5 else f


def _decimal_scale(values: Sequence[float]) -> int:
    """The smallest ``d`` in 0…9 for which every number, scaled by ``10^d``, is whole.

    Whole to within a relative 1e-9; 9 when none is. Float operations only, and ``10^d`` is an
    exact double, so every implementation lands on the same ``d``.
    """
    for d in range(10):
        scale = float(10**d)
        if all(abs((y := x * scale) - _js_round(y)) <= 1e-9 * max(1.0, y) for x in values):
            return d
    return 9


def decimal_weights(values: Sequence[float]) -> list[int]:
    """Numbers as integer weights, by one common decimal scale: ``0.5, 1.25`` → ``50, 125``.

    For a weight column read from a file, and an advanced_regex weighted choice.
    """
    scale = float(10 ** _decimal_scale(values))
    return [_js_round(x * scale) for x in values]


def mask_weights(mask: str, value_count: int) -> list[int]:
    """A percent mask as integer weights, one per value.

    The typed parts are read by ``decimal_weights``'s rule. The parts left empty share what the
    typed ones leave of 100: each gets that remainder ``R`` while every typed part is multiplied
    by the number of empty ones, ``E`` — so the shares come out exactly as the mask states them,
    ``R / E`` per empty part, with no division. When the typed parts already make 100, ``R`` is 0
    and an empty part is a value that never appears, which is what a share of zero has always
    meant.

    The mask is validated first, by the very function that reads it as shares, so a bad mask
    fails with the same message wherever it is written.
    """
    percent_mask.expand(mask, value_count)
    parts = percent_mask.normalize_parts(mask, value_count)
    typed = [float(p) for p in parts if p != ""]
    scale = float(10 ** _decimal_scale(typed))
    ints = [None if p == "" else _js_round(float(p) * scale) for p in parts]
    empties = sum(1 for x in ints if x is None)
    if empties == 0:
        return [x or 0 for x in ints]
    typed_sum = sum(x for x in ints if x is not None)
    remainder = max(0, int(100 * scale) - typed_sum)
    return [remainder if x is None else x * empties for x in ints]


def percent_weights(percent_attr: str | None, value_count: int) -> Sequence[int]:
    """``percent=`` as deck weights when it is written, equal weights when it is not."""
    if percent_attr is not None and trim(percent_attr) != "":
        return mask_weights(percent_attr, value_count)
    return equal_weights(value_count)
