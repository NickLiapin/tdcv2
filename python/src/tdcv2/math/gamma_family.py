"""Gamma and the functions built around it: ``gamma``, ``lgamma``, ``digamma``, ``beta`` and
``zeta``.

All five are differences of large things. Gamma ends in an exponential, which turns the absolute
error of a logarithm into a relative error of the answer; log Gamma and psi cross zero, where
nothing is left of the terms but their rounding; and left of the origin a reflection multiplies
something close to zero by something close to infinity. In single doubles that cost ten digits of
``beta(871431, 0.0000073)``, all of them in ``zeta(1e-16)``, and three in ``gamma(-142.1)``. The
arithmetic of ``double_double`` puts the loss below the digits a double can hold, so each of these
lands within 2 ulp of the true value.

The one exception: between two negative whole numbers ``lgamma`` and ``digamma`` cross zero at
points that are not doubles. For the few doubles closest to such a point the answer is smaller than
1e-13 and what holds is the absolute error, below 1e-28.

Every line mirrors ``typescript/src/math/gamma-family.ts`` in the same ORDER of operations.
"""

from __future__ import annotations

import math
from collections.abc import Sequence

from .double_double import (
    DD,
    LN_BRISK,
    LN_FULL,
    ONE,
    PI_DD,
    dd_add,
    dd_div,
    dd_exp,
    dd_horner,
    dd_ln,
    dd_mul,
    dd_neg,
    dd_scaled,
    dd_sin_cos_pi,
    from_scaled,
    two_sum,
)

_LN_SQRT_2PI: DD = (0.9189385332046728, -3.8782941580672414e-17)
_LN_2PI: DD = (1.8378770664093456, -7.756588316134483e-17)

#: Below this an argument only ever contributes its reciprocal or its logarithm.
_NEXT_TO_ZERO = 1e-20

#: Above this only the leading term of Stirling's series is left.
_FAR_OUT = 1e17

#: Where Stirling's series is good to thirty digits; smaller arguments are lifted here.
_LIFT_TO = 20


def _ratios(*pairs: tuple[int, int]) -> tuple[DD, ...]:
    return tuple(dd_div((float(top), 0.0), (float(bottom), 0.0)) for top, bottom in pairs)


#: B2k/(2k(2k-1)) — Stirling's series for log Gamma, over 1/x^2.
_STIRLING = _ratios(
    (1, 12),
    (-1, 360),
    (1, 1260),
    (-1, 1680),
    (1, 1188),
    (-691, 360360),
    (1, 156),
    (-3617, 122400),
    (43867, 244188),
    (-174611, 125400),
    (77683, 5796),
    (-236364091, 1506960),
    (657931, 300),
    (-3392780147, 93960),
)

#: -B2k/(2k) — its derivative, for psi.
_PSI_SERIES = _ratios(
    (-1, 12),
    (1, 120),
    (-1, 252),
    (1, 240),
    (-1, 132),
    (691, 32760),
    (-1, 12),
    (3617, 8160),
    (-43867, 14364),
    (174611, 6600),
    (-77683, 276),
    (236364091, 65520),
    (-657931, 12),
    (3392780147, 3480),
)

#: ln(1 + q)/q over q.
_LN1P_TERMS = _ratios((1, 1), (-1, 2), (1, 3), (-1, 4), (1, 5))

# log Gamma(1+d)/d and log Gamma(2+d)/d over d, for |d| <= 2^-10.
#
# log Gamma is zero at 1 and at 2. Any route that sums terms of size 1 has nothing left there but
# their rounding; expanded about the zero itself, the answer is d times a number that is nowhere
# near zero.
_LGAMMA_AT_1 = (
    -0.5772156649015329,
    0.8224670334241132,
    -0.40068563438653143,
    0.27058080842778454,
    -0.20738555102867398,
    0.1695571769974082,
)
_LGAMMA_AT_2 = (
    0.42278433509846713,
    0.3224670334241132,
    -0.0673523010531981,
    0.020580808427784546,
    -0.007385551028673986,
    0.0028905103307415234,
)

