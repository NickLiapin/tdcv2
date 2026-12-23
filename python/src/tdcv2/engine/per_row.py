"""How the in-memory engine derives a column the way the streaming engine does.

The two engines were built on different ideas of randomness. Engine 1 threaded one PRNG
through every sequence in declaration order, so a column's values depended on how many draws
the columns before it had made; engines 2 and 3 derive each cell from ``(seed, stream_id,
row)`` and are independent of one another. Two architectures, and no seed could ever make
them agree.

This module is engine 1 adopting the second scheme — the port of the reference's
``sequence/per-row.ts``, with the same names so the two can be read side by side. It holds
the pieces that decide how: which generators may be built row by row, what a column is
called on the wire, and the exact layout a list of values gets.
"""

from __future__ import annotations

import math
from collections.abc import Sequence
from dataclasses import replace
from typing import TYPE_CHECKING

from ..distribution import deck
from ..generators import advanced_regex
from ..generators import file as file_gen
from ..lib.text import split_list
from ..prng import permute
from ..prng.prng import Sfc32

if TYPE_CHECKING:  # pragma: no cover - typing only
    from ..model import Gen
    from .memory import _Run


def for_stream(run: _Run, stream_id: str, mask: list[bool] | None = None) -> _Run:
    """The same run, told which column it is building.

    Independent generators derive from ``(seed, stream_id, row)`` so this engine and the
    streaming one agree; everything else ignores it. A fresh object rather than a mutable
    field — two columns must never see each other's name.

    The mask, when the column has one, records the ABSOLUTE row each drawn position belongs
    to. A parented column is built compacted, one value per applicable row, while the
    streaming engine derives it at the row's real index.
    """
    rows = rows_of(mask) if mask is not None and not all(mask) else None
    return replace(run, stream_id=stream_id, rows=rows)


def with_rows(run: _Run, stream_id: str, rows: list[int]) -> _Run:
    """The run for a column whose drawn positions are known rows outright.

    A ``<mix>`` case is the reason this exists: its rows are not a contiguous run and not a
    mask over the whole set either — they are whichever rows the deck dealt that case. They come
    in the order of the file, so a position is the row's number in its group.
    """
    return replace(run, stream_id=stream_id, rows=list(rows))


def redraw(run: _Run, row: int, stream_id: str, prng: Sfc32) -> _Run:
    """The run a REDRAW happens under: one row, no column name of its own.

    A ``<distinct>`` repair asks a generator for another value, and the streaming engine asks
    with a context like this — so no whole-column layout can fire on a build of one row and
    hand back the same value it was trying to replace. The stream arrives as the PRNG drawn from
    it. The row stays named: a generator may read other columns on it (``missing_when=``, a
    distribution's parameter), and it is the redrawn row's cells it has to read.
    """
    return replace(
        run,
        stream_id=None,
        rows=[row],
        per_row=True,
        column_seed=None,
        column_stream_id=stream_id,
        prng=prng,
    )


def rows_of(mask: list[bool]) -> list[int]:
    """The absolute row index of each position a masked column draws."""
    return [i for i, on in enumerate(mask) if on]


def keyed(run: _Run) -> tuple[str, str] | None:
    """The seed and column name this build draws under, when it has both.

    An inline generator or a nested build has no column of its own, so there is nothing to
    key by and the caller falls back to the shared PRNG.
    """
    if run.stream_id is None:
        return None
    return (run.config.seed, run.stream_id)


def absolute_row(run: _Run, position: int) -> int:
    """The absolute row a drawn position belongs to.

    Counters read the POSITION for their value, and the streaming engine does the same. Their
    random draws are keyed by the row instead, which is why the two numbers have to be told
    apart — and so is a time axis (timeseries, a pattern stretched over the run), whose row 7
    is row 7 of the run whichever subset produced it.
    """
    if run.rows is None:
        return position
    return run.rows[position] if position < len(run.rows) else position


