"""``each="NAME"`` on a ``<line>`` — one output line per element of a list or record of a pool.

Shared by the in-memory and the streaming engine, which used to carry a copy each. Both copies
asked a ``<data if=…>`` once per ROW, so a condition naming the element — ``_item``, or the list
itself — saw the row instead; the reference asks it once per element, with the element in scope.

The walked name is a list (a ``repeat=`` sequence), a pool, or a per-row pool — which walks THIS
row's members. A list element overlays the name itself; a pool record overlays every field as
``Pool.field``, nested records included (``Doctors.dept.name``), since the pool table publishes
them under those paths. The line's own
``if=`` is asked of each element too, and the positions — ``Pool._item``, ``Pool._first``,
``Pool._last`` — are counted over the elements it KEEPS: ``_last`` is the last line printed, which
is what a JSON array needs to know before its comma, whatever the filter dropped after it.
"""

from __future__ import annotations

from collections.abc import Callable, Iterable
from typing import NamedTuple

from ..expr import as_condition
from ..expr.evaluate import Lists
from ..format import interpolate
from ..generators import repeat as repeat_gen
from ..lib.text import trim
from ..model.config import Group, SequenceSpec
from .row_pool import RowPoolAccess

#: One printed element: its names with their text, and the elements of those that are lists.
Overlay = tuple["dict[str, str]", "dict[str, Callable[[], list[str]]]"]


class EachList(NamedTuple):
    """What a line needs to know to walk a list and number its elements."""

    separator: str
    #: The most elements a row can hold — the room its keys take in a row's block.
    max: int


def each_lists(sequences: Iterable[SequenceSpec]) -> dict[str, EachList]:
    """The repeating sequences, by name. A name that is not here is not a list.

    A sequence repeats through its one generator or through the ``<gen if=…>`` branches it has.
    Branches may disagree about how many they repeat, and the largest is what a lane has to fit;
    the separator is the first one a branch declares — the validator checks that they agree.
    """
    out: dict[str, EachList] = {}
    for spec in sequences:
        gens = [spec.gen] if spec.gen is not None else [b.gen for b in spec.branches or []]
        repeats = [r for r in (repeat_gen.parse(gen.attrs) for gen in gens) if r is not None]
        if repeats and spec.name:
            out[spec.name] = EachList(repeats[0].separator, max(r.max for r in repeats))
    return out


def render(
    line,
    name: str,
    row: int,
    inject: str,
    each_info,
    pools,
    value: Callable[[str], str | None],
    has: Callable[[str], bool],
    lists: Lists | None = None,
) -> list[str]:
    """The output lines of one ``each`` line on one row, each with its newline attached."""
    out = []
    for overlay in _overlays(name, line.if_expr, row, each_info, pools, value, has, lists):
        look, known, inner = _views(overlay, value, has, lists)
        template = "".join(
            part.text for part in line.parts if _holds(part.if_expr, look, known, inner)
        )
        out.append(interpolate.apply(template, inject, look) + "\n")
    return out


def render_group(
    group,
    row: int,
    inject: str,
    each_info,
    pools,
    value: Callable[[str], str | None],
    has: Callable[[str], bool],
    lists: Lists | None = None,
) -> list[str]:
    """``<group>``: its lines and groups, once per element it walks — or once, or not at all.

    With ``each`` the items print once per element of a list or record of a pool, with that
    element in scope for every one of them, so an inner ``each`` can keep the doctors of the
    department being printed (``Doctors.dept.id == Depts.id``). Without it, ``if`` decides all of
    them at once, in the scope around the group.
    """
    name = trim(group.each or "")
    if name:
        overlays = _overlays(name, group.if_expr, row, each_info, pools, value, has, lists)
    else:
        overlays = [({}, {})] if _holds(group.if_expr, value, has, lists) else []
    out: list[str] = []
    for overlay in overlays:
        look, known, inner = _views(overlay, value, has, lists)
        for item in group.items:
            out.extend(render_item(item, row, inject, each_info, pools, look, known, inner))
    return out


