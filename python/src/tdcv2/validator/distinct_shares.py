"""TDC345: a ``<distinct>`` whose members cannot all keep the shares they write.

Members are dealt together, and every ``percent=`` stays exact as long as an arrangement exists.
Two things take it away, and both are in the config before the run. A text asked for on more rows
than there are, on all of them or on those a ``parent=``, an ``if=`` or a ``<case>`` picks: on some
row two members have to hold it, or one is left with nothing to print. And a member on rows that no
plain list tells: it is dealt on its own, and where it meets another one is drawn again. The run
still keeps the members different, so this is a warning.

Only the lists and cases the config writes are read. A file or a pack is left to the run.
"""

from __future__ import annotations

import math
from collections.abc import Callable, Iterator, Sequence
from typing import NamedTuple

from ..distribution import deck
from ..engine.distinct_shares import (
    Columns,
    Place,
    Source,
    is_column_of,
    place_of,
    plain_gen_of,
    plain_lists_of,
    sources_of,
    sources_of_field,
)
from ..lib.text import split_list
from ..model.config import Gen, SequenceSpec
from ..parser import config_builder
from ..parser.config_builder import attributes


class Member(NamedTuple):
    """One member of a group: the name it is written under, and its decks."""

    name: str
    sources: list[Source]


#: Where a source stands: a place, "unread" when a pack or a file says so, None when no list does.
PlaceOf = Callable[[Source], "Place | str | None"]


class Problem(NamedTuple):
    """One warning, and the ``<distinct>`` it is about."""

    group: object
    message: str
    hint: str


def check(container, inject: str) -> Iterator[Problem]:
    """Every ``<distinct>`` of an ``<env>`` or a ``<pool>``: around sequences, and inside each of
    them."""
    sequences, *groups = config_builder.columns_of(container)
    specs = {spec.name: spec for spec in sequences}
    where = _places_of(sequences, {name for kind in groups for group in kind for name in group})

    def member(name: str) -> Member:
        spec = specs.get(name)
        return Member(name, [] if spec is None else sources_of(spec, inject, _written))

    def field(sequence: str | None, name: str) -> Member:
        spec = specs.get(sequence)
        return Member(name, [] if spec is None else sources_of_field(spec, name, _written))

    def inside(wrapper) -> Iterator[Problem]:
        for el in _open_children(wrapper):
            tag = el.name.text
            if tag == "pool":
                yield from check(el, inject)
            if tag == "distinct":
                yield from _report(el, [member(name) for name in _names(el, _COLUMNS)], where)
            if tag in ("distinct", "uniq"):
                yield from inside(el)
            if tag != "sequence":
                continue
            sequence = attributes(el.attr()).get("name", "")
            for group in _open_children(el):
                if group.name.text == "distinct":
                    fields = _names(group, ("gen",))
                    yield from _report(group, [field(sequence, name) for name in fields], where)

    return inside(container)


_COLUMNS = ("sequence", "mix", "switch")


def _places_of(specs: Sequence[SequenceSpec], moved: set[str]) -> PlaceOf:
    lists = plain_lists_of(specs, moved, _written)
    is_column = is_column_of(specs)

    def where(source: Source) -> Place | str | None:
        unread = False

        def values_of(column: str) -> Sequence[str] | None:
            nonlocal unread
            found = lists(column)
            if found is not None:
                return found.values
            gen = plain_gen_of(specs, moved, column)
            unread = unread or (gen is not None and gen.type in ("template", "file"))
            return None

        return place_of(source, lists, Columns(values_of, is_column)) or (
            "unread" if unread else None
        )

    return where


def _written(gen: Gen) -> tuple[Sequence[str], Sequence[int]] | None:
    """The values and the weights of a list the config writes."""
    attrs = gen.attrs
    if gen.type != "text" or attrs.get("order") == "sequential":
        return None
    values = split_list(attrs.get("value") or "")
    return values, deck.percent_weights(attrs.get("percent"), len(values))


def _open_children(element) -> list:
    children = [child.openCloseElement() for child in element.content().element()]
    return [child for child in children if child is not None]


def _names(group, tags: Sequence[str]) -> list[str]:
    """The names of the elements of these tags written in this group."""
    children = [
        child.openCloseElement() or child.selfClosingElement()
        for child in group.content().element()
    ]
    named = [attributes(c.attr()).get("name") for c in children if c and c.name.text in tags]
    return [name for name in named if name]


def _report(group, members: Sequence[Member], where: PlaceOf) -> Iterator[Problem]:
    """One warning a group: a text with no room, or else two members dealt apart."""
    said = _overfull(members, where) or _crowded_out(members, where) or _dealt_apart(members, where)
    if said is not None:
        yield Problem(group, *said)


class _Held(NamedTuple):
    """A source among the ones over the same rows, and the part of those rows it stands on."""

    source: Source
    part: float


