"""Counting rows in the order of the file, without holding the file.

**What it is for.** A share inside a group — ``parent="City.Moscow"``, a ``<mix>`` or
``<switch>`` case, an ``if=`` branch — is dealt from a deck of its own, and a deck is exact on
every full window of the rows it is dealt over. Which rows those are is decided by how the group's
rows are NUMBERED. Numbered 0, 1, 2 … as they stand in the file, the first hundred Moscow rows are
the first hundred cards, so 33/33/34 is 33/33/34 on every hundred of them. Numbered by anything
else — a row's place in its parent's deck, say — each hundred of the FILE is a mix of cards from
several windows, and 33/33/34 comes out as 29/39/32.

So the number a row needs is a count: how many rows above it are in the same group. The deck helps
— a full window holds each value exactly ``q_v`` times, so only the row's own window has to be
walked. A group decided by something that is not a deck (a formula, a condition on two columns)
has no window, and is counted from the first row.

**What it costs.** Read forward, each row is worked out once and remembered for a stretch of 4,096
rows; a few stretches are kept, so a reader that looks ahead and comes back finds its place. Of a
longer window only one running total per stretch and lane is kept, and a jump lands on the nearest
one. A row's number never depends on the rows below it, so a longer run numbers the same rows the
same way.
"""

from __future__ import annotations

from collections.abc import Callable, Sequence
from dataclasses import dataclass
from typing import Protocol

from .deck import Deck, categories

#: Rows worked out and remembered together.
STRETCH = 4096
#: Stretches kept at once.
KEPT = 4
#: How far past the row asked for a deck is read — a window of whole percents. Its cards depend on
#: nothing but the row, so reading a run of them at once is only cheaper.
AHEAD = 100


@dataclass(frozen=True, slots=True)
class Window:
    """Rows per window, and what one full window adds to each lane."""

    rows: int
    adds: Sequence[int]


class ByCard(Protocol):
    """A number for every card: a list of them, or a rule where the cards have no end."""

    def __getitem__(self, card: int, /) -> int: ...


class _Stretch:
    """A run of consecutive rows, worked out from its first row on."""

    __slots__ = ("before", "cards", "end", "known", "running", "start")

    def __init__(self, start: int, end: int, running: list[int]) -> None:
        #: The absolute index of its first row, and the first row it does not hold.
        self.start = start
        self.end = end
        #: The first row not worked out yet.
        self.known = start
        self.cards: list[int] = []
        #: What each row's lane held before the row; None for a row that counts nowhere.
        self.before: list[int | None] = []
        #: What every lane holds before ``known``.
        self.running = running


