"""The streaming engine: a row is computed from its own index, and nothing else is kept.

The in-memory engine materializes every column before writing a byte, so a run costs memory
proportional to its size. That is the right trade for a thousand rows and impossible for a billion.
Here each value is a function of the row number, so memory is proportional to the WIDTH of one row
and a file of any length costs the same.

Two things make that possible: draws keyed by ``seed | stream | index`` instead of taken in order,
and decks (``distribution/deck.py``) — every exact share is a fixed window of cards shuffled per
window by a permutation that can be evaluated at one position, so a row reads its card from its
own index and never from the run's length. The same deal carries everything that divides a column
into shares: ``percent=``, ``<mix>``, weighted packs, weighted file columns, ``repeat=`` lengths,
the length groups of a weighted number, and ``sample="exact"``.

A group of rows — a ``parent=`` child, a ``<mix>`` case, a ``<switch>`` or ``if=`` branch — numbers
its rows 0, 1, 2 … in the order of the file, as the in-memory engine does by building the group's
rows alone. ``stream_domain.py`` finds that number by counting (``distribution/tally.py``).

What this engine will not do, it refuses BY NAME rather than approximating. A weighted choice
inside ``advanced_regex``, a percent-weighted ``uniq``: each needs the whole column at once, and
answering from one row would produce data that looks right and is not. Those configs belong to
another engine, and the router sends them there.
"""

from __future__ import annotations

from collections.abc import Callable, Hashable, Iterator, MutableMapping, Sequence
from copy import copy
from dataclasses import dataclass, replace
from functools import partial
from pathlib import Path
from typing import NamedTuple

from ..compute import evaluate_row as compute_row
from ..date import gen as date_gen
from ..date.kept import keep_date, parts_of
from ..distribution import deck
from ..expr import as_condition
from ..expr.match_key import match_key
from ..format import interpolate
from ..format.transforms import gen_formatter
from ..generators import advanced_regex, http_column, imperfections, number, quantile
from ..generators import counter as counter_gen
from ..generators import date_offset as date_offset_gen
from ..generators import file as file_gen
from ..generators import formula as formula_gen
from ..generators import repeat as repeat_gen
from ..generators.date_offset import NO_DATE, Instant
from ..lib import numbers
from ..lib.one_at_a_time import OneAtATime
from ..lib.text import split_list, trim
from ..model.config import Config, Gen, Group, HeldElement, Line, SequenceSpec
from ..packs import DataPacks
from ..packs.dynamic_address import is_dynamic_template
from ..pattern import gen as patterns
from ..prng import permute, seekable
from ..prng.prng import create
from ..sequence import assertions, list_items, row_link_scope, settled_cells
from ..sequence import instants as instants_mod
from ..sequence import pool as pool_mod
from ..sequence.cell_notes import DealtPart
from ..sequence.composed import composes_own_value, field_gens, uniq_fields, uniq_needs_column
from ..sequence.distinct_repair import (
    DEALT,
    DRAWN,
    FIXED,
    KEEP_NOTHING,
    KEEP_PICK,
    RowCell,
    missing_text_of,
    redraw_until_fresh,
    redraw_until_fresh_at,
    repeats_on_row,
    settle_row,
)
from ..sequence.uniq_blocks import RowReader, group_keys, ties_of_group
from ..sequence.uniq_redraw import redrawn_cell_at
from ..stats import timeseries
from . import (
    distinct_shares,
    dynamic_template,
    each,
    group_members,
    http_uniq,
    memory,
    no_rows,
    pack_generator,
    pack_redraw,
    repeat_keyed,
    repeat_shares,
    stream_refusals,
)
from . import group_pool as group_pool_mod
from . import row_pool as row_pool_mod
from .dealt_parts import DealtAt
from .drawn_values import (
    BeforeTheGroup,
    drawn_gen,
    drawn_name,
    groups_to_settle,
    parent_column,
    printed,
)
from .held_elements import HeldAt, HeldColumn, held_elements
from .stream_domain import (
    Column,
    Domain,
    ParentCapable,
    Partition,
    advertise_fields,
    dealt_partition,
    deck_over,
    domain_of,
    full_domain,
    rows_in_turn,
)
from .stream_errors import StreamError, UnsupportedError, unsupported
from .stream_partitions import (
    conditional_partition,
    nested_switch_partition,
    switch_partition,
)
from .switch_branches import branch_bodies

# The types whose value is built here, and whose modifiers therefore apply here too.
INLINE_TYPES = frozenset({"text", "increment", "decrement", "timeseries", "pattern"})

#: The date behind each row's cell: what a streaming column answers in place of the in-memory
#: engine's list.
Dates = Callable[[int], Instant]

# Beyond this many combinations a uniq index no longer fits a double exactly.
SAFE_UNIQ_CAP = 9007199254740992


@dataclass(frozen=True, slots=True)
class Built:
    """One generator's contribution: its column, whether a child may filter on it, and its flag.

    ``items`` has the elements of each row when a row of the column can hold a list, and ``dates``
    the date each row was printed from when a row can print one (see ``sequence/instants.py``).
    """

    column: Column
    parent: ParentCapable | None = None
    flag_name: str | None = None
    flag: Column | None = None
    items: list_items.Items | None = None
    dates: Dates | None = None
    #: What a deck chose for a row before the value was drawn: a ``<mix>``'s case, a number's
    #: length group, the length of a list. A ``<distinct>`` that draws the cell again stays with it.
    pick_at: Callable[[int], int | None] | None = None
    #: What the elements of a row's cell were dealt, beside that (``held_elements.py``).
    held_at: HeldAt | None = None
    #: What each part of a row's cell was dealt (``dealt_parts.py``), for a mix and a switch.
    dealt_at: DealtAt | None = None

    def elements(self) -> list_items.Items:
        """The elements of a row: its list, or its single value as a list of one."""
        return list_items.items_by(self.column, _no_separator) if self.items is None else self.items


class CaseRows(NamedTuple):
    """One ``<case>`` over its rows: the value it gives a row, the elements in it, and the date it
    was printed from — ``None`` when the case can never print one."""

    value_at: Callable[[int], str]
    items_at: list_items.Items
    dates: Dates | None
    #: What each part of the cell was dealt.
    dealt_at: Callable[[int], list[DealtPart]]


def _dealt_to_gen(built: Built) -> DealtAt:
    """What a ``<gen>`` of a case was dealt, by row."""
    pick_at, held_at = built.pick_at, built.held_at
    return lambda row: [
        DealtPart(
            None if pick_at is None else pick_at(row),
            built.column(row) or "",
            None if held_at is None else partial(held_at, row),
        )
    ]


def _dealt_to_branch(built: Built) -> DealtAt:
    """What the parts of a nested ``<mix>`` or ``<switch>`` were dealt, by row."""
    assert built.dealt_at is not None
    return built.dealt_at


def _dates_of_part(part_at: Callable[[int], int], parts: list[Dates | None]) -> Dates | None:
    """The date behind each row of a column whose rows are divided among ``parts``, or ``None``
    when none of them can print one."""
    if all(dates is None for dates in parts):
        return None

    def at(row: int) -> Instant:
        k = part_at(row)
        dates = None if k < 0 else parts[k]
        return None if dates is None else dates(row)

    return at


class PoolRef(NamedTuple):
    """A pool reference opened up, so that a ``<distinct>`` group can ask about its pick."""

    name: str
    pool: str
    table: pool_mod.PoolTable
    expression: str
    equality: tuple[str, str] | None
    buckets: dict[str, list[int]] | None
    #: Does this reference cover the row — is the row inside its ``parent=``?
    covers: Callable[[int], bool]


def _draw_pool_member(
    seed: str, ref_name: str, candidates: list[int], row: int, attempt: int
) -> int:
    """Draw one of ``candidates`` for ``row``, on the reference's own stream.

    Attempt 0 is the plain stream, so a reference in no group produces exactly what it always
    did. A repair draw is a NEW stream named for the attempt. Both names are part of the
    cross-language contract.
    """
    stream = (
        pool_mod.ref_stream(ref_name)
        if attempt == 0
        else f"{pool_mod.ref_stream(ref_name)}#ed{attempt}"
    )
    slot = seekable.next_int(seed, stream, row, len(candidates))
    return candidates[slot] if slot < len(candidates) else 0


def _remember_rows(column: Column, window: int) -> Column:
    """The column, keeping its last ``window`` rows — for a column an ``http`` sends as ``in=``.

    Row ``i`` lives in slot ``i % window`` until a row ``window`` away takes it; a batch and the
    ones read ahead of it are consecutive rows inside the window, so none pushes out another. Each
    slot holds one ``(row, value)`` tuple swapped in a single assignment, safe beside the http
    prefetch. See :func:`http_column.input_windows`.
    """
    slots: list[tuple[int, str | None]] = [(-1, None)] * window

    def remembered(row: int) -> str | None:
        seen, value = slots[row % window]
        if seen == row:
            return value
        value = column(row)
        slots[row % window] = (row, value)
        return value

    return remembered


def _remember_last_row(column: Column) -> Column:
    """The column, answering a repeat read of the row it last answered without drawing again.

    The row and its value live in ONE tuple, swapped in a single assignment, so a reader on
    another thread (the http prefetch) can never see one row's number beside another's value.
    """
    last: list[tuple[int, str | None]] = [(-1, None)]

    def remembered(row: int) -> str | None:
        seen, value = last[0]
        if seen == row:
            return value
        value = column(row)
        last[0] = (row, value)
        return value

    return remembered


