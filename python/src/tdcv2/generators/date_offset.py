"""``<gen type="date" of="Admitted" plus="3..10d">`` — a date measured from another date.

The interval is in almost every real record — admitted and discharged, ordered and shipped,
issued and expires, the start and end of a shift — and it could not be said at all. Two
independent date columns put the discharge BEFORE the admission on a third of the rows, and the
workaround people reach for, non-overlapping windows ("admitted in January, discharged April to
June"), throws away exactly what the interval is for: its length, and how that length is
distributed. "Most stay a week, a few stay months" had no way to be written.

A generator sees no other column, by design — that is what makes a column's values a function of
the seed and the row index alone. This reads a sibling, so it is resolved in the engine beside
``running`` and ``stat``, in declaration order, which is also why ``of=`` must name a column
declared ABOVE it.
"""

from __future__ import annotations

import re
from collections.abc import Callable

from ..date import parse as date_parse
from ..date.calendar import (
    ColumnOffset,
    OffsetSpec,
    add_step,
    apply_offset,
    parse_column_offset,
    parse_offset,
)
from ..date.formatter import format_date_time
from ..date.kept import drawn_date, keep_date, parts_of
from ..date.plain import PlainDateTime, in_printable_years
from ..lib.text import trim
from ..prng import rand, seekable
from ..prng.prng import Sfc32

#: The date behind a cell: its instant, :data:`NO_DATE`, or ``None`` when no date generator made
#: the cell and its text is all there is to read.
Instant = int | None

#: The cell came from a date generator and holds no date: ``missing=`` blanked it. Not the same as
#: no instant at all: ``missing_as="N/A"`` prints a word nobody may mistake for a date that TDC
#: failed to read. A value no instant can have, the lowest a 64-bit one could.
NO_DATE = -(2**63)

#: A date column's instants: the list the in-memory engine keeps beside the text, or — for a
#: streaming column, which has no list — a reader that answers one row at a time.
Instants = list[Instant] | Callable[[int], Instant]


class DateOffsetError(ValueError):
    """A source column an offset cannot read."""


def source_of(attrs: dict[str, str]) -> str:
    """The column this date is measured from, or ``""`` when the generator did not say."""
    return trim(attrs.get("of") or "")


def is_offset(gen) -> bool:
    """True when this ``<gen type="date">`` is an offset rather than a draw."""
    return gen is not None and gen.type == "date" and source_of(gen.attrs) != ""


def build(
    name: str,
    attrs: dict[str, str],
    source: list[str | None],
    instants: list[Instant] | None,
    count: int,
    seed: str,
    locale: str,
    keep_instants: bool,
    columns: dict | None = None,
    kept: list[bool] | None = None,
) -> tuple[list[str | None], list[int | None] | None]:
    """The offset column, and its own instants when a third column measures from it.

    One draw per row, and only when the offset is a RANGE: ``plus="7d"`` is a fixed distance and
    consumes no randomness at all. The draw comes from the column's own stream keyed by the row
    (:func:`offset_steps`), so no other column moves it and the streaming engines make it too.

    A row whose source is empty — outside a parent filter, or a source that was itself filtered —
    stays empty. There is no date to measure from, and inventing one would put a value in a cell
    the config said should have none.

    ``kept`` is the ``parent=`` filter the caller applies afterwards, when there is one: a row it
    blanks has no date to refuse, so a date it would carry off the calendar is not an error.
    """
    parsed = parse_offset(attrs.get("plus"))
    by_column = None if parsed.ok else parse_column_offset(attrs.get("plus"))
    distance = None if by_column is None else (columns or {}).get(by_column.column)
    # A bad plus=, or a column nobody declared, is a diagnostic, not a crash.
    unreadable = by_column is not None and distance is None
    if (parsed.offset is None and by_column is None) or unreadable:
        return ([None] * count, None)

    fmt = trim(attrs.get("format") or "") or "L"
    # Its own `local=` first, as on any other date: the offset is a date this column prints, and
    # the language it prints in is the column's to choose, not the environment's.
    print_in = attrs.get("local", locale)
    values: list[str | None] = [None] * count
    # An offset is itself a date this engine produced, so it keeps its own value when a THIRD
    # column measures from it — signed, expires a year later, remind a month before that.
    own: list[int | None] | None = [None] * count if keep_instants else None
    parts = parts_of(fmt) if keep_instants else 0

    for i in range(count):
        text = source[i] if i < len(source) else None
        if text is None or trim(text) == "":
            continue
        start = start_of_row(name, attrs, instants, i, text)
        if start is None:
            continue
        if by_column is not None and distance is not None:
            cell = distance[i] if i < len(distance) else None
            steps = steps_from_column(name, by_column, cell, i)
            if steps is None:
                continue
            landed = add_step(start, by_column.unit, steps)
        elif parsed.offset is not None:
            landed = apply_offset(start, parsed.offset, offset_steps(parsed.offset, seed, name, i))
        else:
            continue
        if not in_printable_years(landed):
            # A row the parent filter blanks afterwards has no date to refuse.
            if kept is not None and not kept[i]:
                continue
            raise outside_the_calendar(name, i)
        if own is not None:
            own[i] = keep_date(landed, parts)
        values[i] = format_date_time(landed, fmt, print_in)
    return (values, own)