# The positive zero of psi in two pieces, and psi(zero + d)/d over d.
_PSI_ZERO = 1.4616321449683622
_PSI_ZERO_LOW = 9.549995429965697e-17
_PSI_AT_ZERO = (
    0.9676722454476212,
    -0.4427631689835921,
    0.258499760955651,
    -0.16394270544240652,
    0.10782405069126237,
    -0.07219956125645471,
)

_NEAR_A_ZERO = 1 / 1024


def _horner(coeff: Sequence[float], z: float) -> float:
    total = 0.0
    for c in reversed(coeff):
        total = total * z + c
    return total


def _stirling_tail(y: DD) -> DD:
    """Stirling's correction to log Gamma(y), for y >= 20."""
    f = dd_div(ONE, y)
    return dd_mul(f, dd_horner(_STIRLING, dd_mul(f, f), len(_STIRLING)))


def _gamma_parts(y: DD) -> tuple[DD, DD]:
    """Gamma for y > 0 as ``(log, over)``, meaning e^log / over.

    A small argument is lifted by Gamma(y) = Gamma(y+1)/y until Stirling's series is good, and the
    product of what it was divided by stays outside the logarithm: Gamma itself then never pays for
    taking its logarithm and undoing it.
    """
    at = y
    over = ONE
    while at[0] < _LIFT_TO:
        over = dd_mul(over, at)
        at = dd_add(at, ONE)
    lead = dd_mul(dd_add(at, (-0.5, 0.0)), dd_ln(at, LN_FULL))
    log = dd_add(dd_add(dd_add(lead, dd_neg(at)), _LN_SQRT_2PI), _stirling_tail(at))
    return log, over


def _ln_gamma(y: DD) -> DD:
    """log Gamma(y) for y > 0, away from its zeros."""
    log, over = _gamma_parts(y)
    return log if over[0] == 1 else dd_add(log, dd_neg(dd_ln(over, LN_FULL)))


def _is_whole(x: float) -> bool:
    return x == math.floor(x)


def _is_pole(x: float) -> bool:
    """Is a finite x one of 0, -1, -2, …, where Gamma has a pole?"""
    return x <= 0 and _is_whole(x)


def lgamma(x: float) -> float:
    """``lgamma(x)`` — the natural logarithm of |gamma(x)|. Both of its positive zeros come out
    exactly zero, and what is next to them keeps its digits."""
    if math.isnan(x):
        return math.nan
    if math.isinf(x) or _is_pole(x):
        return math.inf
    if abs(x) < _NEXT_TO_ZERO:
        return -dd_ln((abs(x), 0.0), LN_BRISK)[0]
    if x == 1:
        return 0.0  # the series would give it a minus sign
    if abs(x - 1) <= _NEAR_A_ZERO:
        return (x - 1) * _horner(_LGAMMA_AT_1, x - 1)
    if abs(x - 2) <= _NEAR_A_ZERO:
        return (x - 2) * _horner(_LGAMMA_AT_2, x - 2)
    if x > _FAR_OUT:
        return x * dd_add(dd_ln((x, 0.0), LN_BRISK), (-1.0, 0.0))[0]
    if x >= 0.5:
        return _ln_gamma((x, 0.0))[0]
    sin, _ = dd_sin_cos_pi((x, 0.0))
    reflected = dd_ln(dd_div(PI_DD, dd_neg(sin) if sin[0] < 0 else sin), LN_FULL)
    return dd_add(reflected, dd_neg(_ln_gamma(two_sum(1.0, -x))))[0]


