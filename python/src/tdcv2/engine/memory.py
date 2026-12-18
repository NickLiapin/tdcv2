"""The in-memory engine: materialize every column up front, then render row by row.

This is the engine the golden fixtures were captured from, so it is the one a port has to match.
The streaming engines compute a row from its index instead, and are a separate job.

The thing that decides whether output matches is not the algorithm but the ORDER THE SHARED
GENERATOR IS CONSUMED IN. Columns are built in declaration order, each drawing from one generator
seeded once. Building them in a different order, or giving each its own generator, produces
perfectly valid data that matches nothing.
"""

from __future__ import annotations

import math
from collections.abc import Callable
from dataclasses import dataclass, field, replace
from pathlib import Path

from ..compute import evaluate_predicate
from ..compute import evaluate_row as compute_row
from ..date import gen as date_gen
from ..date.plain import to_epoch_millis
from ..distribution import deck
from ..expr import as_condition
from ..expr.match_key import match_key
from ..format import interpolate
from ..format.mask import apply_mask
from ..format.transforms import apply_case, is_case_transform
from ..generators import accumulate as accumulate_gen
from ..generators import date_offset as date_offset_gen
from ..generators import file as file_gen
from ..generators import formula as formula_gen
from ..generators import (
    http_column,
    imperfections,
    number,
    quantile,
    regex,
    symbol,
)
from ..generators import repeat as repeat_gen
from ..generators import stat as stat_gen
from ..model.config import Config, Gen, Group, Item, Line, SequenceSpec
from ..packs import DataPacks
from ..parser import config_builder
from ..pattern import gen as patterns
from ..prng import permute, seekable
from ..prng.prng import Sfc32, create
from ..prng.seekable import open_unit
from ..sequence import assertions, uniq_simple
from ..sequence import pool as pool_mod
from ..sequence import uniq as uniq_lib
from ..stats import dist_params, timeseries
from ..stats import distribution as dist
from . import branch_derived, deck_columns, each, http_uniq, per_row, repeat_keyed
from . import group_pool as group_pool_mod
from . import if_branch_key as if_key
from . import row_pool as row_pool_mod

# How many redraws a <distinct> field gets before its source is called too small.
DISTINCT_FUSE = 100

# How many independent redraws before a uniq= config is declared genuinely impossible.
UNIQ_REDRAW_ATTEMPTS = 8

# How many redraws a <valid> constraint gets before the generator is called impossible.
VALID_FUSE = 100

# Pack bodies parse once and are then reused, keyed by the body's own TEXT. Not by the address:
# `person.male.fullName` names a different file under every locale (and under every set of data
# roots), and keyed by address the first locale a process loaded answered for all of them.
_PACK_BODIES: dict[str, object] = {}


class EngineError(RuntimeError):
    """A run that cannot be completed — always with the number that would have worked."""


@dataclass(frozen=True, slots=True)
class Rendered:
    """A finished run: the text, and the columns it was rendered from.

    Both, because they answer different questions. A test that asserts on a field wants the
    column; a file on disk wants the text. Generating them separately would take two runs of the
    generator and could produce two different answers.
    """

    output: str
    columns: dict[str, list[str | None]]
    count: int
    #: The list columns' elements, by name — a ``repeat=`` column, a per-row pool's field.
    lists: dict[str, Callable[[int], list[str]]] = field(default_factory=dict)

    def text(self) -> str:
        """The whole run as text — the same call the streaming engines answer."""
        return self.output

    def write_to(self, emit) -> None:
        emit(self.output)

    def records(self):
        """The text in one piece — the same call the streaming engines answer record by record.

        Every row was rendered before the first could be handed over, so a row that fails does so
        before anything is written, and there is nothing to gain from cutting the text up again.
        """
        if self.output:
            yield self.output

    def value(self, column: str, row: int) -> str | None:
        values = self.columns.get(column)
        return None if values is None else values[row]

    def items(self, column: str, row: int) -> list[str] | None:
        """Row ``row`` of a list column, element by element; ``None`` for any other column."""
        elements = self.lists.get(column)
        return None if elements is None else elements(row)

    def sequence_names(self) -> list[str]:
        """The declared sequences, in declaration order — not the built-in rows."""
        return [name for name in self.columns if not name.startswith("_")]


@dataclass(slots=True)
class _Run:
    """Everything the column builders need, gathered so the call sites stay readable."""

    config: Config
    packs: DataPacks
    now_millis: int
    base_dir: Path | None
    prng: Sfc32
    # Row links are shared across the whole render: two sequences naming one key must land on the
    # same rows, whichever sequence reaches it first. Each is the file it reads and the line an
    # output row reads, asked by the ABSOLUTE row.
    row_links: dict[str, tuple[str, Callable[[int], int]]] = field(default_factory=dict)
    # The column being built, as the registry keys it — `Name`, or `Name.field` for a compound
    # field. It is the stream name the per-row derivation hashes, and it must be the SAME string
    # the streaming engine passes, or the two key their randomness differently.
    stream_id: str | None = None
    #: The column this build belongs to, when the caller is a one-row resolver with no
    #: ``stream_id`` of its own to lend. Only a pack generator reads it: its body is seeded from
    #: the column's identity. Carried under its own name rather than as ``stream_id``, because
    #: setting that on a one-row run switches on every whole-column layout inside it — measured,
    #: a ``<distinct>`` redraw changed its answer, and ``<distinct>`` has nothing to do with packs.
    column_stream_id: str | None = None
    # The ABSOLUTE row each drawn position belongs to, when the column does not cover every row.
    # See `per_row.for_stream` for why a parented column needs it.
    rows: list[int] | None = None
    #: The POPULATION index of each drawn position, parallel to ``rows``, when it is not the
    #: position itself — see ``per_row.pop_index``. A subset's members are numbered by their rank
    #: in the deck that chose them, and that rank is what a deck deals from, a counter counts and
    #: a walk steps through, on every engine. The ranks are not 0, 1, 2 … in general: the last
    #: partial window of the parent's deck leaves gaps, and numbering by position instead would
    #: make a child's values depend on how long the run is.
    pops: list[int] | None = None
    #: Set while building a column that takes part in a uniq — a field of a compound
    #: ``uniq="true"``, or a member of a ``<uniq>`` group. Its decks are then dealt WHOLE-RUN
    #: over the positions being built, numbered densely in population order, instead of in
    #: windows: uniq rearranges the run as a whole, and a small group is only feasible when each
    #: share is exact over it. See ``per_row.layout_deal``.
    whole_run: bool = False
    #: The seed a pack body inside a one-element build is seeded from, when it is not the run's:
    #: one element of a repeat keyed by a DRAWN key hands that key down, as the reference does.
    column_seed: str | None = None
    #: The rows of the whole run this build belongs to, when the build has a run of its own: what
    #: a pack body's ``_total`` and ``_last`` answer for. ``None`` on a one-row build lent by the
    #: streaming engine, which has no run to speak for and answers for its own rows.
    total: int | None = None
    # The deck each finished column was dealt from, by column name. Shared by reference across
    # every derived run, so a column declared later can see one built earlier.
    layouts: dict[str, per_row.ExactLayout] | None = None
    # A finished column's value at an ABSOLUTE row — what a `<switch>` inside a `<case>` looks
    # its subject up in. A nested switch is not a column and never reaches the registry, so it
    # cannot be resolved the way the env-level form is.
    value_at: Callable[[str, int], str | None] | None = None
    #: Is this name a COLUMN at all? ``value_at`` answers ``None`` both for a column that is
    #: empty on this row and for a word that is no column, and the two must not be confused —
    #: an unresolved ``${{Name}}`` stays as written, an empty cell becomes empty text.
    has_column: Callable[[str], bool] | None = None
    #: This build is ONE ROW of a bigger one. Set by every caller that narrows to a single row on
    #: purpose — the per-row loop below, one element of a repeat list, a redraw, a pack body built
    #: for one row — and by the streaming engine on its own one-row runs. Two things read it:
    #: the per-row loop, which must not re-enter itself, and anything that is only correct across
    #: a whole column, which must refuse rather than plan a quota over a single row.
    per_row: bool = False
    #: The instants a finished column kept, by name — ``None`` for a column that keeps none. What a
    #: date offset inside a ``<case>`` or an ``if=`` branch measures from.
    instants_of: Callable[[str], list[int | None] | None] | None = None
    #: The ABSOLUTE rows this build will actually keep, when it builds more than it keeps. A
    #: ``<switch>`` branch that cannot be numbered, a nested switch and an ``if=`` branch are
    #: built over the whole run and picked from. A formula or a date offset draws nothing that
    #: depends on the other rows, but it CAN fail on one — ``Y / X`` where X is zero — and a
    #: refusal on a row nobody keeps is one the streaming engine never raises. So those two
    #: compute only these rows. Nothing else reads it.
    kept_rows: frozenset[int] | None = None
    #: The run's http columns. A ``type="http"`` generator asks it for its column and waits for
    #: the batches it needs, right where the column is built — so a column declared below reads
    #: the real answer. Absent, an http generator refuses rather than emit silent placeholders.
    http: http_column.HttpSession | None = None
    #: The list columns' elements by name, for the list functions of an ``if=`` branch.
    lists: dict[str, Callable[[int], list[str]]] | None = None


def render(config: Config, packs: DataPacks, now_millis: int, base_dir: Path | None = None) -> str:
    return build(config, packs, now_millis, base_dir).output


