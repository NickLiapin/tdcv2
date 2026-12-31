"""Where a ``${{…}}`` name gets its value: the sequence that makes it, and what is stepped through
on the way there — a pool reference, a compound sequence, a pool built for the row.
"""

from __future__ import annotations

from dataclasses import dataclass, replace

from ..lib.text import trim
from ..model.config import Gen, Item, PoolSpec, RowPoolSpec, SequenceSpec


@dataclass(frozen=True, slots=True)
class SourceStep:
    """A sequence that hands a row a record rather than a value."""

    spec: SequenceSpec
    #: The sequences it stands among.
    specs: list[SequenceSpec]
    #: The pool with a lifetime its record comes from: on some rows it may have no members.
    pool: RowPoolSpec | None = None


@dataclass(frozen=True, slots=True)
class ColumnSource:
    """The name to type, and the sequences it stands among."""

    name: str
    specs: list[SequenceSpec]
    #: The steps taken to get to them, outermost first.
    via: tuple[SourceStep, ...] = ()
    #: A per-row pool's field: the column is a LIST of what ``name`` would be.
    list: bool = False
    #: The type of a column the engine itself makes, which no sequence declares.
    made: str | None = None

    @property
    def spec(self) -> SequenceSpec | None:
        """The sequence ``name`` is, or ``None`` for a name declared as none."""
        return spec_named(self.name, self.specs)


#: What a pool with a lifetime says about its table: how many members, and is it a new one.
_TABLE_COLUMNS = {"_length": "int64", "_renewed": "bool"}


def resolve(name: str, specs: list[SequenceSpec], pools: list[PoolSpec]) -> ColumnSource | None:
    """``name`` followed to the sequence that feeds it.

    A plain name is itself; ``Ref.field`` steps through a pool reference into the pool's own
    sequences (and on, for ``Seen.at.city``), or into a compound sequence's named field. ``None``
    when a step leads nowhere — the caller then falls back to text.
    """
    head, dot, rest = name.partition(".")
    if not dot or spec_named(name, specs) is not None:
        return ColumnSource(name, specs)
    spec = spec_named(head, specs)
    if spec is None:
        return None

    # `Lines.qty` reads one value per member of the row's own pool: a list of whatever `qty` is.
    if spec.row_pool is not None:
        made = _TABLE_COLUMNS.get(rest)
        if made is not None:
            return ColumnSource(rest, [], made=made)
        member = resolve(rest, _members_of(spec.row_pool, specs), pools)
        step = SourceStep(spec, specs, spec.row_pool)
        return None if member is None else replace(member, via=(step, *member.via), list=True)

    if spec.gen is not None and spec.gen.type == "pool":
        wanted = trim(spec.gen.attrs.get("value", ""))
        holder = spec_named(wanted, specs)
        pool = None if holder is None else holder.row_pool
        if pool is not None:
            members = _members_of(pool, specs)
        else:
            members = next((p.sequences for p in pools if p.name == wanted), None)
        inner = None if members is None else resolve(rest, members, pools)
        step = SourceStep(spec, specs, pool)
        return None if inner is None else replace(inner, via=(step, *inner.via))

    own = _field_spec(spec, rest)
    if own is None:
        return None
    # The field is read as a sequence of its own, beside the ones it may read.
    return ColumnSource(rest, [own, *specs], (SourceStep(spec, specs),))


def spec_named(name: str, specs: list[SequenceSpec]) -> SequenceSpec | None:
    return next((spec for spec in specs if spec.name == name), None)


def flag_owner(name: str, specs: list[SequenceSpec]) -> SequenceSpec | None:
    """The sequence whose generator mints the ground-truth column ``name``.

    That is an ``anomaly_flag`` or a ``<mix flag="…">``, declared nowhere as a sequence of its own.
    """
    for spec in specs:
        if (
            (spec.mix is not None and _names(spec.mix.flag, name))
            or writes_flag(spec.gen, name)
            or any(writes_flag(branch.gen, name) for branch in spec.branches or [])
            or any(writes_flag(field.gen, name) for field in spec.fields or [])
        ):
            return spec
    return None


def writes_flag(gen: Gen | None, name: str) -> bool:
    """Does this generator label its anomalies in the column ``name``?"""
    return gen is not None and _names(gen.attrs.get("anomaly_flag"), name)


def _names(flag: str | None, name: str) -> bool:
    """A flag nobody wrote is no name, not an empty one."""
    return flag is not None and trim(flag) == name


def _members_of(pool: RowPoolSpec, specs: list[SequenceSpec]) -> list[SequenceSpec]:
    """What a member of a pool built inside the rows can read: fellows, then the row's columns."""
    return [*pool.sequences, *specs]


def _field_spec(spec: SequenceSpec, name: str) -> SequenceSpec | None:
    """A compound sequence's named field, as a sequence on its own."""
    items = spec.items or []
    fields = [*(spec.fields or []), *(item.field for item in items if item.field is not None)]
    gen = next((field.gen for field in fields if field.name == name), None)
    if gen is not None:
        return SequenceSpec(name, gen=gen)
    texts = [item.text for item in items if item.constant_name == name]
    texts += [constant.text for constant in spec.constants or [] if constant.name == name]
    return SequenceSpec(name, items=[Item(text=texts[0])]) if texts else None