def render_item(
    item,
    row: int,
    inject: str,
    each_info,
    pools,
    value: Callable[[str], str | None],
    has: Callable[[str], bool],
    lists: Lists | None = None,
) -> list[str]:
    """One line or group inside a group, in the scope the groups around it put in place."""
    if isinstance(item, Group):
        return render_group(item, row, inject, each_info, pools, value, has, lists)
    name = None if item.each is None else trim(item.each)
    if name:
        return render(item, name, row, inject, each_info, pools, value, has, lists)
    if not _holds(item.if_expr, value, has, lists):
        return []
    template = "".join(part.text for part in item.parts if _holds(part.if_expr, value, has, lists))
    return [interpolate.apply(template, inject, value) + "\n"]


def _overlays(
    name: str,
    keep: str | None,
    row: int,
    each_info,
    pools,
    value: Callable[[str], str | None],
    has: Callable[[str], bool],
    lists: Lists | None = None,
) -> list[Overlay]:
    """One overlay per element printed, positions included, after ``keep`` has dropped some."""
    candidates: list[Overlay] = []
    table = None if has(name) else (pools or {}).get(name)
    # A per-row pool walks THIS row's table. Its keys get a block of `max_members` per row, so
    # they stay unique over the run however many members each row drew — gaps where a row drew
    # fewer, exactly as a list's lane does.
    key_base = 0
    if isinstance(table, RowPoolAccess):
        key_base = row * table.max_members
        table = table.table_at(row)
    if table is not None:
        for m in range(table.count):
            overlay = {"_item": str(m + 1), "_item_id": str(key_base + m + 1)}
            for field in table.fields:
                overlay[f"{name}.{field}"] = table.columns[field][m]
            # A field that is itself a list is THIS member's list.
            own = {
                f"{name}.{field}": lambda items=items, m=m: items(m)
                for field, items in table.lists.items()
            }
            candidates.append((overlay, own))
    else:
        spec = each_info.get(name)
        separator = repeat_gen.DEFAULT_SEPARATOR if spec is None else spec.separator
        elements = repeat_gen.split(value(name) or "", separator)
        # Lanes: two repeating sequences write into the same child table, so each gets its own
        # slice of every card's key block rather than sharing one counter.
        lane = 0
        stride = 0
        for other, info in each_info.items():
            if other == name:
                lane = stride
            stride += info.max
        if stride == 0:
            stride = len(elements)
        for k, element in enumerate(elements):
            candidates.append(
                (
                    {
                        name: element,
                        "_item": str(k + 1),
                        "_item_id": str(repeat_gen.item_key(row + 1, k + 1, lane, stride)),
                    },
                    {},
                )
            )

    kept = [o for o in candidates if _holds(keep, *_views(o, value, has, lists))]
    return [
        (
            {
                **overlay,
                f"{name}._item": str(k + 1),
                f"{name}._first": "true" if k == 0 else "false",
                f"{name}._last": "true" if k == len(kept) - 1 else "false",
            },
            own,
        )
        for k, (overlay, own) in enumerate(kept)
    ]


def _views(laid: Overlay, value, has, lists: Lists | None = None):
    """The scope around, with one element's names laid over it.

    A name the element lays over is one member's value, no longer the row's list: ``count``
    inside an ``each`` over the pool reads that member's text, or its own list when the field
    holds one.
    """
    overlay, own = laid

    def look(n: str) -> str | None:
        return overlay[n] if n in overlay else value(n)

    def known(n: str) -> bool:
        return n in overlay or has(n)

    def inner(n: str) -> list[str] | None:
        if n in overlay:
            items = own.get(n)
            return None if items is None else items()
        return None if lists is None else lists(n)

    return look, known, inner


def _holds(expression: str | None, look, known, lists: Lists | None = None) -> bool:
    if expression is None:
        return True
    return as_condition(expression, known, lambda n: look(n) or "", lists)
