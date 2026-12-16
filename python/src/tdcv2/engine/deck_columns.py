"""In-memory columns whose value for a row is DEALT rather than drawn.

A counter, a number's length group, an advanced_regex weighted choice — built the way the
streaming engine resolves the same cell, so both engines write the same bytes. The port of the
reference's ``sequence/deck-columns.ts``; they live apart from ``memory.py`` because they are
the deck's consumers, not the builder's control flow.
"""

from __future__ import annotations

from collections.abc import Callable
from dataclasses import replace
from typing import TYPE_CHECKING

from ..distribution import deck
from ..generators import advanced_regex, counter, number
from ..prng import permute, seekable
from ..prng.prng import Sfc32
from . import per_row

if TYPE_CHECKING:  # pragma: no cover - typing only
    from ..model import Gen
    from .memory import _Run


def counter_values(gen: Gen, count: int, run: _Run) -> list[str]:
    """An ``increment``/``decrement`` column, counted by population index.

    Inside a subset the population index is the row's rank in the parent's deck, which is what
    the streaming engine counts by too. A child's counter can skip a number where the parent's
    last window is only partly dealt; it never renumbers a row that was already written when the
    run grows.
    """
    ascending = gen.type != "decrement"
    return [counter.value_at(gen.attrs, per_row.pop_index(run, i), ascending) for i in range(count)]


#: Builds ONE value of a gen for one row — the caller's own column builder, handed in so this
#: module does not import the builder it is part of. The list receives the row's anomaly flag.
OneValue = Callable[["Gen", "_Run", list[bool]], str]


def number_length_choices_of(gen: Gen) -> list[number.LengthChoice] | None:
    """The length groups of ``<gen type="number" length="A,B-C" percent="…">``, or ``None``.

    Anything malformed is left to the validator and the generator itself — this only decides
    whether the deck path applies, and it applies only when there is more than one group.
    """
    if gen.type != "number":
        return None
    return number.weighted_length_choices(gen.attrs)


def number_length_values(
    gen: Gen,
    lengths: list[number.LengthChoice],
    count: int,
    run: _Run,
    one: OneValue,
) -> list[str]:
    """``<gen type="number" length="2,10-12" percent="85,15">``: the length GROUP is dealt from a
    deck, the digits are the row's own draw.

    The deck is keyed by ``{stream}#lenpct`` and read at the row's population index, exactly as
    the streaming engine reads it; the digits come from the row's seekable stream through the
    same one-row build the streaming engine runs on the gen pinned to that group. Without a
    column of its own (an inline build), the key comes from the PRNG and the digits follow it in
    order.

    The digits come back bare: ``anomaly=``, ``missing=``, ``mask=`` and ``case=`` are the
    caller's, applied once over the column (see ``number.pin_length``).
    """
    from ..model import Gen as GenType

    seed, stream_id = per_row.layout_draws(run, count, run.prng)
    dealt, at = per_row.layout_deal(
        run,
        count,
        deck.percent_weights(gen.attrs.get("percent"), len(lengths)),
        (seed, f"{stream_id}#lenpct"),
    )
    keyed = stream_id == run.stream_id
    out: list[str] = []
    for i in range(count):
        group = lengths[deck.category_at(dealt, at(i))]
        pinned = GenType(gen.type, number.pin_length(gen.attrs, group))
        if keyed:
            row = per_row.absolute_row(run, i)
            one_run = replace(
                run,
                prng=seekable.generator(seed, stream_id, row),
                rows=[row],
                pops=None,
                per_row=True,
            )
        else:
            one_run = replace(run, per_row=True)
        # The pinned gen carries no modifiers, so this build has no flag to report.
        out.append(one(pinned, one_run, [False]))
    return out


def advanced_regex_column(gen: Gen, count: int, run: _Run) -> list[str]:
    """An ``advanced_regex`` column, walked one row at a time in row order.

    Every draw a row makes comes from its own seekable stream, and every weighted choice
    ``(?%{70:RU;30:US})`` keeps a deck of its own, keyed ``{stream}#arx<k>`` with ``k`` the
    choice's place in the pattern, and deals its next card to the next row that REACHES it. Which
    rows reach a choice nested under another, or under a repeat, is decided by the rows before
    them — never by the rows after — so a longer run deals the same branches to the same rows and
    its shares are exact in every full window of the rows that reached the choice.

    A one-row build, or one without a column of its own, walks its rows as one bucket and deals
    each choice from a deck keyed by a draw.
    """
    limit = (
        advanced_regex.parse_max_length(gen.attrs["regex_max_length"])
        if gen.attrs.get("regex_max_length") is not None
        else run.config.regex_max_length
    )
    program = advanced_regex.compile_pattern(gen.attrs.get("value", ""), limit)
    rows = [advanced_regex._Row() for _ in range(count)]
    deal_advanced_regex_rows(program.root, rows, run.prng, run)
    return [row.out for row in rows]


def deal_advanced_regex_rows(root, rows: list, prng: Sfc32, run: _Run) -> None:
    """Fills ``rows`` the way :func:`advanced_regex_column` deals them.

    Shared with a ``uniq="true"`` column, so it plans from exactly the values the plain column
    would have written and redraws only the rows whose values repeat.
    """
    pair = None if run.per_row and len(rows) == 1 else per_row.keyed(run)
    if pair is None:
        advanced_regex.generate_into(root, rows, prng)
        return
    seed, stream_id = pair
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

    for i, row in enumerate(rows):
        draw = seekable.generator(seed, stream_id, per_row.absolute_row(run, i))
        advanced_regex.generate_into(root, [row], draw, deal)
