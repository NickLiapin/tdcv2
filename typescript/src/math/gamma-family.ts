/**
 * Γ and the functions built around it: `gamma`, `lgamma`, `digamma`, `beta` and
 * `zeta`.
 *
 * ── Why they are computed in two doubles ─────────────────────────────────────
 * All five are differences of large things. Γ ends in an exponential, which turns
 * the absolute error of a logarithm into a relative error of the answer; log Γ and
 * ψ cross zero, where nothing is left of the terms but their rounding; and left of
 * the origin a reflection multiplies something close to zero by something close to
 * infinity. In single doubles that cost ten digits of `beta(871431, 0.0000073)`,
 * all of them in `zeta(1e-16)`, and three in `gamma(-142.1)`. The arithmetic of
 * `double-double.ts` puts the loss below the digits a double can hold, so each of
 * these lands within 2 ulp of the true value.
 *
 * ── The one exception, and why it is there ───────────────────────────────────
 * Between two negative whole numbers `lgamma` and `digamma` cross zero at points
 * that are not doubles. For the few doubles closest to such a point the answer is
 * smaller than 10⁻¹³ and what holds is the absolute error, below 10⁻²⁸.
 */

import {
  ddAdd,
  ddDiv,
  ddExp,
  ddHorner,
  ddLn,
  ddMul,
  ddNeg,
  ddSinCosPi,
  fromScaled,
  LN_BRISK,
  LN_FULL,
  PI_DD,
  twoSum,
  type DD,
} from './double-double.js';

const ONE: DD = [1, 0];
const LN_SQRT_2PI: DD = [0.9189385332046728, -3.8782941580672414e-17];
const LN_2PI: DD = [1.8378770664093456, -7.756588316134483e-17];

/** Below this an argument only ever contributes its reciprocal or its logarithm. */
const NEXT_TO_ZERO = 1e-20;
/** Above this only the leading term of Stirling's series is left. */
const FAR_OUT = 1e17;

/** Where Stirling's series is good to thirty digits; smaller arguments are lifted here. */
const LIFT_TO = 20;

const ratio = ([numerator, denominator]: readonly [number, number]): DD =>
  ddDiv([numerator, 0], [denominator, 0]);

/** B₂ₖ/(2k(2k−1)) — Stirling's series for log Γ, over 1/x². */
const STIRLING: readonly DD[] = (
  [
    [1, 12],
    [-1, 360],
    [1, 1260],
    [-1, 1680],
    [1, 1188],
    [-691, 360360],
    [1, 156],
    [-3617, 122400],
    [43867, 244188],
    [-174611, 125400],
    [77683, 5796],
    [-236364091, 1506960],
    [657931, 300],
    [-3392780147, 93960],
  ] as const
).map(ratio);

/** −B₂ₖ/(2k) — its derivative, for ψ. */
const PSI_SERIES: readonly DD[] = (
  [
    [-1, 12],
    [1, 120],
    [-1, 252],
    [1, 240],
    [-1, 132],
    [691, 32760],
    [-1, 12],
    [3617, 8160],
    [-43867, 14364],
    [174611, 6600],
    [-77683, 276],
    [236364091, 65520],
    [-657931, 12],
    [3392780147, 3480],
  ] as const
).map(ratio);

/**
 * log Γ(1+d)/d and log Γ(2+d)/d over d, for |d| ≤ 2⁻¹⁰.
 *
 * log Γ is zero at 1 and at 2. Any route that sums terms of size 1 has nothing
 * left there but their rounding; expanded about the zero itself, the answer is d
 * times a number that is nowhere near zero.
 */
const LGAMMA_AT_1 = [
  -0.5772156649015329, 0.8224670334241132, -0.40068563438653143, 0.27058080842778454,
  -0.20738555102867398, 0.1695571769974082,
];
const LGAMMA_AT_2 = [
  0.42278433509846713, 0.3224670334241132, -0.0673523010531981, 0.020580808427784546,
  -0.007385551028673986, 0.0028905103307415234,
];