def _overfull(members: Sequence[Member], where: PlaceOf) -> tuple[str, str] | None:
    """The text the members ask for on more rows than there are, the most crowded of them."""
    by_rows: dict[tuple[str, ...], list[_Held]] = {}
    for member in members:
        for source in member.sources:
            by_rows.setdefault(source.rows, []).append(_Held(source, 1.0))
            # Beside the members on every row it takes the part of the run it stands on.
            place = where(source) if source.rows else None
            if isinstance(place, Place):
                by_rows.setdefault((), []).append(_Held(source, _part_of_run(place)))
    worst: tuple[str, float] | None = None
    for held in by_rows.values():
        if len(held) < 2 or not any(one.source.asked for one in held):
            continue
        shares: dict[str, float] = {}
        for source, part in held:
            for text, share in _text_shares(source).items():
                shares[text] = shares.get(text, 0.0) + share * part
        for text, share in shares.items():
            # A sum of fractions: a hair over one is one.
            if share > (1.0 if worst is None else worst[1]) + 1e-9:
                worst = (text, share)
    return None if worst is None else _no_room_for(*worst, "")


def _no_room_for(text: str, share: float, where: str) -> tuple[str, str]:
    """Said of a text the members ask for on more than all of the rows; ``where`` names those
    rows."""
    return (
        f'{where}the members of this <distinct> ask for "{text}" on {_percent_of(share)}% of the '
        "rows between them, so their shares cannot all be kept",
        "Only one member of a row can hold a text, so its shares may add up to 100% at most. "
        "Lower one of them, or take the text out of one member.",
    )


class _Placed(NamedTuple):
    """A source on some of the rows, and the part of the run they are."""

    source: Source
    place: Place
    part: float


def _crowded_out(members: Sequence[Member], where: PlaceOf) -> tuple[str, str] | None:
    """The same on the rows some members stand on: a text asked for on more of them than there are,
    or a member on every row whose texts the others hold so often there that it runs out of
    them."""
    placed = [
        _Placed(source, place, _part_of_run(place))
        for member in members
        for source in member.sources
        if source.rows and isinstance(place := where(source), Place)
    ]
    for _, place, part in placed:
        if part == 0:
            continue
        # The least part of these rows on which the others hold each text.
        held: dict[str, float] = {}
        for other in placed:
            if not _is_within(place, other.place):
                continue
            for text, share in _text_shares(other.source).items():
                least = max(0.0, 1 - (1 - share) * other.part / part)
                held[text] = held.get(text, 0.0) + least
        # In the order the list writes them.
        values = [value for value in dict.fromkeys(place.list.values) if value in place.values]
        named = " or ".join(f'"{value}"' for value in values)
        rows = f'where "{place.list.stream_id}" is {named}, '
        for text, share in held.items():
            if share > 1 + 1e-9:
                return _no_room_for(text, share, rows)
        for member in members:
            if not member.sources or member.sources[0].rows:
                continue
            room = 0.0
            for text, share in _text_shares(member.sources[0]).items():
                room += min(max(0.0, 1 - held.get(text, 0.0)), share / part)
            if room > 1 - 1e-9:
                continue
            return (
                f'{rows}the other members of this <distinct> leave "{member.name}" enough texts '
                f"for {_percent_of(room)}% of the rows only, so a share moves",
                "Every row needs a text for each member that no other member holds there. "
                f'Give "{member.name}" more texts, or lower the shares of the others on those '
                "rows.",
            )
    return None


def _is_within(one: Place, other: Place) -> bool:
    """Is every row of one place a row of the other?"""
    return one.list.stream_id == other.list.stream_id and one.values <= other.values


def _percent_of(share: float) -> str:
    percent = math.floor(share * 10_000 + 0.5) / 100
    return str(int(percent)) if percent == int(percent) else repr(percent)


def _part_of_run(place: Place) -> float:
    """The part of the run's rows a place takes."""
    shape = deck.deck_shape(place.list.weights)
    taken = sum(
        weight
        for value, weight in zip(place.list.values, shape.a, strict=True)
        if value in place.values
    )
    return taken / shape.S


def _dealt_apart(members: Sequence[Member], where: PlaceOf) -> tuple[str, str] | None:
    """Two members that can print the same text, one of them on rows that no list tells."""
    for whole in members:
        for part in members:
            text = None if part is whole else _common_text(whole, part, where)
            if text is None:
                continue
            return (
                f'"{whole.name}" and "{part.name}" can both print "{text}", and "{part.name}" '
                "stands on rows that only the run can tell: where they meet one is drawn again, "
                "so a share moves",
                "Members are dealt together when they stand on the same rows, or when a plain list "
                "of values says which rows those are. Give the two the same parent= or if=, or "
                "lists with no text in common.",
            )
    return None


def _common_text(whole: Member, part: Member, where: PlaceOf) -> str | None:
    """A text both members print, ``part`` on some of the rows, when either wrote shares."""
    for wide in whole.sources:
        texts = _text_shares(wide)
        for narrow in part.sources:
            if not narrow.rows or not (wide.asked or narrow.asked):
                continue
            if wide.rows == narrow.rows or where(narrow) is not None:
                continue
            text = next((one for one in _text_shares(narrow) if one in texts), None)
            if text is not None:
                return text
    return None


def _text_shares(source: Source) -> dict[str, float]:
    """The part of its rows on which a deck prints each text, in the order of the list."""
    shape = deck.deck_shape(source.weights)
    shares: dict[str, float] = {}
    for card, weight in enumerate(shape.a):
        text = source.text_of(card)
        if weight > 0 and text is not None:
            shares[text] = shares.get(text, 0.0) + weight / shape.S
    return shares
