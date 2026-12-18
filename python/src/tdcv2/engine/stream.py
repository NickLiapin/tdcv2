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

What this engine will not do, it refuses BY NAME rather than approximating. A weighted choice
inside ``advanced_regex``, a percent-weighted ``uniq``: each needs the whole column at once, and
answering from one row would produce data that looks right and is not. Those configs belong to
another engine, and the router sends them there.
"""

from __future__ import annotations

from bisect import bisect_left
from collections.abc import Callable, Iterator
from dataclasses import dataclass, replace
from pathlib import Path

from ..compute import evaluate_row as compute_row
from ..date import gen as date_gen
from ..date.plain import to_epoch_millis
from ..distribution import deck
from ..expr import as_condition
from ..expr.match_key import match_key
from ..format import interpolate
from ..format.mask import apply_mask
from ..format.transforms import apply_case, is_case_transform
from ..generators import advanced_regex, http_column, imperfections, number, quantile
from ..generators import counter as counter_gen
from ..generators import date_offset as date_offset_gen
from ..generators import file as file_gen
from ..generators import formula as formula_gen
from ..generators import repeat as repeat_gen
from ..lib import numbers
from ..model.config import Case, Config, Gen, Group, Line, SequenceSpec
from ..packs import DataPacks
from ..pattern import gen as patterns
from ..prng import permute, seekable
from ..prng.prng import create
from ..sequence import assertions
from ..sequence import pool as pool_mod
from ..stats import timeseries
from . import branch_derived, each, http_uniq, memory, repeat_keyed
from . import group_pool as group_pool_mod
from . import if_branch_key as if_key
from . import row_pool as row_pool_mod
from .memory import composes_own_value

# The types whose value is built here, and whose modifiers therefore apply here too.
INLINE_TYPES = frozenset({"text", "increment", "decrement", "timeseries", "pattern"})

# How many redraws <distinct> gets before it gives up. A fuse, not a tuning knob: without one,
# three fields over a pool of two values would loop for as long as the run lasts and look like a
# hang rather than the impossible request it is.
DISTINCT_FUSE = 64

# Beyond this many combinations a uniq index no longer fits a double exactly.
SAFE_UNIQ_CAP = 9007199254740992


class UnsupportedError(RuntimeError):
    """A config this engine cannot answer row by row; the router picks another.

    The message is carried verbatim. A prefix added here would reach the user only because of
    which package they installed, and would land on refusals that already word themselves fully
    — which is how one refusal came to read four ways across the five implementations.
    """


def unsupported(feature: str, name: str) -> UnsupportedError:
    """The one refusal sentence, worded as the reference words it."""
    return UnsupportedError(
        f'stream mode: {feature} ("{name}") is not supported yet — '
        'use mode="disk" instead (the router then picks an engine that can), or remove it.'
    )


class StreamError(RuntimeError):
    """A config this engine understands and still cannot satisfy."""


Column = Callable[[int], "str | None"]


def _case_carries_percent(case: Case | None) -> bool:
    """Does this ``<case>`` body declare a share that the denominator has to be right for?"""
    if case is None:
        return False
    return any(
        (part.mix is not None and (part.mix.percent or "").strip() != "")
        or (part.gen is not None and part.gen.attr("percent").strip() != "")
        for part in case.parts
    )


@dataclass(frozen=True, slots=True)
class Domain:
    """The rows a sequence applies to, and where a given row sits among them.

    There is deliberately no size here. A layout dealt over a domain reads the population index
    and nothing else — a deck has no use for the number of rows it will be asked about, and a
    layout that read it would move every row the moment the run grew.

    ``whole_run`` is the one exception: set when the column takes part in a uniq, whose layouts
    are dealt over this many rows at once (``deck.deck_for_whole_run``), with ``pop_index_at``
    handing out exactly ``0 … whole_run - 1``.
    """

    pop_index_at: Callable[[int], int | None]
    whole_run: int | None = None


# The whole run: every row is its own population index. Compared by identity — a listed column
# over it may number a value's rows densely, which a column over a subset may not.
FULL_DOMAIN = Domain(lambda row: row)


@dataclass(frozen=True, slots=True)
class DenseRanks:
    """A value's rows numbered ``0 … size - 1``, from the ranks the parent deals them."""

    size: int
    at: Callable[[int], int]


@dataclass(frozen=True, slots=True)
class Parent:
    """What a column has to expose to be a parent: its values and a child's rank.

    The rank is the row's rank in the parent's deck among the rows dealt that value.
    ``dense_of`` numbers those rows densely — a uniq member under this parent is dealt whole-run
    over exactly them, so it needs both their count and a rank's place. ``None`` where neither can
    be answered a row at a time; the in-memory engine then runs the config.
    """

    has_value: Callable[[str], bool]
    child_rank_at: Callable[[int, str], int | None]
    dense_of: Callable[[str], DenseRanks | None] | None = None
    #: The list's values, in order — what an ``if=`` condition on this column is asked about to
    #: learn which value's rows a branch takes (see ``if_branch_key``).
    values: list[str] | None = None


def _dense_domain(rank_at: Callable[[int], int | None], dense: DenseRanks) -> Domain:
    """A subset's rows renumbered ``0 … size - 1`` and dealt whole-run over them."""

    def pop_index_at(row: int) -> int | None:
        r = rank_at(row)
        return None if r is None else dense.at(r)

    return Domain(pop_index_at, dense.size)


def _windowed_dense(dealt: deck.Deck, v: int, n: int) -> DenseRanks:
    """The rows of a windowed column over ``[0, n)`` that hold value ``v``, numbered densely.

    Every full window holds all ``q_v`` of its ranks, so a rank there keeps its number; the last,
    partial window holds whichever of its ranks its rows were dealt, and those are counted once —
    at most one window's rows — and numbered after the full windows in rank order, which is the
    order the in-memory engine numbers the same rows in.
    """
    full = n // dealt.W
    base = full * dealt.q[v]
    tail = sorted(
        r for idx in range(full * dealt.W, n) for (c, r) in (deck.rank_at(dealt, idx),) if c == v
    )

    def at(r: int) -> int:
        return r if r < base else base + bisect_left(tail, r)

    return DenseRanks(base + len(tail), at)


