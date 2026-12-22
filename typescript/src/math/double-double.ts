/**
 * Double-double arithmetic — a number carried as the sum of two doubles.
 *
 * ── Why this file exists ─────────────────────────────────────────────────────
 * Some functions cannot be good to a few ulp when every step is one double wide.
 * `exp` turns the ABSOLUTE error of its argument into a RELATIVE error of its
 * answer, so `exp(y · log x)` with |y · log x| = 300 loses three hundred times
 * what the logarithm lost; and next to a zero or a pole the answer is what is
 * left of two large numbers after they cancel. `pow`, Γ, log Γ, ψ, β and ζ all
 * go through one or both. Carried in two doubles — about 32 significant digits —
 * the loss happens far below the digits that are printed.
 *
 * ── What it is built from ────────────────────────────────────────────────────
 * Only `+ - * /`, which IEEE-754 gives exactly one legal answer, so the five
 * implementations land on the same pair of doubles for free — as long as they do
 * the same operations in the same ORDER. No fused multiply-add anywhere: not
 * every language has one, and one that slipped in would change the low half.
 */

/** A value `hi + lo`, with `lo` at most half an ulp of `hi`. */
export type DD = readonly [hi: number, lo: number];

/** 2²⁷ + 1 — Dekker's splitting constant. */
const SPLIT = 134217729;

/** ln 2, π and π/2 to thirty-two digits. */
export const LN2_DD: DD = [0.6931471805599453, 2.3190468138462996e-17];
export const PI_DD: DD = [3.141592653589793, 1.2246467991473532e-16];
export const PIO2_DD: DD = [1.5707963267948966, 6.123233995736766e-17];

const ZERO: DD = [0, 0];
const ONE: DD = [1, 0];

/** `a + b` and exactly what the rounding threw away. */
export function twoSum(a: number, b: number): DD {
  const s = a + b;
  const t = s - a;
  return [s, a - (s - t) + (b - t)];
}

/** The same, for |a| ≥ |b|. */
function quickTwoSum(a: number, b: number): DD {
  const s = a + b;
  return [s, b - (s - a)];
}

/** `a · b` and exactly what the rounding threw away. Both sides below 2⁹⁹⁶. */
export function twoProd(a: number, b: number): DD {
  const p = a * b;
  const s = SPLIT * a;
  const ah = s - (s - a);
  const al = a - ah;
  const t = SPLIT * b;
  const bh = t - (t - b);
  const bl = b - bh;
  return [p, ah * bh - p + ah * bl + al * bh + al * bl];
}

export function ddAdd(a: DD, b: DD): DD {
  const [s, e] = twoSum(a[0], b[0]);
  const [t, f] = twoSum(a[1], b[1]);
  const [u, g] = quickTwoSum(s, e + t);
  return quickTwoSum(u, g + f);
}

export function ddMul(a: DD, b: DD): DD {
  const [p, e] = twoProd(a[0], b[0]);
  return quickTwoSum(p, e + (a[0] * b[1] + a[1] * b[0]));
}

export function ddDiv(a: DD, b: DD): DD {
  const q1 = a[0] / b[0];
  const r1 = ddAdd(a, ddMul([-q1, 0], b));
  const q2 = r1[0] / b[0];
  const r2 = ddAdd(r1, ddMul([-q2, 0], b));
  const q3 = r2[0] / b[0];
  const [h, l] = quickTwoSum(q1, q2);
  return quickTwoSum(h, l + q3);
}

export function ddNeg(a: DD): DD {
  return [-a[0], -a[1]];
}

/** How many terms of the series for `ln` and of 1/n! are kept. */
const LN_TERMS = 21;
const FACTORIAL_TERMS = 30;

/** 1/(2k+1), for the atanh series behind `ln`. */
const INVERSE_ODD: readonly DD[] = Array.from({ length: LN_TERMS }, (_, k) =>
  ddDiv(ONE, [2 * k + 1, 0]),
);

