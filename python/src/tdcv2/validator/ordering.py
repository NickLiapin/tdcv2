"""TDC344: ``<``, ``>``, ``<=`` or ``>=`` between values that have no order.

The four compare numbers, and dates written year first (:mod:`..expr.moment`). Between anything
else they are false on every row, and nothing in the output says why: ``Paid > Ordered`` over dates
printed as ``05/13/2024`` marked no order as paid. What the config shows of that is said here —
the format a column prints its dates in, and a value written into the expression itself.
"""

from __future__ import annotations

import math
from collections.abc import Callable
from dataclasses import dataclass

from ..date import formatter
from ..date.plain import DateError, PlainDateTime, to_epoch_millis
from ..expr.chain import chain_of
from ..expr.moment import moment_of
from ..expr.parse import Binary, Member, Name, Node, Num, Str, Unary
from ..generators import imperfections
from ..lib import numbers


@dataclass(frozen=True, slots=True)
class PrintedDate:
    """A column that prints dates: what one looks like, and whether dates like it can be
    compared."""

    sample: str
    year_first: bool


#: A name, and the dates printed under it; ``None`` for a column that prints something else.
Named = tuple[str, "PrintedDate | None"]

#: Every part of it is told apart from every other, so a day in the month's place shows.
_SAMPLE = PlainDateTime(2034, 11, 25, 13, 46, 58)

#: The two template paths the engine draws a date for itself.
_DATE_TEMPLATES = ("person.b_day", "date.range")

_ORDERINGS = ("<", ">", "<=", ">=")


class DateColumns:
    """The columns of a config that print dates, by every name an expression can read them under."""

    __slots__ = ("_found",)

    def __init__(self) -> None:
        self._found: dict[str, PrintedDate | None] = {}

    def add(self, name: str, date: PrintedDate | None) -> None:
        """One name for two columns, a pool's field and the row's own, says nothing about
        either."""
        self._found[name] = None if name in self._found else date

    def get(self, name: str) -> PrintedDate | None:
        return self._found.get(name)


def dates_of(name: str, parts: list[dict[str, str]], locale: str) -> list[Named]:
    """The names one ``<sequence>`` is read by: its own, and one for each field."""

    def field_of(attrs: dict[str, str]) -> str:
        return (attrs.get("name") or "").strip()

    # Several parts are written one after another, and what they make is a text.
    own = [attrs for attrs in parts if not field_of(attrs)]
    whole = own[0] if len(own) == 1 and "if" not in own[0] else None
    return [
        (name, printed_date(whole, locale) if whole is not None else None),
        *(
            (f"{name}.{field_of(attrs)}", printed_date(attrs, locale))
            for attrs in parts
            if field_of(attrs)
        ),
    ]


def prints_no_number(attrs: dict[str, str]) -> bool:
    """A date printed with anything but digits in it.

    ``YYYY`` and ``YYYYMMDD`` print numbers, and an anomaly multiplies those. A date measured with
    ``of=`` refuses ``anomaly=`` for its own reason.
    """
    if attrs.get("type") == "date":
        drawn = not (attrs.get("of") or "").strip()
    else:
        drawn = attrs.get("type") == "template" and attrs.get("value") in _DATE_TEMPLATES
    fmt = attrs.get("format", "L")
    if not drawn or not fmt.strip():
        return False
    try:
        return imperfections.spikeable(formatter.format_date_time(_SAMPLE, fmt, "en")) is None
    except DateError:
        return False  # a format nobody can print has a diagnostic of its own


def printed_date(attrs: dict[str, str], env_locale: str) -> PrintedDate | None:
    """What one date generator prints; ``None`` when it is no date, or prints one as a number."""
    if attrs.get("type") != "date" or "mask" in attrs or (attrs.get("repeat") or "").strip():
        return None
    fmt = (attrs.get("format") or "").strip() or "L"
    try:
        sample = formatter.format_date_time(
            _SAMPLE, fmt, (attrs.get("local") or "").strip() or env_locale
        )
    except DateError:
        return None  # a format nobody can print has a diagnostic of its own
    # `YYYYMMDD`, `M` and `HH` print numbers, and numbers they are to a comparison.
    if not math.isnan(numbers.parse(sample)):
        return None
    moment = moment_of(sample)
    second = to_epoch_millis(_SAMPLE) // 1000
    minute = second - _SAMPLE.second
    day = minute - _SAMPLE.minute * 60 - _SAMPLE.hour * 3600
    return PrintedDate(sample, moment is not None and moment[0] in (day, minute, second))


def complaint(node: Binary, dates: Callable[[str], PrintedDate | None]) -> tuple[str, str] | None:
    """What TDC344 says of one comparison, message and hint: the first thing in it with no
    order."""
    if node.op not in _ORDERINGS:
        return None
    return _column_complaint(node, dates) or _word_complaint(node)


def _column_complaint(
    node: Binary, dates: Callable[[str], PrintedDate | None]
) -> tuple[str, str] | None:
    """A column whose dates cannot be compared, or that is compared with a number."""
    for side, other in ((node.left, node.right), (node.right, node.left)):
        column = _column_named(side)
        date = None if column is None else dates(column)
        if date is None:
            continue
        if not date.year_first:
            return (
                f'"{column}" prints dates like {date.sample}, '
                f'and "{node.op}" cannot put them in order',
                f'Dates are compared when they are written year first: give "{column}" '
                'format="YYYY-MM-DD", or "YYYY-MM-DD HH:mm" to keep the time. To print it as it '
                f'is, compare a second column: <gen type="date" of="{column}" plus="0d" '
                'format="YYYY-MM-DD"/>.',
            )
        if _is_number(other):
            return (
                f'"{column}" prints dates, and here "{node.op}" compares it with a number',
                f"Put the date in quotes: {column} {node.op} '2024-07-01'. "
                "Without them 2024-07-01 is a subtraction.",
            )
    return None


def _word_complaint(node: Binary) -> tuple[str, str] | None:
    """A quoted text that is neither a number nor a date."""
    for side in (node.left, node.right):
        if not isinstance(side, Str) or not math.isnan(numbers.parse(side.value)):
            continue
        if moment_of(side.value) is not None:
            continue
        return (
            f'"{side.value}" is neither a number nor a date, so "{node.op}" is false on every row',
            '"<", ">", "<=" and ">=" compare numbers, and dates written year first: '
            "'2024-07-01' or '2024-07-01 10:30'. To compare texts, use \"==\" or \"===\".",
        )
    return None


def _column_named(node: Node) -> str | None:
    if isinstance(node, Name):
        return node.value
    return node.dotted if isinstance(node, Member) else None


def _is_number(node: Node) -> bool:
    """A number written out, or arithmetic over nothing but such numbers."""
    if isinstance(node, Unary):
        return _is_number(node.operand)
    if isinstance(node, Binary):
        first, operators = chain_of(node)
        return _is_number(first) and all(_is_number(each.right) for each in operators)
    return isinstance(node, Num)
