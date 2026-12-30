"""Which member of a pool a reference hands each row, alone or in a group."""

from __future__ import annotations

from collections.abc import Callable, Hashable, Mapping, Sequence

from ..expr.match_key import match_key
from ..prng import seekable
from ..sequence import pool as pool_mod
from ..sequence.pool_uniq import PickedRows, Picks, different_picks
from . import memory, per_row

_Columns = Mapping[str, list["str | None"]]
_Lists = Mapping[str, Callable[[int], list[str]]]


class Fellows:
    """The fields of a group's references, on the row being picked.

    ``filter="dept == Lead.dept"`` asks for the member ``Lead`` takes on this row, and while the
    group is being settled no column says that yet.
    """

    __slots__ = ("_refs", "picks")

    def __init__(self, refs: Sequence[Reference]) -> None:
        self._refs = {ref.name: (m, ref.table) for m, ref in enumerate(refs)}
        #: The members picked so far on the row, in the order of the references.
        self.picks: Sequence[int] = ()

    def _at(self, column: str) -> tuple[pool_mod.PoolTable, str, int] | None:
        name, _, field = column.partition(".")
        m, table = self._refs.get(name, (0, None))
        if table is None or field not in table.columns:
            return None
        return table, field, self.picks[m] if m < len(self.picks) else -1

    def has(self, column: str) -> bool:
        return self._at(column) is not None

    def text(self, column: str) -> str | None:
        """None for a name that is no field of a reference of the group."""
        at = self._at(column)
        if at is None:
            return None
        table, field, member = at
        return "" if member < 0 else table.columns[field][member]

    def items(self, column: str) -> list[str] | None:
        at = self._at(column)
        own = None if at is None else at[0].lists.get(at[1])
        if at is None or own is None:
            return None
        return [] if at[2] < 0 else own(at[2])


class Reference:
    """A reference to a pool, and what its ``filter=`` asks."""

    __slots__ = ("_all", "_buckets", "_equality", "filter", "name", "pool", "table")

    def __init__(
        self,
        name: str,
        pool: str,
        table: pool_mod.PoolTable,
        expression: str,
        is_column: Callable[[str], bool],
    ) -> None:
        self.name = name
        self.pool = pool
        self.table = table
        self.filter = expression
        self._all = list(range(table.count))
        self._equality = (
            pool_mod.parse_equality_filter(expression, table, is_column) if expression else None
        )
        self._buckets = pool_mod.bucket_by_field(table, self._equality[0]) if self._equality else {}

    def eligible(
        self, columns: _Columns, lists: _Lists, row: int, fellows: Fellows | None = None
    ) -> tuple[list[int], str]:
        """The members row ``row`` may draw from, all of them or what the filter leaves, and what
        the filter read there."""
        if not self.filter:
            return self._all, ""

        def text(name: str) -> str | None:
            fellow = None if fellows is None else fellows.text(name)
            if fellow is not None:
                return fellow
            return (columns[name][row] or "") if name in columns else None

        if self._equality is not None:
            wanted = text(self._equality[1]) or ""
            detail = f' ({self._equality[1]}="{wanted}")'
            return self._buckets.get(match_key(wanted), []), detail
        own = per_row.lists_at(lists, row)

        def items(name: str) -> list[str] | None:
            if fellows is not None and fellows.has(name):
                return fellows.items(name)
            return None if own is None else own(name)

        read: dict[str, str] = {}
        found = pool_mod.eligible_members(self.filter, self.table, text, read, items)
        return found, pool_mod.row_values_detail(read)

    def candidates(
        self, columns: _Columns, lists: _Lists, row: int, fellows: Fellows | None = None
    ) -> list[int]:
        """The same. Raises when there are none."""
        found, detail = self.eligible(columns, lists, row, fellows)
        if not found:
            raise ValueError(pool_mod.no_candidate_message(self.pool, self.filter, row, detail))
        return found

    def draw(
        self, seed: str, candidates: Sequence[int], row: int, attempt: int = 0, tag: str = "ed"
    ) -> int:
        """Draw one of ``candidates`` for ``row``, on the reference's own stream.

        Attempt 0 is the plain stream, so a reference in no group produces exactly what it always
        did. A repair draw is a NEW stream named for the attempt. Both names are part of the
        cross-language contract.
        """
        stream = pool_mod.ref_stream(self.name)
        if attempt:
            stream = f"{stream}#{tag}{attempt}"
        slot = seekable.next_int(seed, stream, row, len(candidates))
        return candidates[slot] if slot < len(candidates) else 0