/** 1/n! — one table for the exponential, the sine and the cosine. */
const INVERSE_FACTORIAL: readonly DD[] = inverseFactorials();

function inverseFactorials(): DD[] {
  const out: DD[] = [ONE];
  for (let n = 1; n < FACTORIAL_TERMS; n += 1) {
    out.push(ddDiv(out[n - 1] ?? ONE, [n, 0]));
  }
  return out;
}

/**
 * A polynomial in `z`, ascending coefficients, the first `wide` of them carried
 * in two doubles and the rest in one.
 *
 * The high terms are small, so an ordinary rounding there lands far below the
 * low half of the sum — and an ordinary step is a tenth of the price. `wide` says
 * how far down the answer has to be right.
 */
export function ddHorner(coeff: readonly DD[], z: DD, wide: number): DD {
  let tail = 0;
  for (let i = coeff.length - 1; i >= wide; i -= 1) {
    tail = tail * z[0] + (coeff[i] ?? ZERO)[0];
  }
  let sum: DD = [tail, 0];
  for (let i = wide - 1; i >= 0; i -= 1) {
    sum = ddAdd(ddMul(sum, z), coeff[i] ?? ZERO);
  }
  return sum;
}

/** Enough wide terms for an answer that is only going to be rounded. */
export const LN_BRISK = 4;
/** Every term wide, for an answer that will still have something subtracted from it. */
export const LN_FULL = LN_TERMS;

/**
 * `ln x` for a finite x above zero.
 *
 * `x = m · 2^e` by exact halving, then `2·atanh((m−1)/(m+1))` — the same route
 * `log` takes. `m − 1` is exact, so the answer keeps its digits next to x = 1,
 * where it approaches zero.
 */
export function ddLn(x: DD, wide: number): DD {
  let m = x[0];
  let l = x[1];
  let e = 0;
  while (m >= 1.4142135623730951) {
    m /= 2;
    l /= 2;
    e += 1;
  }
  while (m < 0.7071067811865476) {
    m *= 2;
    l *= 2;
    e -= 1;
  }
  const s = ddDiv(ddAdd([m, l], [-1, 0]), ddAdd([m, l], ONE));
  const series = ddMul(s, ddHorner(INVERSE_ODD, ddMul(s, s), wide));
  return ddAdd(ddMul([e, 0], LN2_DD), [2 * series[0], 2 * series[1]]);
}

/** A value `m · 2^k`: what an exponential is before anybody decides it fits. */
export interface Scaled {
  readonly m: DD;
  readonly k: number;
}

/** `e^x`, good to about 2⁻⁷⁰, for |x| below 10⁹. */
export function ddExp(x: DD): Scaled {
  const k = Math.trunc(x[0] / LN2_DD[0] + (x[0] >= 0 ? 0.5 : -0.5));
  const r = ddAdd(x, ddMul([-k, 0], LN2_DD));
  return { m: ddHorner(EXP_TERMS, r, 6), k };
}

const EXP_TERMS: readonly DD[] = INVERSE_FACTORIAL.slice(0, 19);

/** The largest exponent of a double, and one no rounding brings back from zero. */
const MAX_EXPONENT = 1023;
const MIN_EXPONENT = -1080;

/** `m · 2^k` as the nearest double, rounding once even where the result is subnormal. */
export function fromScaled(m: DD, k: number): number {
  let v = m[0];
  // Plain zero rather than a signed one: the five have to agree, and nothing
  // downstream can tell the two apart.
  if (v === 0) return 0;
  if (!Number.isFinite(v)) return v;
  let e = k;
  while (Math.abs(v) >= 2) {
    v /= 2;
    e += 1;
  }
  while (Math.abs(v) < 1) {
    v *= 2;
    e -= 1;
  }
  if (e > MAX_EXPONENT) return v > 0 ? Number.POSITIVE_INFINITY : Number.NEGATIVE_INFINITY;
  if (e < MIN_EXPONENT) return 0;
  return scaleByPowerOfTwo(v, e);
}

