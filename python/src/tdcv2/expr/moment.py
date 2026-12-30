"""The date a text names, when it is written year first.

What ``<``, ``>``, ``<=`` and ``>=`` compare two dates by. ``2024-02-27``, ``2024/02/27`` and
``2024.02.27``, alone or followed by a time: ``2024-02-27 10:30``, ``2024-02-27T10:30:15.250Z``,
``2024-02-27T10:30+02:00``. No other spelling is read. ``03/04/2024`` is the third of April in one
country and the fourth of March in another, and a guess would put rows in the wrong order without
a word.
"""

from __future__ import annotations

import re

from ..date.plain import PlainDateTime, days_in_month, to_epoch_millis
from ..lib import text as text_lib

_YEAR_FIRST = re.compile(
    r"([0-9]{4})([./-])([0-9]{2})\2([0-9]{2})"
    r"(?:[T ]([0-9]{2}):([0-9]{2})(?::([0-9]{2})(?:\.([0-9]{1,9}))?)?"
    r"(?: ?(Z|[+-][0-9]{2}:?[0-9]{2}))?)?"
)

#: Whole seconds since 1970 in UTC, and the nanoseconds after them.
Moment = tuple[int, int]


def moment_of(text: str) -> Moment | None:
    """The moment ``text`` names, or ``None`` when it is no date written year first."""
    match = _YEAR_FIRST.fullmatch(text_lib.trim(text))
    if match is None:
        return None
    year, month, day, hour, minute, second = (int(match[i] or 0) for i in (1, 3, 4, 5, 6, 7))
    if year < 1 or not 1 <= month <= 12 or not 1 <= day <= days_in_month(year, month):
        return None
    if hour > 23 or minute > 59 or second > 59:
        return None
    ahead = _seconds_ahead(match[9])
    if ahead is None:
        return None
    local = to_epoch_millis(PlainDateTime(year, month, day, hour, minute, second)) // 1000
    return local - ahead, int((match[8] or "").ljust(9, "0"))


def _seconds_ahead(zone: str | None) -> int | None:
    """How far ahead of UTC ``+02:00`` is, in seconds. A time without a zone is in UTC."""
    if zone is None or zone == "Z":
        return 0
    hours, minutes = int(zone[1:3]), int(zone[-2:])
    if hours > 23 or minutes > 59:
        return None
    return (-1 if zone[0] == "-" else 1) * (hours * 3600 + minutes * 60)
