"""Group pools — ``<pool per="Day">``, ``<pool renew="…">`` — one table shared by a GROUP of rows.

A per-row pool builds a table for every row. A group pool builds one for every group of rows and
hands the same table to each row in the group: the doctors on duty on a given day, the stock on
the shelf until the next delivery. Everything a row does with a per-row pool — ``each``,
``G.field`` as a list, ``G._length`` — goes through ``RowPoolAccess.table_at(row)``, so a group
pool is that access with a different answer to "which table": the table of the row's group.

── Which group a row is in ──────────────────────────────────────────────────────────────────────

    per="Day"     the row's Day. Rows with the same Day share a table wherever they are in the
                  run, so the table is keyed by the value itself: ``<seed>#pool:<Name>#=<value>``.
                  A blank Day is no group: the row reads nothing from the pool.
    renew="cond"  the last row at or above this one where ``cond`` holds; row 1 always starts a
                  group. Keyed by that row: ``<seed>#pool:<Name>#<row>``, counted from 1 — the
                  seed a per-row pool would use for the group's first row.

── Why no pass over the run first ───────────────────────────────────────────────────────────────

The group of row r under ``renew=`` is found by walking back from r to the row that started it.
Walking forward, which every engine does, that is one evaluation of the condition per row,
because the previous row's answer is kept. A ``--jobs`` worker starting in the middle of a group
walks back once to find where the group began. The groups are the same as a pass that stored
every boundary would find, without the pass and without the list.
"""

from __future__ import annotations

from collections.abc import Callable

from ..date.kept import as_printed
from ..expr.evaluate import Lists
from ..expr.match_key import match_key
from ..generators import date_offset as date_offset_gen
from ..lib.text import trim
from ..model.config import GroupLifetime, RowPoolSpec
from ..prng import seekable
from ..sequence import pool as pool_mod
from ..sequence.instants import RowPoolDates
from ..sequence.row_pool_count import ROW_POOL_MAX_MEMBERS
from .row_pool import RowPoolAccess, RowPoolError, TableBuilder, row_pool_seed

#: Which group a row is in: ``("value", "Mon", None)`` under ``per=``, ``("row", 4, None)`` — the
#: row its group started on, from 0 — under ``renew=``; ``None`` for a row with no group. The third
#: is the date a member measures from under ``per=``, when one does: two branches of the key may
#: print one text for two dates (``DD/MM/YYYY`` and ``MM/DD/YYYY``), and each row measures from its
#: own.
GroupKey = tuple[str, "str | int", date_offset_gen.Instant]


def group_pool_seed(seed: str, name: str, key: GroupKey) -> str:
    """The seed a group's table is drawn from. Part of the cross-language contract."""
    kind, at, _ = key
    if kind == "value":
        return f"{seed}#pool:{name}#={at}"
    assert isinstance(at, int)
    return row_pool_seed(seed, name, at)