/** The positive zero of ψ in two pieces, and ψ(zero + d)/d over d. */
const PSI_ZERO = 1.4616321449683622;
const PSI_ZERO_LOW = 9.549995429965697e-17;
const PSI_AT_ZERO = [
  0.9676722454476212, -0.4427631689835921, 0.258499760955651, -0.16394270544240652,
  0.10782405069126237, -0.07219956125645471,
];

const NEAR_A_ZERO = 1 / 1024;

function horner(coeff: readonly number[], z: number): number {
  let sum = 0;
  for (let i = coeff.length - 1; i >= 0; i -= 1) {
    sum = sum * z + (coeff[i] ?? 0);
  }
  return sum;
}

/** Stirling's correction to log Γ(y), for y ≥ 20. */
function stirlingTail(y: DD): DD {
  const f = ddDiv(ONE, y);
  return ddMul(f, ddHorner(STIRLING, ddMul(f, f), STIRLING.length));
}

/** Γ(y) = e^log / over, for y above zero. */
interface GammaParts {
  readonly log: DD;
  readonly over: DD;
}

/**
 * Γ for y > 0, left as a logarithm and a divisor.
 *
 * A small argument is lifted by Γ(y) = Γ(y+1)/y until Stirling's series is good,
 * and the product of what it was divided by stays outside the logarithm: Γ itself
 * then never pays for taking its logarithm and undoing it.
 */
function gammaParts(y: DD): GammaParts {
  let at = y;
  let over = ONE;
  while (at[0] < LIFT_TO) {
    over = ddMul(over, at);
    at = ddAdd(at, ONE);
  }
  const lead = ddMul(ddAdd(at, [-0.5, 0]), ddLn(at, LN_FULL));
  return {
    log: ddAdd(ddAdd(ddAdd(lead, ddNeg(at)), LN_SQRT_2PI), stirlingTail(at)),
    over,
  };
}

/** log Γ(y) for y > 0, away from its zeros. */
function lnGamma(y: DD): DD {
  const { log, over } = gammaParts(y);
  return over[0] === 1 ? log : ddAdd(log, ddNeg(ddLn(over, LN_FULL)));
}

/** Is x one of 0, −1, −2, …, where Γ has a pole? */
function isPole(x: number): boolean {
  return x <= 0 && x === Math.trunc(x);
}

/**
 * `lgamma(x)` — the natural logarithm of |Γ(x)|. Both of its positive zeros come
 * out exactly zero, and what is next to them keeps its digits.
 */
export function lgamma(x: number): number {
  if (Number.isNaN(x)) return Number.NaN;
  if (!Number.isFinite(x)) return Number.POSITIVE_INFINITY;
  if (isPole(x)) return Number.POSITIVE_INFINITY;
  if (Math.abs(x) < NEXT_TO_ZERO) return -ddLn([Math.abs(x), 0], LN_BRISK)[0];
  if (x === 1) return 0; // the series would give it a minus sign
  if (Math.abs(x - 1) <= NEAR_A_ZERO) return (x - 1) * horner(LGAMMA_AT_1, x - 1);
  if (Math.abs(x - 2) <= NEAR_A_ZERO) return (x - 2) * horner(LGAMMA_AT_2, x - 2);
  if (x > FAR_OUT) return x * ddAdd(ddLn([x, 0], LN_BRISK), [-1, 0])[0];
  if (x >= 0.5) return lnGamma([x, 0])[0];
  const { sin } = ddSinCosPi([x, 0]);
  const reflected = ddLn(ddDiv(PI_DD, sin[0] < 0 ? ddNeg(sin) : sin), LN_FULL);
  return ddAdd(reflected, ddNeg(lnGamma(twoSum(1, -x))))[0];
}

/**
 * `gamma(x)` — Γ(x), the factorial extended to the reals.
 *
 * A whole number up to 23 is multiplied out, which is exact and quicker; the
 * general route lands on the same doubles.
 */