def gamma(x: float) -> float:
    """``gamma(x)`` — the factorial extended to the reals.

    A whole number up to 23 is multiplied out, which is exact and quicker; the general route lands
    on the same doubles.
    """
    if math.isnan(x):
        return math.nan
    if math.isinf(x):
        return math.inf if x > 0 else math.nan
    if _is_pole(x):
        return math.nan
    if abs(x) < _NEXT_TO_ZERO:
        return 1 / x
    # Past these ends the answer is larger than any double, or smaller than any.
    if x > 172:
        return math.inf
    if x < -190:
        return 0.0
    if x <= 23 and _is_whole(x):
        result = 1.0
        for k in range(2, int(x)):
            result *= k
        return result
    if x >= 0.5:
        log, over = _gamma_parts((x, 0.0))
        m, k = dd_exp(log)
        return from_scaled(dd_div(m, over), k)
    log, over = _gamma_parts(two_sum(1.0, -x))
    m, k = dd_exp(dd_neg(log))
    front = dd_div(dd_mul(PI_DD, over), dd_sin_cos_pi((x, 0.0))[0])
    return from_scaled(dd_mul(front, m), k)


def _psi(y: DD) -> DD:
    """psi(y) for y > 0, away from its zero."""
    at = y
    lifted: DD = (0.0, 0.0)
    while at[0] < _LIFT_TO:
        lifted = dd_add(lifted, dd_div(ONE, at))
        at = dd_add(at, ONE)
    f = dd_div(ONE, at)
    f2 = dd_mul(f, f)
    tail = dd_mul(f2, dd_horner(_PSI_SERIES, f2, len(_PSI_SERIES)))
    lead = dd_add(dd_ln(at, LN_FULL), dd_scaled(f, -0.5))
    return dd_add(dd_add(lead, tail), dd_neg(lifted))


def digamma(x: float) -> float:
    """``digamma(x)`` — psi(x), the derivative of log gamma(x).

    Small arguments are lifted by psi(x) = psi(x+1) - 1/x until the series is usable; what is left
    of a half comes back through psi(x) = psi(1-x) - pi*cot(pi*x).
    """
    if math.isnan(x):
        return math.nan
    if math.isinf(x):
        return math.inf if x > 0 else math.nan
    if _is_pole(x):
        return math.nan
    if abs(x) < _NEXT_TO_ZERO:
        return -1 / x
    if x > _FAR_OUT:
        return dd_ln((x, 0.0), LN_BRISK)[0]
    d = x - _PSI_ZERO - _PSI_ZERO_LOW
    if abs(d) <= _NEAR_A_ZERO:
        return d * _horner(_PSI_AT_ZERO, d)
    if x >= 0.5:
        return _psi((x, 0.0))[0]
    sin, cos = dd_sin_cos_pi((x, 0.0))
    return dd_add(_psi(two_sum(1.0, -x)), dd_neg(dd_mul(PI_DD, dd_div(cos, sin))))[0]


def _ln1p(q: DD) -> DD:
    """ln(1 + q) for q >= 0, keeping the digits of a small q that 1 + q would lose."""
    if q[0] >= 1e-6:
        return dd_ln(dd_add(ONE, q), LN_FULL)
    return dd_mul(q, dd_horner(_LN1P_TERMS, q, len(_LN1P_TERMS)))


def _beta_parts(p: DD, q: DD) -> tuple[DD, DD]:
    """Beta for two positive arguments as ``(log, times)``, meaning e^log * times.

    Gamma(p)/Gamma(p+q) is written as one difference rather than taken from two logarithms: for
    p = 871431 and q = 0.0000073 those agree to eleven digits, and what the answer needs is
    precisely what they do not agree on.
    """
    small = p if p[0] < q[0] else q
    large = q if p[0] < q[0] else p
    # Both lifted together: Gamma(a)/Gamma(a+b) = Gamma(a+1)/Gamma(a+b+1) * (a+b)/a.
    times = ONE
    while large[0] < _LIFT_TO:
        times = dd_mul(times, dd_div(dd_add(large, small), large))
        large = dd_add(large, ONE)
    log, over = _gamma_parts(small)
    whole = dd_add(large, small)
    # log Gamma(a) - log Gamma(a+b) = b - (a-1/2) ln(1+b/a) - b ln(a+b) + the two corrections.
    spread = dd_mul(dd_add(large, (-0.5, 0.0)), _ln1p(dd_div(small, large)))
    slope = dd_mul(small, dd_ln(whole, LN_FULL))
    corrections = dd_add(_stirling_tail(large), dd_neg(_stirling_tail(whole)))
    between = dd_add(dd_add(small, dd_neg(spread)), dd_add(corrections, dd_neg(slope)))
    return dd_add(log, between), dd_div(times, over)


