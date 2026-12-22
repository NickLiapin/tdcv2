"""Double-double arithmetic — a number carried as the sum of two doubles, ``hi + lo``, with ``lo``
at most half an ulp of ``hi``.

Some functions cannot be good to a few ulp when every step is one double wide. ``exp`` turns the
ABSOLUTE error of its argument into a RELATIVE error of its answer, so ``exp(y * log x)`` with
|y * log x| = 300 loses three hundred times what the logarithm lost; and next to a zero or a pole
the answer is what is left of two large numbers after they cancel. ``pow``, Gamma, log Gamma, psi,
beta and zeta all go through one or both. Carried in two doubles — about 32 significant digits — the
loss happens far below the digits that are printed.

Only ``+ - * /``, which IEEE-754 gives exactly one legal answer, in the ORDER of
``typescript/src/math/double-double.ts``. No fused multiply-add anywhere: not every language has
one, and one that slipped in would change the low half.
"""

from __future__ import annotations

import math
from collections.abc import Sequence

DD = tuple[float, float]

#: 2^27 + 1 — Dekker's splitting constant.
_SPLIT = 134217729.0

#: ln 2, pi and pi/2 to thirty-two digits.
LN2_DD: DD = (0.6931471805599453, 2.3190468138462996e-17)
PI_DD: DD = (3.141592653589793, 1.2246467991473532e-16)
PIO2_DD: DD = (1.5707963267948966, 6.123233995736766e-17)

ONE: DD = (1.0, 0.0)


def two_sum(a: float, b: float) -> DD:
    """``a + b`` and exactly what the rounding threw away."""
    s = a + b
    t = s - a
    return s, a - (s - t) + (b - t)


def two_prod(a: float, b: float) -> DD:
    """``a * b`` and exactly what the rounding threw away. Both sides below 2^996."""
    p = a * b
    s = _SPLIT * a
    ah = s - (s - a)
    al = a - ah
    t = _SPLIT * b
    bh = t - (t - b)
    bl = b - bh
    return p, ah * bh - p + ah * bl + al * bh + al * bl


# Addition and multiplication are written out rather than built from the two above: a call costs
# more than the arithmetic does, and every one of these runs dozens of times per value.


def dd_add(a: DD, b: DD) -> DD:
    ah, al = a
    bh, bl = b
    s = ah + bh
    v = s - ah
    e = ah - (s - v) + (bh - v)
    t = al + bl
    v = t - al
    f = al - (t - v) + (bl - v)
    e += t
    u = s + e
    e = e - (u - s) + f
    r = u + e
    return r, e - (r - u)


def dd_mul(a: DD, b: DD) -> DD:
    ahi, alo = a
    bhi, blo = b
    p = ahi * bhi
    s = _SPLIT * ahi
    ah = s - (s - ahi)
    al = ahi - ah
    t = _SPLIT * bhi
    bh = t - (t - bhi)
    bl = bhi - bh
    e = ah * bh - p + ah * bl + al * bh + al * bl + (ahi * blo + alo * bhi)
    r = p + e
    return r, e - (r - p)


def dd_neg(a: DD) -> DD:
    return -a[0], -a[1]


def dd_div(a: DD, b: DD) -> DD:
    q1 = a[0] / b[0]
    r = dd_add(a, dd_mul((-q1, 0.0), b))
    q2 = r[0] / b[0]
    r = dd_add(r, dd_mul((-q2, 0.0), b))
    q3 = r[0] / b[0]
    s = q1 + q2
    e = q2 - (s - q1) + q3
    q = s + e
    return q, e - (q - s)


def dd_scaled(a: DD, power_of_two: float) -> DD:
    """Both halves by a power of two, which is exact."""
    return a[0] * power_of_two, a[1] * power_of_two


_LN_TERMS = 21
_FACTORIAL_TERMS = 30


def _inverse_factorials() -> tuple[DD, ...]:
    out = [ONE]
    for n in range(1, _FACTORIAL_TERMS):
        out.append(dd_div(out[n - 1], (float(n), 0.0)))
    return tuple(out)


#: 1/(2k+1), for the atanh series behind ``ln``.
_INVERSE_ODD = tuple(dd_div(ONE, (float(2 * k + 1), 0.0)) for k in range(_LN_TERMS))

#: 1/n! — one table for the exponential, the sine and the cosine.
_INVERSE_FACTORIAL = _inverse_factorials()

_EXP_TERMS = _INVERSE_FACTORIAL[:19]

#: 1/(2k+1)! and 1/(2k)! with alternating signs — sin(t)/t and cos(t) over t^2.
_SIN_TERMS = tuple(c if k % 2 == 0 else dd_neg(c) for k, c in enumerate(_INVERSE_FACTORIAL[1::2]))
_COS_TERMS = tuple(c if k % 2 == 0 else dd_neg(c) for k, c in enumerate(_INVERSE_FACTORIAL[0::2]))


def dd_horner(coeff: Sequence[DD], z: DD, wide: int) -> DD:
    """A polynomial in ``z``, ascending coefficients, the first ``wide`` of them carried in two
    doubles and the rest in one.

    The high terms are small, so an ordinary rounding there lands far below the low half of the
    sum — and an ordinary step is a tenth of the price.
    """
    tail = 0.0
    zh = z[0]
    for i in range(len(coeff) - 1, wide - 1, -1):
        tail = tail * zh + coeff[i][0]
    # ``total = dd_add(dd_mul(total, z), coeff[i])``, written out: this loop is most of what a value
    # costs, and the calls were most of the loop.
    zl = z[1]
    t = _SPLIT * zh
    z1 = t - (t - zh)
    z2 = zh - z1
    hi, lo = tail, 0.0
    for i in range(wide - 1, -1, -1):
        p = hi * zh
        s = _SPLIT * hi
        h1 = s - (s - hi)
        h2 = hi - h1
        e = h1 * z1 - p + h1 * z2 + h2 * z1 + h2 * z2 + (hi * zl + lo * zh)
        hi = p + e
        lo = e - (hi - p)
        ch, cl = coeff[i]
        s = hi + ch
        v = s - hi
        e = hi - (s - v) + (ch - v)
        t = lo + cl
        v = t - lo
        f = lo - (t - v) + (cl - v)
        e += t
        u = s + e
        e = e - (u - s) + f
        hi = u + e
        lo = e - (hi - u)
    return hi, lo


