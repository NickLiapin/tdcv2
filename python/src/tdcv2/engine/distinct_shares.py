"""The shares of a ``<distinct>``: which of its members are dealt from decks over the same rows, so
that the decks can be dealt together, and which cell of a row gives way when two hold one text.

A ``<distinct>`` compares the finished texts of a row. Left to a redraw alone it broke the shares
it met: the cell drawn again was a card no deck held. So the decks of a group are dealt together
first (``joint_deal.py``), and what still collides afterwards — a number beside a list, a list
on rows only the run can tell — is settled a row at a time (``distinct_repair.py``), the cell that
holds no share giving way to the one that does.

A member that stands on some of the rows — ``parent="G.M"``, a ``<case>``, ``if="G == 'M'"`` — is
dealt over those. Where ``G`` is a plain list, its deck tells which rows they are before anything is
built, and the members on every row are dealt around the ones that are not.

The port of the reference's ``distinct-shares.ts``.
"""

from __future__ import annotations

from collections.abc import Callable, Collection, Iterable, Mapping, Sequence
from dataclasses import dataclass, replace
from typing import TYPE_CHECKING

from ..distribution import deck
from ..distribution.joint_deal import CardText, JointDeck, Standing, crowd_of, deal_together
from ..distribution.tally import deck_tally
from ..format.interpolate import names_in
from ..format.transforms import gen_formatter
from ..generators import advanced_regex, number
from ..model.config import Case, Gen, Mix, SequenceSpec, Switch
from ..prng import permute
from ..sequence import list_items
from ..sequence.bound_columns import belongs_to_its_row, ties_of
from ..sequence.composed import field_gens
from ..sequence.distinct_repair import DEALT, DRAWN, FIXED
from . import per_row
from .deck_columns import number_length_choices_of
from .if_branch_key import BranchValues, if_branch_values
from .switch_branches import branch_bodies, branch_of

if TYPE_CHECKING:  # pragma: no cover - typing only
    from .memory import _Run

#: The value list and the weights of a generator, when its values are listed.
Listed = Callable[[Gen], "tuple[Sequence[str], Sequence[int]] | None"]

#: The decks dealt together, by the stream each belongs to.
JointDecks = Mapping[str, deck.Deck]


@dataclass(frozen=True, slots=True)
class Source:
    """A deck of one member: over which rows it is dealt, and what its cards print."""

    stream_id: str
    #: Two sources that say the same here are dealt over the same rows, numbered alike; ``()`` is
    #: all of them.
    rows: tuple[str, ...]
    weights: Sequence[int]
    text_of: CardText
    #: ``crowd_of`` the deck and its texts.
    crowd: Callable[[], int]
    #: The config writes the shares: ``percent=``.
    asked: bool
    #: Which values of one other column its rows hold; None when it is not a column's to say.
    stands_on: StandsOn | None = None


@dataclass(frozen=True, slots=True)
class Columns:
    """What is known of the columns that decide where a member stands."""

    #: The values of a plain list; None for any other column.
    values_of: Callable[[str], Sequence[str] | None]
    is_column: Callable[[str], bool]


#: The column, and the values of it on whose rows a member stands; None when no list says.
StandsOn = Callable[[Columns], "BranchValues | None"]


@dataclass(frozen=True, slots=True)
class PlainList:
    """A plain list: every row of the run prints exactly the value it was dealt."""

    stream_id: str
    values: Sequence[str]
    weights: Sequence[int]


#: The plain lists of a build, by the name a ``parent=``, an ``on=`` or a condition gives them.
PlainLists = Callable[[str], "PlainList | None"]


@dataclass(frozen=True, slots=True)
class Place:
    """Where a member stands: on the rows of these values of a plain list."""

    list: PlainList
    values: frozenset[str]


@dataclass(frozen=True, slots=True)
class _Cell:
    """A source of member ``m`` of a group, and its place."""

    m: int
    source: Source
    place: Place | None


