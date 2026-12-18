"""``repeat=`` built in memory the way the streaming engine builds it.

A repeating column has two deals, not one. How MANY values a row keeps is dealt from the lengths
deck (``#replen``, see ``generators/repeat.repeat_deal``), by the row's own population index.
What those values ARE then depends on the generator: a list is dealt from a values deck over the
slot space and read at the row's slots, while anything drawn takes one seekable sub-stream per
element, ``#e0``, ``#e1``, and so on.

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
from ..prng import permute, seekable
from . import per_row

if TYPE_CHECKING:  # pragma: no cover - typing only
    from ..model import Gen
    from .memory import _Run


def build_draws(
    spec: repeat_gen.Spec,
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
    deal = repeat_gen.repeat_deal(spec, seed, stream_id)
    single = _without_repeat(gen)
    out: list[str] = []
    for i in range(count):
        row = per_row.absolute_row(run, i)
        keep, _ = deal(per_row.pop_index(run, i))
        parts: list[str] = []
        marks: list[str] = []
        for k in range(keep):
            flags = [False]

            # A drawn generator has no pool to draw down, so `distinct` is rejection
            # sampling on fresh sub-streams — the same ids the reference uses, so the two
            # agree value for value.
            def draw_at(suffix: str, k: int = k, flags: list[bool] = flags, row: int = row) -> str:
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
                    # `pops` goes for the same reason `rows` is narrowed: under `parent=` the
                    # subset's population indices rode along, and a pack body built for this
                    # one row read the FIRST of them — every element answered for the subset's
                    # first row.
                    pops=None,
                    column_seed=seed,
                    column_stream_id=element,
                )
                return one(single, one_run, flags)

            chosen = (
                repeat_gen.redraw_until_fresh(parts, gen.type, draw_at)
                if spec.distinct
                else draw_at("")
            )
            parts.append(chosen)
            marks.append(str(flags[0]).lower())
        out.append(repeat_gen.join(parts, spec))
        # A parallel list of true/false, never a running total — accumulating it would mean
        # nothing — so it joins with the separator alone.
        if flag_text_out is not None:
            flag_text_out.append(spec.separator.join(marks))
    return out


def build_layout(
    spec: repeat_gen.Spec,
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
    it. ``flag`` labels each element (see :func:`element_flag`): the label goes to
    ``flag_text_out`` as a list parallel to the values, exactly as a drawn repeat labels its own.
    This path used to leave the flag column empty.
    """
    deal = repeat_gen.repeat_deal(spec, seed, stream_id)
    values_deck = deck.deck_of(weights, permute.key(seed, stream_id))

    # `distinct` leaves the deck behind: a row that must not repeat itself has to CHOOSE from
    # the pool, and a choice cannot be read off a dealt slot. One uniform per pick off the row's
    # own stream, budgeted at the maximum length, so the row still resolves alone.
    distinct_at = element_uniforms(seed, stream_id, "#dist", spec.max) if spec.distinct else None

    out: list[str] = []
    for i in range(count):
        row = per_row.absolute_row(run, i)
        keep, start = deal(per_row.pop_index(run, i))
        parts = []
        if distinct_at is not None:
            counter = [0]

            def next_uniform(row: int = row, counter: list[int] = counter) -> float:
                assert distinct_at is not None
                value = distinct_at(row, counter[0])
                counter[0] += 1
                return value

            raws = repeat_gen.draw_distinct(
                values, weights, keep, next_uniform, lambda: "the value list"
            )
        else:
            raws = [values[deck.category_at(values_deck, start + k)] for k in range(keep)]
        parts = [modify(row, raw, k) if modify is not None else raw for k, raw in enumerate(raws)]
        out.append(repeat_gen.join(parts, spec))
        # Decided off the RAW elements: once `missing=` has blanked one, a word and a spiked
        # number look alike.
        if flag is not None and flag_text_out is not None:
            flag_text_out.append(
                spec.separator.join(str(flag(row, raw, k)).lower() for k, raw in enumerate(raws))
            )
    return out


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
    if not (gen.attrs.get("anomaly_flag") or "").strip():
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
