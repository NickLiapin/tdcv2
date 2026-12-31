"""``repeat=`` built in memory the way the streaming engine builds it.

A repeating column has two deals, not one. How MANY values a row keeps is dealt from the lengths
deck (``#replen``, see ``generators/repeat.RepeatDeal``), by the row's number among the column's
rows — its position here. What those values ARE then depends on the generator: a list is dealt from
a values deck over the slot space and read at the row's slots — and so is a pack whose body keeps a
share — while anything drawn takes one seekable sub-stream per element, ``#e0``, ``#e1``, and so
on, with whatever share it declares dealt over the slots (see ``repeat_shares``).

Both halves are keyed by ``(seed, stream_id)`` and mirror the reference's ``repeat-keyed.ts``. A
build with nothing to key by — an inline generator inside a pack body — is handed a key drawn
from its PRNG (see ``per_row.layout_draws``) and takes the same road.
"""

from __future__ import annotations

from collections.abc import Callable, Sequence
from dataclasses import replace
from typing import TYPE_CHECKING

from ..distribution import deck
from ..generators import imperfections
from ..generators import repeat as repeat_gen
from ..lib.text import trim
from ..model.config import HeldElement
from ..prng import permute, seekable
from ..sequence.distinct_repair import redraw_until_fresh
from . import per_row, repeat_shares

if TYPE_CHECKING:  # pragma: no cover - typing only
    from ..model import Gen
    from .memory import _Run


def build_draws(
    spec: repeat_gen.Spec,
    deal: repeat_gen.Lengths,
    count: int,
    run: _Run,
    seed: str,
    stream_id: str,
    one: Callable[[Gen, _Run, list[bool]], str],
    flag_text_out: list[str] | None = None,
    *,
    gen: Gen,
) -> list[str]:
    """A repeating column of DRAWN values.

    Element k of a row comes off the row's own ``#e{k}`` stream, so the row still resolves
    alone — which is also what lets a worker render a range of rows without seeing the rest.
    ``one`` builds and finishes one value for a one-row build, as the column builder does.
    """
    single = _without_repeat(gen)
    group_at = repeat_shares.length_group_at(single, seed, stream_id)
    walks = repeat_shares.element_walks(single, run.config.regex_max_length, seed, stream_id)
    out: list[str] = []
    for i in range(count):
        row = per_row.absolute_row(run, i)
        keep, start = (deal.keep_at(i), 0) if group_at is None else deal.at(i)
        parts: list[str] = []
        labels: list[str] = []
        for k in range(keep):
            flags = [False]
            held = gen.held[k] if gen.held is not None else None
            walk = held.walk if held is not None else walks() if walks is not None else None
            if held is not None and held.gen is not None:
                drawn = held.gen
            else:
                drawn = single if group_at is None else group_at(start + k)
            if walk is not None:
                drawn = replace(drawn, held=[HeldElement(None, walk=walk)])
            elif held is not None and held.body is not None:
                drawn = replace(drawn, held=[held])

            # A drawn generator has no pool to draw down, so `distinct` is rejection
            # sampling on fresh sub-streams — the same ids the reference uses, so the two
            # agree value for value.
            def draw_at(
                suffix: str,
                k: int = k,
                flags: list[bool] = flags,
                row: int = row,
                drawn: Gen = drawn,
            ) -> str:
                element = f"{stream_id}#e{k}{suffix}"
                one_run = replace(
                    run,
                    prng=seekable.generator(seed, element, row),
                    # One element of one row, off the element's own stream. Without this the
                    # build would take the whole-column per-row path and redraw from the
                    # COLUMN's stream, losing the `#e{k}` the streaming engine uses.
                    per_row=True,
                    # The row and the element's stream travel with it, as the streaming
                    # engine hands them over: a generator pack seeds its body from them.
                    # Without them every element of every row seeded the body alike, and a
                    # list inside the pack, laid out over its one row, gave the same value
                    # each time: `common.internet.email` repeated on one domain word.
                    rows=[row],
                    column_seed=seed,
                    column_stream_id=element,
                )
                return one(drawn, one_run, flags)

            chosen = redraw_until_fresh(parts, gen, draw_at) if spec.distinct else draw_at("")
            parts.append(chosen)
            labels.append(str(flags[0]).lower())
        out.append(repeat_gen.join(parts, spec))
        # A parallel list of true/false, never a running total — accumulating it would mean
        # nothing — so it joins with the separator alone.
        if flag_text_out is not None:
            flag_text_out.append(spec.separator.join(labels))
    return out


def build_layout(
    spec: repeat_gen.Spec,
    deal: repeat_gen.Lengths,
    values: list[str],
    weights: Sequence[int],
    count: int,
    run: _Run,
    seed: str,
    stream_id: str,
    modify: Callable[[int, str, int], str] | None = None,
    flag: Callable[[int, str, int], bool] | None = None,
    flag_text_out: list[str] | None = None,
) -> list[str]:
    """A repeating column of LISTED values.

    The values deck is dealt over the slot space, and a row reads the slots its length deal gave
    it.
    """
    values_deck = deck.deck_of(weights, permute.key(seed, stream_id))

    # `distinct` leaves the deck behind: a row that must not repeat itself has to CHOOSE from
    # the pool, and a choice cannot be read off a dealt slot. One uniform per pick off the row's
    # own stream, budgeted at the maximum length, so the row still resolves alone.
    distinct_at = element_uniforms(seed, stream_id, "#dist", spec.max) if spec.distinct else None

    def raws_at(i: int, row: int) -> list[str]:
        keep, start = deal.at(i)
        if distinct_at is None:
            return [values[deck.category_at(values_deck, start + k)] for k in range(keep)]
        counter = [0]

        def next_uniform() -> float:
            value = distinct_at(row, counter[0])
            counter[0] += 1
            return value

        return repeat_gen.draw_distinct(
            values, weights, keep, next_uniform, lambda: "the value list"
        )

    return _laid_out(spec, count, run, raws_at, modify, flag, flag_text_out)


