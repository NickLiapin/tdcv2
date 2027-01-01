"""Which rows a streaming column is built over, and how they are numbered: all of them, the rows a
``parent=`` value selects, a ``<mix>`` or ``<switch>`` case's, an ``if=`` branch's.

One rule for every one of them: a group's rows are numbered 0, 1, 2 … in the order of the file. A
share inside the group is dealt from a deck read at those numbers, so it is exact on every full
window of the group's rows as they stand in the file. The in-memory engine has the rows in hand and
gets the same numbers by counting them; here they come from a ``Tally``.
"""

from __future__ import annotations

from collections.abc import Callable, Mapping, Sequence
from dataclasses import dataclass, replace

from ..distribution import deck, tally
from ..generators.repeat import Lengths
from ..model.config import SequenceSpec
from ..prng import permute
from .drawn_values import parent_column
from .stream_errors import unsupported

Column = Callable[[int], "str | None"]


@dataclass(frozen=True, slots=True)
class Domain:
    """The rows a column is built over."""

    #: Is row ``i`` one of them? Never counts, so a column that needs no number pays for none.
    has: Callable[[int], bool]
    #: Row ``i``'s number among them, in file order; ``None`` when it is not one of them.
    pop_index_at: Callable[[int], int | None]
    #: How many of the run's rows are in it. Reads the whole run where no deck answers it.
    size: Callable[[], int]
    #: Every row of the run is in it.
    full: bool = False
    #: The column takes part in a uniq: its layouts are dealt whole-run
    #: (``deck.deck_for_whole_run``) over ``size()`` rows. The one place a size is a layout input —
    #: see ``_Run.whole_run`` in the in-memory engine for why uniq keeps it.
    whole_run: bool = False
    #: The lengths of a ``repeat=`` column by the row's number here, when something wider than
    #: these rows dealt them. See ``lengths`` on the in-memory engine's ``_Run``.
    lengths: Lengths | None = None


def full_domain(count: int, whole_run: bool = False) -> Domain:
    """The whole run: every row is its own number."""
    return Domain(lambda i: True, lambda i: i, lambda: count, True, whole_run)


def rows_in_turn(domain: Domain) -> Callable[[int], int]:
    """The rows of a domain by their numbers in it, which are asked for one after another."""
    if domain.full:
        return lambda place: place
    later = 0

    def row_at(_place: int) -> int:
        nonlocal later
        while not domain.has(later):
            later += 1
        later += 1
        return later - 1

    return row_at


@dataclass(frozen=True, slots=True)
class Partition:
    """Rows split into parts, each part a domain of its own."""

    #: The part row ``i`` belongs to, -1 for none.
    part_at: Callable[[int], int]
    domain: Callable[[int], Domain]


def dealt_partition(
    deck_at: Callable[[], deck.Deck], over: Domain, parts: int, part_of: Sequence[int]
) -> Partition:
    """The parts of a domain by the card each of its rows is dealt."""
    counted: tally.Tally | None = None
    sizes: list[int] | None = None
    number_in = over.pop_index_at

    def count() -> tally.Tally:
        nonlocal counted
        counted = tally.deck_tally(deck_at(), parts, part_of)
        return counted

    def part_at(i: int) -> int:
        p = number_in(i)
        return -1 if p is None else part_of[(counted or count()).card(p)]

    def domain(part: int) -> Domain:
        def pop_index_at(i: int) -> int | None:
            p = number_in(i)
            return None if p is None else (counted or count()).number(p, part)

        def size() -> int:
            nonlocal sizes
            if sizes is None:
                sizes = (counted or count()).totals(over.size())
            return sizes[part]

        return Domain(lambda i: part_at(i) == part, pop_index_at, size, False, over.whole_run)

    return Partition(part_at, domain)


def counted_partition(
    part_at: Callable[[int], int], parts: int | Callable[[], int], count: int, whole_run: bool
) -> Partition:
    """The parts of the run by a question about each row, for a group no single deck decides: a
    condition on two columns, a subject that is a formula, a parent that is a number. Its rows are
    counted from the first one. ``parts`` is a question itself when the rows tell how many parts
    there are."""
    # The same row is asked about once for the branch it takes and once for its number.
    last_row = -1
    last_part = -1

    def once(i: int) -> int:
        nonlocal last_row, last_part
        if i != last_row:
            last_part = part_at(i)
            last_row = i
        return last_part

    counted = tally.Tally(parts, lambda start, stop: [once(i) for i in range(start, stop)])
    sizes: list[int] | None = None

    def domain(part: int) -> Domain:
        def size() -> int:
            nonlocal sizes
            if sizes is None:
                sizes = counted.totals(count)
            return sizes[part]

        return Domain(
            lambda i: once(i) == part,
            lambda i: counted.before(i) if once(i) == part else None,
            size,
            False,
            whole_run,
        )

    return Partition(once, domain)