#: Generators whose value for a row depends on nothing but that row. The streaming engine
#: already builds these one row at a time; this list is what lets the in-memory engine do the
#: same. A generator is off it when its column is a PLAN rather than a series of draws —
#: ``text`` most clearly, since even an unweighted list is spread evenly over the column and
#: permuted rather than picked per row (``exact_text_layout`` handles that instead). The rest
#: are conditional and checked in ``per_row_buildable``.
PER_ROW_TYPES = frozenset(
    {"number", "regex", "symbol", "date", "template", "file", "advanced_regex"}
)

#: Types the streaming engine builds INLINE — it reads the row's position rather than
#: deriving a value from the row — and whose ``anomaly=``/``missing=`` draws it therefore
#: takes from dedicated ``#anom`` and ``#miss`` streams instead of from the generator's own.
INLINE_ANOMALY_TYPES = frozenset({"text", "increment", "decrement", "timeseries", "pattern"})


def keys_modifier_draws(gen_type: str | None, run: _Run) -> bool:
    """Whether this build takes its ``anomaly=``/``missing=`` draws off the column's ``#anom``
    and ``#miss`` streams, keyed by the row, rather than off the PRNG it was handed.

    The inline types always do. So does every column built WHOLE — a pack, a file, a share
    declared inside a pack body, a number's length groups, a walk in order — because the
    streaming engines lay those out and then apply both modifiers on the keyed streams, a row at
    a time. Only a one-row build draws them off its own PRNG: that PRNG is the row's seekable
    stream, which is exactly what the streaming engines hand the same build.

    An http column is the exception that is not laid out: the streaming engines resolve it a
    row at a time through the one-row build, so its modifiers follow that build's stream.
    """
    if gen_type in INLINE_ANOMALY_TYPES:
        return True
    return not run.per_row and gen_type != "http"


def weighted_template_pack(gen: Gen, run: _Run) -> tuple[list[str], list[int]] | None:
    """A ``<gen type="template">`` pointing at a pack that carries its own weights, as the values
    and the deck weights — its line counts, as written.

    The same resolution the streaming engine does, so both deal the same pack from the same
    deck. A synthetic address (``person.b_day`` and its kind) is resolved inside the generator
    and has no pack file behind it, so asking the registry would throw rather than answer. The
    lists are the pack's own, not copies: a deck's shape is cached by its weights, and a pack's
    must be worked out once per run, not once per row.
    """
    if gen.type != "template":
        return None
    address = gen.attrs.get("value", "")
    locale = gen.attrs.get("local") or run.config.locale
    if not address or not run.packs.exists(address, locale):
        return None
    entry = run.packs.load(address, locale)
    return (entry.values, entry.weights) if entry.weighted and entry.weights else None


