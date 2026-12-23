"""A ``<gen type="template">`` whose ``value`` interpolates a column —
``value="common.vehicle.model.${{Brand}}"``: the row's own Brand says which pack it draws from.

One rule on every engine: the rows whose address comes out the same are a column of their own,
built as a template with that address written out is built. They are numbered as they stand in the
file and drawn on a stream of their own, the way the rows of a ``<switch>`` case are. So the shares
a pack keeps are exact on every hundred of the rows that read it, and whatever a template takes
works here because the same code applies it.

The stream is named for the first row of the address, not for its text. The text is data: in
another language ``medical.diagnosisByAncestry.${{Ancestry}}`` ends in another word, and one seed
has to land on the same condition there.

Each row used to draw for itself, and a weighted pack came out near its shares, not on them.

``repeat=`` belongs to the whole column: ``lengths=`` is a share of ITS rows, so the lengths are
dealt over them and only the elements are counted address by address.
"""

from __future__ import annotations

from collections.abc import Callable, Iterator, Mapping
from dataclasses import dataclass, replace
from typing import TYPE_CHECKING

from ..distribution import tally
from ..format import interpolate
from ..generators import repeat as repeat_gen
from ..model.config import Gen
from ..packs import DataPacks, template_paths
from ..sequence.instants import Instant
from . import memory, per_row
from .stream_domain import Domain, ParentCapable, Partition, counted_partition

if TYPE_CHECKING:  # pragma: no cover - typing only
    from .memory import _Run
    from .stream import Built

Column = Callable[[int], "str | None"]


class Addresses:
    """The addresses one generator comes to, numbered in the order they are met.

    ``cell_at`` is a column's cell on a row, or ``None`` for a name that is no column: a reference
    nothing answers to stays as written.
    """

    __slots__ = ("_cell_at", "_gen", "_known", "_locale", "_numbers", "_packs", "_template")

    def __init__(
        self, gen: Gen, locale: str, packs: DataPacks, cell_at: Callable[[str, int], str | None]
    ) -> None:
        self._gen = gen
        self._locale = locale
        self._packs = packs
        self._cell_at = cell_at
        self._template = gen.attr("value")
        self._numbers: dict[str, int] = {}
        self._known: list[str] = []

    def __len__(self) -> int:
        return len(self._known)

    def names(self) -> list[str]:
        """The columns the address reads, each once."""
        return list(dict.fromkeys(interpolate.names_in(self._template, interpolate.DEFAULT_INJECT)))

    def at(self, row: int) -> int:
        """The number of the address row ``row`` comes to."""
        return self.made_of(lambda name: self._cell_at(name, row))

    def made_of(self, read: Callable[[str], str | None]) -> int:
        """The number of the address these values make."""
        # An attribute names a column with ${{…}} whatever marker the printed text uses.
        address = interpolate.apply(self._template, interpolate.DEFAULT_INJECT, read)
        number = self._numbers.get(address)
        if number is None:
            number = self._numbers[address] = len(self._known)
            self._known.append(address)
        return number

    def gen_of(self, number: int) -> Gen:
        """The gen with address ``number`` written out. An address nothing answers to stops the
        run: the config never wrote it, so the refusal names the template it came from."""
        address = self._known[number]
        if address not in template_paths.BUILTIN:
            locale = self._gen.attrs.get("local") or self._locale
            if not self._packs.exists(address, locale):
                raise memory.EngineError(
                    f'sequence: template value "{self._template}" resolved to unknown address '
                    f'"{address}"'
                )
            # The address is right and the file behind it is not: its own fault, in its own words.
            fault = self._packs.fault(address, locale, self._locale)
            if fault is not None:
                raise memory.EngineError(fault)
        return Gen(self._gen.type, {**self._gen.attrs, "value": address})


def _stream_of(column: str, first_row: int) -> str:
    """The stream the rows of one address are drawn on: the column's own, and the first of the
    rows."""
    return f"{column}#at{first_row}"


# ── in memory ───────────────────────────────────────────────────────────────────────────────


