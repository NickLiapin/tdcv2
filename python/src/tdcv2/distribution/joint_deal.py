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
``j`` has none. Afterwards row ``o`` repeats one text less and row ``j`` repeats nothing new. When
the member finds no such row, the other one that holds ``v`` looks for its own.

A row without ``v`` is there to be found exactly when the block holds ``v`` no more times than it
has rows. Hence the whole rule about what a ``<distinct>`` can keep: **the shares of one text,
added up over the members, must not pass 100%.** Below that every share stays exact; above it no
arrangement exists, and the rows left over keep their repeat for the caller to deal with.

**A member on some of the rows.** Under ``parent="G.M"``, or in a ``<case>``, a deck is dealt over
the rows of its own, numbered on their own. It takes part with those: ``Standing`` says which rows
of the run they are, and a card of it changes places only with another row it stands on. A
``<switch>`` is one member with a deck for every case.

The rule holds there for the rows of each kind, the ones the same decks stand on. Where a text is
dealt to more of them than there are, no trade among them helps: a member that stands on other rows
too has to give that text away there, for one these rows have room for (``_make_room``). It is tried
within a hundred rows before the whole block is asked, so a short file is even too.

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

With a member on some of the rows there are no parts, and the block is never shorter than
``LONG_BLOCK``: how many rows of ten the member stands on is as even as the column that decides it,
and a wider block has room for the uneven tens. Only a pool built again on every row is worked out
ten or a hundred rows at a time, when it can never have more members than that.