def per_row_buildable(gen: Gen, count: int, run: _Run) -> bool:
    """Can this generator be built row by row?

    The recursion stops on ``run.per_row``, not on the count. The per-row loop builds each row by
    calling the generator again with a count of one, and that inner call must take the ordinary
    path or the loop never ends. It used to stop on ``count <= 1`` instead, which refused a
    GENUINE one-row column along with it — a run of ``count="1"``, or a ``<mix>`` case whose
    quota came to a single row. Those fell back to the threaded PRNG while the streaming engines
    drew from the seekable stream, so one config produced two different datasets depending on
    which engine ran it. A one-row build is one row either way; what tells the two apart is
    whether we are already inside one.
    """
    if count <= 0 or run.stream_id is None or run.per_row:
        return False
    if gen.type not in PER_ROW_TYPES:
        return False
    attrs = gen.attrs
    # order="sequential" reads the position, never the randomness.
    if attrs.get("order") == "sequential":
        return False
    # A weighted file column and a pack that declares shares are both exact quotas over the
    # whole column: the streaming engine lays them out the way it lays out weighted text, so
    # this engine must too, not draw per row.
    if attrs.get("weight") is not None:
        return False
    # `sample="exact"` on a quantile read is a PLAN too: every row takes its own point on the
    # sorted sample, and which point follows from a scatter over the whole column. Built a row at
    # a time it would see a count of one and hand every row the median.
    if (attrs.get("sample") or "").strip() == "exact":
        return False
    if weighted_template_pack(gen, run) is not None:
        return False
    # A pack GENERATOR may declare a share too. Its values are computed rather than listed,
    # so there is no list to lay out — the whole column is built at once or the quota is
    # wrong, and the streaming engine refuses it outright.
    if gen.type == "template" and _pack_needs_whole_column(gen, run):
        return False
    # A PLAIN pack — a value list with no weights — is laid out over the whole column now,
    # exactly as a plain text list is, so it must not be drawn per row either. A per-row pick
    # leaves every value's count to chance, and inside a <uniq> that chance decided whether
    # the run collects.
    if gen.type == "template" and _plain_pack_values(gen, run) is not None:
        return False
    # A PLAIN file list, same reason — its weighted cousin is excluded by `weight=` above, a
    # `row=`-linked read below, and a quantile read stays per-row: it is a distribution, not
    # a bag, and the streaming engine expects it to arrive a row at a time.
    if gen.type == "file" and (attrs.get("read") or "").strip() != "quantile":
        return False
    # A weighted choice inside an advanced_regex — `(?%{RU:70|US:20|DE:10})` — is a quota over
    # the column like any other share. Decided one row at a time it awards every row to the
    # largest share: 100% RU, not 70/20/10.
    if gen.type == "advanced_regex" and advanced_regex.has_weighted_choice(attrs.get("value", "")):
        return False
    # `row=` links several columns to ONE row of a file. That choice belongs to the row as a
    # whole, not to any single column reading from it.
    if (attrs.get("row") or "").strip():
        return False
    # `percent=` on ANY type, not just text: a number can apportion its LENGTH groups the same
    # exact way (`length="2,10-12" percent="85,15"`).
    if attrs.get("percent") is not None:
        return False
    # `repeat=` apportions the LENGTHS exactly across the column — how many rows get two
    # elements, how many get five. That plan is separate, and taking this path would skip it.
    return attrs.get("repeat") is None


def _plain_pack_values(gen: Gen, run: _Run) -> list[str] | None:
    """The value list of a PLAIN pack — no weights, no generator body — or ``None``."""
    address = gen.attrs.get("value", "")
    locale = gen.attrs.get("local") or run.config.locale
    if not address or not run.packs.exists(address, locale):
        return None
    entry = run.packs.load(address, locale)
    if entry.is_generator or entry.weighted or not entry.values:
        return None
    return list(entry.values)


def _plain_list_values(gen: Gen, run: _Run) -> list[str] | None:
    """A plain pack's or a plain file's value list — no weights, no rows, no quantile — or None."""
    if gen.type == "template":
        return _plain_pack_values(gen, run)
    attrs = gen.attrs
    if (
        gen.type == "file"
        and attrs.get("weight") is None
        and not (attrs.get("row") or "").strip()
        and (attrs.get("read") or "").strip() != "quantile"
        and attrs.get("order") != "sequential"
    ):
        try:
            values = file_gen.load(attrs, run.base_dir, run.packs.data_roots)
        except Exception:
            # Unreadable is the per-row path's to report, when a row first touches it.
            return None
        return values or None
    return None


def _pack_needs_whole_column(gen: Gen, run: _Run) -> bool:
    from . import router

    address = gen.attrs.get("value", "")
    locale = gen.attrs.get("local") or run.config.locale
    if not address or not run.packs.exists(address, locale):
        return False
    try:
        return router._needs_whole_column(run.packs, address, locale)
    except (ValueError, OSError):
        # An address that does not resolve is the validator's problem, not this one's.
        return False