def distinct_picks(
    refs: Sequence[Reference],
    masks: Sequence[Sequence[bool]],
    columns: _Columns,
    lists: _Lists,
    count: int,
    seed: str,
) -> dict[str, list[int]]:
    """``<distinct>`` around two or more references to the same pool.

    A record has no value of its own to compare — ``${{Doctor}}`` is not a string — so the group
    keeps its promise by IDENTITY: no two of its references hand one row the same member.
    Settled here, while the members are being picked, rather than on the finished columns: a
    column declared after the group must read the repaired value, not the one about to collide.

    A collision is not retried blindly. The candidate set is known, so the member is drawn again
    from the candidates this row has not already given away.
    """
    out = {ref.name: [-1] * count for ref in refs}
    fellows = Fellows(refs)
    for row in range(count):
        fellows.picks = picks = []
        for ref, mask in zip(refs, masks, strict=True):
            # A row this reference does not cover prints nothing, so it takes nothing:
            # counting it would let an absent column narrow a present one.
            if not mask[row]:
                picks.append(-1)
                continue
            candidates = ref.candidates(columns, lists, row, fellows)
            pick = ref.draw(seed, candidates, row)
            if pick in picks:
                free = [m for m in candidates if m not in picks]
                if not free:
                    raise memory.EngineError(
                        f"<distinct> across sequences: row {row} has no member left for "
                        f'"{ref.name}" — the sequences in this group have taken every candidate '
                        f"the pool offers. A group of {len(refs)} references needs "
                        f"{len(refs)} members to choose from."
                    )
                pick = ref.draw(seed, free, row, 1)
            picks.append(pick)
            out[ref.name][row] = pick
    return out


def uniq_picks(
    refs: Sequence[Reference],
    masks: Sequence[Sequence[bool]],
    columns: _Columns,
    lists: _Lists,
    count: int,
    seed: str,
) -> dict[str, list[int]]:
    """``<uniq>`` around two or more references to the same pool: no two ROWS take the same
    combination of members. A row that repeats an earlier one is handed other members, see
    ``sequence/pool_uniq.py``, and the fields follow for free: a field is a pure function of the
    member.
    """
    # As for scalars: only a row where every reference is absent has no combination, and an absent
    # one stays absent on its row.
    rows = [row for row in range(count) if any(mask[row] for mask in masks)]
    fellows = Fellows(refs)

    def draw(k: int, attempt: int) -> Picks | None:
        row = rows[k]
        fellows.picks = picks = []
        for ref, mask in zip(refs, masks, strict=True):
            if not mask[row]:
                picks.append(-1)
                continue
            if attempt == 0:
                among = ref.candidates(columns, lists, row, fellows)
            else:
                among = ref.eligible(columns, lists, row, fellows)[0]
            if not among:
                return None
            picks.append(ref.draw(seed, among, row, attempt, "uq"))
        return tuple(picks)

    def every(k: int) -> list[Picks]:
        row = rows[k]
        found: list[Picks] = [()]
        for ref, mask in zip(refs, masks, strict=True):
            longer: list[Picks] = []
            for picks in found:
                fellows.picks = picks
                among = ref.eligible(columns, lists, row, fellows)[0] if mask[row] else [-1]
                longer.extend((*picks, one) for one in among)
            found = longer
        return found

    # What a filter lets through depends on the columns it names, and on nothing else of the row.
    named = [[name for name in columns if name in ref.filter] for ref in refs]

    def kind(k: int) -> Hashable:
        row = rows[k]
        return tuple(
            tuple((columns[name][row], _items(lists, name, row)) for name in names)
            if mask[row]
            else None
            for names, mask in zip(named, masks, strict=True)
        )

    picks, placed = different_picks(PickedRows(len(rows), draw, every, kind))
    if placed < len(rows):
        label = " × ".join(ref.name for ref in refs)
        raise memory.EngineError(memory._uniq_group_message(label, len(rows), placed))
    out = {ref.name: [-1] * count for ref in refs}
    for m, ref in enumerate(refs):
        column = out[ref.name]
        for row, picked in zip(rows, picks, strict=True):
            column[row] = picked[m]
    return out


def _items(lists: _Lists, name: str, row: int) -> tuple[str, ...] | None:
    return tuple(lists[name](row)) if name in lists else None
