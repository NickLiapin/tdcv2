"""The date words a locale ships — ``DATE_LOCALE.json`` beside its name lists.

Months (with the in-a-date form every shipped file carries), weekdays, and the ``L``/``LL`` layouts.
``LLL``/``LLLL`` are taken when the file writes them and derived otherwise — ``LL`` plus the time,
the weekday in front — because a derived long form in the right language beats a fully English date.
"""

from __future__ import annotations

import json
from typing import Any

from ..date.locales import DateLocale
from ..lib.text import not_utf8, plain_text

_LISTS = {"months": 12, "monthsShort": 12, "weekdays": 7, "weekdaysShort": 7, "monthsInDate": 12}


def parse(data: bytes, path: str, name: str) -> DateLocale | str:
    """The table, or the sentence about what is wrong with the file.

    The sentence is for a date that needs the table. Said while the packs are listed, it would stop
    runs that print no date at all.
    """
    try:
        text = plain_text(data.decode("utf-8"))
    except UnicodeDecodeError:
        return f"data-pack file {not_utf8(path)}"
    try:
        table = _fields(json.loads(text))
    except ValueError:
        return f'data-pack file "{path}" is not valid JSON'
    formats = _fields(table.get("formats"))
    fault = _fault(table, formats)
    if fault is not None:
        return f'data-pack file "{path}" has no {fault}'

    def long(key: str, derived: str) -> str:
        written = formats.get(key)
        return written if isinstance(written, str) else derived

    in_date = table.get("monthsInDate")
    ll = formats["LL"]
    return DateLocale(
        name=name,
        months=tuple(table["months"]),
        months_short=tuple(table["monthsShort"]),
        weekdays=tuple(table["weekdays"]),
        weekdays_short=tuple(table["weekdaysShort"]),
        formats={
            "L": formats["L"],
            "LL": ll,
            "LLL": long("LLL", f"{ll} HH:mm"),
            "LLLL": long("LLLL", f"dddd, {ll} HH:mm"),
        },
        months_in_date=None if in_date is None else tuple(in_date),
    )


def _fault(table: dict[str, Any], formats: dict[str, Any]) -> str | None:
    """The first field the table cannot do without, or that is there and unreadable."""
    for key, length in _LISTS.items():
        value = table.get(key)
        if key == "monthsInDate" and key not in table:
            continue
        whole = isinstance(value, list) and len(value) == length
        if not whole or not all(isinstance(x, str) for x in value):
            return f'list of {length} names in "{key}"'
    missing = next((key for key in ("L", "LL") if not isinstance(formats.get(key), str)), None)
    return None if missing is None else f'"{missing}" in "formats"'


def _fields(value: object) -> dict[str, Any]:
    return value if isinstance(value, dict) else {}