class Tally:
    """How much each of ``lanes`` separate counts holds before a row.

    ``cards_at(start, stop)`` says what rows ``[start, stop)`` hold: a card each, or -1 for a row
    that counts nowhere. ``lane_of`` puts a card into its lane, -1 for none; without it a card is
    its own lane. ``lanes`` is a question when reading the rows is what tells how many there are.
    ``step_of`` is how much a card adds to its lane, 1 without it. ``window`` is the period of a
    deck; without one the rows are counted from the first. ``ahead`` is how many rows past the one
    asked for may be read with it: none, unless a row can be read before the rows above it are
    settled.
    """

    __slots__ = (
        "_ahead",
        "_cards_at",
        "_kept",
        "_lane_of",
        "_lanes",
        "_lanes_met",
        "_last",
        "_ledgers",
        "_per_window",
        "_step_of",
        "_window",
    )

    def __init__(
        self,
        lanes: int | Callable[[], int],
        cards_at: Callable[[int, int], Sequence[int]],
        lane_of: ByCard | None = None,
        step_of: ByCard | None = None,
        window: Window | None = None,
        ahead: int = 0,
    ) -> None:
        self._lanes = 0 if callable(lanes) else lanes
        self._lanes_met = lanes if callable(lanes) else None
        self._cards_at = cards_at
        self._lane_of = lane_of
        self._step_of = step_of
        self._window = window
        self._ahead = ahead
        self._per_window = 0 if window is None else -(-window.rows // STRETCH)
        # The stretch the last answer came from, tried first: rows are read in order.
        self._last = _Stretch(0, 0, [])
        self._kept: list[_Stretch | None] = [None] * KEPT
        # The lane totals at the start of each stretch of a window, as far as it was walked, for
        # the two windows read last.
        self._ledgers: list[tuple[int, list[list[int]]] | None] = [None, None]

    def card(self, idx: int) -> int:
        """What row ``idx`` holds. Never walks: a row far from the last one is read alone."""
        s = self._last
        if s.start <= idx < s.known:
            return s.cards[idx - s.start]
        held = self._held(idx)
        if held is not None and idx <= held.known:
            if idx == held.known:
                self._fill(held, idx)
            self._last = held
            return held.cards[idx - held.start]
        return self._cards_at(idx, idx + 1)[0]

    def before(self, idx: int) -> int | None:
        """What row ``idx``'s lane holds before it, or None when the row counts nowhere."""
        s = self._last
        if s.start <= idx < s.known:
            return s.before[idx - s.start]
        if idx == 0:
            # Nothing stands above it, so there is nothing to walk.
            card = self.card(0)
            return None if (card if card < 0 else self._lane(card)) < 0 else 0
        s = self._reach(idx)
        return s.before[idx - s.start]

    def number(self, idx: int, lane: int) -> int | None:
        """What ``lane`` holds before row ``idx``, or None when the row is not in that lane.

        ``card`` and ``before`` in one look, for the reader that asks both about every row. A row
        of another lane is never walked to.
        """
        s = self._last
        if s.start <= idx < s.known:
            at = idx - s.start
            card = s.cards[at]
            if card < 0 or (card if self._lane_of is None else self._lane_of[card]) != lane:
                return None
            return s.before[at]
        card = self.card(idx)
        return None if card < 0 or self._lane(card) != lane else self.before(idx)

    def totals(self, idx: int) -> list[int]:
        """What each lane holds before row ``idx`` — over the rows ``[0, idx)``."""
        if idx <= 0:
            return [0] * self._lanes
        s = self._reach(idx - 1)
        # Rows past the last one asked for are already counted in; take them back off.
        out = list(s.running)
        self._add(out, s.cards[idx - s.start :], -1)
        return out

    def row_of(self, lane: int, held: int) -> int:
        """The row for which ``before`` answers ``held`` in this lane. For rows counted with a
        window whose cards add 1 each."""
        window = self._window
        assert window is not None
        low = held // window.adds[lane] * window.rows
        high = low + window.rows - 1
        while low < high:
            mid = low + (high - low) // 2
            if self.totals(mid + 1)[lane] > held:
                high = mid
            else:
                low = mid + 1
        return low

    def _widen(self, totals: list[int]) -> None:
        """Room in ``totals`` for the lanes the rows read last were the first to name."""
        if self._lanes_met is not None:
            totals.extend([0] * (self._lanes_met() - len(totals)))

    def _lane(self, card: int) -> int:
        return card if self._lane_of is None else self._lane_of[card]

    def _add(self, totals: list[int], cards: Sequence[int], times: int) -> None:
        self._widen(totals)
        lane_of = self._lane_of
        step_of = self._step_of
        for card in cards:
            lane = card if card < 0 or lane_of is None else lane_of[card]
            if lane >= 0:
                totals[lane] += times if step_of is None else times * step_of[card]

    def _held(self, idx: int) -> _Stretch | None:
        """The stretch holding ``idx``, if it is one of the kept ones."""
        for s in self._kept:
            if s is not None and s.start <= idx < s.end:
                return s
        return None

    def _reach(self, idx: int) -> _Stretch:
        """The stretch holding ``idx``, worked out at least that far."""
        s = self._held(idx) or self._open(idx)
        self._fill(s, idx)
        self._last = s
        return s

    def _open(self, idx: int) -> _Stretch:
        if self._window is None:
            w = base = 0
            at = no = idx // STRETCH
            end = (at + 1) * STRETCH
        else:
            w = idx // self._window.rows
            base = w * self._window.rows
            at = (idx - base) // STRETCH
            no = w * self._per_window + at
            end = base + min((at + 1) * STRETCH, self._window.rows)
        running = list(self._start_of(w, base, at))
        if self._window is not None:
            running = [n + w * more for n, more in zip(running, self._window.adds, strict=True)]
        s = _Stretch(base + at * STRETCH, end, running)
        self._kept[no % KEPT] = s
        return s

    def _start_of(self, w: int, base: int, at: int) -> list[int]:
        """The lane totals at the start of stretch ``at`` of window ``w``, within that window."""
        if at == 0:
            return [0] * self._lanes
        ledger = self._ledgers[w % 2]
        if ledger is None or ledger[0] != w:
            ledger = self._ledgers[w % 2] = (w, [[0] * self._lanes])
        starts = ledger[1]
        while len(starts) <= at:
            totals = list(starts[-1])
            first = base + (len(starts) - 1) * STRETCH
            held = self._held(first)
            cards = [] if held is None else held.cards
            self._add(totals, cards, 1)
            if len(cards) < STRETCH:
                self._add(totals, self._cards_at(first + len(cards), first + STRETCH), 1)
            starts.append(totals)
        return starts[at]

    def _fill(self, s: _Stretch, to: int) -> None:
        """Work ``s`` out as far as row ``to``, a run of rows at a time."""
        lane_of = self._lane_of
        step_of = self._step_of
        while s.known <= to:
            stop = min(to + 1 + self._ahead, s.end)
            cards = self._cards_at(s.known, stop)
            running = s.running
            if self._lanes_met is not None:
                self._widen(running)
            before = s.before
            for card in cards:
                lane = card if card < 0 or lane_of is None else lane_of[card]
                if lane < 0:
                    before.append(None)
                    continue
                held = running[lane]
                before.append(held)
                running[lane] = held + (1 if step_of is None else step_of[card])
            s.cards += cards
            s.known = stop


def deck_tally(
    deck: Deck, lanes: int, lane_of: Sequence[int], step_of: Sequence[int] | None = None
) -> Tally:
    """The rows of a deck, counted by the lane each card belongs to."""
    adds = [0] * lanes
    for card, q in enumerate(deck.q):
        lane = lane_of[card]
        if q and lane >= 0:
            adds[lane] += q if step_of is None else q * step_of[card]
    return Tally(
        lanes,
        lambda start, stop: categories(deck, start, stop),
        lane_of,
        step_of,
        Window(deck.W, adds),
        AHEAD,
    )
