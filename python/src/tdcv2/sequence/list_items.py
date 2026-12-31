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
from ..lib.text import trim
from ..model.config import Branch, Case, CasePart, Gen, Item, Mix, SequenceSpec, Switch
from .composed import field_gens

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


def _longest_of(gen: Gen) -> int:
    """The most elements one generator puts in a row; one that does not repeat makes one."""
    parsed = repeat_gen.parse(gen.attrs)
    return 1 if parsed is None else parsed.max


def _longest_case(case: Case) -> int:
    part = next((p for p in case.parts if is_sole_part(case, p)), None)
    if part is None:
        return 1
    if part.gen is not None:
        return _longest_of(part.gen)
    if part.mix is not None:
        return _longest_mix(part.mix)
    return 1 if part.switch is None else _longest_switch(part.switch)


def _longest_mix(mix: Mix) -> int:
    return max(_longest_case(case) for case in mix.cases)


def _longest_switch(sw: Switch) -> int:
    values = [entry.value for entry in sw.entries]
    if sw.fallback is not None:
        values.append(sw.fallback)
    return max(_longest_case(value) for value in values)


def _longest_own(spec: SequenceSpec) -> int:
    """The most elements a row of this sequence's own value holds, whichever branch or case
    fills it."""
    gen = spec.gen if spec.gen is not None else sole_item(spec.items or [])
    if gen is not None:
        return _longest_of(gen)
    if spec.branches is not None:
        return max(_longest_of(branch.gen) for branch in spec.branches)
    if spec.mix is not None:
        return _longest_mix(spec.mix)
    return 1 if spec.switch_spec is None else _longest_switch(spec.switch_spec)


def longest_lists(
    specs: Iterable[SequenceSpec], pools: Mapping[str, list[SequenceSpec]]
) -> dict[str, int]:
    """Every list the rows hold, by the name they read it under, with the most elements a row of
    it can have: a column's own value, its named fields, and the lists of the member a reference
    took. In the order they are declared. ``pools`` has the columns of each pool's members.
    """
    lists: dict[str, int] = {}
    for spec in specs:
        if spec.row_pool is not None or not spec.name:
            continue
        if spec.gen is not None and spec.gen.type == "pool":
            members = pools.get(trim(spec.gen.attrs.get("value") or ""), [])
            for path, most in longest_lists(members, pools).items():
                lists[f"{spec.name}.{path}"] = most
            continue
        if spec_holds_list(spec):
            lists[spec.name] = _longest_own(spec)
        for field, gen in field_gens(spec).items():
            if list_separator(gen) is not None:
                lists[f"{spec.name}.{field}"] = _longest_of(gen)
    return lists