export function gamma(x: number): number {
  if (Number.isNaN(x)) return Number.NaN;
  if (x === Number.POSITIVE_INFINITY) return Number.POSITIVE_INFINITY;
  if (x === Number.NEGATIVE_INFINITY) return Number.NaN;
  if (isPole(x)) return Number.NaN;
  if (Math.abs(x) < NEXT_TO_ZERO) return 1 / x;
  // Past these ends the answer is larger than any double, or smaller than any.
  if (x > 172) return Number.POSITIVE_INFINITY;
  if (x < -190) return 0;
  if (x === Math.trunc(x) && x <= 23) {
    let result = 1;
    for (let k = 2; k < x; k += 1) {
      result *= k;
    }
    return result;
  }
  if (x >= 0.5) {
    const { log, over } = gammaParts([x, 0]);
    const e = ddExp(log);
    return fromScaled(ddDiv(e.m, over), e.k);
  }
  const { log, over } = gammaParts(twoSum(1, -x));
  const e = ddExp(ddNeg(log));
  const front = ddDiv(ddMul(PI_DD, over), ddSinCosPi([x, 0]).sin);
  return fromScaled(ddMul(front, e.m), e.k);
}

/** ψ(y) for y > 0, away from its zero. */
function psi(y: DD): DD {
  let at = y;
  let lifted: DD = [0, 0];
  while (at[0] < LIFT_TO) {
    lifted = ddAdd(lifted, ddDiv(ONE, at));
    at = ddAdd(at, ONE);
  }
  const f = ddDiv(ONE, at);
  const f2 = ddMul(f, f);
  const tail = ddMul(f2, ddHorner(PSI_SERIES, f2, PSI_SERIES.length));
  const lead = ddAdd(ddLn(at, LN_FULL), [-0.5 * f[0], -0.5 * f[1]]);
  return ddAdd(ddAdd(lead, tail), ddNeg(lifted));
}

/**
 * `digamma(x)` — ψ(x), the derivative of log Γ(x).
 *
 * Small arguments are lifted by ψ(x) = ψ(x+1) − 1/x until the series is usable;
 * what is left of ½ comes back through ψ(x) = ψ(1−x) − π·cot(πx).
 */
export function digamma(x: number): number {
  if (Number.isNaN(x)) return Number.NaN;
  if (x === Number.POSITIVE_INFINITY) return Number.POSITIVE_INFINITY;
  if (x === Number.NEGATIVE_INFINITY) return Number.NaN;
  if (isPole(x)) return Number.NaN;
  if (Math.abs(x) < NEXT_TO_ZERO) return -1 / x;
  if (x > FAR_OUT) return ddLn([x, 0], LN_BRISK)[0];
  const d = x - PSI_ZERO - PSI_ZERO_LOW;
  if (Math.abs(d) <= NEAR_A_ZERO) return d * horner(PSI_AT_ZERO, d);
  if (x >= 0.5) return psi([x, 0])[0];
  const { sin, cos } = ddSinCosPi([x, 0]);
  return ddAdd(psi(twoSum(1, -x)), ddNeg(ddMul(PI_DD, ddDiv(cos, sin))))[0];
}

/** ln(1 + q) for q ≥ 0, keeping the digits of a small q that 1 + q would lose. */
function ln1p(q: DD): DD {
  if (q[0] >= 1e-6) return ddLn(ddAdd(ONE, q), LN_FULL);
  return ddMul(q, ddHorner(LN1P_TERMS, q, LN1P_TERMS.length));
}

const LN1P_TERMS: readonly DD[] = (
  [
    [1, 1],
    [-1, 2],
    [1, 3],
    [-1, 4],
    [1, 5],
  ] as const
).map(ratio);

/** B(p, q) = e^log · times, for p and q above zero. */
interface BetaParts {
  readonly log: DD;
  readonly times: DD;
}

/**
 * β for two positive arguments.
 *
 * Γ(p)/Γ(p+q) is written as one difference rather than taken from two logarithms:
 * for p = 871431 and q = 0.0000073 those agree to eleven digits, and what the
 * answer needs is precisely what they do not agree on.
 */