def joint_decks_of(
    specs: Sequence[SequenceSpec],
    env_groups: Iterable[Sequence[str]],
    alone: Collection[str],
    seed: str,
    inject: str,
    listed: Listed,
    most_rows: int | None = None,
) -> JointDecks:
    """The decks of every ``<distinct>`` of this build, those of each group dealt together.
    ``alone`` names the columns that keep a deck of their own: a member of a ``<uniq>`` is dealt
    over the whole run. ``most_rows`` is the most rows the build can ever have; None when a longer
    run may follow."""
    joint: dict[str, deck.Deck] = {}
    env_groups = list(env_groups)
    moved = {name for group in env_groups for name in group}.union(alone)
    lists = plain_lists_of(specs, moved, listed)
    columns = Columns(_values_in(lists), is_column_of(specs))

    def deal(members: Sequence[Sequence[Source]], read: Collection[int]) -> None:
        """``read`` names the members another one of the group reads: it counts their rows by
        their decks."""
        cells = [
            _Cell(m, source, place_of(source, lists, columns))
            for m, sources in enumerate(members)
            for source in sources
        ]
        known = [cell for cell in cells if not cell.source.rows or cell.place]
        across = any(_meets_apart(one, other) for one in known for other in known)
        by_rows: dict[tuple[str, ...], dict[int, list[_Cell]]] = {}
        for cell in cells:
            # Members on different rows are dealt over the rows of the run, the rest over their own.
            over = () if across and cell.place else cell.source.rows
            by_rows.setdefault(over, {}).setdefault(cell.m, []).append(cell)

        def deck_for(cell: _Cell, over: tuple[str, ...]) -> JointDeck:
            source = cell.source
            own = joint.get(source.stream_id)
            return JointDeck(
                own or deck.deck_of(source.weights, permute.key(seed, source.stream_id)),
                source.text_of,
                source.crowd(),
                _standing_of(cell.place, seed) if cell.place and not over else None,
                # Dealt with another group already, or counted by its deck's windows.
                own is not None or (cell.place is not None and cell.m in read),
            )

        for over, sides in by_rows.items():
            if len(sides) < 2:
                continue
            decks = deal_together(
                [[deck_for(cell, over) for cell in side] for side in sides.values()], most_rows
            )
            for side, dealt in zip(sides.values(), decks, strict=True):
                for cell, one in zip(side, dealt, strict=True):
                    joint.setdefault(cell.source.stream_id, one)

    by_name = {spec.name: spec for spec in specs}
    for group in env_groups:
        deal(
            [
                sources_of(by_name[name], inject, listed)
                if name in by_name and name not in alone
                else []
                for name in group
            ],
            _places_read(group, by_name, inject),
        )
    for spec in specs:
        if not spec.distinct_groups or spec.name in alone:
            continue
        for group in spec.distinct_groups:
            deal([sources_of_field(spec, name, listed) for name in group], ())
    return joint


def _places_read(
    group: Sequence[str], by_name: Mapping[str | None, SequenceSpec], inject: str
) -> set[int]:
    read = read_by_fellows([by_name[name] for name in group if name in by_name], inject)
    return {m for m, name in enumerate(group) if name in read}


#: What may stand on a plain list: what names it, where its values are, and their shares.
_PLAIN_ATTRS = frozenset(
    (
        "type",
        "name",
        "value",
        "percent",
        "local",
        "src",
        "column",
        "header",
        "delimiter",
        "weight",
    )
)


def plain_lists_of(
    specs: Sequence[SequenceSpec], moved: Collection[str], listed: Listed
) -> PlainLists:
    """The plain lists of a build. ``moved`` names the columns whose finished cells are not the ones
    their decks dealt."""
    known: dict[str, PlainList | None] = {}

    def find(column: str) -> PlainList | None:
        gen = plain_gen_of(specs, moved, column)
        found = None if gen is None else listed(gen)
        return None if found is None else PlainList(column, *found)

    def plain_list(column: str) -> PlainList | None:
        if column not in known:
            known[column] = find(column)
        return known[column]

    return plain_list


def _values_in(lists: PlainLists) -> Callable[[str], Sequence[str] | None]:
    def values_of(column: str) -> Sequence[str] | None:
        found = lists(column)
        return None if found is None else found.values

    return values_of


