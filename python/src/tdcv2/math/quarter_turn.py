"""Range reduction for the circular functions: how many quarter turns an angle holds, and what is
left over.

``sin(x)`` for a large x is decided entirely by the remainder of x / (pi/2), and the remainder is
only as good as the pi it was taken with. Three pieces of pi/2 subtracted in plain doubles were
enough up to a few thousand: ``sin(1e9)`` came back right to seven digits, ``sin(1e15)`` to one, and
past 1e30 the answer was not between -1 and 1 at all.

So the argument decides how much of pi is needed: up to about 1.6 million, three 33-bit pieces of
pi/2 and a tail, each piece times the quadrant count being exact; above that the argument, a whole
number times a power of two, is multiplied by 2/pi itself, written out to 1,248 bits in 24-bit
digits, whose products and sums fit a double exactly.

Every line mirrors ``typescript/src/math/quarter-turn.ts`` in the same order.
"""

from __future__ import annotations

import math

from .double_double import PIO2_DD, dd_mul, two_sum

_PIO2 = 1.5707963267948966
_PIO4 = 0.7853981633974483

#: pi/2 = P1 + P2 + P3 + TAIL; the first three carry 33 bits each.
_PIO2_1 = 1.5707963267341256
_PIO2_2 = 6.077100506303966e-11
_PIO2_3 = 2.0222662487111665e-21
_PIO2_TAIL = 8.4784276603689e-32

#: Up to 2^20 quarter turns, a 33-bit piece times the count is exact.
_EXACT_PIECES_BELOW = 1647099

#: 2/pi in base 2^24, the first digit being the one right after the point.
_TWO_OVER_PI = (
    10680707, 7228996, 1387004, 2578385, 16069853, 12639074, 9804092, 4427841, 16666979, 11263675,
    12935607, 2387514, 4345298, 14681673, 3074569, 13734428, 16653803, 1880361, 10960616, 8533493,
    3062596, 8710556, 7349940, 6258241, 3772886, 3769171, 3798172, 8675211, 12450088, 3874808,
    9961438, 366607, 15675153, 9132554, 7151469, 3571407, 2607881, 12013382, 4155038, 6285869,
    7677882, 13102053, 15825725, 473591, 9065106, 15363067, 6271263, 9264392, 5636912, 4652155,
    7056368, 13614112,
)  # fmt: skip

_DIGIT = 16777216  # 2^24
_HALF_DIGIT = 8388608

#: Digits kept after the point: 168 bits, of which a double can cancel 62.
_FRACTION_DIGITS = 7


def reduce_by_quarter_turn(x: float) -> tuple[int, float]:
    """The quadrant (0-3) and the remainder in [-pi/4, pi/4] of a finite angle."""
    a = abs(x)
    if a <= _PIO4:
        return 0, x
    quadrant, remainder = _by_pieces(a) if a < _EXACT_PIECES_BELOW else _by_digits(a)
    if x > 0:
        return quadrant, remainder
    return (4 - quadrant) % 4, -remainder


def _by_pieces(a: float) -> tuple[int, float]:
    k = math.floor(a / _PIO2 + 0.5)
    r1, l1 = two_sum(a - k * _PIO2_1, -(k * _PIO2_2))
    r2, l2 = two_sum(r1, -(k * _PIO2_3))
    return k % 4, r2 + (l2 + (l1 - k * _PIO2_TAIL))


def _by_digits(a: float) -> tuple[int, float]:
    # Whole numbers have no width here, so the columns that the other languages keep in
    # doubles are plain integers. Every one of them is exact in both.
    mantissa, power = math.frexp(a)
    whole = int(mantissa * 9007199254740992)
    exponent = power - 53
    # Line the point up with a digit boundary: 2^exponent = 2^shift * 2^(24*places).
    places, shift = divmod(exponent, 24)
    whole <<= shift
    digits = [(whole >> (24 * i)) % _DIGIT for i in range(4)]

    # Column p holds the digits worth 2^(-24p). Column 0 is the whole turns, and everything
    # above it is a multiple of 2^24 quarter turns — of no interest.
    columns = []
    for p in range(_FRACTION_DIGITS + 1):
        total = 0
        for i in range(4):
            at = p + places + i - 1
            if at >= 0:
                total += digits[i] * _TWO_OVER_PI[at]
        columns.append(total)
    for p in range(_FRACTION_DIGITS, 0, -1):
        over = columns[p] // _DIGIT
        columns[p] -= over * _DIGIT
        columns[p - 1] += over

    quadrant = columns[0] % 4
    # More than half a turn left over is less than half a turn short of the next.
    short = columns[1] >= _HALF_DIGIT
    if short:
        quadrant = (quadrant + 1) % 4
        for p in range(1, _FRACTION_DIGITS + 1):
            columns[p] = _DIGIT - 1 - columns[p]
    high, low = two_sum(_pair(columns, 1) / _DIGIT, _pair(columns, 3) / _DIGIT / _DIGIT / _DIGIT)
    lowest = _pair(columns, 5) / _DIGIT / _DIGIT / _DIGIT / _DIGIT / _DIGIT
    remainder = dd_mul(two_sum(high, low + lowest), PIO2_DD)[0]
    return quadrant, -remainder if short else remainder


def _pair(columns: list[int], p: int) -> float:
    return columns[p] + columns[p + 1] / _DIGIT
