"""The shares a repeating column deals over its ELEMENTS.

A declared share is exact on every hundred of whatever is numbered. Without ``repeat=`` that is the
rows of the column; with it, the elements, counted down the file: a row's first element stands at
the number of elements the rows above it keep (see ``generators/repeat.RepeatDeal``). A ``text``
list and a weighted pack have always been dealt so. Three shares are not lists and used to be
decided for one element at a time, off the element's own draws, so 70/30 over 2,000 elements came
out 1429/571:

- the length groups of a number, ``length="2,3" percent="70,30"``;
- a weighted choice in an advanced_regex, ``(?%{70:RU;30:US})``;
- a share kept inside a pack's own body.

What an element DRAWS — the digits, the characters of a class — still comes off its own ``#e{k}``
stream; only the share moves to the slot. Under ``distinct="true"`` a pack's body stays with the
element: a cell that may not repeat a value has to choose, as it does over a list.
"""

from __future__ import annotations

from collections.abc import Callable

from ..distribution import deck
from ..generators import advanced_regex, number
from ..model import Gen
from ..model.config import ElementWalk
from ..prng import permute
from ..prng.prng import Sfc32


def length_group_at(gen: Gen, seed: str, stream_id: str) -> Callable[[int], Gen] | None:
    """The generator that draws the element at a slot: the number, held to the length group the
    slot was dealt. ``None`` when the lengths are no share.

    The deck is the one a column without ``repeat=`` reads at its rows.
    """
    lengths = number.weighted_length_choices(gen.attrs) if gen.type == "number" else None
    if lengths is None:
        return None
    dealt = deck.deck_of(
        deck.percent_weights(gen.attrs.get("percent"), len(lengths)),
        permute.key(seed, f"{stream_id}#lenpct"),
    )
    held = [Gen(gen.type, number.with_length(gen.attrs, group)) for group in lengths]
    return lambda slot: held[deck.category_at(dealt, slot)]


def choice_dealer(root: advanced_regex.Node, seed: str, stream_id: str) -> advanced_regex.Dealer:
    """Deals every weighted choice of a pattern from a deck of its own, keyed ``{stream}#arx<k>``
    with ``k`` the choice's place in the pattern: its next card goes to whoever reaches it next."""
    ids: dict[int, int] = {}
    advanced_regex.number_weighted(root, ids)
    decks: dict[int, list] = {}

    def deal(node) -> int:
        held = decks.get(id(node))
        if held is None:
            key = permute.key(seed, f"{stream_id}#arx{ids.get(id(node), 0)}")
            held = [deck.deck_of(advanced_regex.weighted_choice_weights(node), key), 0]
            decks[id(node)] = held
        card = held[1]
        held[1] = card + 1
        return deck.category_at(held[0], card)

    return deal


#: Walks tried for one redraw before it answers with the value it was asked to replace.
_WALKS_PER_REDRAW = 64


class _Walk:
    """One element of a pattern, on the way it was dealt (see :func:`element_walks`)."""

    __slots__ = ("_deal", "_first", "_ids", "_root")

    def __init__(
        self, root: advanced_regex.Node, deal: advanced_regex.Dealer, ids: dict[int, int]
    ) -> None:
        self._root = root
        self._deal = deal
        self._ids = ids
        self._first: advanced_regex._Row | None = None

    def draw(self, prng: Sfc32) -> str:
        if self._first is not None:
            for _ in range(_WALKS_PER_REDRAW):
                again = advanced_regex.walk_along(self._root, self._first.dealt or [], prng)
                if again is not None:
                    return again
            return self._first.out
        self._first = advanced_regex._Row([])
        advanced_regex.generate_into(self._root, [self._first], prng, self._deal)
        return self._first.out

    def path(self) -> tuple[tuple[int, int], ...]:
        dealt = (self._first.dealt if self._first is not None else None) or []
        return tuple((self._ids[id(node)], branch) for node, branch in dealt)


def element_walks(
    gen: Gen, regex_max_length: int, seed: str, stream_id: str
) -> Callable[[], ElementWalk] | None:
    """One walk per element of a pattern that holds a weighted choice, handed out in the order of
    the file so that the decks deal in it. ``None`` for any other generator.

    Asked a second time — ``distinct="true"`` turned the value down — a walk keeps the branches the
    element was dealt and draws the rest afresh, as a ``uniq="true"`` column does, so no share
    moves. A draw that leads past another choice than the element met is thrown away; when none
    stays on the branches, the first value comes back and is turned down again.
    """
    pattern = gen.attrs.get("value", "")
    if gen.type != "advanced_regex" or not advanced_regex.has_weighted_choice(pattern):
        return None
    root = advanced_regex.compile_pattern(
        pattern, advanced_regex.limit_of(gen.attrs, regex_max_length)
    ).root
    deal = choice_dealer(root, seed, stream_id)
    ids: dict[int, int] = {}
    advanced_regex.number_weighted(root, ids)
    return lambda: _Walk(root, deal, ids)