function betaParts(p: DD, q: DD): BetaParts {
  const small = p[0] < q[0] ? p : q;
  let large = p[0] < q[0] ? q : p;
  // Both lifted together: Γ(a)/Γ(a+b) = Γ(a+1)/Γ(a+b+1) · (a+b)/a.
  let times = ONE;
  while (large[0] < LIFT_TO) {
    times = ddMul(times, ddDiv(ddAdd(large, small), large));
    large = ddAdd(large, ONE);
  }
  const b = gammaParts(small);
  const whole = ddAdd(large, small);
  // log Γ(a) − log Γ(a+b) = b − (a−½)·ln(1+b/a) − b·ln(a+b) + the two corrections.
  const spread = ddMul(ddAdd(large, [-0.5, 0]), ln1p(ddDiv(small, large)));
  const slope = ddMul(small, ddLn(whole, LN_FULL));
  const corrections = ddAdd(stirlingTail(large), ddNeg(stirlingTail(whole)));
  const between = ddAdd(ddAdd(small, ddNeg(spread)), ddAdd(corrections, ddNeg(slope)));
  return { log: ddAdd(b.log, between), times: ddDiv(times, b.over) };
}

/** Past this the smaller argument alone puts β below the smallest double. */
const BETA_VANISHES = 1e6;
/** Past this Γ(a)/Γ(a+b) is a^−b to every digit. */
const BETA_FAR = 1e30;
const BETA_NEXT_TO_ZERO = 1e-36;

function betaPositive(p: DD, q: DD, front: DD, invert: boolean): number {
  const small = p[0] < q[0] ? p : q;
  const large = p[0] < q[0] ? q : p;
  if (small[0] > BETA_VANISHES) {
    if (!invert) return 0;
    if (front[0] === 0) return 0;
    return front[0] > 0 ? Number.POSITIVE_INFINITY : Number.NEGATIVE_INFINITY;
  }
  let parts: BetaParts;
  if (large[0] > BETA_FAR) {
    const b = gammaParts(small);
    const slope = ddMul(small, ddLn(large, LN_FULL));
    parts = { log: ddAdd(b.log, ddNeg(slope)), times: ddDiv(ONE, b.over) };
  } else {
    parts = betaParts(p, q);
  }
  const e = ddExp(invert ? ddNeg(parts.log) : parts.log);
  const outside = invert ? ddDiv(front, parts.times) : ddMul(front, parts.times);
  return fromScaled(ddMul(outside, e.m), e.k);
}

/**
 * `beta(a, b)` — the Euler beta function, Γ(a)Γ(b)/Γ(a+b).
 *
 * A negative argument is reflected to positive ones, where the three gammas can
 * be taken as one expression; which reflection depends on the signs.
 */
export function beta(a: number, b: number): number {
  if (Number.isNaN(a) || Number.isNaN(b)) return Number.NaN;
  if (isPole(a) || isPole(b)) return Number.NaN;
  if (!Number.isFinite(a) || !Number.isFinite(b)) return a > 0 && b > 0 ? 0 : Number.NaN;
  const small = Math.abs(a) < Math.abs(b) ? a : b;
  const large = Math.abs(a) < Math.abs(b) ? b : a;
  if (Math.abs(small) < BETA_NEXT_TO_ZERO) return 1 / small - digamma(large);
  if (small > 0 && large > 0) return betaPositive([a, 0], [b, 0], ONE, false);

  const sum = twoSum(a, b);
  const rest = ddAdd(ONE, ddNeg(sum));
  const sinSum = ddSinCosPi(sum).sin;
  if (a < 0 && b < 0) {
    // π·sin π(a+b) / (sin πa · sin πb) · 1/((1−a−b)·B(1−a, 1−b))
    const front = ddDiv(
      ddDiv(ddMul(PI_DD, sinSum), ddSinCosPi([a, 0]).sin),
      ddMul(ddSinCosPi([b, 0]).sin, rest),
    );
    return betaPositive(twoSum(1, -a), twoSum(1, -b), front, true);
  }
  const below = a < 0 ? a : b;
  const above = a < 0 ? b : a;
  const sinBelow = ddSinCosPi([below, 0]).sin;
  if (rest[0] > 0) {
    // B(b, 1−a−b) · sin π(a+b) / sin πa
    return betaPositive([above, 0], rest, ddDiv(sinSum, sinBelow), false);
  }
  // π / (b · sin πa) · 1/B(1−a, a+b)
  return betaPositive(twoSum(1, -below), sum, ddDiv(PI_DD, ddMul(sinBelow, [above, 0])), true);
}

