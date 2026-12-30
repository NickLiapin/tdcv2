"""TDC345: a ``<distinct>`` whose members cannot all keep the shares they write.

Members that stand on the same rows are dealt together, and every ``percent=`` stays exact as long
as an arrangement exists. Two things take it away, and both are in the config before the run. One
text asked for on more than 100% of the rows between the members: on some row two of them have to
hold it. And members that share a text while one stands on every row and the other on some of them,
by ``parent=``, ``if=`` or a ``<switch>``: they are dealt apart, and where they meet one is drawn
again. The run still keeps the members different, so this is a warning.

Only the lists and cases the config writes are read. A file or a pack is left to the run.
"""

from __future__ import annotations

import math
from collections.abc import Iterator, Sequence
from typing import NamedTuple

from ..distribution import deck
from ..engine.distinct_shares import Source, sources_of, sources_of_field
from ..lib.text import split_list
from ..model.config import Gen
from ..parser import config_builder
from ..parser.config_builder import attributes


class Member(NamedTuple):
    """One member of a group: the name it is written under, and its decks."""

    name: str
    sources: list[Source]


class Problem(NamedTuple):
    """One warning, and the ``<distinct>`` it is about."""

    group: object
    message: str
    hint: str


def check(container, inject: str) -> Iterator[Problem]:
    """Every ``<distinct>`` of an ``<env>`` or a ``<pool>``: around sequences, and inside each of
    them."""
    specs = {spec.name: spec for spec in config_builder.columns_of(container)[0]}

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
                yield from _report(el, [member(name) for name in _names(el, _COLUMNS)])
            if tag in ("distinct", "uniq"):
                yield from inside(el)
            if tag != "sequence":
                continue
            sequence = attributes(el.attr()).get("name", "")
            for group in _open_children(el):
                if group.name.text == "distinct":
                    fields = _names(group, ("gen",))
                    yield from _report(group, [field(sequence, name) for name in fields])

    return inside(container)


_COLUMNS = ("sequence", "mix", "switch")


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


def _report(group, members: Sequence[Member]) -> Iterator[Problem]:
    """One warning a group: a text with no room, or else two members dealt apart."""
    said = _overfull(members) or _dealt_apart(members)
    if said is not None:
        yield Problem(group, *said)


def _overfull(members: Sequence[Member]) -> tuple[str, str] | None:
    """The text the members ask for on more rows than there are, the most crowded of them."""
    by_rows: dict[tuple[str, ...], list[Source]] = {}
    for member in members:
        for source in member.sources:
            by_rows.setdefault(source.rows, []).append(source)
    worst: tuple[str, float] | None = None
    for sources in by_rows.values():
        if len(sources) < 2 or not any(source.asked for source in sources):
            continue
        shares: dict[str, float] = {}
        for source in sources:
            for text, share in _text_shares(source).items():
                shares[text] = shares.get(text, 0.0) + share
        for text, share in shares.items():
            # A sum of fractions: a hair over one is one.
            if share > (1.0 if worst is None else worst[1]) + 1e-9:
                worst = (text, share)
    if worst is None:
        return None
    text, share = worst
    percent = math.floor(share * 10_000 + 0.5) / 100
    shown = str(int(percent)) if percent == int(percent) else repr(percent)
    return (
        f'the members of this <distinct> ask for "{text}" on {shown}% of the rows between them, '
        "so their shares cannot all be kept",
        "Only one member of a row can hold a text, so its shares may add up to 100% at most. "
        "Lower one of them, or take the text out of one member.",
    )


def _dealt_apart(members: Sequence[Member]) -> tuple[str, str] | None:
    """A member on every row and one on some of them that can print the same text."""
    for whole in members:
        for part in members:
            text = None if part is whole else _common_text(whole, part)
            if text is None:
                continue
            return (
                f'"{whole.name}" and "{part.name}" can both print "{text}", and "{part.name}" '
                "stands on some of the rows only: where they meet one is drawn again, so a share "
                "moves",
                "Members that stand on the same rows are dealt together and keep their shares. "
                "Give the two the same parent= or if=, or lists with no text in common.",
            )
    return None


def _common_text(whole: Member, part: Member) -> str | None:
    """A text of ``whole``, dealt over every row, that ``part`` prints on some, when either wrote
    shares."""
    for wide in whole.sources:
        if wide.rows:
            continue
        texts = _text_shares(wide)
        for narrow in part.sources:
            if not narrow.rows or not (wide.asked or narrow.asked):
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
