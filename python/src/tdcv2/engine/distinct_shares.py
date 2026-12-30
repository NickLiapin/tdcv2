"""The shares of a ``<distinct>``: which of its members are dealt from decks over the same rows, so
that the decks can be dealt together, and which cell of a row gives way when two hold one text.

A ``<distinct>`` compares the finished texts of a row. Left to a redraw alone it broke the shares
it met: the cell drawn again was a card no deck held. So the decks of a group are dealt together
first (``joint_deal.py``), and what still collides afterwards — a number beside a list, a list
under another ``parent=`` — is settled a row at a time (``distinct_repair.py``), the cell that
holds no share giving way to the one that does.

The port of the reference's ``distinct-shares.ts``.
"""

from __future__ import annotations

from collections.abc import Callable, Collection, Iterable, Mapping, Sequence
from dataclasses import dataclass
from typing import TYPE_CHECKING

from ..distribution import deck
from ..distribution.joint_deal import CardText, JointMember, crowd_of, deal_together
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


def joint_decks_of(
    specs: Sequence[SequenceSpec],
    env_groups: Iterable[Sequence[str]],
    alone: Collection[str],
    seed: str,
    inject: str,
    listed: Listed,
) -> JointDecks:
    """The decks of every ``<distinct>`` of this build, those of each group dealt together.
    ``alone`` names the columns that keep a deck of their own: a member of a ``<uniq>`` is dealt
    over the whole run."""
    joint: dict[str, deck.Deck] = {}

    def deal(sources: Iterable[Source]) -> None:
        by_rows: dict[tuple[str, ...], list[Source]] = {}
        for source in sources:
            if source.stream_id not in joint:  # dealt with another group already
                by_rows.setdefault(source.rows, []).append(source)
        for held in by_rows.values():
            if len(held) < 2:
                continue
            decks = deal_together(
                [
                    JointMember(
                        deck.deck_of(s.weights, permute.key(seed, s.stream_id)),
                        s.text_of,
                        s.crowd(),
                    )
                    for s in held
                ]
            )
            joint.update((s.stream_id, dealt) for s, dealt in zip(held, decks, strict=True))

    by_name = {spec.name: spec for spec in specs}
    for group in env_groups:
        members = [by_name[name] for name in group if name in by_name and name not in alone]
        deal([source for spec in members for source in sources_of(spec, inject, listed)])
    for spec in specs:
        if not spec.distinct_groups or spec.name in alone:
            continue
        for group in spec.distinct_groups:
            deal([source for name in group for source in sources_of_field(spec, name, listed)])
    return joint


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
        return _of_gen(spec.gen, name, rows, listed)
    if spec.mix is not None:
        return _of_mix(spec.mix, f"{name}#switch", rows, inject)
    if spec.branches is not None and len(spec.branches) == 1:
        branch = spec.branches[0]
        over = rows if branch.if_expr is None else (parent, "if", branch.if_expr.strip())
        return _of_gen(branch.gen, f"{name}#if0", over, listed)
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
            out += _of_case(entry.value, f"{name}#sw{k}", over, inject, listed)
    if sw.fallback is not None:
        over = (parent, "not", sw.on, *sorted(taken))
        out += _of_case(sw.fallback, f"{name}#swdef", over, inject, listed)
    return out


def _of_case(
    case: Case, stream_id: str, rows: tuple[str, ...], inject: str, listed: Listed
) -> list[Source]:
    """A case whose whole value is one generator or one mix."""
    for p, part in enumerate(case.parts):
        if not list_items.is_sole_part(case, part):
            continue
        if part.gen is not None:
            return _of_gen(part.gen, f"{stream_id}#p{p}", rows, listed)
        if part.mix is not None:
            return _of_mix(part.mix, f"{stream_id}#p{p}", rows, inject)
    return []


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
        values, weights = shared
        given = (value for value, weight in zip(values, weights, strict=True) if weight > 0)
        first = next(given, None)
        return DEALT if any(value != first for value in given) else FIXED
    keeps_share = (
        gen.attrs.get("sample") == "exact"
        or (
            gen.type == "advanced_regex"
            and advanced_regex.has_weighted_choice(gen.attrs.get("value", ""))
        )
        or (gen.type == "template" and per_row._pack_needs_whole_column(gen, run))
    )
    return DEALT if keeps_share else DRAWN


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
