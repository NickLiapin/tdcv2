"""A cell of a generator pack drawn again, with the shares of the pack's body where they were dealt.

A pack may keep a share and draw a number beside it: a country of 70/20/10 and then five digits.
When a ``<distinct>`` or a ``<uniq>`` finds the text of such a cell taken, other digits are as good
and another country is not. So the body is built a second time off the SAME seed: every list, every
case and every length comes off the deck that dealt it the first time, and only the generators that
are loose on their rows draw off a stream of their own, named for the redraw. The builder of the
streaming engines answers a row at a time, so a redraw costs one row in either engine.

Two kinds of the body's sequences stand firm. One that decides which rows another stands on — an
``if=``, the subject of a ``<switch>``, a ``parent=`` — for a row that moved to another branch would
take a card its deck did not give it. And one whose value decides by itself whether it goes missing,
for another value may be answered otherwise.

The port of the reference's ``pack-redraw.ts``.
"""

from __future__ import annotations

from collections.abc import Callable, Sequence
from dataclasses import dataclass, replace
from typing import TYPE_CHECKING, Any, NamedTuple

from ..compute import evaluate_predicate
from ..format import interpolate
from ..generators import date_offset, imperfections
from ..generators import repeat as repeat_gen
from ..lib.text import trim
from ..model.config import DrawnText, Gen, Item, SequenceSpec
from ..packs import body_walk
from ..sequence.bound_columns import reads_own_value
from ..sequence.composed import uniq_needs_column
from ..sequence.distinct_repair import DEALT, DRAWN, FIXED, missing_text_of
from . import body_reads, distinct_shares, pack_generator, per_row, stream_refusals
from .stream_modifiers import FinishedColumn, printing

if TYPE_CHECKING:
    from .memory import _Run
    from .stream import StreamEngine

#: Attempts a body with a ``<valid>`` is given for one redraw before its shares are dealt again too.
_VALID_ATTEMPTS = 50


@dataclass(frozen=True, slots=True)
class DrawnAgain:
    """Which generators of a body are drawn again, and where."""

    #: The redraw: a generator drawn again takes a stream of its own with this name in it.
    stream: str
    #: Only generators this loose, or looser, are drawn again.
    least: int
    #: Told how loose each generator is that a cell was made by.
    met: Callable[[int], None]


class PackBody(NamedTuple):
    """The body of a pack that apportions a share over the whole column."""

    #: The sequences, with the parameters of the caller put in.
    sequences: list[SequenceSpec]
    output: str
    inject: str
    #: Its ``<valid>``.
    guard: Any


def pack_body(gen: Gen, run: _Run) -> PackBody | None:
    """The body of a pack that keeps a share, or ``None`` when ``gen`` is no such pack."""
    if gen.type != "template" or not per_row._pack_needs_whole_column(gen, run):
        return None
    body = run.packs.load(gen.attr("value"), gen.attrs.get("local", run.config.locale)).body
    assert body is not None
    if body.single is None:
        sequences = pack_generator.pin(body.sequences, gen.attrs).specs
        return PackBody(sequences, body.output, body.inject, body.validate)
    # A lone ``<gen>`` is the one-sequence body ``value`` with one unnamed part, keyed ``value#p0``
    # on every engine.
    name = pack_generator.SINGLE_NAME
    sequences = [SequenceSpec(name, items=[Item(gen=body.single)])]
    return PackBody(sequences, f"${{{{{name}}}}}", body.inject, body.validate)


def lays_out_body(gen: Gen, run: _Run) -> bool:
    """Is this a pack whose body is laid out over the column, a share of it on every cell?"""
    if gen.type != "template" or not per_row._pack_needs_whole_column(gen, run):
        return False
    # Under `distinct="true"` a cell chooses its values and is dealt none.
    repeat = repeat_gen.parse(gen.attrs)
    return repeat is None or not repeat.distinct


def firmness_of_pack(gen: Gen, run: _Run) -> int:
    """How firmly a cell of such a pack stands."""
    # Where the pack turns values down, a redraw may have to deal the shares again: the last resort.
    body = pack_body(gen, run)
    if body is not None and body.guard is not None:
        return DEALT
    return loosest_in_body(gen, run)


def loosest_in_body(gen: Gen, run: _Run) -> int:
    """How loose the loosest generator is that such a body draws again; ``DEALT`` when there is
    none, or when the body holds what has no form a row at a time."""
    body = pack_body(gen, run) if lays_out_body(gen, run) else None
    if body is None or not all(_built_by_row(spec, run) for spec in body.sequences):
        return DEALT
    firm = row_deciders(body.sequences)
    loosest = DEALT
    for spec in body.sequences:
        if spec in firm:
            continue
        for one in body_walk.gens_of(spec):
            # A value that decides by itself whether it goes missing stands as it was drawn.
            if reads_own_value(one.attrs.get("missing_when")):
                continue
            # A pack in the body that keeps a share of its own is as loose as what is loose in it.
            own = loosest_in_body if lays_out_body(one, run) else looseness_of
            loosest = max(loosest, own(one, run))
    return loosest


def looseness_of(gen: Gen, run: _Run) -> int:
    """How loose a generator of a body is; ``FIXED`` for one that the body's own builder looks
    into."""
    if lays_out_body(gen, run):
        return FIXED
    if date_offset.is_offset(gen):
        return offset_looseness(gen)
    return distinct_shares.firmness_of_gen(gen, run)


def offset_looseness(gen: Gen) -> int:
    """A date measured from another one draws its distance only when that is a range."""
    offset = date_offset.parse_offset(gen.attrs.get("plus")).offset
    ranged = offset is not None and offset.lo != offset.hi
    return DRAWN if ranged else FIXED


