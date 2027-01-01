"""What the elements of a cell were dealt, for a cell that is drawn again.

Three generators deal a share to each value they draw: a weighted choice in an ``advanced_regex``,
``(?%{70:RU;30:US})-[0-9]``, the length groups of a number in a list (``repeat_shares.py``), and a
pack whose body keeps a share (``pack_redraw.py``). When a ``<distinct>`` or a ``<uniq>`` finds the
text of a cell taken, the digits may be drawn again and the share may not. So the generator that
draws the cell again is told what each of its elements was dealt (``Gen.held``): the branches, the
length group, or the place in the body.

``anomaly=`` and ``missing=`` are shares as well, and deal a spike or a blank to each value of any
generator (``modifiers.py``). The element drawn again keeps those too.

It is worked out when a cell is drawn again and not before: most columns never need it. A length
group follows from the element's number alone; the branches of a pattern do not, since which rows
reach a choice under a repeat is decided by the rows above, and the column is walked once more.

The port of the reference's ``held-elements.ts``.
"""

from __future__ import annotations

from collections.abc import Callable, Hashable, Sequence
from dataclasses import dataclass, replace
from functools import partial
from typing import TYPE_CHECKING

from ..generators import advanced_regex, number
from ..generators import repeat as repeat_gen
from ..model.config import Fate, Gen, HeldElement
from ..prng import seekable
from . import modifiers, pack_redraw, repeat_shares

if TYPE_CHECKING:
    from .memory import _Run

#: What the elements of the cell at a place were dealt. The second argument says whether
#: ``missing_when=`` picked the value of the cell, where the condition asks about the value: see
#: ``Fate.eligible``.
HeldAt = Callable[[int, "bool | None"], "Sequence[HeldElement]"]


@dataclass(frozen=True, slots=True)
class HeldColumn:
    """The column whose cells are drawn again."""

    run: _Run
    stream_id: str
    #: The row at a place of the column: its places are numbered as its decks number them.
    row_at: Callable[[int], int]
    lengths: repeat_gen.Lengths | None = None


def deals_to_elements(gen: Gen, run: _Run) -> bool:
    """Does this generator deal a share to its elements?"""
    return modifiers.deals_fates(gen) or _deals_to_draws(gen, run)


def _deals_to_draws(gen: Gen, run: _Run) -> bool:
    """Is a share of it decided before the element is drawn?"""
    if gen.type == "template":
        return pack_redraw.lays_out_body(gen, run)
    if gen.type == "advanced_regex":
        return advanced_regex.has_weighted_choice(gen.attrs.get("value", ""))
    if gen.type != "number" or repeat_gen.parse(gen.attrs) is None:
        return False
    return len(number.weighted_length_choices(gen.attrs) or ()) > 1


def held_elements(gen: Gen, column: HeldColumn) -> HeldAt | None:
    """What the elements of the cell at a place were dealt; ``None`` for any other generator."""
    drawn_at = _drawn_elements(gen, column)
    if not modifiers.deals_fates(gen):
        return None if drawn_at is None else lambda place, _eligible: drawn_at(place)
    fates_at = _fates_of(gen, column)

    def held_at(place: int, eligible: bool | None) -> Sequence[HeldElement]:
        fates = fates_at(place, eligible)
        if drawn_at is None:
            return [HeldElement((None, fate), fate=fate) for fate in fates]
        drawn = drawn_at(place)
        return [
            replace(own, key=(own.key, fate), fate=fate)
            for own, fate in zip(drawn, fates, strict=True)
        ]

    return held_at


def _fates_of(gen: Gen, column: HeldColumn) -> Callable[[int, bool | None], Sequence[Fate]]:
    """What ``anomaly=`` and ``missing=`` dealt the elements of the cell at a place. A cell that
    holds one value and is drawn again was not left blank; an element of a list may have been, and
    stays so."""
    seed, stream_id = column.run.config.seed, column.stream_id
    own = modifiers.modifiers_of(gen) or modifiers.NO_MODIFIERS
    decks = modifiers.fate_decks(own, lambda: (seed, stream_id))
    repeat = repeat_gen.parse(gen.attrs)
    if repeat is None:
        return lambda place, eligible: [Fate(decks.spiked(place), False, eligible)]
    deal = column.lengths or repeat_gen.RepeatDeal(repeat, seed, stream_id)

    def of_list(place: int, _eligible: bool | None) -> Sequence[Fate]:
        keep, start = deal.at(place)
        return [decks.fate(start + k) for k in range(keep)]

    return of_list


def _drawn_elements(gen: Gen, column: HeldColumn) -> Callable[[int], Sequence[HeldElement]] | None:
    """The part of it that says how the element is drawn."""
    if not _deals_to_draws(gen, column.run):
        return None
    config, stream_id = column.run.config, column.stream_id
    seed = config.seed
    repeat = repeat_gen.parse(gen.attrs)
    single = gen if repeat is None else Gen(gen.type, repeat_gen.without(gen.attrs))
    deal: repeat_gen.Lengths | None = None
    if repeat is not None:
        deal = column.lengths or repeat_gen.RepeatDeal(repeat, seed, stream_id)
    if gen.type == "template":
        redraw = pack_redraw.redraws_of_body(single, column.run, stream_id)
        if redraw is None:
            return None

        def slots(place: int) -> Sequence[HeldElement]:
            keep, start = (1, place) if deal is None else deal.at(place)
            return [
                HeldElement(slot, body=partial(redraw, slot)) for slot in range(start, start + keep)
            ]

        return slots
    group_at = repeat_shares.length_group_at(single, seed, stream_id)
    if group_at is not None:

        def groups(place: int) -> Sequence[HeldElement]:
            keep, start = (1, 0) if deal is None else deal.at(place)
            made = [group_at(start + k) for k in range(keep)]
            return [HeldElement(gen.attrs.get("length"), gen=gen) for gen in made]

        return groups
    walks = repeat_shares.element_walks(single, config.regex_max_length, seed, stream_id)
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