#: Past this the smaller argument alone puts beta below the smallest double.
_BETA_VANISHES = 1e6

#: Past this Gamma(a)/Gamma(a+b) is a^-b to every digit.
_BETA_FAR = 1e30

_BETA_NEXT_TO_ZERO = 1e-36


def _beta_positive(p: DD, q: DD, front: DD, invert: bool) -> float:
    small = p if p[0] < q[0] else q
    large = q if p[0] < q[0] else p
    if small[0] > _BETA_VANISHES:
        if not invert or front[0] == 0:
            return 0.0
        return math.inf if front[0] > 0 else -math.inf
    if large[0] > _BETA_FAR:
        log, over = _gamma_parts(small)
        slope = dd_mul(small, dd_ln(large, LN_FULL))
        log, times = dd_add(log, dd_neg(slope)), dd_div(ONE, over)
    else:
        log, times = _beta_parts(p, q)
    m, k = dd_exp(dd_neg(log) if invert else log)
    outside = dd_div(front, times) if invert else dd_mul(front, times)
    return from_scaled(dd_mul(outside, m), k)


def beta(a: float, b: float) -> float:
    """``beta(a, b)`` — the Euler beta function, gamma(a)*gamma(b)/gamma(a+b).

    A negative argument is reflected to positive ones, where the three gammas can be taken as one
    expression; which reflection depends on the signs.
    """
    if math.isnan(a) or math.isnan(b):
        return math.nan
    if a == -math.inf or b == -math.inf:
        return math.nan
    if (a != math.inf and _is_pole(a)) or (b != math.inf and _is_pole(b)):
        return math.nan
    if math.isinf(a) or math.isinf(b):
        return 0.0 if a > 0 and b > 0 else math.nan
    small = a if abs(a) < abs(b) else b
    large = b if abs(a) < abs(b) else a
    if abs(small) < _BETA_NEXT_TO_ZERO:
        return 1 / small - digamma(large)
    if small > 0 and large > 0:
        return _beta_positive((a, 0.0), (b, 0.0), ONE, False)

    total = two_sum(a, b)
    rest = dd_add(ONE, dd_neg(total))
    sin_total = dd_sin_cos_pi(total)[0]
    if a < 0 and b < 0:
        # pi sin pi(a+b) / (sin pi a sin pi b) / ((1-a-b) B(1-a, 1-b))
        front = dd_div(
            dd_div(dd_mul(PI_DD, sin_total), dd_sin_cos_pi((a, 0.0))[0]),
            dd_mul(dd_sin_cos_pi((b, 0.0))[0], rest),
        )
        return _beta_positive(two_sum(1.0, -a), two_sum(1.0, -b), front, True)
    below = a if a < 0 else b
    above = b if a < 0 else a
    sin_below = dd_sin_cos_pi((below, 0.0))[0]
    if rest[0] > 0:
        # B(b, 1-a-b) sin pi(a+b) / sin pi a
        return _beta_positive((above, 0.0), rest, dd_div(sin_total, sin_below), False)
    # pi / (b sin pi a) / B(1-a, a+b)
    front = dd_div(PI_DD, dd_mul(sin_below, (above, 0.0)))
    return _beta_positive(two_sum(1.0, -below), total, front, True)