def plain_gen_of(specs: Sequence[SequenceSpec], moved: Collection[str], column: str) -> Gen | None:
    """The generator of a column that prints on every row what it was dealt; None for any other."""
    name, dot, field = column.partition(".")
    spec = next((one for one in specs if one.name == name), None)
    if spec is None or spec.parent is not None or spec.uniq or name in moved:
        return None
    if dot and spec.distinct_groups:
        return None
    gen = field_gens(spec).get(field) if dot else spec.gen
    return gen if gen is not None and _PLAIN_ATTRS.issuperset(gen.attrs) else None


def is_column_of(specs: Sequence[SequenceSpec]) -> Callable[[str], bool]:
    """Is this the name of a column of the build, or of a field in one?"""
    names = {spec.name for spec in specs}
    return lambda name: name.partition(".")[0] in names


def place_of(source: Source, lists: PlainLists, columns: Columns) -> Place | None:
    """The place of a source; None for one on every row, and where no plain list says."""
    on = None if source.stands_on is None else source.stands_on(columns)
    found = None if on is None else lists(on.on)
    return None if on is None or found is None else Place(found, on.values)


def _meets_apart(one: _Cell, other: _Cell) -> bool:
    """Do two sources of different members meet on a row though they stand on different ones?"""
    if one.m == other.m or one.source.rows == other.source.rows:
        return False
    if one.place is None or other.place is None:
        return True
    if one.place.list.stream_id != other.place.list.stream_id:
        return True
    return not one.place.values.isdisjoint(other.place.values)


def _standing_of(place: Place, seed: str) -> Standing:
    """The rows of a place, counted by the deck of the list."""
    deciding = deck.deck_of(place.list.weights, permute.key(seed, place.list.stream_id))
    lanes = [0 if value in place.values else -1 for value in place.list.values]
    rows = deck_tally(deciding, 1, lanes)
    return Standing(rows.before, lambda number: rows.row_of(0, number), deciding.W)


def sources_of_field(spec: SequenceSpec, field: str, listed: Listed) -> list[Source]:
    """The deck of one field of a compound sequence."""
    return _of_gen(field_gens(spec).get(field), f"{spec.name}.{field}", (), listed)


def sources_of(spec: SequenceSpec, inject: str, listed: Listed) -> list[Source]:
    """The decks of a member that makes one value a row, by the streams the engines deal them
    on."""
    if spec.uniq:
        return []
    name = spec.name or ""
    parent = (spec.parent or "").strip()
    rows = (parent,) if parent else ()
    if spec.gen is not None:
        return _under_parent(parent, _of_gen(spec.gen, name, rows, listed))
    if spec.mix is not None:
        return _under_parent(parent, _of_mix(spec.mix, f"{name}#switch", rows, inject))
    if spec.branches is not None and len(spec.branches) == 1:
        branch = spec.branches[0]
        if branch.if_expr is None:
            return _under_parent(parent, _of_gen(branch.gen, f"{name}#if0", rows, listed))
        over = (parent, "if", branch.if_expr.strip())
        return _standing(
            parent,
            _of_gen(branch.gen, f"{name}#if0", over, listed),
            lambda known: if_branch_values([branch], 0, known.values_of, known.is_column),
        )
    if spec.switch_spec is None:
        return []
    sw = spec.switch_spec
    taken: set[str] = set()
    out: list[Source] = []
    for k, entry in enumerate(sw.entries):
        # The rows an entry takes are those of its keys that no entry above it took.
        own = sorted(set(entry.keys) - taken)
        taken.update(own)
        if own:
            over = (parent, "is", sw.on, *own)
            sources = _of_case(entry.value, f"{name}#sw{k}", over, inject, listed)
            out += _standing(parent, sources, _in_branch(sw, k))
    if sw.fallback is not None:
        over = (parent, "not", sw.on, *sorted(taken))
        sources = _of_case(sw.fallback, f"{name}#swdef", over, inject, listed)
        out += _standing(parent, sources, _in_branch(sw, len(sw.entries)))
    return out


def _standing(parent: str, sources: list[Source], stands_on: StandsOn) -> list[Source]:
    # Under a `parent=` as well, two columns say where it stands.
    return sources if parent else [replace(one, stands_on=stands_on) for one in sources]


