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

Every function here answers with the elements as they were drawn, a position at a time and in
order. What happens to them afterwards is in ``modifiers.py``.
"""

from __future__ import annotations

from collections.abc import Callable, Sequence
from dataclasses import replace
from typing import TYPE_CHECKING

from ..distribution import deck
from ..generators import repeat as repeat_gen
from ..model.config import Gen, HeldElement
from ..prng import permute, seekable
from . import per_row, repeat_shares
from .modifiers import ColumnKey, RawList

if TYPE_CHECKING:  # pragma: no cover - typing only
    from .memory import _Run

#: The list at a position of a column.
ListAt = Callable[[int], RawList]


def without_repeat(gen: Gen) -> Gen:
    """The same gen with ``repeat`` removed, so the per-element build cannot re-apply it."""
    return Gen(gen.type, repeat_gen.without(gen.attrs))


def drawn_lists(
    gen: Gen, spec: repeat_gen.Spec, count: int, run: _Run, key_of: ColumnKey
) -> ListAt:
    """The lists of a repeating column; ``gen`` carries no modifier. ``key_of`` answers with the
    stream the column is laid out on; a walk in order never asks for it."""
    from . import memory

    # order="sequential" with a fixed repeat: the row's values are decided by its position, so
    # there is nothing to lay out and nothing to draw.
    walked = memory.walked_elements(gen, spec, run.base_dir, run.packs.data_roots)
    if walked is not None:
        return lambda position: RawList(walked(position))
    # A listed column deals every element of every row from one deck and reads the slots the length
    # deck gave the row; anything drawn takes one sub-stream per element. Which of the two is the
    # streaming engine's own split.
    listed = per_row.listed_values(gen, run)
    seed, stream_id = key_of()
    deal = run.lengths or repeat_gen.RepeatDeal(spec, seed, stream_id)
    run = replace(run, lengths=None)
    if listed is not None:
        return _listed_lists(*listed, spec, deal, run, seed, stream_id)
    # A pack whose own body keeps a share is built over the slots — but not under `distinct`, where
    # a cell chooses its values rather than being dealt them, and not for a cell drawn again, which
    # keeps the slots its elements were dealt (`held_elements.py`).
    redrawn = any(element.body is not None for element in gen.held or ())
    if (
        not spec.distinct
        and not redrawn
        and gen.type == "template"
        and per_row._pack_needs_whole_column(gen, run)
    ):
        return _lists_of_body(gen, deal, count, run, seed, stream_id)
    return _lists_of_draws(gen, deal, run, seed, stream_id)


def _lists_of_draws(
    gen: Gen, deal: repeat_gen.Lengths, run: _Run, seed: str, stream_id: str
) -> ListAt:
    """A repeating column of DRAWN values.

    Element k of a row comes off the row's own ``#e{k}`` stream, so the row still resolves
    alone — which is also what lets a worker render a range of rows without seeing the rest.
    """
    from . import memory

    single = without_repeat(gen)
    group_at = repeat_shares.length_group_at(single, seed, stream_id)
    walks = repeat_shares.element_walks(single, run.config.regex_max_length, seed, stream_id)
    held = gen.held

    def element(k: int, start: int) -> Gen:
        dealt = held[k] if held is not None else None
        if dealt is not None and dealt.gen is not None:
            own = dealt.gen
        else:
            own = single if group_at is None else group_at(start + k)
        walk = dealt.walk if dealt is not None else None
        if walk is None and walks is not None:
            walk = walks()
        if walk is not None:
            return replace(own, held=[HeldElement(None, walk=walk)])
        return own if dealt is None else replace(own, held=[dealt])

    def at(position: int) -> RawList:
        row = per_row.absolute_row(run, position)
        keep, start = (deal.keep_at(position), 0) if group_at is None else deal.at(position)
        elements = [element(k, start) for k in range(keep)]

        def again(k: int, suffix: str) -> str:
            stream = f"{stream_id}#e{k}{suffix}"
            one_run = replace(
                run,
                prng=seekable.generator(seed, stream, row),
                # One element of one row, off the element's own stream. Without this the build would
                # take the whole-column per-row path and redraw from the COLUMN's stream, losing the
                # `#e{k}` the streaming engine uses.
                per_row=True,
                # The row and the element's stream travel with it, as the streaming engine hands
                # them over: a generator pack seeds its body from them. Without them every element
                # of every row seeded the body alike, and a list inside the pack, laid out over its
                # one row, gave the same value each time: `common.internet.email` repeated on one
                # domain word.
                rows=[row],
                column_seed=seed,
                column_stream_id=stream,
            )
            return memory.one_value(elements[k], one_run)

        return RawList([again(k, "") for k in range(keep)], again)

    return at


def _listed_lists(
    values: list[str],
    weights: Sequence[int],
    spec: repeat_gen.Spec,
    deal: repeat_gen.Lengths,
    run: _Run,
    seed: str,
    stream_id: str,
) -> ListAt:
    """A repeating column of LISTED values: the values deck is dealt over the slot space, and a row
    reads the slots its length deal gave it."""
    if spec.distinct:
        return lambda position: RawList(
            chosen(
                values,
                weights,
                spec,
                deal.keep_at(position),
                seed,
                stream_id,
                per_row.absolute_row(run, position),
            )
        )
    dealt = deck.deck_of(weights, permute.key(seed, stream_id))

    def at(position: int) -> RawList:
        keep, start = deal.at(position)
        return RawList([values[deck.category_at(dealt, start + k)] for k in range(keep)])

    return at


def chosen(
    values: Sequence[str],
    weights: Sequence[int],
    spec: repeat_gen.Spec,
    keep: int,
    seed: str,
    stream_id: str,
    row: int,
) -> list[str]:
    """The elements of a row under ``distinct="true"``, for every engine.

    ``distinct`` leaves the deck behind: a row that must not repeat itself has to CHOOSE from the
    pool, and a choice cannot be read off a dealt slot. One uniform per pick off the row's own
    ``#dist`` stream, budgeted at the maximum length, so the row still resolves alone.
    """
    draws = iter(seekable.uniforms(seed, f"{stream_id}#dist", row, spec.max))
    return repeat_gen.draw_distinct(
        values, weights, keep, lambda: next(draws, 1.0), lambda: "the value list"
    )


def _lists_of_body(
    gen: Gen, deal: repeat_gen.Lengths, count: int, run: _Run, seed: str, stream_id: str
) -> ListAt:
    """A repeating column over a pack whose BODY keeps a share of its own.

    The body is built over the slots, one cell per element, and a row reads the slots its length
    deal gave it. Built an element at a time, the share came down to chance.
    """
    from . import memory

    # The column's own build over the slots, not a row's: the body lays its shares out over them.
    over_slots = replace(
        run,
        stream_id=stream_id,
        config=replace(run.config, seed=seed),
        column_seed=None,
        column_stream_id=None,
        per_row=False,
        rows=None,
    )
    slots = sum(deal.at(count - 1)) if count > 0 else 0
    cells = memory._column_values(without_repeat(gen), slots, over_slots) if slots else []

    def at(position: int) -> RawList:
        keep, start = deal.at(position)
        return RawList(cells[start : start + keep])

    return at
