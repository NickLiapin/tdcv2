"""The one loop behind every ``<distinct>``: settle a cell against what its row already holds.

Four places repair a row — the fields of a compound and the members of an env-level group, each on
the in-memory and on the streaming engines — and a list under ``distinct="true"`` repairs its
elements the same way. They read different streams and refuse in different words; the rule is here,
once.

The rule about blanks is the part worth stating. **A blank is not a value**, so two of them on a
row do not collide, wherever they came from: ``parent=``, a ``<switch>`` with no match,
``missing=``. And ``missing=`` keeps its share only if a redraw cannot move it: the cell that
collided held a value, so a redraw that ``missing=`` blanked is no answer and the next attempt is
asked. Counted as a collision instead, two members blank on 60% of rows came out blank on 60% and
28%, and a pair blank on the same condition stopped the run.
"""

from __future__ import annotations

from collections.abc import Callable, Collection, Iterable, Sequence
from dataclasses import dataclass
from typing import Generic, Protocol, TypeVar

from ..format.transforms import gen_formatter
from ..generators import imperfections
from ..generators import repeat as repeat_gen
from ..model.config import Case, Gen, Mix, SequenceSpec, Switch
from . import list_items
from .settled_cells import Drawn

#: Redraws that gave a value, all of them taken, before a ``<distinct>`` cell is given up. A fuse,
#: not a tuning knob: without one, three fields over a pool of two values would loop for as long as
#: the run lasts and look like a hang rather than the impossible request it is.
DISTINCT_FUSE = 1000

#: Redraws a drawn cell is given before the others are asked to make room for it.
_FIRST_TRIES = 100

#: Redraws for each text seen that bring no other one, before a cell that can keep less gives up.
#: Two words and no third are plain after a hundred; a thousand on every such row would take
#: minutes.
_PATIENCE = 50

#: How firmly a cell stands where another one of its row holds the same text. ``FIXED`` belongs to
#: its row or has nothing else to be; ``DEALT`` is a card of a deck, and its share would move;
#: ``EVEN`` is one of many plain values, each as frequent as the next, and a redraw moves two counts
#: by one; ``DRAWN`` holds no share, so it is the first to be drawn again, and the one kind of cell
#: a ``<uniq>`` draws again.
FIXED, DEALT, EVEN, DRAWN = 0, 1, 2, 3

#: What a cell drawn again keeps of what its row was dealt: nothing; the case its mix dealt the row,
#: or the length, of a number or of a list; every part of it but the loosest
#: (``engine/dealt_parts.py``).
KEEP_NOTHING, KEEP_PICK, KEEP_DEALT = 0, 1, 2

#: Redraws of any kind. Only ``missing=`` close to 1 comes near it: an attempt it blanked says
#: nothing about whether the source has another value, so those are not counted against the fuse.
_ATTEMPTS = 100_000

#: Is this text what ``missing=`` leaves in the cell?
MissingText = Callable[[str], bool]


def missing_text_of(gens: Iterable[Gen]) -> MissingText:
    """What ``missing=`` prints in a cell these generators fill on their own — its token, after
    ``mask=`` and ``case=`` had their turn at it."""
    texts: set[str] = set()
    for gen in gens:
        missing = imperfections.parse_missing(gen.attrs)
        if missing is None or missing.probability <= 0:
            continue
        dressed = gen_formatter(gen.attrs.get("mask"), gen.attrs.get("case"))
        texts.add(missing.token if dressed is None else dressed(missing.token))
    return texts.__contains__


def cell_gens(spec: SequenceSpec) -> list[Gen]:
    """The generators that can fill a whole cell of this member of a group, whatever its shape."""
    gens = [spec.gen, list_items.sole_item(spec.items or [])]
    gens += [branch.gen for branch in spec.branches or []]
    return [
        *(gen for gen in gens if gen is not None),
        *_of_mix(spec.mix),
        *_of_switch(spec.switch_spec),
    ]


def _of_mix(mix: Mix | None) -> list[Gen]:
    return [] if mix is None else [gen for case in mix.cases for gen in _of_case(case)]


def _of_switch(sw: Switch | None) -> list[Gen]:
    if sw is None:
        return []
    bodies = [entry.value for entry in sw.entries]
    return [gen for body in [*bodies, sw.fallback] for gen in _of_case(body)]


def _of_case(case: Case | None) -> list[Gen]:
    if case is None:
        return []
    part = next((p for p in case.parts if list_items.is_sole_part(case, p)), None)
    if part is None:
        return []
    return [
        *([] if part.gen is None else [part.gen]),
        *_of_mix(part.mix),
        *_of_switch(part.switch),
    ]


class HasValue(Protocol):
    """A cell drawn again: its text, and whatever the engine keeps beside it."""

    @property
    def value(self) -> str: ...


T = TypeVar("T", bound=HasValue)


@dataclass(frozen=True, slots=True)
class RowCell(Generic[T]):
    """One member's cell on one row of a ``<distinct>``."""

    value: str
    #: How firmly it stands where another cell holds its text: the highest is drawn again first.
    firmness: int
    missed: MissingText
    #: The most a redraw of it can keep and still print another text.
    keeps: int
    #: Draws the cell again, on the stream the attempt names, and keeps that much.
    redraw: Callable[[int, int], T]
    refuse: Callable[[int], Exception]


