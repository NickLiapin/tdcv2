"""What a column reads while it is being built has to be declared above it.

A ``filter=``, a pack address with a ``${{Field}}`` in it and a ``<data>`` inside a ``<case>`` are
all answered while their own column is built. The in-memory engine builds the columns in the order
they are declared, so a name declared below does not exist yet: a filter found no member, an address
found no pack, and a case printed the braces. The streaming engines build a column when it is asked
for, so the same config worked there — and two filters that read each other asked for each other
until the stack ran out.

``if=`` answers this with TDC308 and ``running``, ``stat``, ``formula`` and ``of=`` with TDC240. The
three places here take TDC240's words, on every engine, before a row is drawn.
"""

from __future__ import annotations

from collections.abc import Collection, Iterator, Sequence
from dataclasses import dataclass

from ..expr import parse
from ..expr.parse import Array, Binary, Call, Computed, Conditional, Member, Name, Node, Unary
from ..format.interpolate import DEFAULT_INJECT, names_in
from . import checks, pool_reads


@dataclass(frozen=True, slots=True)
class Scope:
    """The names readable at one place, taken while the walk stands there."""

    #: Declared above this place, so already built.
    above: Sequence[str]
    #: Every name of the pool this place is in; ``None`` at the top level, where it is the run's.
    all: Sequence[str] | None = None
    #: Of those, the ones that draw a member of another pool.
    pool_references: Collection[str] = ()


def _root_of(name: str) -> str:
    """``Doctor.dept`` is readable as itself, and ``Gender.Male`` through its column."""
    return name.partition(".")[0]


def _reads(names: Sequence[str], name: str) -> bool:
    return name in names or _root_of(name) in names


def declared_below(name: str, scope: Scope, declared: Sequence[str]) -> str | None:
    """Declared somewhere, but not above: the name as it should be reported, or ``None``."""
    root = _root_of(name)
    if checks.is_row_builtin(root) or _reads(scope.above, name):
        return None
    everything = declared if scope.all is None else scope.all
    if not _reads(everything, name):
        return None
    return root if root in everything else name


def address_columns(address: str) -> list[str]:
    """The columns a pack address reads, in the order it names them, without repeats."""
    return list(dict.fromkeys(name for name in names_in(address, DEFAULT_INJECT) if name))


@dataclass(frozen=True, slots=True)
class FilterRead:
    """One name a ``filter=`` reads from the row."""

    name: str
    #: Where a function wants a list: ``count(Doctor)``.
    listed: bool


def filter_reads(expression: str, pool: str, pool_fields: Collection[str]) -> list[FilterRead]:
    """The names ``filter=`` reads from the row rather than from the candidate member.

    Which of them are columns is not known yet: a bare word no sequence has is text, and
    ``filter="clinic == North"`` says "northern only". So every name is put aside and only one that
    turns out to be declared BELOW, or to be a record read as if it were a value, is reported.
    """
    try:
        parsed = parse(expression)
    except ValueError:
        return []  # Already reported as TDC100.
    found: dict[str, bool] = {}
    for read in _names(parsed):
        root = _root_of(read.name)
        if root != pool and root not in pool_fields and read.name not in pool_fields:
            found[read.name] = read.listed or found.get(read.name, False)
    return [FilterRead(name, listed) for name, listed in found.items()]


def _names(node: Node, listed: bool = False) -> Iterator[FilterRead]:
    inner: Sequence[Node] = ()
    if isinstance(node, Name):
        yield FilterRead(node.value, listed)
    elif isinstance(node, Member):
        yield FilterRead(node.dotted, listed)
    elif isinstance(node, Unary):
        inner = (node.operand,)
    elif isinstance(node, Binary):
        inner = (node.left, node.right)
    elif isinstance(node, Conditional):
        inner = (node.test, node.consequent, node.alternate)
    elif isinstance(node, Call):
        # The name of a function being called is not a column.
        subjects = pool_reads.list_subjects(node)
        for index, arg in enumerate(node.args):
            yield from _names(arg, index < len(subjects))
    elif isinstance(node, Array):
        inner = node.items
    elif isinstance(node, Computed):
        inner = (node.obj,)
    for part in inner:
        yield from _names(part)