@dataclass(frozen=True, slots=True)
class Part:
    """The rows of one address: their positions in the column, and the build that makes them."""

    positions: list[int]
    gen: Gen
    run: _Run


def parts(gen: Gen, count: int, run: _Run) -> Iterator[Part]:
    """The column in memory: the rows are in hand, so each address gets its own."""
    addresses = Addresses(gen, run.config.locale, run.packs, _cells_of(run))
    positions: list[list[int]] = []
    for i in range(count):
        part = addresses.at(per_row.absolute_row(run, i))
        if part == len(positions):
            positions.append([])
        positions[part].append(i)
    lengths = _lengths_of(gen, count, run)
    for part, own in enumerate(positions):
        rows = [per_row.absolute_row(run, i) for i in own]
        over = replace(
            run,
            stream_id=None if run.stream_id is None else _stream_of(run.stream_id, rows[0]),
            rows=rows,
            lengths=None if lengths is None else _LengthsAt(own, lengths),
        )
        yield Part(own, addresses.gen_of(part), over)


def written_out(gen: Gen, run: _Run) -> Gen:
    """The gen of a build of one row, with the address of that row written out."""
    addresses = Addresses(gen, run.config.locale, run.packs, _cells_of(run))
    return addresses.gen_of(addresses.at(per_row.absolute_row(run, 0)))


def _cells_of(run: _Run) -> Callable[[str, int], str | None]:
    def cell_at(name: str, row: int) -> str | None:
        if run.has_column is None or run.value_at is None or not run.has_column(name):
            return None
        return run.value_at(name, row) or ""

    return cell_at


def _lengths_of(gen: Gen, count: int, run: _Run) -> repeat_gen.Lengths | None:
    """The lengths of the whole column; None without ``repeat=``, and for a row drawn alone."""
    repeat = repeat_gen.parse(gen.attrs)
    keyed = None if run.per_row and count == 1 else per_row.keyed(run)
    return None if repeat is None or keyed is None else repeat_gen.RepeatDeal(repeat, *keyed)


class _LengthsAt:
    """The lengths of the rows at ``positions``, their elements numbered from the first of them."""

    __slots__ = ("_lengths", "_positions", "_starts")

    def __init__(self, positions: list[int], lengths: repeat_gen.Lengths) -> None:
        self._positions = positions
        self._lengths = lengths
        self._starts: list[int] = []
        start = 0
        for i in positions:
            self._starts.append(start)
            start += lengths.keep_at(i)

    def keep_at(self, p: int) -> int:
        return self._lengths.keep_at(self._positions[p])

    def at(self, p: int) -> tuple[int, int]:
        return self.keep_at(p), self._starts[p]


# ── streaming ───────────────────────────────────────────────────────────────────────────────


@dataclass(frozen=True, slots=True)
class Streamed:
    """The column for the streaming engines, its ``anomaly_flag`` label and its dates."""

    column: Column
    flag: Column
    dates: Callable[[int], Instant]