@dataclass(frozen=True, slots=True)
class Built:
    """One generator's contribution: its column, whether a child may filter on it, and its flag."""

    column: Column
    parent: Parent | None = None
    flag_name: str | None = None
    flag: Column | None = None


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
        "base_dir",
        "columns",
        "config",
        "count",
        "exact_uniq",
        "http",
        "instant_columns",
        "lists",
        "now_millis",
        "offset_sources",
        "on_progress",
        "on_uniq_plan",
        "packs",
        "parents",
        "pool_tables",
        "row_pools",
        "seed",
        "uniq_plan",
        "walked",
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
    ) -> None:
        self.uniq_plan = uniq_plan
        self.on_uniq_plan = on_uniq_plan
        self.config = config
        self.packs = packs
        self.now_millis = now_millis
        self.base_dir = base_dir
        self.seed = config.seed
        self.count = config.count
        self.columns: dict[str, Column] = {}
        self.parents: dict[str, Parent] = {}
        self.exact_uniq = exact_uniq
        self.on_progress = on_progress
        # Every `type="http"` column of the run, fetched batch by batch as rows are read.
        # A column checked for repeats is read twice — once to check, once to write — and the
        # service must be asked once, so then its answers are kept on disk.
        self.http = http_column.HttpSession(
            config.seed,
            str(base_dir) if base_dir else ".",
            keep_answers=bool(http_uniq.sequences(config)),
        )
        # Pools are computed before anything streams — small, and off a derived seed, so the
        # bounded-memory promise is untouched and no other column moves.
        self.pool_tables = memory.build_pool_tables(config, packs, now_millis, base_dir)
        # The list columns' elements, and the per-row pools — each read lazily, row by row.
        self.lists: dict[str, Callable[[int], list[str]]] = {}
        self.row_pools: dict[str, row_pool_mod.RowPoolAccess] = {}
        # The instants of the date columns some offset measures from, read row by row — the
        # in-memory engine keeps them in a list beside the text, and a streaming column has none.
        self.instant_columns: dict[str, Callable[[int], int | None]] = {}
        self.offset_sources = branch_derived.offset_sources(config.sequences)
        self._build_columns()
        # What an each= may walk besides a list: the run-wide pools and the per-row ones.
        self.walked = {**self.pool_tables, **self.row_pools}
        # A row asks for the same column more than once: `if="Hash == ''"` and the line both read
        # Hash, and each read drew it again from scratch. Every column is a function of the row
        # alone, so the last answer is kept and a second read on the same row is free.
        for name, column in self.columns.items():
            self.columns[name] = _remember_last_row(column)
        for name, window in http_column.input_windows(config).items():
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
        )

    # ── the public shape ────────────────────────────────────────────────────────────────────

    def sequence_names(self) -> list[str]:
        return [name for name in self.columns if not name.startswith("_")]

    def value(self, column: str, row: int) -> str | None:
        found = self.columns.get(column)
        return None if found is None else found(row)

    def items(self, column: str, row: int) -> list[str] | None:
        """Row ``row`` of a list column, element by element; ``None`` for any other column."""
        elements = self.lists.get(column)
        return None if elements is None else elements(row)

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
        """
        if stop is None:
            stop = self.count
        fx = self.config.fixtures
        each_info = self._each_info()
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
            self._emit(emit, fx.after, self.count - 1, each_info)
            if parts:
                yield "".join(parts)
                parts.clear()
        # Said at the end as well as along the way: a phase a watcher sees CLOSE is a phase it
        # can tell from a stall. The sweep above reports every half-percent and so stops short.
        if self.on_progress is not None:
            self.on_progress("render", total, total)

    # ── pools ───────────────────────────────────────────────────────────────────────────────

    def _pool_candidates(self, params, row: int) -> list[int]:
        """The members row ``row`` may draw from: all of them, or what a ``filter=`` leaves."""
        _, pool_name, table, expression, equality, buckets = params
        if not expression:
            return list(range(table.count))
        if equality and buckets is not None:
            driver = self.columns.get(equality[1])
            wanted = driver(row) if driver else ""
            eligible = buckets.get(match_key(wanted or ""), [])
            detail = f''' ({equality[1]}="{wanted or ""}")'''
        else:
            read: dict[str, str] = {}
            eligible = pool_mod.eligible_members(
                expression,
                table,
                lambda n, r=row: (self.columns[n](r) or "") if n in self.columns else None,
                read,
            )
            detail = pool_mod.row_values_detail(read)
        if not eligible:
            raise ValueError(pool_mod.no_candidate_message(pool_name, expression, row, detail))
        return eligible

    def _pool_member_alone(self, params, row: int) -> int:
        """This reference's own pick, with no group having a say."""
        return _draw_pool_member(
            self.config.seed, params[0], self._pool_candidates(params, row), row, 0
        )

    def _pool_member_in_group(self, group, wanted: str, row: int) -> int:
        """Walk the group in declaration order; a member already taken is drawn again."""
        taken: list[int] = []
        for params in group:
            ref_name = params[0]
            candidates = self._pool_candidates(params, row)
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
        return 0

    def _pool_group(self, spec, params):
        """The `<distinct>` group this reference belongs to, whole, or ``None``."""
        name = spec.name or ""
        group = next(
            (g for g in self.config.env_distinct_groups if name in g),
            None,
        )
        if group is None:
            return None
        members = []
        for other_name in group:
            if other_name == name:
                members.append(params)
                continue
            other = next((s for s in self.config.sequences if s.name == other_name), None)
            if other is None or other.gen is None or other.gen.type != "pool":
                continue
            other_pool = (other.gen.attrs.get("value") or "").strip()
            other_table = self.pool_tables.get(other_pool)
            if other_table is None or other_table.count < 1:
                continue
            other_expr = (other.gen.attrs.get("filter") or "").strip()
            other_eq = (
                None
                if not other_expr
                else pool_mod.parse_equality_filter(
                    other_expr, other_table, lambda n: n in self.columns
                )
            )
            other_buckets = pool_mod.bucket_by_field(other_table, other_eq[0]) if other_eq else None
            members.append(
                (other_name, other_pool, other_table, other_expr, other_eq, other_buckets)
            )
        return members if len(members) >= 2 else None

    def _build_pool_reference(self, spec) -> None:
        """A pool reference as LAZY columns.

        A pool is small and computed before the run starts, so it never threatens the streaming
        engines' bounded memory: what streams is the two thousand patients, not the thirty
        doctors. And because the member pick is seekable by row, row 900,000 gets its doctor
        without the 899,999 before it existing — the same member the in-memory engine hands it.
        """
        pool_name = (spec.gen.attrs.get("value") or "").strip()
        lived = self.row_pools.get(pool_name)
        if isinstance(lived, group_pool_mod.GroupPoolAccess):
            self._build_group_pool_reference(spec, pool_name, lived)
            return
        table = self.pool_tables.get(pool_name)
        if table is None or table.count < 1:
            return  # unknown pool — the validator reports it

        name = spec.name or ""
        expression = (spec.gen.attrs.get("filter") or "").strip()
        equality = (
            None
            if not expression
            else pool_mod.parse_equality_filter(expression, table, lambda n: n in self.columns)
        )
        buckets = pool_mod.bucket_by_field(table, equality[0]) if equality else None

        params = (name, pool_name, table, expression, equality, buckets)
        # If a config-level `<distinct>` holds this reference, remember the whole group
        # against its name. Built from the config, because a sibling's pick is not a column.
        group = self._pool_group(spec, params)

        def member_at(row: int) -> int:
            # Inside a group the answer is not this reference's alone: the ones declared
            # before it have already taken members out of this row.
            if group is not None:
                return self._pool_member_in_group(group, name, row)
            return self._pool_member_alone(params, row)

        for field_name in table.fields:
            column = table.columns.get(field_name, [])

            def resolve(row: int, col=column) -> str:
                m = member_at(row)
                return col[m] if m < len(col) else ""

            self.columns[f"{name}.{field_name}"] = resolve

    def _build_group_pool_reference(
        self, spec, pool_name: str, access: group_pool_mod.GroupPoolAccess
    ) -> None:
        """A reference to a group pool: row ``i`` takes one member of its own group's table,
        built on demand by the same access its ``each`` and fields read."""
        name = spec.name or ""
        member_at = group_pool_mod.group_member_at(
            name,
            pool_name,
            (spec.gen.attrs.get("filter") or "").strip(),
            access,
            self.config.seed,
            lambda n: n in self.columns,
            lambda n, row: self.columns[n](row),
        )
        for field_name in access.fields:
            self.columns[f"{name}.{field_name}"] = lambda row, f=field_name: member_at(row, f)

    # ── columns ─────────────────────────────────────────────────────────────────────────────

    def _build_columns(self) -> None:
        count = self.count
        self.columns["_count"] = lambda row: str(row + 1)
        self.columns["_first"] = lambda row: "true" if row == 0 else "false"
        self.columns["_last"] = lambda row: "true" if row == count - 1 else "false"
        self.columns["_total"] = lambda row: str(count)

        by_name = {spec.name: spec for spec in self.config.sequences}

        for spec in self.config.sequences:
            if spec.row_pool is not None:
                self._build_row_pool(spec)
                continue
            # A reference to a <pool>. The table was computed before the run, so only the per-row
            # PICK happens here — and it is seekable, so it costs the streaming engines nothing.
            # A reference under a parent needs the parent's materialised column to know which rows
            # exist at all, so that one goes to the in-memory engine rather than being guessed at.
            if spec.gen is not None and spec.gen.type == "pool":
                if spec.parent:
                    raise unsupported("a pool reference with parent=", spec.name)
                # A `<uniq>` over references keeps its promise by REARRANGING the picks, and
                # an arrangement cannot be found a row at a time — it needs the whole column.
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
                self._build_date_offset(spec)
                continue
            # An http column's uniq is a check of its answers, not an arrangement — see http_uniq.
            if spec.uniq and not (spec.gen is not None and spec.gen.type == "http"):
                self._build_uniq(spec)
                continue
            # A column that takes part in a `<uniq>` group is dealt whole-run over its rows, as
            # the in-memory engine deals it — see `Domain.whole_run`.
            uniq_member = any(spec.name in g for g in self.config.env_uniq_groups)
            if spec.is_conditional:
                self._build_conditional(spec, uniq_member)
                continue
            if spec.is_switch:
                self._build_switch(spec, uniq_member)
                continue
            if spec.is_computed:
                # Derived from other columns and nothing else, so it resolves per row for free.
                self.columns[spec.name or ""] = self._computed_column(spec)
                continue
            if spec.is_mix:
                # "#switch" is what the reference keys a top-level mix by — the construct was
                # named that before it was named <mix>, and the stream id is part of the seed
                # contract.
                self._register(
                    spec.name or "",
                    self._build_mix(
                        f"{spec.name}#switch", spec.mix, self._column_domain(spec, uniq_member)
                    ),
                )
                continue
            if spec.is_composed:
                self._build_composed(spec, self._column_domain(spec, uniq_member))
                continue
            if spec.is_compound:
                self._build_compound(spec, self._column_domain(spec, uniq_member))
                continue
            if spec.gen is not None and spec.gen.type == "formula" and spec.parent:
                # A formula reads only its own row, so its parent is a question about that row,
                # asked of the lazy registry as the reference does — not a quota of a finite
                # parent, which a bare parent="Name" or a numeric parent does not have.
                base = self._build_gen(spec.name or "", spec.gen, FULL_DOMAIN).column
                keep = self._parent_row_filter(spec)
                self.columns[spec.name or ""] = lambda row, _b=base, _k=keep: (
                    _b(row) if _k(row) else None
                )
                continue
            domain = self._column_domain(spec, uniq_member)
            if spec.gen is not None and _is_dynamic_template(spec.gen):
                self._build_dynamic_template(spec, domain)
                continue
            self._register(spec.name or "", self._build_gen(spec.name or "", spec.gen, domain))
            self._list_items(spec)
            self._lazy_instants(spec, domain)

        for group in self.config.env_distinct_groups:
            self._apply_env_distinct(group, by_name)

        # Env-level <uniq> comes last, for the same reason <distinct> comes second-to-last: the
        # constraint is about a tuple, so every member has to exist before it can be looked at.
        for group in self.config.env_uniq_groups:
            self._apply_env_uniq(group, by_name)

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

    def _instants_of(self, name: str) -> Callable[[int], int | None] | None:
        """A date column's instants, row by row — ``None`` for a column that keeps none."""
        return self.instant_columns.get(name)

    def _build_date_offset(self, spec: SequenceSpec) -> None:
        """A date measured from another one: row ``i`` from row ``i`` of its source, with the
        in-memory engine's keyed draw, so the bytes are that engine's row by row."""
        assert spec.gen is not None
        name = spec.name or ""
        text_at, millis_at = date_offset_gen.lazy(
            name,
            spec.gen.attrs,
            self.seed,
            self.config.locale,
            lambda column, row: self.columns[column](row) if column in self.columns else None,
            lambda column: column in self.columns,
            self._instants_of,
            None if _trim_to_none(spec.parent) is None else self._parent_row_filter(spec),
        )
        self.columns[name] = text_at
        self.instant_columns[name] = millis_at

    def _build_dynamic_template(self, spec: SequenceSpec, domain: Domain) -> None:
        """A template whose address names another column, built a row at a time.

        Row ``i`` resolves its own address and draws from the stream keyed by the row — the call
        the in-memory engine makes for the same row, so the bytes are the same. A row its parent
        filter leaves out has no value.
        """
        assert spec.gen is not None
        name = spec.name or ""
        gen = spec.gen
        run = self._case_run()

        def column(row: int) -> str | None:
            if domain.pop_index_at(row) is None:
                return None
            return memory._dynamic_template(gen, name, [row], self._lookup, run)[0]

        self.columns[name] = column

    def _lazy_instants(self, spec: SequenceSpec, domain: Domain) -> None:
        """The instants of a date column some offset measures from, answered row by row.

        A drawn date rebuilds the row's draw with the dates kept, a walked axis reads its own
        step. A cell ``missing=`` blanked has no date, as in memory; a ``repeat=`` date keeps
        none there either, so the offset reads its text on both engines.
        """
        gen = spec.gen
        name = spec.name or ""
        if (
            gen is None
            or gen.type != "date"
            or name not in self.offset_sources
            or name in self.instant_columns
            or repeat_gen.parse(gen.attrs) is not None
        ):
            return

        def blank(row: int) -> bool:
            return (self.columns[name](row) or "") == ""

        if gen.attrs.get("order") == "sequential":
            axis = date_gen.date_axis(
                gen.attrs, gen.attrs.get("local") or self.config.locale, self.now_millis
            )
            cycle = gen.attrs.get("cycle") != "false"

            def walked(row: int) -> int | None:
                r = None if blank(row) else domain.pop_index_at(row)
                if r is None:
                    return None
                k = r if axis.size is None else memory.sequential_index(axis.size, r, cycle)
                return to_epoch_millis(axis.value_at(k))

            self.instant_columns[name] = walked
            return

        def drawn(row: int) -> int | None:
            if blank(row):
                return None
            # The very build the row's text came from — same stream, same row — with the dates
            # kept, so the instant is the date whose text the row printed.
            kept: list[int | None] = []
            prng = seekable.generator(self.seed, name, row)
            memory._generate(gen, 1, self._row_run(prng, row, name), kept)
            return kept[0] if kept else None

        self.instant_columns[name] = drawn

    def _list_items(self, spec: SequenceSpec) -> None:
        """A ``repeat=`` column's elements beside its joined text — see the in-memory engine."""
        parsed = None if spec.gen is None else repeat_gen.parse(spec.gen.attrs)
        name = spec.name or ""
        if parsed is None or name not in self.columns:
            return
        separator = parsed.separator
        self.lists[name] = lambda row: repeat_gen.split(self.columns[name](row) or "", separator)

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

        def column(row: int) -> str | None:
            return compute_row(
                name, spec.compute, row, lambda field: self._value_or_none(field, row)
            )

        return column

    def _register(self, name: str, built: Built) -> None:
        self.columns[name] = built.column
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
        field_parents: dict[str, Parent] = {}
        unnamed = 0
        # A named field that draws, read only when no unnamed part does. It answers the one
        # question the literals cannot — whether this row is inside the parent's filter — so the
        # ordinary path costs nothing.
        witness: Column | None = None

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
                self.columns[field_id] = built.column
                fields[item.field.name] = built.column
                if built.parent is not None:
                    field_parents[field_id] = built.parent
                if witness is None:
                    witness = built.column
                continue
            built = self._build_gen(f"{spec.name}#p{unnamed}", item.gen, domain)
            unnamed += 1
            parts.append(built.column)

        self._apply_distinct(spec, fields)
        _advertise_fields(spec, field_parents, self.parents)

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

        self.columns[spec.name or ""] = column

    def _build_compound(self, spec: SequenceSpec, domain: Domain) -> None:
        assert spec.fields is not None
        fields: dict[str, Column] = {}
        field_parents: dict[str, Parent] = {}
        for f in spec.fields:
            # A field's column, and its deck under the dotted name for a `<switch on="P.g">` (see
            # `_advertise_fields`). A parent= or an anomaly_flag= pointing at a field is still not
            # something the reference offers.
            field_id = f"{spec.name}.{f.name}"
            built = self._build_gen(field_id, f.gen, domain)
            self.columns[field_id] = built.column
            fields[f.name] = built.column
            if built.parent is not None:
                field_parents[field_id] = built.parent
        self._apply_distinct(spec, fields)
        _advertise_fields(spec, field_parents, self.parents)

    def _parent_row_filter(self, spec: SequenceSpec) -> Callable[[int], bool]:
        """``parent=`` as a question about one row: the parent produced exactly this value, or,
        for a bare ``parent="Name"``, any value at all — the in-memory engine's mask, row by row.
        """
        reference = spec.parent or ""
        dot = reference.find(".")
        parent_name = reference if dot < 0 else reference[:dot]
        wanted = None if dot < 0 else reference[dot + 1 :]
        parent = self.columns.get(parent_name)
        if parent is None:
            raise StreamError(
                f'sequence "{spec.name}" references unknown parent "{parent_name}". '
                "Parent sequences must be declared before their children."
            )
        if wanted is None:
            return lambda row: parent(row) is not None
        return lambda row: parent(row) == wanted

    def _domain_of(self, spec: SequenceSpec) -> Domain:
        """The rows a sequence covers.

        A child of ``parent="Gender.Male"`` exists only on the male rows, and its own draws are
        numbered WITHIN that subset — otherwise the values it produces would depend on how many
        rows the parent happened to give it, which is not knowable one row at a time.
        """
        reference = _trim_to_none(spec.parent)
        if reference is None:
            return FULL_DOMAIN
        dot = reference.find(".")
        if dot < 0:
            raise unsupported(f'bare parent="{reference}" (use parent="Name.Value")', spec.name)
        parent_name = reference[:dot]
        parent_value = reference[dot + 1 :]

        parent = self.parents.get(parent_name)
        if parent is None:
            raise unsupported(
                f'parent "{parent_name}" (the parent must be a finite-value '
                "<sequence> declared earlier)",
                spec.name,
            )
        if not parent.has_value(parent_value):
            raise StreamError(
                f'sequence "{spec.name}" filters on parent value "{reference}", '
                "which the parent never produces."
            )
        return Domain(lambda row: parent.child_rank_at(row, parent_value))

    def _column_domain(self, spec: SequenceSpec, uniq_member: bool) -> Domain:
        """The domain a column deals over: its own, or — inside a ``<uniq>`` group — whole-run."""
        return self._whole_run_domain_of(spec) if uniq_member else self._domain_of(spec)

    def _whole_run_domain_of(self, spec: SequenceSpec) -> Domain:
        """The domain of a column that takes part in a uniq: the same rows, dealt whole-run.

        Over the whole run that is every row; under ``parent="P.v"`` it is the rows dealt ``v``,
        numbered densely by the parent (``dense_of``). A parent that cannot number them a row at a
        time is refused rather than dealt from a deck of the wrong size, and the in-memory engine
        runs the config.
        """
        reference = _trim_to_none(spec.parent)
        if reference is None:
            return Domain(lambda row: row, self.count)
        domain = self._domain_of(spec)
        dot = reference.find(".")
        parent = self.parents.get(reference[:dot])
        dense = (
            parent.dense_of(reference[dot + 1 :])
            if parent is not None and parent.dense_of is not None
            else None
        )
        if dense is None:
            raise unsupported(
                f'a uniq member under parent="{reference}", whose rows cannot be numbered a row '
                "at a time",
                spec.name or "",
            )
        return _dense_domain(domain.pop_index_at, dense)

    # ── one generator ───────────────────────────────────────────────────────────────────────

    def _build_gen(self, stream_id: str, gen: Gen, domain: Domain) -> Built:
        attrs = gen.attrs
        type_ = gen.type

        if type_ == "advanced_regex" and advanced_regex.has_weighted_choice(attrs.get("value", "")):
            # Its shares are exact over a whole column; a per-row draw would send every row to the
            # largest branch and look plausible doing it.
            raise unsupported('advanced_regex weighted choice "(?%{…})"', stream_id)
        if type_ == "template" and "${{" in attrs.get("value", ""):
            raise UnsupportedError(
                f'template value "{attrs.get("value", "")}" interpolates a field; '
                "the in-memory engine resolves it per row"
            )
        # A date offset inside a `<case>` or an `if=` branch: the in-memory engine's branch
        # measurement, made for one row — its draw keyed by the row on this part's stream.
        if date_offset_gen.is_offset(gen):

            def measured(row: int) -> str | None:
                if domain.pop_index_at(row) is None:
                    return None
                prng = seekable.generator(self.seed, stream_id, row)
                run = replace(
                    self._row_run(prng, row, stream_id),
                    has_column=lambda name: name in self.columns,
                    instants_of=self._instants_of,
                )
                return branch_derived.values(gen, 1, run)[0]

            return Built(measured)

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
        # is this engine again, over the body's own sequences, read at the cell's POPULATION
        # index — inside a subset its rank, the index the in-memory engine reads the body at too.
        # The seed is the one the in-memory engine gives the body, so both assemble the same rows.
        #
        # With `repeat=` the body is not built over the column: each element is drawn off the
        # row's own `#e{k}` stream below, as on any other generator pack. Taking this road with it
        # dropped the attribute without a word — one value a row, where engine 1 printed the list.
        body = None if repeat is not None else self._whole_column_pack_body(gen, stream_id)
        if body is not None:

            def from_body(row: int) -> str | None:
                r = domain.pop_index_at(row)
                return None if r is None else body(r)

            return self._inline_built(mod, from_body, stream_id, gen, domain)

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
                else _split_text(attrs.get("value", ""))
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
                attrs, attrs.get("local") or self.config.locale, self.now_millis
            )
            cycle = attrs.get("cycle") != "false"

            def walked(row: int) -> str | None:
                r = domain.pop_index_at(row)
                if r is None:
                    return None
                # An OPEN axis has no size and never wraps: row r is simply the r-th step.
                if axis.size is None:
                    return axis.at(r)
                return axis.at(memory.sequential_index(axis.size, r, cycle))

            return self._inline_built(mod, walked, stream_id, gen, domain)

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
            noisy = spec.has_noise()

            def ts_draw(row: int, _stream_id: str = stream_id) -> float:
                u = seekable.uniforms(self.seed, f"{_stream_id}:ts", row, 2)
                return timeseries.standard_normal(u[0], u[1])

            # The window's draws, kept in a ring. A chunk walks its rows in order, so this is one
            # draw a row; a jump — a ``parent=`` filter, another column asking out of turn —
            # refills the window and costs 64. Either way the SUM is the in-memory engine's, term
            # for term.
            ts_innovations = timeseries.innovation_ring(ts_draw)

            # The value is read at the ROW, not at the population index a subset hands out: the
            # time axis is the run's, so a ``<mix>`` case or a ``parent=`` child continues the
            # same wave.
            def series(row: int) -> str | None:
                if domain.pop_index_at(row) is None:
                    return None
                z = 0.0
                if noisy:
                    z = timeseries.correlated_noise(
                        spec, row, lambda k, _r=row: ts_innovations(_r, k)
                    )
                return numbers.to_fixed(timeseries.value_at(spec, row, z), spec.decimals)

            return self._inline_built(mod, series, stream_id, gen, domain)

        if type_ == "pattern":
            drawing = patterns.of(attrs, self.base_dir, self.packs.data_roots)
            draws = patterns.draws(drawing)
            # Stretched across the run, inside a subset too: row ``row`` of ``count`` reads at
            # row/(count-1).
            denom = self.count - 1 if self.count > 1 else 1

            def drawn(row: int) -> str | None:
                if domain.pop_index_at(row) is None:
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
                r = domain.pop_index_at(row)
                if r is None:
                    return None
                answer = formula_gen.value_at_row(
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
                return "" if answer is None else answer

            return Built(_wrap(mod, computed))

        # `read="quantile"` reads the file as a sorted sample. The DRAWN form needs no branch —
        # one uniform per row, so the generic per-row path answers it identically. The EXACT
        # sweep does need one: it maps the row into a scatter over the WHOLE run, and the generic
        # path is handed a count of one and could not know how many rows there are.
        if type_ == "file" and quantile.is_quantile(attrs) and quantile.is_exact_sample(attrs):
            values = file_gen.load(attrs, self.base_dir, self.packs.data_roots)
            src = quantile.source(values, (attrs.get("src") or "").strip())
            decimals = quantile.decimals_for(attrs, src)

            def swept(row: int) -> str | None:
                r = domain.pop_index_at(row)
                if r is None:
                    return None
                return quantile.exact_at(src, decimals, self.seed, stream_id, r)

            return self._inline_built(mod, swept, stream_id, gen, domain)

        # A row-linked file: every field on the key must land on the same record for a given row,
        # and a different one per row. The in-memory engine plans that for the whole column; here
        # the index is re-derived from a stream keyed by the LINK, so the fields agree without one.
        if type_ == "file" and not weight_column and _trim_to_none(attrs.get("row")) is not None:
            row_key = _trim_to_none(attrs.get("row"))
            source = file_gen.load_rows(attrs, self.base_dir, self.packs.data_roots)
            link_stream = f"filerowlink|{row_key}"

            def linked(row: int) -> str | None:
                if domain.pop_index_at(row) is None:
                    return None
                index = seekable.next_int(self.seed, link_stream, row, len(source.rows))
                return file_gen.cell_at(source, index)

            return self._inline_built(mod, linked, stream_id, gen, domain)

        # A LISTED column — text, a weighted file column, a weighted pack, a PLAIN pack or a
        # PLAIN file list — dealt from a deck at the row's population index. A quantile read is a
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
                values = _split_text(attrs.get("value", ""))
                weights = deck.percent_weights(attrs.get("percent"), len(values))
            return self._listed_column(stream_id, values, weights, domain, repeat, mod, gen)

        # `length="2,10-12" percent="85,15"`: the LENGTH GROUP is dealt from a deck on `#lenpct`
        # at the row's population index; the digits still come from the row's own seekable draw,
        # through the per-row build handed a spec pinned to that one group. The in-memory engine
        # deals it the same way (`deck_columns.number_length_values`).
        # With `repeat=` each element is drawn on its own stream below, as for any number. Taken
        # here, the attribute rode into the one-row build of the digits, and every element of a
        # row came out of the one length group the row was dealt.
        length_choices = None if repeat is not None else number.weighted_length_choices(attrs)
        if length_choices is not None:
            length_weights = deck.percent_weights(attrs.get("percent"), len(length_choices))
            lengths = (
                deck.deck_for_whole_run(
                    domain.whole_run, length_weights, self.seed, f"{stream_id}#lenpct"
                )
                if domain.whole_run is not None
                else deck.deck_of(length_weights, permute.key(self.seed, f"{stream_id}#lenpct"))
            )

            def by_length(row: int) -> str | None:
                r = domain.pop_index_at(row)
                if r is None:
                    return None
                group = length_choices[deck.category_at(lengths, r)]
                pinned = Gen(type_, number.pin_length(attrs, group))
                return _first(
                    self._gen_values(
                        pinned,
                        seekable.generator(self.seed, stream_id, row),
                        None,
                        stream_id=stream_id,
                    )
                )

            return self._inline_built(mod, by_length, stream_id, gen, domain)

        # With `repeat`, each element of the cell is an independent draw on a stream of its own, so
        # the cell is reproducible without the row ever knowing what its neighbours produced.
        if repeat is not None:
            single = Gen(type_, repeat_gen.without(attrs))
            deal = repeat_gen.repeat_deal(repeat, self.seed, stream_id)

            def repeated(row: int) -> str | None:
                p = domain.pop_index_at(row)
                if p is None:
                    return None
                # A drawn generator has no pool to draw down, so `distinct` is rejection
                # sampling on fresh sub-streams — the same ids the reference uses, so the
                # two agree value for value.
                parts: list[str] = []
                for k in range(deal(p)[0]):

                    def draw_at(suffix: str, k: int = k, row: int = row) -> str:
                        return _first(
                            self._gen_values(
                                single,
                                seekable.generator(self.seed, f"{stream_id}#e{k}{suffix}", row),
                                None,
                                row=row,
                                stream_id=f"{stream_id}#e{k}{suffix}",
                            )
                        )

                    parts.append(
                        repeat_gen.redraw_until_fresh(parts, type_, draw_at)
                        if repeat.distinct
                        else draw_at("")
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
                for k in range(deal(p)[0]):
                    suffix = ""
                    if repeat.distinct:

                        def draw_at(s: str, k: int = k, row: int = row) -> str:
                            return _first(
                                self._gen_values(
                                    single,
                                    seekable.generator(self.seed, f"{stream_id}#e{k}{s}", row),
                                    None,
                                    row=row,
                                    stream_id=f"{stream_id}#e{k}{s}",
                                )
                            )

                        chosen, suffix = repeat_gen.redraw_until_fresh_at(seen, type_, draw_at)
                        seen.append(chosen)
                    spiked = [False]
                    self._gen_values(
                        single,
                        seekable.generator(self.seed, f"{stream_id}#e{k}{suffix}", row),
                        spiked,
                        row=row,
                        stream_id=f"{stream_id}#e{k}{suffix}",
                    )
                    flags.append(str(spiked[0]).lower())
                return repeat.separator.join(flags)

            return Built(repeated, None, flag_name, repeated_flags)

        # Everything else draws independently, from a generator private to the row. Those types
        # apply their own modifiers inside, so this path must not wrap them again.
        def drawn_alone(row: int) -> str | None:
            r = domain.pop_index_at(row)
            if r is None:
                return None
            return _first(
                self._gen_values(
                    gen, seekable.generator(self.seed, stream_id, row), None, row, stream_id
                )
            )

        return Built(
            drawn_alone,
            None,
            _anomaly_flag_name(attrs),
            self._anomaly_flag_column(stream_id, gen, domain),
        )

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
        p = anomaly.probability
        # A cell ``missing=`` blanked has no spike left to label. The independently-drawn types
        # get this from the in-memory builder they re-run; the inline ones decide here, so the
        # same rule has to be written down twice.
        # ``missing_when=`` narrows WHICH rows can be blanked, so the flag has to read the same
        # condition or it goes back to disagreeing with the value on every row the condition
        # excludes.
        missing = imperfections.parse_missing(gen.attrs)
        if missing is not None and missing.probability <= 0:
            missing = None

        def flag(row: int) -> str | None:
            if domain.pop_index_at(row) is None:
                return None
            if inline:
                drawn = seekable.uniforms(self.seed, f"{stream_id}#anom", row, 1)[0]
                # Selection is only half of it: a spike that leaves the printed value as it was
                # — a word, `0`, anything at factor 1 — made no outlier. ``raw_at`` is the value
                # BEFORE the modifiers ran — it has to be the raw one, because once ``missing=``
                # has blanked a cell a word and a spiked number look alike.
                raw = None if raw_at is None else raw_at(row)
                outlier = (
                    imperfections.spike_of(raw, anomaly.factor)
                    if drawn < p and raw is not None
                    else None
                )
                spiked = outlier is not None
                if missing is not None:
                    # The condition reads the value the blanking pass would see — after the
                    # spike, exactly as the in-memory pass does.
                    value = outlier if outlier is not None else (raw or "")
                    if self._missing_eligible(missing, row, value) and (
                        seekable.uniforms(self.seed, f"{stream_id}#miss", row, 1)[0]
                        < missing.probability
                    ):
                        return "false"
                return str(spiked).lower()
            # The very build `drawn_alone` makes for the row, told its row. Without it a
            # `missing_when=` that reads another column read row 0's: the flag said `true` beside
            # a cell the value build had blanked, wherever the two rows' conditions differed.
            spiked = [False]
            self._gen_values(
                gen,
                seekable.generator(self.seed, stream_id, row),
                spiked,
                row=row,
                stream_id=stream_id,
            )
            return str(spiked[0]).lower()

        return flag

    def _gen_values(
        self,
        gen: Gen,
        prng,
        flags_out: list[bool] | None,
        row: int | None = None,
        stream_id: str | None = None,
    ) -> list[str]:
        """One row's worth of an independently-drawn generator.

        The values and the modifiers come off the SAME generator, in that order, because that is
        the order the in-memory engine takes them in. Splitting them across two streams would give
        a different column for the same seed, which is the one thing neither engine may do.
        """
        run = self._row_run(prng, row, stream_id)
        repeat = repeat_gen.parse(gen.attrs)
        if repeat is None:
            return memory._finish(
                memory._generate(gen, 1, run),
                gen.attrs,
                prng,
                [False] if flags_out is None else flags_out,
                # `reader`, not `run`: the last argument hands `missing_when` the column
                # reader built above, without switching on the keyed-inline anomaly draw
                # that passing this as `run` would. A MAR condition reads another column
                # here exactly as it does on the in-memory engine, over the lazy columns
                # this engine resolves one row at a time.
                reader=run,
            )
        # A repeating cell built for one row is the in-memory engine's own one-row repeat: its
        # lengths and values dealt from decks keyed by a draw off this row's stream.
        return memory._repeat_values(gen, repeat, 1, run)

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
            http=self.http,
        )

    def _whole_column_pack_body(self, gen: Gen, stream_id: str) -> Callable[[int], str] | None:
        """A pack body that apportions a share over the whole column, as a reader of one
        population index — or ``None`` when ``gen`` is not such a pack.

        A nested engine over the body's own sequences, over the run's count and under a seed
        salted with this column's stream — the seed the in-memory engine gives the body, so the
        two assemble the same rows. A lone ``<gen>`` body is the one-sequence body ``value`` with
        one unnamed part, keyed ``value#p0`` on every engine. A body carrying its own ``<valid>``
        is refused: rejecting a row and redrawing it is a whole-column decision with no lazy form.
        """
        if not self._pack_needs_whole_column(gen):
            return None
        from ..model.config import Item
        from ..parser import config_builder

        address = gen.attrs.get("value", "")
        locale = gen.attrs.get("local") or self.config.locale
        source = self.packs.load(address, locale).generator or ""
        if "<sequence" in source or "<data" in source:
            body = config_builder.parse_pack_body(source)
            if body.validate is not None:
                raise UnsupportedError(
                    f'a pack generator ("{stream_id}") whose value is apportioned across the '
                    "whole column cannot be resolved one row at a time — every row would take "
                    "the largest share; the in-memory engine handles it (run without a forced "
                    "streaming engine)"
                )
            sequences, output = list(body.sequences), body.output
            inject = self.config.inject
        else:
            lone = config_builder.parse_gen_tag(source)
            sequences, output = [SequenceSpec("value", items=[Item(gen=lone)])], "${{value}}"
            # The output above is written in the default markers, so it is read with them: under
            # a config's own inject= it would print the literal `${{value}}` on every row.
            inject = interpolate.DEFAULT_INJECT

        # The body's own config: its sequences, and none of the run's groups or assertions —
        # those name the run's columns, not the body's.
        inner = StreamEngine(
            replace(
                self.config,
                sequences=sequences,
                seed=f"{self.seed}|{stream_id}",
                count=self.count,
                env_uniq_groups=[],
                env_distinct_groups=[],
                asserts=[],
            ),
            self.packs,
            self.now_millis,
            self.base_dir,
        )

        def at(r: int) -> str:
            return interpolate.apply(
                output,
                inject,
                lambda name: inner.columns[name](r) if name in inner.columns else None,
            )

        return at

    def _pack_needs_whole_column(self, gen: Gen | None) -> bool:
        """Is this ``<gen>`` a pack generator that only answers correctly over a whole column?"""
        if gen is None or gen.type != "template":
            return False
        address = gen.attrs.get("value", "")
        locale = gen.attrs.get("local") or self.config.locale
        if not address or "${{" in address:
            return False
        from . import router

        try:
            if not self.packs.exists(address, locale):
                return False
            return router._needs_whole_column(self.packs, address, locale)
        except (ValueError, OSError):
            # An address that does not resolve is the validator's problem, not this one's.
            return False

    def _plain_list(self, gen: Gen, weight_column: str | None) -> list[str] | None:
        """The value list of a PLAIN pack or a PLAIN file — no weights, no rows, no quantile."""
        if gen.type == "template":
            address = gen.attrs.get("value", "")
            locale = gen.attrs.get("local") or self.config.locale
            if not address or not self.packs.exists(address, locale):
                return None
            entry = self.packs.load(address, locale)
            if entry.is_generator or entry.weighted or not entry.values:
                return None
            return list(entry.values)
        if (
            gen.type == "file"
            and weight_column is None
            and not (gen.attrs.get("row") or "").strip()
            and (gen.attrs.get("read") or "").strip() != "quantile"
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
        locale = gen.attrs.get("local") or self.config.locale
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

        def column(row: int) -> str | None:
            raws = raws_at(row)
            if raws is None:
                return None
            return repeat_gen.join(
                [
                    raw if mod is None else _none_to_empty(mod(row, raw, k))
                    for k, raw in enumerate(raws)
                ],
                repeat,
            )

        flag_name = _anomaly_flag_name(gen.attrs)
        element_flag = repeat_keyed.element_flag(gen, repeat, self.seed, stream_id)
        if flag_name is None or element_flag is None:
            return Built(column)

        def flag(row: int) -> str | None:
            raws = raws_at(row)
            if raws is None:
                return None
            return repeat.separator.join(
                str(element_flag(row, raw, k)).lower() for k, raw in enumerate(raws)
            )

        return Built(column, None, flag_name, flag)

    def _listed_column(self, stream_id, values, weights, domain, repeat, mod, gen: Gen) -> Built:
        """A LISTED column dealt from a deck, resolved one row at a time.

        Without ``repeat``, row ``i`` is dealt the card at its population index, and the column is
        published as a parent: what it deals a row is also the rank that row holds inside its
        value's sub-population, which is the population index a ``parent=`` child, a ``<switch>``
        branch and a ``<mix>`` case are numbered by. With ``repeat``, the row reads the value slots
        its length deal gave it (see ``repeat_gen.repeat_deal``) — or, under ``distinct``, chooses
        from the pool off its own stream, since a row that must not repeat itself cannot read a
        dealt slot.

        Inside a uniq (``domain.whole_run``) the deck is dealt whole-run over that many rows; a
        repeating column deals its slots in windows on either engine, uniq or not.
        """
        whole_run = domain.whole_run
        # Over every row of the run, a windowed deck can number a value's rows densely.
        run_count = self.count if domain is FULL_DOMAIN else None
        dealt = (
            deck.deck_for_whole_run(whole_run, weights, self.seed, stream_id)
            if whole_run is not None and repeat is None
            else deck.deck_of(weights, permute.key(self.seed, stream_id))
        )
        flag_name = _anomaly_flag_name(gen.attrs)

        if repeat is None:

            def base(row: int) -> str | None:
                r = domain.pop_index_at(row)
                return None if r is None else values[deck.category_at(dealt, r)]

            def child_rank_at(row: int, value: str) -> int | None:
                r = domain.pop_index_at(row)
                if r is None:
                    return None
                v, rank = deck.rank_at(dealt, r)
                return rank if values[v] == value else None

            dense_cache: dict[int, DenseRanks] = {}

            def dense_of(value: str) -> DenseRanks | None:
                if value not in values:
                    return None
                at = values.index(value)
                # A value listed twice is two values' worth of ranks, which never number its rows
                # densely.
                if len(values) - 1 - values[::-1].index(value) != at:
                    return None
                if whole_run is not None:
                    return DenseRanks(dealt.q[at], lambda r: r)
                if run_count is None:
                    return None
                dense = dense_cache.get(at)
                if dense is None:
                    dense = _windowed_dense(dealt, at, run_count)
                    dense_cache[at] = dense
                return dense

            parent = Parent(lambda value: value in values, child_rank_at, dense_of, list(values))
            # The flag is decided off the keyed `#anom` draw that spiked the value and the keyed
            # `#miss` draw that may have blanked it after — the rule every laid-out column follows.
            # Deciding the spike alone wrote `true` beside a cell `missing=` had emptied.
            return Built(
                _wrap(mod, base),
                parent,
                flag_name,
                self._anomaly_flag_column(stream_id, gen, domain, base),
            )

        # A repeating column holds a LIST ("a,b,c"), so `parent="Name.value"` has nothing
        # coherent to match against — it is not advertised as a parent.
        deal = repeat_gen.repeat_deal(repeat, self.seed, stream_id)

        def raws_at(row: int) -> list[str] | None:
            """The elements a row was dealt, before any modifier touched them."""
            p = domain.pop_index_at(row)
            if p is None:
                return None
            keep, start = deal(p)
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
                    values, weights, keep, next_uniform, lambda: "the value list"
                )
            return [values[deck.category_at(dealt, start + k)] for k in range(keep)]

        def column(row: int) -> str | None:
            raws = raws_at(row)
            if raws is None:
                return None
            return repeat_gen.join(
                [
                    raw if mod is None else _none_to_empty(mod(row, raw, k))
                    for k, raw in enumerate(raws)
                ],
                repeat,
            )

        # The label of each element, parallel to the values, as a drawn repeat labels its own and
        # off the same draws the in-memory engine reads (`repeat_keyed.element_flag`). Without it
        # the flag was decided per dealt slot and ignored `missing=` and `distinct`.
        element_flag = repeat_keyed.element_flag(gen, repeat, self.seed, stream_id)
        if flag_name is None or element_flag is None:
            return Built(column)

        def flag(row: int) -> str | None:
            raws = raws_at(row)
            if raws is None:
                return None
            return repeat.separator.join(
                str(element_flag(row, raw, k)).lower() for k, raw in enumerate(raws)
            )

        return Built(column, None, flag_name, flag)

    # ── mix, switch, conditional ────────────────────────────────────────────────────────────

    def _build_mix(self, stream_id: str, mix, domain: Domain) -> Built:
        """``<mix>``: several ways to build one value, in stated proportions.

        The same shape as a weighted text column — a case is dealt from a deck at the row's
        population index — with one addition: each case gets a DOMAIN of its own, numbering its
        rows by their rank among the rows dealt that case, so a generator inside it is numbered
        within them. Without that, two cases drawing from the same pack would take the same values
        in the same order.
        """
        cases = mix.cases
        flag_name = _trim_to_none(mix.flag)

        if not cases:

            def empty(row: int) -> str | None:
                return None if domain.pop_index_at(row) is None else ""

            def flag(row: int) -> str | None:
                return None if domain.pop_index_at(row) is None else "false"

            return Built(empty, None, flag_name, None if flag_name is None else flag)

        weights = deck.percent_weights(mix.percent, len(cases))
        # Inside a uniq the cases are dealt whole-run, and each case's rows are then numbered
        # 0 … q_c - 1 — the whole-run domain its own body deals over.
        dealt = (
            deck.deck_for_whole_run(domain.whole_run, weights, self.seed, stream_id)
            if domain.whole_run is not None
            else deck.deck_of(weights, permute.key(self.seed, stream_id))
        )

        def dealt_at(row: int) -> tuple[int, int] | None:
            r = domain.pop_index_at(row)
            return None if r is None else deck.rank_at(dealt, r)

        resolvers = []
        for c in range(len(cases)):

            def case_rank(row: int, c: int = c) -> int | None:
                got = dealt_at(row)
                return got[1] if got is not None and got[0] == c else None

            case_domain = Domain(case_rank, None if domain.whole_run is None else dealt.q[c])
            resolvers.append(self._case_resolver(cases[c], f"{stream_id}#c{c}", case_domain))

        def column(row: int) -> str | None:
            got = dealt_at(row)
            return None if got is None else resolvers[got[0]](row)

        if flag_name is None:
            return Built(column)

        # The label reads the SAME deal the value does, so the two cannot disagree on any row —
        # that is the point of a ground-truth column.
        def flag_column(row: int) -> str | None:
            got = dealt_at(row)
            return None if got is None else str(cases[got[0]].anomaly).lower()

        return Built(column, None, flag_name, flag_column)

    def _case_resolver(self, case, stream_id: str, domain: Domain) -> Callable[[int], str]:
        """A case body assembled from its pieces: literal text, a generator, or a nested mix."""
        parts: list[Column] = []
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
            elif part.gen is not None:
                parts.append(self._build_gen(f"{stream_id}#p{p}", part.gen, domain).column)
            elif part.mix is not None:
                # A nested mix contributes its value only; flag= is a top-level idea.
                parts.append(self._build_mix(f"{stream_id}#p{p}", part.mix, domain).column)
            else:
                parts.append(self._nested_switch(f"{stream_id}#p{p}", part.switch, domain))

        def resolve(row: int) -> str:
            return "".join(_none_to_empty(part(row)) for part in parts)

        return resolve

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
        )

    def _nested_switch(self, stream_id: str, sw, domain: Domain) -> Column:
        """A ``<switch>`` written inside a ``<case>`` — the nested form.

        Every branch resolves over the SAME domain as the case it sits in. A branch's own rows
        are an intersection of two partitions — the enclosing branch's and the inner subject's
        — and there is no O(1) rank inside an intersection, which is what an exact share would
        need. So a nested branch that declares one is refused here and the router sends the
        config to the in-memory engine. A branch that declares none needs no rank: the row
        decides which branch answers, and both engines read the same row.
        """

        def refuse(where: str):
            return unsupported(
                f'a percentage inside {where} of a nested <switch on="{sw.on}">', stream_id
            )

        entries = []
        for e, entry in enumerate(sw.entries):
            if _case_carries_percent(entry.value):
                raise refuse(f'<case is="{"|".join(entry.keys)}">')
            entries.append(
                (entry.keys, self._case_resolver(entry.value, f"{stream_id}#sw{e}", domain))
            )
        if _case_carries_percent(sw.fallback):
            raise refuse("<default>")
        fallback = (
            None
            if sw.fallback is None
            else self._case_resolver(sw.fallback, f"{stream_id}#swdef", domain)
        )

        def column(row: int) -> str | None:
            key = _none_to_empty(self.value(sw.on, row))
            for keys, resolve in entries:
                if key in keys:
                    return resolve(row)
            return None if fallback is None else fallback(row)

        return column

    def _build_conditional(self, spec: SequenceSpec, whole_run: bool) -> None:
        # The FIRST branch whose `if` holds (or the fallback with no `if`) produces the row's
        # value. A branch keyed on one value of a plain list draws over that value's rows; every
        # other branch draws over all rows, without the parent mask, and the condition decides
        # which branch's value is used. `parent=` is asked first, row by row, as the in-memory
        # engine asks it: outside the parent's rows no branch fires, and the flags and constants
        # are empty too. A branch with no subset of its own draws over the whole run, so inside a
        # uniq it is dealt whole-run over it.
        assert spec.branches is not None
        branches_spec = spec.branches
        name = spec.name or ""
        full = Domain(lambda row: row, self.count) if whole_run else FULL_DOMAIN

        def domain_of(k: int, branch) -> Domain:
            """A branch keyed on ONE value of a plain list takes that value's rows — the subset
            ``parent="G.Male"`` names — and draws over them, numbered by their rank in the
            subject's deck, as the in-memory engine numbers them. A share in any other branch
            needs the branch's rows counted in row order, which no engine can do a row at a time:
            refused, and the router sends it to memory (#74).
            """
            if branch_derived.is_row_local_derived(branch.gen):
                return full
            key = (
                None
                if spec.parent
                else if_key.if_branch_key(
                    branches_spec,
                    k,
                    lambda n: None if n not in self.parents else self.parents[n].values,
                    lambda n: n in self.columns,
                )
            )
            subject = None if key is None else self.parents.get(key.on)
            if key is not None and subject is not None:
                value = key.key

                def rank(row: int) -> int | None:
                    return subject.child_rank_at(row, value)

                if not whole_run:
                    return Domain(rank)
                dense = None if subject.dense_of is None else subject.dense_of(value)
                if dense is None:
                    raise unsupported(
                        f'a <uniq> member whose if= branch tests "{key.on}", whose rows cannot be '
                        "numbered a row at a time",
                        name,
                    )
                return _dense_domain(rank, dense)
            if if_key.gen_carries_percent(branch.gen):
                where = (
                    "the branch with no if="
                    if branch.if_expr is None
                    else f'the if= branch if="{branch.if_expr}"'
                )
                raise unsupported(f"a percentage inside {where}", name)
            return full

        made = [
            self._build_gen(f"{name}#if{b}", branch.gen, domain_of(b, branch))
            for b, branch in enumerate(branches_spec)
        ]
        branches = [m.column for m in made]
        keep = self._parent_row_filter(spec) if spec.parent else None

        def column(row: int) -> str | None:
            if keep is not None and not keep(row):
                return None
            for b, branch in enumerate(spec.branches):
                if branch.if_expr is None or self._condition(branch.if_expr, row):
                    return branches[b](row)
            return None

        self.columns[spec.name or ""] = column

        # A branch carrying ``anomaly_flag="NAME"`` mints the companion ground-truth column.
        # It answers over the SAME conditions: the row's flag comes from whichever branch
        # produced the row's value. A branch that did not declare this name answers ``false``
        # — not empty — because the row IS covered and "no outlier" is the truth about it;
        # a row no branch matched gets None, masking the flag exactly like the value.
        declared: list[str] = []
        for m in made:
            name = (m.flag_name or "").strip()
            if name and name not in declared:
                declared.append(name)
        for flag_name in declared:

            def flag_column(row: int, flag_name: str = flag_name) -> str | None:
                if keep is not None and not keep(row):
                    return None
                for b, branch in enumerate(spec.branches):
                    if branch.if_expr is not None and not self._condition(branch.if_expr, row):
                        continue
                    owner = (made[b].flag_name or "").strip()
                    if owner != flag_name or made[b].flag is None:
                        return "false"
                    return made[b].flag(row) or "false"
                return None

            self.columns[flag_name] = flag_column

        # A constant field is the same on every row, whichever branch fired or none, and empty
        # outside the parent's rows, exactly as the in-memory engine fills it — and it takes no
        # draw.
        for constant in spec.constants or []:

            def constant_column(row: int, text: str = constant.text) -> str | None:
                return None if keep is not None and not keep(row) else text

            self.columns[f"{spec.name}.{constant.name}"] = constant_column

    def _build_switch(self, spec: SequenceSpec, whole_run: bool) -> None:
        sw = spec.switch_spec
        full = Domain(lambda row: row, self.count) if whole_run else FULL_DOMAIN
        subject = self.parents.get(sw.on)

        def branch_domain(keys: list[str]) -> Domain | None:
            """The rows that chose this branch, numbered within themselves.

            Every branch used to get ``full``, which made a ``<mix percent="20,80">`` inside
            ``<case is="Male">`` apportion its 20% over ALL the rows; the ones that landed on
            female rows were then discarded. The subset was never out of reach — ``Parent``
            answers both questions a branch needs, and ``_domain_of`` uses them for
            ``parent="Gender.Male"`` today.

            One key only. A multi-key entry (``US|CA|MX``) is the union of subsets, and ranks
            across a union do not compose from the per-value ranks — the interleaving is what
            decides them. Refused below rather than approximated.
            """
            if subject is None or len(keys) != 1:
                return None
            key = keys[0]
            if not subject.has_value(key):
                return None
            parent = subject

            def rank(row: int) -> int | None:
                return parent.child_rank_at(row, key)

            if not whole_run:
                return Domain(rank)
            # Inside a uniq the branch is dealt whole-run over its rows, numbered densely.
            dense = None if parent.dense_of is None else parent.dense_of(key)
            if dense is None:
                raise unsupported(
                    f'a <uniq> member switched on "{sw.on}", whose rows cannot be numbered a row '
                    "at a time",
                    spec.name or "",
                )
            return _dense_domain(rank, dense)

        entries = []
        for e, entry in enumerate(sw.entries):
            domain = branch_domain(entry.keys)
            if domain is None and _case_carries_percent(entry.value):
                # Cannot be resolved lazily over the right subset, and resolving it over the
                # wrong one is what this change exists to stop. Refuse, and the run falls back
                # to the in-memory engine, which can.
                raise unsupported(
                    f'a percentage inside <case is="{"|".join(entry.keys)}"> of '
                    f'<switch on="{sw.on}">',
                    spec.name,
                )
            entries.append(
                self._case_resolver(
                    entry.value, f"{spec.name}#sw{e}", full if domain is None else domain
                )
            )

        if _case_carries_percent(sw.fallback):
            # <default> holds the rows no entry matched — a complement, which Parent does not
            # enumerate. Same refusal, same fallback.
            raise unsupported(f'a percentage inside <default> of <switch on="{sw.on}">', spec.name)
        fallback = (
            None
            if sw.fallback is None
            else self._case_resolver(sw.fallback, f"{spec.name}#swdef", full)
        )

        def column(row: int) -> str | None:
            key = _none_to_empty(self.value(sw.on, row))
            for e, entry in enumerate(sw.entries):
                if key in entry.keys:
                    return entries[e](row)
            return None if fallback is None else fallback(row)

        self.columns[spec.name or ""] = column

    # ── distinct ────────────────────────────────────────────────────────────────────────────

    def _apply_distinct(self, spec: SequenceSpec, fields: dict[str, Column]) -> None:
        """``<distinct>``: fields of one record that must not repeat each other.

        Two independent draws from the same pool collide about as often as chance says they
        should, which reads as a bug in a record where a person cannot be their own manager. The
        repair is per row and needs nothing else: a colliding field redraws on a fresh stream until
        it differs, and every implementation redraws in the same order on the same streams.
        """
        if spec.distinct_groups is None:
            return
        groups = [[f for f in group if f in fields] for group in spec.distinct_groups]
        groups = [g for g in groups if len(g) >= 2]
        if not groups:
            return

        assert spec.fields is not None
        gen_by_field = {f.name: f.gen for f in spec.fields}

        def repair(row: int) -> dict[str, str | None]:
            values = {name: column(row) for name, column in fields.items()}
            for group in groups:
                seen: set[str] = set()
                for field_name in group:
                    value = values[field_name]
                    if value is None:
                        continue  # an inactive row, filtered out by its parent
                    gen = gen_by_field.get(field_name)
                    attempt = 0
                    while value in seen and gen is not None:
                        attempt += 1
                        if attempt > DISTINCT_FUSE:
                            raise StreamError(
                                f'stream mode: <distinct> in sequence "{spec.name}": could not '
                                f'find a value for field "{field_name}" different from the others '
                                f"after {DISTINCT_FUSE} attempts — its source likely has too few "
                                "distinct values."
                            )
                        key = f"{spec.name}.{field_name}#d{attempt}"
                        value = _first(
                            self._gen_values(
                                gen,
                                seekable.generator(self.seed, key, row),
                                None,
                                stream_id=key,
                            )
                        )
                    values[field_name] = value
                    seen.add(value)
            return values

        memo = _RowRepair(repair)
        for field_name in {name for group in groups for name in group}:
            self.columns[f"{spec.name}.{field_name}"] = lambda row, name=field_name: memo.at(
                row
            ).get(name)

    def _apply_env_distinct(self, group: list[str], by_name) -> None:
        """Env-level ``<distinct>``: the named sequences differ from each other on every row.

        Layered over the columns already built rather than folded into them, because the constraint
        is between sequences that are otherwise independent. A collision redraws on a fresh stream,
        in a fixed order, so every implementation repairs the same row the same way.
        """
        members: list[str] = []
        gen_by_name: dict[str, Gen] = {}
        for name in group:
            member = by_name.get(name)
            if member is None or name not in self.columns:
                continue
            if member.is_mix:
                raise unsupported(f'<distinct> member "{name}" is a <mix>', name)
            if member.is_switch:
                raise unsupported(f'<distinct> member "{name}" is a <switch>', name)
            if member.gen is None:
                raise unsupported(f'<distinct> member "{name}" (must be a simple sequence)', name)
            members.append(name)
            gen_by_name[name] = member.gen
        if len(members) < 2:
            return

        base = {name: self.columns[name] for name in members}

        def repair(row: int) -> dict[str, str | None]:
            values = {name: base[name](row) for name in members}
            seen: set[str] = set()
            for name in members:
                value = values[name]
                if value is None:
                    continue  # an inactive row, filtered out by its parent
                attempt = 0
                while value in seen:
                    attempt += 1
                    if attempt > DISTINCT_FUSE:
                        raise StreamError(
                            "stream mode: <distinct> across sequences: could not find a value for "
                            f'sequence "{name}" different from the others after {DISTINCT_FUSE} '
                            "attempts — its source likely has too few distinct values."
                        )
                    value = _first(
                        self._gen_values(
                            gen_by_name[name],
                            seekable.generator(self.seed, f"{name}#ed{attempt}", row),
                            None,
                            stream_id=f"{name}#ed{attempt}",
                        )
                    )
                values[name] = value
                seen.add(value)
            return values

        memo = _RowRepair(repair)
        for name in members:
            self.columns[name] = lambda row, key=name: memo.at(row).get(key)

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

    def _apply_env_uniq(self, group: list[str], by_name) -> None:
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

        members = [name for name in group if name in self.columns]
        if len(members) < 2:
            return
        label = " × ".join(members)

        # A row where some member has no value — outside a `parent=` child's rows, or where no
        # branch fired — is not in the group at all, exactly as the in-memory engine leaves it (it
        # takes only the rows every member fills). Such a row is given a tuple of its own, so it
        # never repeats, and a block of its own, so it is never taken to donate a value: without
        # both, an empty child cell counted as a value and the repair moved a child's value onto
        # a row its parent never chose. Only a group with a member that can be empty pays for it.
        #
        # The private tuple rides on one member that can be empty — never on a switch subject,
        # because a switch reads its subject back from the columns while the row is being asked
        # about, and the subject would then ask about the row again.
        def can_be_empty(name: str) -> bool:
            spec = by_name.get(name)
            return spec is not None and (
                _trim_to_none(spec.parent) is not None or spec.is_conditional or spec.is_switch
            )

        subject_names = {
            by_name[name].switch_spec.on
            for name in members
            if name in by_name and by_name[name].switch_spec is not None
        }
        carrier = next(
            (name for name in members if can_be_empty(name) and name not in subject_names), None
        )
        # The columns as drawn, captured before the repaired ones replace them.
        drawn = [self.columns[name] for name in members if can_be_empty(name)]

        def outside(row: int) -> bool:
            return any(column(row) is None for column in drawn)

        private = "\u0000"

        def resolver(name: str) -> Callable[[int], str]:
            column = self.columns[name]
            if name != carrier:
                return lambda row: column(row) or ""
            return lambda row: f"{private}{row}" if outside(row) else (column(row) or "")

        resolvers = [resolver(name) for name in members]

        # The columns a switch member is keyed by. Empty for an ordinary group, and then every row
        # may trade with every other, as it always could.
        subjects: list[str] = []
        for name in members:
            spec = by_name.get(name)
            on = spec.switch_spec.on if spec is not None and spec.switch_spec is not None else None
            if on is not None and on not in subjects and on in self.columns:
                subjects.append(on)

        subject_of: Callable[[int], str] | None = None
        if subjects:
            keyed = [self.columns[name] for name in subjects]
            # Any injective key groups the same rows; the separator cannot appear in a value.
            subject_of = lambda row: exact_uniq.JOIN.join(  # noqa: E731
                column(row) or "" for column in keyed
            )
        block_of = subject_of
        if carrier is not None:

            def block_of(row: int) -> str:
                if outside(row):
                    return private
                return "" if subject_of is None else subject_of(row)

        # Told rather than worked out, when a coordinator already did it — and told back when
        # this IS the coordinator. The label is the key on both sides.
        plan = None
        if self.uniq_plan is not None or self.on_uniq_plan is not None:
            plan = exact_uniq.Plan(
                preset=(self.uniq_plan or {}).get(label),
                on_computed=(
                    None
                    if self.on_uniq_plan is None
                    else (lambda moved, key=label: self.on_uniq_plan(key, moved))
                ),
            )
        repaired = exact_uniq.repair(
            members,
            resolvers,
            self.count,
            f'"{label}"',
            self.base_dir,
            block_of,
            self.on_progress,
            plan,
        )
        for name in members:
            fixed = repaired[name]
            if name != carrier:
                self.columns[name] = fixed
                continue
            original = self.columns[name]

            # The carrier hands an outside row its own value back in place of the private tuple
            # — the only rows that hold one, since a unique tuple is never moved.
            def restored(row: int, fixed=fixed, original=original) -> str | None:
                value = fixed(row)
                return original(row) if value is not None and value.startswith(private) else value

            self.columns[name] = restored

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
        if not spec.is_compound or not spec.fields:
            raise unsupported("uniq on a simple sequence (a whole-column draw)", spec.name)
        if _trim_to_none(spec.parent) is not None:
            raise unsupported("uniq combined with a parent", spec.name)
        fields = []
        for f in spec.fields:
            gen = f.gen
            if gen.type != "text":
                raise unsupported(
                    f'uniq field "{f.name}" of type "{gen.type}" (only text lists)', spec.name
                )
            values = list(dict.fromkeys(_split_text(gen.attrs.get("value", ""))))
            if not values:
                raise unsupported(f'uniq field "{f.name}" with an empty value list', spec.name)
            weights = list(deck.percent_weights(gen.attrs.get("percent"), len(values)))
            fields.append(Field(f"{spec.name}.{f.name}", values, weights))

        for name, resolver in arrange(
            fields, self.count, self.seed, f'"{spec.name}"', self.base_dir, self.on_progress
        ).items():
            self.columns[name] = resolver

    # ── modifiers ───────────────────────────────────────────────────────────────────────────

    def _modifier_for(self, stream_id: str, attrs: dict[str, str], element_draws: int):
        """The per-row passes an inline-built value still needs: outliers, blanks, formatting."""
        anomaly = imperfections.parse_anomaly(attrs)
        missing = imperfections.parse_missing(attrs)
        has_anomaly = anomaly is not None and anomaly.probability > 0
        has_missing = missing is not None and missing.probability > 0
        mask = attrs.get("mask")
        case_name = attrs.get("case")
        has_format = mask is not None or (case_name is not None and is_case_transform(case_name))

        if not has_anomaly and not has_missing and not has_format:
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
            if mask is not None:
                out = apply_mask(mask, out)
            if case_name is not None and is_case_transform(case_name):
                out = apply_case(case_name, out)
            return out

        return modify

    # ── rendering ───────────────────────────────────────────────────────────────────────────

    def _each_info(self) -> dict[str, repeat_gen.Spec]:
        out: dict[str, repeat_gen.Spec] = {}
        for spec in self.config.sequences:
            if spec.gen is None:
                continue
            parsed = repeat_gen.parse(spec.gen.attrs)
            if parsed is not None and spec.name:
                out[spec.name] = parsed
        return out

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
        )

    def _condition(self, expression: str, row: int) -> bool:
        return as_condition(
            expression,
            lambda name: name in self.columns,
            lambda name: _none_to_empty(self.value(name, row)),
            self._lists_at(row),
        )