def listed_values(gen: Gen, run: _Run) -> tuple[list[str], Sequence[int]] | None:
    """The value list and the deck weights a column lays out, when its values are LISTED.

    Three of them, and the streaming engine sends all three down one path: a ``text`` list, a
    weighted file column, a weighted pack. It has no separate uniform case, so an unweighted
    ``text`` list arrives here too, with equal weights. Anything else returns ``None`` and is
    drawn per row.
    """
    attrs = gen.attrs
    if attrs.get("order") == "sequential":
        return None
    if attrs.get("weight") is not None:
        # `row=` links whole rows of the file; the choice is not this column's.
        if (attrs.get("row") or "").strip():
            return None
        weighted = file_gen.load_weighted(attrs, run.base_dir, run.packs.data_roots)
        return (weighted.values, weighted.weights) if weighted is not None else None
    pack = weighted_template_pack(gen, run)
    if pack is not None:
        return pack
    # A PLAIN pack or a PLAIN file list is dealt like a plain text list, from equal weights — the
    # streaming engine's road, so a repeat over one lands on the same values on every engine.
    plain = _plain_list_values(gen, run)
    if plain is not None:
        return (plain, deck.equal_weights(len(plain)))
    if gen.type != "text":
        return None
    values = split_list(attrs.get("value") or "")
    return (values, deck.percent_weights(attrs.get("percent"), len(values)))


def layout_draws(run: _Run, count: int, prng: Sfc32) -> tuple[str, str]:
    """The seed and stream a layout is keyed by.

    A column's own, when the build has one and covers more than a single row — the same pair the
    streaming engine keys the same column by, so both deal the same deck. A build that has no
    column of its own (an inline generator inside a pack body) or that is building ONE row draws
    a key from its own PRNG instead.

    The one-row case is the one that matters. A per-row build hands every row the column's
    identity and a count of one; keyed by the column, every row would read card 0 of the same
    window and get the same value. Drawn from the row's own stream, the key is the row's, and a
    deck dealt once is an exactly weighted pick.
    """
    pair = None if run.per_row and count == 1 else keyed(run)
    if pair is not None:
        return pair
    # An sfc32 draw is a 32-bit integer over 2^32, so this is that integer exactly.
    return (str(math.floor(prng.next() * 2**32)), "#drawn")


def deals_whole_run(run: _Run, count: int) -> bool:
    """Whether a layout over ``count`` positions of this build is dealt whole-run.

    Only inside a uniq (``run.whole_run``), and never for a ONE-ROW build: a row built on its
    own — a keyed ``<mix>`` branch, a redraw — is a pick, and a whole-run deck of one card would
    hand every such row the largest share.
    """
    return run.whole_run and not (run.per_row and count == 1)


def layout_deck(run: _Run, count: int, weights: Sequence[int], draws: tuple[str, str]) -> deck.Deck:
    """The deck a layout over ``count`` positions deals from, read at the positions.

    Windowed everywhere but inside a uniq; there, whole-run over the positions (see
    :func:`deals_whole_run`). A listed column, a ``<mix>`` and a number's length groups take
    their deck from here, so each has one road whichever kind it gets.
    """
    seed, stream_id = draws
    if deals_whole_run(run, count):
        return deck.deck_for_whole_run(count, weights, seed, stream_id)
    return deck.deck_of(weights, permute.key(seed, stream_id))


def exact_text_layout(
    values: list[str], weights: Sequence[int], count: int, run: _Run, prng: Sfc32
) -> list[str]:
    """A list of values dealt from a deck, the way the streaming engine deals it.

    ``weights`` are the deck's integer weights — a mask's, a pack's line counts, equal ones for a
    plain list. Position ``i`` gets the card its number is dealt (see ``distribution/deck.py``),
    so nothing here reads ``count`` except to know how many positions to fill: a longer run deals
    the same cards to the same rows and more after them.
    """
    if count <= 0:
        return []
    dealt = layout_deck(run, count, weights, layout_draws(run, count, prng))
    return [values[card] for card in deck.categories(dealt, 0, count)]


def lists_at(lists, row: int):
    """Row ``row``'s view of the list columns, for the list functions — or nothing to read."""
    if not lists:
        return None

    def elements(name: str) -> list[str] | None:
        found = lists.get(name)
        return None if found is None else found(row)

    return elements