def outside_the_calendar(column: str, i: int) -> DateOffsetError:
    """The refusal for an offset that carries row ``i`` past year 1 or year 9999.

    Refused rather than printed: a four-digit year has no spelling for year 0 or year 10000, and
    the calendar has no agreed day before year 1, so the answers that came out there — ``0000``,
    ``00-1``, ``10002``, a day apart between two implementations — were not dates anyone could
    use.
    """
    return DateOffsetError(
        f'date offset ("{column}"): on row {i + 1} the date lands outside the years 1 to 9999, '
        "and a date prints with a four-digit year. Shorten plus=, or keep the column it is "
        "measured from further from the edge of the calendar."
    )


def instant_at(instants: Instants, i: int) -> Instant:
    """Row ``i``'s instant, from a kept list or a streaming column's reader alike."""
    if callable(instants):
        return instants(i)
    return instants[i] if i < len(instants) else None


def start_of_row(
    name: str,
    attrs: dict[str, str],
    instants: Instants | None,
    i: int,
    text: str,
) -> PlainDateTime | None:
    """The date row ``i`` is measured FROM, or ``None`` when the row has none.

    Three readings, in this order:

    1. **The instant the cell was printed from.** A date this engine generated is remembered, so
       the offset works from the value and ``format=`` is free to be anything at all — the cell may
       read ``March 2`` or ``02.03.2026`` and the arithmetic is the same either way.
    2. **A date generator's cell with no date in it** (:data:`NO_DATE`). ``missing="0.1"`` blanked
       it, perhaps with a word (``missing_as="N/A"``). The offset has nothing to measure and the
       cell stays empty.
    3. **The text, read as ISO.** A cell no date generator made — a line of a file, a word of a
       list — has only its spelling. The ISO form has one reading in every locale, so it is
       accepted; anything else is refused rather than guessed at, because ``02/03/2026`` is the
       2nd of March in one locale and the 3rd of February in another.

    Asked cell by cell, because one column can hold both kinds: one ``<case>`` draws a date and the
    other prints a fixed one.
    """
    millis = None if instants is None else instant_at(instants, i)
    if millis is not None:
        return None if millis == NO_DATE else drawn_date(millis)
    try:
        return date_parse.date_time(trim(text)).value
    except Exception as error:
        raise DateOffsetError(
            f'date offset ("{name}"): "{text}" in column "{source_of(attrs)}" is not a date '
            "this can measure from. A date TDC generated carries its own value and any format= "
            "works; one read from a file or a pack has only its text, and only the ISO form "
            "(YYYY-MM-DD) means the same thing in every locale."
        ) from error


#: The largest whole number every implementation reads exactly — JavaScript's safe integer.
_MAX_SAFE = 9007199254740991
_WHOLE = re.compile(r"-?[0-9]+")