class _RowRepair:
    """One row's repaired values, kept for as long as that row is the one being asked about.

    The fields of a row are asked for one after another, so a single-entry memo turns N lookups
    into one repair rather than N.
    """

    __slots__ = ("_compute", "_row", "_values")

    def __init__(self, compute) -> None:
        self._compute = compute
        self._row = -1
        self._values: dict[str, str | None] = {}

    def at(self, row: int) -> dict[str, str | None]:
        if row != self._row:
            self._values = self._compute(row)
            self._row = row
        return self._values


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
) -> StreamEngine:
    """The run as addressable records, computed on demand.

    Iterating this holds one row at a time, so a caller can walk a run far larger than memory and
    read the same values the in-memory engine would have given them.

    ``exact_uniq`` decides how a ``uniq="true"`` sequence is built: false gives uniform distinct
    combinations, which is all this engine can promise on its own; true builds each column to its
    exact quota instead and verifies the result on disk.
    """
    return StreamEngine(
        config, packs, now_millis, base_dir, exact_uniq, on_progress, uniq_plan, on_uniq_plan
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


# ── small helpers ───────────────────────────────────────────────────────────────────────────


def _is_dynamic_template(gen: Gen) -> bool:
    """A ``<gen type="template">`` whose address interpolates a field, resolved per row."""
    return gen.type == "template" and "${{" in gen.attrs.get("value", "")


def _wrap(mod, column: Column) -> Column:
    return column if mod is None else (lambda row: mod(row, column(row), 0))


def _split_text(value: str) -> list[str]:
    return [part.strip() for part in value.split(",")]


def _first(values: list[str]) -> str:
    return values[0] if values else ""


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
    if raw is None or not raw.strip():
        return fallback
    return int(raw.strip())


def _none_to_empty(value: str | None) -> str:
    return "" if value is None else value


def _trim_to_none(value: str | None) -> str | None:
    if value is None:
        return None
    trimmed = value.strip()
    return trimmed or None


def _advertise_fields(
    spec: SequenceSpec, fields: dict[str, Parent], parents: dict[str, Parent]
) -> None:
    """Advertise a compound's fields as parents under their dotted names (``P.g``), so a
    ``<switch on="P.g">`` or an ``if="P.g == 'M'"`` branch is numbered by the field's deck — the
    same ranks the in-memory engine keeps for the field. A compound with ``<distinct>`` or
    ``uniq="true"`` rearranges its fields after the draw, so the deck no longer says which row
    holds which value, and none of its fields is advertised. The in-memory engine forgets the same
    decks (``per_row.forget_field_layouts``).
    """
    if spec.distinct_groups is not None or spec.uniq is True:
        return
    parents.update(fields)


def _constant_column(domain: Domain, text: str) -> Column:
    """A constant field: the same value on every row the sequence covers, and no draw at all."""

    def column(row: int) -> str | None:
        return None if domain.pop_index_at(row) is None else text

    return column