#: Where the direct sum for zeta stops and Euler–Maclaurin takes over.
_ZETA_TERMS = 12

#: ln 2 … ln 12, from place 2 on.
_LN_OF = tuple(
    (0.0, 0.0) if n < 2 else dd_ln((float(n), 0.0), LN_FULL) for n in range(_ZETA_TERMS + 1)
)

#: B2k/(2k)! for k = 1…8 — the Euler–Maclaurin corrections.
_ZETA_BERNOULLI = (
    1 / 12,
    -1 / 720,
    1 / 30240,
    -1 / 1209600,
    1 / 47900160,
    -691 / 1307674368000,
    1 / 74724249600,
    -3617 / 10670622842880000,
)

#: Past this zeta(s) - 1 is below half an ulp of 1.
_ZETA_IS_ONE = 60


def _inverse_power(n: int, s: DD) -> DD:
    """n^-s in two doubles, for s up to 60."""
    m, k = dd_exp(dd_neg(dd_mul(s, _LN_OF[n])))
    scale = 1.0
    for _ in range(-k):
        scale /= 2
    return dd_scaled(m, scale)


def _zeta_positive(s: DD) -> DD:
    """zeta(s) for s > 0, by Euler–Maclaurin: eleven terms of the sum, and corrections that make
    them behave like all of them.

    Below 1 the sum diverges and the corrections do not care: the eleven terms and the integral that
    replaces the rest nearly cancel, which two doubles can afford.
    """
    if s[0] > _ZETA_IS_ONE:
        return ONE
    total = ONE
    for n in range(2, _ZETA_TERMS):
        total = dd_add(total, _inverse_power(n, s))
    last = _inverse_power(_ZETA_TERMS, s)
    total = dd_add(total, dd_scaled(last, 0.5))
    integral = dd_div(dd_mul((float(_ZETA_TERMS), 0.0), last), dd_add(s, (-1.0, 0.0)))
    # The corrections are small enough for one double: each is a rising factorial over a growing
    # power.
    corrections = 0.0
    rising = s[0]
    power = last[0] / _ZETA_TERMS
    for k, c in enumerate(_ZETA_BERNOULLI, start=1):
        corrections += c * rising * power
        rising *= (s[0] + 2 * k - 1) * (s[0] + 2 * k)
        power /= _ZETA_TERMS * _ZETA_TERMS
    return dd_add(dd_add(total, integral), (corrections, 0.0))


#: Below this zeta is out of range of a double between its zeros.
_ZETA_OVERFLOWS = -300


def zeta(s: float) -> float:
    """``zeta(s)`` — the Riemann zeta function, for real s.

    Left of zero the functional equation reflects the argument across s = 1/2, which is why this
    needs Gamma and a sine. zeta(1) is the pole; the even whole numbers below zero are zeros and
    come out exactly zero.
    """
    if math.isnan(s) or s == -math.inf:
        return math.nan
    if s == 1:
        return math.inf
    if abs(s) < _NEXT_TO_ZERO:
        return -0.5
    if s > 0:
        return _zeta_positive((s, 0.0))[0]
    # zeta(s) = 2 (2 pi)^(s-1) sin(pi s/2) Gamma(1-s) zeta(1-s)
    sin = dd_sin_cos_pi((s / 2, 0.0))[0]
    if sin[0] == 0:
        return 0.0
    if s < _ZETA_OVERFLOWS:
        return math.inf if sin[0] > 0 else -math.inf
    mirrored = two_sum(1.0, -s)
    log, over = _gamma_parts(mirrored)
    m, k = dd_exp(dd_add(log, dd_neg(dd_mul(mirrored, _LN_2PI))))
    front = dd_div(dd_mul(dd_scaled(sin, 2.0), _zeta_positive(mirrored)), over)
    return from_scaled(dd_mul(front, m), k)