def deck_over(
    domain: Domain,
    weights: Sequence[int],
    seed: str,
    stream_id: str,
    joint: Mapping[str, deck.Deck] | None = None,
) -> Callable[[], deck.Deck]:
    """The deck a layout over ``domain`` is dealt from: in windows, whole-run inside a uniq, or
    together with the other members of a ``<distinct>`` (``joint``)."""
    if not domain.whole_run:
        windowed = (joint or {}).get(stream_id) or deck.deck_of(
            weights, permute.key(seed, stream_id)
        )
        return lambda: windowed
    # Weights that cannot be dealt are refused here, not at the first row. The deck itself waits:
    # how many rows it holds may be known only once every column above this one is settled.
    deck.deck_shape(weights)
    whole: deck.Deck | None = None

    def once() -> deck.Deck:
        nonlocal whole
        if whole is None:
            whole = deck.deck_for_whole_run(domain.size(), weights, seed, stream_id)
        return whole

    return once


class ParentCapable:
    """A column dealt from a list, as its children, a ``<switch>`` on it and an ``if=`` about it
    see it."""

    __slots__ = ("_deck_at", "_over", "_rows", "plain", "values")

    def __init__(
        self, deck_at: Callable[[], deck.Deck], over: Domain, values: Sequence[str], plain: bool
    ) -> None:
        self._deck_at = deck_at
        self._over = over
        self._rows: dict[str, Domain] = {}
        #: The list's values, in order.
        self.values = values
        #: Every row of the run prints exactly the value it was dealt — no ``missing=``,
        #: ``anomaly=``, ``mask=`` or ``case=``, no parent of its own — so a question about the
        #: printed cell is a question about the list.
        self.plain = plain and over.full

    def reworded(self) -> ParentCapable:
        """The same column, when what it prints is not always what it was dealt."""
        return ParentCapable(self._deck_at, self._over, self.values, False)

    def split(self, part_of: Callable[[str], int], parts: int) -> Partition:
        """The column's rows by the value dealt: ``part_of`` puts a value into a part, -1 for
        none."""
        return dealt_partition(self._deck_at, self._over, parts, [part_of(v) for v in self.values])

    def rows_of(self, value: str) -> Domain:
        """The rows dealt ``value``, however many times the list writes it."""
        domain = self._rows.get(value)
        if domain is None:
            rows = self.split(lambda v: 0 if v == value else -1, 1)
            domain = self._rows[value] = rows.domain(0)
        return domain


def domain_of(
    spec: SequenceSpec,
    parents: Mapping[str, ParentCapable],
    registry: Mapping[str, Column],
    count: int,
    whole_run: bool = False,
) -> Domain:
    """The rows a sequence applies to: every one, or the ones its ``parent=`` names."""
    if not spec.parent:
        return full_domain(count, whole_run)
    name, dot, value = spec.parent.partition(".")
    dealt = parents.get(name) if dot else None
    if dealt is not None:
        return replace(dealt.rows_of(value), whole_run=whole_run)
    if name not in registry:
        raise unsupported(
            f'parent "{name}" (no column of that name is declared above)', spec.name or ""
        )

    def applies(i: int) -> int:
        column = parent_column(registry, name)
        cell = None if column is None else column(i)
        return 0 if (cell == value if dot else cell is not None) else -1

    return counted_partition(applies, 1, count, whole_run).domain(0)


def advertise_fields(
    spec: SequenceSpec, fields: Mapping[str, ParentCapable], parents: dict[str, ParentCapable]
) -> None:
    """Advertise a compound's fields as parents under their dotted names (``P.g``), so a
    ``<switch on="P.g">`` or an ``if="P.g == 'M'"`` branch is counted by the field's deck.

    A compound with ``<distinct>`` or ``uniq="true"`` rearranges its fields after the draw, so the
    deck no longer says which row holds which value, and none of its fields is advertised: the
    finished column is counted instead.
    """
    if spec.distinct_groups is None and spec.uniq is not True:
        parents.update(fields)