class StreamEngine:
    __slots__ = (
        "again",
        "base_dir",
        "build_only",
        "columns",
        "config",
        "count",
        "dealt",
        "exact_uniq",
        "held",
        "http",
        "instant_columns",
        "joint_decks",
        "lists",
        "now_millis",
        "on_progress",
        "on_uniq_plan",
        "one_reader",
        "packs",
        "parents",
        "picks",
        "pool_tables",
        "row_pools",
        "seed",
        "uniq_plan",
        "walked",
        "walks_choices",
    )

    def __init__(
        self,
        config: Config,
        packs: DataPacks,
        now_millis: int,
        base_dir: Path | None,
        exact_uniq: bool = False,
        on_progress=None,
        uniq_plan=None,
        on_uniq_plan=None,
        build_only: bool = False,
        read_again: bool = False,
        again: pack_redraw.DrawnAgain | None = None,
        walks_choices: bool = False,
    ) -> None:
        self.build_only = build_only
        #: Set when the body of a pack is built to draw a cell of it again (``pack_redraw.py``).
        self.again = again
        #: Set with it, and for the columns it leaves alone too: a weighted choice in a pattern,
        #: which the streaming engines refuse, is walked from the first row on.
        self.walks_choices = walks_choices
        #: Held while a row is worked out, for a finished run read by several threads.
        self.one_reader = OneAtATime()
        self.uniq_plan = uniq_plan
        self.on_uniq_plan = on_uniq_plan
        self.config = config
        self.packs = packs
        self.now_millis = now_millis
        self.base_dir = base_dir
        self.seed = config.seed
        self.count = config.count
        self.columns: MutableMapping[str, Column] = {}
        self.parents: dict[str, ParentCapable] = {}
        self.exact_uniq = exact_uniq
        self.on_progress = on_progress
        # Every `type="http"` column of the run, fetched batch by batch as rows are read.
        # The service must be asked once, so its answers are kept when the columns are read more
        # than once: checked for repeats and then written, or taken out of one TDC again.
        self.http = http_column.HttpSession(
            config.seed,
            str(base_dir) if base_dir else ".",
            keep_answers=read_again or bool(http_uniq.sequences(config)),
        )
        # Pools are computed before anything streams — small, and off a derived seed, so the
        # bounded-memory promise is untouched and no other column moves.
        self.pool_tables = memory.build_pool_tables(config, packs, now_millis, base_dir)
        # The list columns' elements, and the per-row pools — each read lazily, row by row.
        self.lists: dict[str, Callable[[int], list[str]]] = {}
        self.row_pools: dict[str, row_pool_mod.RowPoolAccess] = {}
        # The date behind each cell of the columns that can print one, read row by row. The
        # in-memory engine keeps them in a list beside the text; a streaming column has none, so it
        # answers only when an offset asks: a drawn date rebuilds the row's draw with the date
        # kept, a walked axis reads its own step, a pack body asks the column it prints.
        self.instant_columns: MutableMapping[str, Dates] = {}
        #: What a deck chose for a row before its value was drawn, by column (``Built.pick_at``).
        self.picks: dict[str, Callable[[int], int | None]] = {}
        #: And what the elements of its cells were (``Built.held_at``).
        self.held: dict[str, HeldAt] = {}
        #: What each part of a row's cell was dealt, by column (``Built.dealt_at``).
        self.dealt: dict[str, DealtAt] = {}
        #: The decks a ``<distinct>`` deals together, by stream (``distinct_shares.py``).
        self.joint_decks: distinct_shares.JointDecks = {}
        self._build_columns()
        # A body built to draw a cell again tells what the cell was made by, on every read of it.
        if build_only or again is not None:
            return
        if self.count == 0:
            self.columns = no_rows.columns(self.columns)
            self.lists = {}
            self.row_pools = {}
        # What an each= may walk besides a list: the run-wide pools and the per-row ones.
        self.walked = {**self.pool_tables, **self.row_pools}
        # A row asks for the same column more than once: `if="Hash == ''"` and the line both read
        # Hash, and each read drew it again from scratch. Every column is a function of the row
        # alone, so the last answer is kept and a second read on the same row is free.
        for name, column in self.columns.items():
            self.columns[name] = _remember_last_row(column)
        for name, window in http_column.input_windows(config, self.count).items():
            if name in self.columns:
                self.columns[name] = _remember_rows(self.columns[name], window)
        for name in http_uniq.sequences(config):
            if name in self.columns:
                http_uniq.check(name, self.columns[name], self.count)
        # Same check the in-memory engine makes, on the same finished run — an assertion that
        # only held on one engine would be a check that depends on how the file was produced.
        assertions.check(
            config.asserts,
            config.sequences,
            self.value,
            lambda name: name in self.columns,
            self.count,
            self._lists_at,
        )

    # ── the public shape ────────────────────────────────────────────────────────────────────

    def sequence_names(self) -> list[str]:
        return [name for name in printed(self.columns) if not name.startswith("_")]

    def value(self, column: str, row: int) -> str | None:
        found = self.columns.get(column)
        if found is None:
            return None
        with self.one_reader:
            return found(row)

    def items(self, column: str, row: int) -> list[str] | None:
        """Row ``row`` of a list column, element by element; ``None`` for any other column."""
        elements = self.lists.get(column)
        if elements is None:
            return None
        with self.one_reader:
            return elements(row)

    def text(self) -> str:
        out: list[str] = []
        self.write_to(out.append)
        return "".join(out)

    def write_to(self, emit: Callable[[str], None]) -> None:
        """Straight to a sink, one record at a time.

        Nothing accumulates: a caller can hand this a file writer and the run's memory stays flat
        however many records it produces.
        """
        self.write_rows(emit, 0, self.count)

    def write_rows(self, emit: Callable[[str], None], start: int, stop: int) -> None:
        """Rows ``[start, stop)`` only, formatted as if the whole run were being written.

        The opening fixture belongs to the run rather than to a row, so it goes out only with the
        shard that starts at zero, and the closing one only with the shard that ends at the last
        row; the block delimiter still looks at the run's real length, so the piece that ends
        mid-run keeps its trailing separator. Concatenating consecutive shards therefore gives
        exactly the bytes ``write_to`` would have produced — which is what lets several processes
        split one run between them (see ``engine/parallel.py``).
        """
        for record in self.records(start, stop):
            emit(record)

    def records(self, start: int = 0, stop: int | None = None) -> Iterator[str]:
        """Rows ``[start, stop)`` as text, one whole record at a time.

        A record is everything one row writes: its block's opening fixture, its lines, its
        closing fixture and the delimiter after it. The run's own opening and closing fixtures
        come as records of their own. So a consumer that stops between two records — because a
        later row failed — has written whole rows and never part of one, which is what lets
        standard output carry the rows made before a failure without carrying a torn one.

        The run is held while a record is made and free between two of them, so a slow consumer
        keeps no other reader waiting.
        """
        made = self._records(start, stop)
        while True:
            with self.one_reader:
                record = next(made, None)
            if record is None:
                return
            yield record

    def _records(self, start: int, stop: int | None) -> Iterator[str]:
        if stop is None:
            stop = self.count
        fx = self.config.fixtures
        each_info = each.each_lists(self.config)
        self.http.restrict(start, stop)

        parts: list[str] = []
        emit = parts.append

        if start == 0:
            self._emit(emit, fx.before, 0, each_info)
            if parts:
                yield "".join(parts)
                parts.clear()
        # About one report per half-percent: cheap enough to leave on always.
        total = stop - start
        report_every = max(1, total // 200)
        for row in range(start, stop):
            if self.on_progress is not None and (row - start) % report_every == 0:
                self.on_progress("render", row - start, total)
            # Before the row is written, not after: a row that fails its own config's claim
            # should not reach the file when the engine can still help it.
            assertions.check_row(
                self.config.asserts,
                self.value,
                lambda name: name in self.columns,
                row,
                self._lists_at,
            )
            self._emit(emit, fx.before_block, row, each_info)

            # An each= line asks its if= of every element instead, with the element in scope,
            # and a <group> decides its own if= as a whole.
            active = [
                line
                for line in self.config.block
                if line.if_expr is None
                or line.each
                or isinstance(line, Group)
                or self._condition(line.if_expr, row)
            ]
            # The OUTPUT lines, not the <line> ELEMENTS — see the note in the in-memory
            # engine. The two must agree byte for byte, so they count the same thing.
            emitted: list[str] = []
            for line in active:
                emitted.extend(self._render_line(line, row, each_info))
            for i, text in enumerate(emitted):
                self._emit(emit, fx.before_line, row, each_info)
                emit(text)
                self._emit(emit, fx.after_line, row, each_info)
                if i < len(emitted) - 1:
                    self._emit(emit, fx.delimiter_line, row, each_info)

            self._emit(emit, fx.after_block, row, each_info)
            if row < self.count - 1:
                self._emit(emit, fx.delimiter_block, row, each_info)
            if parts:
                yield "".join(parts)
                parts.clear()
        if stop == self.count:
            self._emit(emit, fx.after, max(self.count - 1, 0), each_info)
            if parts:
                yield "".join(parts)
                parts.clear()
        # Said at the end as well as along the way: a phase a watcher sees CLOSE is a phase it
        # can tell from a stall. The sweep above reports every half-percent and so stops short.
        if self.on_progress is not None:
            self.on_progress("render", total, total)

    # ── pools ───────────────────────────────────────────────────────────────────────────────

    def _pool_ref(self, spec: SequenceSpec) -> PoolRef | None:
        """The reference ``spec`` makes to a run-wide pool, or ``None`` when it makes none."""
        if spec.gen is None or spec.gen.type != "pool":
            return None
        pool_name = trim(spec.gen.attrs.get("value") or "")
        table = self.pool_tables.get(pool_name)
        if table is None or table.count < 1:
            return None  # unknown pool — the validator reports it
        expression = trim(spec.gen.attrs.get("filter") or "")
        equality = (
            None
            if not expression
            else pool_mod.parse_equality_filter(expression, table, lambda n: n in self.columns)
        )
        buckets = pool_mod.bucket_by_field(table, equality[0]) if equality else None
        return PoolRef(
            spec.name or "", pool_name, table, expression, equality, buckets, self._covers(spec)
        )

    def _covers(self, spec: SequenceSpec) -> Callable[[int], bool]:
        """``parent=`` of a pool reference, asked for the first time at a row: a group opens its
        references up before the parent of a later one is built."""
        if not spec.parent:
            return lambda row: True
        keep: list[Callable[[int], bool]] = []

        def covers(row: int) -> bool:
            if not keep:
                keep.append(self._parent_row_filter(spec))
            return keep[0](row)

        return covers

    def _pool_candidates(self, ref: PoolRef, row: int) -> list[int]:
        """The members row ``row`` may draw from: all of them, or what a ``filter=`` leaves."""
        if not ref.expression:
            return list(range(ref.table.count))
        if ref.equality and ref.buckets is not None:
            driver = self.columns.get(ref.equality[1])
            wanted = driver(row) if driver else ""
            eligible = ref.buckets.get(match_key(wanted or ""), [])
            detail = f''' ({ref.equality[1]}="{wanted or ""}")'''
        else:
            read: dict[str, str] = {}
            eligible = pool_mod.eligible_members(
                ref.expression,
                ref.table,
                lambda n, r=row: (self.columns[n](r) or "") if n in self.columns else None,
                read,
                self._lists_at(row),
            )
            detail = pool_mod.row_values_detail(read)
        if not eligible:
            raise ValueError(pool_mod.no_candidate_message(ref.pool, ref.expression, row, detail))
        return eligible

    def _pool_member_alone(self, ref: PoolRef, row: int) -> int:
        """This reference's own pick, with no group having a say."""
        return _draw_pool_member(
            self.config.seed, ref.name, self._pool_candidates(ref, row), row, 0
        )

    def _pool_member_in_group(self, group: list[PoolRef], wanted: str, row: int) -> int:
        """Walk the group in declaration order; a member already taken is drawn again."""
        taken: list[int] = []
        for ref in group:
            # A row this reference does not cover prints nothing, so it takes nothing: counting
            # it would let an absent column narrow a present one.
            if not ref.covers(row):
                continue
            ref_name = ref.name
            candidates = self._pool_candidates(ref, row)
            pick = _draw_pool_member(self.config.seed, ref_name, candidates, row, 0)
            if pick in taken:
                free = [m for m in candidates if m not in taken]
                if not free:
                    raise ValueError(
                        f"<distinct> across sequences: row {row} has no member left for "
                        f'"{ref_name}" — the sequences in this group have taken every candidate '
                        f"the pool offers. A group of {len(group)} references needs "
                        f"{len(group)} members to choose from."
                    )
                pick = _draw_pool_member(self.config.seed, ref_name, free, row, 1)
            if ref_name == wanted:
                return pick
            taken.append(pick)
        return -1

    def _pool_group(self, own: PoolRef) -> list[PoolRef] | None:
        """The `<distinct>` group this reference belongs to, whole, or ``None``."""
        group = next((g for g in self.config.env_distinct_groups if own.name in g), None)
        if group is None:
            return None
        by_name = {spec.name: spec for spec in self.config.sequences}
        members: list[PoolRef] = []
        for name in group:
            ref = own if name == own.name else None
            if ref is None and name in by_name:
                ref = self._pool_ref(by_name[name])
            if ref is not None:
                members.append(ref)
        return members if len(members) >= 2 else None

    def _build_pool_reference(self, spec) -> None:
        """A pool reference as LAZY columns.

        A pool is small and computed before the run starts, so it never threatens the streaming
        engines' bounded memory: what streams is the two thousand patients, not the thirty
        doctors. And because the member pick is seekable by row, row 900,000 gets its doctor
        without the 899,999 before it existing — the same member the in-memory engine hands it.

        ``parent=`` is asked the same way, row by row: outside the parent's rows the reference has
        no member and prints nothing.
        """
        pool_name = trim(spec.gen.attrs.get("value") or "")
        keep = self._parent_row_filter(spec) if spec.parent else None
        lived = self.row_pools.get(pool_name)
        if isinstance(lived, group_pool_mod.GroupPoolAccess):
            self._build_group_pool_reference(spec, pool_name, lived, keep)
            return
        ref = self._pool_ref(spec)
        if ref is None:
            return
        name = ref.name
        # If a config-level `<distinct>` holds this reference, remember the whole group
        # against its name. Built from the config, because a sibling's pick is not a column.
        group = self._pool_group(ref)

        def member_at(row: int) -> int:
            if keep is not None and not keep(row):
                return -1
            # Inside a group the answer is not this reference's alone: the ones declared
            # before it have already taken members out of this row.
            if group is not None:
                return self._pool_member_in_group(group, name, row)
            return self._pool_member_alone(ref, row)

        for field_name in ref.table.fields:
            key = f"{name}.{field_name}"
            column = ref.table.columns.get(field_name, [])

            def resolve(row: int, col=column) -> str | None:
                m = member_at(row)
                if m < 0:
                    return None
                return col[m] if m < len(col) else ""

            self.columns[key] = resolve
            items = ref.table.lists.get(field_name)
            if items is not None:

                def elements(row: int, items=items) -> list[str]:
                    m = member_at(row)
                    return [] if m < 0 else items(m)

                self.lists[key] = elements
            # And the member's own date, whatever the pool printed it as.
            if field_name in ref.table.instants:

                def dated(row: int, field: str = field_name) -> Instant:
                    m = member_at(row)
                    return None if m < 0 else ref.table.instant(field, m)

                self.instant_columns[key] = dated

    def _build_group_pool_reference(
        self,
        spec,
        pool_name: str,
        access: group_pool_mod.GroupPoolAccess,
        keep: Callable[[int], bool] | None,
    ) -> None:
        """A reference to a group pool: row ``i`` takes one member of its own group's table,
        built on demand by the same access its ``each`` and fields read."""
        name = spec.name or ""
        member_of_group = group_pool_mod.group_member_at(
            name,
            pool_name,
            trim(spec.gen.attrs.get("filter") or ""),
            access,
            self.config.seed,
            lambda n: n in self.columns,
            lambda n, row: self.columns[n](row),
            self._lists_at,
        )

        def member_at(row: int) -> tuple[pool_mod.PoolTable, int] | None:
            return None if keep is not None and not keep(row) else member_of_group(row)

        for field_name in access.fields:
            key = f"{name}.{field_name}"
            self.columns[key] = lambda row, f=field_name: group_pool_mod.member_text(
                member_at(row), f
            )
            if field_name in access.list_fields:
                self.lists[key] = lambda row, f=field_name: group_pool_mod.member_items(
                    member_at(row), f
                )
            if field_name in access.measured:
                self.instant_columns[key] = lambda row, f=field_name: group_pool_mod.member_instant(
                    member_at(row), f
                )

    # ── columns ─────────────────────────────────────────────────────────────────────────────

    def _build_columns(self) -> None:
        count = self.count
        self.columns["_count"] = lambda row: str(row + 1)
        self.columns["_first"] = lambda row: "true" if row == 0 else "false"
        self.columns["_last"] = lambda row: "true" if row == count - 1 else "false"
        self.columns["_total"] = lambda row: str(count)

        specs = self.config.sequences
        by_name = {spec.name: spec for spec in specs}
        # A column declared below a `<distinct>` or `<uniq>` group reads the values the group left
        # behind, so the deck a member was dealt from no longer says which row holds which value.
        settle = groups_to_settle(
            [*self.config.env_distinct_groups, *self.config.env_uniq_groups], specs, self._forget
        )

        groups = [*self.config.env_distinct_groups, *self.config.env_uniq_groups]
        self.joint_decks = distinct_shares.joint_decks_of(
            specs,
            self.config.env_distinct_groups,
            {name for group in self.config.env_uniq_groups for name in group},
            self.seed,
            self.config.inject,
            distinct_shares.lists_of(self._case_run()),
        )
        # A sequence that decides which rows the others stand on is not drawn again with them.
        firm = [] if self.again is None else pack_redraw.row_deciders(specs)
        for index, spec in enumerate(specs):
            settle(index)
            # A member of a `<distinct>` or `<uniq>` that reads another one reads it as it was
            # drawn.
            fellows = next((g for g in groups if spec.name in g), None)
            build = self if fellows is None else self._before_the_group(fellows)
            if spec in firm:
                build = build._as_drawn()
            if spec.row_pool is not None:
                self._build_row_pool(spec)
                continue
            # A reference to a <pool>. The table was computed before the run, so only the per-row
            # PICK happens here — and it is seekable, so it costs the streaming engines nothing.
            if spec.gen is not None and spec.gen.type == "pool":
                # A `<uniq>` over references compares the picks of every row, and gives a row
                # that repeats another combination: it needs all of them at once.
                # `<distinct>` is settled per row and streams fine; this one goes to memory,
                # the same way a running total does.
                if any(spec.name in g for g in self.config.env_uniq_groups):
                    raise unsupported("a pool reference inside a config-level <uniq>", spec.name)
                self._build_pool_reference(spec)
                continue
            # A running total is the one construct that genuinely cannot be answered from a
            # row index: row 900,000,000 IS the sum of everything before it. That is not a
            # gap in the streaming builder, it is what "running" means — so it is refused by
            # name and the router hands the config to the in-memory engine.
            if spec.gen is not None and spec.gen.type == "running":
                raise UnsupportedError(
                    f'a running total ("{spec.name}") is the accumulation of every row before '
                    "it, so it cannot be computed one row at a time; the in-memory engine "
                    "handles it (run without a forced streaming engine)"
                )
            # A statistic over the whole run is the stronger form of the same thing: it is not
            # knowable from the rows SO FAR either, because the rows after this one are part of
            # the answer. Refused by name, and the router hands the config to memory.
            if spec.gen is not None and spec.gen.type == "stat":
                raise UnsupportedError(
                    f'a statistic ("{spec.name}") is computed over every row of the run, '
                    "including the ones after this one, so it cannot be computed one row at a "
                    "time; the in-memory engine handles it (run without a forced streaming "
                    "engine)"
                )
            # A date measured from another date needs only the SAME row of its source, so it
            # streams: see `date_offset_gen.lazy`.
            if date_offset_gen.is_offset(spec.gen):
                build._build_date_offset(spec)
                continue
            # An http column's uniq is a check of its answers, not an arrangement — see http_uniq.
            # A counter never repeats, so there is nothing to arrange either.
            if uniq_needs_column(spec):
                self._build_uniq(spec)
                continue
            # A column that takes part in a `<uniq>` group is dealt whole-run over its rows, as
            # the in-memory engine deals it — see `stream_domain.Domain`.
            uniq_member = any(spec.name in g for g in self.config.env_uniq_groups)
            if spec.is_conditional:
                # Inside a `<uniq>` a condition is asked about the finished cells.
                (self if uniq_member else build)._build_conditional(spec, uniq_member)
                continue
            if spec.is_switch:
                build._build_switch(spec, uniq_member)
                continue
            if spec.is_computed:
                # Derived from other columns and nothing else, so it resolves per row for free.
                self.columns[spec.name or ""] = self._computed_column(spec)
                continue
            if spec.gen is not None and spec.gen.type == "formula" and spec.parent:
                # A formula reads only its own row, so its parent is a question about that row and
                # nothing has to be counted.
                every = full_domain(count)
                base = build._build_gen(spec.name or "", spec.gen, every).column
                keep = build._parent_row_filter(spec)
                self.columns[spec.name or ""] = lambda row, _b=base, _k=keep: (
                    _b(row) if _k(row) else None
                )
                continue
            domain = domain_of(spec, self.parents, build.columns, count, uniq_member)
            if spec.is_mix:
                # "#switch" is what the reference keys a top-level mix by — the construct was
                # named that before it was named <mix>, and the stream id is part of the seed
                # contract.
                self._register(
                    spec.name or "", build._build_mix(f"{spec.name}#switch", spec.mix, domain)
                )
                continue
            if spec.is_composed:
                build._build_composed(spec, domain)
                continue
            if spec.is_compound:
                build._build_compound(spec, domain)
                continue
            self._register(spec.name or "", build._build_gen(spec.name or "", spec.gen, domain))
            drawn = drawn_gen(spec, specs)
            if drawn is not None:
                self.columns[drawn_name(spec.name or "")] = build._build_gen(
                    spec.name or "", drawn, domain
                ).column

        for group in self.config.env_distinct_groups:
            self._apply_env_distinct(self._members_of(group, by_name))

        # Env-level <uniq> comes last, for the same reason <distinct> comes second-to-last: the
        # constraint is about a tuple, so every member has to exist before it can be looked at.
        # Finding the tuples that repeat is a pass over every row, which is the run's to make.
        if not self.build_only:
            for group in self.config.env_uniq_groups:
                self._apply_env_uniq(self._members_of(group, by_name), by_name)

    def _as_drawn(self) -> StreamEngine:
        """This engine, drawing nothing again."""
        view = copy(self)
        view.again = None
        return view

    def _before_the_group(self, members: list[str]) -> StreamEngine:
        """This engine, reading the members of a group as they stand now."""
        view = copy(self)
        view.columns = BeforeTheGroup(self.columns, members)
        view.instant_columns = BeforeTheGroup(self.instant_columns, members)
        view.lists = BeforeTheGroup(self.lists, members)
        return view

    def _forget(self, name: str) -> None:
        """What ``name`` drew, once a group above has changed what its rows hold."""
        self.columns.pop(drawn_name(name), None)
        self.parents.pop(name, None)

    def _build_row_pool(self, spec: SequenceSpec) -> None:
        """A per-row pool, read lazily: each field resolves row ``i`` by building that row's
        table — once, thanks to the last-row cache — and nothing is held for any other row."""
        spec_pool = spec.row_pool
        assert spec_pool is not None
        # Read through the registry at call time, so a row's columns come from the same cached
        # answers its line prints — and a date column's instant from its row-by-row reader.
        access = memory.row_pool_access(
            spec_pool,
            self.config,
            self.packs,
            self.now_millis,
            self.base_dir,
            self.pool_tables,
            list(self.columns),
            lambda name, row: self.columns[name](row) if name in self.columns else None,
            self._instants_of,
            self._condition,
            self.lists,
        )
        self.row_pools[spec_pool.name] = access
        for field_name in access.fields:
            path = f"{spec_pool.name}.{field_name}"

            def elements(row: int, f: str = field_name) -> list[str]:
                return access.table_at(row).columns.get(f, [])

            self.columns[path] = lambda row, e=elements: ",".join(e(row))
            self.lists[path] = elements
        self.columns[f"{spec_pool.name}._length"] = lambda row: str(access.table_at(row).count)
        if isinstance(access, group_pool_mod.GroupPoolAccess):
            self.columns[f"{spec_pool.name}._renewed"] = lambda row: (
                "true" if access.renewed_at(row) else "false"
            )

    def _instants_of(self, name: str) -> Dates | None:
        """The dates behind a column, row by row — ``None`` for a column that prints none."""
        return self.instant_columns.get(name)

    def _build_date_offset(self, spec: SequenceSpec) -> None:
        """A date measured from another one: row ``i`` from row ``i`` of its source, with the
        in-memory engine's keyed draw, so the bytes are that engine's row by row."""
        assert spec.gen is not None
        name = spec.name or ""
        # A distance drawn from a range is drawn again; a fixed one is what it is.
        again = self.again
        if again is not None and pack_redraw.offset_looseness(spec.gen) == FIXED:
            again = None
        text_at, millis_at = date_offset_gen.lazy(
            name,
            spec.gen.attrs,
            self.seed if again is None else f"{self.seed}|{again.stream}",
            self.config.locale,
            lambda column, row: self.columns[column](row) if column in self.columns else None,
            lambda column: column in self.columns,
            self._instants_of,
            None if _trim_to_none(spec.parent) is None else self._parent_row_filter(spec),
        )
        self.columns[name] = text_at if again is None else _telling(again, text_at)
        self.instant_columns[name] = millis_at

    def _lists_at(self, row: int):
        """Row ``row``'s view of the list columns, for the list functions."""
        if not self.lists:
            return None

        def elements(name: str) -> list[str] | None:
            found = self.lists.get(name)
            return None if found is None else found(row)

        return elements

    def _computed_column(self, spec: SequenceSpec) -> Column:
        name = spec.name or ""
        keep = self._parent_row_filter(spec) if spec.parent else None

        def column(row: int) -> str | None:
            if keep is not None and not keep(row):
                return None
            return compute_row(
                name, spec.compute, row, lambda field: self._value_or_none(field, row)
            )

        return column

    def _register(self, name: str, built: Built) -> None:
        self._register_field(name, built)
        if built.parent is not None:
            self.parents[name] = built.parent
        if built.flag_name is not None and built.flag is not None:
            self.columns[built.flag_name] = built.flag

    def _build_composed(self, spec: SequenceSpec, domain: Domain) -> None:
        """The body in declaration order, each part on a stream of its own.

        Parts are numbered among the UNNAMED ones (``#p0``, ``#p1``, …), so adding a literal
        between two gens moves nothing. A row outside the parent's filter has no value in any part,
        and the composed cell is absent rather than a string of bare literals.
        """
        assert spec.items is not None
        parts: list[str | Column] = []
        fields: dict[str, Column] = {}
        field_parents: dict[str, ParentCapable] = {}
        unnamed = 0
        # A named field that draws, read only when no unnamed part does. It answers the one
        # question the literals cannot — whether this row is inside the parent's filter — so the
        # ordinary path costs nothing.
        witness: Column | None = None
        # The one part that makes the whole of the value, when there is just one, and its dates.
        sole = list_items.sole_item(spec.items)
        dates: Dates | None = None
        dealt: Built | None = None

        for item in spec.items:
            if item.constant_name is not None:
                constant = item.text or ""
                column = _constant_column(domain, constant)
                self.columns[f"{spec.name}.{item.constant_name}"] = column
                continue
            if item.text is not None:
                parts.append(item.text)
                continue
            if item.field is not None:
                field_id = f"{spec.name}.{item.field.name}"
                built = self._build_gen(field_id, item.field.gen, domain)
                self._register_field(field_id, built)
                fields[item.field.name] = built.column
                if built.parent is not None:
                    field_parents[field_id] = built.parent
                if witness is None:
                    witness = built.column
                continue
            built = self._build_gen(f"{spec.name}#p{unnamed}", item.gen, domain)
            unnamed += 1
            parts.append(built.column)
            # A member of a `<distinct>` or a `<uniq>` has one unnamed generator.
            dealt = built
            if item.gen is sole:
                dates = built.dates

        self._apply_distinct(spec, fields)
        advertise_fields(spec, field_parents, self.parents)

        if not composes_own_value(spec.items):
            return

        drawn = unnamed

        def column(row: int) -> str | None:
            text = ""
            active = False
            for part in parts:
                if isinstance(part, str):
                    text += part
                    continue
                value = part(row)
                if value is None:
                    continue
                active = True
                text += value
            if drawn:
                return text if active else None
            # Nothing unnamed draws here, so the value is the literals alone — constant, but
            # still absent on a row this sequence does not apply to. A named field draws for
            # exactly those rows and is asked instead.
            if witness is not None and witness(row) is None:
                return None
            return text

        # The parts above are asked again for the elements, and a repeating one keeps the row it
        # last answered, so nothing is drawn twice.
        items = list_items.gen_items(sole, column)
        self._register_field(
            spec.name or "",
            Built(
                column,
                items=items,
                dates=dates,
                pick_at=dealt and dealt.pick_at,
                held_at=dealt and dealt.held_at,
            ),
        )

    def _register_field(self, field_id: str, built: Built) -> None:
        """A column with what stands beside its text. A named field of a compound or composed
        sequence is no more than that: a ``parent=`` or an ``anomaly_flag=`` pointing at one is not
        something the reference offers."""
        self.columns[field_id] = built.column
        if built.items is not None:
            self.lists[field_id] = built.items
        if built.dates is not None:
            self.instant_columns[field_id] = built.dates
        if built.pick_at is not None:
            self.picks[field_id] = built.pick_at
        if built.held_at is not None:
            self.held[field_id] = built.held_at
        if built.dealt_at is not None:
            self.dealt[field_id] = built.dealt_at

    def _build_compound(self, spec: SequenceSpec, domain: Domain) -> None:
        assert spec.fields is not None
        fields: dict[str, Column] = {}
        field_parents: dict[str, ParentCapable] = {}
        for f in spec.fields:
            # A field's column, and its deck under the dotted name for a `<switch on="P.g">` (see
            # `stream_domain.advertise_fields`).
            field_id = f"{spec.name}.{f.name}"
            built = self._build_gen(field_id, f.gen, domain)
            self._register_field(field_id, built)
            fields[f.name] = built.column
            if built.parent is not None:
                field_parents[field_id] = built.parent
        self._apply_distinct(spec, fields)
        advertise_fields(spec, field_parents, self.parents)

    def _parent_row_filter(self, spec: SequenceSpec) -> Callable[[int], bool]:
        """``parent=`` as a question about one row: the parent drew exactly this value, or, for a
        bare ``parent="Name"``, any value at all — the in-memory engine's mask, row by row.
        """
        parent_name, dot, wanted = (spec.parent or "").partition(".")
        columns = self.columns
        if parent_column(columns, parent_name) is None:
            raise StreamError(
                f'sequence "{spec.name}" references unknown parent "{parent_name}". '
                "Parent sequences must be declared before their children."
            )

        # The parent is looked up at the row, not here: a `<distinct>` or `<uniq>` group above
        # replaces its members' columns once every column has been built.
        def parent_at(row: int) -> str | None:
            parent = parent_column(columns, parent_name)
            return None if parent is None else parent(row)

        if not dot:
            return lambda row: parent_at(row) is not None
        return lambda row: parent_at(row) == wanted

    # ── one generator ───────────────────────────────────────────────────────────────────────

    def _build_gen(self, stream_id: str, gen: Gen, domain: Domain) -> Built:
        """One generator over ``domain``: its column, and the elements of a repeating one."""
        if self.again is not None:
            looseness = pack_redraw.looseness_of(gen, self._case_run())
            if looseness > DEALT:
                return self._drawn_again(stream_id, gen, domain, looseness, self.again)
        held_at = self._held_at(stream_id, gen, domain)
        length_at = self._length_at(stream_id, gen, domain)
        if (
            self.walks_choices
            and gen.type == "advanced_regex"
            and advanced_regex.has_weighted_choice(gen.attr("value"))
        ):
            built = self._walked_choices(stream_id, gen, held_at, length_at)
        else:
            built = self._build_value(stream_id, gen, domain)
        built = replace(built, held_at=held_at, pick_at=length_at or built.pick_at)
        if list_items.list_separator(gen) is None:
            return built
        # The elements are cut from the very cell the line prints, so the cell is kept: asked for
        # both on one row, it is drawn once.
        column = _remember_last_row(built.column)
        return replace(built, column=column, items=list_items.gen_items(gen, column), dates=None)

    def _length_at(
        self, stream_id: str, gen: Gen, domain: Domain
    ) -> Callable[[int], int | None] | None:
        """Which of the lengths its cells may have each row of a list was dealt; ``None`` for one
        length."""
        repeat = distinct_shares.lengths_of_list(gen)
        if repeat is None:
            return None
        deal = domain.lengths

        def length_at(row: int) -> int | None:
            nonlocal deal
            p = domain.pop_index_at(row)
            if p is None:
                return None
            if deal is None:
                deal = repeat_gen.RepeatDeal(repeat, self.seed, stream_id)
            return deal.keep_at(p) - repeat.min

        return length_at

    def _drawn_again(
        self,
        stream_id: str,
        gen: Gen,
        domain: Domain,
        looseness: int,
        again: pack_redraw.DrawnAgain,
    ) -> Built:
        """A column of a pack's body whose cells are drawn again (``pack_redraw.py``)."""
        was = self._as_drawn()._build_gen(stream_id, gen, domain)
        drawn_at = pack_redraw.redrawn_gen(gen, was, looseness, again)
        key = f"{stream_id}#{again.stream}"

        def column(row: int) -> str | None:
            drawn = drawn_at(row)
            return was.column(row) if drawn is None else self._draw(drawn, key, row)

        def dates(row: int) -> Instant:
            drawn = drawn_at(row)
            if drawn is None:
                return None if was.dates is None else was.dates(row)
            made: list[Instant] = []
            self._draw(drawn, key, row, None, made)
            return instants_mod.only(made)

        return Built(
            column,
            items=list_items.gen_items(gen, column),
            dates=None if was.dates is None else dates,
        )

    def _walked_choices(
        self,
        stream_id: str,
        gen: Gen,
        held_at: HeldAt | None,
        length_at: Callable[[int], int | None] | None,
    ) -> Built:
        """A pattern with a weighted choice, whose branches are dealt to the rows one after
        another."""

        def drawn(row: int, labels: list[str] | None = None) -> str | None:
            held = None if held_at is None else held_at(row)
            if held is None:
                return None
            # The first draw along the branches the row was dealt, off the stream the walk itself
            # was drawn on: one row of the column the in-memory engine builds whole.
            length = None if length_at is None else length_at(row)
            dealt = distinct_shares.keeping_pick(gen, length, held)
            run = self._row_run(seekable.generator(self.seed, stream_id, row), row, stream_id)
            run = replace(run, stream_id=stream_id, per_row=False)
            repeat = repeat_gen.parse(dealt.attrs)
            if repeat is not None:
                return memory._repeat_values(dealt, repeat, 1, run, labels)[0]
            spiked = [False]
            value = memory._column_values(dealt, 1, run, spiked)[0]
            if labels is not None:
                labels.append(str(spiked[0]).lower())
            return value

        def label(row: int) -> str | None:
            labels: list[str] = []
            return None if drawn(row, labels) is None else labels[0]

        return Built(drawn, flag_name=_anomaly_flag_name(gen.attrs), flag=label)

    def _held_at(self, stream_id: str, gen: Gen, domain: Domain) -> HeldAt | None:
        """What the elements of each cell were dealt, by row."""
        row_at = rows_in_turn(domain)
        column = HeldColumn(self._case_run(), stream_id, row_at, domain.lengths)
        held_of = held_elements(gen, column)
        if held_of is None:
            return None

        def held_at(row: int) -> Sequence[HeldElement] | None:
            p = domain.pop_index_at(row)
            return None if p is None else held_of(p)

        return held_at

    def _build_value(self, stream_id: str, gen: Gen, domain: Domain) -> Built:
        attrs = gen.attrs
        type_ = gen.type

        if is_dynamic_template(gen):
            return self._build_by_address(stream_id, gen, domain)
        if type_ == "advanced_regex" and advanced_regex.has_weighted_choice(attrs.get("value", "")):
            raise stream_refusals.weighted_choice_refusal(stream_id)
        # A date offset inside a `<case>` or an `if=` branch: the in-memory engine's branch
        # measurement, made for one row — its draw keyed by the row on this part's stream.
        if date_offset_gen.is_offset(gen):
            return Built(
                lambda row: self._draw(gen, stream_id, row) if domain.has(row) else None,
                dates=self._drawn_dates(gen, stream_id, domain),
            )

        weight_column = _trim_to_none(attrs.get("weight")) if type_ == "file" else None
        if weight_column is not None and _trim_to_none(attrs.get("row")) is not None:
            raise UnsupportedError(
                "weight= combined with row= needs an exact quota over the whole file; "
                "the in-memory engine handles it (run without a forced streaming engine)"
            )
        weighted_pack = self._weighted_template_pack(gen)

        repeat = repeat_gen.parse(attrs)
        mod = self._modifier_for(stream_id, attrs, 1 if repeat is None else repeat.max)

        # A pack whose BODY apportions a share over the whole column. It is not a special case; it
        # is this engine again, over the body's own sequences, read at the cell's number in its
        # group, where the in-memory engine reads the body too. The seed is the one the in-memory
        # engine gives the body, so both assemble the same rows.
        #
        # With `repeat=` the body is read at the elements' slots instead of the rows' numbers, so
        # its share holds over the elements. Under `distinct="true"` a cell chooses its values, and
        # each is drawn off the row's own `#e{k}` stream below, as on any other generator pack.
        body = (
            self._whole_column_pack_body(gen, stream_id)
            if repeat is None or not repeat.distinct
            else None
        )
        if body is not None and repeat is not None:
            slots = domain.lengths or repeat_gen.RepeatDeal(repeat, self.seed, stream_id)
            value_of, _ = body

            def body_elements(row: int) -> list[str] | None:
                p = domain.pop_index_at(row)
                if p is None:
                    return None
                keep, start = slots.at(p)
                return [value_of(start + k) for k in range(keep)]

            return self._laid_out_repeat(stream_id, gen, repeat, mod, body_elements)
        if body is not None:
            return self._dated_built(mod, *body, stream_id, gen, domain)

        # order="sequential": row r takes element r mod N. Index-based, so it needs no draw.
        if type_ in ("text", "file") and attrs.get("order") == "sequential" and not weight_column:
            # A fixed ``repeat="N"`` walks N values per row, element k of row r taking source
            # index r*N+k. Only a fixed one reaches here; a ranged repeat has no stride and the
            # validator refuses it.
            walked = self._walked_column(stream_id, gen, repeat, domain, mod)
            if walked is not None:
                return walked
            values = (
                file_gen.load(attrs, self.base_dir, self.packs.data_roots)
                if type_ == "file"
                else split_list(attrs.get("value", ""))
            )
            cycle = attrs.get("cycle") != "false"

            def sequential(row: int) -> str | None:
                r = domain.pop_index_at(row)
                return None if r is None else _pick_sequential(values, r, cycle)

            return self._inline_built(mod, sequential, stream_id, gen, domain)

        # The same rule over a date range. The axis is arithmetic rather than a list, which is
        # what lets this stay seekable and bounded however long the range is.
        if type_ == "date" and attrs.get("order") == "sequential":
            axis = date_gen.date_axis(
                attrs, attrs.get("local", self.config.locale), self.now_millis
            )
            cycle = attrs.get("cycle") != "false"

            def step_at(r: int) -> int:
                # An OPEN axis has no size and never wraps: row r is simply the r-th step.
                return r if axis.size is None else memory.sequential_index(axis.size, r, cycle)

            return self._dated_built(
                mod,
                lambda r: axis.at(step_at(r)),
                lambda r: keep_date(axis.value_at(step_at(r)), parts_of(attrs.get("format"))),
                stream_id,
                gen,
                domain,
            )

        if type_ in ("increment", "decrement"):
            up = type_ == "increment"

            def counted(row: int) -> str | None:
                r = domain.pop_index_at(row)
                if r is None:
                    return None
                return counter_gen.value_at(attrs, r, up)

            return self._inline_built(mod, counted, stream_id, gen, domain)

        if type_ == "timeseries":
            spec = timeseries.parse(attrs)

            def ts_draw(row: int, _stream_id: str = stream_id) -> float:
                u = seekable.uniforms(self.seed, f"{_stream_id}:ts", row, 2)
                return timeseries.standard_normal(u[0], u[1])

            noise = timeseries.noise_at(spec, ts_draw)

            # The value is read at the ROW, not at the row's number in its group: the time axis is
            # the run's, so a ``<mix>`` case or a ``parent=`` child continues the same wave.
            def series(row: int) -> str | None:
                if not domain.has(row):
                    return None
                return numbers.to_fixed(timeseries.value_at(spec, row, noise(row)), spec.decimals)

            return self._inline_built(mod, series, stream_id, gen, domain)

        if type_ == "pattern":
            drawing = patterns.of(attrs, self.base_dir, self.packs.data_roots)
            draws = patterns.draws(drawing)
            # Stretched across the run, inside a subset too: row ``row`` of ``count`` reads at
            # row/(count-1).
            denom = self.count - 1 if self.count > 1 else 1

            def drawn(row: int) -> str | None:
                if not domain.has(row):
                    return None
                u = seekable.uniforms(self.seed, f"{stream_id}:pat", row, 1)[0] if draws else 0.0
                return patterns.value_at(drawing, row / denom, u)

            return self._inline_built(mod, drawn, stream_id, gen, domain)

        # Arithmetic over the columns beside it. It needs only its OWN row, so unlike a running
        # total it streams: the lazy registry answers the siblings at the same row, and nothing is
        # carried between rows.
        if type_ == "formula":
            source = formula_gen.expression_of(attrs)
            decimals = formula_gen.decimals_of(attrs)

            def computed(row: int) -> str | None:
                if not domain.has(row):
                    return None
                return formula_gen.value_at_row(
                    source,
                    decimals,
                    lambda name, rr=row: (
                        (self.columns[name](rr) or "") if name in self.columns else None
                    ),
                    lambda name: name in self.columns,
                    # `_count` is the row the value lands on — inside a `<case>` too, where the
                    # row's place among the case's own rows is a different number.
                    row,
                    None,
                    self._lists_at(row),
                )

            return Built(_wrap(mod, computed))

        # `read="quantile"` reads the file as a sorted sample. The DRAWN form needs no branch —
        # one uniform per row, so the generic per-row path answers it identically. The EXACT
        # sweep does need one: it maps the row into a scatter over the WHOLE run, and the generic
        # path is handed a count of one and could not know how many rows there are.
        if type_ == "file" and quantile.is_quantile(attrs) and quantile.is_exact_sample(attrs):
            values = file_gen.load(attrs, self.base_dir, self.packs.data_roots)
            src = quantile.source(values, trim(attrs.get("src") or ""))
            decimals = quantile.decimals_for(attrs, src)

            def swept(row: int) -> str | None:
                r = domain.pop_index_at(row)
                if r is None:
                    return None
                return quantile.exact_at(src, decimals, self.seed, stream_id, r)

            return self._inline_built(mod, swept, stream_id, gen, domain)

        # A row-linked file: every field on the key must land on the same record for a given row,
        # and a different one per row. The in-memory engine plans that for the whole column; here
        # the line is read off a deck keyed by the LINK, so the fields agree without one.
        if type_ == "file" and not weight_column and _trim_to_none(attrs.get("row")) is not None:
            row_key = _trim_to_none(attrs.get("row"))
            source = file_gen.load_rows(attrs, self.base_dir, self.packs.data_roots)
            line_at = memory.plain_link_lines(
                self.seed, memory.row_link_stream(row_key), len(source.rows)
            )

            # A link that stays in one group of rows is counted over that group.
            by_group = row_link_scope.counts_by_group(attrs)

            def linked(row: int) -> str | None:
                if not by_group:
                    return file_gen.cell_at(source, line_at(row)) if domain.has(row) else None
                r = domain.pop_index_at(row)
                return None if r is None else file_gen.cell_at(source, line_at(r))

            return self._inline_built(mod, linked, stream_id, gen, domain)

        # A LISTED column — text, a weighted file column, a weighted pack, a PLAIN pack or a
        # PLAIN file list — dealt from a deck at the row's number in its group. A quantile read is a
        # distribution, not a bag, and keeps its own path; an unreadable file is the row's failure
        # to report, not the plan's.
        plain_list = self._plain_list(gen, weight_column)
        if (
            type_ == "text"
            or weight_column is not None
            or weighted_pack is not None
            or plain_list is not None
        ):
            if weight_column is not None:
                weighted = file_gen.load_weighted(attrs, self.base_dir, self.packs.data_roots)
                assert weighted is not None
                values, weights = weighted.values, weighted.weights
            elif weighted_pack is not None:
                values, weights = weighted_pack
            elif plain_list is not None:
                values, weights = plain_list, deck.equal_weights(len(plain_list))
            else:
                values = split_list(attrs.get("value", ""))
                weights = deck.percent_weights(attrs.get("percent"), len(values))
            return self._listed_column(stream_id, values, weights, domain, repeat, mod, gen)

        # `length="2,10-12" percent="85,15"`: the LENGTH GROUP is dealt from a deck on `#lenpct`
        # at the row's number in its group; the digits still come from the row's own seekable draw,
        # through the per-row build handed a spec pinned to that one group. The in-memory engine
        # deals it the same way (`deck_columns.number_length_values`).
        # With `repeat=` the deck is read at the elements' slots, below.
        length_choices = None if repeat is not None else number.weighted_length_choices(attrs)
        if length_choices is not None:
            length_weights = deck.percent_weights(attrs.get("percent"), len(length_choices))
            lengths = deck_over(domain, length_weights, self.seed, f"{stream_id}#lenpct")

            def group_at(row: int) -> int | None:
                r = domain.pop_index_at(row)
                return None if r is None else deck.category_at(lengths(), r)

            def by_length(row: int) -> str | None:
                group = group_at(row)
                if group is None:
                    return None
                pinned = Gen(type_, number.pin_length(attrs, length_choices[group]))
                return self._draw(pinned, stream_id, row)

            built = self._inline_built(mod, by_length, stream_id, gen, domain)
            return replace(built, pick_at=group_at)

        # With `repeat`, each element of the cell is an independent draw on a stream of its own, so
        # the cell is reproducible without the row ever knowing what its neighbours produced.
        if repeat is not None:
            single = Gen(type_, repeat_gen.without(attrs))
            deal = domain.lengths or repeat_gen.RepeatDeal(repeat, self.seed, stream_id)
            group_at = repeat_shares.length_group_at(single, self.seed, stream_id)

            # The generator that draws each element of a row: the number held to the length group
            # its slot was dealt, or the same one all along.
            def elements_at(p: int) -> list[Gen]:
                if group_at is None:
                    return [single] * deal.keep_at(p)
                keep, start = deal.at(p)
                return [group_at(start + k) for k in range(keep)]

            def repeated(row: int) -> str | None:
                p = domain.pop_index_at(row)
                if p is None:
                    return None
                # A drawn generator has no pool to draw down, so `distinct` is rejection
                # sampling on fresh sub-streams — the same ids the reference uses, so the
                # two agree value for value.
                parts: list[str] = []
                for k, element in enumerate(elements_at(p)):

                    def draw_at(
                        suffix: str, k: int = k, row: int = row, element: Gen = element
                    ) -> str:
                        return self._draw(element, f"{stream_id}#e{k}{suffix}", row)

                    parts.append(
                        redraw_until_fresh(parts, gen, draw_at) if repeat.distinct else draw_at("")
                    )
                return repeat_gen.join(parts, repeat)

            flag_name = _trim_to_none(attrs.get("anomaly_flag"))
            if flag_name is None or imperfections.parse_anomaly(attrs) is None:
                return Built(repeated)

            # With `repeat` the flag is a LIST parallel to the values: one boolean could not say
            # which element of the batch was the one that spiked.
            def repeated_flags(row: int) -> str | None:
                p = domain.pop_index_at(row)
                if p is None:
                    return None
                # Under `distinct` the surviving value may have come off `#e{k}r3` rather
                # than the first attempt, so the flag has to be resolved on the SAME
                # sub-stream. Replaying the draw is what finds out which one won; asking
                # the first attempt would flag a value that was thrown away.
                flags = []
                seen: list[str] = []
                for k, element in enumerate(elements_at(p)):
                    suffix = ""
                    if repeat.distinct:

                        def draw_at(
                            s: str, k: int = k, row: int = row, element: Gen = element
                        ) -> str:
                            return self._draw(element, f"{stream_id}#e{k}{s}", row)

                        chosen, suffix = redraw_until_fresh_at(seen, gen, draw_at)
                        seen.append(chosen)
                    spiked = [False]
                    self._draw(element, f"{stream_id}#e{k}{suffix}", row, spiked)
                    flags.append(str(spiked[0]).lower())
                return repeat.separator.join(flags)

            return Built(repeated, None, flag_name, repeated_flags)

        # Everything else draws independently, from a generator private to the row. Those types
        # apply their own modifiers inside, so this path must not wrap them again.
        def drawn_alone(row: int) -> str | None:
            if not domain.has(row):
                return None
            return self._draw(gen, stream_id, row)

        return Built(
            drawn_alone,
            None,
            _anomaly_flag_name(attrs),
            self._anomaly_flag_column(stream_id, gen, domain),
            dates=self._drawn_dates(gen, stream_id, domain),
        )

    def _build_by_address(self, stream_id: str, gen: Gen, domain: Domain) -> Built:
        """A template whose address a column completes: the rows of each address are a column of
        their own. See ``dynamic_template``."""
        locale = self.config.locale
        stream_refusals.refuse_if_an_address_is(gen, stream_id, self.packs, locale)

        def cell_at(name: str, row: int) -> str | None:
            return (self.columns[name](row) or "") if name in self.columns else None

        built = dynamic_template.streamed(
            stream_id,
            gen,
            domain,
            self.seed,
            self.count,
            dynamic_template.Addresses(gen, locale, self.packs, cell_at),
            self.parents,
            self._build_value,
        )
        flag_name = _trim_to_none(gen.attrs.get("anomaly_flag"))
        return Built(
            built.column,
            None,
            flag_name,
            None if flag_name is None else built.flag,
            dates=built.dates,
        )

    def _drawn_dates(self, gen: Gen, stream_id: str, domain: Domain) -> Dates | None:
        """The dates behind an independently drawn column; ``None`` when its cells are never dates.

        Row ``i`` comes from the very build the column's value came out of — same stream, same row
        — so the instant is the date whose text the row printed. A template is asked as well: a
        pack may print a date, and only its build knows.
        """
        if gen.type not in ("date", "template"):
            return None

        def dated(row: int) -> Instant:
            if not domain.has(row):
                return None
            made: list[Instant] = []
            self._draw(gen, stream_id, row, None, made)
            return instants_mod.only(made)

        return dated

    def _dated_built(
        self,
        mod,
        value_of: Callable[[int], str],
        date_of: Dates | None,
        stream_id: str,
        gen: Gen,
        domain: Domain,
    ) -> Built:
        """An inline column whose rows read their value by population index, with the date of its
        ``r``-th value beside it — none on a row ``missing=`` blanked."""

        def raw(row: int) -> str | None:
            r = domain.pop_index_at(row)
            return None if r is None else value_of(r)

        built = self._inline_built(mod, raw, stream_id, gen, domain)
        if date_of is None:
            return built
        blanked = self._blanked_row(stream_id, gen)

        def dated(row: int) -> Instant:
            r = domain.pop_index_at(row)
            date = None if r is None else date_of(r)
            if date is not None and blanked is not None and blanked(row, raw(row) or ""):
                return NO_DATE
            return date

        return replace(built, dates=dated)

    def _inline_built(self, mod, raw: Column, stream_id: str, gen: Gen, domain: Domain) -> Built:
        """An inline column, plus the ``anomaly_flag`` column beside it when one is declared.

        The types built here never route through the per-row builder, so the flag they would
        otherwise inherit from it has to be attached explicitly. Leaving it off did not fail
        loudly: the column simply did not exist, and ``${{IsOut}}`` reached the output as its
        own literal text.
        """
        return Built(
            _wrap(mod, raw),
            None,
            _anomaly_flag_name(gen.attrs),
            self._anomaly_flag_column(stream_id, gen, domain, raw),
        )

    def _anomaly_flag_column(
        self, stream_id: str, gen: Gen, domain: Domain, raw_at: Column | None = None
    ) -> Column | None:
        """The flag that marks which rows were spiked.

        It has to agree with the value on every row, so it is decided exactly the way the value's
        own outlier was: the seekable draw for the types built here, and a re-run of the row's own
        build for the types that draw independently. Deciding it any other way would give a flag
        that is right on average and wrong per row, which is worse than no flag at all.

        A column that hands over its raw value — every one wrapped in ``_modifier_for``, not only
        the inline types — was spiked on the keyed ``#anom`` stream, so its flag is decided off
        that same draw. Re-running the one-row build instead read the generator's own stream,
        which is not the draw that spiked the value: a pack body, a file or a length group flagged
        rows its value never moved on, and left real spikes unflagged.
        """
        anomaly = imperfections.parse_anomaly(gen.attrs)
        if anomaly is None or _trim_to_none(gen.attrs.get("anomaly_flag")) is None:
            return None
        inline = gen.type in INLINE_TYPES or raw_at is not None
        spike = self._spiked_row(stream_id, gen)
        # A cell ``missing=`` blanked has no spike left to label. The independently-drawn types
        # get this from the in-memory builder they re-run; the inline ones decide here.
        blanked = self._blanked_row(stream_id, gen)

        def flag(row: int) -> str | None:
            if not domain.has(row):
                return None
            if inline:
                # Selection is only half of it: a spike that leaves the printed value as it was
                # — a word, `0`, anything at factor 1 — made no outlier. ``raw_at`` is the value
                # BEFORE the modifiers ran — it has to be the raw one, because once ``missing=``
                # has blanked a cell a word and a spiked number look alike.
                raw = None if raw_at is None else raw_at(row)
                spiked = raw is not None and spike(row, raw) is not None
                kept = blanked is None or not blanked(row, raw or "")
                return str(spiked and kept).lower()
            # The very build `drawn_alone` makes for the row, told its row. Without it a
            # `missing_when=` that reads another column read row 0's: the flag said `true` beside
            # a cell the value build had blanked, wherever the two rows' conditions differed.
            spiked = [False]
            self._draw(gen, stream_id, row, spiked)
            return str(spiked[0]).lower()

        return flag

    def _spiked_row(self, stream_id: str, gen: Gen) -> Callable[[int, str], str | None]:
        """What ``anomaly=`` made of a row's value in a column built here, off the keyed draw the
        column's modifier reads; ``None`` when it changed nothing."""
        anomaly = imperfections.parse_anomaly(gen.attrs)

        def spiked(row: int, raw: str) -> str | None:
            if anomaly is None:
                return None
            drawn = seekable.uniforms(self.seed, f"{stream_id}#anom", row, 1)[0]
            if drawn >= anomaly.probability:
                return None
            return imperfections.spike_of(raw, anomaly.factor)

        return spiked

    def _blanked_row(self, stream_id: str, gen: Gen) -> Callable[[int, str], bool] | None:
        """Whether ``missing=`` blanks a row of a column built here, off the draws the column's
        modifier makes; ``None`` when the generator has no ``missing=``.

        ``missing_when=`` narrows WHICH rows can be blanked, and reads the value the blanking pass
        would see — after the spike, exactly as the in-memory pass does.
        """
        missing = imperfections.parse_missing(gen.attrs)
        if missing is None or missing.probability <= 0:
            return None
        spike = self._spiked_row(stream_id, gen)

        def blanked(row: int, raw: str) -> bool:
            outlier = spike(row, raw)
            return self._missing_eligible(missing, row, raw if outlier is None else outlier) and (
                seekable.uniforms(self.seed, f"{stream_id}#miss", row, 1)[0] < missing.probability
            )

        return blanked

    def _draw(
        self,
        gen: Gen,
        stream_id: str,
        row: int,
        flags_out: list[bool] | None = None,
        instants_out: list[Instant] | None = None,
    ) -> str:
        """One row's cell of an independently-drawn generator, off a stream private to the row —
        the in-memory engine's own one-row build, so the two give the same cell."""
        prng = seekable.generator(self.seed, stream_id, row)
        return memory.one_value(gen, self._row_run(prng, row, stream_id), flags_out, instants_out)

    def _row_run(self, prng, row: int | None, stream_id: str | None) -> memory._Run:
        """The in-memory engine's run for ONE row of a column, drawing from ``prng``."""
        # A distribution parameter written as an expression reads a SIBLING column, so the
        # one-row run needs the registry the way the in-memory engine has it — and it needs to
        # know which row it is on, or `_count` and the sibling would both answer for row one.
        return memory._Run(
            self.config,
            self.packs,
            self.now_millis,
            self.base_dir,
            prng,
            rows=None if row is None else [row],
            # The COLUMN's name travels with the one-row run under its OWN name, because the
            # in-memory engine's one-row path has it and anything derived from it has to come out
            # the same on both engines. A pack generator is the case that showed it: its body is
            # seeded from the column's identity. Not as ``stream_id``, deliberately — that would
            # switch on every whole-column layout inside a one-row build, and it changed what a
            # ``<distinct>`` redraw answered.
            column_stream_id=stream_id,
            per_row=True,
            value_at=lambda name, r: (
                (self.columns[name](r) or "") if name in self.columns else None
            ),
            has_column=lambda name: name in self.columns,
            instants_of=self._instants_of,
            http=self.http,
            lists=self.lists,
        )

    def _whole_column_pack_body(
        self, gen: Gen, stream_id: str
    ) -> tuple[Callable[[int], str], Dates | None] | None:
        """A pack body that apportions a share over the whole column, as a reader of one of its
        rows and of the date the row was printed from — or ``None`` when ``gen`` is not such a
        pack. A body that prints one column and nothing else prints that column's date.

        A nested engine over the body's own sequences, over the run's count and under a seed
        salted with this column's stream — the seed the in-memory engine gives the body, so the
        two assemble the same rows. A lone ``<gen>`` body is the one-sequence body ``value`` with
        one unnamed part, keyed ``value#p0`` on every engine. A body carrying its own ``<valid>``
        is refused: rejecting a row and redrawing it is a whole-column decision with no lazy form.
        """
        body = pack_redraw.pack_body(gen, self._case_run())
        if body is None:
            return None
        if body.guard is not None:
            raise stream_refusals.rejecting_refusal(gen.attr("value"))
        output, inject = body.output, body.inject
        inner = StreamEngine(
            pack_generator.body_config(
                self.config, f"{self.seed}|{stream_id}", inject, body.sequences
            ),
            self.packs,
            self.now_millis,
            self.base_dir,
            again=self.again,
            walks_choices=self.walks_choices,
        )

        def at(r: int) -> str:
            # A column with nothing on this row — the child of a value that did not come up — is
            # empty. A name with no column is what `None` means to the interpolation.
            return interpolate.apply(
                output,
                inject,
                lambda name: (inner.columns[name](r) or "") if name in inner.columns else None,
            )

        printed_column = interpolate.sole_reference(output, inject)
        dates = None if printed_column is None else inner.instant_columns.get(printed_column)
        return at, dates

    def _plain_list(self, gen: Gen, weight_column: str | None) -> list[str] | None:
        """The value list of a PLAIN pack or a PLAIN file — no weights, no rows, no quantile."""
        if gen.type == "template":
            address = gen.attrs.get("value", "")
            locale = gen.attrs.get("local", self.config.locale)
            if not address or not self.packs.exists(address, locale):
                return None
            entry = self.packs.load(address, locale)
            if entry.is_generator or entry.weighted or not entry.values:
                return None
            return list(entry.values)
        if (
            gen.type == "file"
            and weight_column is None
            and not trim(gen.attrs.get("row") or "")
            and trim(gen.attrs.get("read") or "") != "quantile"
            and gen.attrs.get("order") != "sequential"
        ):
            try:
                return file_gen.load(gen.attrs, self.base_dir, self.packs.data_roots)
            except Exception:
                return None
        return None

    def _weighted_template_pack(self, gen: Gen) -> tuple[list[str], list[int]] | None:
        """A ``<gen type="template">`` pointing at a pack that carries its own shares."""
        if gen.type != "template":
            return None
        address = gen.attrs.get("value", "")
        locale = gen.attrs.get("local", self.config.locale)
        # A synthetic address (person.b_day and its kind) is resolved inside the generator and has
        # no pack file behind it, so asking the registry for it would throw rather than answer.
        if not address or not self.packs.exists(address, locale):
            return None
        entry = self.packs.load(address, locale)
        if not entry.weighted or not entry.percents or entry.weights is None:
            return None
        return entry.values, entry.weights

    def _walked_column(
        self, stream_id: str, gen: Gen, repeat: repeat_gen.Spec | None, domain: Domain, mod
    ) -> Built | None:
        """A fixed ``repeat="N"`` riding ``order="sequential"``, or ``None`` when this is not that
        column.

        Each element takes the column's modifier and its own ``anomaly_flag`` label, as the
        in-memory engine's walked repeat does. The modifier used to wrap the JOINED cell, so a
        blank emptied the whole row and a spike never landed on a number.
        """
        elements_at = memory.walked_elements(gen, repeat, self.base_dir, self.packs.data_roots)
        if elements_at is None or repeat is None:
            return None

        def raws_at(row: int) -> list[str] | None:
            r = domain.pop_index_at(row)
            return None if r is None else elements_at(r)

        return self._laid_out_repeat(stream_id, gen, repeat, mod, raws_at)

    def _laid_out_repeat(
        self,
        stream_id: str,
        gen: Gen,
        repeat: repeat_gen.Spec,
        mod,
        raws_at: Callable[[int], list[str] | None],
    ) -> Built:
        """A repeating column whose elements are laid out rather than drawn.

        ``raws_at`` answers with the elements a row was dealt, before any modifier touched them, or
        ``None`` when the row is filtered out. Each takes the column's modifier, and its
        ``anomaly_flag`` label off the same draws the in-memory engine reads: one label for the row
        could not say which element spiked, and a blanked element has no spike left to label. A
        repeating column holds a LIST ("a,b,c"), so ``parent="Name.value"`` has nothing coherent to
        match against — it is not advertised as a parent.
        """
        modify = None if mod is None else lambda row, raw, k: _none_to_empty(mod(row, raw, k))

        def column(row: int) -> str | None:
            raws = raws_at(row)
            if raws is None:
                return None
            return repeat_gen.join(repeat_keyed.modified(raws, row, modify), repeat)

        flag_name = _anomaly_flag_name(gen.attrs)
        element_flag = repeat_keyed.element_flag(gen, repeat, self.seed, stream_id)
        if flag_name is None or element_flag is None:
            return Built(column)

        def flag(row: int) -> str | None:
            raws = raws_at(row)
            if raws is None:
                return None
            return repeat_keyed.marks(raws, row, element_flag, repeat)

        return Built(column, None, flag_name, flag)

    def _listed_column(self, stream_id, values, weights, domain, repeat, mod, gen: Gen) -> Built:
        """A LISTED column dealt from a deck, resolved one row at a time.

        Without ``repeat``, row ``i`` is dealt the card at its number in the domain, and the column
        is published as a parent. With ``repeat``, the row reads the value slots its length deal
        gave it (see ``repeat_gen.RepeatDeal``) — or, under ``distinct``, chooses from the pool off
        its own stream, since a row that must not repeat itself cannot read a dealt slot.
        """
        flag_name = _anomaly_flag_name(gen.attrs)

        if repeat is None:
            deck_at = deck_over(domain, weights, self.seed, stream_id, self.joint_decks)
            pop_index_at = domain.pop_index_at

            def base(row: int) -> str | None:
                r = pop_index_at(row)
                return None if r is None else values[deck.category_at(deck_at(), r)]

            # The flag is decided off the keyed `#anom` draw that spiked the value and the keyed
            # `#miss` draw that may have blanked it after — the rule every laid-out column follows.
            # Deciding the spike alone wrote `true` beside a cell `missing=` had emptied.
            return Built(
                _wrap(mod, base),
                ParentCapable(deck_at, domain, values, mod is None),
                flag_name,
                self._anomaly_flag_column(stream_id, gen, domain, base),
            )

        deal = domain.lengths or repeat_gen.RepeatDeal(repeat, self.seed, stream_id)
        # Its slots are dealt in windows on either engine, uniq or not.
        dealt = deck.deck_of(weights, permute.key(self.seed, stream_id))

        def raws_at(row: int) -> list[str] | None:
            """The elements a row was dealt, before any modifier touched them."""
            p = domain.pop_index_at(row)
            if p is None:
                return None
            # `distinct`: one uniform per pick off the row's own `#dist` stream, budgeted at the
            # maximum length, so the row still resolves alone and the in-memory engine lands on
            # the same values.
            if repeat.distinct:
                draws = seekable.uniforms(self.seed, f"{stream_id}#dist", row, repeat.max)
                counter = [0]

                def next_uniform() -> float:
                    at = counter[0]
                    counter[0] += 1
                    return draws[at] if at < len(draws) else 1.0

                return repeat_gen.draw_distinct(
                    values, weights, deal.keep_at(p), next_uniform, lambda: "the value list"
                )
            keep, start = deal.at(p)
            return [values[deck.category_at(dealt, start + k)] for k in range(keep)]

        return self._laid_out_repeat(stream_id, gen, repeat, mod, raws_at)

    # ── mix, switch, conditional ────────────────────────────────────────────────────────────

    def _build_mix(self, stream_id: str, mix, domain: Domain) -> Built:
        """``<mix>``: several ways to build one value, in stated proportions.

        The same shape as a weighted text column — a case is dealt from a deck at the row's number
        in the domain — with one addition: each case gets a DOMAIN of its own, the rows dealt that
        case numbered in the order of the file, so a share inside it is exact over them and nests
        to any depth.
        """
        cases = mix.cases
        flag_name = _trim_to_none(mix.flag)
        has = domain.has

        if not cases:

            def empty(row: int) -> str | None:
                return "" if has(row) else None

            def flag(row: int) -> str | None:
                return "false" if has(row) else None

            return Built(empty, None, flag_name, None if flag_name is None else flag)

        weights = deck.percent_weights(mix.percent, len(cases))
        dealt = dealt_partition(
            deck_over(domain, weights, self.seed, stream_id, self.joint_decks),
            domain,
            len(cases),
            range(len(cases)),
        )
        part_at = dealt.part_at
        resolvers = [
            self._case_resolver(case, f"{stream_id}#c{c}", dealt.domain(c))
            for c, case in enumerate(cases)
        ]

        def column(row: int) -> str | None:
            c = part_at(row)
            return None if c < 0 else resolvers[c].value_at(row)

        def elements(row: int) -> list[str]:
            c = part_at(row)
            return [] if c < 0 else resolvers[c].items_at(row)

        items = elements if list_items.mix_holds_list(mix) else None
        dates = _dates_of_part(part_at, [r.dates for r in resolvers])

        def case_at(row: int) -> int | None:
            c = part_at(row)
            return None if c < 0 else c

        def dealt_at(row: int) -> list[DealtPart] | None:
            c = part_at(row)
            return None if c < 0 else [DealtPart(c, ""), *resolvers[c].dealt_at(row)]

        if flag_name is None:
            return Built(column, items=items, dates=dates, pick_at=case_at, dealt_at=dealt_at)

        # The label reads the SAME deal the value does, so the two cannot disagree on any row —
        # that is the point of a ground-truth column.
        def flag_column(row: int) -> str | None:
            c = part_at(row)
            return None if c < 0 else str(cases[c].anomaly).lower()

        return Built(column, None, flag_name, flag_column, items, dates, case_at, dealt_at)

    def _case_resolver(self, case, stream_id: str, domain: Domain) -> CaseRows:
        """A case body assembled from its pieces: literal text, a generator, or a nested mix."""
        parts: list[Column] = []
        # The part that is the whole of the value; ``None`` when the value is put together from
        # several, or is a literal.
        sole: Built | None = None
        dealt: list[DealtAt] = []
        for p, part in enumerate(case.parts):
            if part.text is not None:
                # `${{Name}}` here reads the row the case is on, through the same reader a
                # nested `<switch>` finds its subject with — so the two engines answer one
                # question the same way.
                read = memory.case_data_reader(part.text, self._case_run())
                if read is None:
                    parts.append(lambda row, text=part.text: text)
                else:
                    parts.append(lambda row, r=read: r(row))
                continue
            if part.gen is not None:
                built = self._build_gen(f"{stream_id}#p{p}", part.gen, domain)
            elif part.mix is not None:
                # A nested mix contributes its value only; flag= is a top-level idea.
                built = self._build_mix(f"{stream_id}#p{p}", part.mix, domain)
            else:
                built = self._nested_switch(f"{stream_id}#p{p}", part.switch, domain)
            parts.append(built.column)
            dealt.append(_dealt_to_gen(built) if part.gen is not None else _dealt_to_branch(built))
            if list_items.is_sole_part(case, part):
                sole = built

        def resolve(row: int) -> str:
            return "".join(_none_to_empty(part(row)) for part in parts)

        def dealt_at(row: int) -> list[DealtPart]:
            return [part for at in dealt for part in at(row) or ()]

        if sole is None:
            return CaseRows(resolve, list_items.items_by(resolve, _no_separator), None, dealt_at)
        return CaseRows(resolve, sole.elements(), sole.dates, dealt_at)

    def _case_run(self) -> memory._Run:
        """The run a `<data>` inside a `<case>` reads its row's columns through."""
        return memory._Run(
            self.config,
            self.packs,
            self.now_millis,
            self.base_dir,
            create(self.config.seed),
            value_at=lambda name, r: (
                (self.columns[name](r) or "") if name in self.columns else None
            ),
            has_column=lambda name: name in self.columns,
            per_row=True,
            lists=self.lists,
        )

    def _nested_switch(self, stream_id: str, sw, domain: Domain) -> Built:
        """A ``<switch>`` written inside a ``<case>``: the rows of the case it sits in, split by
        its subject, each branch over its own."""
        rows = nested_switch_partition(sw, domain, self._cell, self.count)
        return self._switch_column(sw, stream_id, rows)

    def _build_switch(self, spec: SequenceSpec, whole_run: bool) -> None:
        """A ``<switch>``: the FIRST entry whose keys hold the subject's value produces the row;
        no match gives the ``<default>``'s, else nothing.

        Each branch draws over THE ROWS THAT CHOSE IT, not over the whole run. Drawn over the
        run, a ``<mix percent="20,80">`` inside ``<case is="Male">`` handed its 20% out over all
        the rows, and the ones that landed on female rows were lost: on 10 rows split 5/5, every
        fourth run had no special man at all while the config asked for one in five.
        """
        sw = spec.switch_spec
        rows = switch_partition(sw, self._cell, self.parents, self.count, whole_run)
        self._register(spec.name or "", self._switch_column(sw, spec.name or "", rows))

    def _switch_column(self, sw, stream_id: str, rows: Partition) -> Built:
        resolvers = [
            self._case_resolver(body, f"{stream_id}#{branch}", rows.domain(k))
            for k, (branch, body) in enumerate(branch_bodies(sw))
        ]
        part_at = rows.part_at

        def column(row: int) -> str | None:
            k = part_at(row)
            return None if k < 0 else resolvers[k].value_at(row)

        def elements(row: int) -> list[str]:
            k = part_at(row)
            return [] if k < 0 else resolvers[k].items_at(row)

        def dealt_at(row: int) -> list[DealtPart] | None:
            k = part_at(row)
            return None if k < 0 else resolvers[k].dealt_at(row)

        return Built(
            column,
            items=elements if list_items.switch_holds_list(sw) else None,
            dates=_dates_of_part(part_at, [r.dates for r in resolvers]),
            dealt_at=dealt_at,
        )

    def _cell(self, name: str, row: int) -> str:
        """What a column prints on a row, blank where it has no value."""
        return self.value(name, row) or ""

    def _build_conditional(self, spec: SequenceSpec, whole_run: bool) -> None:
        """The FIRST branch whose ``if`` holds (or the fallback with no ``if``) produces the row's
        value, drawing over the rows it takes.

        ``parent=`` is asked first, row by row, as the in-memory engine asks it: outside the
        parent's rows no branch fires, and the flags and constants are empty too.
        """
        assert spec.branches is not None
        name = spec.name or ""
        keep = self._parent_row_filter(spec) if spec.parent else None
        winner_at, domain_of_branch = conditional_partition(
            spec.branches,
            keep,
            self._condition,
            lambda n: n in self.columns,
            self.parents,
            self.count,
            whole_run,
        )
        made = [
            self._build_gen(f"{name}#if{k}", branch.gen, domain_of_branch(k))
            for k, branch in enumerate(spec.branches)
        ]
        branches = [m.column for m in made]

        def column(row: int) -> str | None:
            k = winner_at(row)
            return None if k < 0 else branches[k](row)

        self.columns[name] = column
        # The branch a row took says whether the row holds a list, and what joins it.
        if list_items.branches_hold_list(spec.branches):
            branch_items = [m.elements() for m in made]

            def elements(row: int) -> list[str]:
                k = winner_at(row)
                return [] if k < 0 else branch_items[k](row)

            self.lists[name] = elements
        # And which date the row was printed from.
        dates = _dates_of_part(winner_at, [m.dates for m in made])
        if dates is not None:
            self.instant_columns[name] = dates

        def pick_at(row: int) -> int | None:
            k = winner_at(row)
            pick = None if k < 0 else made[k].pick_at
            return None if pick is None else pick(row)

        self.picks[name] = pick_at
        if any(m.held_at is not None for m in made):

            def held_at(row: int) -> Sequence[HeldElement] | None:
                k = winner_at(row)
                held = None if k < 0 else made[k].held_at
                return None if held is None else held(row)

            self.held[name] = held_at

        # A branch carrying ``anomaly_flag="NAME"`` mints the companion ground-truth column.
        # It answers over the SAME conditions: the row's flag comes from whichever branch
        # produced the row's value. A branch that did not declare this name answers ``false``
        # — not empty — because the row IS covered and "no outlier" is the truth about it;
        # a row no branch matched gets None, masking the flag exactly like the value.
        owners = [trim(m.flag_name or "") for m in made]
        for flag_name in dict.fromkeys(owner for owner in owners if owner):

            def flag_column(row: int, flag_name: str = flag_name) -> str | None:
                k = winner_at(row)
                if k < 0:
                    return None
                flag = made[k].flag
                if owners[k] != flag_name or flag is None:
                    return "false"
                label = flag(row)
                return "false" if label is None else label  # "" labels a list of no elements

            self.columns[flag_name] = flag_column

        # A constant field is the same on every row, whichever branch fired or none, and empty
        # outside the parent's rows, exactly as the in-memory engine fills it — and it takes no
        # draw.
        for constant in spec.constants or []:

            def constant_column(row: int, text: str = constant.text) -> str | None:
                return None if keep is not None and not keep(row) else text

            self.columns[f"{name}.{constant.name}"] = constant_column

    # ── distinct ────────────────────────────────────────────────────────────────────────────

    def _apply_distinct(self, spec: SequenceSpec, fields: dict[str, Column]) -> None:
        """``<distinct>``: fields of one record that must not repeat each other.

        Fields dealt from decks were dealt together already (``distinct_shares.py``). A row that
        still repeats a value is settled by ``settle_row``, which needs nothing but the row, each
        redraw on the stream the in-memory engine redraws the field on.
        """
        gen_by_field = field_gens(spec)
        run = self._case_run()
        for group in spec.distinct_groups or []:
            members = [
                _DistinctField(
                    f"{spec.name}.{name}",
                    name,
                    fields[name],
                    gen_by_field[name],
                    missing_text_of([gen_by_field[name]]),
                    distinct_shares.firmness_of_gen(gen_by_field[name], run),
                )
                for name in group
                if name in fields and name in gen_by_field
            ]
            if len(members) >= 2:
                self._settle_fields(spec.name, members)

    def _settle_fields(self, sequence: str | None, members: list[_DistinctField]) -> None:
        """The fields of one ``<distinct>``, each read through the row the group settled."""

        def cell(member: _DistinctField, value: str | None, row: int):
            pick_at = self.picks.get(member.id)
            pick = None if pick_at is None else pick_at(row)
            held_at = self.held.get(member.id)

            def redraw(attempt: int, keep: int) -> settled_cells.Drawn:
                kept = member.gen
                if keep != KEEP_NOTHING:
                    held = None if held_at is None else held_at(row)
                    kept = distinct_shares.keeping_pick(member.gen, pick, held)
                made: list[Instant] = []
                text = self._draw(kept, f"{member.id}#d{attempt}", row, None, made)
                return settled_cells.Drawn(text, instant=instants_mod.only(made))

            def refuse(attempts: int) -> StreamError:
                return StreamError(
                    f'stream mode: <distinct> in sequence "{sequence}": could not '
                    f'find a value for field "{member.name}" different from the others '
                    f"after {attempts} attempts — its source likely has too few "
                    "distinct values."
                )

            keeps = KEEP_NOTHING if pick is None and held_at is None else KEEP_PICK
            return RowCell(value or "", member.firmness, member.missed, keeps, redraw, refuse)

        def settled(row: int) -> dict[str, settled_cells.Drawn]:
            values = [member.column(row) for member in members]
            if not repeats_on_row(values):
                return {}
            drawn = settle_row([cell(m, v, row) for m, v in zip(members, values, strict=True)])
            return {m.id: a for m, a in zip(members, drawn, strict=True) if a is not None}

        memo = _SettledRow(settled)
        for member in members:
            column = memo.over(member.id, member.column)
            self.columns[member.id] = column
            items = list_items.gen_items(member.gen, column)
            if items is not None:
                self.lists[member.id] = items
            dates = self.instant_columns.get(member.id)
            if dates is not None:
                self.instant_columns[member.id] = settled_cells.redrawn_instants(
                    dates, memo.redrawn_at(member.id)
                )

    def _members_of(self, group: list[str], by_name) -> list[group_members.GroupMember]:
        """The members of an env-level group, drawing as the in-memory engine draws them. A redraw
        may read a fellow member too: ``missing_when=``, a template's address, a switch's
        subject."""
        reads = self._before_the_group(group)

        def one_row(row: int, stream: str) -> memory._Run:
            return reads._row_run(seekable.generator(self.seed, stream, row), row, stream)

        def dealt_to(spec: SequenceSpec) -> group_members.DealtRows:
            name = spec.name or ""
            pick_at = self.picks.get(name) or (lambda _row: None)
            return group_members.DealtRows(pick_at, self.held.get(name))

        return group_members.group_members(
            group,
            by_name,
            reads.columns.get,
            group_members.Drawing(self._case_run(), one_row, self.dealt.get),
            dealt_to,
        )

    def _apply_env_distinct(self, members: list[group_members.GroupMember]) -> None:
        """Env-level ``<distinct>``: the named sequences differ from each other on every row.

        Layered over the columns already built rather than folded into them, because the constraint
        is between sequences that are otherwise independent.
        """
        if len(members) < 2:
            return

        def cell(member: group_members.GroupMember, value: str | None, row: int):
            def refuse(attempts: int) -> StreamError:
                return StreamError(
                    "stream mode: <distinct> across sequences: could not find a value for "
                    f'sequence "{member.name}" different from the others after {attempts} '
                    "attempts — its source likely has too few distinct values."
                )

            return RowCell(
                value or "",
                member.firmness_at(row),
                member.missed,
                member.keeps_at(row),
                lambda attempt, keep: member.redraw(row, f"ed{attempt}", keep),
                refuse,
            )

        def settled(row: int) -> dict[str, settled_cells.Drawn]:
            # None on a row the member's parent filtered out: nothing to settle there.
            values = [member.at(row) for member in members]
            if not repeats_on_row(values):
                return {}
            drawn = settle_row([cell(m, v, row) for m, v in zip(members, values, strict=True)])
            return {m.name: a for m, a in zip(members, drawn, strict=True) if a is not None}

        memo = _SettledRow(settled)
        for member in members:
            name = member.name
            column = memo.over(name, member.at)
            self.columns[name] = column
            self._follow_redraws(name, column, memo.redrawn_at(name))

    def _follow_redraws(self, name: str, column: Column, redrawn_at) -> None:
        """What stands beside the cells of a member once some were drawn again."""
        if name in self.lists:
            self.lists[name] = settled_cells.redrawn_items(self.lists[name], column, redrawn_at)
        if name in self.instant_columns:
            self.instant_columns[name] = settled_cells.redrawn_instants(
                self.instant_columns[name], redrawn_at
            )

    # ── uniq ────────────────────────────────────────────────────────────────────────────────

    def _build_uniq(self, spec: SequenceSpec) -> None:
        """``uniq="true"``: no two records share the same combination.

        A group REARRANGES whole columns so each keeps its multiset — a promise about the
        finished column, which no engine can keep a row at a time. This one could only offer
        something else (a mixed-radix bijection over the combination space, uniform over
        combinations, ignoring the values actually drawn), and one seed would then mean two
        datasets. It says so instead. The router sends every uniq to the exact engine; this is
        the backstop for a forced one.
        """
        if self.exact_uniq:
            self._build_exact_uniq(spec)
            return
        raise unsupported("uniq (a whole-column rearrangement)", spec.name)

    def _apply_env_uniq(self, group: list[group_members.GroupMember], by_name) -> None:
        """Env-level ``<uniq>``: the tuple of several sequences is unique across the run.

        The in-memory engine draws the whole table, finds the repeated tuples and swaps values
        until none is left. That is exact and it does not scale: repeats grow as the SQUARE of the
        row count.

        Here the columns stay seekable — each is already a function of the row number — and only
        the repeats are touched. The repair streams every tuple through a sort to find them, which
        is bounded memory, then rearranges the few offenders in RAM. Its own refusal hands a
        pathologically tight config back to the in-memory engine, so nothing is lost when the
        space really is too small.

        **This changes the arrangement.** A repaired dataset is not the one the in-memory engine
        produced from the same seed. Both are correct — every tuple distinct, every column's
        multiset untouched, so the percentages hold — but they are different arrangements.
        """
        # Imported here: the exact engine and this one refer to each other.
        from . import exact_uniq

        members = [member.name for member in group]
        if len(members) < 2:
            return
        label = " × ".join(members)

        # A row where one member has no value — outside a `parent=` child's rows, or where no
        # branch fired — is a record like any other, and the blank stays on its row
        # (`FilledCells`). A row where EVERY member is blank holds no record, exactly as the
        # in-memory engine leaves it. Such a row is given a tuple of its own, so it never repeats,
        # and a block of its own, so it is never taken to donate a value. Only a group with a
        # member that can be empty pays for it.
        #
        # The private tuple rides on one member that can be empty — never on a switch subject,
        # because a switch reads its subject back from the columns while the row is being asked
        # about, and the subject would then ask about the row again.
        def can_be_empty(name: str) -> bool:
            spec = by_name.get(name)
            return spec is not None and (
                _trim_to_none(spec.parent) is not None or spec.is_conditional or spec.is_switch
            )

        # What the members answer to (`bound_columns`). Nothing for an ordinary group, and then any
        # row may trade with any other.
        ties = ties_of_group(members, by_name, self.config.inject, self.columns.__contains__)
        # The columns as drawn, captured before the repaired ones replace them.
        drawn = [self.columns[name] for name in members if can_be_empty(name)]
        carrier = (
            next((name for name in members if name not in ties.read), None)
            if len(drawn) == len(members)
            else None
        )

        def outside(row: int) -> bool:
            return all(column(row) is None for column in drawn)

        def fills(name: str) -> Callable[[int], bool] | None:
            column = self.columns[name]
            return (lambda row: column(row) is not None) if can_be_empty(name) else None

        def resolver(name: str) -> Callable[[int], str]:
            column = self.columns[name]
            if name != carrier:
                return lambda row: column(row) or ""
            return lambda row: (
                f"{exact_uniq.OUTSIDE_BLOCK}{row}" if outside(row) else (column(row) or "")
            )

        resolvers = [resolver(name) for name in members]

        # The columns as they stand now: a member is replaced below, and its block has to be asked
        # of what it drew.
        before = dict(self.columns)
        lists = dict(self.lists)

        def value_before(name: str, row: int) -> str | None:
            return before[name](row)

        read = RowReader(
            before.__contains__,
            value_before,
            lambda when, row: memory.missing_row_eligible(
                when, before.__contains__, value_before, row, "", lists
            ),
        )
        key, each = group_keys(ties, read, [fills(name) for name in members])
        block_of: exact_uniq.BlockOf | None = None
        if key is not None:
            block_of = lambda row: key(row, row)  # noqa: E731
        if carrier is not None:

            def block_of(row: int) -> Hashable:
                if outside(row):
                    return exact_uniq.OUTSIDE_BLOCK
                return "" if key is None else key(row, row)

        cells = group_members.uniq_cells(group)

        # Told rather than worked out, when a coordinator already did it — and told back when
        # this IS the coordinator. The label is the key on both sides.
        preset = (self.uniq_plan or {}).get(label)
        settled_as = exact_uniq.UniqArrangement({}, {}) if preset is None else preset

        def computed(arrangement: exact_uniq.UniqArrangement) -> None:
            nonlocal settled_as
            settled_as = arrangement
            if self.on_uniq_plan is not None:
                self.on_uniq_plan(label, arrangement)

        repaired = exact_uniq.repair(
            members,
            resolvers,
            self.count,
            f'"{label}"',
            block_of,
            self.on_progress,
            exact_uniq.Plan(preset, computed),
            each=None if key is None else each,
            cells=cells,
        )
        moved = sorted(settled_as.moved)
        for m, name in enumerate(members):
            fixed = repaired[name]
            original = before[name]

            # A blank row is handed its blank back: the carrier may hold a private tuple there,
            # and every other member that can be empty holds "" — which is a value, where the row
            # has none. A blank is never moved, so what the member drew is still what the row
            # holds.
            def restored(row: int, fixed=fixed, original=original) -> str | None:
                value = fixed(row) or ""
                may_be_blank = value == "" or value.startswith(exact_uniq.OUTSIDE_BLOCK)
                return None if may_be_blank and original(row) is None else value

            settled = restored if can_be_empty(name) else fixed
            self.columns[name] = settled
            # What stands beside a cell follows it twice: from the draw it was given, then to the
            # row it moved to.
            if name not in self.lists and name not in self.instant_columns:
                continue

            def redrawn_at(row: int, m: int = m) -> settled_cells.Drawn | None:
                return redrawn_cell_at(cells, m, settled_as.drawn, row)

            def between(row: int, original=original, redrawn_at=redrawn_at) -> str | None:
                again = redrawn_at(row)
                return original(row) if again is None else again.value

            self._follow_redraws(name, between, redrawn_at)
            source = settled_cells.source_of(between, settled, lambda: moved)
            items = self.lists.get(name)
            if items is not None:
                self.lists[name] = lambda row, items=items, source=source: items(source(row))
            dates = self.instant_columns.get(name)
            if dates is not None:
                self.instant_columns[name] = lambda row, dates=dates, source=source: dates(
                    source(row)
                )

    def _build_exact_uniq(self, spec: SequenceSpec) -> None:
        """Each column built to its declared shares, then verified distinct.

        Where the streaming version trades exact percentages for uniqueness, this one keeps both —
        at the cost of a pass over the run to check, and a repair when the check finds collisions.
        """
        # Imported here: the exact engine and this one refer to each other.
        from .exact_uniq import Field, arrange

        # A simple uniq is a draw WITHOUT REPLACEMENT over the whole column, not an arrangement
        # of fields — state neither disk engine holds. Refused so the caller falls back to the
        # in-memory engine, which is where that draw lives.
        drawn = uniq_fields(spec)
        if not drawn:
            raise unsupported("uniq on a simple sequence (a whole-column draw)", spec.name)
        if _trim_to_none(spec.parent) is not None:
            raise unsupported("uniq combined with a parent", spec.name)
        fields = []
        for f in drawn:
            gen = f.gen
            if gen.type != "text":
                raise unsupported(
                    f'uniq field "{f.name}" of type "{gen.type}" (only text lists)', spec.name
                )
            if gen.attrs.get("order") == "sequential":
                raise unsupported(f'uniq field "{f.name}" with order="sequential"', spec.name)
            values = list(dict.fromkeys(split_list(gen.attrs.get("value", ""))))
            if not values:
                raise unsupported(f'uniq field "{f.name}" with an empty value list', spec.name)
            weights = list(deck.percent_weights(gen.attrs.get("percent"), len(values)))
            fields.append(Field(f"{spec.name}.{f.name}", values, weights))

        for name, resolver in arrange(
            fields, self.count, self.seed, f'"{spec.name}"', self.on_progress
        ).items():
            self.columns[name] = resolver
        # Constants and literals beside the fields say the same on every row, whatever moved.
        items = spec.items or []
        for item in items:
            if item.constant_name is not None:
                self.columns[f"{spec.name}.{item.constant_name}"] = _same_on_every_row(
                    item.text or ""
                )
        if composes_own_value(items):
            own = "".join(
                item.text for item in items if item.constant_name is None and item.text is not None
            )
            self.columns[spec.name or ""] = _same_on_every_row(own)

    # ── modifiers ───────────────────────────────────────────────────────────────────────────

    def _modifier_for(self, stream_id: str, attrs: dict[str, str], element_draws: int):
        """The per-row passes an inline-built value still needs: outliers, blanks, formatting."""
        anomaly = imperfections.parse_anomaly(attrs)
        missing = imperfections.parse_missing(attrs)
        has_anomaly = anomaly is not None and anomaly.probability > 0
        has_missing = missing is not None and missing.probability > 0
        formatted = gen_formatter(attrs.get("mask"), attrs.get("case"))

        if not has_anomaly and not has_missing and formatted is None:
            return None

        def modify(row: int, value: str | None, element: int) -> str | None:
            if value is None:
                return None
            out = value
            # Each modifier draws on a stream of its own, so adding one never disturbs the values.
            # With `repeat` a row needs one draw per element, so the row's draws are pulled at once
            # and indexed — asking for one draw and asking for the first of many give the same
            # number.
            if has_anomaly:
                drawn = seekable.uniforms(self.seed, f"{stream_id}#anom", row, element_draws)[
                    element
                ]
                if drawn < anomaly.probability:
                    out = imperfections.spike(out, anomaly.factor)
            if has_missing:
                # The eligibility test comes BEFORE the draw and reads the SPIKED value, both
                # exactly as the in-memory pass does — see ``apply_missing``.
                eligible = self._missing_eligible(missing, row, out)
                drawn = seekable.uniforms(self.seed, f"{stream_id}#miss", row, element_draws)[
                    element
                ]
                if eligible and drawn < missing.probability:
                    out = missing.token
            return out if formatted is None else formatted(out)

        return modify

    # ── rendering ───────────────────────────────────────────────────────────────────────────

    def _emit(self, emit, lines: list[Line], row: int, each_info) -> None:
        for line in lines:
            # Its if= is read on the row the fixture stands beside — see the in-memory engine.
            plain = not isinstance(line, Group) and not line.each
            if plain and line.if_expr is not None and not self._condition(line.if_expr, row):
                continue
            # A fixture line is one output line, and _render_line hands back the LINES.
            for text in self._render_line(line, row, each_info):
                emit(text)

    def _render_line(self, line: Line, row: int, each_info) -> list[str]:
        if isinstance(line, Group):
            lines = each.render_group(
                line,
                row,
                self.config.inject,
                each_info,
                self.walked,
                self._lookup(row),
                lambda name: name in self.columns,
                self._lists_at(row),
            )
            return lines
        list_name = _trim_to_none(line.each) if line.each else None
        if list_name is not None:
            return each.render(
                line,
                list_name,
                row,
                self.config.inject,
                each_info,
                self.walked,
                self._lookup(row),
                lambda name: name in self.columns,
                self._lists_at(row),
            )
        template = "".join(
            part.text
            for part in line.parts
            if part.if_expr is None or self._condition(part.if_expr, row)
        )
        return [interpolate.apply(template, self.config.inject, self._lookup(row)) + "\n"]

    def _value_or_none(self, name: str, row: int) -> str | None:
        column = self.columns.get(name)
        if column is None:
            return None
        value = column(row)
        return "" if value is None else value

    def _lookup(self, row: int):
        return lambda name: self._value_or_none(name, row)

    def _missing_eligible(self, missing, row: int, value: str) -> bool:
        """Is this row eligible to go missing? ``True`` when there is no ``missing_when=``.

        Handed to the in-memory engine's own test with this engine's lazy registry as the
        column reader, so the two cannot drift apart.
        """
        return memory.missing_row_eligible(
            missing.when,
            lambda name: name in self.columns,
            lambda name, r: self.value(name, r),
            row,
            value,
            self.lists,
        )

    def _condition(self, expression: str, row: int) -> bool:
        return as_condition(
            expression,
            lambda name: name in self.columns,
            lambda name: _none_to_empty(self.value(name, row)),
            self._lists_at(row),
        )


class _DistinctField(NamedTuple):
    """One field of a ``<distinct>`` inside a sequence, as it was built."""

    id: str
    name: str
    column: Column
    gen: Gen
    missed: Callable[[str], bool]
    firmness: int


class _SettledRow:
    """What a ``<distinct>`` drew again on one row, kept for as long as that row is asked about.

    The members of a row are asked for one after another, so a single-entry memo turns N lookups
    into one settling rather than N.
    """

    __slots__ = ("_redrawn", "_row", "_settle")

    def __init__(self, settle: Callable[[int], dict[str, settled_cells.Drawn]]) -> None:
        self._settle = settle
        self._row = -1
        self._redrawn: dict[str, settled_cells.Drawn] = {}

    def at(self, row: int) -> dict[str, settled_cells.Drawn]:
        if row != self._row:
            self._redrawn = self._settle(row)
            self._row = row
        return self._redrawn

    def redrawn_at(self, name: str) -> Callable[[int], settled_cells.Drawn | None]:
        return lambda row: self.at(row).get(name)

    def over(self, name: str, base: Column) -> Column:
        """The member's column once the row is settled."""

        def column(row: int) -> str | None:
            again = self.at(row).get(name)
            return base(row) if again is None else again.value

        return column


# ── entry points ────────────────────────────────────────────────────────────────────────────


def render(config: Config, packs: DataPacks, now_millis: int, base_dir: Path | None = None) -> str:
    return StreamEngine(config, packs, now_millis, base_dir).text()


def rows(
    config: Config,
    packs: DataPacks,
    now_millis: int,
    base_dir: Path | None = None,
    exact_uniq: bool = False,
    on_progress=None,
    uniq_plan=None,
    on_uniq_plan=None,
    read_again: bool = False,
) -> StreamEngine:
    """The run as addressable records, computed on demand.

    Iterating this holds one row at a time, so a caller can walk a run far larger than memory and
    read the same values the in-memory engine would have given them.

    ``exact_uniq`` decides how a ``uniq="true"`` sequence is built: false gives uniform distinct
    combinations, which is all this engine can promise on its own; true builds each column to its
    exact quota instead and verifies the result on disk.

    ``read_again`` keeps the answers of a web service for a run whose rows are read more than once.
    """
    return StreamEngine(
        config,
        packs,
        now_millis,
        base_dir,
        exact_uniq,
        on_progress,
        uniq_plan,
        on_uniq_plan,
        read_again=read_again,
    )


def plan_uniq(
    config: Config,
    packs: DataPacks,
    now_millis: int,
    base_dir: Path | None,
    exact_uniq: bool,
    on_progress,
    on_uniq_plan,
) -> None:
    """Work out every env-level ``<uniq>`` arrangement and produce not one row.

    Building the columns IS the analysis — that is where the collisions are found and the
    rearrangement decided — so this costs exactly one pass and hands each answer over as it lands.

    A group that cannot cover the run at all is refused first, from its specs, as ``engine.build``
    refuses it before any engine starts. Without that, a split run — which plans here, before any
    build — hunted duplicates through a billion rows on disk for a config the build turns away in
    milliseconds.
    """
    memory.check_env_uniq_capacity(config, config.count)
    StreamEngine(config, packs, now_millis, base_dir, exact_uniq, on_progress, None, on_uniq_plan)


def build_only(config: Config, packs: DataPacks, now_millis: int, base_dir: Path | None) -> None:
    """Build the columns and stop there: no row is read, and no service is asked.

    What ``check`` asks of a config that names this engine. A column this engine cannot build raises
    ``UnsupportedError`` here, in the words the run would have used.
    """
    StreamEngine(config, packs, now_millis, base_dir, build_only=True)


# ── small helpers ───────────────────────────────────────────────────────────────────────────


def _telling(again: pack_redraw.DrawnAgain, column: Column) -> Column:
    """A column drawn again on every row, which says so on every read."""

    def told(row: int) -> str | None:
        again.met(DRAWN)
        return column(row)

    return told


def _wrap(mod, column: Column) -> Column:
    return column if mod is None else (lambda row: mod(row, column(row), 0))


def _pick_sequential(values: list[str], index: int, cycle: bool) -> str:
    if not values:
        return ""
    if not cycle and index >= len(values):
        raise StreamError(
            f'order="sequential" cycle="false": the source has only {len(values)} values, '
            f"so row {index + 1} has none — shorten count= or lengthen the source"
        )
    return values[index % len(values)]


def _anomaly_flag_name(attrs: dict[str, str]) -> str | None:
    """The companion column named by ``anomaly_flag=``, or nothing when there is none."""
    return (
        None
        if imperfections.parse_anomaly(attrs) is None
        else _trim_to_none(attrs.get("anomaly_flag"))
    )


def _long_attr(raw: str | None, fallback: int) -> int:
    if raw is None or not trim(raw):
        return fallback
    return int(trim(raw))


def _none_to_empty(value: str | None) -> str:
    return "" if value is None else value


def _trim_to_none(value: str | None) -> str | None:
    if value is None:
        return None
    trimmed = trim(value)
    return trimmed or None


def _no_separator(_row: int) -> None:
    """What joins a single value: nothing, whatever the row."""


def _same_on_every_row(text: str) -> Column:
    return lambda _row: text


def _constant_column(domain: Domain, text: str) -> Column:
    """A constant field: the same value on every row the sequence covers, and no draw at all."""

    def column(row: int) -> str | None:
        return text if domain.has(row) else None

    return column
