"""The columns a cell answers to: move the cell to another row and it no longer fits there.

``uniq`` makes its records unique by trading values between rows. A ``<switch>`` answers the
subject of its own row, so it may only trade with rows of the same subject — and so does a
``<switch>`` nested in a ``<case>``, a ``<data>`` there that prints a column, and every generator
that reads one: ``person.${{Gender}}.firstName`` moved to another row is a man's name beside
``female``, and a number drawn around ``mean="Base"`` is drawn around the Base of a row it no
longer stands on.

The conditions of ``if=`` are not here: a branch tests its row, and a group takes only the rows
where the branch gave a value.
"""

from __future__ import annotations

import re
from collections.abc import Callable, Iterator

from ..format.interpolate import DEFAULT_INJECT, names_in
from ..model.config import Case, Gen, Mix, SequenceSpec, Switch
from ..stats.dist_params import expression_params

#: Is there a column of this name?
IsColumn = Callable[[str], bool]


def bound_columns(spec: SequenceSpec | None, inject: str, is_column: IsColumn) -> list[str]:
    """The names, in the order the spec reads them, without repeats."""
    found: dict[str, None] = {}
    if spec is None:
        return []

    def in_gen(gen: Gen | None) -> None:
        if gen is not None:
            found.update(dict.fromkeys(columns_read_by(gen, is_column)))

    def in_mix(mix: Mix | None) -> None:
        if mix is None:
            return
        # The flag says which case the row took, so the case stays beside it.
        found[(mix.flag or "").strip()] = None
        for case in mix.cases:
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
    return [name for name in found if is_column(name)]


#: The attributes that hold an expression over the columns of the row, whatever the type.
_EXPRESSIONS = ("expr", "filter", "missing_when")


def columns_read_by(gen: Gen, is_column: IsColumn) -> list[str]:
    """The columns one generator reads on its row, and the flag column that describes its value."""
    attrs = gen.attrs
    found: list[str] = []
    if gen.type == "template":
        found += [n for n in names_in(attrs.get("value", ""), DEFAULT_INJECT) if is_column(n)]
    parameters = expression_params(attrs) if "distribution" in attrs else []
    for name in (*parameters, *_EXPRESSIONS):
        found += _columns_in(attrs.get(name) or "", is_column)
    # `plus="Term days"` names its column first, and `plus="3 days"` names none.
    if "of" in attrs:
        found += _columns_in(attrs["of"], is_column)
        found += _columns_in(attrs.get("plus") or "", is_column)
    flag = (attrs.get("anomaly_flag") or "").strip()
    if is_column(flag):
        found.append(flag)
    return found


_QUOTED = re.compile(r"\"[^\"]*\"|'[^']*'")
_NAME = re.compile(r"[^\W\d]\w*(?:\.[^\W\d]\w*)*")


def _columns_in(expression: str, is_column: IsColumn) -> Iterator[str]:
    """The columns an expression names: ``Doctor.dept``, and ``Gender`` of a ``Gender.Male``."""
    for word in _NAME.findall(_QUOTED.sub(" ", expression)):
        name = word
        while not is_column(name) and "." in name:
            name = name.rpartition(".")[0]
        if is_column(name):
            yield name
