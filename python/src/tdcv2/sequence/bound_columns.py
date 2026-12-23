"""The columns a cell answers to: move the cell to another row and it no longer fits there.

A config-level ``<uniq>`` makes its records unique by trading values between rows. A ``<switch>``
answers the subject of its own row, so it may only trade with rows of the same subject — and so
does a ``<switch>`` nested in a ``<case>``, a ``<data>`` there that prints a column, and a pack
address that names one: ``person.${{Gender}}.firstName`` moved to another row is a man's name
beside ``female``. Only the first of the four used to be asked about.
"""

from __future__ import annotations

from collections.abc import Callable, Mapping

from ..format.interpolate import DEFAULT_INJECT, names_in
from ..model.config import Case, Gen, Mix, SequenceSpec, Switch


def bound_columns(spec: SequenceSpec | None, inject: str) -> list[str]:
    """The names, in the order the spec reads them, without repeats."""
    found: dict[str, None] = {}
    if spec is None:
        return []

    def in_gen(gen: Gen | None) -> None:
        if gen is not None and gen.type == "template":
            found.update(dict.fromkeys(names_in(gen.attrs.get("value", ""), DEFAULT_INJECT)))

    def in_mix(mix: Mix | None) -> None:
        for case in [] if mix is None else mix.cases:
            in_case(case)

    def in_switch(sw: Switch | None) -> None:
        if sw is None:
            return
        found[sw.on] = None
        for entry in sw.entries:
            in_case(entry.value)
        in_case(sw.fallback)

    def in_case(case: Case | None) -> None:
        for part in [] if case is None else case.parts:
            in_gen(part.gen)
            in_mix(part.mix)
            in_switch(part.switch)
            if part.text is not None:
                found.update(dict.fromkeys(names_in(part.text, inject)))

    in_switch(spec.switch_spec)
    in_mix(spec.mix)
    in_gen(spec.gen)
    for item in spec.items or []:
        in_gen(item.gen)
    for branch in spec.branches or []:
        in_gen(branch.gen)
    return list(found)


def bound_columns_of_group(
    members: list[str],
    by_name: Mapping[str | None, SequenceSpec],
    is_column: Callable[[str], bool],
    inject: str,
) -> list[str]:
    """The columns a ``<uniq>`` group's members answer to. Empty when every member is a plain
    draw, and then every row may trade with every other."""
    found: dict[str, None] = {}
    for name in members:
        found.update(dict.fromkeys(bound_columns(by_name.get(name), inject)))
    return [name for name in found if is_column(name)]
