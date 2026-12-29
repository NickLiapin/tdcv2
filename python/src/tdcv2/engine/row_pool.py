"""``<pool per="row">`` — a pool built again for every row, with that row's own number of members.

An order and its lines, a patient and their visits, a customer and their addresses: a record that
owns a list of records, each with several fields. A run-wide pool already builds such a record — a
member reads another pool, computes a formula, walks a date — but builds ONE table for the whole
run. This builds one per row, from the same body, by the same machinery
(``memory.build_pool_table``), so nothing a member may hold has to be learned twice.

── Why rows stay independent ────────────────────────────────────────────────────────────────────

Row r's table is drawn from ``<seed>#pool:<Name>#<r+1>`` and nothing else: no state carried from
the row before. That is what keeps a row seekable — row 900,000,000 builds its lines without the
rows before it — and so what lets the streaming engines and ``--jobs`` produce the bytes the
in-memory engine does.
"""

from __future__ import annotations

import re
from collections.abc import Callable

from ..generators import date_offset as date_offset_gen
from ..model.config import RowPoolSpec, SequenceSpec
from ..prng import seekable
from ..sequence import pool as pool_mod
from ..sequence.composed import field_gens
from ..sequence.instants import RowPoolDates
from ..sequence.list_items import list_separator, spec_holds_list
from ..sequence.row_pool_count import ROW_POOL_MAX_MEMBERS

# A number generator's `value="lo..hi"`, for the most members a column can size a row with.
_NUMBER_RANGE = re.compile(r"\s*[0-9]+\s*\.\.\s*([0-9]+)\s*")

#: The columns of the row a table is built inside: their text, the instant a date column kept
#: beside it, and the elements of a list column.
RowColumns = tuple[
    "dict[str, str | None]",
    "dict[str, date_offset_gen.Instant]",
    "dict[str, Callable[[int], list[str]]]",
]

#: Builds one row's table: the pool, its size, the row's seed, and the row's own columns.
TableBuilder = Callable[[RowPoolSpec, int, str, RowColumns], pool_mod.PoolTable]


class RowPoolError(RuntimeError):
    """A row whose pool cannot be built — the run-time refusals this construct has."""


def row_pool_seed(seed: str, name: str, row: int) -> str:
    """The seed row ``row`` (counted from 0) draws its table from. Part of the cross-language
    contract."""
    return f"{seed}#pool:{name}#{row + 1}"


def row_pool_size(spec: RowPoolSpec, seed: str, row: int, cell: Callable[[str], str | None]) -> int:
    """How many members row ``row`` gets.

    A range draws from the pool's own stream, keyed by the row, so the size of row 7 does not
    depend on how many rows were sized before it. A column is read as it stands on that row: a
    blank cell — ``missing=``, a parent that skipped the row — is no members, and anything that is
    not a whole number from 0 to the limit is refused with the row named, because guessing a size
    would print a list nobody asked for.
    """
    count = spec.count
    if count is None:
        return 0
    if count.kind == "fixed":
        return count.n
    if count.kind == "range":
        span = count.hi - count.lo + 1
        return count.lo + seekable.next_int(
            pool_mod.pool_seed(seed, spec.name), "pool-size", row, span
        )
    text = (cell(count.column) or "").strip()
    if text == "":
        return 0
    if text.isascii() and text.isdigit() and int(text) <= ROW_POOL_MAX_MEMBERS:
        return int(text)
    raise RowPoolError(
        f'pool "{spec.name}" on row {row + 1}: "{text}" in column "{count.column}" is not '
        f"a whole number from 0 to {ROW_POOL_MAX_MEMBERS}."
    )


def row_pool_fields(spec: RowPoolSpec, tables: dict[str, pool_mod.PoolTable]) -> list[str]:
    """The fields a per-row pool publishes, in declaration order.

    Worked out from its body rather than from a built table — a row with no members has no table
    to ask. The same rule the validator declares them by: a member's own name, a compound
    member's ``name.field``s, and for a member drawn from a run-wide pool that pool's fields under
    its name.
    """
    fields: list[str] = []
    for member in spec.sequences:
        if not member.name:
            continue
        if member.gen is not None and member.gen.type == "pool":
            table = tables.get((member.gen.attrs.get("value") or "").strip())
            for field in [] if table is None else table.fields:
                fields.append(f"{member.name}.{field}")
            continue
        fields.append(member.name)
        for field in _named_gens(member):
            fields.append(f"{member.name}.{field}")
    return fields


def row_pool_list_fields(
    spec: RowPoolSpec, tables: dict[str, pool_mod.PoolTable]
) -> frozenset[str]:
    """The fields that can hold a list on ONE member, by the names ``row_pool_fields`` gives
    them. Every field is a list over all the members."""
    lists: set[str] = set()
    for member in spec.sequences:
        if not member.name:
            continue
        if member.gen is not None and member.gen.type == "pool":
            table = tables.get((member.gen.attrs.get("value") or "").strip())
            if table is not None:
                lists.update(f"{member.name}.{field}" for field in table.lists)
            continue
        if spec_holds_list(member):
            lists.add(member.name)
        for field, gen in field_gens(member).items():
            if list_separator(gen) is not None:
                lists.add(f"{member.name}.{field}")
    return frozenset(lists)


