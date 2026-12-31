"""What the elements of a cell were dealt, for a cell that is drawn again.

Two generators deal a share to each value they draw: a weighted choice in an ``advanced_regex``,
``(?%{70:RU;30:US})-[0-9]``, and the length groups of a number in a list (``repeat_shares.py``).
When a ``<distinct>`` or a ``<uniq>`` finds the text of a cell taken, the digits may be drawn again
and the share may not. So the generator that draws the cell again is told what each of its elements
was dealt (``Gen.held``): the branches, or the length group.

It is worked out when a cell is drawn again and not before: most columns never need it. A length
group follows from the element's number alone; the branches of a pattern do not, since which rows
reach a choice under a repeat is decided by the rows above, and the column is walked once more.

The port of the reference's ``held-elements.ts``.
"""

from __future__ import annotations

from collections.abc import Callable, Hashable, Sequence
from dataclasses import dataclass

from ..generators import advanced_regex, number
from ..generators import repeat as repeat_gen
from ..model.config import Gen, HeldElement
from ..prng import seekable
from . import repeat_shares

#: What the elements of the cell at a place, or on a row, were dealt.
HeldAt = Callable[[int], "Sequence[HeldElement] | None"]


@dataclass(frozen=True, slots=True)
class HeldColumn:
    """The column whose cells are drawn again."""

    seed: str
    stream_id: str
    regex_max_length: int
    #: The row at a place of the column: its places are numbered as its decks number them.
    row_at: Callable[[int], int]
    lengths: repeat_gen.Lengths | None = None


def deals_to_elements(gen: Gen) -> bool:
    """Does this generator deal a share to its elements?"""
    if gen.type == "advanced_regex":
        return advanced_regex.has_weighted_choice(gen.attrs.get("value", ""))
    if gen.type != "number" or repeat_gen.parse(gen.attrs) is None:
        return False
    return len(number.weighted_length_choices(gen.attrs) or ()) > 1


def held_elements(gen: Gen, column: HeldColumn) -> HeldAt | None:
    """What the elements of the cell at a place were dealt; ``None`` for any other generator."""
    if not deals_to_elements(gen):
        return None
    seed, stream_id = column.seed, column.stream_id
    repeat = repeat_gen.parse(gen.attrs)
    single = gen if repeat is None else Gen(gen.type, repeat_gen.without(gen.attrs))
    deal: repeat_gen.Lengths | None = None
    if repeat is not None:
        deal = column.lengths or repeat_gen.RepeatDeal(repeat, seed, stream_id)
    group_at = repeat_shares.length_group_at(single, seed, stream_id)
    if group_at is not None:

        def groups(place: int) -> Sequence[HeldElement]:
            keep, start = (1, 0) if deal is None else deal.at(place)
            made = [group_at(start + k) for k in range(keep)]
            return [HeldElement(gen.attrs.get("length"), gen=gen) for gen in made]

        return groups
    walks = repeat_shares.element_walks(single, column.regex_max_length, seed, stream_id)
    if walks is None:
        return None
    known: list[list[HeldElement]] = []

    def branches(place: int) -> Sequence[HeldElement]:
        while len(known) <= place:
            row = column.row_at(len(known))
            elements = []
            for k in range(1 if deal is None else deal.keep_at(len(known))):
                walk = walks()
                stream = stream_id if deal is None else f"{stream_id}#e{k}"
                walk.draw(seekable.generator(seed, stream, row))
                elements.append(HeldElement(walk.path(), walk=walk))
            known.append(elements)
        return known[place]

    return branches


def held_key(held: Sequence[HeldElement] | None) -> Hashable:
    """The same for cells alike in what their elements were dealt."""
    return tuple(element.key for element in held or ())
