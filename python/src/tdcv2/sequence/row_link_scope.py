"""Over which rows a ``row="K"`` link counts its lines.

Every field of a link reads one line on one output row, so a link that reaches over the whole run
is counted over the run. A link whose fields all stand on the same group of rows — under one
``parent=``, or in one ``<case>`` or ``if=`` branch — is counted over that group, as any other list
there is: its lines come up equally often among the rows that read them. Counted over the run it
would read whichever cards fell on the group's rows, and the shares would drift.
"""

from __future__ import annotations

from collections.abc import Iterator, Sequence

from ..lib.text import trim
from ..model.config import Case, Gen, Mix, SequenceSpec, Switch

#: The mark of a link counted over its group. Kept among the attributes, under a name no config can
#: write, because a generator is rebuilt in places with only its attributes carried over.
_BY_GROUP = "#by-group"


def counts_by_group(attrs: dict[str, str]) -> bool:
    """Is this linked generator's file line asked by the row's number in its group?"""
    return _BY_GROUP in attrs


def mark_group_links(specs: Sequence[SequenceSpec]) -> None:
    """Marks every link of one table — the run's columns, or a pool's — that stays in one group."""
    links: dict[str, tuple[set[str], list[Gen]]] = {}
    for spec in specs:
        for gen, scope in _scoped_gens(spec):
            key = trim(gen.attrs.get("row") or "") if gen.type == "file" else ""
            if key:
                scopes, gens = links.setdefault(key, (set(), []))
                scopes.add(scope)
                gens.append(gen)
    for scopes, gens in links.values():
        one_group = len(scopes) == 1 and "" not in scopes
        for gen in gens:
            if one_group:
                gen.attrs[_BY_GROUP] = "true"
            else:
                gen.attrs.pop(_BY_GROUP, None)


def _scoped_gens(spec: SequenceSpec) -> Iterator[tuple[Gen, str]]:
    """Every generator of a sequence beside the name of the group of rows it stands on.

    The columns of one ``parent=`` stand on the same rows whichever sequence they are in; a
    branch's rows are its own.
    """
    shared = trim(spec.parent or "")
    own = f"{spec.name}/"
    if spec.gen is not None:
        yield spec.gen, shared
    for field in spec.fields or ():
        yield field.gen, shared
    for item in spec.items or ():
        gen = item.field.gen if item.field is not None else item.gen
        if gen is not None:
            yield gen, shared
    for b, branch in enumerate(spec.branches or ()):
        yield branch.gen, f"{own}/{b}"
    if spec.mix is not None:
        yield from _in_mix(spec.mix, own)
    if spec.switch_spec is not None:
        yield from _in_switch(spec.switch_spec, own)


def _in_mix(mix: Mix, scope: str) -> Iterator[tuple[Gen, str]]:
    for c, body in enumerate(mix.cases):
        yield from _in_case(body, f"{scope}/{c}")


def _in_switch(switch: Switch, scope: str) -> Iterator[tuple[Gen, str]]:
    for e, entry in enumerate(switch.entries):
        yield from _in_case(entry.value, f"{scope}/{e}")
    if switch.fallback is not None:
        yield from _in_case(switch.fallback, f"{scope}/-1")


def _in_case(body: Case, scope: str) -> Iterator[tuple[Gen, str]]:
    for p, part in enumerate(body.parts):
        if part.gen is not None:
            yield part.gen, scope
        elif part.mix is not None:
            yield from _in_mix(part.mix, f"{scope}/{p}")
        elif part.switch is not None:
            yield from _in_switch(part.switch, f"{scope}/{p}")