def _under_parent(parent: str, sources: list[Source]) -> list[Source]:
    column, dot, value = parent.partition(".")
    if not dot:
        return sources
    on = BranchValues(column, frozenset((value,)))

    def stands_on(known: Columns) -> BranchValues | None:
        return None if known.values_of(column) is None else on

    return [replace(one, stands_on=stands_on) for one in sources]


def _in_branch(sw: Switch, k: int) -> StandsOn:
    branch = branch_of(sw)

    def stands_on(known: Columns) -> BranchValues | None:
        values = known.values_of(sw.on)
        if values is None:
            return None
        return BranchValues(sw.on, frozenset(value for value in values if branch(value) == k))

    return stands_on


def _of_case(
    case: Case, stream_id: str, rows: tuple[str, ...], inject: str, listed: Listed
) -> list[Source]:
    """A case whose whole value is one generator, one mix, or plain text."""
    for p, part in enumerate(case.parts):
        if not list_items.is_sole_part(case, part):
            continue
        if part.gen is not None:
            return _of_gen(part.gen, f"{stream_id}#p{p}", rows, listed)
        if part.mix is not None:
            return _of_mix(part.mix, f"{stream_id}#p{p}", rows, inject)
    text = _literal_of(case, inject)
    if not text:
        return []
    return [Source(stream_id, rows, deck.equal_weights(1), lambda _: text, lambda: 10, False)]


def _of_gen(gen: Gen | None, stream_id: str, rows: tuple[str, ...], listed: Listed) -> list[Source]:
    # A list in a cell is dealt by its elements, not by the row.
    if gen is None or (gen.attrs.get("repeat") or "").strip():
        return []
    shared = _shared_list(gen, listed)
    if shared is None:
        return []
    values, weights = shared
    dressed = gen_formatter(gen.attrs.get("mask"), gen.attrs.get("case"))

    def text_of(card: int) -> str | None:
        return (values[card] if dressed is None else dressed(values[card])) or None

    def crowd() -> int:
        return crowd_of(deck.deck_shape(weights), text_of)

    of_list = crowd if gen.type == "text" else lambda: _crowd_of_pack(weights, gen, crowd)
    return [Source(stream_id, rows, weights, text_of, of_list, "percent" in gen.attrs)]


#: The crowds of the lists read from packs and files, by the weights that came with each — held, so
#: that their identity cannot be reused — and by what dresses its values: a pool built again on
#: every row must not go through a thousand names there.
_PACK_CROWDS: dict[tuple[int, str, str], tuple[Sequence[int], int]] = {}
_CACHE_LIMIT = 4096


def _crowd_of_pack(weights: Sequence[int], gen: Gen, crowd: Callable[[], int]) -> int:
    # A short plain list has the weights of every other plain list of its length.
    if len(weights) <= 100:
        return crowd()
    key = (id(weights), gen.attrs.get("mask") or "", gen.attrs.get("case") or "")
    held = _PACK_CROWDS.get(key)
    if held is None or held[0] is not weights:
        if len(_PACK_CROWDS) >= _CACHE_LIMIT:
            _PACK_CROWDS.clear()
        held = _PACK_CROWDS[key] = (weights, crowd())
    return held[1]


def _of_mix(mix: Mix, stream_id: str, rows: tuple[str, ...], inject: str) -> list[Source]:
    if not mix.cases:
        return []
    texts = [_literal_of(case, inject) or None for case in mix.cases]
    weights = deck.percent_weights(mix.percent, len(texts))

    def crowd() -> int:
        return crowd_of(deck.deck_shape(weights), texts.__getitem__)

    return [Source(stream_id, rows, weights, texts.__getitem__, crowd, mix.percent is not None)]


def _literal_of(case: Case, inject: str) -> str | None:
    """What a case prints on every row; None when it draws anything or reads the row."""
    text = ""
    for part in case.parts:
        if part.text is None or any(True for _ in names_in(part.text, inject)):
            return None
        text += part.text
    return text


def _shared_list(gen: Gen, listed: Listed) -> tuple[Sequence[str], Sequence[int]] | None:
    """The values and weights of a generator dealt from a deck that has shares to keep. A plain
    list of more than a hundred values has none: it is shuffled, and any of its values is as good
    as another."""
    found = listed(gen)
    return None if found is None or deck.deck_shape(found[1]).even is None else found


