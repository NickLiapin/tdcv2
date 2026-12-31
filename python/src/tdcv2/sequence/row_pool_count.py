"""``count=`` of a per-row pool — how many members ONE row's table holds.

Kept apart from the build so the validator and the engine read the attribute with the same
function: three spellings, and anything else is not a count.

    count="3"      every row three members
    count="1..4"   each row draws its own size, both ends included
    count="Size"   the whole number the row holds in its column Size

Zero is a size like any other — an order with no lines, a customer with no address — so a
per-row pool, unlike a run-wide one, may be empty.
"""

from __future__ import annotations

import re
from dataclasses import dataclass

from ..lib.text import trim

# The most members one row's pool may hold. Only that row's table is in memory at a time.
ROW_POOL_MAX_MEMBERS = 10_000

_WHOLE = re.compile(r"[0-9]+")
_RANGE = re.compile(r"([0-9]+)\.\.([0-9]+)")
_NAME = re.compile(r"[A-Za-z_][A-Za-z0-9_]*")


@dataclass(frozen=True, slots=True)
class RowPoolCount:
    """One of the three spellings: ``fixed`` (``n``), ``range`` (``lo``..``hi``) or ``column``."""

    kind: str
    n: int = 0
    lo: int = 0
    hi: int = 0
    column: str = ""


def parse_row_pool_count(raw: str | None) -> RowPoolCount | None:
    """``count=`` as one of the three spellings, or ``None`` when it is none of them.

    A fraction, a range that counts down, a size past :data:`ROW_POOL_MAX_MEMBERS`, or anything
    that is not a number and not a name. Whether a name is a column declared above is the
    validator's question, not this one's.
    """
    text = trim(raw or "")
    if _WHOLE.fullmatch(text):
        n = int(text)
        return RowPoolCount("fixed", n=n) if n <= ROW_POOL_MAX_MEMBERS else None
    found = _RANGE.fullmatch(text)
    if found:
        lo, hi = int(found.group(1)), int(found.group(2))
        if lo <= hi <= ROW_POOL_MAX_MEMBERS:
            return RowPoolCount("range", lo=lo, hi=hi)
        return None
    return RowPoolCount("column", column=text) if _NAME.fullmatch(text) else None


def declares_lifetime(attrs: dict[str, str]) -> bool:
    """True when a ``<pool>`` says how long its table lasts — ``per=`` (a row, or a column's value)
    or ``renew=`` (until the next row where a condition holds). Without either it is built once."""
    return "per" in attrs or "renew" in attrs