def has_flag(gen: Gen) -> bool:
    """A cell with a flag column beside it stays: the flag says whether THIS draw was an
    anomaly."""
    return bool(trim(gen.attrs.get("anomaly_flag") or ""))


def _built_by_row(spec: SequenceSpec, run: _Run) -> bool:
    """Can the builder of the streaming engines make this sequence?"""
    return not uniq_needs_column(spec) and not any(
        stream_refusals.rejects_and_apportions(gen, run.packs, run.config.locale)
        for gen in body_walk.gens_of(spec)
    )


def row_deciders(specs: Sequence[SequenceSpec]) -> list[SequenceSpec]:
    """The sequences of a body that decide which rows another one stands on, and those they
    read."""
    texts: list[str] = []
    for spec in specs:
        texts.append(spec.parent or "")
        texts.extend(branch.if_expr or "" for branch in spec.branches or ())
        texts.extend(body.on for body in body_walk.switches_of(spec))
        texts.extend(gen.attrs.get("missing_when", "") for gen in body_walk.gens_of(spec))
    return body_reads.read_by(texts, specs)


class _Made(NamedTuple):
    """A cell drawn again, and the build of the body it was made from."""

    cell: DrawnText
    engine: StreamEngine


def redraws_of_body(
    gen: Gen, run: _Run, stream_id: str
) -> Callable[[int, str], DrawnText | None] | None:
    """Draws a cell of a pack's column again, by its place among the cells and the stream of the
    redraw.

    ``None`` for a column with nothing to hold or nothing to draw; the redraw itself is ``None``
    when the ``<valid>`` of the pack turned down whatever the shares of the cell allow.
    """
    if loosest_in_body(gen, run) == DEALT:
        return None
    body = pack_body(gen, run)
    if body is None:
        return None
    cells: dict[str, Callable[[int], _Made]] = {}

    def at(stream: str) -> Callable[[int], _Made]:
        if stream not in cells:
            cells[stream] = _body_cell(body, run, stream_id, stream)
        return cells[stream]

    if body.guard is None:
        return lambda place, stream: at(stream)(place).cell

    def passing(place: int, stream: str) -> DrawnText | None:
        for attempt in range(1, _VALID_ATTEMPTS + 1):
            made = at(f"{stream}|valid|{attempt}")(place)
            if evaluate_predicate(body.guard, _reader(made.engine, place)):
                return made.cell
        return None

    return passing


def _reader(engine: StreamEngine, place: int) -> Callable[[str], str | None]:
    # A column with nothing on this row is empty. A name with no column is what `None` means.
    columns = engine.columns
    return lambda name: (columns[name](place) or "") if name in columns else None


def _body_cell(body: PackBody, run: _Run, stream_id: str, stream: str) -> Callable[[int], _Made]:
    """One redraw of a body. The loosest generators the cell was made by are drawn again, and the
    rest stand: where a number is beside a list of names, each name as frequent as the next, the
    names stay. Which generators a cell is made by is known once it was made, so a cell without a
    number is made twice.

    What ``missing=`` left blank goes last of all, as ``DEALT``: only a cell with nothing else to
    draw has its blanks filled.
    """
    from .stream import StreamEngine

    config = pack_generator.body_config(
        run.config, f"{run.config.seed}|{stream_id}", body.inject, body.sequences
    )
    loosest = FIXED

    def met(looseness: int) -> None:
        nonlocal loosest
        loosest = max(loosest, looseness)

    builds: dict[int, StreamEngine] = {}

    def drawn_from(least: int) -> StreamEngine:
        if least not in builds:
            again = DrawnAgain(stream, least, met)
            builds[least] = StreamEngine(
                config, run.packs, run.now_millis, run.base_dir, again=again, walks_choices=True
            )
        return builds[least]

    dated = interpolate.sole_reference(body.output, body.inject)

    def made(engine: StreamEngine, place: int) -> _Made:
        value = interpolate.apply(body.output, body.inject, _reader(engine, place))
        dates = None if dated is None else engine.instant_columns.get(dated)
        return _Made(DrawnText(value, None if dates is None else dates(place)), engine)

    last: tuple[int, _Made] | None = None

    def at(place: int) -> _Made:
        nonlocal last, loosest
        if last is not None and last[0] == place:
            return last[1]
        loosest = FIXED
        cell = made(drawn_from(DRAWN), place)
        found = loosest
        if found not in (DRAWN, FIXED):
            cell = made(drawn_from(found), place)
        last = (place, cell)
        return cell

    return at


def blanks_last(
    gen: Gen, was: FinishedColumn, again: DrawnAgain, redrawn: Callable[[Gen], FinishedColumn]
) -> FinishedColumn:
    """A column of a body with ``missing=``, its values drawn again. No cell becomes blank, and one
    that is stays so while the cell of the pack has anything else to draw.

    ``was`` is the column as it was drawn first, and ``redrawn`` finishes the values drawn again
    with the modifiers of the generator it is given."""
    drawn = redrawn(gen)
    # The blanks of a list belong to its elements, and stay where they were dealt.
    if repeat_gen.parse(gen.attrs) is not None:
        return drawn
    missed = missing_text_of([gen])
    filled = redrawn(replace(gen, attrs=imperfections.without_missing(gen.attrs)))

    def chosen_at(row: int) -> FinishedColumn:
        text = was.column(row)
        if text is None or not missed(text):
            return drawn
        # Left blank by a condition, it is blank whatever is drawn.
        if "missing_when" in gen.attrs:
            return was
        again.met(DEALT)
        return was if again.least > DEALT else filled

    return printing(drawn, chosen_at)