/** Where the direct sum for ζ stops and Euler–Maclaurin takes over. */
const ZETA_TERMS = 12;

/** ln 2 … ln 12. */
const LN_OF: readonly DD[] = Array.from({ length: ZETA_TERMS + 1 }, (_, n) =>
  n < 2 ? ([0, 0] as const) : ddLn([n, 0], LN_FULL),
);

/** B₂ₖ/(2k)! for k = 1…8 — the Euler–Maclaurin corrections. */
const ZETA_BERNOULLI = [
  1 / 12,
  -1 / 720,
  1 / 30240,
  -1 / 1209600,
  1 / 47900160,
  -691 / 1307674368000,
  1 / 74724249600,
  -3617 / 10670622842880000,
];

/** Past this ζ(s) − 1 is below half an ulp of 1. */
const ZETA_IS_ONE = 60;

/** n^−s in two doubles, for s up to 60. */
function inversePower(n: number, s: DD): DD {
  const e = ddExp(ddNeg(ddMul(s, LN_OF[n] ?? ONE)));
  let scale = 1;
  for (let i = e.k; i < 0; i += 1) scale /= 2;
  return [e.m[0] * scale, e.m[1] * scale];
}

/**
 * ζ(s) for s > 0, by Euler–Maclaurin: eleven terms of the sum, and corrections
 * that make them behave like all of them.
 *
 * Below 1 the sum diverges and the corrections do not care: the eleven terms and
 * the integral that replaces the rest nearly cancel, which two doubles can afford.
 */
function zetaPositive(s: DD): DD {
  if (s[0] > ZETA_IS_ONE) return ONE;
  let total = ONE;
  for (let n = 2; n < ZETA_TERMS; n += 1) {
    total = ddAdd(total, inversePower(n, s));
  }
  const last = inversePower(ZETA_TERMS, s);
  total = ddAdd(total, [last[0] / 2, last[1] / 2]);
  const integral = ddDiv(ddMul([ZETA_TERMS, 0], last), ddAdd(s, [-1, 0]));
  // The corrections are small enough for one double: each is a rising factorial
  // over a growing power.
  let corrections = 0;
  let rising = s[0];
  let power = last[0] / ZETA_TERMS;
  for (let k = 1; k <= ZETA_BERNOULLI.length; k += 1) {
    corrections += (ZETA_BERNOULLI[k - 1] ?? 0) * rising * power;
    rising *= (s[0] + 2 * k - 1) * (s[0] + 2 * k);
    power /= ZETA_TERMS * ZETA_TERMS;
  }
  return ddAdd(ddAdd(total, integral), [corrections, 0]);
}

/** Below this ζ is out of range of a double between its zeros. */
const ZETA_OVERFLOWS = -300;

/**
 * `zeta(s)` — the Riemann zeta function, for real s.
 *
 * Left of zero the functional equation reflects the argument across s = ½, which
 * is why this needs Γ and a sine. ζ(1) is the pole; the even whole numbers below
 * zero are zeros and come out exactly zero.
 */
export function zeta(s: number): number {
  if (Number.isNaN(s) || s === Number.NEGATIVE_INFINITY) return Number.NaN;
  if (s === 1) return Number.POSITIVE_INFINITY;
  if (Math.abs(s) < NEXT_TO_ZERO) return -0.5;
  if (s > 0) return zetaPositive([s, 0])[0];
  // ζ(s) = 2·(2π)^(s−1)·sin(πs/2)·Γ(1−s)·ζ(1−s)
  const { sin } = ddSinCosPi([s / 2, 0]);
  if (sin[0] === 0) return 0;
  if (s < ZETA_OVERFLOWS) return sin[0] > 0 ? Number.POSITIVE_INFINITY : Number.NEGATIVE_INFINITY;
  const mirrored = twoSum(1, -s);
  const { log, over } = gammaParts(mirrored);
  const e = ddExp(ddAdd(log, ddNeg(ddMul(mirrored, LN_2PI))));
  const front = ddDiv(ddMul([2 * sin[0], 2 * sin[1]], zetaPositive(mirrored)), over);
  return fromScaled(ddMul(front, e.m), e.k);
}