The port of the reference's ``joint-deal.ts``.
"""

from __future__ import annotations

from collections.abc import Callable, Iterable, Sequence
from dataclasses import replace
from itertools import chain
from math import lcm
from typing import NamedTuple

from .deck import Deck, DeckShape, categories

#: The longest block worked out as one.
BLOCK_LIMIT = 10_000

#: The block when the windows never line up within the limit.
LONG_BLOCK = 1_000

#: The parts a block may be cut into.
_PARTS = (10, 100)

#: Times a block is gone over for the rows that found no trade before.
_PASSES = 3

#: Rows asked to give a text away for the rest of their kind, and the exchanges tried for each.
_ASKED = 40
_ROOM_TRIES = 10

#: Rows on end that find no trade for a text before the rest of their kind stop looking.
_GIVE_UP = 10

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


class Standing(NamedTuple):
    """The rows of the run a deck is dealt over, when they are not all of them."""

    #: The number of a row among them; None for a row that is not one of them.
    place_of: Callable[[int], int | None]
    #: The row of this number.
    row_of: Callable[[int], int]
    #: The window of the deck that decides which rows they are.
    window: int


class JointDeck(NamedTuple):
    """A deck of a member, the texts of its cards, and ``crowd_of`` the two."""

    deck: Deck
    text_of: CardText
    crowd: int
    #: None when it is dealt over every row.
    stands: Standing | None = None
    #: Its cards stay where they were dealt: another column counts them.
    still: bool = False


def deal_together(
    members: Sequence[Sequence[JointDeck]], most_rows: int | None = None
) -> list[list[Deck]]:
    """The decks of one group as decks that agree on every row, in the same order. A member is one
    deck, or several that stand on different rows. ``most_rows`` is the most rows anybody can ever
    read; None when a longer run may follow."""
    everywhere = [one for decks in members for one in decks if one.stands is None]
    windows = [one.stands.window for decks in members for one in decks if one.stands is not None]
    # Cards dealt to rows nobody reads need not be traded: a pool of three on every row.
    rows = next(
        (part for part in _PARTS if most_rows is not None and most_rows <= part),
        None,
    ) or _block_of([one.deck.W for one in everywhere], windows)
    cut = _whole_blocks(rows) if windows else _part_of(rows, everywhere)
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

    def dealt_where(m: int, d: int, stands: Standing) -> Callable[[int], int]:
        def dealt(place: int) -> int:
            for block in kept:
                card = block.card_at(m, d, place)
                if card is not None:
                    return card
            # Read forward, the next place is in the next block.
            card = block_at(kept[-1].end).card_at(m, d, place) if kept else None
            if card is None:
                card = block_at(stands.row_of(place)).card_at(m, d, place)
            return card or 0

        return dealt

    def agreed(m: int, d: int, one: JointDeck) -> Deck:
        deck = one.deck
        if one.stands is not None:
            return replace(deck, dealt=dealt_where(m, d, one.stands))
        # A block of several windows is the member's window now; a longer window stays its own.
        times = rows // deck.W if rows % deck.W == 0 else 1
        q = deck.q if times == 1 else tuple(cards * times for cards in deck.q)
        return replace(deck, W=deck.W * times, q=q, dealt=dealt_to(m))

    return [[agreed(m, d, one) for d, one in enumerate(decks)] for m, decks in enumerate(members)]


def _whole_blocks(rows: int) -> Callable[[int], tuple[int, int]]:
    def block(idx: int) -> tuple[int, int]:
        first = idx - idx % rows
        return first, first + rows

    return block


def _part_of(rows: int, members: Sequence[JointDeck]) -> Callable[[int], tuple[int, int]]:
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

    block = _whole_blocks(rows)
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


def _block_of(windows: Sequence[int], deciding: Sequence[int]) -> int:
    """The rows after which every window ends at once, or ``LONG_BLOCK`` when that is too far.
    ``deciding`` are the windows that say where the members on some of the rows stand."""
    rows = lcm(*windows)
    if rows > BLOCK_LIMIT:
        return LONG_BLOCK
    if not deciding:
        return rows
    for window in deciding:
        both = lcm(rows, window)
        if both <= BLOCK_LIMIT:
            rows = both
    return rows * -(-LONG_BLOCK // rows)


class _Block:
    """The rows worked out as one: the cards every member was dealt there, and their exchange."""

    __slots__ = (
        "_bounds",
        "_failed",
        "_froms",
        "_held",
        "_kinds",
        "_near",
        "_printed",
        "_rows",
        "_sizes",
        "_still",
        "_texts",
        "_where",
        "_whole",
        "cards",
        "end",
        "first",
    )

    def __init__(
        self, members: Sequence[Sequence[JointDeck]], first: int, end: int, block: int
    ) -> None:
        self.first = first
        self.end = end
        self._rows = end - first
        self.cards: list[list[int]] = []
        self._texts: list[list[str | None]] = []
        #: The deck each row of a member was dealt from; -1 where the member does not stand.
        self._froms: list[list[int]] = []
        #: The rows of each deck of a member in the block, and the place of the first of them.
        self._where: list[list[tuple[int, list[int]]]] = []
        for decks in members:
            self._deal(decks)
        self._whole = [decks[0].stands is None for decks in members]
        self._still = [[one.still for one in decks] for decks in members]
        #: The window a member's card may not leave; 0 when the block is made of whole windows.
        self._bounds = [
            0 if decks[0].stands is not None or block % decks[0].deck.W == 0 else decks[0].deck.W
            for decks in members
        ]
        #: Searches that came to nothing since the last one that did not, by what was looked for.
        self._failed: dict[tuple[str, bool, int, int, str], int] = {}
        #: The rows of the hundred around a row, in the order they are asked.
        self._near: dict[int, list[int]] = {}
        repeating = self._repeating(range(self._rows))
        if not repeating:
            return
        #: The kind of each row: which members stand on it, and with which of their decks.
        ids: dict[tuple[int, ...], int] = {}
        self._kinds = [ids.setdefault(on, len(ids)) for on in zip(*self._froms, strict=True)]
        #: How many rows there are of each kind, and how often they hold each text.
        self._sizes = [0] * len(ids)
        self._held: list[dict[str, int]] = [{} for _ in ids]
        for kind in self._kinds:
            self._sizes[kind] += 1
        for texts in self._texts:
            for kind, text in zip(self._kinds, texts, strict=True):
                if text is not None:
                    self._held[kind][text] = self._held[kind].get(text, 0) + 1
        #: The texts of each member in the block.
        self._printed = [{text for text in texts if text is not None} for texts in self._texts]
        self._settle(repeating)
        self._near.clear()

    def _deal(self, decks: Sequence[JointDeck]) -> None:
        if decks[0].stands is None:
            one = decks[0]
            cards = categories(one.deck, self.first, self.end)
            self.cards.append(cards)
            self._texts.append([one.text_of(card) for card in cards])
            self._froms.append([0] * self._rows)
            self._where.append([])
            return
        cards = [0] * self._rows
        texts: list[str | None] = [None] * self._rows
        froms = [-1] * self._rows
        where = []
        for d, one in enumerate(decks):
            place_of = one.stands.place_of  # type: ignore[union-attr]
            at: list[int] = []
            start = 0
            for o in range(self._rows):
                if froms[o] < 0 and (place := place_of(self.first + o)) is not None:
                    if not at:
                        start = place
                    at.append(o)
                    froms[o] = d
            for o, card in zip(at, categories(one.deck, start, start + len(at)), strict=True):
                cards[o] = card
                texts[o] = one.text_of(card)
            where.append((start, at))
        self.cards.append(cards)
        self._texts.append(texts)
        self._froms.append(froms)
        self._where.append(where)

    def card_at(self, m: int, d: int, place: int) -> int | None:
        """The card a deck of a member gives this place; None when the place is in another
        block."""
        start, at = self._where[m][d]
        n = place - start
        return self.cards[m][at[n]] if 0 <= n < len(at) else None

    def _repeating(self, rows: Iterable[int]) -> list[int]:
        """The rows on which two members hold one text."""
        out = []
        for o in rows:
            held = [texts[o] for texts in self._texts if texts[o] is not None]
            if len(set(held)) < len(held):
                out.append(o)
        return out

    def _settle(self, rows: list[int]) -> None:
        """Trade until no row repeats a text, or nothing more can be traded."""
        # The trades of the others may have made room for a row that found none.
        for _ in range(_PASSES):
            self._failed.clear()
            rows = [o for o in rows if not self._settle_row(o)]
            if not rows:
                return

    def _settle_row(self, o: int) -> bool:
        """Trade until row ``o`` repeats nothing; False when a repeat is left."""
        settled = True
        m = 1
        while m < len(self._texts):
            text = self._texts[m][o]
            other = -1 if text is None else self._holder_of(text, o, m)
            if text is None or other < 0:
                m += 1
            # What the hundred rows around can settle stays there.
            elif self._settle_pair(o, m, other, text, False) or self._settle_pair(
                o, m, other, text, True
            ):
                # Each trade takes one repeat off the row, so starting over comes to an end.
                m = 1
                settled = True
            else:
                m += 1
                settled = False
        return settled

    def _settle_pair(self, o: int, m: int, other: int, text: str, far: bool) -> bool:
        """Take the text off one of the two members, asking the rows of the hundred, or, ``far``,
        of the block."""
        if self._trade(o, m, text, far) or self._trade(o, other, text, far):
            return True
        if not self._search(("room", far, 0, self._kinds[o], text), self._make_room, o, text, far):
            return False
        # It may have been this row that gave it away.
        if self._texts[m][o] != text or self._texts[other][o] != text:
            return True
        self._failed.pop(("row", far, m, self._kinds[o], text), None)
        self._failed.pop(("row", far, other, self._kinds[o], text), None)
        return self._trade(o, m, text, far) or self._trade(o, other, text, far)

    def _holder_of(self, text: str, o: int, up_to: int) -> int:
        """The first member below ``up_to`` that holds ``text`` on row ``o``, or -1."""
        for m in range(up_to):
            if self._texts[m][o] == text:
                return m
        return -1

    def _trade(self, o: int, m: int, text: str, far: bool, keep: int = -1) -> bool:
        """Give member ``m`` of row ``o`` another card for its ``text``; False when no row can take
        it. Member ``keep`` holds on to its own card."""
        what = "row" if keep < 0 else "clear"
        key = (what, far, m, self._kinds[o], text)
        return self._search(key, self._trade_near, o, m, text, far, keep)

    def _search(
        self, key: tuple[str, bool, int, int, str], look: Callable[..., bool], *args: object
    ) -> bool:
        """Look for something, unless the last rows of this kind looked in vain."""
        failed = self._failed.get(key, 0)
        if failed >= _GIVE_UP:
            return False
        found = look(*args)
        self._failed[key] = 0 if found else failed + 1
        return found

    def _trade_near(self, o: int, m: int, text: str, far: bool, keep: int) -> bool:
        columns = self._texts
        for j in self._rows_near(o, far):
            for texts in columns:
                if texts[j] == text:
                    break
            else:
                if self._exchange(o, m, j, keep):
                    return True
        return False

    def _make_room(self, o: int, text: str, far: bool) -> bool:
        """Take ``text`` off one of the rows of this kind, all of which hold it: a member that
        stands on others too gives it away there, for a text these rows have room for."""
        kind = self._kinds[o]
        giving = [self._can_give_away(kind, m, text) for m in range(len(self._texts))]
        if True not in giving:
            return False
        # First where nothing is in the way of the card coming in.
        for clearing in (False, True):
            tries = _ASKED
            for at in chain((o,), self._rows_near(o, far)):
                if self._kinds[at] != kind:
                    continue
                m = self._holder_of(text, at, len(self._texts))
                if m < 0 or not giving[m]:
                    continue
                if self._give_away(at, m, text, clearing, far):
                    return True
                tries -= 1
                if tries == 0:
                    break
        return False

    def _can_give_away(self, kind: int, m: int, text: str) -> bool:
        """Does the member stand on other rows, which lack the text, and has it one these rows
        lack?"""
        if not self._whole[m]:
            return False
        elsewhere = any(k != kind and not self._is_full(k, text) for k in range(len(self._sizes)))
        return elsewhere and any(
            one != text and not self._is_full(kind, one) for one in self._printed[m]
        )

    def _give_away(self, o: int, m: int, text: str, clearing: bool, far: bool) -> bool:
        """Exchange the text for one from a row of another kind; ``clearing`` for one this row holds
        too."""
        texts = self._texts[m]
        kinds = self._kinds
        kind = kinds[o]
        members = len(self._texts)
        tries = _ROOM_TRIES
        for j in self._rows_near(o, far):
            incoming = texts[j]
            if kinds[j] == kind or incoming == text or not self._may_trade(m, o, j):
                continue
            if incoming is not None and self._is_full(kind, incoming):
                continue
            if self._is_full(kinds[j], text):
                continue
            in_the_way = -1 if incoming is None else self._holder_of(incoming, o, members)
            if (in_the_way >= 0) != clearing:
                continue
            holder = self._holder_of(text, j, members)
            if (
                (holder < 0 or self._trade(j, holder, text, far))
                and (in_the_way < 0 or self._trade(o, in_the_way, incoming or "", far, m))
                and self._holder_of(text, j, members) < 0
                and self._exchange(o, m, j, -1)
            ):
                return True
            tries -= 1
            if tries == 0:
                break
        return False

    def _is_full(self, kind: int, text: str) -> bool:
        """Do all the rows of this kind hold the text?"""
        return self._held[kind].get(text, 0) >= self._sizes[kind]

    def _rows_near(self, o: int, far: bool) -> Iterable[int]:
        """The other rows in the order they are asked: those of the same ten, of the same hundred,
        then, ``far``, the rest, the nearest first."""
        n = self._rows
        low = o - o % 100
        high = min(low + 100, n)
        near = self._near.get(o)
        if near is None:
            ten = o - o % 10
            near = [j for d in range(1, 10) if (j := ten + (o - ten + d) % 10) < n]
            near += [
                j
                for d in range(1, 100)
                for j in (o + d, o - d)
                if ten + 10 <= j < high or low <= j < ten
            ]
            self._near[o] = near
        if not far:
            return near
        around = range(1, max(o, n - 1 - o) + 1)
        outside = (j for d in around for j in (o + d, o - d) if high <= j < n or 0 <= j < low)
        return chain(near, outside)

    def _exchange(self, o: int, m: int, j: int, keep: int) -> bool:
        """Exchange the cards of member ``m``, and of those that have to go along, with row
        ``j``."""
        members = self._along(o, m, j)
        if members is None or keep in members:
            return False
        here, there = self._kinds[o], self._kinds[j]
        for n in members:
            cards, texts = self.cards[n], self._texts[n]
            if here != there:
                self._recount(here, there, texts[o])
                self._recount(there, here, texts[j])
            cards[o], cards[j] = cards[j], cards[o]
            texts[o], texts[j] = texts[j], texts[o]
        return True

    def _recount(self, here: int, there: int, text: str | None) -> None:
        """A row of one kind is about to give this text to a row of the other."""
        if text is not None:
            self._held[here][text] = self._held[here].get(text, 0) - 1
            self._held[there][text] = self._held[there].get(text, 0) + 1

    def _along(self, o: int, m: int, j: int) -> list[int] | None:
        """The members that have to exchange with row ``j`` for ``m`` to; None when one of them may
        not."""
        members = [m]
        at = m
        while True:
            if not self._may_trade(at, o, j):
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

    def _may_trade(self, m: int, o: int, j: int) -> bool:
        """May a member's cards on these two rows change places?"""
        froms = self._froms[m]
        d = froms[o]
        if d < 0 or froms[j] != d or self._still[m][d]:
            return False
        window = self._bounds[m]
        return not window or (self.first + o) // window == (self.first + j) // window