def lists_of(run: _Run) -> Listed:
    """The lists a run reads: the config's own, its packs' and its files'."""
    return lambda gen: per_row.listed_values(gen, run)


@dataclass(frozen=True, slots=True)
class RowChoice:
    """What a row did with a member: the case its mix dealt, and the subject its switch read."""

    pick: int | None
    subject: Callable[[str], str]


def read_by_fellows(members: Sequence[SequenceSpec], inject: str) -> set[str]:
    """The members of a group that a fellow member reads: by ``parent=``, ``if=``, ``on=``, an
    expression. The reader took its rows from the values these drew, so they are the last to be
    drawn again."""
    names = {spec.name for spec in members}
    read: set[str] = set()
    for spec in members:
        ties = ties_of(spec, inject, names.__contains__, names.__contains__)
        read.update(name for name in (*ties.columns, *ties.tested) if name != spec.name)
    return read


def firmness_of(spec: SequenceSpec, read: bool, run: _Run) -> Callable[[RowChoice], int]:
    """How firmly each cell of this member stands, row by row; ``read`` when a fellow member reads
    it."""
    if read:
        return lambda _choice: FIXED
    if spec.mix is not None:
        cases = [max(DEALT, _of_body(case, run)) for case in spec.mix.cases]
        return lambda choice: DEALT if choice.pick is None else cases[choice.pick]
    if spec.switch_spec is not None:
        sw = spec.switch_spec
        # One more for the row no branch takes: it has no value to draw again.
        branches = [*(_of_body(body, run) for _, body in branch_bodies(sw)), FIXED]
        branch = branch_of(sw)
        return lambda choice: branches[branch(choice.subject(sw.on))]
    gens = [spec.gen, *(branch.gen for branch in spec.branches or ())]
    gens += [item.gen for item in spec.items or () if item.field is None]
    firmness = max((firmness_of_gen(gen, run) for gen in gens if gen is not None), default=FIXED)
    return lambda _choice: firmness


def firmness_of_gen(gen: Gen, run: _Run) -> int:
    """How firmly a cell made by this generator stands."""
    # An http answer is the service's word about its row.
    if belongs_to_its_row(gen) or gen.type == "http":
        return FIXED
    shared = _shared_list(gen, lists_of(run))
    if shared is not None:
        return DEALT if _several_texts(*shared) else FIXED
    keeps_share = (
        gen.attrs.get("sample") == "exact"
        or (
            gen.type == "advanced_regex"
            and advanced_regex.has_weighted_choice(gen.attrs.get("value", ""))
        )
        or (gen.type == "template" and per_row._pack_needs_whole_column(gen, run))
    )
    return DEALT if keeps_share else DRAWN


def _several_texts(values: Sequence[str], weights: Sequence[int]) -> bool:
    """Can a deck of these cards print more than one text?"""
    given = (value for value, weight in zip(values, weights, strict=True) if weight > 0)
    first = next(given, None)
    return any(value != first for value in given)


def _of_body(case: Case, run: _Run) -> int:
    def of_switch(sw: Switch) -> int:
        return max((_of_body(body, run) for _, body in branch_bodies(sw)), default=FIXED)

    firmness = FIXED
    for part in case.parts:
        if part.gen is not None:
            firmness = max(firmness, firmness_of_gen(part.gen, run))
        elif part.mix is not None:
            firmness = max(firmness, DEALT, *(_of_body(inner, run) for inner in part.mix.cases))
        elif part.switch is not None:
            firmness = max(firmness, of_switch(part.switch))
    return firmness