def _named_gens(member: SequenceSpec) -> list[str]:
    """A compound member's named generators, in the order the body writes them."""
    if member.fields is not None:
        return [f.name for f in member.fields]
    return [item.field.name for item in member.items or [] if item.field is not None]


def row_pool_max_members(spec: RowPoolSpec, sequences: list[SequenceSpec]) -> int:
    """The most members a row can get.

    The fixed count, the top of the range, or — sized by a column — the top of that column's
    number range when its generator says one, and the limit otherwise. It only spaces out
    ``_item_id``, so an overestimate costs gaps in the keys and nothing else.
    """
    count = spec.count
    if count is None:
        return 0
    if count.kind == "fixed":
        return count.n
    if count.kind == "range":
        return count.hi
    sizer = next((s.gen for s in sequences if s.name == count.column), None)
    written = sizer.attrs.get("value") or "" if sizer is not None and sizer.type == "number" else ""
    top = _NUMBER_RANGE.fullmatch(written)
    return min(int(top.group(1)), ROW_POOL_MAX_MEMBERS) if top else ROW_POOL_MAX_MEMBERS


class RowPoolAccess:
    """Row by row access to a per-row pool: the table one row built, and the room keys leave it.

    The row's own columns are read through ``read``, ``instants_of`` and ``lists`` — only those in
    ``above``, the columns already declared when the pool was reached, so a column below can read
    the pool and the pool can never read it back. The last row's table is kept: a row reads its
    pool's fields several times, and building it once is the difference between one build per row
    and one per read. The in-memory engine builds every row up front instead (:meth:`materialize`).
    """

    __slots__ = (
        "_above",
        "_build",
        "_built",
        "_cached",
        "_cached_row",
        "_dates",
        "_instants_of",
        "_lists",
        "_printed",
        "_read",
        "_seed",
        "_spec",
        "fields",
        "list_fields",
        "max_members",
    )

    def __init__(
        self,
        spec: RowPoolSpec,
        seed: str,
        above: list[str],
        read: Callable[[str, int], str | None],
        instants_of: Callable[[str], date_offset_gen.Instants | None] | None,
        lists: dict[str, Callable[[int], list[str]]],
        build: TableBuilder,
        max_members: int,
        fields: list[str],
        list_fields: frozenset[str],
        dates: RowPoolDates,
    ) -> None:
        self._spec = spec
        self._seed = seed
        self._above = above
        self._read = read
        self._instants_of = instants_of
        self._lists = lists
        self._dates = dates
        #: What of a column's instant the members may know: all of it, unless many rows share them.
        self._printed: Callable[[date_offset_gen.Instant], date_offset_gen.Instant] | None = None
        self._build = build
        self._built: list[pool_mod.PoolTable] | None = None
        self._cached_row = -1
        self._cached: pool_mod.PoolTable | None = None
        #: The most members any row can have — the stride of ``_item_id`` in an ``each``.
        self.max_members = max_members
        #: The fields the row reads, ``Lines.<field>``, known before any row is built.
        self.fields = fields
        #: Those of them that can hold a list on one member.
        self.list_fields = list_fields

    @property
    def measured(self) -> frozenset[str]:
        """The fields a row measures a date from, through a reference to a group pool."""
        return self._dates.kept

    def materialize(self, count: int) -> list[pool_mod.PoolTable]:
        """Every row's table, built in row order and kept."""
        self._built = [self._make(row) for row in range(count)]
        return self._built

    def table_at(self, row: int) -> pool_mod.PoolTable:
        if self._built is not None:
            if row < len(self._built):
                return self._built[row]
            return pool_mod.PoolTable(self._spec.name, 0, [], {})
        if self._cached is not None and self._cached_row == row:
            return self._cached
        table = self._make(row)
        self._cached, self._cached_row = table, row
        return table

    def _make(self, row: int) -> pool_mod.PoolTable:
        spec = self._spec
        columns = self._row_columns(row)
        size = row_pool_size(spec, self._seed, row, columns[0].get)
        try:
            return self._build(spec, size, row_pool_seed(self._seed, spec.name, row), columns)
        except pool_mod.PoolUniqError as error:
            raise RowPoolError(f'pool "{spec.name}" on row {row + 1}: {error}') from None

    def _row_columns(self, row: int) -> RowColumns:
        """The columns of ``row`` a member may read.

        A date keeps its instant beside its text, so a member measuring from the row's date
        measures from the value and not from whatever format the row printed it in. A list keeps
        its elements, so a member that counts them counts the row's list and not one piece of
        text.
        """
        values = {name: self._read(name, row) for name in self._above}
        instants: dict[str, date_offset_gen.Instant] = {}
        if self._instants_of is not None:
            for name in self._above:
                # Asked only for a column some member measures from: a streaming one draws its row
                # again.
                kept = self._instants_of(name) if name in self._dates.read else None
                if kept is not None:
                    drawn = date_offset_gen.instant_at(kept, row)
                    instants[name] = self._printed(drawn) if self._printed else drawn
        lists: dict[str, Callable[[int], list[str]]] = {}
        for name in self._above:
            items = self._lists.get(name)
            if items is not None:
                # The same list on every member: the row has one.
                lists[name] = lambda _member, items=items: items(row)
        return values, instants, lists
