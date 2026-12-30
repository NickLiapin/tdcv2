"""Numbers read and written the way the reference implementation reads and writes them.

Every message that quotes a number — "percentages sum to 99.5", "value 20 is out of range" — has
to read the same in all three languages, because the tests compare the text. JavaScript's rule is
that a whole number carries no decimal point: ``100`` and not ``100.0``. Python's ``str`` disagrees
about exactly that, so the conversion goes through here rather than through ``str``.

Reading has the same problem from the other side. ``float`` accepts things JavaScript rejects —
``1_000`` as a thousand, ``inf`` as infinity — and a filter argument written by a config author
has to be accepted or refused identically everywhere.
"""

from __future__ import annotations

import math
import re
from collections.abc import Iterable
from decimal import ROUND_HALF_UP, Context, Decimal

from . import text

_DECIMAL = re.compile(r"^[+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?$", re.ASCII)
_WHOLE = re.compile(r"^[+-]?[0-9]+\Z")
_RADIX = re.compile(r"^0([xX])([0-9a-fA-F]+)$|^0([oO])([0-7]+)$|^0([bB])([01]+)$")


def to_text(value: float) -> str:
    """``value`` as JavaScript's ``String(value)`` would write it."""
    if math.isnan(value):
        return "NaN"
    if math.isinf(value):
        return "Infinity" if value > 0 else "-Infinity"
    # The ordinary cell, and exact: below 2^53 every whole double is the integer it prints.
    if value == int(value) and abs(value) < 9007199254740992:
        return str(int(value))

    # Python finds the same shortest digits as JavaScript and switches to an exponent somewhere
    # else, so the digits are taken from its text and laid out by ECMAScript's rule: plain from
    # 1e-6 up to 1e21, an exponent outside.
    sign = "-" if value < 0 else ""
    mantissa, _, power = repr(abs(value)).partition("e")
    whole, _, fraction = mantissa.partition(".")
    digits = (whole + fraction).lstrip("0")
    # Where the decimal point stands in `digits`: the value is 0.digits × 10^point.
    point = int(power or "0") + len(whole) - (len(whole) + len(fraction) - len(digits))
    digits = digits.rstrip("0")
    if point > 21 or point <= -6:
        tail = f".{digits[1:]}" if len(digits) > 1 else ""
        return f"{sign}{digits[0]}{tail}e{'-' if point < 1 else '+'}{abs(point - 1)}"
    if point <= 0:
        return f"{sign}0.{'0' * -point}{digits}"
    if point >= len(digits):
        return sign + digits.ljust(point, "0")
    return f"{sign}{digits[:point]}.{digits[point:]}"


def with_point(units: str, decimals: int) -> str:
    """A whole number of units of the last decimal place, with the point put back.

    ``149`` at two decimals is ``1.49``. Exact, where ``149 / 100`` printed is only as good as the
    division.
    """
    if decimals == 0:
        return units
    sign = "-" if units.startswith("-") else ""
    digits = units[len(sign) :].rjust(decimals + 1, "0")
    return f"{sign}{digits[:-decimals]}.{digits[-decimals:]}"


def add_up(values: Iterable[float]) -> float:
    """The doubles added left to right.

    Python's own ``sum`` compensates the rounding from 3.12 on, so one config printed
    ``0.9999999999999999`` under 3.11 — and in the four other languages — and ``1`` under 3.12.
    """
    total = 0.0
    for value in values:
        total += value
    return total


#: Room for every digit of a value below 1e21 and of its decimals. The default context holds 28
#: digits and refuses a longer answer.
_WIDE = Context(prec=1200)


def to_fixed(value: float, decimals: int) -> str:
    """``value`` rounded to ``decimals`` places, as JavaScript's ``toFixed`` rounds it.

    Ties go away from zero, and the tie is decided on the number the double ACTUALLY holds, not on
    the short decimal that prints back as it. Those two rules disagree more often than they look
    like they should: 1.005 is stored as 1.00499999999999989, so it rounds DOWN to 1.00 — and a
    port that rounded the printed "1.005" instead would answer 1.01 and diverge on money columns.
    """
    if math.isnan(value) or math.isinf(value) or abs(value) >= 1e21:
        return to_text(value)
    quantum = Decimal(1).scaleb(-decimals)
    rounded = Decimal(value).quantize(quantum, rounding=ROUND_HALF_UP, context=_WIDE)
    if rounded == 0:
        # A value that rounds to zero prints as zero, without the sign JavaScript's toFixed keeps
        # ("-0.00"): it compared unequal to 0.00 and read as a bug in a report, and the Java port
        # printed 0.00 all along. One rule in all five now.
        return format(abs(rounded), "f")
    return format(rounded, "f")


def plain_number(raw: str) -> float:
    """A number as a data file writes it: digits, one point, an exponent. NaN for anything else.

    ``float`` also reads ``1_000`` and the digits of other scripts. A column of someone else's
    export has to be accepted or refused the same way in all five.
    """
    body = text.trim(raw)
    return float(body) if _DECIMAL.match(body) else float("nan")


def plain_whole(raw: str) -> float:
    """The same for an attribute that counts: ``5`` and ``+5``, and not ``5.0`` or ``1e2``."""
    body = text.trim(raw)
    return float(body) if _WHOLE.match(body) else float("nan")


def decimal(raw: str) -> float:
    """A plain number, spaces around it aside; ``ValueError`` for anything else."""
    value = plain_number(raw)
    if value != value:
        raise ValueError(raw)
    return value


def whole(raw: str) -> int:
    """The same for an attribute that counts: ``5`` and ``+5``, and not ``5.0`` or ``1_0``."""
    body = text.trim(raw)
    if not _WHOLE.match(body):
        raise ValueError(raw)
    return int(body)


def parse(raw: str) -> float:
    """``raw`` as JavaScript's ``Number(raw)`` would read it; NaN when it is not a number.

    Blank is zero, which is JavaScript's rule and the one the filter arguments rely on:
    ``slice:,4`` means "from the start".
    """
    body = text.trim(raw)
    if body == "":
        return 0.0
    if body in ("Infinity", "+Infinity"):
        return float("inf")
    if body == "-Infinity":
        return float("-inf")
    radix = _RADIX.match(body)
    if radix:
        groups = [g for g in radix.groups() if g is not None]
        base = {"x": 16, "o": 8, "b": 2}[groups[0].lower()]
        return float(int(groups[1], base))
    if not _DECIMAL.match(body):
        return float("nan")
    return float(body)
