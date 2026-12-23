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

from collections.abc import Callable, Iterable

from ..format.mask import apply_mask
from ..format.transforms import apply_case, is_case_transform
from ..generators import imperfections
from ..generators import repeat as repeat_gen
from ..model.config import Case, Gen, Mix, SequenceSpec, Switch
from . import list_items

#: Redraws that gave a value, all of them taken, before a ``<distinct>`` cell is given up. A fuse,
#: not a tuning knob: without one, three fields over a pool of two values would loop for as long as
#: the run lasts and look like a hang rather than the impossible request it is.
DISTINCT_FUSE = 1000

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
        text = missing.token
        mask = gen.attrs.get("mask")
        if mask is not None:
            text = apply_mask(mask, text)
        case_name = gen.attrs.get("case")
        if case_name is not None and is_case_transform(case_name):
            text = apply_case(case_name, text)
        texts.add(text)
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


def settle(
    seen: set[str],
    value: str,
    missed: MissingText,
    redraw: Callable[[int], str],
    refuse: Callable[[int], Exception],
) -> str:
    """The cell as its row keeps it: ``value``, or the first redraw nothing in ``seen`` holds.

    ``redraw`` is told the attempt, 1 and up, which names the stream it draws on. ``seen`` takes
    what was settled.
    """
    if value == "" or missed(value):
        return value
    settled = (
        redraw_fresh(seen.__contains__, missed, DISTINCT_FUSE, redraw, refuse)[0]
        if value in seen
        else value
    )
    if settled != "":
        seen.add(settled)
    return settled


def redraw_fresh(
    taken: Callable[[str], bool],
    missed: MissingText,
    fuse: int,
    redraw: Callable[[int], str],
    refuse: Callable[[int], Exception],
) -> tuple[str, int]:
    """The first redraw that ``missing=`` left alone and ``taken`` does not know, with its
    attempt."""
    tried = 0
    for attempt in range(1, _ATTEMPTS + 1):
        value = redraw(attempt)
        if missed(value):
            continue
        if not taken(value):
            return value, attempt
        tried += 1
        if tried == fuse:
            raise refuse(fuse)
    raise refuse(_ATTEMPTS)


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

    def refuse(attempts: int) -> ValueError:
        held = sum(1 for text in seen if not missed(text))
        return ValueError(
            f'repeat with distinct="true" could not find {held + 1} different values '
            f'for <gen type="{gen.type}"> after {attempts} tries — '
            "the generator does not produce that many"
        )

    value, attempt = redraw_fresh(
        seen.__contains__,
        missed,
        repeat_gen.DISTINCT_MAX_TRIES,
        lambda n: draw(f"r{n}"),
        refuse,
    )
    return value, f"r{attempt}"