def steps_from_column(name: str, offset: ColumnOffset, cell: str | None, i: int) -> int | None:
    """How many steps row ``i`` moves when ``plus=`` names a column, or None when its cell is
    empty — ``missing=`` blanked it, or a parent filter left the row without one — and the date
    stays empty with it, as it does when the date it is measured from is missing.

    Only a whole number is a distance. A decimal is refused rather than rounded: ``1.5`` hours is
    ninety minutes, and silently landing on one or two hours would put a wrong time in a column
    that looks right. No draw is taken, so adding such a column moves no other value.
    """
    text = trim(cell or "")
    if text == "":
        return None
    n = int(text) if _WHOLE.fullmatch(text) else None
    if n is None or abs(n) > _MAX_SAFE:
        raise DateOffsetError(
            f'date offset ("{name}"): "{text}" in column "{offset.column}" on row {i + 1} is not '
            "a whole number. plus= reads the distance from that column, so it has to hold one — "
            "15, -3, 120; for a fraction of an hour, count in minutes."
        )
    return offset.sign * n


def offset_steps(offset: OffsetSpec, seed: str, column: str, i: int) -> int:
    """How many steps row ``i`` of the offset column ``column`` moves under a ranged ``plus=``.

    The draw comes from the column's own stream keyed by the row — the scheme every other drawn
    column uses. It used to come from the one stream the in-memory engine threads through the
    whole config, in declaration order, which had two costs: another ranged offset added ABOVE
    moved every value here, and row 5,000,000 could not be computed without the 4,999,999 before
    it, so a config holding a date offset could not stream at all.
    """
    return draw_steps(offset, seekable.generator(seed, column, i))


def draw_steps(offset: OffsetSpec, prng: Sfc32) -> int:
    """How many steps this row moves.

    A fixed offset takes no draw, which is what lets ``plus="7d"`` be added to a config without
    shifting any other column. A range takes one, or two when it holds more steps than one draw can
    name (see :func:`tdcv2.prng.rand.offset`).
    """
    if offset.lo == offset.hi:
        return offset.lo
    return offset.lo + rand.offset(prng, offset.hi - offset.lo + 1)


def lazy(
    name: str,
    attrs: dict[str, str],
    seed: str,
    locale: str,
    value_at: Callable[[str, int], str | None],
    has_column: Callable[[str], bool],
    instants_of: Callable[[str], Instants | None],
    keep: Callable[[int], bool] | None,
) -> tuple[Callable[[int], str | None], Callable[[int], int | None]]:
    """The offset column for the streaming engines: its text and its instants, row by row.

    Row ``i`` is measured from row ``i`` of its source and nothing else, with the same keyed draw
    the in-memory engine makes — so the bytes are the in-memory engine's, row by row. ``keep`` is
    the ``parent=`` filter, when there is one. The landed date is kept for the last row asked, so
    the text and the instant a later offset reads cost one measurement between them.
    """
    of = source_of(attrs)
    parsed = parse_offset(attrs.get("plus"))
    by_column = None if parsed.ok else parse_column_offset(attrs.get("plus"))
    fmt = trim(attrs.get("format") or "") or "L"
    print_in = attrs.get("local", locale)
    # The row and its date in ONE tuple, swapped in a single assignment, as the streaming
    # engine's own last-row cache does.
    last: list[tuple[int, PlainDateTime | None]] = [(-1, None)]

    def measure(i: int) -> PlainDateTime | None:
        if not has_column(of) or (keep is not None and not keep(i)):
            return None
        text = value_at(of, i)
        if text is None or trim(text) == "":
            return None
        start = start_of_row(name, attrs, instants_of(of), i, text)
        if start is None:
            return None
        if by_column is not None:
            if not has_column(by_column.column):
                return None
            steps = steps_from_column(name, by_column, value_at(by_column.column, i), i)
            if steps is None:
                return None
            landed = add_step(start, by_column.unit, steps)
        elif parsed.offset is not None:
            landed = apply_offset(start, parsed.offset, offset_steps(parsed.offset, seed, name, i))
        else:
            return None
        if not in_printable_years(landed):
            raise outside_the_calendar(name, i)
        return landed

    def landed_at(i: int) -> PlainDateTime | None:
        seen, landed = last[0]
        if seen == i:
            return landed
        landed = measure(i)
        last[0] = (i, landed)
        return landed

    def text_at(i: int) -> str | None:
        landed = landed_at(i)
        return None if landed is None else format_date_time(landed, fmt, print_in)

    def millis_at(i: int) -> int | None:
        landed = landed_at(i)
        return None if landed is None else keep_date(landed, parts_of(fmt))

    return (text_at, millis_at)