/** Halve `value` exactly `count` times. Exact while the result stays normal. */
function halveTimes(value: number, count: number): number {
  let out = value;
  for (let i = 0; i < count; i += 1) {
    out /= 2;
  }
  return out;
}

/** The most halvings that keep a value near 1 inside the normal range. */
const DEEPEST_NORMAL_HALVING = 1021;

/**
 * `value · 2^n` for an integer n, with `value` near 1.
 *
 * Stepping one power at a time is exact — while the numbers stay normal. Below
 * 2⁻¹⁰²² they do not: a subnormal has fewer bits than it started with, and
 * every further halving rounds again. Halving all the way down from 1 to 2⁻¹⁰⁷⁴
 * that way threw away most of the answer — `exp(-730)` came back
 * 9.22631e-318 against a true 9.226315e-318, and `exp(-745)` came back 0
 * against 5e-324.
 *
 * So a deep scaling is split: down to the edge of the normal range in exact
 * steps, then ONE multiplication by a small power of two — itself exact, being
 * no smaller than 2⁻⁵⁹ — which rounds once and only once.
 */
export function scaleByPowerOfTwo(value: number, n: number): number {
  if (n >= -DEEPEST_NORMAL_HALVING) {
    let out = value;
    let k = n;
    while (k > 0) {
      out *= 2;
      k -= 1;
    }
    return halveTimes(out, -k);
  }
  const atTheEdge = halveTimes(value, DEEPEST_NORMAL_HALVING);
  const remainder = halveTimes(1, -(n + DEEPEST_NORMAL_HALVING));
  return atTheEdge * remainder;
}

/** 1/(2k+1)! and 1/(2k)! with alternating signs — sin(t)/t and cos(t) over t². */
const SIN_TERMS: readonly DD[] = alternating(1);
const COS_TERMS: readonly DD[] = alternating(0);

function alternating(first: number): DD[] {
  const out: DD[] = [];
  for (let n = first; n < FACTORIAL_TERMS; n += 2) {
    const c = INVERSE_FACTORIAL[n] ?? ZERO;
    out.push(out.length % 2 === 0 ? c : ddNeg(c));
  }
  return out;
}

/** `sin(πr)` and `cos(πr)` for |r| ≤ ¼. */
function quarterWave(r: DD): { sin: DD; cos: DD } {
  const t = ddMul(PI_DD, r);
  const z = ddMul(t, t);
  return {
    sin: ddMul(t, ddHorner(SIN_TERMS, z, SIN_TERMS.length)),
    cos: ddHorner(COS_TERMS, z, COS_TERMS.length),
  };
}

/**
 * `sin(πx)` and `cos(πx)`, taken from the distance to the nearest whole number.
 *
 * The reflections of Γ, ψ and ζ need these next to the integers, where the sine
 * approaches zero. The whole part comes off exactly BEFORE π is brought in, so
 * the answer keeps all its digits however close the zero is.
 */
export function ddSinCosPi(x: DD): { sin: DD; cos: DD } {
  const n = Math.floor(x[0] + 0.5);
  const r = twoSum(x[0] - n, x[1]);
  let sin: DD;
  let cos: DD;
  if (Math.abs(r[0]) <= 0.25) {
    ({ sin, cos } = quarterWave(r));
  } else {
    // Past an eighth of a turn the two trade places: sin(πr) = cos(π(½ − r)).
    const right = r[0] > 0;
    const other = quarterWave(ddAdd([0.5, 0], right ? ddNeg(r) : r));
    sin = right ? other.cos : ddNeg(other.cos);
    cos = other.sin;
  }
  return n % 2 === 0 ? { sin, cos } : { sin: ddNeg(sin), cos: ddNeg(cos) };
}
