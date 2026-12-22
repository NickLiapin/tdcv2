"""A list column's elements, beside its joined text.

A list cell is stored as text joined with its separator, because that is what a line prints. The
list functions of an expression — ``sum``, ``count``, ``at`` — want the elements: ``sum(Prices)``
over the text adds up one string, and ``count(Prices)`` is 1 whatever the row holds. So a column
that can hold a list says so (an entry in the engine's ``lists``), and those functions read the
elements; everything else still reads the text.

The rule: a value is a list when the ONE ``<gen>`` that made the whole of it repeats. A value put
together from several parts is a text. In a column where one branch or ``<case>`` makes a list and
another a single value, the single value is a list of one — whatever commas it holds.

A per-row pool's fields carry their exact elements from the table itself (see
``engine/row_pool.py``). A ``repeat=`` column can only split its own text — an element holding its
separator is two elements here, as it always was in a printed list.

Elements are worked out when an expression asks for them, never while the column is built.
"""

from __future__ import annotations

from collections.abc import Callable, Iterable, Mapping

from ..generators import repeat as repeat_gen
from ..model.config import Branch, Case, CasePart, Gen, Item, Mix, SequenceSpec, Switch

#: A row's elements.
Items = Callable[[int], "list[str]"]

#: A row's cell.
Cell = Callable[[int], "str | None"]


def list_separator(gen: Gen) -> str | None:
    """The separator a generator joins its list with; ``None`` when it makes one value."""
    parsed = repeat_gen.parse(gen.attrs)
    return None if parsed is None else parsed.separator


def items_of_cell(cell: str | None, separator: str | None) -> list[str]:
    """The elements in a cell. An empty cell, or none, is an empty list."""
    if not cell:
        return []
    return [cell] if separator is None else repeat_gen.split(cell, separator)


def items_by(cell_at: Cell, separator_at: Callable[[int], str | None]) -> Items:
    """The elements of a column, each row's list cut at the separator that row has."""
    return lambda row: items_of_cell(cell_at(row), separator_at(row))


def gen_items(gen: Gen | None, cell_at: Cell) -> Items | None:
    """The elements of a column ``gen`` alone made, or ``None`` when ``gen`` does not repeat."""
    separator = None if gen is None else list_separator(gen)
    return None if separator is None else items_by(cell_at, lambda _row: separator)


def sole_item(items: list[Item]) -> Gen | None:
    """The generator that makes the whole of a composed sequence's own value, when there is just
    one."""
    parts = [
        i for i in items if i.field is None and i.constant_name is None and (i.gen or i.text != "")
    ]
    return parts[0].gen if len(parts) == 1 else None


def is_sole_part(case: Case, part: CasePart) -> bool:
    """Is ``part`` the whole of its case's value? A ``<data>`` with no text adds nothing to it."""
    return part.text is None and all(other is part or other.text == "" for other in case.parts)


def case_holds_list(case: Case) -> bool:
    """Can a row this case fills hold a list?"""
    part = next((p for p in case.parts if p.text is None), None)
    if part is None or not is_sole_part(case, part):
        return False
    if part.gen is not None:
        return list_separator(part.gen) is not None
    if part.mix is not None:
        return mix_holds_list(part.mix)
    return part.switch is not None and switch_holds_list(part.switch)


def mix_holds_list(mix: Mix) -> bool:
    return any(case_holds_list(case) for case in mix.cases)


def switch_holds_list(sw: Switch) -> bool:
    return any(case_holds_list(entry.value) for entry in sw.entries) or (
        sw.fallback is not None and case_holds_list(sw.fallback)
    )


def branches_hold_list(branches: list[Branch]) -> bool:
    return any(list_separator(branch.gen) is not None for branch in branches)


def spec_holds_list(spec: SequenceSpec) -> bool:
    """Can a row of this sequence's own value be a list? Its named fields are asked one by one."""
    gen = spec.gen if spec.gen is not None else sole_item(spec.items or [])
    if gen is not None:
        return list_separator(gen) is not None
    if spec.branches is not None:
        return branches_hold_list(spec.branches)
    if spec.mix is not None:
        return mix_holds_list(spec.mix)
    return spec.switch_spec is not None and switch_holds_list(spec.switch_spec)


def redrawn_items(
    before: Items, after: Cell, redrawn_at: Callable[[int], tuple[str | None] | None]
) -> Items:
    """A ``<distinct>`` member once its group settled it: a row the group left alone keeps its
    elements, and a row it drew again has the elements of the new draw.

    ``redrawn_at`` answers with the separator of that draw, in a tuple because a single value has
    none.
    """

    def items(row: int) -> list[str]:
        again = redrawn_at(row)
        return before(row) if again is None else items_of_cell(after(row), again[0])

    return items


def moved_items(
    before: Items, before_at: Cell, after_at: Cell, moved: Callable[[], Iterable[int]]
) -> Items:
    """A ``<uniq>`` member once its group moved its cells: the elements move with the cell.

    ``moved`` names the rows whose cells may have changed, in row order. Between them the column
    holds the same texts as before, so each row takes the elements of the first row, not taken
    yet, that held its text. Two equal texts are two equal cells, so which of the two is taken
    does not matter.
    """
    source: list[Mapping[int, int]] = []

    def items(row: int) -> list[str]:
        if not source:
            source.append(_source_rows(before_at, after_at, list(moved())))
        return before(source[0].get(row, row))

    return items


def _source_rows(before_at: Cell, after_at: Cell, rows: list[int]) -> dict[int, int]:
    holders: dict[str, list[int]] = {}
    for row in reversed(rows):
        holders.setdefault(before_at(row) or "", []).append(row)
    source: dict[int, int] = {}
    for row in rows:
        held = holders.get(after_at(row) or "")
        if held:
            source[row] = held.pop()
    return source