class GroupPoolAccess(RowPoolAccess):
    """Row by row access to a group pool: the per-row access, plus whether a row starts a group.

    ``read`` and ``holds`` answer for the row's columns, as the per-row access reads them: only
    those declared above the pool. The last group's table is kept, so the rows of one group build
    it once.
    """

    __slots__ = (
        "_cached_key",
        "_dated",
        "_holds",
        "_lifetime",
        "_walked_row",
        "_walked_start",
    )

    def __init__(
        self,
        spec: RowPoolSpec,
        lifetime: GroupLifetime,
        seed: str,
        above: list[str],
        read: Callable[[str, int], str | None],
        holds: Callable[[str, int], bool],
        instants_of: Callable[[str], date_offset_gen.Instants | None] | None,
        lists: dict[str, Callable[[int], list[str]]],
        build: TableBuilder,
        max_members: int,
        fields: list[str],
        list_fields: frozenset[str],
        dates: RowPoolDates,
    ) -> None:
        # A per-Day pool's members see the day and nothing else of the row: the rows of the group
        # differ in every other column, and the table is the group's, not one row's. That includes
        # what the day drew and the time it does not print.
        visible = [lifetime.column] if lifetime.kind == "per" else above
        super().__init__(
            spec,
            seed,
            visible,
            read,
            instants_of,
            lists,
            build,
            max_members,
            fields,
            list_fields,
            dates,
        )
        self._lifetime = lifetime
        self._holds = holds
        self._cached_key: GroupKey | None = None
        # `renew=`: the row its group started on, remembered for the next row.
        self._walked_row = -1
        self._walked_start = 0
        # `per=`: the last row's date, which every field of the row asks about.
        self._dated: tuple[int, date_offset_gen.Instant] = (-1, None)

    def materialize(self, count: int) -> list[pool_mod.PoolTable]:
        """Every row's table, in row order; the rows of one group share their table object."""
        built = [self.table_at(row) for row in range(count)]
        self._built = built
        return built

    def table_at(self, row: int) -> pool_mod.PoolTable:
        if self._built is not None:
            if row < len(self._built):
                return self._built[row]
            return _empty(self._spec.name)
        key = self._key_at(row)
        if key is None:
            return _empty(self._spec.name)
        if self._cached is not None and self._cached_key == key:
            return self._cached
        table = self._make_group(key, row)
        self._cached, self._cached_key = table, key
        return table

    def renewed_at(self, row: int) -> bool:
        """True on a row whose group differs from the row before it's, and on row 1 with a group.

        Under ``renew=`` asked of the row itself, not by comparing two keys: that would walk back
        to the previous row's group start and spoil the forward walk ``_start_of`` keeps.
        """
        lifetime = self._lifetime
        if lifetime.kind == "renew":
            return row == 0 or self._holds(lifetime.expr, row)
        before = None if row == 0 else self._key_at(row - 1)
        key = self._key_at(row)
        return key is not None and key != before

    def _start_of(self, row: int) -> int:
        """The row the group of ``row`` started on: the last one at or above it where the
        condition holds, row 0 always."""
        expr = self._lifetime.expr

        def starts(r: int) -> bool:
            return r == 0 or self._holds(expr, r)

        if row == self._walked_row:
            return self._walked_start
        if row == self._walked_row + 1:
            start = row if starts(row) else self._walked_start
        else:
            start = row
            while not starts(start):
                start -= 1
        self._walked_row = row
        self._walked_start = start
        return start

    def _key_at(self, row: int) -> GroupKey | None:
        lifetime = self._lifetime
        if lifetime.kind == "renew":
            return ("row", self._start_of(row), None)
        value = self._read(lifetime.column, row)
        if value is None or value == "":
            return None
        return ("value", value, self._printed_date(lifetime.column, row, value))

    def _printed_date(self, column: str, row: int, text: str) -> date_offset_gen.Instant:
        """The date a member measures from: the one the row's Day prints, and nothing it does not.

        The rows of a day share a table because they print the same Day, and each may have drawn a
        time of its own that the cell does not show.
        """
        if self._instants_of is None or column not in self._dates.read:
            return None
        seen, date = self._dated
        if seen == row:
            return date
        kept = self._instants_of(column)
        drawn = None if kept is None else date_offset_gen.instant_at(kept, row)
        date = drawn if drawn is None or drawn == date_offset_gen.NO_DATE else as_printed(drawn)
        if date is None and drawn is not None:
            raise RowPoolError(
                f'pool "{self._spec.name}" on row {row + 1}: "{text}" in column "{column}" does '
                f"not print a whole date, and every row that prints the same {column} shares this "
                "table. Print the year in four digits, the month and the day: "
                'format="YYYY-MM-DD".'
            )
        self._dated = (row, date)
        return date

    def _size_of(self, key: GroupKey, table_seed: str) -> int:
        """How many members the group gets — the per-row rule, read on the group's first row."""
        count = self._spec.count
        if count is None:
            return 0
        if count.kind == "fixed":
            return count.n
        if count.kind == "range":
            return count.lo + seekable.next_int(table_seed, "pool-size", 0, count.hi - count.lo + 1)
        # A column count is refused with per= (TDC318), so the key here is a row.
        row = key[1] if key[0] == "row" else 0
        assert isinstance(row, int)
        text = trim(self._read(count.column, row) or "")
        if text == "":
            return 0
        if text.isascii() and text.isdigit() and int(text) <= ROW_POOL_MAX_MEMBERS:
            return int(text)
        raise RowPoolError(
            f'pool "{self._spec.name}" on row {row + 1}: "{text}" in column "{count.column}" is '
            f"not a whole number from 0 to {ROW_POOL_MAX_MEMBERS}."
        )

    def _make_group(self, key: GroupKey, row: int) -> pool_mod.PoolTable:
        spec = self._spec
        table_seed = group_pool_seed(self._seed, spec.name, key)
        # The row the members read: the group's first row under renew=, any row of the day under
        # per= (they all hold the same day).
        read_row = key[1] if key[0] == "row" else row
        assert isinstance(read_row, int)
        size = self._size_of(key, table_seed)
        columns = self._row_columns(read_row)
        if self._lifetime.kind == "per" and self._lifetime.column in columns[1]:
            columns[1][self._lifetime.column] = key[2]
        try:
            return self._build(spec, size, table_seed, columns)
        except pool_mod.PoolUniqError as error:
            raise RowPoolError(f'pool "{spec.name}" on row {read_row + 1}: {error}') from None


