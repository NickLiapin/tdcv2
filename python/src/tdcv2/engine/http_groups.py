"""Can workers of a ``--jobs`` run share a config that calls a web service without asking twice?

A group's rows are numbered from the first row of the run (``stream_domain.py``). Where a plain
list decides the group, a worker starting at row 50,000 knows how many came before from the list's
deck. Where anything else does — a condition, a subject that is a number or a service's answer —
it works the rows above out again. That costs time and nothing else, until one of the columns it
reads is a service's: then every worker would ask the service for every batch above its own. Such a
run stays in one process.
"""

from __future__ import annotations

from collections.abc import Iterator, Sequence

from ..format import interpolate
from ..lib.text import trim
from ..model.config import Case, Gen, SequenceSpec
from ..packs.dynamic_address import is_dynamic_template
from .switch_branches import branch_bodies


def counts_rows_beside_http(specs: Sequence[SequenceSpec]) -> bool:
    """Does a sequence count a group's rows from the first one, in a config with an http column?"""
    if not any(gen.type == "http" for spec in specs for gen in _gens_of(spec)):
        return False
    lists = {spec.name for spec in specs if _is_plain_list(spec)}
    return any(
        (bool(spec.parent) and (spec.parent or "").split(".")[0] not in lists)
        or any(branch.if_expr is not None for branch in spec.branches or ())
        or (spec.switch_spec is not None and spec.switch_spec.on not in lists)
        or any(part.switch is not None for body in _cases_of(spec) for part in body.parts)
        or any(
            is_dynamic_template(gen) and _counts_addresses(spec, gen, lists)
            for gen in _gens_of(spec)
        )
        for spec in specs
    )


def _counts_addresses(spec: SequenceSpec, gen: Gen, lists: set[str | None]) -> bool:
    """Are the rows of each address of a ``${{…}}`` template counted from the first row? A plain
    list that is all the address reads answers for the whole run; it says nothing about the rows of
    a group, or about how many elements the rows of a repeating column hold."""
    names = set(interpolate.names_in(gen.attr("value"), interpolate.DEFAULT_INJECT))
    whole_run = not (spec.parent or spec.branches or spec.mix or spec.switch_spec)
    return (
        not whole_run
        or bool(trim(gen.attrs.get("repeat", "")))
        or len(names) != 1
        or not names <= lists
    )


def _is_plain_list(spec: SequenceSpec) -> bool:
    """One unfiltered list: the column whose deck says how many rows of a value came before."""
    return spec.gen is not None and spec.gen.type == "text" and not spec.parent


def _cases_of(spec: SequenceSpec) -> Iterator[Case]:
    """Every ``<case>`` body of a sequence, nested ones included."""
    bodies = [] if spec.mix is None else list(spec.mix.cases)
    if spec.switch_spec is not None:
        bodies += [body for _, body in branch_bodies(spec.switch_spec)]
    while bodies:
        body = bodies.pop()
        yield body
        for part in body.parts:
            if part.mix is not None:
                bodies += part.mix.cases
            if part.switch is not None:
                bodies += [inner for _, inner in branch_bodies(part.switch)]


def _gens_of(spec: SequenceSpec) -> Iterator[Gen]:
    """Every generator of a sequence, wherever it is written."""
    if spec.gen is not None:
        yield spec.gen
    for field in spec.fields or ():
        yield field.gen
    for item in spec.items or ():
        gen = item.gen if item.field is None else item.field.gen
        if gen is not None:
            yield gen
    for branch in spec.branches or ():
        yield branch.gen
    for body in _cases_of(spec):
        for part in body.parts:
            if part.gen is not None:
                yield part.gen