def build(
    config: Config,
    packs: DataPacks,
    now_millis: int,
    base_dir: Path | None = None,
    on_progress=None,
) -> Rendered:
    count = config.count
    tables = build_pool_tables(config, packs, now_millis, base_dir)
    lists: dict[str, Callable[[int], list[str]]] = {}
    row_pools: dict[str, row_pool_mod.RowPoolAccess] = {}
    columns = _build_columns(
        config,
        count,
        packs,
        now_millis,
        base_dir,
        pool_tables=tables,
        lists=lists,
        row_pools=row_pools,
    )

    # A service's answers marked uniq="true" are checked first, for the same reason.
    for name in http_uniq.sequences(config):
        column = columns.get(name)
        if column is not None:
            http_uniq.check(name, column.__getitem__, count)
    # The run is finished; now the config gets to check its own output — before a single line
    # is written, because a file that exists is a file someone will use.
    assertions.check(
        config.asserts,
        config.sequences,
        lambda name, row: columns[name][row] if name in columns else None,
        lambda name: name in columns,
        count,
    )

    each_info = _each_info(config)
    # What an each= may walk besides a list: the run-wide pools, and the per-row pools whose
    # tables were built with the rows.
    walked = {**tables, **row_pools} if row_pools else tables
    fx = config.fixtures
    out: list[str] = []
    _emit(out, fx.before, columns, 0, config.inject, each_info, walked, lists)

    # About one report per half-percent: cheap enough to leave on always.
    report_every = max(1, count // 200)
    for row in range(count):
        if on_progress is not None and row % report_every == 0:
            on_progress("render", row, count)
        # Before the row is written, not after: a row that fails its own config's claim
        # should not reach the file when the engine can still help it.
        assertions.check_row(
            config.asserts,
            lambda name, at: columns[name][at] if name in columns else None,
            lambda name: name in columns,
            row,
        )
        _emit(out, fx.before_block, columns, row, config.inject, each_info, walked, lists)

        # The suppressed lines are dropped first. A delimiter belongs between the lines that
        # SURVIVE, so deciding that up front is what keeps a separator off the last one standing.
        # An each= line asks its if= of every element instead, with the element in scope, and a
        # <group> decides its own if= as a whole.
        active = [
            line
            for line in config.block
            if line.if_expr is None
            or line.each
            or isinstance(line, Group)
            or _condition(line.if_expr, columns, row, lists)
        ]
        # The OUTPUT lines, not the <line> ELEMENTS. One `<line each="Items">` produces as many
        # output lines as the list has elements, and the three per-line fixtures are documented
        # as wrapping "the lines of a record" — so they have to see what the reader sees. They
        # used to see the elements, and <delimiter_line> between the repetitions of an each= line
        # therefore did nothing at all: no comma between the members of an array, in silence.
        emitted: list[str] = []
        for line in active:
            emitted.extend(
                _render_line(line, columns, row, config.inject, each_info, walked, lists)
            )
        for i, text in enumerate(emitted):
            _emit(out, fx.before_line, columns, row, config.inject, each_info, walked, lists)
            out.append(text)
            _emit(out, fx.after_line, columns, row, config.inject, each_info, walked, lists)
            if i < len(emitted) - 1:
                _emit(out, fx.delimiter_line, columns, row, config.inject, each_info, walked, lists)

        _emit(out, fx.after_block, columns, row, config.inject, each_info, walked, lists)
        if row < count - 1:
            _emit(out, fx.delimiter_block, columns, row, config.inject, each_info, walked, lists)

    _emit(out, fx.after, columns, count - 1, config.inject, each_info, walked, lists)
    # Said at the end as well as along the way: a phase a watcher sees CLOSE is a phase it
    # can tell from a stall. The sweep above reports every half-percent and so stops short.
    if on_progress is not None:
        on_progress("render", count, count)
    return Rendered("".join(out), columns, count, lists)


def _emit(
    out: list[str],
    lines: list[Line],
    columns,
    row: int,
    inject: str,
    each_info,
    pools,
    lists=None,
) -> None:
    for line in lines:
        # Its if= is read on the row the fixture stands beside: it used to be ignored in all five,
        # so a header the config said to leave out was printed anyway.
        plain = not isinstance(line, Group) and not line.each
        if plain and line.if_expr is not None and not _condition(line.if_expr, columns, row, lists):
            continue
        # A fixture line is one output line; extend rather than append, because _render_line
        # hands back the LINES now and a two-line fixture must not come out joined.
        out.extend(_render_line(line, columns, row, inject, each_info, pools, lists))


def _each_info(config: Config) -> dict[str, repeat_gen.Spec]:
    """The repeating sequences, by name. A name that is not here is not a list."""
    out: dict[str, repeat_gen.Spec] = {}
    for spec in config.sequences:
        if spec.gen is None:
            continue
        parsed = repeat_gen.parse(spec.gen.attrs)
        if parsed is not None and spec.name:
            out[spec.name] = parsed
    return out


# ── pools ───────────────────────────────────────────────────────────────────────────────────


def build_pool_tables(
    config: Config, packs: DataPacks, now_millis: int, base_dir: Path | None
) -> dict[str, pool_mod.PoolTable]:
    """Compute every ``<pool>`` declared in the config, once, before any row exists.

    A pool is built by the ORDINARY column machinery with ``count`` set to the member count
    instead of the row count — which is the whole reason a ``<uniq>``, a ``<mix>``, an ``if=`` or
    a ``parent=`` inside a pool behaves exactly as it does outside one, with nothing here to make
    it so.
    """
    tables: dict[str, pool_mod.PoolTable] = {}
    for spec in config.pools:
        if not spec.name or spec.count < 1:
            continue  # the validator already said so
        # The pools already built — so a MEMBER can reference one, exactly as a row does.
        # Declaration order is the whole cycle check: a pool sees only the pools above it.
        tables[spec.name] = build_pool_table(
            spec,
            spec.count,
            pool_mod.pool_seed(config.seed, spec.name),
            config,
            packs,
            now_millis,
            base_dir,
            tables,
        )
    return tables


def build_pool_table(
    pool,
    count: int,
    seed: str,
    config: Config,
    packs: DataPacks,
    now_millis: int,
    base_dir: Path | None,
    tables: dict[str, pool_mod.PoolTable],
    outer: tuple[dict[str, str | None], dict[str, int | None]] | None = None,
) -> pool_mod.PoolTable:
    """One pool's table: ``count`` members of ``pool`` built from ``seed``.

    Shared by the run-wide pools above and by a per-row pool, which calls it once per row with
    that row's size, a seed keyed by the row, and the row's own columns as ``outer`` — so the two
    kinds of pool cannot drift apart in what a member may hold.
    """
    if count < 1:
        return pool_mod.PoolTable(pool.name, 0, [], {})
    inner = replace(
        config,
        count=count,
        # Its own derived seed, so the member a doctor works at is fixed by the pool rather than
        # by wherever the run happens to have got to.
        seed=seed,
        sequences=pool.sequences,
        env_uniq_groups=pool.uniq_groups,
        env_distinct_groups=pool.distinct_groups,
        pools=[],
    )
    built = _build_columns(inner, count, packs, now_millis, base_dir, tables, outer=outer)
    fields: list[str] = []
    columns: dict[str, list[str]] = {}
    for member in pool.sequences:
        # A member that references another pool publishes ONLY `name.field` — a record has
        # no value of its own — which is why this matches the dotted keys too.
        for key, values in built.items():
            if key != member.name and not key.startswith(f"{member.name}."):
                continue
            fields.append(key)
            columns[key] = [v or "" for v in values]
    return pool_mod.PoolTable(pool.name, count, fields, columns)


def _register_row_pool(
    spec: SequenceSpec,
    columns: dict[str, list[str | None]],
    instants: dict[str, list[int | None]],
    count: int,
    config: Config,
    packs: DataPacks,
    now_millis: int,
    base_dir: Path | None,
    tables: dict[str, pool_mod.PoolTable],
    lists: dict[str, Callable[[int], list[str]]],
    row_pools: dict[str, row_pool_mod.RowPoolAccess],
) -> None:
    """A per-row pool: every row's table built in row order, and the columns the row reads it by.

    ``Lines`` itself is walked by an ``each`` (``row_pools``); ``Lines.<field>`` is the members'
    values joined with a comma, holding its exact elements beside the text (``lists``), so a
    member value with a comma in it stays one element; ``Lines._length`` is the member count.
    """
    spec_pool = spec.row_pool
    assert spec_pool is not None
    access = row_pool_access(
        spec_pool,
        config,
        packs,
        now_millis,
        base_dir,
        tables,
        list(columns),
        # A name no column holds reads blank, as the reference's registry answers it: a group key
        # or a count column the validator refused must not stop the run here.
        lambda name, row: columns[name][row] if name in columns else None,
        instants.get,
        # A renew= condition reads the columns built so far, as an `if=` on this row would.
        lambda expr, row: _condition(expr, columns, row, lists),
    )
    # A group pool's rows share their table object, so this holds one table per group run.
    built = access.materialize(count)
    row_pools[spec_pool.name] = access
    for field_name in access.fields:
        path = f"{spec_pool.name}.{field_name}"
        columns[path] = [",".join(t.columns.get(field_name, [])) for t in built]
        lists[path] = lambda row, f=field_name: access.table_at(row).columns.get(f, [])
    columns[f"{spec_pool.name}._length"] = [str(t.count) for t in built]
    if isinstance(access, group_pool_mod.GroupPoolAccess):
        columns[f"{spec_pool.name}._renewed"] = [
            "true" if access.renewed_at(row) else "false" for row in range(count)
        ]


def row_pool_access(
    spec,
    config: Config,
    packs: DataPacks,
    now_millis: int,
    base_dir: Path | None,
    tables: dict[str, pool_mod.PoolTable],
    declared: list[str],
    read: Callable[[str, int], str | None],
    instants_of: Callable[[str], date_offset_gen.Instants | None] | None,
    holds: Callable[[str, int], bool],
) -> row_pool_mod.RowPoolAccess:
    """Row by row access to the per-row or group pool ``spec``, for either kind of engine.

    ``declared`` is every column the row holds when the pool is reached. Builtins stay out of
    what a member reads: a member has its own, and ``_count`` inside the pool is the member's
    place. ``holds`` answers a group pool's ``renew=`` condition on a row.
    """

    def build_one(pool, size: int, seed: str, values, kept) -> pool_mod.PoolTable:
        return build_pool_table(
            pool, size, seed, config, packs, now_millis, base_dir, tables, (values, kept)
        )

    above = [name for name in declared if not name.startswith("_")]
    max_members = row_pool_mod.row_pool_max_members(spec, config.sequences)
    fields = row_pool_mod.row_pool_fields(spec, tables)
    if spec.lifetime is not None:
        return group_pool_mod.GroupPoolAccess(
            spec,
            spec.lifetime,
            config.seed,
            above,
            read,
            holds,
            instants_of,
            build_one,
            max_members,
            fields,
        )
    return row_pool_mod.RowPoolAccess(
        spec, config.seed, above, read, instants_of, build_one, max_members, fields
    )


def _running(spec: SequenceSpec, columns: dict[str, list[str | None]], count: int) -> None:
    """Publish a running total.

    Reads its source out of the columns rather than drawing anything: a running total
    consumes no randomness at all, which is why adding one leaves every other column
    exactly where it was.
    """
    attrs = spec.gen.attrs if spec.gen is not None else {}
    source = columns.get((attrs.get("of") or "").strip())
    op = accumulate_gen.read(attrs)
    if source is None or op is None:
        return  # the validator reports both

    reset_name = (attrs.get("reset") or "").strip()
    reset_at = columns.get(reset_name) if reset_name else None
    base = (attrs.get("base") or "").strip() or None
    columns[spec.name or ""] = accumulate_gen.apply_column(source[:count], op, base, reset_at)


def _stat(spec: SequenceSpec, columns: dict[str, list[str | None]], count: int) -> None:
    """Publish a statistic over the whole run: ONE value, on every row.

    Reads its source out of the columns rather than drawing anything, exactly as a running total
    does — which is why adding one leaves every other column where it was.
    """
    attrs = spec.gen.attrs if spec.gen is not None else {}
    source = columns.get((attrs.get("of") or "").strip())
    op = stat_gen.read_op(attrs)
    if source is None or op is None:
        return  # the validator reports both
    try:
        decimals = stat_gen.parse_decimals(attrs)
    except stat_gen.StatError:
        return  # a bad decimals= is a diagnostic, not a crash

    stat_gen.refuse_non_numeric(
        spec.name or "", (attrs.get("of") or "").strip(), op, source[:count]
    )
    answer = stat_gen.statistic(source[:count], op, decimals)
    columns[spec.name or ""] = [answer] * count


def _ref_candidates(
    expression: str,
    equality: tuple[str, str] | None,
    buckets: dict[str, list[int]] | None,
    pool_name: str,
    table: pool_mod.PoolTable,
    columns: dict[str, list[str | None]],
    count: int,
    row: int,
) -> list[int]:
    """The members row ``row`` may draw from: all of them, or what a ``filter=`` leaves.

    Its own function because three callers need the same answer — the reference itself, and a
    config-level ``<distinct>`` or ``<uniq>`` deciding which member each of its references may
    still take. The group draws again from what this returns MINUS what the row has already
    given away, which is why the set matters and not just the pick.
    """
    if not expression:
        return list(range(table.count))
    if equality and buckets is not None:
        wanted = (columns.get(equality[1]) or [None] * count)[row] or ""
        eligible = buckets.get(match_key(wanted), [])
        detail = f' ({equality[1]}="{wanted}")'
    else:
        read: dict[str, str] = {}
        eligible = pool_mod.eligible_members(
            expression,
            table,
            lambda n, r=row: (columns[n][r] or "") if n in columns else None,
            read,
        )
        detail = pool_mod.row_values_detail(read)
    if not eligible:
        raise ValueError(pool_mod.no_candidate_message(pool_name, expression, row, detail))
    return eligible


def _draw_member(seed: str, ref_name: str, candidates: list[int], row: int, attempt: int) -> int:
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


class _GroupRef:
    """What one reference in a group needs to answer for itself, gathered once."""

    __slots__ = ("buckets", "equality", "expression", "mask", "name", "pool", "table")

    def __init__(self, name, pool, table, expression, equality, buckets, mask):
        self.name = name
        self.pool = pool
        self.table = table
        self.expression = expression
        self.equality = equality
        self.buckets = buckets
        self.mask = mask


def _group_refs(group, config, columns, count, tables) -> list[_GroupRef]:
    """The references a config-level group holds, or nothing when it holds fewer than two."""
    refs: list[_GroupRef] = []
    for name in group:
        spec = next((s for s in config.sequences if s.name == name), None)
        if spec is None or spec.gen is None or spec.gen.type != "pool":
            continue
        pool_name = (spec.gen.attrs.get("value") or "").strip()
        table = tables.get(pool_name)
        if table is None or table.count < 1:
            continue
        expression = (spec.gen.attrs.get("filter") or "").strip()
        equality = (
            None
            if not expression
            else pool_mod.parse_equality_filter(expression, table, lambda n: n in columns)
        )
        buckets = pool_mod.bucket_by_field(table, equality[0]) if equality else None
        refs.append(
            _GroupRef(
                name,
                pool_name,
                table,
                expression,
                equality,
                buckets,
                _parent_mask(spec, columns, count),
            )
        )
    return refs if len(refs) >= 2 else []


def _pool_distinct_picks(refs, columns, count, seed) -> dict[str, list[int]]:
    """``<distinct>`` around two or more references to the same pool.

    A record has no value of its own to compare — ``${{Doctor}}`` is not a string — so the group
    keeps its promise by IDENTITY: no two of its references hand one row the same member.
    Settled here, while the members are being picked, rather than on the finished columns: a
    column declared after the group must read the repaired value, not the one about to collide.

    A collision is not retried blindly. The candidate set is known, so the member is drawn again
    from the candidates this row has not already given away.
    """
    out = {r.name: [-1] * count for r in refs}
    for row in range(count):
        taken: list[int] = []
        for r in refs:
            # A row this reference does not cover prints nothing, so it takes nothing:
            # counting it would let an absent column narrow a present one.
            if not r.mask[row]:
                continue
            candidates = _ref_candidates(
                r.expression, r.equality, r.buckets, r.pool, r.table, columns, count, row
            )
            pick = _draw_member(seed, r.name, candidates, row, 0)
            if pick in taken:
                free = [m for m in candidates if m not in taken]
                if not free:
                    raise EngineError(
                        f"<distinct> across sequences: row {row} has no member left for "
                        f'"{r.name}" — the sequences in this group have taken every candidate '
                        f"the pool offers. A group of {len(refs)} references needs "
                        f"{len(refs)} members to choose from."
                    )
                pick = _draw_member(seed, r.name, free, row, 1)
            taken.append(pick)
            out[r.name][row] = pick
    return out


def _pool_uniq_picks(refs, columns, count, seed) -> dict[str, list[int]]:
    """``<uniq>`` around two or more references to the same pool.

    One axis further out than ``<distinct>``: no two ROWS take the same combination of members.
    Kept by rearranging the sequence of picks rather than redrawing, so every reference keeps
    its multiset — and the fields follow for free, because a field is a pure function of the
    member. A row that receives another row's pick receives that member whole.
    """
    plain: dict[str, list[int]] = {}
    for r in refs:
        column = [-1] * count
        for row in range(count):
            if not r.mask[row]:
                continue
            candidates = _ref_candidates(
                r.expression, r.equality, r.buckets, r.pool, r.table, columns, count, row
            )
            column[row] = _draw_member(seed, r.name, candidates, row, 0)
        plain[r.name] = column

    # Only rows every reference covers carry a combination to keep unique.
    rows = [i for i in range(count) if all(plain[r.name][i] >= 0 for r in refs)]
    if not rows:
        return plain

    picked = [[str(plain[r.name][i]) for i in rows] for r in refs]
    arranged = uniq_lib.arrange(picked)
    if arranged.distinct < len(rows):
        label = " × ".join(r.name for r in refs)
        raise EngineError(_uniq_group_message(label, len(rows), arranged.distinct))
    for m, r in enumerate(refs):
        for k, row in enumerate(rows):
            plain[r.name][row] = int(arranged.columns[m][k])
    return plain


def _pool_reference(
    spec: SequenceSpec,
    columns: dict[str, list[str | None]],
    mask: list[bool],
    count: int,
    tables: dict[str, pool_mod.PoolTable],
    seed: str,
    config: Config | None = None,
    group_picks: dict[str, list[int]] | None = None,
    row_pools: dict[str, row_pool_mod.RowPoolAccess] | None = None,
) -> None:
    """Publish one member of a pool per row, under ``Ref.field`` for every field it has.

    One pick per ROW, shared by every field: that is what makes the first name and the last name
    in a row belong to the same doctor. Not one pick per field, which is exactly how
    "Дмитрий Иванова" would get out.
    """
    name = spec.name or ""
    pool_name = (spec.gen.attrs.get("value") or "").strip()
    # A pool shared by a group of rows: each row draws from its own group's table.
    lived = (row_pools or {}).get(pool_name)
    if isinstance(lived, group_pool_mod.GroupPoolAccess):
        member_at = group_pool_mod.group_member_at(
            name,
            pool_name,
            (spec.gen.attrs.get("filter") or "").strip(),
            lived,
            seed,
            lambda n: n in columns,
            lambda n, row: columns[n][row],
        )
        for field_name in lived.fields:
            columns[f"{name}.{field_name}"] = [
                member_at(row, field_name) if mask[row] else None for row in range(count)
            ]
        return
    table = tables.get(pool_name)
    if table is None or table.count < 1:
        return  # unknown pool — the validator reports it

    expression = (spec.gen.attrs.get("filter") or "").strip()
    equality = (
        None
        if not expression
        else pool_mod.parse_equality_filter(expression, table, lambda n: n in columns)
    )
    buckets = pool_mod.bucket_by_field(table, equality[0]) if equality else None

    # A `<distinct>` or `<uniq>` around this reference decides its picks, and decides them for
    # the whole group at once — a later member needs the ones before it, and a pick is not a
    # column anybody could read back.
    if config is not None and group_picks is not None and name not in group_picks:
        for groups, is_uniq in (
            (config.env_distinct_groups, False),
            (config.env_uniq_groups, True),
        ):
            for group in groups:
                if name not in group:
                    continue
                refs = _group_refs(group, config, columns, count, tables)
                if not refs:
                    continue
                settled = (
                    _pool_uniq_picks(refs, columns, count, seed)
                    if is_uniq
                    else _pool_distinct_picks(refs, columns, count, seed)
                )
                group_picks.update(settled)

    if spec.uniq:
        # Inside a pool, uniq="true" makes the members of THIS pool take different members of
        # the referenced one: drawn without replacement, one draw per pick.
        members = pool_mod.distinct_members(name, pool_name, table.count, mask, seed)
        for field_name in table.fields:
            column = table.columns.get(field_name, [])
            columns[f"{name}.{field_name}"] = [
                None if m < 0 else (column[m] if m < len(column) else "") for m in members
            ]
        return

    if group_picks is not None and name in group_picks:
        members = list(group_picks[name])
        for field_name in table.fields:
            column = table.columns.get(field_name, [])
            columns[f"{name}.{field_name}"] = [
                None if m < 0 else (column[m] if m < len(column) else "") for m in members
            ]
        return

    members = []
    for row in range(count):
        if not mask[row]:
            members.append(-1)
            continue
        eligible = _ref_candidates(
            expression, equality, buckets, pool_name, table, columns, count, row
        )
        members.append(_draw_member(seed, name, eligible, row, 0))

    for field_name in table.fields:
        column = table.columns.get(field_name, [])
        columns[f"{name}.{field_name}"] = [
            None if m < 0 else (column[m] if m < len(column) else "") for m in members
        ]


# ── columns ─────────────────────────────────────────────────────────────────────────────────


def _build_columns(
    config: Config,
    count: int,
    packs: DataPacks,
    now_millis: int,
    base_dir: Path | None,
    pool_tables: dict[str, pool_mod.PoolTable] | None = None,
    outer: tuple[dict[str, str | None], dict[str, int | None]] | None = None,
    lists: dict[str, Callable[[int], list[str]]] | None = None,
    row_pools: dict[str, row_pool_mod.RowPoolAccess] | None = None,
) -> dict[str, list[str | None]]:
    """Every column materialized.

    A value of ``None`` means "this row is outside the column's parent filter", which renders as
    empty rather than as a neighbour's value shifted up.

    ``outer`` is the ROW a per-row pool is built inside — one value each, the row's own, and the
    instant a date column kept. A member reads a name that is not one of its fields from there:
    the visit after the patient's own admission. The validator has made sure none of them is also
    a field (TDC320). ``lists`` and ``row_pools`` are filled for the caller: the list columns'
    elements, and the per-row pools an ``each`` walks.
    """
    lists = {} if lists is None else lists
    row_pools = {} if row_pools is None else row_pools
    # Before a single row exists: can the uniq groups cover `count` at all? The post-build check
    # asks the same question over the finished columns, which means reaching it costs the
    # allocation this refusal is meant to save.
    check_env_uniq_capacity(config, count)

    columns: dict[str, list[str | None]] = {}
    # A config-level group over pool references settles every one of its members at once,
    # the first time any of them is reached: a later member needs the picks of the ones
    # before it, and a pick is not a column to read back.
    pool_group_picks: dict[str, list[int]] = {}
    # The REAL value behind a date column's text, for the columns some offset measures from.
    #
    # A date cell holds a PRESENTATION: `02/03/2026` in an en locale, `03.02.2026` in a ru one,
    # `March 2` under format="MMMM D". Reading a date back out of that is guesswork at best and
    # impossible at worst — the last form has thrown the year away. So the column that produced
    # it keeps what it actually generated, and an offset measures from THAT. Only the columns
    # named by some `of=` are kept, so a config with no offset in it pays nothing.
    instants: dict[str, list[int | None]] = {}
    # An offset inside a `<case>` or an `if=` branch counts too.
    wants_instant = branch_derived.offset_sources(config.sequences)

    # The built-ins first. They are positional, consume no randomness, and are therefore
    # identical for a given count no matter what else the config does.
    columns["_count"] = [str(i + 1) for i in range(count)]
    columns["_first"] = ["true" if i == 0 else "false" for i in range(count)]
    columns["_last"] = ["true" if i == count - 1 else "false" for i in range(count)]
    columns["_total"] = [str(count)] * count
    if outer is not None:
        for name, value in outer[0].items():
            columns[name] = [value] * count
        for name, instant in outer[1].items():
            instants[name] = [instant] * count

    def _column_value_at(name: str, row: int) -> str | None:
        # Read lazily, so a nested <switch> sees the subject column whatever order the
        # registry filled up in — the validator has already checked it is declared first.
        column = columns.get(name)
        return None if column is None or row >= len(column) else column[row]

    run = _Run(
        config,
        packs,
        now_millis,
        base_dir,
        create(config.seed),
        layouts={},
        total=count,
        value_at=_column_value_at,
        has_column=lambda name: name in columns,
        instants_of=instants.get,
        http=http_column.HttpSession(config.seed, str(base_dir) if base_dir else "."),
        lists=lists,
    )

    # Pools first, and off a DERIVED seed. A pool must be invisible to every column it does not
    # feed: adding one to a config leaves the ids, the ages and the names exactly where they
    # were, so an old snapshot still matches.
    tables = (
        pool_tables
        if pool_tables is not None
        else build_pool_tables(config, packs, now_millis, base_dir)
    )

    # Env-level groups are settled the moment their last member exists, not after the whole
    # table: a column declared below a group reads its members, and has to read the values the
    # group leaves behind. Settled after the loop, a `<uniq>` rearranged B under a pool lookup
    # that had already picked by the old B, and a formula of a `<distinct>` member kept the value
    # the group then repaired. Members sit together inside their group's tag and a column reads
    # only what is declared above it, so "after the last member" is early enough for every
    # reader. Both draw from keyed streams, so settling earlier moves no other column.
    settle = _group_settler(config, columns, count, run)
    uniq_members = {name for group in config.env_uniq_groups for name in group}
    for index, spec in enumerate(config.sequences):
        settle(index)
        # A column that takes part in a uniq is dealt over the whole run — see `whole_run` on
        # the run for why uniq keeps that guarantee.
        spec_run = (
            replace(run, whole_run=True)
            if (spec.name in uniq_members or (spec.uniq and spec.is_compound))
            else run
        )
        # A per-row pool, built again for every row from the columns above it.
        if spec.row_pool is not None:
            _register_row_pool(
                spec,
                columns,
                instants,
                count,
                config,
                packs,
                now_millis,
                base_dir,
                tables,
                lists,
                row_pools,
            )
            continue
        mask = _parent_mask(spec, columns, count)
        # In row order, each numbered by its population index — for a child, its rank in the
        # parent's deck rather than its ordinal among the matching rows.
        rows, pops = per_row.ordered_rows(spec, mask, run.layouts)
        applicable = len(rows)

        # A reference to a <pool>: this row gets one member, and every field of that member is
        # published under `Ref.field`. Resolved HERE, in declaration order, so a later
        # `<switch on="Doc.city">` finds the field already registered.
        if spec.gen is not None and spec.gen.type == "pool":
            _pool_reference(
                spec,
                columns,
                mask,
                count,
                tables,
                config.seed,
                config,
                pool_group_picks,
                row_pools,
            )
            continue

        # A running total down a column. Resolved HERE, in declaration order, so it reads a
        # column that already exists — which is also why `of=` must name a sequence above it.
        if spec.gen is not None and spec.gen.type == "running":
            _running(spec, columns, count)
            continue

        # Arithmetic over the columns beside it. Resolved here for the same reason as the two
        # below: it reads columns that already exist, so every name in `expr=` has to be
        # declared above. Unlike them it needs only its OWN row, which is why it also streams.
        if spec.gen is not None and spec.gen.type == "formula":
            # `prev()` may look back one row only when the rows are computed in order,
            # which is what `mode="sequential"` promises and the streaming engines cannot.
            _formula(spec, columns, count, config.mode == "sequential", mask, lists)
            continue

        # A statistic over the whole run. Resolved here for the same reason and by the same
        # rule: it reads a column that already exists, so `of=` has to name a sequence above it.
        if spec.gen is not None and spec.gen.type == "stat":
            _stat(spec, columns, count)
            continue

        # A date measured from another date. Resolved here for the same reason: it reads a
        # column that already exists, so `of=` has to name a sequence above it.
        if date_offset_gen.is_offset(spec.gen):
            name = spec.name or ""
            source = columns.get(date_offset_gen.source_of(spec.gen.attrs))
            if source is not None:
                values, own = date_offset_gen.build(
                    name,
                    spec.gen.attrs,
                    source,
                    instants.get(date_offset_gen.source_of(spec.gen.attrs)),
                    count,
                    config.seed,
                    config.locale,
                    name in wants_instant,
                    columns,
                    None if spec.parent is None else mask,
                )
                # `parent=` blanks the rows its parent did not pick — AFTER the build, so a ranged
                # offset still draws on every row and the picked rows keep their dates.
                columns[name] = [v if mask[i] else None for i, v in enumerate(values)]
                if own is not None:
                    instants[name] = [t if mask[i] else None for i, t in enumerate(own)]
            continue

        if spec.is_composed:
            _composed(spec, columns, rows, pops, applicable, count, spec_run)
            continue

        if spec.is_compound:
            _compound(spec, columns, rows, pops, applicable, count, spec_run)
            continue
        if spec.is_mix:
            _mix_column(spec, columns, rows, pops, applicable, count, spec_run)
            continue
        if spec.is_switch:
            columns[spec.name or ""] = _switch_values(
                spec.switch_spec, count, spec_run, columns, spec.name or ""
            )
            continue
        if spec.is_computed:
            # Derived, not drawn: no PRNG at all. A check digit is a function of the values
            # already in the row, so it takes nothing from the stream and adding one shifts
            # nothing.
            name = spec.name or ""
            columns[name] = [
                compute_row(name, spec.compute, row, _row_lookup(columns, row))
                for row in range(count)
            ]
            continue
        if spec.is_conditional:
            # parent= only decides which rows take a branch at all; which rows a branch draws over
            # is `_conditional`'s question.
            columns[spec.name or ""] = _conditional(spec, count, spec_run, columns)
            continue

        assert spec.gen is not None
        if spec.gen.type == "template" and "${{" in spec.gen.attr("value"):
            # `common.vehicle.model.${{Brand}}` — the pack to draw from is decided by another
            # column, so the address is not known until the row is. Built here rather than in the
            # generator, because this is the only place the sibling columns exist.
            name = spec.name or ""
            produced = _dynamic_template(
                spec.gen, name, rows, lambda row: _row_lookup(columns, row), spec_run
            )
            columns[name] = _spread(rows, produced, count)
            continue

        # An http column's uniq is a check of the answers (engine/http_uniq.py) — there is
        # nothing here to draw without replacement.
        if spec.uniq and spec.gen.type not in ("increment", "decrement", "http"):
            # A single column cannot be both proportional and unique, so — unlike
            # the compound path, which only rearranges — uniq changes the draw:
            # without replacement, one PRNG draw per pick (sequence/uniq_simple.py).
            name = spec.name or ""
            produced = (
                []
                if applicable == 0
                else uniq_simple.build_unique_values(
                    name,
                    spec.gen,
                    applicable,
                    _own_stream(per_row.with_rows(spec_run, name, rows, pops), name),
                )
            )
            columns[spec.name or ""] = _spread(rows, produced, count)
            _list_items(spec, columns, lists)
            continue

        _plain_column(
            spec,
            columns,
            rows,
            pops,
            applicable,
            count,
            spec_run,
            instants,
            (spec.name or "") in wants_instant,
        )
        _list_items(spec, columns, lists)

    settle(len(config.sequences))
    return columns


def _list_items(
    spec: SequenceSpec,
    columns: dict[str, list[str | None]],
    lists: dict[str, Callable[[int], list[str]]],
) -> None:
    """A ``repeat=`` column's elements, beside its joined text.

    A list cell is stored as text joined with its separator, because that is what a line prints.
    The list functions of an expression — ``sum``, ``count``, ``at`` — want the elements, and used
    to get the text: ``sum(Prices)`` added up one string, ``count(Prices)`` was 1 whatever the row
    held, and ``at(Prices, 0)`` was refused outright. A column that knows it is a list now says
    so, and those functions read the elements; everything else still reads the text, as before.

    A per-row pool's fields carry their exact elements from the table itself. A ``repeat=`` column
    can only split its own text — an element holding its separator is two elements here, as it
    always was in a printed list.
    """
    spec_repeat = None if spec.gen is None else repeat_gen.parse(spec.gen.attrs)
    name = spec.name or ""
    if spec_repeat is None or name in lists:
        return
    if name not in columns:
        return
    separator = spec_repeat.separator
    # Read at call time: a `<uniq>` group settled later may put a new list in its place.
    lists[name] = lambda row: repeat_gen.split(columns[name][row] or "", separator)


def composes_own_value(items: list[Item]) -> bool:
    """Whether a composed body builds a value of its own.

    A body of nothing but named items — fields and constants — has none, and ``${{Name}}`` stays
    the literal marker that says you meant a field.
    """
    return any(
        item.constant_name is None and (item.gen is not None or item.text is not None)
        for item in items
    )


def _composed(
    spec: SequenceSpec,
    columns,
    rows: list[int],
    pops: list[int] | None,
    applicable: int,
    count: int,
    run: _Run,
) -> None:
    """The body in declaration order: unnamed items build the value, named ones are fields.

    One pass, because the order the gens draw in is part of the contract and taking the named ones
    first would shift every column after this sequence.
    """
    assert spec.items is not None
    composed = [""] * applicable
    produced: dict[str, list[str]] = {}

    # `uniq="true"` on a composed value. The value is a concatenation, so it is unique exactly
    # when the join is injective — true when ONE part is drawn and the rest are constants, since
    # appending a constant cannot make two different draws collide. Two drawn parts is the
    # variable-width trap and the validator refuses it (TDC220), so this stays None there.
    drawn_parts = [i for i in spec.items if i.gen is not None and i.field is None]
    uniq_part = drawn_parts[0] if spec.uniq and len(drawn_parts) == 1 else None

    # The stream names must be the ones the streaming engine gives the same body: a named field
    # is `Name.field`, an unnamed part is `Name#pN` counted among the unnamed ones only.
    # Numbering them any other way keys the same cell differently in the two engines.
    unnamed = 0

    for item in spec.items:
        if item.constant_name is not None:
            # A constant costs no draw at all — that is the whole reason it exists rather than a
            # one-value generator.
            produced[item.constant_name] = [item.text or ""] * applicable
            continue
        if item.text is not None:
            for i in range(applicable):
                composed[i] += item.text
            continue
        gen = item.field.gen if item.field is not None else item.gen
        assert gen is not None
        if item.field is not None:
            part_id = f"{spec.name}.{item.field.name}"
        else:
            part_id = f"{spec.name}#p{unnamed}"
            unnamed += 1
        part_run = per_row.with_rows(run, part_id, rows, pops)
        if applicable == 0:
            values: list[str] = []
        elif item is uniq_part:
            values = uniq_simple.build_unique_values(
                spec.name or "", gen, applicable, _own_stream(part_run, spec.name or "")
            )
        else:
            values = _column_values(gen, applicable, part_run)
        if item.field is not None:
            produced[item.field.name] = values
            continue
        for i in range(applicable):
            composed[i] += values[i]

    if applicable > 0 and spec.distinct_groups is not None:
        # The groups name FIELDS, and a composed body carries its fields in `items` — so the
        # constraint is checked against a spec that spells them out.
        fields = [item.field for item in spec.items if item.field is not None]
        _enforce_distinct(replace(spec, fields=fields), produced, applicable, run, rows)
    per_row.forget_field_layouts(spec, produced.keys(), run.layouts)

    if composes_own_value(spec.items):
        columns[spec.name] = _spread(rows, composed, count)
    for field_name, values in produced.items():
        columns[f"{spec.name}.{field_name}"] = _spread(rows, values, count)


def _compound(
    spec: SequenceSpec,
    columns,
    rows: list[int],
    pops: list[int] | None,
    applicable: int,
    count: int,
    run: _Run,
) -> None:
    """Every field shares the parent mask and draws from the shared stream in declaration order.

    That is what keeps a compound coherent: the city and the postcode of one generated address
    belong to the same row, not to two independent ones.
    """
    assert spec.fields is not None
    produced: dict[str, list[str]] = {}
    for f in spec.fields:
        field_run = per_row.with_rows(run, f"{spec.name}.{f.name}", rows, pops)
        produced[f.name] = [] if applicable == 0 else _column_values(f.gen, applicable, field_run)

    if applicable > 0 and spec.distinct_groups is not None:
        _enforce_distinct(spec, produced, applicable, run, rows)
    if applicable > 0 and spec.uniq:
        _enforce_uniq(spec, produced, applicable, run)
    per_row.forget_field_layouts(spec, produced.keys(), run.layouts)

    for f in spec.fields:
        columns[f"{spec.name}.{f.name}"] = _spread(rows, produced[f.name], count)


def _mix_column(
    spec: SequenceSpec,
    columns,
    rows: list[int],
    pops: list[int] | None,
    applicable: int,
    count: int,
    run: _Run,
) -> None:
    assert spec.mix is not None
    flags = [False] * applicable
    # The '#switch' suffix is a stable historical PRNG key — the streaming engine uses it
    # verbatim so a <mix> keeps the values of the <switch> it replaced. Both must spell it the
    # same way.
    mix_run = per_row.with_rows(run, f"{spec.name}#switch", rows, pops)
    produced = [] if applicable == 0 else _mix_values(spec.mix, applicable, mix_run, flags)
    columns[spec.name or ""] = _spread(rows, produced, count)

    flag_name = spec.mix.flag
    if flag_name and flag_name.strip():
        # The ground-truth companion: which rows took a case declared anomalous. It shares the
        # parent mask, so the label is absent exactly where the value is.
        columns[flag_name] = _spread(rows, [str(on).lower() for on in flags], count)


def _repeat_values(
    gen: Gen,
    repeat: repeat_gen.Spec,
    count: int,
    run: _Run,
    repeat_flags: list[str] | None = None,
) -> list[str]:
    """A repeating generator's cells — a LIST per row — wherever the generator is written.

    A ``<gen>`` inside a ``<switch>`` or ``<mix>`` branch repeats exactly as one at the top of a
    sequence. Only the sequence level used to reach this, so a branch's ``repeat="1..3"`` came
    out as one value a row on this engine — and on this engine alone, since the streaming ones
    and the reference build the branch with the same code as any other column.
    """
    # order="sequential" with a fixed repeat: the row's values are decided by its position, so
    # none of the deal below applies — there is nothing to deal.
    walked = _walked_repeat_values(gen, repeat, count, run, repeat_flags)
    if walked is not None:
        return walked
    # A listed column deals every element of every row from one deck and reads the slots the
    # length deck gave the row; anything drawn takes one sub-stream per element. Which of the two
    # is the streaming engine's own split. A build with no column of its own is keyed by a draw.
    seed, stream_id = per_row.layout_draws(run, count, run.prng)
    listed = per_row.listed_values(gen, run)
    if listed is not None:
        values, weights = listed
        return repeat_keyed.build_layout(
            repeat,
            values,
            weights,
            count,
            run,
            seed,
            stream_id,
            _element_modifier(gen, repeat, seed, stream_id),
            repeat_keyed.element_flag(gen, repeat, seed, stream_id)
            if repeat_flags is not None
            else None,
            repeat_flags,
        )
    return repeat_keyed.build_draws(
        repeat,
        count,
        run,
        seed,
        stream_id,
        _one_value,
        repeat_flags,
        gen=gen,
    )


def _walked_repeat_values(
    gen: Gen,
    repeat: repeat_gen.Spec,
    count: int,
    run: _Run,
    repeat_flags: list[str] | None,
) -> list[str] | None:
    """A fixed ``repeat="N"`` riding ``order="sequential"``, or ``None`` when this is not that
    column.

    Each element takes ``missing=``, ``anomaly=`` and the formatting layer on its own and is
    labelled on its own, off the same ``#miss``/``#anom`` draws the streaming engines read. The
    walk used to be returned joined and untouched: every modifier was ignored here, while the
    streaming engines blanked or re-cased the whole cell and never spiked it.
    """
    elements_at = walked_elements(gen, repeat, run.base_dir, run.packs.data_roots)
    if elements_at is None:
        return None
    probe = _element_modifier(gen, repeat, "", "")
    wants_flag = (
        repeat_flags is not None and repeat_keyed.element_flag(gen, repeat, "", "") is not None
    )
    # Nothing to apply: no draw is taken, so a walk without modifiers is exactly what it was.
    if probe is None and not wants_flag:
        return [
            repeat_gen.join(elements_at(per_row.pop_index(run, i)), repeat) for i in range(count)
        ]
    seed, stream_id = per_row.layout_draws(run, count, run.prng)
    modify = _element_modifier(gen, repeat, seed, stream_id)
    flag = (
        repeat_keyed.element_flag(gen, repeat, seed, stream_id)
        if repeat_flags is not None
        else None
    )
    out: list[str] = []
    for i in range(count):
        row = per_row.absolute_row(run, i)
        raws = elements_at(per_row.pop_index(run, i))
        parts = raws if modify is None else [modify(row, raw, k) for k, raw in enumerate(raws)]
        out.append(repeat_gen.join(parts, repeat))
        # Decided off the RAW elements, as a listed repeat decides its own.
        if repeat_flags is not None and flag is not None:
            repeat_flags.append(
                repeat.separator.join(str(flag(row, raw, k)).lower() for k, raw in enumerate(raws))
            )
    return out


def _one_value(gen: Gen, run: _Run, flags: list[bool]) -> str:
    """One finished value of ``gen`` for the one-row build ``run`` — what the reference's
    ``buildGenValues(gen, 1, …)`` answers, its modifiers applied with the row's own stream."""
    built = _column_values(gen, 1, run, flags)
    return built[0] if built else ""


def _plain_column(
    spec: SequenceSpec,
    columns,
    rows: list[int],
    pops: list[int] | None,
    applicable: int,
    count: int,
    run: _Run,
    instants: dict[str, list[int | None]] | None = None,
    keep_instants: bool = False,
) -> None:
    assert spec.gen is not None
    anomaly_flags = [False] * applicable
    # A column some `<gen type="date" of="…">` measures from keeps the instant it generated
    # beside the text it renders. Nothing else asks, so nothing else allocates.
    instants_out: list[int | None] | None = (
        [] if keep_instants and instants is not None and spec.gen.type == "date" else None
    )
    repeat = repeat_gen.parse(spec.gen.attrs)
    run = per_row.with_rows(run, spec.name or "", rows, pops)

    flag_name = spec.gen.attrs.get("anomaly_flag")
    repeat_flags: list[str] | None = (
        [] if repeat is not None and flag_name and flag_name.strip() else None
    )

    if applicable == 0:
        produced: list[str] = []
    elif repeat is not None:
        produced = _repeat_values(spec.gen, repeat, applicable, run, repeat_flags)
    else:
        produced = _column_values(spec.gen, applicable, run, anomaly_flags, instants_out)

    columns[spec.name or ""] = _spread(rows, produced, count)
    # Attach the instants only if the build actually filled them for every row. A sink that was
    # asked for and left empty is NOT "this column has no date on any row" — it is "this build
    # never wrote one", and the two answers are opposite. Refusing to attach gives the text
    # reading, which either works or names the problem out loud.
    if instants_out is not None and instants is not None and len(instants_out) == applicable:
        # Laid over the real rows exactly as the values are: a filtered column builds compacted
        # and is spread afterwards, so the two must be spread the same way or an offset would
        # measure row 3 from row 1's date.
        spread: list[int | None] = [None] * count
        for i, row in enumerate(rows):
            spread[row] = instants_out[i] if i < len(instants_out) else None
        instants[spec.name or ""] = spread

    if flag_name and flag_name.strip():
        # Which rows the run chose to spike. It shares the parent mask, so the label is absent on
        # exactly the rows the value is absent from — a detector trained on this cannot learn
        # from a label the data never had. With `repeat` the label is a LIST parallel to the
        # values, saying which element spiked rather than merely that one did.
        labels = (
            repeat_flags if repeat_flags is not None else [str(on).lower() for on in anomaly_flags]
        )
        columns[flag_name] = _spread(rows, labels, count)


def _element_modifier(gen: Gen, spec, seed: str, stream_id: str):
    """``anomaly=``, ``missing=`` and the formatting layer for ONE element of a repeating
    listed column.

    The two probability draws come off the row's ``#anom`` and ``#miss`` streams with a budget
    of the row's maximum length, so element k always gets the same uniform however long its
    row turned out to be.
    """
    anomaly = imperfections.parse_anomaly(gen.attrs)
    missing = imperfections.parse_missing(gen.attrs)
    mask_attr = gen.attrs.get("mask")
    case_name = gen.attrs.get("case")
    has_anomaly = anomaly is not None and anomaly.probability > 0
    has_missing = missing is not None and missing.probability > 0
    has_format = mask_attr is not None or (case_name is not None and is_case_transform(case_name))
    if not has_anomaly and not has_missing and not has_format:
        return None

    anom_at = (
        repeat_keyed.element_uniforms(seed, stream_id, "#anom", spec.max) if has_anomaly else None
    )
    miss_at = (
        repeat_keyed.element_uniforms(seed, stream_id, "#miss", spec.max) if has_missing else None
    )

    def modify(row: int, value: str, k: int) -> str:
        out = value
        if anomaly is not None and anom_at is not None and anom_at(row, k) < anomaly.probability:
            out = imperfections.spike(out, anomaly.factor)
        if missing is not None and miss_at is not None and miss_at(row, k) < missing.probability:
            out = missing.token
        if mask_attr is not None:
            out = apply_mask(mask_attr, out)
        if case_name is not None and is_case_transform(case_name):
            out = apply_case(case_name, out)
        return out

    return modify


def _parent_mask(spec: SequenceSpec, columns, count: int) -> list[bool]:
    """Which rows a column applies to."""
    if spec.parent is None:
        return [True] * count
    dot = spec.parent.find(".")
    parent_name = spec.parent if dot < 0 else spec.parent[:dot]
    parent_value = None if dot < 0 else spec.parent[dot + 1 :]

    parent = columns.get(parent_name)
    if parent is None:
        raise EngineError(
            f'sequence "{spec.name}" references unknown parent "{parent_name}". '
            "Parent sequences must be declared before their children."
        )
    if parent_value is None:
        return [parent[i] is not None for i in range(count)]
    return [parent[i] == parent_value for i in range(count)]


def _own_stream(run: _Run, column: str) -> _Run:
    """The run with the stream a WHOLE-COLUMN draw takes — ``uniq="true"`` without replacement.

    Its own, named after the column. It used to be the stream this engine threads through the
    whole config, so a ranged date offset declared above moved every value of it.
    """
    return replace(run, prng=create(f"{run.config.seed}|{column}|uniq"))


def _dynamic_template(
    gen: Gen,
    column: str,
    rows: list[int],
    lookup_at: Callable[[int], Callable[[str], str | None]],
    run: _Run,
) -> list[str]:
    """A template whose address names another column.

    The row decides where its value comes from: a car's model list depends on its make, a
    region's cities on its country. That is the difference between data that is merely plausible
    per column and data that holds together across a record.

    One row at a time, necessarily — the address changes with it — and only on the rows the parent
    selected, so a filtered-out row draws nothing rather than drawing from whatever address an
    empty interpolation happens to produce. ``lookup_at`` is one row's view of the columns.

    Each row draws from ``seed|column|row``, like every other drawn column: a row's value does not
    depend on how many draws the columns above it made, and the streaming engines build row ``i``
    alone with this same call.
    """
    template = gen.attr("value")
    locale = gen.attrs.get("local") or run.config.locale

    out: list[str] = []
    for row in rows:
        prng = seekable.generator(run.config.seed, column, row)
        address = interpolate.apply(template, run.config.inject, lookup_at(row))
        weighted = _dynamic_weighted_values(address, locale, run)
        if weighted is not None:
            out.append(_weighted_pick(prng, *weighted))
            continue
        # A PLAIN list is one uniform pick off the row's stream. Through the generic build it
        # would be a deck dealt once — a different draw from the one every other engine makes.
        plain = _dynamic_plain_values(address, locale, run)
        if plain is not None:
            out.append(plain[math.floor(prng.next() * len(plain))])
            continue
        resolved = Gen("template", {**gen.attrs, "value": address, "local": locale})
        built = _generate(resolved, 1, replace(run, prng=prng, per_row=True))
        out.append(built[0] if built else "")
    return out


def _dynamic_plain_values(address: str, locale: str, run: _Run) -> list[str] | None:
    """The values of a PLAIN list pack — no weights, no generator — or ``None``."""
    try:
        if not run.packs.exists(address, locale):
            return None
        entry = run.packs.load(address, locale)
    except (ValueError, OSError):
        return None
    if entry.is_generator or entry.weighted or not entry.values:
        return None
    return entry.values


def _dynamic_weighted_values(
    address: str, locale: str, run: _Run
) -> tuple[list[str], list[float]] | None:
    """The values and shares of a WEIGHTED list pack, or ``None`` when this is not one.

    A weighted pack keeps its weights behind an interpolated address. The address is not known
    until the row is, so there is no column to lay an exact quota over — but the shares are
    still the shares, and a per-row draw can honour them. Sent through the generic build at a
    count of ONE it went the other way entirely: the exact layout planned a single slot and gave
    it to the heaviest value, so `person.${{Sex}}.firstName` was `Mary` and `James` on every
    row, on 389 shipped packs that declare `weighted: true`, while the SAME file read by a fixed
    address was exact to the row.
    """
    try:
        if not run.packs.exists(address, locale):
            return None
        entry = run.packs.load(address, locale)
    except (ValueError, OSError):
        return None
    if entry.is_generator or not entry.weighted or not entry.percents:
        return None
    return list(entry.values), list(entry.percents)


def _weighted_pick(prng, values: list[str], percents: list[float]) -> str:
    """One value from a weighted list, on ONE draw.

    A running subtraction rather than a cumulative table: the same arithmetic in the same order
    in all five implementations, so one seed gives one row everywhere. Shares that sum to zero
    fall back to a uniform pick rather than to the last value.
    """
    total = 0.0
    for p in percents:
        total += p
    if not total > 0:
        return values[int(prng.next() * len(values))] if values else ""
    r = prng.next() * total
    for i, value in enumerate(values):
        r -= percents[i]
        if r < 0:
            return value
    return values[-1] if values else ""


def _spread(rows: list[int], produced: list[str], count: int) -> list[str | None]:
    """Dense produced values laid back over the full row range, filtered rows left absent.

    Placed by the ROW LIST rather than by walking a mask, because a child does not build its
    rows in row order: its position inside the parent's subset is its RANK in the parent's
    exact layout. See ``per_row.ordered_rows``.
    """
    values: list[str | None] = [None] * count
    for i, row in enumerate(rows):
        values[row] = produced[i] if i < len(produced) else None
    return values


# ── the passes that run over a finished column ──────────────────────────────────────────────


def missing_row_eligible(
    when: str | None,
    has: Callable[[str], bool] | None,
    value_at: Callable[[str, int], str | None] | None,
    row: int,
    value: str,
) -> bool:
    """Is this row eligible to go missing? ``True`` for every row when there is no condition.

    The scope is deliberately the one ``if=`` gets, plus a single reserved name: ``_value`` is
    what this generator produced for the row, which is what MNAR means. Everything else
    resolves through the caller's column reader — the in-memory engine's finished columns, the
    streaming engine's lazy registry — so a condition reaches another column exactly as far as
    the rest of the language does, and no further.

    Shared with the streaming engine rather than written twice: a condition answered one way in
    one engine and another way in the next is the silent wrong file this project exists to
    prevent.
    """
    if when is None:
        return True
    return as_condition(
        when,
        lambda name: name == imperfections.MISSING_VALUE_NAME or (has is not None and has(name)),
        lambda name: (
            value
            if name == imperfections.MISSING_VALUE_NAME
            else ((value_at(name, row) if value_at is not None else None) or "")
        ),
    )


def _finish(
    values: list[str],
    attrs: dict[str, str],
    prng: Sfc32,
    anomaly_flags: list[bool],
    run: _Run | None = None,
    gen_type: str | None = None,
    instants_out: list[int | None] | None = None,
    reader: _Run | None = None,
) -> list[str]:
    """Outliers, then blanks, then formatting — and the order is the contract.

    Spiking after blanking would multiply an empty string, and formatting before either would
    format a value that is about to be replaced.

    A column built whole — an inline type, a pack, a file, a body's share, a number's length
    groups — keys its two modifier draws here, on the same `#anom` and `#miss` streams the
    streaming engines use (see `per_row.keys_modifier_draws`). A one-row build got its PRNG from
    a seekable generator already and keeps drawing off it in order.
    """
    out = list(values)

    keyed_whole = run is not None and per_row.keys_modifier_draws(gen_type, run)
    key_pair = per_row.keyed(run) if keyed_whole else None

    def draw_on(purpose: str):
        if key_pair is None:
            return lambda _i: prng.next()
        seed, stream_id = key_pair
        return lambda i: seekable.uniforms(
            seed, f"{stream_id}{purpose}", per_row.absolute_row(run, i), 1
        )[0]

    anomaly = imperfections.parse_anomaly(attrs)
    if anomaly is not None:
        imperfections.apply_anomaly(out, anomaly, draw_on("#anom"), anomaly_flags)
    missing = imperfections.parse_missing(attrs)
    if missing is not None:
        before = list(out)
        # `missing_when` decides which rows are eligible — the one attribute separating MCAR
        # from MAR and MNAR. The scope is deliberately the one `if=` gets, plus a single
        # reserved name: `_value` is what this generator produced for the row, which is what
        # MNAR means. Everything else resolves through `run.value_at`, the reader a `<switch>`
        # inside a `<case>` already uses and the streaming engine supplies over its own lazy
        # columns — so this reaches another column exactly as far as the rest of the language
        # does, and no further.
        # `run` is absent on the paths that finish a value with no row context of their own —
        # a repeat element, a redraw, a pack body. `_value` still answers there, so MNAR works;
        # a condition naming another COLUMN has nothing to read and is false, which is the same
        # answer `if=` gives when the column it names holds nothing on this row.
        eligible = None
        if missing.when is not None:
            when = missing.when

            def eligible(i: int, value: str, _when: str = when) -> bool:
                # `reader` and `run` are two different questions. Passing `run` on the per-row
                # path would switch on the keyed-inline anomaly draw, which the outer loop has
                # already keyed — so that argument stays None there on purpose. The column
                # reader has nothing to do with keying, and a MAR condition needs it on both
                # paths, so it travels separately.
                ctx = reader if reader is not None else run
                read = ctx.value_at if ctx is not None else None
                row_at = per_row.absolute_row(ctx, i) if ctx is not None else i
                return missing_row_eligible(
                    _when,
                    None if read is None else (lambda name: read(name, row_at) is not None),
                    read,
                    row_at,
                    value,
                )

        imperfections.apply_missing(out, missing, draw_on("#miss"), eligible)
        # A cell `missing=` blanked no longer shows the date it was built from, so the instant
        # behind it goes too — otherwise a column measuring from this one would produce a date on
        # a row whose source says nothing. `mask=`/`case=` below change only the SPELLING, which
        # is exactly what the instant outlives.
        if instants_out is not None:
            for i in range(min(len(out), len(instants_out))):
                if out[i] != before[i]:
                    instants_out[i] = None
        # And the ground-truth flag goes with it, for the same reason. `anomaly_flag` is sold as
        # the label an outlier detector is scored against, and the anomalies page promises the flag
        # and the spike "can never disagree" — but a blanked cell HAS no spike to agree with.
        if anomaly_flags is not None:
            for i in range(min(len(out), len(anomaly_flags))):
                if out[i] != before[i]:
                    anomaly_flags[i] = False

    mask = attrs.get("mask")
    if mask is not None:
        out = [apply_mask(mask, v) for v in out]
    case_name = attrs.get("case")
    if case_name is not None and is_case_transform(case_name):
        out = [apply_case(case_name, v) for v in out]
    return out


# ── mix, switch, conditional ────────────────────────────────────────────────────────────────


def _mix_values(mix, count: int, run: _Run, flags: list[bool] | None) -> list[str]:
    """A mix: the case dealt from a deck keyed by the column, then that case's body assembled.

    The mirror of the streaming engine's, and deliberately so — both halves are keyed by
    ``(seed, stream_id)``, so the two engines put the same case on the same row and draw the
    same body for it.

    The thing to keep straight is which index is which. A row has two numbers here: its
    POPULATION index in the mix's domain — the row itself for a mix over the whole run, its rank
    in a parent's deck under a filter — which is what the mix's own deck is dealt by; and its
    ROW, the absolute index a per-row draw keys on. A case's body sees a domain of its own, where
    each row's population index is its rank among the rows dealt that case — exactly what the
    streaming engine hands it — and the rows stay in row order.

    Grouping the rows by case BEFORE generating is what makes a nested mix mean what it says.
    The inner percentages then apply to the subset the outer case selected, so "20% of the
    readings are faulty, and half of those are out of range" comes out as ten per cent of
    everything rather than as two independent coin flips.
    """
    if count == 0:
        return []
    cases = mix.cases
    if not cases:
        if flags is not None:
            for i in range(count):
                flags[i] = False
        return [""] * count

    # Named and seeded, this mix is dealt exactly as the streaming engine deals it. Without a
    # name of its own — an inline mix inside a pack generator body — or building one row, the
    # deck is keyed by a draw and the cases are built the way a nameless body is.
    seed, stream_id = per_row.layout_draws(run, count, run.prng)
    pops = [per_row.pop_index(run, i) for i in range(count)]
    dealt = _deal_cases(mix, pops, (seed, stream_id), run, flags)
    out = [""] * count
    keyed = stream_id == run.stream_id
    for c, case in enumerate(cases):
        positions, ranks = dealt[c]
        if not positions:
            continue
        if keyed:
            rows = [per_row.absolute_row(run, p) for p in positions]
            case_run = per_row.with_rows(run, f"{stream_id}#c{c}", rows, ranks)
        else:
            case_run = run
        values = _case_values(case, len(positions), case_run)
        for local, position in enumerate(positions):
            out[position] = values[local]
    return out


def _deal_cases(
    mix, pops: list[int], draws: tuple[str, str], run: _Run, flags: list[bool] | None
) -> list[tuple[list[int], list[int]]]:
    """Deal each position of a domain a case.

    Returns, per case, the positions it was dealt and the rank each holds among them — its
    population index inside the case. Inside a uniq the deck is whole-run over the domain (see
    ``per_row.layout_deal``).
    """
    cases = mix.cases
    dealt_deck, at = per_row.layout_deal(
        replace(run, pops=pops),
        len(pops),
        deck.percent_weights(mix.percent, len(cases)),
        draws,
    )
    dealt: list[tuple[list[int], list[int]]] = [([], []) for _ in cases]
    for i in range(len(pops)):
        v, r = deck.rank_at(dealt_deck, at(i))
        dealt[v][0].append(i)
        dealt[v][1].append(r)
        # The label reads the same deal the value did, so the two cannot disagree on a row —
        # that is the point of a ground-truth column.
        if flags is not None:
            flags[i] = cases[v].anomaly
    return dealt


def _case_values(case, count: int, run: _Run) -> list[str]:
    """A case body: its pieces concatenated, each built for the rows that chose this case.

    Parts are numbered among ALL of them, literals included — the streaming engine numbers
    them off the same list, and a different count here would key the same part under a
    different name.
    """
    out = [""] * count
    for p, part in enumerate(case.parts):
        part_run = run if run.stream_id is None else replace(run, stream_id=f"{run.stream_id}#p{p}")
        if part.text is not None:
            values = _case_data_values(part.text, count, run)
        elif part.gen is not None:
            values = _column_values(part.gen, count, part_run)
        elif part.mix is not None:
            values = _mix_values(part.mix, count, part_run, None)
        else:
            values = _nested_switch_values(part.switch, count, part_run)
        out = [out[i] + values[i] for i in range(count)]
    return out


def case_data_reader(text: str, run: _Run) -> Callable[[int], str] | None:
    """A ``<data>`` written inside a ``<case>``, as a reader of ONE row.

    ``${{Name}}`` here reads the row the case is being built for — the same seam a nested
    ``<switch>`` finds its subject through. That is the difference between it and a
    ``<gen type="template">`` beside it: the generator draws a NEW value, while a reference
    keeps the record coherent with what the row already holds.

    ``None`` back means the text holds no reference and is the literal it has always been.
    """
    inject = run.config.inject or interpolate.DEFAULT_INJECT
    if not any(not isinstance(seg, str) for seg in interpolate.compile_template(text, inject)):
        return None

    def read(row: int) -> str:
        def lookup(name: str) -> str | None:
            if run.has_column is None or not run.has_column(name):
                return None
            return (run.value_at(name, row) if run.value_at else None) or ""

        return interpolate.apply(text, inject, lookup)

    return read


def _case_data_values(text: str, count: int, run: _Run) -> list[str]:
    read = case_data_reader(text, run)
    if read is None:
        return [text] * count
    return [read(per_row.absolute_row(run, i)) for i in range(count)]


def _nested_switch_values(spec, count: int, run: _Run) -> list[str]:
    """A ``<switch>`` written inside a ``<case>`` — the nested form.

    It looks its subject up over THE ROWS OF THE BRANCH IT SITS IN. ``run`` already carries
    those rows and this part's stream name, so position ``i`` here is the same cell the
    streaming engine resolves at ``absolute_row(run, i)``.

    A branch of a nested switch is never RANKED: its rows are an intersection of two
    partitions — the enclosing branch's and the inner subject's — and the streaming engines
    cannot number an intersection one row at a time. So a branch that declares a share is
    refused there, the router sends the config here, and the quota goes over the branch's own
    rows. A branch that declares none is built over the enclosing branch's rows, which is what
    the streaming engines do, so the two agree row for row.
    """
    stream_id = run.stream_id or ""
    entry_positions: list[list[int]] = [[] for _ in spec.entries]
    fallback_positions: list[int] = []
    for i in range(count):
        key = run.value_at(spec.on, per_row.absolute_row(run, i)) if run.value_at else None
        key = "" if key is None else key
        for e, entry in enumerate(spec.entries):
            if key in entry.keys:
                entry_positions[e].append(i)
                break
        else:
            fallback_positions.append(i)

    out = [""] * count

    def place(positions: list[int], case, part_id: str) -> None:
        if not positions:
            return
        if not _case_carries_share(case):
            kept = branch_derived.keeping_only(
                replace(run, stream_id=part_id), (per_row.absolute_row(run, i) for i in positions)
            )
            whole = _case_values(case, count, kept)
            for i in positions:
                out[i] = whole[i]
            return
        rows = [per_row.absolute_row(run, i) for i in positions]
        values = _case_values(case, len(positions), per_row.with_rows(run, part_id, rows))
        for local, position in enumerate(positions):
            out[position] = values[local]

    for e, entry in enumerate(spec.entries):
        place(entry_positions[e], entry.value, f"{stream_id}#sw{e}")
    if spec.fallback is not None:
        place(fallback_positions, spec.fallback, f"{stream_id}#swdef")
    return out


def _switch_values(spec, count: int, run: _Run, columns, name: str) -> list[str | None]:
    """A switch: the subject's value looked up in the table.

    Built over EVERY row rather than only the matching ones, because a case may hold a generator
    and its draws are part of the stream whether or not that key came up. A row with no match and
    no default is empty — which is a value, not a failure: a country with no currency listed
    simply has none here.
    """
    # Group the rows by branch BEFORE generating, exactly as `_mix_values` does — that is what
    # makes a percentage inside a branch mean what it says. Every entry used to be built over the
    # WHOLE run and the values that landed on rows belonging to another branch were dropped, so a
    # `<mix percent="20,80">` inside `<case is="Male">` apportioned its 20% across all the rows
    # rather than across the men. Measured over 100 runs of 10 rows split 5/5: 0, 1 or 2
    # survivors, and 23 runs with none, where the config plainly asked for one man in five.
    subject = columns.get(spec.on)
    entry_positions: list[list[int]] = [[] for _ in spec.entries]
    fallback_positions: list[int] = []
    for i in range(count):
        key = "" if subject is None or subject[i] is None else subject[i]
        for e, entry in enumerate(spec.entries):
            if key in entry.keys:
                entry_positions[e].append(i)
                break
        else:
            fallback_positions.append(i)

    out: list[str | None] = [None] * count

    def place(positions: list[int], case, stream_id: str, keys: list[str] | None) -> None:
        # A branch no row chose draws nothing: a quota over zero rows is not a quota.
        if not positions:
            return
        rows = [per_row.absolute_row(run, p) for p in positions]
        ranks = None if keys is None else _branch_ranks(spec.on, keys, rows, run.layouts)
        if ranks is None:
            if not _case_carries_share(case):
                # The streaming engines cannot number the rows of a multi-key branch or of
                # <default>, so they build those over the whole run and read the row they
                # want. This engine has to do the same or the two would answer differently on
                # a config neither of them refuses.
                # A formula or a date offset in it computes only the rows picked (`kept_rows`).
                kept = branch_derived.keeping_only(replace(run, stream_id=stream_id), rows)
                whole = _case_values(case, count, kept)
                for position in positions:
                    out[position] = whole[position]
                return
            # It declares a share, so the streaming engines refuse it and the router sends the
            # whole config here: no other engine will ever produce this column, and it is free
            # to be exact. The deck is dealt over the branch's OWN rows, numbered in row order —
            # an order a longer run only extends.
            values = _case_values(case, len(positions), per_row.with_rows(run, stream_id, rows))
            for local, position in enumerate(positions):
                out[position] = values[local]
            return
        values = _case_values(case, len(positions), per_row.with_rows(run, stream_id, rows, ranks))
        for local, position in enumerate(positions):
            out[position] = values[local]

    for e, entry in enumerate(spec.entries):
        place(entry_positions[e], entry.value, f"{name}#sw{e}", list(entry.keys))
    if spec.fallback is not None:
        place(fallback_positions, spec.fallback, f"{name}#swdef", None)
    return out


def _case_carries_share(case) -> bool:
    """A share this engine deals over the branch's own rows: a percentage, or a weighted choice in
    an advanced_regex. The streaming engines refuse the latter wherever it stands, so only this
    engine needs to know about it."""
    return _case_carries_percent(case) or any(
        part.gen is not None and if_key.gen_has_weighted_choice(part.gen) for part in case.parts
    )


def _case_carries_percent(case) -> bool:
    """Does this ``<case>`` body declare a share that the denominator has to be right for?"""
    return any(
        (part.mix is not None and (part.mix.percent or "").strip() != "")
        or (part.gen is not None and part.gen.attr("percent").strip() != "")
        for part in case.parts
    )


def _branch_ranks(on: str, keys: list[str], rows: list[int], layouts) -> list[int] | None:
    """The population index of each of a switch branch's rows, as the STREAMING engine numbers
    them, or ``None`` when it cannot number them at all.

    A branch keyed ``Male`` of ``<switch on="Gender">`` is the same subset as
    ``parent="Gender.Male"``, and both engines must deal a deck over it the same way: by each
    row's rank in the subject's deck, which is what ``ordered_rows`` computes for a child and what
    the streaming engine's ``child_rank_at`` hands out.

    ``None`` for a multi-key entry (``US|CA|MX``): its rows are a union of subsets, and ranks
    across a union do not compose from the per-value ranks.
    """
    if len(keys) != 1 or layouts is None:
        return None
    plan = layouts.get(on)
    if plan is None or keys[0] not in plan.values:
        return None
    return per_row.subset_ranks(rows, plan)


def _conditional(spec: SequenceSpec, count: int, run: _Run, columns) -> list[str | None]:
    """The first branch whose condition holds wins.

    Each row is given to a branch first; then each branch is built — over the rows it took when it
    is keyed on one value or carries a share, over every row otherwise. A branch built over every
    row is built in full even though only the rows it won keep a value: the draws it takes are part
    of the stream, so generating only the winning rows would make the run depend on which branch
    happened to win, and two engines would stop agreeing.
    """
    assert spec.branches is not None
    if count == 0:
        return []

    # Each branch draws under its OWN stream — ``Name#if0``, ``Name#if1`` — the ids the
    # streaming engine gives them. They used to take the run's shared PRNG, which made a
    # branch's values depend on how many draws the columns before it had made: the same
    # config and seed then produced different data here than when streaming.
    #
    # Which branch takes each row is decided by the conditions alone, so it is settled BEFORE any
    # branch is built: a formula or a date offset in a branch then computes only the rows it won
    # (see `kept_rows`), while every other branch is still built over the whole run.
    #
    # `parent=` is one more question about the row, asked before the branches: a row outside the
    # parent's rows takes no branch, so its value, flags and constant fields stay empty, as every
    # child's do. Each branch still draws over the whole run, so a row inside keeps the value it
    # has without a parent.
    keep = _parent_mask(spec, columns, count) if spec.parent else None
    winners: list[int | None] = []
    won: list[list[int]] = [[] for _ in spec.branches]
    for i in range(count):
        winner = None
        if keep is None or keep[i]:
            for b, branch in enumerate(spec.branches):
                if branch.if_expr is None or _condition(branch.if_expr, columns, i, run.lists):
                    winner = b
                    break
        winners.append(winner)
        if winner is not None:
            won[winner].append(i)

    # A branch is dealt over the rows it takes — numbered by their rank in the subject's deck
    # when it is keyed on one value, which is how the streaming engine numbers them, or in row
    # order when it carries a share no streaming engine can number (the router sends those
    # configs here). Any other branch still draws over the whole run, where the streaming engine
    # puts it (#74).
    def values_of(name: str) -> list[str] | None:
        plan = None if run.layouts is None else run.layouts.get(name)
        return None if plan is None else plan.values

    def subset_of(b: int, gen: Gen, rows: list[int]) -> tuple[list[int] | None] | None:
        """``(pops,)`` when branch ``b`` is built over its own rows; ``None`` otherwise."""
        if branch_derived.is_row_local_derived(gen):
            return None
        key = (
            None
            if keep is not None
            else if_key.if_branch_key(spec.branches, b, values_of, lambda name: name in columns)
        )
        plan = None if key is None or run.layouts is None else run.layouts.get(key.on)
        pops = None if plan is None else per_row.subset_ranks(rows, plan)
        if pops is not None:
            return (pops,)
        return (None,) if if_key.gen_carries_share(gen) else None

    built: list[list[str]] = []
    flag_names: list[str | None] = []
    flags: list[list[bool]] = []
    for b, branch in enumerate(spec.branches):
        spiked = [False] * count
        stream_id = f"{spec.name}#if{b}"
        branch_run = replace(run, stream_id=stream_id, rows=None)
        rows = won[b]
        subset = subset_of(b, branch.gen, rows)
        if subset is not None:
            values = [""] * count
            if rows:
                spiked_at = [False] * len(rows)
                produced = _column_values(
                    branch.gen,
                    len(rows),
                    per_row.with_rows(branch_run, stream_id, rows, subset[0]),
                    spiked_at,
                )
                for p, row in enumerate(rows):
                    values[row] = produced[p] if p < len(produced) else ""
                    spiked[row] = spiked_at[p]
            built.append(values)
        else:
            if branch_derived.is_row_local_derived(branch.gen):
                branch_run = branch_derived.keeping_only(branch_run, won[b])
            built.append(_column_values(branch.gen, count, branch_run, spiked))
        declared = (branch.gen.attrs.get("anomaly_flag") or "").strip()
        flag_names.append(declared or None)
        flags.append(spiked)

    # One column per DISTINCT name: branches sharing ``anomaly_flag="IsOutlier"`` share the
    # column, which is the point of writing it on each branch.
    flag_columns: dict[str, list[str | None]] = {}
    for name in flag_names:
        if name is not None and name not in flag_columns:
            flag_columns[name] = [None] * count

    out: list[str | None] = []
    for i in range(count):
        winner = winners[i]
        # No branch matched: the row is not covered, so neither the value nor any claim about
        # it exists — every flag column stays None here, masked exactly like the value.
        out.append(None if winner is None else built[winner][i])
        if winner is None:
            continue
        for name, column in flag_columns.items():
            # A covered row always has an answer. ``false`` — not empty — when the branch that
            # produced it cannot spike at all, because "no outlier" is the truth about that row
            # and a detector scored against the column needs it stated, not left blank.
            spiked = flag_names[winner] == name and flags[winner][i]
            column[i] = "true" if spiked else "false"
    columns.update(flag_columns)
    # Beside the value: the constant fields — the same text on every row whichever branch fired,
    # or none, as a constant is in any body; empty outside the parent's rows. No stream, so
    # nothing around them shifts.
    for constant in spec.constants or []:
        columns[f"{spec.name}.{constant.name}"] = [
            constant.text if keep is None or keep[i] else None for i in range(count)
        ]
    return out


# ── distinct and uniq ───────────────────────────────────────────────────────────────────────


def _enforce_distinct(
    spec: SequenceSpec,
    produced,
    count: int,
    run: _Run,
    rows: list[int] | None = None,
    *,
    shared_prng: bool = False,
) -> None:
    """``<distinct>`` — fields inside one group must differ from each other within a row.

    Redraw on collision, field by field, in declaration order. A person's city of birth and city
    of residence come from the same list and are usually different; without this they coincide
    about as often as the list is short.

    Redrawing appends to the stream, so the result stays deterministic. The fuse is there because
    a one-value list can never satisfy two fields, and spinning forever would say far less than
    naming the problem.

    ``shared_prng`` is for a PACK BODY, which is a nested build with no seed of its own: there is
    nothing to key a repair stream by, so the replacement comes off the prng the body was handed.
    The reference draws exactly this distinction, and a Spanish or Portuguese full name — two
    given names and two surnames, each pair ``<distinct>`` — is where it shows.
    """
    assert spec.fields is not None
    gen_by_field = {f.name: f.gen for f in spec.fields}
    seed = run.config.seed
    redraw_run = per_row.redraw(run)

    for group in spec.distinct_groups or []:
        fields = [name for name in group if name in produced and name in gen_by_field]
        if len(fields) < 2:
            continue

        for i in range(count):
            row = rows[i] if rows is not None and i < len(rows) else i
            seen: set[str] = set()
            for field_name in fields:
                values = produced[field_name]
                gen = gen_by_field[field_name]
                value = values[i]
                attempts = 0
                while value in seen:
                    if attempts >= DISTINCT_FUSE:
                        raise EngineError(
                            f'<distinct> in sequence "{spec.name}": could not find a value for '
                            f'field "{field_name}" different from the others after '
                            f"{DISTINCT_FUSE} attempts — its source likely has too few distinct "
                            "values."
                        )
                    attempts += 1
                    # Each attempt has a stream of its own, named for the field and the attempt
                    # number — the same names the streaming engine redraws under, so both
                    # engines land on the same replacement.
                    one = (
                        run
                        if shared_prng
                        else replace(
                            redraw_run,
                            prng=seekable.generator(
                                seed, f"{spec.name}.{field_name}#d{attempts}", row
                            ),
                        )
                    )
                    value = _generate(gen, 1, replace(one, per_row=True))[0]
                values[i] = value
                seen.add(value)


class _UniqInfeasibleError(Exception):
    """Raised by the arranger alone, so the retry can tell it from a real failure."""

    def __init__(self, achievable: int) -> None:
        super().__init__("uniq is infeasible")
        self.achievable = achievable


def _arrange_unique(spec: SequenceSpec, produced, count: int) -> None:
    assert spec.fields is not None
    columns = [produced[f.name] for f in spec.fields]

    # Already unique as drawn? Then there is nothing to rearrange, and moving values anyway
    # would only make this engine disagree with the exact one, which checks the same thing
    # first and leaves a passing draw untouched. Cheap enough to always ask: one pass, one set.
    # NUL joins the tuple because a generated value cannot contain it, so no two different
    # tuples can join into the same key.
    seen: set[str] = set()
    collided = False
    for i in range(count):
        key = "\0".join(c[i] if i < len(c) else "" for c in columns)
        if key in seen:
            collided = True
            break
        seen.add(key)
    if not collided:
        return

    column_counts = [uniq_lib.value_counts(c) for c in columns]

    # The cheap bound first: it cannot be reached, so there is no point building anything.
    upper = uniq_lib.upper_bound(column_counts)
    if count > upper:
        raise _UniqInfeasibleError(upper)

    arranged = uniq_lib.arrange(columns)
    if arranged.distinct < count:
        raise _UniqInfeasibleError(arranged.distinct)
    for i, f in enumerate(spec.fields):
        produced[f.name] = arranged.columns[i]


def _enforce_uniq(spec: SequenceSpec, produced, count: int, run: _Run) -> None:
    """``uniq="true"``, and a fresh draw when the first one happened to be unarrangeable.

    The arranger may only rearrange what was drawn — that is what keeps ``percent=`` exact. But
    when nothing pins the proportions, a lopsided draw is an accident of sampling rather than
    something to protect, and refusing the whole run over it blames the value lists for a problem
    they do not have: four values by eight values over twenty rows offers 32 combinations, and a
    draw of a×7 a×6 a×3 a×4 tops out at nineteen.

    So it draws again. This runs only where the previous behaviour failed, so no config that works
    today shifts by a byte. When the columns come from an exact quota, a redraw returns the same
    multiset in a different order and cannot help; that is detected after one attempt and reported
    as what it is, rather than retried seven more times for nothing.
    """
    assert spec.fields is not None
    try:
        _arrange_unique(spec, produced, count)
        return
    except _UniqInfeasibleError:
        pass

    first_signature = _uniq_signature(spec, produced)
    best = 0
    for attempt in range(UNIQ_REDRAW_ATTEMPTS):
        for f in spec.fields:
            produced[f.name] = _finish(
                _generate(f.gen, count, run), f.gen.attrs, run.prng, [False] * count
            )
        # The same value frequencies mean the draw is quota-fixed: every further attempt would
        # produce this multiset again.
        quota_fixed = attempt == 0 and _uniq_signature(spec, produced) == first_signature
        try:
            _arrange_unique(spec, produced, count)
            return
        except _UniqInfeasibleError as e:
            best = max(best, e.achievable)
            if quota_fixed:
                raise EngineError(_uniq_quota_message(spec.name, count, e.achievable)) from None
    raise EngineError(_uniq_redrawn_message(spec.name, count, best))


def _uniq_signature(spec: SequenceSpec, produced) -> str:
    """Per field, its value frequencies sorted — what changes when a draw is not quota-fixed."""
    assert spec.fields is not None
    return "|".join(
        ",".join(str(c) for c in sorted(uniq_lib.value_counts(produced[f.name])))
        for f in spec.fields
    )


def _uniq_quota_message(name: str | None, requested: int, achievable: int) -> str:
    """The proportions are the config's requirement, so the draw is not the engine's to change."""
    return (
        f'uniq: sequence "{name}" cannot produce {requested} unique combinations. Its values are '
        "drawn to an exact share (percent=, or a weighted pack), so their proportions are fixed "
        f"by the config, and those proportions allow at most {achievable} distinct rows. Add more "
        "values to a field (more distinct names, wider ranges…), relax the share, or lower the "
        "count."
    )


def _uniq_redrawn_message(name: str | None, requested: int, achievable: int) -> str:
    """Nothing pinned the draw, and redrawing still could not get there."""
    return (
        f'uniq: sequence "{name}" cannot produce {requested} unique combinations — '
        f"{UNIQ_REDRAW_ATTEMPTS} independent draws each topped out around {achievable} distinct "
        "rows. Its fields do not hold enough distinct values between them. Add more values to a "
        "field (more distinct names, wider ranges…) or lower the count."
    )


def _group_settler(config: Config, columns, count: int, run: _Run):
    """Settle each env-level group once its last member is built — see the call site.

    Call it before building ``config.sequences[index]``: it settles every group whose members
    all lie before ``index``, and ``len(config.sequences)`` settles whatever is left. Within one
    call, ``<distinct>`` before ``<uniq>``, the order they had when both ran after the loop.
    """
    position = {spec.name: i for i, spec in enumerate(config.sequences)}
    pending = {
        "distinct": list(config.env_distinct_groups),
        "uniq": list(config.env_uniq_groups),
    }

    def last_of(group) -> int:
        return max([-1, *(position.get(name, -1) for name in group)])

    def settle(index: int) -> None:
        distinct = [g for g in pending["distinct"] if last_of(g) < index]
        uniq = [g for g in pending["uniq"] if last_of(g) < index]
        if distinct:
            pending["distinct"] = [g for g in pending["distinct"] if last_of(g) >= index]
            _enforce_env_distinct(config, columns, count, run, distinct)
        if uniq:
            pending["uniq"] = [g for g in pending["uniq"] if last_of(g) >= index]
            _enforce_env_uniq(config, columns, count, uniq)

    return settle


def _enforce_env_distinct(config: Config, columns, count: int, run: _Run, groups=None) -> None:
    """Env-level ``<distinct>``: the wrapped sequences differ from each other on every row.

    The same idea as ``<distinct>`` inside one compound, one level up. A colliding sequence
    redraws until it differs, which is cheap because a collision is rare and the alternative —
    planning the whole group together — would tie sequences that are otherwise independent.
    """
    by_name = {spec.name: spec for spec in config.sequences}
    seed = config.seed
    redraw_run = per_row.redraw(run)

    for group in config.env_distinct_groups if groups is None else groups:
        members = _scalar_members(group, by_name, columns)
        if len(members) < 2:
            continue
        for i in range(count):
            seen: list[str] = []
            for name in members:
                values = columns[name]
                value = values[i]
                if value is None:
                    continue  # a row this sequence does not apply to
                attempts = 0
                while value in seen:
                    if attempts >= DISTINCT_FUSE:
                        raise EngineError(
                            "<distinct> across sequences: could not find a value for sequence "
                            f'"{name}" different from the others after {DISTINCT_FUSE} attempts '
                            "— its source likely has too few distinct values."
                        )
                    attempts += 1
                    # Named for the sequence and the attempt, exactly as the streaming engine
                    # names it, so the replacement is the same value on both engines.
                    one = replace(
                        redraw_run,
                        prng=seekable.generator(seed, f"{name}#ed{attempts}", i),
                    )
                    value = _one_scalar(by_name[name], one, columns, i)
                values[i] = value
                seen.append(value)


def _enforce_env_uniq(config: Config, columns, count: int, groups=None) -> None:
    """Env-level ``<uniq>``: the tuple of the wrapped sequences is unique across the run.

    The values are already drawn, so this rearranges rather than redraws — each column keeps the
    multiset it produced and only the pairings change. That is what keeps a weighted member's
    proportions intact while the combinations become distinct.
    """
    by_name = {spec.name: spec for spec in config.sequences}

    for group in config.env_uniq_groups if groups is None else groups:
        members = _scalar_members(group, by_name, columns)
        if len(members) < 2:
            continue
        # Only the rows where every member has a value: a row one member skips has no tuple to
        # make unique, and forcing one would invent a value the config never asked for.
        rows = [i for i in range(count) if all(columns[name][i] is not None for name in members)]
        if not rows:
            continue

        label = " × ".join(members)
        by_row: dict[int, list[str]] = {}

        subjects = _subjects_of(members, by_name)
        blocks = _partition_rows(rows, subjects, columns)
        block_sizes = [len(b) for b in blocks]
        # Dealt before any block is looked at, so each one gets a fair share of every value
        # rather than whichever ones fell into it.
        #
        # TWO members are held back, for two different reasons. A `<switch>` answers the subject
        # of its own row, so moving it would put a male name in a female row. And the SUBJECT
        # itself is what the blocks were cut by: deal it and the block no longer describes the
        # rows in it. One block means nothing was cut and the deal is skipped — it is NOT a
        # no-op there, it regroups the column by value and so changes the arrangement.
        dealt: list[list[list[str]] | None] = [
            _deal_across_blocks([columns[name][i] for i in rows], block_sizes)
            if len(blocks) > 1 and by_name[name].switch_spec is None and name not in subjects
            else None
            for name in members
        ]

        # Every block is measured BEFORE any of them is refused, because the number the refusal
        # carries has to describe the run the user asked for. Refusing inside the loop reported
        # one block's ceiling against the whole run's count, which halves the answer on a
        # two-subject group: a shape that renders 23 rows was refused at 24 saying "at most 11",
        # 11 being what one of its two blocks holds. The reach of a cut group is the SUM over
        # its blocks, so that is what gets reported.
        grids = [
            [
                dealt[m][bi] if dealt[m] is not None else [columns[name][row] for row in block]
                for m, name in enumerate(members)
            ]
            for bi, block in enumerate(blocks)
        ]

        # Cheap: value counts, no arrangement. So every block can be measured before any of
        # them is refused.
        uppers = [
            uniq_lib.upper_bound([uniq_lib.value_counts(column) for column in grid])
            for grid in grids
        ]
        if any(len(block) > uppers[bi] for bi, block in enumerate(blocks)):
            raise EngineError(_uniq_group_message(label, len(rows), sum(uppers)))

        arrangements = [uniq_lib.arrange(grid) for grid in grids]
        if any(a.distinct < len(blocks[bi]) for bi, a in enumerate(arrangements)):
            raise EngineError(
                _uniq_group_message(label, len(rows), sum(a.distinct for a in arrangements))
            )

        for bi, block in enumerate(blocks):
            arranged = arrangements[bi]
            for k, row in enumerate(block):
                by_row[row] = [arranged.columns[m][k] for m in range(len(members))]

        # Blocks are made unique on their own; two of them could still meet on the same tuple
        # when the subjects share a value (a name in both lists). Rare, but silence here would
        # be a broken promise, so it is counted and refused.
        seen = {tuple(by_row[row]) for row in rows}
        if len(seen) < len(rows):
            raise EngineError(_uniq_group_message(label, len(rows), len(seen)))

        for m, name in enumerate(members):
            for row in rows:
                columns[name][row] = by_row[row][m]


def _static_capacity(spec: SequenceSpec) -> int | None:
    """The most distinct values this spec can produce, or ``None`` when unknowable."""
    gen = spec.gen
    if gen is None:
        return None  # a mix, a switch, a compound — not bounded here
    # `repeat=` makes the cell a LIST of draws, whose distinct combinations are a different and
    # larger count than one draw's. Not bounded here.
    if gen.attrs.get("repeat") is not None:
        return None

    if gen.type == "text":
        raw = gen.attrs.get("value")
        if raw is None:
            return None
        return len({part.strip() for part in raw.split(",")})

    if gen.type == "number":
        # A decimal range holds far more than its integer span, and `distribution=` draws a real
        # number: neither is the count of whole numbers between the bounds.
        if gen.attrs.get("decimals") is not None or gen.attrs.get("distribution") is not None:
            return None
        source = (gen.attrs.get("value") or gen.attrs.get("range") or "").strip()
        if not source:
            return None
        try:
            total = sum(r.max - r.min + 1 for r in number.parse_ranges(source))
        except Exception:
            # A range this cannot read is the validator's to report, not this check's.
            return None
        return total if total > 0 else None

    return None


def check_env_uniq_capacity(config: Config, count: int) -> None:
    """Can each ``<uniq>`` group cover ``count`` at all — asked before a single row is built.

    The group already had this check, and its message is the right one. But it ran over the
    FINISHED columns, so reaching it meant materialising them first: two lists of ten values and
    ``count="1000000000"`` died in the allocator instead, exactly where the warning is worth most,
    because the alternative is a long run that was never going to succeed.

    A member whose capacity is not knowable from its spec makes the group unbounded, and then this
    says nothing and the post-build check does its work as before. A refusal here is a PROOF, never
    a guess: no config that could have worked is turned away.
    """
    by_name = {spec.name: spec for spec in config.sequences}
    for group in config.env_uniq_groups:
        members = [
            by_name[name]
            for name in group
            if name in by_name
            and (by_name[name].gen is not None or by_name[name].is_mix or by_name[name].is_switch)
        ]
        if len(members) < 2:
            continue
        # A parent filter means fewer rows carry the tuple than `count`, and the exact number is
        # not known until the parent is built.
        if any(spec.parent for spec in members):
            continue

        ceiling: float = 1
        for spec in members:
            capacity = _static_capacity(spec)
            if capacity is None:
                ceiling = float("inf")
                break
            ceiling *= capacity
            if ceiling >= count:
                break

        if count > ceiling:
            raise EngineError(_uniq_group_message(" × ".join(group), count, int(ceiling)))


def _uniq_group_message(label: str, need: int, available: int) -> str:
    return (
        f'uniq: group "{label}" cannot produce {need} unique combinations — the values drawn for '
        f"these sequences allow at most {available} distinct rows. Add more values to a member "
        "(more distinct names, wider ranges…) or lower the count."
    )


def _subjects_of(members: list[str], by_name) -> list[str]:
    """The subjects the group's ``<switch>`` members are keyed by, in order, without repeats.

    Empty when no member is a switch, which is the ordinary case and leaves the behaviour
    exactly as it was.
    """
    subjects: list[str] = []
    for name in members:
        spec = by_name.get(name)
        on = spec.switch_spec.on if spec is not None and spec.switch_spec is not None else None
        if on is not None and on not in subjects:
            subjects.append(on)
    return subjects


def _deal_across_blocks(column: list[str], block_sizes: list[int]) -> list[list[str]]:
    """Spread one member's values across the blocks before anything is arranged inside them.

    Two phases, both global. FLOORS first: value v owes block b ``floor(want*size/total)``, and
    the floors of one block can never exceed its size, because the exact shares of one block sum
    to the size itself. Then the LEFTOVER UNITS: every claim a value holds on a block — its
    fractional remainder there — goes into one list, sorted by remainder, ties by value order
    then block order, and the walk assigns a unit wherever the value still has copies to place
    and the block still has room.

    Assigning per VALUE was tried twice and starved a block both times. With equal blocks every
    remainder is a tie, and "ties to block 0" filled it before the last value arrived — [1,4]
    where a fair split is [2,3]. A room tie-break cured the ties and left the non-ties: an ODD
    count cuts blocks 13/12, every value's remainder favours the 13 (.6 against .4), block 0
    filled after four values again, and the fifth landed [1,4] — measured, the whole difference
    between "count 25 collects" and "at most 24". The global walk cannot starve anyone: it hands
    out exactly each block's deficit, and a filled block simply stops winning claims.
    """
    order: list[str] = []
    counts: dict[str, int] = {}
    for value in column:
        if value not in counts:
            order.append(value)
        counts[value] = counts.get(value, 0) + 1

    total = len(column)
    if total == 0:
        return [[] for _ in block_sizes]

    floors: list[list[int]] = []
    leftover: list[int] = []
    room = list(block_sizes)
    for value in order:
        want = counts[value]
        row: list[int] = []
        placed = 0
        for b, size in enumerate(block_sizes):
            f = math.floor(want * size / total)
            row.append(f)
            placed += f
            room[b] -= f
        floors.append(row)
        leftover.append(want - placed)

    claims: list[tuple[float, int, int]] = []
    for v, value in enumerate(order):
        want = counts[value]
        for b, size in enumerate(block_sizes):
            claims.append((-(want * size / total - floors[v][b]), v, b))
    claims.sort()
    for _neg_rem, v, b in claims:
        if leftover[v] > 0 and room[b] > 0:
            floors[v][b] += 1
            leftover[v] -= 1
            room[b] -= 1

    out: list[list[str]] = [[] for _ in block_sizes]
    for b in range(len(block_sizes)):
        for v, value in enumerate(order):
            out[b].extend([value] * floors[v][b])
    return out


def _partition_rows(rows: list[int], subjects: list[str], columns) -> list[list[int]]:
    """Split the rows into blocks that may be shuffled among themselves.

    With no switch member there is one block holding every row — the old behaviour, bit for
    bit. With one, rows are grouped by the value of its subject, so male rows only ever trade
    with male rows: a switch's value answers the subject of ITS row.
    """
    if not subjects:
        return [list(rows)]
    blocks: dict[tuple, list[int]] = {}
    for row in rows:
        key = tuple(columns[s][row] if s in columns else None for s in subjects)
        blocks.setdefault(key, []).append(row)
    return list(blocks.values())


def _scalar_members(group: list[str], by_name, columns) -> list[str]:
    """The members of a group that are single-valued sequences and were actually built."""
    out = []
    for name in group:
        spec = by_name.get(name)
        if (
            spec is not None
            and (spec.gen is not None or spec.is_mix or spec.is_switch)
            and name in columns
        ):
            out.append(name)
    return out


def _one_scalar(spec: SequenceSpec, run: _Run, columns=None, row: int = 0) -> str:
    """One fresh value from a sequence — what a ``<distinct>`` collision redraws.

    A switch needs the ROW, which the other two do not: its branch is chosen by the subject
    column's value on that row, so a redraw has to land in the branch the original did — a
    ``<case is="p">`` row must come back with another p value. Without the row this returned the
    empty string, which the caller then accepted as "different from the others" and wrote into
    the cell: colliding rows came out BLANK, with no diagnostic, from a config the docs describe
    as supported.
    """
    # One row, so no whole-column plan may run over it — the same mark the streaming engine
    # puts on its one-row runs.
    run = replace(run, per_row=True)
    if spec.gen is not None:
        built = _finish(_generate(spec.gen, 1, run), spec.gen.attrs, run.prng, [False])
        return built[0] if built else ""
    if spec.is_mix:
        built = _mix_values(spec.mix, 1, run, [False])
        return built[0] if built else ""
    if spec.is_switch and spec.switch_spec is not None:
        return _one_switch(spec.switch_spec, run, columns, row)
    return ""


def _one_switch(switch_spec, run: _Run, columns, row: int) -> str:
    """One fresh value from the branch this row's subject selects.

    The FIRST entry whose keys hold the subject's value, else ``<default>``, else the empty
    string — exactly the precedence ``_switch_values`` uses when it builds the whole column.
    """
    subject = None if columns is None else columns.get(switch_spec.on)
    key = "" if subject is None or subject[row] is None else subject[row]
    chosen = None
    for entry in switch_spec.entries:
        if key in entry.keys:
            chosen = entry.value
            break
    if chosen is None:
        chosen = switch_spec.fallback
    if chosen is None:
        return ""
    built = _case_values(chosen, 1, run)
    return built[0] if built else ""


# ── generating ──────────────────────────────────────────────────────────────────────────────


def _column_values(
    gen: Gen,
    count: int,
    run: _Run,
    anomaly_flags: list[bool] | None = None,
    instants_out: list[int | None] | None = None,
) -> list[str]:
    """One generator's finished values for a whole column.

    Row by row when the generator allows it, off the very stream the streaming engine uses, so
    the two produce the same bytes from one seed. The modifiers are applied INSIDE that loop,
    with the row's own generator — `anomaly=` on a per-row type spends a draw from the row's
    stream, not from a column-wide one, and applying them afterwards would spend the wrong
    draws in the wrong order.

    Anything else keeps the older shape: generate the column, then finish it.
    """
    flags = anomaly_flags if anomaly_flags is not None else [False] * count
    repeat = repeat_gen.parse(gen.attrs)
    if repeat is not None:
        return _repeat_values(gen, repeat, count, run)
    # A formula or a date offset in a branch reads the row's own columns; it has nothing to lay
    # out and nothing of the per-row draw below to share.
    if branch_derived.is_row_local_derived(gen):
        return branch_derived.values(gen, count, run, instants_out)
    if not per_row.per_row_buildable(gen, count, run):
        return _finish(
            _generate(gen, count, run, instants_out),
            gen.attrs,
            run.prng,
            flags,
            run,
            gen.type,
            instants_out,
        )

    seed, stream_id = per_row.keyed(run)  # type: ignore[misc]
    out: list[str] = []
    for i in range(count):
        row = per_row.absolute_row(run, i)
        # `rows=[row]` tells the one-row build which ABSOLUTE row it is, the way the reference's
        # own one-row path does. Anything derived from the row inside — a pack body's seed, a
        # distribution parameter written as an expression — otherwise reads position 0 and
        # answers for the first row on every row.
        one = replace(
            run,
            prng=seekable.generator(seed, stream_id, row),
            rows=[row],
            pops=None,
            per_row=True,
        )
        single = [False]
        # One row's instant lands in its own scratch list: the inner call knows nothing of `i`,
        # and handing it `instants_out` would append rows that a later `missing=` pass could no
        # longer line up with.
        scratch: list[int | None] | None = [] if instants_out is not None else None
        out.append(
            _finish(
                _generate(gen, 1, one, scratch),
                gen.attrs,
                one.prng,
                single,
                None,
                None,
                scratch,
                one,
            )[0]
        )
        flags[i] = single[0]
        if instants_out is not None and scratch is not None:
            instants_out.append(scratch[0] if scratch else None)
    return out


def _generate(
    gen: Gen, count: int, run: _Run, instants_out: list[int | None] | None = None
) -> list[str]:
    """One generator's values.

    Shared with the streaming engine, which calls it with a count of one and a generator private
    to the row. Two copies of this dispatch would be two places for the languages to drift apart
    from each other and from themselves.
    """
    config = run.config
    locale = config.locale
    prng = run.prng
    attrs = gen.attrs

    # Row by row, off the very stream the streaming engine uses, so the two engines produce the
    # same bytes from one seed. That engine already calls THIS function that way — one row, a
    # generator seeded from `(seed, stream_id, row)` — so there is no second implementation to
    # keep in step, only the same one called the same way. The recursive call has count = 1,
    # which the guard refuses, and that is what stops this from looping.
    # order="sequential" comes before everything else: it replaces the draw entirely, so the
    # percent= and the random pick below never happen. Row i is element i mod N.
    #
    # Only text and file, matching the reference. A sequential regex or date would have to mean
    # something invented here, and inventing it is how two implementations stop agreeing.
    if gen.type in ("text", "file") and attrs.get("order") == "sequential":
        values = (
            file_gen.load(attrs, run.base_dir, run.packs.data_roots)
            if gen.type == "file"
            else _split_text(gen.attr("value"))
        )
        cycle = attrs.get("cycle") != "false"
        return [_pick_sequential(values, per_row.pop_index(run, i), cycle) for i in range(count)]

    # The same rule over a date range: row i is the i-th step from the start. The axis is
    # arithmetic rather than a list, so a long range costs nothing to walk.
    if gen.type == "date" and attrs.get("order") == "sequential":
        axis = date_gen.date_axis(attrs, locale, run.now_millis)
        cycle = attrs.get("cycle") != "false"

        # An OPEN axis has no size and never wraps: row i is simply the i-th step.
        def step_at(i: int) -> int:
            at = per_row.pop_index(run, i)
            return at if axis.size is None else sequential_index(axis.size, at, cycle)

        # A WALKED date keeps its instant too. It is the pairing a real record asks for most —
        # orders march down the calendar, delivery is a few days after its own order — and this
        # branch returns before the drawn-date one, so without this the sink stayed empty and
        # the offset read every row as "this row has no date". A silent empty column, from a
        # config that was right.
        if instants_out is not None:
            for i in range(count):
                instants_out.append(to_epoch_millis(axis.value_at(step_at(i))))
        return [axis.at(step_at(i)) for i in range(count)]

    if gen.type in ("increment", "decrement"):
        # Counted by population index, as the streaming engine counts: inside a subset that is
        # the row's rank, which a longer run never renumbers.
        return deck_columns.counter_values(gen, count, run)
    if gen.type == "number":
        # `length="2,10-12" percent="85,15"`: the length group is dealt from a deck, the digits
        # are each row's own one-row build — see `deck_columns.number_length_values`. They come
        # back bare: `_finish` applies the modifiers once over the column, keyed the way the
        # streaming engines key them.
        lengths = deck_columns.number_length_choices_of(gen)
        if lengths is not None and len(lengths) > 1:
            return deck_columns.number_length_values(gen, lengths, count, run, _one_value)
        distribution = attrs.get("distribution")
        if distribution is not None and distribution.strip():
            return _distribute(attrs, count, prng, run)
        return number.generate(attrs, count, prng)
    if gen.type == "timeseries":
        return _timeseries(attrs, count, run)
    if gen.type == "file":
        row_key = _trim_to_none(attrs.get("row"))
        if row_key is not None:
            return _linked_file_values(row_key, attrs, count, run)
        # `read="quantile"` reads the SAME file as a distribution rather than a bag: sorted once,
        # a row lands anywhere on it, and the values between observations appear on their own.
        if quantile.is_quantile(attrs):
            return _quantile_values(attrs, count, prng, run)
        weighted = file_gen.load_weighted(attrs, run.base_dir, run.packs.data_roots)
        if weighted is not None:
            # Dealt from the same deck percent= is, so the file's counts come out exact rather
            # than approximate — and dealt the way the streaming engine deals it, so a weighted
            # file column reads the same on every engine.
            return per_row.exact_text_layout(weighted.values, weighted.weights, count, run, prng)
        # A plain file list takes the same road as a plain text list and a plain pack: dealt
        # from a deck of equal weights, not picked row by row. A one-row build is keyed by its
        # own row — see `per_row.layout_draws`.
        plain = file_gen.load(attrs, run.base_dir, run.packs.data_roots)
        return per_row.exact_text_layout(plain, deck.equal_weights(len(plain)), count, run, prng)
    if gen.type == "pattern":
        return _pattern(attrs, count, run)
    if gen.type == "http":
        # The build waits here for the service, exactly where the column is built, so everything
        # declared below — an if= that reads the answer, a second http with in= on it, a case that
        # prints it — sees the real value. Row i of the column is answer i of the RUN, wherever
        # this generator sits; `run.rows` names which rows this build is for.
        if run.http is None:
            raise EngineError(
                'gen type "http" makes a network call, and this render was started without an '
                "http session"
            )
        in_name = (attrs.get("in") or "").strip() or None
        value_at = run.value_at

        def input_at(row: int) -> str:
            if in_name is None or value_at is None:
                return ""
            value = value_at(in_name, row)
            return "" if value is None else value

        try:
            # Keyed by the COLUMN the reader wrote — `Name`, or `Name.field` — not by the stream a
            # branch draws from (`Name#if0`): X-TDC-Seed is derived from it, and an internal stream
            # name would change a service's answers whenever the engine renamed one.
            # A one-row build names its column in `column_stream_id` instead.
            sequence = (run.stream_id or run.column_stream_id or "").split("#")[0]
            column = run.http.column(attrs, gen, sequence, config.count, input_at)
            rows = run.rows if run.rows is not None else list(range(count))
            # One row is a reader walking forward — the streaming engines, a branch built row by
            # row — so the batches after this one go on the wire while it works. Several rows are
            # a whole column or a subset of one, known in full: only their batches are asked for.
            return [column.value_at(rows[0])] if len(rows) == 1 else column.values_at(rows)
        except http_column.ColumnError as e:
            raise EngineError(str(e)) from e
    if gen.type == "regex":
        return regex.generate(attrs, count, config.regex_max_length, prng)
    if gen.type == "advanced_regex":
        return deck_columns.advanced_regex_column(gen, count, run)
    if gen.type == "symbol":
        return symbol.generate(attrs, count, prng)
    if gen.type == "date":
        return date_gen.generate(attrs, count, locale, run.now_millis, prng, instants_out)

    if gen.type == "text":
        values = _split_text(gen.attr("value"))
        percent = gen.attr("percent")
    elif gen.type == "template":
        path = gen.attr("value")
        # `local=` on the <gen> picks the pack, exactly as it does on the <env>. Reading only
        # the env locale here made a gen-level `local=` a NO-OP for every pack file that does
        # not declare `weighted: true` -- the weighted path resolves the address for itself
        # and was always right, which is why half the locales worked and half did not.
        # Measured: `<gen type="template" value="person.lastName" local="de"/>` gave
        # Voigt/Riedel/Winkelmann in the reference and `Smith Smith Smith` here. Not merely
        # the wrong language: `Smith` is the heaviest line of the weighted ENGLISH file, so
        # the column was a constant, and `check` called it valid.
        locale = attrs.get("local") or locale
        # Two template paths are generators rather than lists. They are resolved before the pack
        # registry is consulted, which is why no pack file is named after them.
        if path == "person.b_day":
            return [
                date_gen.render_birthday(attrs, locale, run.now_millis, prng) for _ in range(count)
            ]
        if path == "date.range":
            return [
                date_gen.render_date_range(attrs, locale, run.now_millis, prng)
                for _ in range(count)
            ]
        entry = run.packs.load(path, locale)
        if entry.is_generator:
            # The pack ships a rule rather than a list. Two shapes: a lone <gen>, or local
            # sequences feeding an output template — which is how an identifier with a check
            # digit is expressed as editable data instead of as engine code.
            return _run_pack_generator(entry, path, count, run, attrs, locale)
        # A WEIGHTED pack is dealt from a deck of its own line counts — the same road percent=
        # takes — so `Smith` gets its Census share on the same rows on every engine. A PLAIN
        # pack takes it too, with equal weights, exactly as a plain text list does: a per-row
        # pick leaves every value's count to chance, and inside a <uniq> that chance decided
        # whether the run collects. A one-row build is keyed by its own row — see
        # `per_row.layout_draws`.
        weights = entry.weights if entry.weights else deck.equal_weights(len(entry.values))
        return per_row.exact_text_layout(entry.values, weights, count, run, prng)
    else:
        if gen.type in ("running", "stat", "pool"):
            # Whole columns by nature. The validator keeps them out of every place that reaches
            # here — a <case>, an if= branch, a part or a field (TDC295, TDC268).
            raise EngineError(
                f'<gen type="{gen.type}"> is a whole column, so it has to be a <sequence> '
                "of its own"
            )
        raise EngineError(f'generator type "{gen.type}" is not ported yet')

    # The streaming engine has NO separate uniform path: no `percent=` simply means equal
    # weights, and either way the values are dealt from a deck. Doing the same here is what makes
    # a listed column come out the same on every engine — one mechanism, not a random pick plus
    # a quota. The mask reader splits a partial mask like percent="50" over three values.
    return per_row.exact_text_layout(
        values, deck.percent_weights(percent, len(values)), count, run, prng
    )


def _distribute(attrs: dict[str, str], count: int, prng: Sfc32, run: _Run) -> list[str]:
    """A column drawn from a named distribution.

    Each row spends the same number of uniforms whatever the value turns out to be, which is what
    keeps a row computable from its index. Rejection sampling would be simpler to write and would
    break that — and it is also why a PARAMETER may be an expression while a per-row `repeat=` may
    not: how many draws a row spends follows from which distribution, never from its parameters.
    """
    dynamic = dist_params.expression_params(attrs)
    fixed = dist.parse(attrs) if not dynamic else None
    out = []
    for i in range(count):
        resolved = None
        if fixed is None:
            row = per_row.absolute_row(run, i)
            resolved = dist_params.resolve(
                attrs,
                dynamic,
                row,
                lambda ref, r=row: run.value_at is not None and run.value_at(ref, r) is not None,
                lambda ref, r=row: run.value_at(ref, r) if run.value_at else None,
            )
            # Nothing to draw from, so nothing is drawn: the row comes out empty, which is what
            # `formula` does with the same input. The uniforms are spent anyway, or blanking one
            # cell would slide every value after it.
            if resolved.empty:
                for _ in range(dist_params.draws(attrs)):
                    prng.next()
                out.append("")
                continue
        spec = fixed if fixed is not None else dist.parse(resolved.attrs)
        uniforms = [open_unit(prng.next()) for _ in range(spec.draws)]
        out.append(dist.format_sample(dist.sample(spec, uniforms), spec))
    return out


def _timeseries(attrs: dict[str, str], count: int, run: _Run) -> list[str]:
    spec = timeseries.parse(attrs)
    key_pair = per_row.keyed(run)

    def draw(row: int) -> float:
        # The value follows the position; the noise follows the ROW, on the dedicated ':ts'
        # stream the streaming engine uses. Same two names, same two uniforms, same series.
        if key_pair is not None:
            seed, stream_id = key_pair
            u1, u2 = seekable.uniforms(seed, f"{stream_id}:ts", row, 2)
        else:
            u1, u2 = open_unit(run.prng.next()), open_unit(run.prng.next())
        return timeseries.standard_normal(u1, u2)

    # ``noise_correlation`` reads the rows before it through the ring — one draw a row while the
    # walk goes forward, which is the only shape the sequential PRNG above can serve.
    innovations = timeseries.innovation_ring(draw)
    out = []
    for i in range(count):
        z = 0.0
        if spec.has_noise():
            row = per_row.absolute_row(run, i) if key_pair is not None else i
            z = timeseries.correlated_noise(spec, row, lambda k, r=row: innovations(r, k))
        # Read at the ROW: inside a ``parent=`` child or a ``<mix>`` case, row 7 is still row 7 of
        # the run, not the 7th slot the subset was dealt.
        at = per_row.absolute_row(run, i)
        out.append(timeseries.format_value(timeseries.value_at(spec, at, z), spec.decimals))
    return out


def _pattern(attrs: dict[str, str], count: int, run: _Run) -> list[str]:
    resolved = patterns.of(attrs, run.base_dir, run.packs.data_roots)
    draws = patterns.draws(resolved)
    # A subset reads the run's curve at its own rows, so the curve is stretched over the whole
    # run, not over the rows the subset was dealt.
    span = run.config.count if run.rows is not None else count
    denom = span - 1 if span > 1 else 1
    key_pair = per_row.keyed(run)

    def band(i: int) -> float:
        # As with timeseries: the curve is read at the position, the one draw inside the band is
        # keyed by the row on the streaming engine's ':pat' stream.
        if not draws:
            return 0.0
        if key_pair is None:
            return open_unit(run.prng.next())
        seed, stream_id = key_pair
        return seekable.uniforms(seed, f"{stream_id}:pat", per_row.absolute_row(run, i), 1)[0]

    return [
        patterns.value_at(resolved, per_row.absolute_row(run, i) / denom, band(i))
        for i in range(count)
    ]


def _formula(
    spec,
    columns: dict[str, list[str]],
    count: int,
    sequential: bool = False,
    mask: list[bool] | None = None,
    lists: dict[str, Callable[[int], list[str]]] | None = None,
) -> None:
    """One `<gen type="formula">` column, from the columns already in the registry.

    ``mask`` is the parent filter: a row the parent did not pick stays empty, as it does in any
    other column. It used to be skipped here, so the formula came out on every row. ``lists``
    hands the list functions a list column's elements.
    """
    gen = spec.gen
    source = formula_gen.expression_of(gen.attrs)
    decimals = formula_gen.decimals_of(gen.attrs)
    own = spec.name or ""
    values: list[str | None] = []
    for i in range(count):
        if mask is not None and not mask[i]:
            values.append(None)
            continue

        # The previous row, for `prev()`. Two cases, and the first is the point:
        # THIS column reads `values[i - 1]`, the row just computed — a random walk
        # and a Markov chain are exactly that, and it works because this loop goes
        # in order. Another column reads whatever it holds at `i - 1`; registration
        # is in DECLARATION order, so a name declared above is already complete.
        def previous_row(name: str, r: int = i) -> str | None:
            if r == 0:
                return None
            if name == own:
                return values[r - 1]
            column = columns.get(name)
            return column[r - 1] if column is not None and r - 1 < len(column) else None

        answer = formula_gen.value_at_row(
            source,
            decimals,
            lambda name, r=i: (
                columns[name][r] if name in columns and r < len(columns[name]) else None
            ),
            lambda name: name in columns,
            i,
            previous_row if sequential else None,
            _lists_at(lists, i),
        )
        values.append("" if answer is None else answer)
    columns[own] = values


def _quantile_values(attrs: dict[str, str], count: int, prng: Sfc32, run: _Run) -> list[str]:
    """One `read="quantile"` column.

    The drawn form is one uniform per row, so it needs nothing from the run but its PRNG. The
    exact sweep deals the distribution's strata from a deck keyed by a seed and a column name;
    an inline build has neither, and falls back to the drawn form.
    """
    values = file_gen.load(attrs, run.base_dir, run.packs.data_roots)
    src = quantile.source(values, (attrs.get("src") or "").strip())
    decimals = quantile.decimals_for(attrs, src)
    if quantile.is_exact_sample(attrs) and run.stream_id is not None:
        seed, stream_id = run.config.seed, run.stream_id
        return [
            quantile.exact_at(src, decimals, seed, stream_id, per_row.pop_index(run, i))
            for i in range(count)
        ]
    return [
        quantile.render(quantile.at(src.sorted_values, open_unit(prng.next())), decimals)
        for _ in range(count)
    ]


def _linked_file_values(row_key: str, attrs: dict[str, str], count: int, run: _Run) -> list[str]:
    """``row="key"`` — every sequence on the same key reads the same row of the file.

    The first sequence to use a key fixes the plan — which line each output row reads — and every
    later one follows it. That is the whole point: a city and its postcode taken from one real
    record are consistent, where two independent draws produce a pairing no validator would
    accept.

    Because only the first draws, adding a second field to an existing link consumes no further
    randomness and leaves every other column exactly where it was.

    The line is asked by the ABSOLUTE row, never by a field's position in its subset: a field
    under ``parent=`` or in a ``<mix>`` case is on the same output row as its unfiltered siblings
    and must read the line they read there. Keyed by position it read other lines than the
    streaming engines, and could not share a link with an unfiltered field at all, because the
    two held different numbers of positions.
    """
    source = file_gen.load_rows(attrs, run.base_dir, run.packs.data_roots)
    plan = run.row_links.get(row_key)

    if plan is None:
        plan = (source.source_key, _linked_row_lines(row_key, attrs, source, run.config.seed))
        run.row_links[row_key] = plan
    elif plan[0] != source.source_key:
        raise EngineError(f'sequence: row link "{row_key}" cannot mix different file sources')

    line_at = plan[1]
    return [file_gen.cell_at(source, line_at(per_row.absolute_row(run, i))) for i in range(count)]


def _linked_row_lines(row_key: str, attrs: dict[str, str], source, seed: str):
    """Which line of the file each output row of a ``row="K"`` link reads.

    Neither form draws from the stream the rest of the config shares. A plain link takes each
    row's line from the link's own stream keyed by the row — the very draw the streaming engines
    make, so all three agree. A weighted one deals card ``row`` of a deck keyed by a stream of its
    own, so the columns around it do not move it and a longer run deals the same lines to the same
    rows.
    """
    stream = f"filerowlink|{row_key}"
    weighted = file_gen.weighted_rows(attrs, source)
    if weighted is not None:
        # With weight=, the shared lines are dealt from a deck of the weight column; every
        # linked field then reads those same lines.
        rows_deck = deck.deck_of(weighted.weights, permute.key(seed, f"{stream}|weight"))
        lines = weighted.values
        return lambda row: int(lines[deck.category_at(rows_deck, row)])
    size = len(source.rows)
    return lambda row: seekable.next_int(seed, stream, row, size)


def _split_text(value: str) -> list[str]:
    """A ``value="a, b, c"`` list, trimmed.

    A config writes the space after the comma because that is how a person writes a list, and the
    space is formatting rather than part of the value.
    """
    return [part.strip() for part in value.split(",")]


def sequential_index(size: int, index: int, cycle: bool) -> int:
    """Which of ``size`` positions row ``index`` reads, wrapping unless ``cycle="false"``.

    Split out from :func:`_pick_sequential` because a walked date range has positions without
    having a list: its values are computed from an index, and only this part applies.
    """
    if size <= 0:
        return 0
    if not cycle and index >= size:
        raise EngineError(
            f'order="sequential" cycle="false": the source has only {size} values, '
            f"so row {index + 1} has none — shorten count= or lengthen the source"
        )
    return index % size


def _pick_sequential(values: list[str], index: int, cycle: bool) -> str:
    """Element ``index mod N``, or a refusal once the data runs out under ``cycle="false"``.

    Looping is the default because a short list walked over many rows is the ordinary case —
    twelve months across a year of daily records. ``cycle="false"`` is for when running out is a
    mistake worth hearing about rather than something to paper over by starting again.
    """
    if not values:
        return ""
    return values[sequential_index(len(values), index, cycle)]


def sequential_row(values: list[str], row: int, n: int, cycle: bool) -> list[str]:
    """The values of ONE row when a fixed ``repeat="N"`` rides ``order="sequential"``.

    Element k of row r takes source index ``r * N + k``: the walk carries on across rows rather
    than restarting, which is what makes ``repeat="1"`` mean exactly what ``order="sequential"``
    alone has always meant. A row is still a function of its own number, so this resolves the
    same way on every engine.

    Only a FIXED repeat reaches here. A ranged one has no stride, and the validator refuses it
    (``TDC254``) rather than inventing one.
    """
    out: list[str] = []
    for k in range(n):
        at = row * n + k
        # The bound is checked here rather than in ``sequential_index``, because with a repeat
        # the number that ran out is a position in the walk and not a row — and a message naming
        # the wrong one sends a reader to the wrong attribute.
        if not cycle and values and at >= len(values):
            raise EngineError(
                f'order="sequential" cycle="false": the source has only {len(values)} values, '
                f"so row {row + 1} runs out at element {k + 1} — shorten count=, "
                "shorten repeat=, or lengthen the source"
            )
        out.append(_pick_sequential(values, at, True))
    return out


def walked_elements(
    gen: Gen,
    spec: repeat_gen.Spec | None,
    base_dir: Path | None,
    data_roots: list[Path] | None,
) -> Callable[[int], list[str]] | None:
    """The elements of a row of the walk a fixed ``repeat="N"`` rides, or ``None`` when this is
    not that column.

    Both engines ask the same question here, so neither spells the condition out and they cannot
    drift apart on which configs are walked; and both apply ``missing=``, ``anomaly=`` and the
    formatting layer to these elements one by one, as every other repeating column does.
    """
    if spec is None or spec.min != spec.max:
        return None
    if gen.type not in ("text", "file") or gen.attrs.get("order") != "sequential":
        return None
    values = (
        file_gen.load(gen.attrs, base_dir, data_roots)
        if gen.type == "file"
        else _split_text(gen.attr("value"))
    )
    cycle = gen.attrs.get("cycle") != "false"
    n = spec.max
    return lambda row: sequential_row(values, row, n, cycle)


def _trim_to_none(value: str | None) -> str | None:
    if value is None:
        return None
    trimmed = value.strip()
    if not trimmed:
        raise EngineError("sequence: file row link must not be empty")
    return trimmed


# ── pack generators ─────────────────────────────────────────────────────────────────────────


#: Attributes on a `<gen type="template">` that steer the CALL rather than parameterise the
#: pack behind it. Everything else is a parameter that may replace a same-named local
#: sequence in the pack body. Kept in step with the reference's RESERVED_TEMPLATE_ATTRS.
RESERVED_TEMPLATE_ATTRS = frozenset(
    {
        "type",
        "value",
        "local",
        "name",
        "if",
        "comment",
        "anomaly",
        "anomaly_factor",
        "anomaly_flag",
        "missing",
        "missing_as",
        "mask",
        "case",
        "order",
        "cycle",
    }
)


def param_overrides(attrs: dict[str, str]) -> dict[str, str]:
    """The caller's parameters: every attribute that is not a control attribute."""
    return {k: v for k, v in attrs.items() if k not in RESERVED_TEMPLATE_ATTRS}


def _run_pack_generator(
    entry,
    path: str,
    count: int,
    run: _Run,
    attrs: dict[str, str] | None = None,
    locale: str | None = None,
) -> list[str]:
    # The body gets a SEED and a stream identity, like every other sequence.
    #
    # It used to get neither, and the body's local sequences drew off the prng they were handed.
    # So a weighted pack column MOVED when an unrelated sequence was added in front of it, the
    # same pack in two columns drew alike, and with no stream identity the body could not be
    # planned over a column at all — which is why every whole-column pack went to this engine.
    #
    # The ROW is part of the salt when the body is being built for ONE row, and that is not a
    # detail: a pack that does not need the whole column is built per row, and handed a
    # column-wide seed at count 1 the body's own exact-layout machinery plans one slot and gives
    # it to one value, so every row draws the same.
    #
    # `run.per_row` is in the test, not the count alone. A count of one does not make a build
    # per-row: a pack that needs the WHOLE column, in a run of count="1", is a column-wide build
    # that happens to hold a single row. Salted there, this engine answered a config differently
    # from the streaming ones, which build such a body their own way and never salt it.
    # `absolute_row`, not `run.rows[0]`: a build whose positions ARE its rows carries no row
    # list at all, and reading one off it left a NESTED body — a pack naming a second pack —
    # without the row on its seed. The reference's inner body is seeded `…|domain|0`; this one
    # was seeded `…|domain`, and a column of e-mail addresses came out with one domain repeated.
    body_row = per_row.absolute_row(run, 0) if run.per_row and count == 1 else None
    # A repeat element keyed by a DRAWN key hands that key down as the column's seed.
    column_seed = run.column_seed if run.column_seed is not None else run.config.seed
    body_seed = f"{column_seed}|{run.column_stream_id or run.stream_id or ''}" + (
        "" if body_row is None else f"|{body_row}"
    )
    # The body is built over every population index the column reaches and read at each
    # position's own, exactly as the streaming engine resolves a body at the population index of
    # the cell it is asked for. Over the whole run that is just the run; under a filter it is the
    # parent's ranks, which keeps a body inside a `parent=` child or a `<mix>` case identical on
    # every engine and stable as the run grows.
    outer_pops = run.pops
    span = (
        count
        if outer_pops is None
        else max((per_row.pop_index(run, i) + 1 for i in range(count)), default=0)
    )
    # The body's `_total` and `_last` speak for the run, whatever span it is built over.
    run_total = run.total if run.total is not None else count
    # The body inherits whether it is inside a one-row build. The row is already folded into
    # `body_seed` above; a body that ALSO planned per row would draw from a stream the salt
    # never meant. The caller's column identity is folded in there too and stops at the body:
    # a pack the body names is seeded from its OWN sequence, `…|domain|0`, not the caller's.
    run = replace(
        per_row.redraw(run),
        config=replace(run.config, seed=body_seed),
        per_row=run.per_row,
        column_stream_id=None,
        column_seed=None,
        whole_run=False,
        total=run_total,
    )
    source = entry.generator
    body = _PACK_BODIES.get(source)
    if body is None:
        # A body holding <sequence> or <data> is composed; anything else is a lone <gen>.
        body = (
            config_builder.parse_pack_body(source)
            if "<sequence" in source or "<data" in source
            else config_builder.parse_gen_tag(source)
        )
        _PACK_BODIES[source] = body

    if isinstance(body, Gen):
        built = (
            _whole_column_single_body(body, span, run)
            if _body_needs_whole_column(run.packs, path, locale or run.config.locale)
            else _generate(body, span, run)
        )
    else:
        built = _run_pack_body(body, span, run, attrs)
    if outer_pops is None:
        return built
    return [built[p] if p < len(built) else "" for p in outer_pops[:count]]


def _body_needs_whole_column(packs: DataPacks, path: str, locale: str) -> bool:
    """Whether a pack generator apportions a share over the whole column (see the router)."""
    from . import router

    try:
        return router._needs_whole_column(packs, path, locale)
    except (ValueError, OSError):
        return False


def _whole_column_single_body(body: Gen, span: int, run: _Run) -> list[str]:
    """A lone ``<gen>`` body that apportions a share, built as the one-sequence body the
    streaming engine builds from it — one unnamed part of a sequence named ``value`` — so its
    deck is keyed the same (``value#p0``).

    The reference also hands that body an EMPTY inject, which leaves its ``${{value}}`` output
    unreplaced on every engine; this builds the value itself, which is what the pack asked for.
    """
    return _column_values(body, span, per_row.with_rows(run, "value#p0", list(range(span))))


def _run_pack_body(body, count: int, run: _Run, attrs: dict[str, str] | None) -> list[str]:
    """A composed pack body: its local sequences, then its output template, over ``count``."""
    overrides = param_overrides(attrs or {})
    total = run.total if run.total is not None else count
    # The built-ins first, as in any build: `_count` follows the body's own positions, `_total`
    # and `_last` speak for the run the body is part of.
    local: dict[str, list[str | None]] = {
        "_count": [str(i + 1) for i in range(count)],
        "_first": ["true" if i == 0 else "false" for i in range(count)],
        "_last": ["true" if i == total - 1 else "false" for i in range(count)],
        "_total": [str(total)] * count,
    }
    for spec in body.sequences:
        name = spec.name or ""
        # A caller attribute whose name matches this local sequence replaces it with a
        # constant column: `<gen type="template" value="common.internet.email"
        # domain="example.test"/>` is how a pack is parameterised. It consumes no prng,
        # so the rest of the body's deterministic stream is exactly where it would be.
        if name in overrides:
            local[name] = [overrides[name]] * count
            continue
        local.update(_materialize_local(spec, count, run, local))

    if body.validate is not None:
        _enforce_valid(body, local, count, run, overrides)

    return [
        interpolate.apply(body.output, run.config.inject, _row_lookup(local, row))
        for row in range(count)
    ]


def _materialize_local(
    spec: SequenceSpec, count: int, run: _Run, local
) -> dict[str, list[str | None]]:
    """One local sequence of a pack body, as the column or columns it contributes.

    A COMPOUND sequence contributes one column per field, named ``sequence.field`` — the same
    shape it has in a config, because the reference runs a pack body through the very sequence
    builder a config goes through. Every ``.tdc`` pack that ships is written this way.
    """
    name = spec.name or ""
    if spec.is_computed:
        return {
            name: [compute_row(name, spec.compute, i, _row_lookup(local, i)) for i in range(count)]
        }
    if spec.is_compound:
        assert spec.fields is not None
        # Declaration order off the shared prng: a pack body is a nested build with no stream
        # of its own, so the fields of one row draw one after another rather than each keying
        # itself — which is what pairs a given name with the surname beside it.
        by_field: dict[str, list[str]] = {}
        for member in spec.fields:
            # Through the COLUMN builder, not the raw dispatch: a body sequence is a column
            # like any other, and the builder is what takes the per-row path off its own stream.
            # Calling `_generate` here left every pack body drawing from the threaded prng while
            # the other four implementations drew per row, so this engine disagreed with the
            # streaming ones on every whole-column pack, at every count.
            by_field[member.name] = list(
                _column_values(member.gen, count, replace(run, stream_id=f"{name}.{member.name}"))
            )
        # After every field exists, never during: a group's members must all be there before
        # the constraint between them means anything.
        if spec.distinct_groups:
            _enforce_distinct(spec, by_field, count, run, shared_prng=True)
        return {f"{name}.{member.name}": list(by_field[member.name]) for member in spec.fields}
    if spec.is_mix:
        assert spec.mix is not None
        # A `<mix percent>` is how a pack declares a share of its OWN — 60% of Spanish surnames
        # are two words. The '#switch' suffix is the key the streaming engine spells, and a pack
        # body is built there too: the two engines have to agree on the key or they disagree on
        # the value. Without this branch the sequence was not built at all and the assertion
        # below took the run down with a stack trace.
        mix_run = per_row.with_rows(run, f"{name}#switch", list(range(count)))
        return {name: list(_mix_values(spec.mix, count, mix_run, [False] * count))}
    assert spec.gen is not None
    # Keyed by its own name, exactly as a config's sequence is. Without this the body's
    # sequences had no stream of their own and no whole-column layout could fire inside one.
    # The column builder, for the reason given in the compound branch above.
    return {name: list(_column_values(spec.gen, count, replace(run, stream_id=name)))}


def _enforce_valid(pack, local, count: int, run: _Run, overrides: dict[str, str]) -> None:
    """Reject and redraw until the pack's ``<valid>`` predicate holds.

    Some identifiers have combinations that were never issued — a region code that does not exist,
    a date inside a national ID that never happened. Redrawing appends to the stream, so the
    result stays deterministic; the fuse is there because a constraint no draw can satisfy would
    otherwise hang the run rather than report itself.

    A PINNED sequence is never redrawn. A caller parameter replaces a local sequence with a
    constant, and redrawing it threw that constant away: a config asking for a particular base
    got values with nothing to do with it and no word of complaint. When the pin is all the guard
    reads there is nothing left to re-roll either, so the answer is fixed before the first attempt
    and saying so at once beats a hundred no-ops per row.
    """
    pinned = [s.name for s in pack.sequences if not s.is_computed and s.name in overrides]
    redrawable = any(not s.is_computed and s.name not in overrides for s in pack.sequences)

    for row in range(count):
        attempts = 0
        if not redrawable and not evaluate_predicate(pack.validate, _row_lookup(local, row)):
            named = ", ".join(f'{n}="{overrides[n]}"' for n in pinned) or "the pinned parameters"
            raise EngineError(
                f"pack generator <valid> rejects the value built from {named}, and every "
                "sequence the guard reads is pinned, so there is nothing left to redraw. Pass a "
                "value the pack accepts, or drop the parameter and let the pack draw its own."
            )
        while not evaluate_predicate(pack.validate, _row_lookup(local, row)):
            if attempts >= VALID_FUSE:
                raise EngineError(
                    f"pack generator <valid> constraint could not be satisfied for row {row} "
                    f"after {VALID_FUSE} attempts — the base cannot produce a valid value"
                )
            attempts += 1
            for spec in pack.sequences:
                if spec.is_computed or spec.name in overrides:
                    continue
                if spec.gen is None:
                    raise EngineError(
                        "pack generator <valid> requires simple <gen> base sequences; sequence "
                        f'"{spec.name}" is not supported'
                    )
                one = _finish(
                    _generate(spec.gen, 1, replace(run, per_row=True)),
                    spec.gen.attrs,
                    run.prng,
                    [False],
                )
                local[spec.name][row] = one[0]
            # Derived values follow their inputs, in declaration order.
            for spec in pack.sequences:
                if spec.is_computed:
                    local[spec.name][row] = compute_row(
                        spec.name, spec.compute, row, _row_lookup(local, row)
                    )


# ── rendering ───────────────────────────────────────────────────────────────────────────────


def _row_lookup(columns, row: int):
    """One row's view of the columns, shared by the interpolator and the compute layer."""

    def lookup(name: str) -> str | None:
        column = columns.get(name)
        if column is None:
            return None
        value = column[row]
        return "" if value is None else value

    return lookup


def _lists_at(lists, row: int):
    """Row ``row``'s view of the list columns, for the list functions — or nothing to read."""
    if not lists:
        return None

    def elements(name: str) -> list[str] | None:
        found = lists.get(name)
        return None if found is None else found(row)

    return elements


def _condition(expr: str, columns, row: int, lists=None) -> bool:
    """An ``if`` evaluated against one row.

    A column that has no value on this row reads as EMPTY rather than as missing, so a condition
    on a child column is false on the rows its parent did not select — which is what a config
    expects when it asks about a field that only some records have.
    """
    return as_condition(
        expr,
        lambda name: name in columns,
        lambda name: columns[name][row] if columns[name][row] is not None else "",
        _lists_at(lists, row),
    )


def _render_line(
    line: Line, columns, row: int, inject: str, each_info, pools=None, lists=None
) -> list[str]:
    """One line — or, with ``each="NAME"``, one line per element of that list or pool record.

    The OUTPUT LINES, each with its newline already attached. A list with nothing in it produces
    none at all: a customer with no orders leaves no blank row behind. A list is returned rather
    than one joined string so the caller can put a fixture BETWEEN the lines an each= produced —
    which is what <delimiter_line> is for, and what it silently failed to do.
    """
    if isinstance(line, Group):
        return each.render_group(
            line,
            row,
            inject,
            each_info,
            pools,
            _row_lookup(columns, row),
            lambda name: name in columns,
            _lists_at(lists, row),
        )
    list_name = None if line.each is None else line.each.strip()
    if list_name:
        return each.render(
            line,
            list_name,
            row,
            inject,
            each_info,
            pools,
            _row_lookup(columns, row),
            lambda name: name in columns,
            _lists_at(lists, row),
        )
    template = "".join(
        part.text
        for part in line.parts
        if part.if_expr is None or _condition(part.if_expr, columns, row, lists)
    )
    return [interpolate.apply(template, inject, _row_lookup(columns, row)) + "\n"]
