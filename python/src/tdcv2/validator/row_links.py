"""The ways a ``row=`` link stops linking anything: a mixed ``order=``, members reading different
files, and members reading one file two ways.

``row="k"`` exists to keep a record together: every generator carrying the key reads the SAME line
of the CSV, so ``first_name`` and ``last_name`` belong to one person. The members are free to stand
in different sequences and in the cases of a ``<mix>`` or a ``<switch>``, so all of this is asked
once the whole ``<env>`` has been walked. The order used to be asked of one sequence at a time, and
the same link written over two of them passed.
"""

from __future__ import annotations

from collections.abc import Iterator, Sequence
from dataclasses import dataclass

from ..generators.file import csv_reading
from ..lib.text import trim


@dataclass(frozen=True, slots=True)
class Member:
    """A ``<gen>`` carrying a ``row=``, and the table its rows are."""

    #: A ``<pool>`` by name, or ``None`` for the run's own rows. A pool numbers its members apart
    #: from the run's rows, so one key in both is two links.
    table: str | None
    gen: object
    attrs: dict[str, str]

    def text(self, name: str) -> str:
        return trim(self.attrs.get(name) or "")


@dataclass(frozen=True, slots=True)
class Problem:
    """One complaint, and the attribute of ``gen`` it is about."""

    code: str
    message: str
    hint: str
    gen: object
    attr: str


def check(members: Sequence[Member]) -> list[Problem]:
    # A link is a key with more than one member, in the order the keys are met.
    links: dict[tuple[str | None, str], list[Member]] = {}
    for member in members:
        links.setdefault((member.table, member.text("row")), []).append(member)
    groups = [group for group in links.values() if len(group) > 1]
    return [problem for ask in (_order, _source) for group in groups for problem in ask(group)]


def _order(group: list[Member]) -> Iterator[Problem]:
    """``order="sequential"`` on SOME members of a link.

    It picks a line too — by the row's position. Two rules choosing the same line, and only one can
    win: measured on the files guide's own users.csv, John was paired with Johnson when John is
    Smith. Narrow on purpose: when EVERY member is sequential they agree and the records hold.
    """
    walking = [member for member in group if member.text("order") == "sequential"]
    if not walking or len(walking) == len(group):
        return
    yield Problem(
        "TDC282",
        f'order="sequential" on part of the row="{group[0].text("row")}" link: {len(walking)} of '
        f"{len(group)} members walk the file in order and {len(group) - len(walking)} pick a line "
        "per record, so they stop reading the same line",
        "row= exists to keep the fields of one record together. Either give every member of the "
        'link order="sequential", so they walk in step, or drop it from this one.',
        walking[0].gen,
        "order",
    )


def _source(group: list[Member]) -> Iterator[Problem]:
    """Members of one link that read DIFFERENT files, or one file two ways.

    One line of one file is what a link is, so two files under one key is not a request the engine
    can grant — and the two engines did not agree on how to fail it. The in-memory engine threw
    ``row link "k" cannot mix different file sources``: no code, no line, no file. The streaming
    engine granted it, pairing the two files by proportion, which for a 3-row file and a 2-row file
    gave ann/10, ann/10, ann/10, cal/20 — a join nobody asked for, printed as data. Two members
    legitimately read different columns of one file; that is what makes it a record.
    """
    first = group[0]
    for member in group[1:]:
        if member.text("src") == first.text("src"):
            yield from _reading(first, member)
        elif "src" in member.attrs:
            yield Problem(
                "TDC298",
                f'row="{member.text("row")}" links two different files: this one reads '
                f'"{member.text("src")}" and another member reads "{first.text("src")}"',
                "A link is one LINE of one file, so there is no line that belongs to both. Point "
                "every member of the link at the same src=, or give this one its own row= key.",
                member.gen,
                "src",
            )


def _reading(first: Member, member: Member) -> Iterator[Problem]:
    """Members of one link that read ONE file two ways.

    ``column="first_name"`` always skips the heading line, and ``column="2"`` counts it as data
    unless ``header="true"`` says otherwise — so line 3 of one is line 4 of the other, and James was
    printed beside Smith of the next record. Two delimiters cut the same line into different cells.
    What is compared is what the run will do, not the attributes: a named column agrees with a
    numbered one that has ``header="true"``, and ``delimiter="comma"`` with no delimiter at all.
    """
    one, other = csv_reading(first.attrs), csv_reading(member.attrs)
    if one is None or other is None:
        return
    intro = f'row="{member.text("row")}" reads one file two ways: '
    if one[1] != other[1]:
        here, there = ("skips", "reads") if other[1] else ("reads", "skips")
        yield Problem(
            "TDC298",
            f"{intro}this member {here} the first line and another member {there} it",
            "A link is one LINE of one file, and these two count the lines differently, so a "
            "record would be made of two. A column named by its heading always skips the first "
            'line; give every numbered one in the link header="true", or number them all.',
            member.gen,
            "header" if "header" in member.attrs else "row",
        )
    if one[0] != other[0]:
        yield Problem(
            "TDC298",
            f'{intro}this member splits a line at "{_shown(other[0])}" and another member at '
            f'"{_shown(one[0])}"',
            "A link is one LINE of one file, cut into cells one way. Give every member of the link "
            "the same delimiter=.",
            member.gen,
            "delimiter" if "delimiter" in member.attrs else "row",
        )


def _shown(delimiter: str) -> str:
    """A tab is printed the way ``delimiter=`` writes it."""
    return "\\t" if delimiter == "\t" else delimiter
