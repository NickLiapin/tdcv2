"""What a column DREW, kept beside what its cells print, for the children that name it.

``parent="City.Moscow"`` picks the rows where the draw came out Moscow. ``missing=`` can then
blank the cell, ``case="upper"`` print it MOSCOW, ``anomaly=`` spike it — and the row is a Moscow
row all the same. So a column with one of those that some ``parent=`` names is kept twice, the
second time under a name no config can write (:func:`drawn_name`).
"""

from __future__ import annotations

from collections.abc import Callable, Iterable, Iterator, Mapping, MutableMapping, Sequence
from typing import TypeVar

from ..generators import imperfections
from ..lib.text import trim
from ..model.config import Gen, SequenceSpec

T = TypeVar("T")

_MARK = "#drawn"

#: The attributes that change a cell after its value is drawn.
_AFTER_THE_DRAW = frozenset(
    {
        "missing",
        "missing_as",
        "missing_when",
        "anomaly",
        "anomaly_factor",
        "anomaly_flag",
        "mask",
        "case",
    }
)


def drawn_name(name: str) -> str:
    """Where the value a column DREW is kept when the cell prints something else."""
    return name + _MARK


def printed(names: Iterable[str]) -> list[str]:
    """The names a config can write, out of a registry that also keeps what columns drew."""
    return [name for name in names if not name.endswith(_MARK)]


def parent_column(registry: Mapping[str, T], name: str) -> T | None:
    """The column ``parent=`` is asked about: what the parent drew, before ``missing=``,
    ``anomaly=``, ``mask=`` and ``case=`` changed the cell, or the cell itself when nothing did.
    """
    drawn = registry.get(drawn_name(name))
    return registry.get(name) if drawn is None else drawn


def _prints_another(gen: Gen) -> bool:
    """Does this generator print anything but what it drew? A repeating column has no one value,
    and an ``http`` answer is what the service sent: asking twice for it would call the service
    twice."""
    attrs = gen.attrs
    if gen.type == "http" or trim(attrs.get("repeat") or ""):
        return False
    return (
        imperfections.parse_missing(attrs) is not None
        or imperfections.parse_anomaly(attrs) is not None
        or bool(attrs.get("mask"))
        or bool(attrs.get("case"))
    )


def _named(name: str | None, specs: Sequence[SequenceSpec]) -> bool:
    """Does any ``parent=`` ask about this column?"""
    return any(
        (s.parent or "").split(".")[0] == name
        or (s.row_pool is not None and _named(name, s.row_pool.sequences))
        for s in specs
    )


def drawn_gen(spec: SequenceSpec, specs: Sequence[SequenceSpec]) -> Gen | None:
    """The generator without what happens after the draw, when the column must keep what it drew:
    a ``parent=`` names it, and its cells print something else. ``None`` otherwise.

    A member of a pool built inside the rows (``per=``, ``renew=``) may name a column of the row
    too.
    """
    if spec.gen is None or not _prints_another(spec.gen) or not _named(spec.name, specs):
        return None
    return Gen(spec.gen.type, {k: v for k, v in spec.gen.attrs.items() if k not in _AFTER_THE_DRAW})


def groups_to_settle(
    groups: Iterable[Sequence[str]],
    specs: Sequence[SequenceSpec],
    forget: Callable[[str], None],
) -> Callable[[int], None]:
    """Forgets what each member of an env-level ``<distinct>`` or ``<uniq>`` group drew, once the
    column being built stands below the whole group.

    The group moved or redrew the members' values, so what a member drew is no longer what its
    row holds, and the cell itself is what a later column reads.
    """
    at = {spec.name: i for i, spec in enumerate(specs)}
    pending = [(max((at.get(name, -1) for name in g), default=-1), list(g)) for g in groups]

    def settle(index: int) -> None:
        nonlocal pending
        if not pending:
            return
        for last, members in pending:
            if last < index:
                for name in members:
                    forget(name)
        pending = [group for group in pending if group[0] >= index]

    return settle


class BeforeTheGroup(MutableMapping[str, T]):
    """The registry as a member of an env-level ``<distinct>`` or ``<uniq>`` reads it: its fellow
    members as they stood before the group moved or repaired them, and every other column as it is.

    A settled cell is worked out from all the members, so a member that read a settled one would
    wait for itself. What is written goes to the registry itself.
    """

    def __init__(self, registry: MutableMapping[str, T], members: Iterable[str]) -> None:
        self._registry = registry
        keys = [key for name in members for key in (name, drawn_name(name))]
        self._before = {key: registry[key] for key in keys if key in registry}

    def __getitem__(self, name: str) -> T:
        return self._before[name] if name in self._before else self._registry[name]

    def __contains__(self, name: object) -> bool:
        return name in self._registry or name in self._before

    def __setitem__(self, name: str, column: T) -> None:
        self._registry[name] = column

    def __delitem__(self, name: str) -> None:
        del self._registry[name]

    def __iter__(self) -> Iterator[str]:
        return iter(self._registry)

    def __len__(self) -> int:
        return len(self._registry)
