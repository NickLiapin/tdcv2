"""Several decks dealt together, so that no row is dealt one text twice.

**Why the decks have to know of each other.** The members of a ``<distinct>`` are dealt each from a
deck of its own, and on some rows two of them are dealt the same text. Drawing one of the two again
puts a card on the table that no deck held: over a thousand rows a list of 50/30/20 came out
337/370/293. So nothing is drawn again here. The member TRADES its card with another row of the
same block, and every deck still holds exactly the cards it held.

**One trade.** Row ``o`` is dealt ``v`` twice. Take a row ``j`` with no ``v`` on it and let the two
rows exchange the member's cards. Row ``j`` is glad of ``v``. Row ``o`` gets ``j``'s card ``w``; if
another member of ``o`` already holds a ``w``, that member exchanges too, and so on along the
members. The walk ends: it never comes back to a member, and ``v`` cannot come up in it, since
``j`` has none. Afterwards row ``o`` repeats one text less and row ``j`` repeats nothing new.

A row without ``v`` is there to be found exactly when the block holds ``v`` no more times than it
has rows. Hence the whole rule about what a ``<distinct>`` can keep: **the shares of one text,
added up over the members, must not pass 100%.** Below that every share stays exact; above it no
arrangement exists, and the rows left over keep their repeat for the caller to deal with.

**The block.** Cards are exchanged inside a block of rows that is a whole number of windows of
every deck, so a share that was exact in every window is exact in every block: a hundred rows for
whole-number percents, ten for shares in 10%. The nearest rows are asked first, those of the same
ten before any, so the run stays as even as it was dealt. A block reads nothing but the decks, and
never the length of the run: a longer run still begins with the shorter one.

Windows that only come together after ``BLOCK_LIMIT`` rows — a list of names weighted by a census
beside a list of three — are exchanged in blocks of ``LONG_BLOCK`` rows instead, and a card then
stays inside the window it was dealt from, which keeps that window whole.

**The part of a block.** Most groups never need the whole block. A deck gives out one card of each
tenth in every ten rows, so its weights alone say how many rows of ten can hold one text
(``crowd_of``). Where all the members together cannot crowd ten rows with a text, those ten rows can
always be settled among themselves, and they are a block of their own: every ten rows then keep the
cards they were dealt, and three rows cost ten rows of work, not a thousand. Failing that, a hundred
rows are asked the same.

The port of the reference's ``joint-deal.ts``.
"""

from __future__ import annotations

from collections.abc import Callable, Sequence
from dataclasses import replace
from math import lcm
from typing import NamedTuple

from .deck import Deck, DeckShape, categories

#: The longest block worked out as one.
BLOCK_LIMIT = 10_000

#: The block when the windows never line up within the limit.
LONG_BLOCK = 1_000

#: The parts a block may be cut into.
_PARTS = (10, 100)

#: Blocks kept: the members are read together, and a group's rows run ahead.
_KEPT = 4

#: The text a card prints; None for one that repeats nothing: a blank, a value still to be drawn.
CardText = Callable[[int], "str | None"]


