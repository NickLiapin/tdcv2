"""What a pack generator's body holds: every ``<gen>`` and ``<mix>`` in it, wherever it is written,
every text it interpolates, and every name such a text may use.

A ``<gen type="template">`` inside a ``<case>`` draws from the very same list as one at the top of a
sequence, and a ``percent=`` there keeps a share all the same. Each rule that used to walk the body
for itself missed a different shape, so there is one walk and every rule reads it.
"""

from __future__ import annotations

import re
from collections.abc import Iterator, Sequence
from itertools import chain
from typing import Any, NamedTuple

from ..lib.text import trim
from ..model.config import Case, CasePart, Gen, Mix, SequenceSpec, Switch
from ..parser.config_builder import attributes

#: The attributes of a ``<gen>`` that never name a column. Any other may: ``missing_when=``,
#: ``of=``, ``plus=``, and every parameter of a distribution, which takes an expression.
_OWN = frozenset({"type", "name", "value", "comment"})


def gens_of(spec: SequenceSpec) -> Iterator[Gen]:
    """Every ``<gen>``: a sequence's own, a field, a joined part, an ``if=`` branch, one in a
    ``<case>``."""
    if spec.gen is not None:
        yield spec.gen
    for field in spec.fields or ():
        yield field.gen
    for item in spec.items or ():
        gen = item.field.gen if item.field is not None else item.gen
        if gen is not None:
            yield gen
    for branch in spec.branches or ():
        yield branch.gen
    for part in _parts_of(spec):
        if part.gen is not None:
            yield part.gen


def mixes_of(spec: SequenceSpec) -> Iterator[Mix]:
    """Every ``<mix>``: the sequence itself, and one inside a ``<case>``."""
    if spec.mix is not None:
        yield spec.mix
    for part in _parts_of(spec):
        if part.mix is not None:
            yield part.mix


def switches_of(spec: SequenceSpec) -> Iterator[Switch]:
    """Every ``<switch>``: the sequence itself, and one inside a ``<case>``."""
    if spec.switch_spec is not None:
        yield spec.switch_spec
    for part in _parts_of(spec):
        if part.switch is not None:
            yield part.switch


def case_texts_of(spec: SequenceSpec) -> Iterator[str]:
    """Every ``<data>`` text written in a ``<case>``, which interpolates as the output does."""
    for part in _parts_of(spec):
        if part.text is not None:
            yield part.text


def field_names_in(node: Any) -> Iterator[str]:
    """Every name a ``<compute>`` or a ``<valid>`` tree asks for with ``<field name="…">``."""
    for child in node.content().element():
        opened, closed = child.openCloseElement(), child.selfClosingElement()
        element = opened or closed
        if element is None:
            continue
        if element.name.text == "field":
            name = attributes(element.attr()).get("name")
            if name is not None:
                yield name
        if opened is not None:
            yield from field_names_in(opened)


def column_texts_of(spec: SequenceSpec) -> list[str]:
    """Every text of a sequence that names columns as an expression does, without a marker."""
    texts = [spec.parent, *(branch.if_expr for branch in spec.branches or ())]
    if spec.compute is not None:
        texts.extend(field_names_in(spec.compute))
    texts.extend(switch.on for switch in switches_of(spec))
    for gen in gens_of(spec):
        texts.extend(value for key, value in gen.attrs.items() if key not in _OWN)
    return [text for text in texts if text is not None]


def mentions(text: str, name: str) -> bool:
    """Is ``name`` written in ``text`` as a word of its own?"""
    return name != "" and re.search(rf"(?<!\w){re.escape(name)}(?!\w)", text) is not None


def flags_of(gens: Iterator[Gen], mixes: Iterator[Mix]) -> Iterator[str]:
    """The names of the columns that say which rows were made anomalous."""
    for flag in chain((gen.attrs.get("anomaly_flag") for gen in gens), (mix.flag for mix in mixes)):
        if flag is not None and trim(flag):
            yield trim(flag)


class Names(NamedTuple):
    """The names an interpolation may use, and the fields of the sequences that are only fields."""

    #: Every name a text may print.
    known: set[str]
    #: A compound sequence has no value of its own: ``${{Person}}`` names it and prints nothing.
    valueless: dict[str, list[str]]


def names_of(specs: Sequence[SequenceSpec]) -> Names:
    known: set[str] = set()
    valueless: dict[str, list[str]] = {}
    for spec in specs:
        name = spec.name or ""
        fields = [field.name for field in spec.fields or ()]
        joined = False
        for item in spec.items or ():
            if item.field is not None:
                fields.append(item.field.name)
            elif item.constant_name is not None:
                fields.append(item.constant_name)
            else:
                # A part with no name: it is joined into the sequence's own value.
                joined = True
        fields.extend(constant.name for constant in spec.constants or ())
        known.update(f"{name}.{field}" for field in fields)
        if spec.fields is not None or (spec.items is not None and not joined):
            valueless[name] = fields
        else:
            known.add(name)
        known.update(flags_of(gens_of(spec), mixes_of(spec)))
    return Names(known, valueless)


def _parts_of(spec: SequenceSpec) -> Iterator[CasePart]:
    """Every part of every case of the sequence, at any depth."""
    yield from _parts_of_mix(spec.mix)
    yield from _parts_of_switch(spec.switch_spec)


def _parts_of_mix(mix: Mix | None) -> Iterator[CasePart]:
    for case in () if mix is None else mix.cases:
        yield from _parts_of_case(case)


def _parts_of_switch(switch: Switch | None) -> Iterator[CasePart]:
    if switch is None:
        return
    for entry in switch.entries:
        yield from _parts_of_case(entry.value)
    if switch.fallback is not None:
        yield from _parts_of_case(switch.fallback)


def _parts_of_case(case: Case) -> Iterator[CasePart]:
    for part in case.parts:
        yield part
        yield from _parts_of_mix(part.mix)
        yield from _parts_of_switch(part.switch)