#: Enough wide terms for an answer that is only going to be rounded.
LN_BRISK = 4

#: Every term wide, for an answer that will still have something subtracted from it.
LN_FULL = _LN_TERMS


def dd_ln(x: DD, wide: int) -> DD:
    """``ln x`` for a finite x above zero, by the route ``tdc_math.log`` takes. ``m - 1`` is
    exact, so the answer keeps its digits next to x = 1, where it approaches zero."""
    m, low = x
    e = 0.0
    while m >= 1.4142135623730951:
        m /= 2
        low /= 2
        e += 1
    while m < 0.7071067811865476:
        m *= 2
        low *= 2
        e -= 1
    at = (m, low)
    s = dd_div(dd_add(at, (-1.0, 0.0)), dd_add(at, ONE))
    series = dd_mul(s, dd_horner(_INVERSE_ODD, dd_mul(s, s), wide))
    return dd_add(dd_mul((e, 0.0), LN2_DD), dd_scaled(series, 2.0))


def dd_exp(x: DD) -> tuple[DD, int]:
    """``e^x`` as ``(m, k)``, meaning m * 2^k: what an exponential is before anybody decides it
    fits. Good to about 2^-70, for |x| below 10^9."""
    k = math.trunc(x[0] / LN2_DD[0] + (0.5 if x[0] >= 0 else -0.5))
    r = dd_add(x, dd_mul((-float(k), 0.0), LN2_DD))
    return dd_horner(_EXP_TERMS, r, 6), k


#: The largest exponent of a double, and one no rounding brings back from zero.
_MAX_EXPONENT = 1023
_MIN_EXPONENT = -1080


def from_scaled(m: DD, k: int) -> float:
    """``m * 2^k`` as the nearest double, rounding once even where it is subnormal."""
    v = m[0]
    if v == 0:
        return 0.0
    if math.isnan(v) or math.isinf(v):
        return v
    e = k
    while abs(v) >= 2:
        v /= 2
        e += 1
    while abs(v) < 1:
        v *= 2
        e -= 1
    if e > _MAX_EXPONENT:
        return math.inf if v > 0 else -math.inf
    if e < _MIN_EXPONENT:
        return 0.0
    return scale_by_power_of_two(v, e)


#: The most halvings that keep a value near 1 inside the normal range.
_DEEPEST_NORMAL_HALVING = 1021


def _halve_times(value: float, count: int) -> float:
    """Halve ``value`` exactly ``count`` times. Exact while the result stays normal."""
    out = value
    for _ in range(count):
        out /= 2
    return out


def scale_by_power_of_two(value: float, n: int) -> float:
    """``value * 2^n`` for a value near 1.

    Stepping one power at a time is exact — while the numbers stay normal. Below 2^-1022 they are
    not: a subnormal has fewer bits than it started with, and every further halving rounds again.
    Halving all the way down that way threw away most of the answer — ``exp(-730)`` came back
    9.22631e-318 against a true 9.226315e-318, and ``exp(-745)`` came back 0 against 5e-324.

    So a deep scaling is split: down to the edge of the normal range in exact steps, then ONE
    multiplication by a small power of two — itself exact, being no smaller than 2^-59.
    """
    if n >= -_DEEPEST_NORMAL_HALVING:
        out = value
        k = n
        while k > 0:
            out *= 2
            k -= 1
        return _halve_times(out, -k)
    at_the_edge = _halve_times(value, _DEEPEST_NORMAL_HALVING)
    remainder = _halve_times(1.0, -(n + _DEEPEST_NORMAL_HALVING))
    return at_the_edge * remainder


def _quarter_wave(r: DD) -> tuple[DD, DD]:
    """``sin(pi r)`` and ``cos(pi r)`` for |r| <= 1/4."""
    t = dd_mul(PI_DD, r)
    z = dd_mul(t, t)
    return (
        dd_mul(t, dd_horner(_SIN_TERMS, z, len(_SIN_TERMS))),
        dd_horner(_COS_TERMS, z, len(_COS_TERMS)),
    )


def dd_sin_cos_pi(x: DD) -> tuple[DD, DD]:
    """``sin(pi x)`` and ``cos(pi x)``, taken from the distance to the nearest whole number.

    The reflections of Gamma, psi and zeta need these next to the integers, where the sine
    approaches zero. The whole part comes off exactly BEFORE pi is brought in, so the answer keeps
    all its digits however close the zero is.
    """
    n = math.floor(x[0] + 0.5)
    r = two_sum(x[0] - n, x[1])
    if abs(r[0]) <= 0.25:
        sin, cos = _quarter_wave(r)
    else:
        # Past an eighth of a turn the two trade places: sin(pi r) = cos(pi(1/2 - r)).
        right = r[0] > 0
        other_sin, other_cos = _quarter_wave(dd_add((0.5, 0.0), dd_neg(r) if right else r))
        sin = other_cos if right else dd_neg(other_cos)
        cos = other_sin
    return (sin, cos) if n % 2 == 0 else (dd_neg(sin), dd_neg(cos))