def crowd_of(deck: DeckShape, text_of: CardText) -> int:
    """The most rows of ten on which this deck prints one text."""
    tenth = deck.W // 10
    rows: dict[str, int] = {}
    for card, cards in enumerate(deck.q):
        text = text_of(card) if cards > 0 else None
        if text is not None:
            # So many cards lie side by side, in this many tenths at most, wherever they start.
            rows[text] = rows.get(text, 0) + min(cards, -(-cards // tenth) + 1)
    return max(rows.values(), default=0)


class JointMember(NamedTuple):
    """One member of a group: its deck, the texts of its cards, and ``crowd_of`` the two."""

    deck: Deck
    text_of: CardText
    crowd: int


def deal_together(members: Sequence[JointMember]) -> list[Deck]:
    """The decks of one group as decks that agree on every row."""
    rows = _block_of([member.deck.W for member in members])
    cut = _part_of(rows, members)
    kept: list[_Block] = []

    def block_at(idx: int) -> _Block:
        for block in kept:
            if block.first <= idx < block.end:
                return block
        block = _Block(members, *cut(idx), rows)
        if len(kept) == _KEPT:
            del kept[0]
        kept.append(block)
        return block

    def dealt_to(m: int) -> Callable[[int], int]:
        def dealt(idx: int) -> int:
            block = block_at(idx)
            return block.cards[m][idx - block.first]

        return dealt

    out = []
    for m, (deck, _, _) in enumerate(members):
        # A block of several windows is the member's window now; a longer window stays its own.
        times = rows // deck.W if rows % deck.W == 0 else 1
        q = deck.q if times == 1 else tuple(cards * times for cards in deck.q)
        out.append(replace(deck, W=deck.W * times, q=q, dealt=dealt_to(m)))
    return out


def _part_of(rows: int, members: Sequence[JointMember]) -> Callable[[int], tuple[int, int]]:
    """The rows, from the first up to the end, that are worked out together with a row: a part of
    its block, or all of the block."""
    windows = [member.deck.W for member in members]

    def settles(n: int) -> bool:
        """Is no text on more of ``n`` rows in a row than there are? They touch one ten of a window
        more where its tens do not start with the block's."""
        tens = (n + 9) // 10
        return n >= sum(
            member.crowd * (tens if W % 10 == 0 or rows == W else tens + 1)
            for member, W in zip(members, windows, strict=True)
        )

    def block(idx: int) -> tuple[int, int]:
        first = idx - idx % rows
        return first, first + rows

    fitting = (n for n in _PARTS if 2 * n <= rows and settles(n) and settles(n + rows % n))
    part = next(fitting, None)
    if part is None:
        return block
    # Where such a window ends inside the block, a part would be cut in two.
    uneven = [W for W in windows if W % part != 0 and (rows % W != 0 or W % 10 != 0)]
    last = rows // part - 1

    def in_part(idx: int) -> tuple[int, int]:
        start, end = block(idx)
        if any(start // W != (end - 1) // W for W in uneven):
            return start, end
        k = min((idx - start) // part, last)
        first = start + k * part
        return first, end if k == last else first + part

    return in_part


def _block_of(windows: Sequence[int]) -> int:
    """The rows after which every window ends at once, or ``LONG_BLOCK`` when that is too far."""
    rows = lcm(*windows)
    return LONG_BLOCK if rows > BLOCK_LIMIT else rows


class _Block:
    """The rows worked out as one: the cards every member was dealt there, and their exchange."""

    __slots__ = ("_bounds", "_rows", "_texts", "cards", "end", "first")

    def __init__(self, members: Sequence[JointMember], first: int, end: int, block: int) -> None:
        self.first = first
        self.end = end
        self._rows = end - first
        self.cards = [categories(member.deck, first, end) for member in members]
        self._texts = [
            [member.text_of(card) for card in cards]
            for cards, member in zip(self.cards, members, strict=True)
        ]
        # The window a member's card may not leave; 0 when the block is made of whole windows.
        self._bounds = [0 if block % deck.W == 0 else deck.W for deck, _, _ in members]
        for o, on_row in enumerate(zip(*self._texts, strict=True)):
            # Read as it stands by now: the rows above may have traded with this one.
            held = [text for text in on_row if text is not None]
            if len(set(held)) < len(held):
                self._settle(o)

    def _settle(self, o: int) -> None:
        """Trade until row ``o`` repeats nothing, or nothing more can be traded."""
        m = 1
        while m < len(self._texts):
            text = self._texts[m][o]
            # Each trade takes one repeat off the row, so starting over comes to an end.
            if text is not None and self._held(text, o, m) and self._trade(o, m, text):
                m = 1
            else:
                m += 1

    def _held(self, text: str, o: int, up_to: int) -> bool:
        """Does a member below ``up_to`` hold ``text`` on row ``o``?"""
        return any(self._texts[m][o] == text for m in range(up_to))

    def _trade(self, o: int, m: int, text: str) -> bool:
        """Give member ``m`` of row ``o`` another card for its ``text``; False when no row can
        take it."""
        ten = o - o % 10
        for d in range(1, 10):
            if self._exchange(o, m, text, ten + (o - ten + d) % 10):
                return True
        for d in range(1, self._rows):
            if o + d >= ten + 10 and self._exchange(o, m, text, o + d):
                return True
            if o - d < ten and self._exchange(o, m, text, o - d):
                return True
        return False

    def _exchange(self, o: int, m: int, text: str, j: int) -> bool:
        if j < 0 or j >= self._rows or self._held(text, j, len(self._texts)):
            return False
        members = self._along(o, m, j)
        if members is None:
            return False
        for n in members:
            for column in (self.cards[n], self._texts[n]):
                column[o], column[j] = column[j], column[o]
        return True

    def _along(self, o: int, m: int, j: int) -> list[int] | None:
        """The members that have to exchange with row ``j`` for ``m`` to; None when one of them may
        not."""
        members = [m]
        at = m
        while True:
            window = self._bounds[at]
            if window and (self.first + o) // window != (self.first + j) // window:
                return None
            incoming = self._texts[at][j]
            if incoming is None:
                return members
            following = next(
                (
                    n
                    for n, texts in enumerate(self._texts)
                    if texts[o] == incoming and n not in members
                ),
                None,
            )
            if following is None:
                return members
            members.append(following)
            at = following