def _empty(name: str) -> pool_mod.PoolTable:
    return pool_mod.PoolTable(name, 0, [], {})


def group_member_at(
    ref_name: str,
    pool_name: str,
    expression: str,
    access: RowPoolAccess,
    seed: str,
    has: Callable[[str], bool],
    read: Callable[[str, int], str | None],
    lists_at: Callable[[int], Lists | None],
) -> Callable[[int], tuple[pool_mod.PoolTable, int] | None]:
    """A reference to a group pool: row ``i`` takes one member of ITS GROUP's table.

    The pick is the ordinary one — ``filter=`` and all — over the table the row's group has, so a
    patient seen on Monday gets one of Monday's doctors. The answer is the table and the member's
    place in it, for :func:`member_text` and :func:`member_items` to read a field of. The filter's
    buckets are built once per table, and the last row's member is kept, because a row reads every
    field of the same member. A row with no group, or a group with no members, has none.
    """
    picker_table: list[pool_mod.PoolTable | None] = [None]
    equality: list[tuple[str, str] | None] = [None]
    buckets: list[dict[str, list[int]] | None] = [None]
    last_row = [-1]
    last: list[tuple[pool_mod.PoolTable, int] | None] = [None]

    def candidates(table: pool_mod.PoolTable, row: int) -> list[int]:
        if not expression:
            return list(range(table.count))
        if table is not picker_table[0]:
            found = pool_mod.parse_equality_filter(expression, table, has)
            equality[0] = found
            buckets[0] = pool_mod.bucket_by_field(table, found[0]) if found else None
            picker_table[0] = table
        eq, bucket = equality[0], buckets[0]
        if eq and bucket is not None:
            wanted = (read(eq[1], row) if has(eq[1]) else "") or ""
            eligible = bucket.get(match_key(wanted), [])
            detail = f' ({eq[1]}="{wanted}")'
        else:
            seen: dict[str, str] = {}
            eligible = pool_mod.eligible_members(
                expression,
                table,
                lambda n: (read(n, row) or "") if has(n) else None,
                seen,
                lists_at(row),
            )
            detail = pool_mod.row_values_detail(seen)
        if not eligible:
            raise ValueError(pool_mod.no_candidate_message(pool_name, expression, row, detail))
        return eligible

    def member_at(row: int) -> tuple[pool_mod.PoolTable, int] | None:
        if row != last_row[0]:
            table = access.table_at(row)
            if table.count < 1:
                last[0] = None
            else:
                eligible = candidates(table, row)
                slot = seekable.next_int(seed, pool_mod.ref_stream(ref_name), row, len(eligible))
                last[0] = (table, eligible[slot] if slot < len(eligible) else 0)
            last_row[0] = row
        return last[0]

    return member_at


def member_text(member: tuple[pool_mod.PoolTable, int] | None, field: str) -> str | None:
    """One field of the member a row took; ``None`` for a row that took none."""
    if member is None:
        return None
    table, m = member
    column = table.columns.get(field, [])
    return column[m] if m < len(column) else ""


def member_items(member: tuple[pool_mod.PoolTable, int] | None, field: str) -> list[str]:
    """The elements of a list field of the member a row took; none for a row that took none."""
    if member is None:
        return []
    table, m = member
    items = table.lists.get(field)
    return [] if items is None else items(m)


def member_instant(
    member: tuple[pool_mod.PoolTable, int] | None, field: str
) -> date_offset_gen.Instant:
    """The date a field of the member a row took was printed from."""
    return None if member is None else member[0].instant(field, member[1])
