"""Arithmetic on the numbers as they are written: 0.1 + 0.2 is 0.3.

A double holds 0.1 as the nearest sum of powers of two, and an operation on two such stand-ins
answers about them: 0.1 + 0.2 came out 0.30000000000000004, 747 * 0.075 rounded to cents came out
a cent short, and 100 * 1.1 was greater than 110. Every number in a config and in a column is
written in tens, though, and a double still knows which one it stands for while that has no more
than fifteen digits. So each operator works on the written numbers, as whole numbers of some
1/10**n, and answers with the double nearest to the exact result.

A number with more digits than that (1/3, sqrt(2)) stands for itself, and the operation on it is the
double's own.
"""

from __future__ import annotations

import math
from collections.abc import Iterable

from ..math import tdc_math

#: The widest run of digits a double always gives back, as the first number past it.
_PAST_FIFTEEN_DIGITS = 1e15

#: The powers of ten a double holds exactly: a whole number over one of them is rounded once.
_TENS = [float(f"1e{n}") for n in range(23)]
_WIDEST_SCALE = len(_TENS) - 1


def decimal_of(x: float) -> tuple[int, int] | None:
    """The written number ``x`` stands for, or None when it takes more than fifteen digits.

    Given as ``(units, scale)``: ``units / 10**scale``, the sign on the units.
    """
    size = abs(x)
    # Written this way round, NaN leaves here too.
    if not size < _PAST_FIFTEEN_DIGITS:
        return None
    if size == math.floor(size):
        return int(x), 0
    # At the widest scale that fifteen digits reach, every number of no more digits shows itself:
    # most of those that are drawn or computed have more, and are told by this one look.
    widest = min(_WIDEST_SCALE, 14 - math.floor(math.log10(size)))
    while size * _TENS[widest] >= _PAST_FIFTEEN_DIGITS:
        widest -= 1
    while widest < _WIDEST_SCALE and size * _TENS[widest + 1] < _PAST_FIFTEEN_DIGITS:
        widest += 1
    ten = _TENS[widest]
    if math.floor(size * ten + 0.5) / ten != size:
        return None
    for scale in range(1, widest + 1):
        ten = _TENS[scale]
        units = math.floor(size * ten + 0.5)
        if units / ten == size:
            return (-units if x < 0 else units), scale
    return None


def _in_one_scale(a: tuple[int, int], b: tuple[int, int]) -> tuple[int, int, int]:
    """Both numbers in units of the smaller of their last places, and the power of ten it takes."""
    scale = max(a[1], b[1])
    return a[0] * 10 ** (scale - a[1]), b[0] * 10 ** (scale - b[1]), 10**scale


def plus(a: float, b: float) -> float:
    x = decimal_of(a)
    y = None if x is None else decimal_of(b)
    if x is None or y is None:
        return a + b
    m, n, ten = _in_one_scale(x, y)
    # One whole number over another is rounded once, whatever their size.
    return (m + n) / ten


def minus(a: float, b: float) -> float:
    return plus(a, -b)


def times(a: float, b: float) -> float:
    x = decimal_of(a)
    y = None if x is None else decimal_of(b)
    if x is None or y is None:
        return a * b
    return float((x[0] * y[0]) / 10 ** (x[1] + y[1]))


def divided_by(a: float, b: float) -> float:
    """A division by zero gives an infinity, as in JavaScript, rather than raising."""
    if b == 0:
        if a == 0 or math.isnan(a):
            return math.nan
        return math.copysign(math.inf, a) * math.copysign(1.0, b)
    x = decimal_of(a)
    y = None if x is None else decimal_of(b)
    if x is None or y is None:
        return a / b
    m, n, _ = _in_one_scale(x, y)
    return 0.0 if m == 0 else m / n


def remainder(a: float, b: float) -> float:
    """The EUCLIDEAN remainder, in ``[0, |b|)``. ``b`` is not zero."""
    x = decimal_of(a)
    y = None if x is None else decimal_of(b)
    if x is None or y is None:
        if math.isnan(a) or math.isnan(b) or math.isinf(a):
            return math.nan
        size = abs(b)
        r = a if math.isinf(size) else math.fmod(a, size)
        return r + size if r < 0 else r
    m, n, ten = _in_one_scale(x, y)
    return (m % abs(n)) / ten


def _multiplied_out(base: float, factors: float) -> float | None:
    """``base`` multiplied out, or None once that takes more digits than a double gives back."""
    x = decimal_of(base)
    if x is None or x[0] == 0 or x[1] * factors > _WIDEST_SCALE:
        return None
    # One and minus one never grow, and only their sign is a question.
    count = 2 - int(factors % 2) if abs(x[0]) == 1 else factors
    units = 1
    while count > 0:
        units *= x[0]
        if abs(units) >= _PAST_FIFTEEN_DIGITS:
            return None
        count -= 1
    return units / 10 ** int(x[1] * factors)


def power(base: float, exponent: float) -> float:
    """A power with a whole exponent is a product, and as exact as one: 1.05**2 is 1.1025."""
    whole = (
        _multiplied_out(base, abs(exponent))
        if math.isfinite(exponent) and exponent == math.floor(exponent) and exponent != 0
        else None
    )
    if whole is None:
        return tdc_math.pow(base, exponent)
    return divided_by(1.0, whole) if exponent < 0 else whole


def total(values: Iterable[float]) -> float:
    result = 0.0
    for value in values:
        result = plus(result, value)
    return result


def average(values: list[float]) -> float:
    return divided_by(total(values), float(len(values)))


def standard_deviation(values: list[float]) -> float:
    """The POPULATION standard deviation: divided by n."""
    middle = average(values)
    off = [minus(v, middle) for v in values]
    return tdc_math.sqrt(average([times(d, d) for d in off]))