def build_body(
    spec: repeat_gen.Spec,
    deal: repeat_gen.Lengths,
    count: int,
    run: _Run,
    over_slots: Callable[[int], list[str]],
    modify: Callable[[int, str, int], str] | None = None,
    flag: Callable[[int, str, int], bool] | None = None,
    flag_text_out: list[str] | None = None,
) -> list[str]:
    """A repeating column over a pack whose BODY keeps a share of its own.

    ``over_slots`` builds the body over the slots, one cell per element, and a row reads the slots
    its length deal gave it. Built an element at a time, the share came down to chance.
    """
    slots = sum(deal.at(count - 1)) if count > 0 else 0
    cells = over_slots(slots) if slots else []

    def raws_at(i: int, _row: int) -> list[str]:
        keep, start = deal.at(i)
        return cells[start : start + keep]

    return _laid_out(spec, count, run, raws_at, modify, flag, flag_text_out)


def _laid_out(
    spec: repeat_gen.Spec,
    count: int,
    run: _Run,
    raws_at: Callable[[int, int], list[str]],
    modify: Callable[[int, str, int], str] | None,
    flag: Callable[[int, str, int], bool] | None,
    flag_text_out: list[str] | None,
) -> list[str]:
    """A repeating column whose elements were LAID OUT over the slot space rather than drawn.

    ``raws_at`` answers with the elements of the row at a position, and every modifier takes them
    one by one. ``flag`` labels each element (see :func:`element_flag`): the label goes to
    ``flag_text_out`` as a list parallel to the values, exactly as a drawn repeat labels its own.
    This path used to leave the flag column empty.
    """
    out: list[str] = []
    for i in range(count):
        row = per_row.absolute_row(run, i)
        raws = raws_at(i, row)
        out.append(repeat_gen.join(modified(raws, row, modify), spec))
        if flag is not None and flag_text_out is not None:
            flag_text_out.append(marks(raws, row, flag, spec))
    return out


def modified(raws: list[str], row: int, modify: Callable[[int, str, int], str] | None) -> list[str]:
    """The elements of a row, each through the column's modifier."""
    return raws if modify is None else [modify(row, raw, k) for k, raw in enumerate(raws)]


def marks(
    raws: list[str], row: int, flag: Callable[[int, str, int], bool], spec: repeat_gen.Spec
) -> str:
    """The label of each element of a row, decided off the RAW elements: once ``missing=`` has
    blanked one, a word and a spiked number look alike. A parallel list of true/false, never a
    running total, so it joins with the separator alone."""
    return spec.separator.join(str(flag(row, raw, k)).lower() for k, raw in enumerate(raws))


def element_flag(
    gen: Gen, spec: repeat_gen.Spec, seed: str, stream_id: str
) -> Callable[[int, str, int], bool] | None:
    """The ``anomaly_flag`` label of ONE element of a repeating listed column, or ``None`` when
    the gen asks for no flag.

    Element k is ``true`` when that element was really spiked and then not blanked — off the very
    ``#anom`` and ``#miss`` draws the element modifier makes, so the label and the value never
    disagree. Shared by every engine: a listed repeat used to print no label at all on the
    in-memory engine and a single ``false`` on the streaming ones.
    """
    if not trim(gen.attrs.get("anomaly_flag") or ""):
        return None
    anomaly = imperfections.parse_anomaly(gen.attrs)
    if anomaly is None:
        return None
    missing = imperfections.parse_missing(gen.attrs)
    anom_at = element_uniforms(seed, stream_id, "#anom", spec.max)
    miss_at = (
        element_uniforms(seed, stream_id, "#miss", spec.max)
        if missing is not None and missing.probability > 0
        else None
    )

    def at(row: int, raw: str, k: int) -> bool:
        if not (anomaly.probability > 0 and anom_at(row, k) < anomaly.probability):
            return False
        # The same question the element modifier answers: an element whose printed value the
        # spike did not move (a word, `0`, any value at factor 1) is not an outlier.
        if imperfections.spike_of(raw, anomaly.factor) is None:
            return False
        return not (
            missing is not None and miss_at is not None and miss_at(row, k) < missing.probability
        )

    return at


def element_uniforms(
    seed: str, stream_id: str, purpose: str, budget: int
) -> Callable[[int, int], float]:
    """The ``anomaly=``/``missing=`` draw for one element of a repeating LISTED column.

    One draw per element, pulled a whole row at a time — the budget is the row's maximum
    length, so which uniform element k gets does not depend on how long its row turned out.
    """
    cache: dict[int, list[float]] = {}

    def draw(row: int, k: int) -> float:
        drawn = cache.get(row)
        if drawn is None:
            drawn = seekable.uniforms(seed, f"{stream_id}{purpose}", row, budget)
            cache.clear()
            cache[row] = drawn
        return drawn[k] if k < len(drawn) else 1.0

    return draw


def _without_repeat(gen: Gen) -> Gen:
    """The same gen with ``repeat`` removed, so the per-element build cannot re-apply it."""
    from ..model import Gen as GenType

    return GenType(gen.type, {k: v for k, v in gen.attrs.items() if k != "repeat"})
