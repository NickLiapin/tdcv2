"""``<gen type="increment">`` and its mirror — a value that comes from the row's position.

The only generator that draws nothing: row ``i`` holds ``value ± i * step`` whatever the seed is,
which is why a counter is the same in every engine without any of them arranging anything.

A counter counts in WHOLE steps of its last decimal place. ``value="9.99" step="0.50"`` is 999 and
50, row 17 is 999 - 17 * 50 = 149, and the point goes back in when it is printed. Adding doubles
gave ``1.4900000000000002`` there, and dropped the zeros of ``1.50 2.00 2.50``. The count of
decimals is the one the config was written with, the longer of the two attributes, so a price
column stays a price column.
"""

from __future__ import annotations

import functools
import re
from dataclasses import dataclass
from typing import NamedTuple

from ..lib import numbers, text
from ..lib.int64 import is_int64

#: Digits with an optional point and exponent — a number as a config writes one.
_DECIMAL = re.compile(r"([+-]?)([0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE]([+-]?[0-9]+))?")

#: The widest a signed 64-bit integer gets, and so the most decimals a counter can carry.
_MOST_DIGITS = 19


class Fault(NamedTuple):
    """What is wrong with one of a counter's attributes."""

    attribute: str
    message: str
    #: The text is a number, only one with more digits than a counter holds.
    too_long: bool


@dataclass(frozen=True, slots=True)
class Counter:
    """A counter in units of its last decimal place."""

    start: int
    #: Signed: a ``decrement`` steps down.
    step: int
    decimals: int

    def text_at(self, index: int) -> str:
        """Row ``index``, counted from zero, as it is printed."""
        units = self.start + index * self.step
        printed = numbers.with_point(str(units), self.decimals)
        if not is_int64(units):
            raise ValueError(
                f"a counter cannot reach {printed}: it is outside the signed 64-bit range"
            )
        return printed


def generate(attrs: dict[str, str], count: int, ascending: bool) -> list[str]:
    counter = counter_of(attrs, ascending)
    return [counter.text_at(i) for i in range(count)]


def value_at(attrs: dict[str, str], index: int, ascending: bool) -> str:
    """One row's value, for the engines that build a counter a row at a time."""
    return counter_of(attrs, ascending).text_at(index)


def counter_of(attrs: dict[str, str], ascending: bool) -> Counter:
    """The counter these attributes describe. Raises where the validator refuses."""
    return _build(attrs.get("value", "0"), attrs.get("step", "1"), ascending)


# The streaming engine asks for one row at a time, and the attributes are the same on each.
@functools.lru_cache(maxsize=256)
def _build(value: str, step: str, ascending: bool) -> Counter:
    read = read_counter(value, step, ascending)
    if isinstance(read, Counter):
        return read
    raise ValueError(f"{'increment' if ascending else 'decrement'}: {read[0].message}")


def read_counter(
    value: str = "0", step: str = "1", ascending: bool = True
) -> Counter | list[Fault]:
    """``value=`` and ``step=`` read, or everything that is wrong with them — TDC090."""
    start, stride = _parse(value), _parse(step)
    if start is None or stride is None:
        return [
            Fault(name, f'invalid {name} "{raw}" — expected a number', too_long=False)
            for name, raw, read in (("value", value, start), ("step", step, stride))
            if read is None
        ]
    decimals = max(0, -start[1], -stride[1])
    origin = None if decimals > _MOST_DIGITS else _scaled(start, decimals)
    each = None if decimals > _MOST_DIGITS else _scaled(stride, decimals)
    if origin is None or each is None:
        return [
            Fault(name, f'{name} "{raw}" has more digits than a counter can hold', too_long=True)
            for name, raw, units in (("value", value, origin), ("step", step, each))
            if units is None
        ]
    return Counter(origin, each if ascending else -each, decimals)


def _parse(raw: str) -> tuple[int, int] | None:
    """The digits of a written decimal and the power of ten they stand on: ``9.99`` is 999, -2."""
    m = _DECIMAL.fullmatch(text.trim(raw))
    if m is None:
        return None
    whole, _, fraction = m.group(2).partition(".")
    digits = int(whole + fraction)
    return (-digits if m.group(1) == "-" else digits, int(m.group(3) or "0") - len(fraction))


def _scaled(number: tuple[int, int], decimals: int) -> int | None:
    """The decimal in units of 10^-decimals, or ``None`` when that leaves the 64-bit domain."""
    digits, exponent = number
    if digits == 0:
        return 0
    power = exponent + decimals
    # Asked before the multiplication: `1e999999999` would build a billion digits to refuse them.
    if power > _MOST_DIGITS:
        return None
    value = digits * 10**power
    return value if is_int64(value) else None