def repeats_on_row(values: Iterable[str | None]) -> bool:
    """Do two of these texts repeat? A blank repeats nothing."""
    held = [value for value in values if value]
    return len(set(held)) < len(held)


def settle_row(cells: Sequence[RowCell[T]]) -> list[T | None]:
    """Settle a row: what each cell was drawn as again, ``None`` for one that keeps its value.

    The firmest cell is settled first and the others make way, in the order they are declared. A
    cell that finds nothing else to be — one value in its source, a case of plain text — is then
    settled before all the others that can move, and they make way for it. Only when that has been
    tried too may a redraw keep less of what the row was dealt, a step at a time, and only when it
    keeps nothing is the row refused.
    """
    order = sorted(range(len(cells)), key=lambda m: cells[m].firmness)
    fixed = [m for m in order if cells[m].firmness == FIXED]
    first: set[int] = set()
    keeps = [cell.keeps for cell in cells]
    while True:
        drawn, stuck, tries = _settle_in_order(cells, order, first, keeps)
        if stuck is None:
            return drawn
        if stuck not in first:
            first.add(stuck)
            before = [] if cells[stuck].firmness == FIXED else fixed
            rest = [m for m in order if m != stuck and m not in before]
            order = [*before, stuck, *rest]
        elif keeps[stuck] > KEEP_NOTHING:
            keeps[stuck] -= 1
        else:
            raise cells[stuck].refuse(tries)


def _settle_in_order(
    cells: Sequence[RowCell[T]],
    order: Sequence[int],
    first: Collection[int],
    keeps: Sequence[int],
) -> tuple[list[T | None], int | None, int]:
    """One pass over the row: what was drawn, and the cell that found nothing in so many redraws
    when there is one."""
    drawn: list[T | None] = [None] * len(cells)
    seen: set[str] = set()
    for m in order:
        cell = cells[m]
        value = cell.value
        if value == "" or cell.missed(value):
            continue
        if value in seen:
            # A share can sit on a value one draw in a hundred gives, and a drawn cell has no such.
            fuse = DISTINCT_FUSE if cell.firmness == DEALT or m in first else _FIRST_TRIES
            again, tries = redraw_fresh(
                seen.__contains__,
                cell.missed,
                fuse,
                lambda attempt, cell=cell, keep=keeps[m]: cell.redraw(attempt, keep),
                _PATIENCE if keeps[m] > KEEP_NOTHING else None,
            )
            if again is None:
                return drawn, m, tries
            drawn[m] = again
            value = again.value
        if value != "":
            seen.add(value)
    return drawn, None, 0


def redraw_fresh(
    taken: Callable[[str], bool],
    missed: MissingText,
    fuse: int,
    redraw: Callable[[int], T],
    patience: int | None = None,
) -> tuple[T | None, int]:
    """The first redraw that ``missing=`` left alone and ``taken`` does not know, with its attempt;
    ``None``, and how many were tried, when ``fuse`` redraws that gave a value were all taken — or
    fewer, when ``patience`` of them for each text they gave brought no other."""
    tried = since = 0
    seen: set[str] = set()
    for attempt in range(1, _ATTEMPTS + 1):
        drawn = redraw(attempt)
        if missed(drawn.value):
            continue
        if not taken(drawn.value):
            return drawn, attempt
        tried += 1
        if tried == fuse:
            return None, fuse
        if patience is None:
            continue
        since = since + 1 if drawn.value in seen else 0
        seen.add(drawn.value)
        if since == patience * len(seen):
            return None, attempt
    return None, _ATTEMPTS


def redraw_until_fresh(seen: list[str], gen: Gen, draw: Callable[[str], str]) -> str:
    return redraw_until_fresh_at(seen, gen, draw)[0]


def redraw_until_fresh_at(seen: list[str], gen: Gen, draw: Callable[[str], str]) -> tuple[str, str]:
    """Ask ``draw`` for a value that is not already in ``seen``, and say WHICH sub-stream won.

    A drawn generator has no pool to draw down, so ``distinct`` is rejection sampling.
    ``draw`` receives the sub-stream suffix: empty for the first attempt (so a config
    WITHOUT ``distinct`` reads the very same stream), then ``r1``, ``r2`` and so on. An element
    ``missing=`` blanked is not a value: it repeats freely, and is no answer to a collision.

    Exhausting the tries throws rather than returning a duplicate or a short list.
    ``regex="[01]"`` under ``repeat="5"`` cannot be satisfied by anything, and saying so is
    the entire point of the attribute.

    The anomaly flag needs this. A flag is resolved by re-running the element's draw and
    asking whether it spiked — and under ``distinct`` the value that survived may have come
    from ``r3`` rather than the first attempt. Resolving the flag on the first attempt would
    describe a value that was thrown away: the list would say ``false`` beside a number that
    plainly spiked, which is worse than no flag at all.
    """
    missed = missing_text_of([gen])
    first = draw("")
    if missed(first) or first not in seen:
        return first, ""

    drawn, attempt = redraw_fresh(
        seen.__contains__,
        missed,
        repeat_gen.DISTINCT_MAX_TRIES,
        lambda n: Drawn(draw(f"r{n}")),
    )
    if drawn is None:
        held = sum(1 for text in seen if not missed(text))
        raise ValueError(
            f'repeat with distinct="true" could not find {held + 1} different values '
            f'for <gen type="{gen.type}"> after {attempt} tries — '
            "the generator does not produce that many"
        )
    return drawn.value, f"r{attempt}"