def streamed(
    stream_id: str,
    gen: Gen,
    domain: Domain,
    seed: str,
    count: int,
    addresses: Addresses,
    dealt: Mapping[str, ParentCapable],
    build_part: Callable[[str, Gen, Domain], Built],
) -> Streamed:
    """The column read a row at a time. An address is built when the first row that reads it is."""

    def address_at(i: int) -> int:
        return addresses.at(i) if domain.has(i) else -1

    repeat = repeat_gen.parse(gen.attrs)
    if repeat is not None:
        lengths = repeat_gen.RepeatDeal(repeat, seed, stream_id)
        rows = _elements_by_address(address_at, addresses, domain, repeat, lengths)
    else:
        rows = _dealt_rows(addresses, domain, dealt) or counted_partition(
            address_at, lambda: len(addresses), count, domain.whole_run
        )
    # The first row of each address. A run read from its top meets every row once, in order; a
    # worker that starts further down looks for the first row of an address when it meets one.
    firsts: dict[int, int] = {}
    following = 0

    def meet_next() -> None:
        nonlocal following
        part = rows.part_at(following)
        if part >= 0:
            firsts.setdefault(part, following)
        following += 1

    def first_row_of(part: int) -> int:
        while part not in firsts:
            meet_next()
        return firsts[part]

    built: dict[int, Built] = {}

    def built_at(i: int) -> Built | None:
        if i == following:
            meet_next()
        part = rows.part_at(i)
        if part < 0:
            return None
        found = built.get(part)
        if found is None:
            name = _stream_of(stream_id, first_row_of(part))
            found = built[part] = build_part(name, addresses.gen_of(part), rows.domain(part))
        return found

    def column(i: int) -> str | None:
        part = built_at(i)
        return None if part is None else part.column(i)

    def flag(i: int) -> str | None:
        part = built_at(i)
        if part is None:
            return None
        return "false" if part.flag is None else part.flag(i)

    def dates(i: int) -> Instant:
        part = built_at(i)
        return None if part is None or part.dates is None else part.dates(i)

    return Streamed(column, flag, dates)


def _dealt_rows(
    addresses: Addresses, domain: Domain, dealt: Mapping[str, ParentCapable]
) -> Partition | None:
    """The rows of each address read off the deck of the one column that decides it. The numbers
    are the ones counting gives; this only spares a run split over workers the count from its first
    row."""
    names = addresses.names()
    subject = dealt.get(names[0]) if len(names) == 1 else None
    if not domain.full or subject is None or not subject.plain:
        return None

    def number_of(value: str) -> int:
        return addresses.made_of(lambda _name: value)

    for value in subject.values:
        number_of(value)
    rows = subject.split(number_of, len(addresses))
    return Partition(
        rows.part_at, lambda part: replace(rows.domain(part), whole_run=domain.whole_run)
    )


class _Places:
    """A card is the address and the length together; the length is what it adds to its address."""

    __slots__ = ("_read",)

    def __init__(self, read: Callable[[int], int]) -> None:
        self._read = read

    def __getitem__(self, card: int) -> int:
        return self._read(card)


def _elements_by_address(
    address_at: Callable[[int], int],
    addresses: Addresses,
    domain: Domain,
    repeat: repeat_gen.Spec,
    lengths: repeat_gen.Lengths,
) -> Partition:
    """The rows of a repeating column by address, with the elements of each address numbered down
    the file. A list is read by the place of its elements, never by the row's number, so a row's
    number here is the row, and ``lengths`` turns it into that place."""
    # One row is asked about several times in a row: whose it is, how many elements, from which.
    last_row = -1
    last_part = -1

    def part_at(i: int) -> int:
        nonlocal last_row, last_part
        if i != last_row:
            last_part = address_at(i)
            last_row = i
        return last_part

    def keep_at(i: int) -> int:
        return lengths.keep_at(domain.pop_index_at(i) or 0)

    width = repeat.max + 1

    def card_at(i: int) -> int:
        part = part_at(i)
        return -1 if part < 0 else part * width + keep_at(i)

    elements = tally.Tally(
        lambda: len(addresses),
        lambda start, stop: [card_at(i) for i in range(start, stop)],
        _Places(lambda card: card // width),
        _Places(lambda card: card % width),
    )
    places = _ElementPlaces(keep_at, elements)

    def rows_of(part: int) -> Domain:
        return Domain(
            lambda i: part_at(i) == part,
            lambda i: i if part_at(i) == part else None,
            domain.size,
            False,
            domain.whole_run,
            places,
        )

    return Partition(part_at, rows_of)


class _ElementPlaces:
    """How many elements a ROW keeps, and the place of its first among those of its address."""

    __slots__ = ("_elements", "keep_at")

    def __init__(self, keep_at: Callable[[int], int], elements: tally.Tally) -> None:
        self.keep_at = keep_at
        self._elements = elements

    def at(self, i: int) -> tuple[int, int]:
        return self.keep_at(i), self._elements.before(i) or 0
