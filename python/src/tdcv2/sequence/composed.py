"""What the body of a sequence is made of: its own value, its named fields, and what a
``uniq="true"`` on it asks for.

A body whose children are not all named composes a value out of its unnamed parts; a named
``<gen>`` or ``<data>`` is a field beside it, read as ``${{Name.Field}}``. The router asks these
questions before a run and both kinds of engine ask them while they build, so the answers stand
in one place.
"""

from __future__ import annotations

from ..model.config import Field, Gen, Item, SequenceSpec


def composes_own_value(items: list[Item]) -> bool:
    """Whether a composed body builds a value of its own.

    A body of nothing but named items — fields and constants — has none, and ``${{Name}}`` stays
    the literal marker that says you meant a field.
    """
    return any(
        item.constant_name is None and (item.gen is not None or item.text is not None)
        for item in items
    )


def field_gens(spec: SequenceSpec) -> dict[str, Gen]:
    """The generator of each named field, whichever shape the body has: all named (``fields``) or
    named ones beside the parts of a composed value (``items``). A ``<distinct>`` redraws from
    these.
    """
    fields = [*(spec.fields or ()), *(i.field for i in spec.items or () if i.field is not None)]
    return {f.name: f.gen for f in fields}


def is_scalar_spec(spec: SequenceSpec) -> bool:
    """A sequence yields a single value per row (not a compound of fields): one generator, with or
    without ``if=`` or a literal glued to it, a ``<mix>`` or a ``<switch>``.
    """
    return (
        spec.gen is not None
        or spec.mix is not None
        or spec.switch_spec is not None
        or bool(spec.branches)
        or (spec.items is not None and composes_own_value(spec.items))
    )


def uniq_fields(spec: SequenceSpec) -> list[Field]:
    """The named fields a ``uniq="true"`` rearranges so that no combination repeats: every field
    of a compound, with or without literals and constants beside them. None when an unnamed
    ``<gen>`` is there, because the attribute then belongs to that draw.
    """
    if not spec.uniq:
        return []
    if spec.fields is not None:
        return spec.fields
    items = spec.items or []
    if any(item.gen is not None and item.field is None for item in items):
        return []
    return [item.field for item in items if item.field is not None]


def uniq_needs_column(spec: SequenceSpec) -> bool:
    """Does ``uniq="true"`` ask this sequence for anything the row alone cannot answer?

    Not on a counter, bare or with literals glued to it: every row has a number of its own. Not on
    an ``http`` column either, where the attribute checks the service's answers and draws nothing.
    Everything else is a draw without replacement or an arrangement, and needs the whole column.
    """
    if not spec.uniq:
        return False
    part = spec.gen if spec.gen is not None else _drawn_part(spec.items)
    return part is None or not (part.type == "http" or is_counter(part))


def is_counter(gen: Gen) -> bool:
    """A counter hands every row a number of its own."""
    return gen.type in ("increment", "decrement")


def _drawn_part(items: list[Item] | None) -> Gen | None:
    return next((i.gen for i in items or [] if i.gen is not None and i.field is None), None)