def free_to_redraw(spec: SequenceSpec, read: bool, run: _Run) -> Callable[[RowChoice], bool]:
    """May this member's cell be drawn again without moving a share? Row by row, for a ``<uniq>``,
    which can trade the values of the others.

    Stricter than ``DRAWN``. A ``<distinct>`` has to change the cell of a row whatever is in it, and
    a list of more than a hundred plain values prints each of them equally often all the same."""
    if read:
        return lambda _choice: False
    if spec.mix is not None:
        cases = [_free_body(case, run) is True for case in spec.mix.cases]
        return lambda choice: choice.pick is not None and cases[choice.pick]
    if spec.switch_spec is not None:
        sw = spec.switch_spec
        # One more for the row no branch takes: it has no value to draw again.
        branches = [*(_free_body(body, run) is True for _, body in branch_bodies(sw)), False]
        branch = branch_of(sw)
        return lambda choice: branches[branch(choice.subject(sw.on))]
    parts = [free_gen(gen, run) for gen in (spec.gen, *_branch_gens(spec)) if gen is not None]
    items = [item.gen for item in spec.items or () if item.field is None]
    parts += [_free_inside(gen, run) for gen in items if gen is not None]
    free = _all_free(parts) is True
    return lambda _choice: free


def _branch_gens(spec: SequenceSpec) -> list[Gen]:
    return [branch.gen for branch in spec.branches or ()]


def free_gen(gen: Gen, run: _Run) -> bool | None:
    """``free_to_redraw`` of one generator; None when it prints one text whatever is drawn."""
    if belongs_to_its_row(gen):
        return False
    listed = per_row.listed_values(gen, run)
    if listed is not None:
        return False if _several_texts(*listed) else None
    return firmness_of_gen(gen, run) == DRAWN


def _free_inside(gen: Gen, run: _Run) -> bool | None:
    """Beside something else in a cell a number is not held to the length its row was dealt."""
    return free_gen(gen, run) if _lengths_of(gen) is None else False


def _free_body(case: Case, run: _Run) -> bool | None:
    parts: list[bool | None] = []
    for part in case.parts:
        if part.gen is not None:
            parts.append(_free_inside(part.gen, run))
        elif part.mix is not None:
            # Which case it takes is a share.
            parts.append(False)
        elif part.switch is not None:
            parts.append(_all_free([_free_body(b, run) for _, b in branch_bodies(part.switch)]))
    return _all_free(parts)


def _all_free(parts: Sequence[bool | None]) -> bool | None:
    return False if False in parts else True if True in parts else None


@dataclass(frozen=True, slots=True)
class PickDeck:
    """The deck a member's cell was picked by before anything in it was drawn."""

    stream_id: str
    weights: Sequence[int]


def pick_deck_of(spec: SequenceSpec) -> PickDeck | None:
    """The deck that dealt this member its case, or its length group; None for any other shape."""
    if spec.mix is not None:
        cases = len(spec.mix.cases)
        if cases == 0:
            return None
        return PickDeck(f"{spec.name}#switch", deck.percent_weights(spec.mix.percent, cases))
    if spec.gen is not None:
        return pick_deck_of_gen(spec.gen, spec.name or "")
    if spec.branches:
        return pick_deck_of_gen(spec.branches[0].gen, f"{spec.name}#if0")
    return None


def pick_deck_of_gen(gen: Gen, stream_id: str) -> PickDeck | None:
    """The deck that dealt a number its length group."""
    lengths = _lengths_of(gen)
    if lengths is None:
        return None
    weights = deck.percent_weights(gen.attrs.get("percent"), len(lengths))
    return PickDeck(f"{stream_id}#lenpct", weights)


def picks_of(pick: PickDeck | None, count: int, run: _Run) -> Callable[[int], int | None]:
    """The picks of a column built in memory over ``count`` positions, by position."""
    # On one row alone the column was dealt by a draw.
    if pick is None or (run.per_row and count == 1):
        return lambda _position: None
    dealt = per_row.layout_deck(run, count, pick.weights, (run.config.seed, pick.stream_id))
    return lambda position: deck.category_at(dealt, position)


def keeping_pick(gen: Gen, pick: int | None) -> Gen:
    """The generator held to the length group its row was dealt."""
    lengths = None if pick is None else _lengths_of(gen)
    if lengths is None or pick is None:
        return gen
    return Gen(gen.type, number.with_length(gen.attrs, lengths[pick]))


def _lengths_of(gen: Gen) -> list[number.LengthChoice] | None:
    if (gen.attrs.get("repeat") or "").strip():
        return None
    return number_length_choices_of(gen)
