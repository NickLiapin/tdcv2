/**
 * TdcMath — the transcendental functions, computed by TDC rather than by the
 * host language.
 *
 * ── Why this file exists ─────────────────────────────────────────────────────
 * IEEE-754 pins down `+`, `-`, `*`, `/` and `sqrt`: each has exactly one legal
 * answer, so every language agrees about them. It says nothing about `sin`,
 * `cos`, `exp`, `log` or `pow` — every libm picks its own algorithm — and the
 * difference is real rather than theoretical. Measured on one machine, one day:
 *
 *     tan(1)      Node 3ff8eb245cbee3a6   Python 3ff8eb245cbee3a5
 *     cos(1000)   Node 3fe1ff026793f1bb   Python 3fe1ff026793f1bc
 *
 * Sixteen of seventy-seven sampled values disagree somewhere across the five
 * implementations. In `timeseries` that never shows: every number is rounded to
 * a decimal string before it becomes output, so the last bit dies on the way
 * out. An `if=` has no rounding step — a comparison turns that bit into a
 * different row, and a different file, on a tool whose whole promise is that
 * five implementations produce the same bytes.
 *
 * So TDC computes these itself, the way it already computes its own random
 * numbers rather than trusting each language's.
 *
 * ── The one rule ─────────────────────────────────────────────────────────────
 * **Nothing in this file may call a transcendental function of the host.** No
 * `Math.sin`, no `Math.exp`, no `Math.pow`. Only:
 *
 *   +  -  *  /        IEEE-754 correctly rounded, one legal answer
 *   Math.sqrt         also correctly rounded by the standard — verified equal
 *                     across Node, Python, Java and Rust before being relied on
 *   Math.abs, Math.floor, Math.trunc, comparisons — exact, no rounding at all
 *
 * One `Math.sin` slipped into one of the five ports would bring the divergence
 * straight back, and it would be invisible until a shared fixture compared the
 * bits. That fixture exists; keep it that way.
 *
 * ── What this is NOT ─────────────────────────────────────────────────────────
 * It is not an attempt to match the system libm, and not a claim of correct
 * rounding. The results here land within about 2 ulp of the true value, which
 * is the same neighbourhood a libm occupies. What matters is that all five
 * implementations land on the SAME double, and identical arithmetic gets that
 * for free.
 */

import {
  ddAdd,
  ddDiv,
  ddExp,
  ddHorner,
  ddLn,
  ddMul,
  fromScaled,
  LN_BRISK,
  scaleByPowerOfTwo,
  twoProd,
  twoSum,
  type DD,
} from './double-double.js';
import { reduceByQuarterTurn } from './quarter-turn.js';

export { beta, digamma, gamma, lgamma, zeta } from './gamma-family.js';

/** π and e as their nearest doubles. */
export const PI = 3.141592653589793;
export const E = 2.718281828459045;

// ln 2, split so that `k * LN2_HI` stays exact for the integer k that range
// reduction produces. Subtracting the two pieces separately keeps the low bits
// a single constant would have thrown away.
const LN2_HI = 0.6931471803691238;
const LN2_LO = 1.9082149292705877e-10;
const LN2 = 0.6931471805599453;

const PIO2 = 1.5707963267948966;

/**
 * Taylor coefficients for (sin(r) − r)/r³ over r², ascending: ∓1/(2n+3)!.
 *
 * The count is set by the WORST point of the reduced interval, |r| = π/4, not
 * by a typical one. Stopping at 1/15! leaves a first-omitted term of 6·10⁻¹⁷
 * there — half an ulp, which is the edge of acceptable; 1/17! puts it at
 * 8·10⁻²⁰ and settles it. Measuring accuracy on a narrow sample would have
 * missed the difference entirely, because it only shows at the ends.
 */
const SIN_COEFF = [
  -1 / 6,
  1 / 120,
  -1 / 5040,
  1 / 362880,
  -1 / 39916800,
  1 / 6227020800,
  -1 / 1307674368000,
  1 / 355687428096000,
];

/**
 * Taylor coefficients for (cos(r) − 1)/r² over r², ascending: ∓1/(2n+2)!.
 *
 * Nine of them, and the last two are not optional. At |r| = π/4 a series that
 * stops at 1/14! is off by 1.4·10⁻¹⁵ — thirteen ulp — and `sin` and `tan` both
 * inherit that, since a quarter-turn reduction routes half of all arguments
 * through this series and `tan` divides by it.
 */
const COS_COEFF = [
  -1 / 2,
  1 / 24,
  -1 / 720,
  1 / 40320,
  -1 / 3628800,
  1 / 479001600,
  -1 / 87178291200,
  1 / 20922789888000,
  -1 / 6402373705728000,
];

/**
 * Taylor coefficients for eʳ over r, ascending: 1/n!.
 *
 * Horner rather than the forward recurrence `term = term·r/i` this used to run.
 * Both truncate at the same place, but the recurrence rounds twice per term and
 * carries that error into the next one, which measured 4 ulp against 1 for the
 * same number of terms.
 */
const EXP_COEFF = [
  1,
  1,
  1 / 2,
  1 / 6,
  1 / 24,
  1 / 120,
  1 / 720,
  1 / 5040,
  1 / 40320,
  1 / 362880,
  1 / 3628800,
  1 / 39916800,
  1 / 479001600,
  1 / 6227020800,
  1 / 87178291200,
  1 / 1307674368000,
];

/** The largest and smallest arguments `exp` can answer with a finite double. */
const EXP_OVERFLOW = 709.782712893384;
const EXP_UNDERFLOW = -745.1332191019411;

/**
 * `sqrt` — delegated, and that is safe.
 *
 * IEEE-754 requires square root to be correctly rounded: there is one legal
 * answer and every implementation must give it. Measured across Node, Python,
 * Java and Rust before this line was written; all four agreed on every sample.
 */
export function sqrt(x: number): number {
  return Math.sqrt(x);
}

/**
 * `exp(x)` — range-reduced to `2^k · e^r` with |r| ≤ ln2/2, then Taylor.
 *
 * `k · LN2_HI` is exact: the constant carries 21 zero low bits, so any k this
 * reduction can produce multiplies without rounding, and the subtraction keeps
 * every digit a single ln2 constant would have thrown away.
 */
export function exp(x: number): number {
  if (Number.isNaN(x)) return Number.NaN;
  if (x > EXP_OVERFLOW) return Number.POSITIVE_INFINITY;
  if (x < EXP_UNDERFLOW) return 0;
  const k = Math.trunc(x / LN2 + (x >= 0 ? 0.5 : -0.5));
  const r = x - k * LN2_HI - k * LN2_LO;
  let sum = 0;
  for (let i = EXP_COEFF.length - 1; i >= 0; i -= 1) {
    sum = sum * r + (EXP_COEFF[i] ?? 0);
  }
  return scaleByPowerOfTwo(sum, k);
}

/**
 * The series for `atanh(s)/s` over s², shared by `log` and `log1p`.
 *
 * The two callers reduce to different intervals, so each names how far to go:
 * `log` halves its argument until |s| <= 0.1716 and thirteen terms suffice,
 * while `log1p` cannot halve — it must not form `1 + x` at all — and reaches
 * |s| <= 1/3, where thirteen terms are 63 ulp out and twenty are 2.
 */
function atanhSeries(s2: number, highestOddPower: number): number {
  let sum = 0;
  for (let i = highestOddPower; i >= 1; i -= 2) {
    sum = sum * s2 + 1 / i;
  }
  return sum;
}

/**
 * `log(x)` — natural logarithm.
 *
 * `x` is split into `m · 2^e` with m near 1 by halving and doubling, both exact.
 * Then `log(m) = 2·atanh(s)` with `s = (m−1)/(m+1)`, whose series converges fast
 * because |s| ≤ 0.1716 over the reduced range.
 */
export function log(x: number): number {
  if (Number.isNaN(x) || x < 0) return Number.NaN;
  if (x === 0) return Number.NEGATIVE_INFINITY;
  if (x === Number.POSITIVE_INFINITY) return Number.POSITIVE_INFINITY;
  let m = x;
  let e = 0;
  while (m >= 1.4142135623730951) {
    m /= 2;
    e += 1;
  }
  while (m < 0.7071067811865476) {
    m *= 2;
    e -= 1;
  }
  const s = (m - 1) / (m + 1);
  return 2 * s * atanhSeries(s * s, 25) + e * LN2_HI + e * LN2_LO;
}

/**
 * The largest k for which 10^k and 10^-k are both exactly doubles.
 *
 * Past 10^22 a power of ten is no longer representable — 10^23 is not a double
 * — so beyond here \exact\ has nothing to mean, and the general formula takes
 * over. The positive side survives to 10^24, but the pair has to agree for the
 * function to behave the same in both directions.
 */
const EXACT_POWER_OF_TEN = 22;

/**
 * `log10(x)`.
 *
 * A power of ten is the argument someone passes to `log10`, and `log(x)/ln10`
 * gets it wrong: it returned 2.9999999999999996 for 1000. There is no exponent
 * to separate here the way `log2` separates a power of two — a double is binary
 * — so the whole answer is checked instead: if raising ten back to it returns
 * the argument unchanged, it was exact and is given as a whole number.
 *
 * The check needs no tolerance. Ten squared and multiplied up to 10²² is exact at
 * every step, so the equality is the test.
 */
export function log10(x: number): number {
  const r = log(x) / 2.302585092994046;
  const whole = Math.round(r);
  if (Math.abs(whole) <= EXACT_POWER_OF_TEN) {
    // A NEGATIVE power has to be built from the positive one and inverted.
    // `pow(10, -2)` squares 1/10, and a tenth is not exact in binary, so the
    // square misses 0.01; `1 / pow(10, 2)` is one rounding of an exact 100 and
    // lands on the double that 1e-2 denotes.
    const p = whole >= 0 ? repeatedSquaring(10, whole) : 1 / repeatedSquaring(10, -whole);
    if (p === x) return whole;
  }
  return r;
}

function sinCore(r: number): number {
  const z = r * r;
  let sum = 0;
  for (let i = SIN_COEFF.length - 1; i >= 0; i -= 1) {
    sum = sum * z + (SIN_COEFF[i] ?? 0);
  }
  return r + r * z * sum;
}

function cosCore(r: number): number {
  const z = r * r;
  let sum = 0;
  for (let i = COS_COEFF.length - 1; i >= 0; i -= 1) {
    sum = sum * z + (COS_COEFF[i] ?? 0);
  }
  return 1 + z * sum;
}

export function sin(x: number): number {
  if (Number.isNaN(x) || !Number.isFinite(x)) return Number.NaN;
  const { quadrant, remainder } = reduceByQuarterTurn(x);
  if (quadrant === 0) return sinCore(remainder);
  if (quadrant === 1) return cosCore(remainder);
  if (quadrant === 2) return -sinCore(remainder);
  return -cosCore(remainder);
}

export function cos(x: number): number {
  if (Number.isNaN(x) || !Number.isFinite(x)) return Number.NaN;
  const { quadrant, remainder } = reduceByQuarterTurn(x);
  if (quadrant === 0) return cosCore(remainder);
  if (quadrant === 1) return -sinCore(remainder);
  if (quadrant === 2) return -cosCore(remainder);
  return sinCore(remainder);
}

/**
 * `tan(x)` — one reduction shared by both halves, so numerator and denominator
 * can never come from different quadrants.
 *
 * The four quadrants collapse to two cases: an even one leaves sin over cos, an
 * odd one swaps them and flips the sign.
 */
export function tan(x: number): number {
  if (Number.isNaN(x) || !Number.isFinite(x)) return Number.NaN;
  const { quadrant, remainder } = reduceByQuarterTurn(x);
  const s = sinCore(remainder);
  const c = cosCore(remainder);
  return quadrant % 2 === 0 ? s / c : -c / s;
}

/** Whole-number power by squaring: exact for as long as the results fit a double. */
function repeatedSquaring(base: number, exponent: number): number {
  let result = 1;
  let b = base;
  let n = exponent;
  while (n > 0) {
    if (n % 2 === 1) result *= b;
    b *= b;
    n = Math.trunc(n / 2);
  }
  return result;
}

/** The whole exponents where multiplying out costs under three ulp. */
const MULTIPLIED_OUT = 3;
/** Past these the answer is larger, or smaller, than every double. */
const POW_OVERFLOW = 750;
const POW_UNDERFLOW = -760;

/**
 * `pow(x, y)`.
 *
 * A square, a cube and a square root are what configs write, and they are done
 * directly: at most five roundings, and no logarithm to pay for.
 *
 * Everything else is `exp(y · log x)` with the logarithm and the product carried
 * in two doubles. In one, `exp` turns the ABSOLUTE error of its argument into a
 * RELATIVE error of its answer, so the drift grew with `|y · log x|` — 457 ulp at
 * 400 — and squaring repeatedly was no way out, because each squaring doubles the
 * error it is handed. Carried wide, the answer is the true one rounded once, and
 * so a whole answer comes out whole: `pow(10, 15)` is 1000000000000000.
 */
export function pow(x: number, y: number): number {
  if (Number.isNaN(y)) return Number.NaN;
  if (y === 0) return 1;
  if (Number.isNaN(x)) return Number.NaN;
  const wholeExponent = Number.isInteger(y);
  if (wholeExponent && Math.abs(y) <= MULTIPLIED_OUT) {
    return repeatedSquaring(y < 0 ? 1 / x : x, Math.abs(y));
  }
  // A negative base with a fractional exponent has no real answer, and saying
  // so is better than returning whatever the general route would produce.
  if (x < 0 && !wholeExponent) return Number.NaN;
  if (x === 0) return y > 0 ? 0 : Number.POSITIVE_INFINITY;
  if (y === 0.5) return Math.sqrt(x);
  if (y === -0.5) return 1 / Math.sqrt(x);
  const a = Math.abs(x);
  const sign_ = x < 0 && y % 2 !== 0 ? -1 : 1;
  if (a === 1) return sign_;
  // One double is enough to see that there is nothing to compute, and it is what
  // answers for an infinite x or y.
  const size = y * log(a);
  if (size > POW_OVERFLOW) return sign_ * Number.POSITIVE_INFINITY;
  if (size < POW_UNDERFLOW) return 0;
  const e = ddExp(ddMul([y, 0], ddLn([a, 0], LN_BRISK)));
  return sign_ * fromScaled(e.m, e.k);
}

/* ── The second wave: inverses and hyperbolics ────────────────────────────────
 *
 * Same rule as everything above: `+ - * /`, `Math.sqrt`, and the functions this
 * file already built. Nothing here calls a transcendental of the host.
 */

/** π/2, π/4 and 3π/4 as their nearest doubles — the quadrant answers `atan2` returns. */
const PIO4 = 0.7853981633974483;
const PI3O4 = 2.356194490192345;

/**
 * Taylor coefficients for atan(t)/t over t², ascending: ∓1/(2n+1).
 *
 * Twenty-four, because the reduction below halves the argument ONCE and no
 * more. Each halving costs a `sqrt`, a divide and their roundings; measured
 * against the host, one halving with this many terms lands at 2 ulp, two
 * halvings with sixteen at 3, and three with twelve at 4. Series terms are
 * cheaper than reduction steps here, which is the opposite of the usual advice
 * and the reason this is written down.
 */
const ATAN_COEFF = [
  1,
  -1 / 3,
  1 / 5,
  -1 / 7,
  1 / 9,
  -1 / 11,
  1 / 13,
  -1 / 15,
  1 / 17,
  -1 / 19,
  1 / 21,
  -1 / 23,
  1 / 25,
  -1 / 27,
  1 / 29,
  -1 / 31,
  1 / 33,
  -1 / 35,
  1 / 37,
  -1 / 39,
  1 / 41,
  -1 / 43,
  1 / 45,
  -1 / 47,
];

/** Taylor coefficients for sinh(x)/x over x², ascending: 1/(2n+1)!. */
const SINH_COEFF = [
  1,
  1 / 6,
  1 / 120,
  1 / 5040,
  1 / 362880,
  1 / 39916800,
  1 / 6227020800,
  1 / 1307674368000,
];

/** Taylor coefficients for cosh(x) over x², ascending: 1/(2n)!. */
const COSH_COEFF = [
  1,
  1 / 2,
  1 / 24,
  1 / 720,
  1 / 40320,
  1 / 3628800,
  1 / 479001600,
  1 / 87178291200,
];

/** Horner over z, ascending coefficients — the shape every series here uses. */
function horner(coeff: readonly number[], z: number): number {
  let sum = 0;
  for (let i = coeff.length - 1; i >= 0; i -= 1) {
    sum = sum * z + (coeff[i] ?? 0);
  }
  return sum;
}

/**
 * Half-angle for the arctangent: `atan(t) = 2·atan(h(t))`.
 *
 * Built from `sqrt` alone, so it is as well-defined as `sqrt` is.
 */
function atanHalf(t: number): number {
  return t / (1 + Math.sqrt(1 + t * t));
}

/** `atan` on [0, 1], halved once so the series runs on |t| ≤ 0.4143. */
function atanCore(t: number): number {
  const h = atanHalf(t);
  return 2 * (h * horner(ATAN_COEFF, h * h));
}

/**
 * `atan(x)` — the arctangent, in radians, over the whole real line.
 *
 * Above 1 the argument is flipped with `atan(x) = π/2 − atan(1/x)`, which keeps
 * the series on the interval it was built for and makes the infinities fall out
 * for free.
 */
export function atan(x: number): number {
  if (Number.isNaN(x)) return Number.NaN;
  if (x === Number.POSITIVE_INFINITY) return PIO2;
  if (x === Number.NEGATIVE_INFINITY) return -PIO2;
  const sign = x < 0 ? -1 : 1;
  const a = Math.abs(x);
  const r = a > 1 ? PIO2 - atanCore(1 / a) : atanCore(a);
  return sign * r;
}

/**
 * `atan2(y, x)` — the angle of the point (x, y), in radians, over (−π, π].
 *
 * The quadrant cannot be recovered from `y/x` alone: the ratio is the same in
 * opposite quadrants, which is the whole reason this function exists separately
 * from `atan`.
 */
export function atan2(y: number, x: number): number {
  if (Number.isNaN(y) || Number.isNaN(x)) return Number.NaN;
  const yInf = !Number.isFinite(y);
  const xInf = !Number.isFinite(x);
  if (yInf && xInf) {
    const magnitude = x > 0 ? PIO4 : PI3O4;
    return y > 0 ? magnitude : -magnitude;
  }
  if (yInf) return y > 0 ? PIO2 : -PIO2;
  if (xInf) {
    // Plain zero rather than negative zero: the five implementations have to
    // agree, and a signed zero is one more thing for four ports to get subtly
    // different. Nothing downstream can tell them apart — it renders as "0"
    // and compares equal to 0.
    if (x > 0) return 0;
    return y < 0 ? -PI : PI;
  }
  if (x === 0 && y === 0) return 0;
  if (x === 0) return y > 0 ? PIO2 : -PIO2;
  if (y === 0) return x > 0 ? 0 : PI;
  const r = atan(y / x);
  if (x > 0) return r;
  return y > 0 ? r + PI : r - PI;
}

/** `asin` on [0, 0.5], where `1 − a²` keeps every bit it started with. */
function asinSmall(a: number): number {
  return atan(a / Math.sqrt(1 - a * a));
}

/**
 * `asin(x)` — the arcsine, in radians, over [−1, 1].
 *
 * Past a half the direct route would compute `1 − a²` with a and 1 nearly
 * equal, and lose most of its digits before `sqrt` ever saw them. The
 * half-angle identity `asin(a) = π/2 − 2·asin(√((1−a)/2))` moves the
 * subtraction to `1 − a`, which is exact in that range, and lands back on the
 * branch above.
 */
export function asin(x: number): number {
  if (Number.isNaN(x)) return Number.NaN;
  const sign = x < 0 ? -1 : 1;
  const a = Math.abs(x);
  if (a > 1) return Number.NaN;
  if (a === 1) return sign * PIO2;
  if (a <= 0.5) return sign * asinSmall(a);
  return sign * (PIO2 - 2 * asinSmall(Math.sqrt((1 - a) / 2)));
}

/**
 * `acos(x)` — the arccosine, in radians, over [−1, 1].
 *
 * Not `π/2 − asin(x)` everywhere: near x = 1 the answer approaches zero, and
 * that subtraction would compute it as the difference of two numbers that are
 * nearly π/2, throwing away every digit that matters. Each end gets the form
 * that keeps them.
 */
export function acos(x: number): number {
  if (Number.isNaN(x)) return Number.NaN;
  if (x > 1 || x < -1) return Number.NaN;
  if (x === 1) return 0;
  if (x === -1) return PI;
  if (x >= 0.5) return 2 * asinSmall(Math.sqrt((1 - x) / 2));
  if (x <= -0.5) return PI - 2 * asinSmall(Math.sqrt((1 + x) / 2));
  return PIO2 - asinSmall(Math.abs(x)) * (x < 0 ? -1 : 1);
}

/** `eᵃ / 2` for an a whose exponential overflows; a/2 is exact. */
function halfExpLarge(a: number): number {
  const half = exp(a / 2);
  return (half / 2) * half;
}

/**
 * `sinh(x)` — the hyperbolic sine.
 *
 * Below a half the exponential route would compute `eˣ − e⁻ˣ` with the two
 * nearly equal and cancel away the answer, so the series takes over there.
 * Above it there is no cancellation left to fear.
 */
export function sinh(x: number): number {
  if (Number.isNaN(x) || !Number.isFinite(x)) return x;
  const a = Math.abs(x);
  if (a < 0.5) return x * horner(SINH_COEFF, x * x);
  const sign = x < 0 ? -1 : 1;
  // Past this point eˣ overflows but sinh(x) still fits, so it is built from two
  // halves. Folding the ½ into the exponent instead, as `a − ln 2`, rounded the
  // argument and cost 494 ulp.
  if (a > 709) return sign * halfExpLarge(a);
  const t = exp(a);
  return (sign * (t - 1 / t)) / 2;
}

/**
 * `cosh(x)` — the hyperbolic cosine.
 *
 * A sum rather than a difference, so nothing cancels; the series below a half
 * is for accuracy, not for survival.
 */
export function cosh(x: number): number {
  if (Number.isNaN(x)) return Number.NaN;
  if (!Number.isFinite(x)) return Number.POSITIVE_INFINITY;
  const a = Math.abs(x);
  if (a < 0.5) return horner(COSH_COEFF, x * x);
  if (a > 709) return halfExpLarge(a);
  const t = exp(a);
  return (t + 1 / t) / 2;
}

/**
 * `tanh(x)` — the hyperbolic tangent.
 *
 * Past 20 the true value is within 10⁻¹⁷ of 1, closer than the next double, so
 * the answer is 1 and computing e⁴⁰ to discover that would be waste.
 */
export function tanh(x: number): number {
  if (Number.isNaN(x)) return Number.NaN;
  const sign = x < 0 ? -1 : 1;
  if (!Number.isFinite(x)) return sign;
  const a = Math.abs(x);
  if (a > 20) return sign;
  if (a < 0.5) {
    const z = x * x;
    return (x * horner(SINH_COEFF, z)) / horner(COSH_COEFF, z);
  }
  const u = exp(2 * a);
  return (sign * (u - 1)) / (u + 1);
}

/**
 * `cbrt(x)` — the cube root, defined for negatives too.
 *
 * `pow(x, 1/3)` is not the same function: 1/3 is not a double, and a negative
 * base with a fractional exponent has no real answer at all. So this is its own
 * function, reduced by powers of eight — exact, being powers of two — and then
 * refined by Newton's method, which triples its correct digits each pass.
 */
export function cbrt(x: number): number {
  if (Number.isNaN(x) || !Number.isFinite(x) || x === 0) return x;
  const sign = x < 0 ? -1 : 1;
  let a = Math.abs(x);
  let e = 0;
  while (a >= 8) {
    a /= 8;
    e += 1;
  }
  while (a < 1) {
    a *= 8;
    e -= 1;
  }
  // A straight line through the ends of [1, 8): within 11% everywhere, which
  // six Newton passes take past the last bit.
  let y = 1 + (a - 1) / 7;
  for (let i = 0; i < 6; i += 1) {
    y = (2 * y + a / (y * y)) / 3;
  }
  return sign * scaleByPowerOfTwo(y, e);
}

/* ── The third wave: the shapes that exist to avoid cancellation ──────────────
 *
 * `expm1` and `log1p` are not conveniences. Near zero, `exp(x) - 1` and
 * `log(1 + x)` each throw away most of their answer to a subtraction or to a
 * rounding that happens before the function is even called — and these two are
 * what the inverse hyperbolics are built from, which is why they come first.
 */

/** Taylor coefficients for (eˣ − 1)/x over x, ascending: 1/(n+1)!. */
const EXPM1_COEFF = [
  1,
  1 / 2,
  1 / 6,
  1 / 24,
  1 / 120,
  1 / 720,
  1 / 5040,
  1 / 40320,
  1 / 362880,
  1 / 3628800,
  1 / 39916800,
  1 / 479001600,
  1 / 6227020800,
  1 / 87178291200,
  1 / 1307674368000,
  1 / 20922789888000,
];

/**
 * `expm1(x)` — eˣ − 1, computed so that small x keeps its digits.
 *
 * `exp(0.0000001) - 1` in plain arithmetic is a subtraction of two numbers that
 * agree to seven places, and most of the answer dies in it. The series has no
 * subtraction to lose anything to.
 */
export function expm1(x: number): number {
  if (Number.isNaN(x)) return Number.NaN;
  if (Math.abs(x) < 0.5) return x * horner(EXPM1_COEFF, x);
  return exp(x) - 1;
}

/**
 * `log1p(x)` — log(1 + x), computed so that small x keeps its digits.
 *
 * The loss here happens before the logarithm is reached: `1 + 1e-20` IS 1 as a
 * double, so `log(1 + x)` returns zero for every x under 10⁻¹⁶. Reducing
 * instead to `2·atanh(x/(2+x))` never forms `1 + x` at all.
 */
export function log1p(x: number): number {
  if (Number.isNaN(x) || x < -1) return Number.NaN;
  if (x === -1) return Number.NEGATIVE_INFINITY;
  if (x === Number.POSITIVE_INFINITY) return Number.POSITIVE_INFINITY;
  // Past a half, `1 + x` has nothing left to lose and the direct route is both
  // shorter and better conditioned.
  if (Math.abs(x) >= 0.5) return log(1 + x);
  const s = x / (2 + x);
  return 2 * s * atanhSeries(s * s, 39);
}

/**
 * `log2(x)`.
 *
 * Not `log(x) / ln2`: that would make `log2(8)` come out 2.9999999999999996,
 * and a power of two is precisely the argument someone passes to `log2`. The
 * exponent is separated first, so a power of two returns a whole number exactly
 * and only the mantissa goes through the logarithm.
 */
export function log2(x: number): number {
  if (Number.isNaN(x) || x < 0) return Number.NaN;
  if (x === 0) return Number.NEGATIVE_INFINITY;
  if (x === Number.POSITIVE_INFINITY) return Number.POSITIVE_INFINITY;
  let m = x;
  let e = 0;
  while (m >= 1.4142135623730951) {
    m /= 2;
    e += 1;
  }
  while (m < 0.7071067811865476) {
    m *= 2;
    e -= 1;
  }
  if (m === 1) return e;
  return e + log(m) / LN2;
}

/**
 * `hypot(x, y)` — the length of the vector, without an intermediate that
 * overflows.
 *
 * `sqrt(x*x + y*y)` is the definition and the wrong implementation: for
 * x = 10²⁰⁰ the square overflows to infinity and the answer comes back
 * infinite, though it is perfectly representable. Factoring the larger side out
 * first keeps every intermediate near 1.
 */
export function hypot(x: number, y: number): number {
  // An infinite side wins even against a NaN on the other, which is what
  // IEEE-754 recommends: the length is infinite whatever the other side is.
  if (!Number.isFinite(x) && !Number.isNaN(x)) return Number.POSITIVE_INFINITY;
  if (!Number.isFinite(y) && !Number.isNaN(y)) return Number.POSITIVE_INFINITY;
  if (Number.isNaN(x) || Number.isNaN(y)) return Number.NaN;
  let a = Math.abs(x);
  let b = Math.abs(y);
  if (a < b) {
    const swap = a;
    a = b;
    b = swap;
  }
  if (a === 0) return 0;
  const ratio = b / a;
  return a * Math.sqrt(1 + ratio * ratio);
}

/** `sign(x)` — −1, 0 or 1. Exact: there is nothing here to round. */
export function sign(x: number): number {
  if (Number.isNaN(x)) return Number.NaN;
  if (x > 0) return 1;
  if (x < 0) return -1;
  return 0;
}

/**
 * `asinh(x)` — the inverse hyperbolic sine, over the whole real line.
 *
 * `log(x + sqrt(x² + 1))` is the textbook form and cancels for small x: the two
 * terms approach 1 and −1 of each other. Rewriting the argument as
 * `x + x²/(1 + sqrt(1 + x²))` leaves `log1p` a number near x rather than a
 * number near 1, and nothing cancels.
 */
export function asinh(x: number): number {
  if (Number.isNaN(x) || !Number.isFinite(x)) return x;
  const sign_ = x < 0 ? -1 : 1;
  const a = Math.abs(x);
  // Past this, a² would overflow while asinh(a) is still a small number; up
  // there sqrt(1 + a²) is a to every bit, so the answer is log(2a).
  if (a > 1e150) return sign_ * (log(a) + LN2);
  return sign_ * log1p(a + (a * a) / (1 + Math.sqrt(1 + a * a)));
}

/**
 * `acosh(x)` — the inverse hyperbolic cosine, defined for x ≥ 1.
 *
 * Written around `t = x − 1`, which is exact for the x near 1 where the answer
 * approaches zero and the textbook form loses it.
 */
export function acosh(x: number): number {
  if (Number.isNaN(x)) return Number.NaN;
  if (x < 1) return Number.NaN;
  if (x === 1) return 0;
  if (x === Number.POSITIVE_INFINITY) return Number.POSITIVE_INFINITY;
  if (x > 1e150) return log(x) + LN2;
  const t = x - 1;
  return log1p(t + Math.sqrt(2 * t + t * t));
}

/**
 * `atanh(x)` — the inverse hyperbolic tangent, over (−1, 1).
 *
 * `½·log((1+x)/(1−x))` forms a ratio near 1 for small x and loses it. The same
 * ratio written as `1 + 2x/(1−x)` hands `log1p` the small part directly.
 */
export function atanh(x: number): number {
  if (Number.isNaN(x)) return Number.NaN;
  if (x > 1 || x < -1) return Number.NaN;
  if (x === 1) return Number.POSITIVE_INFINITY;
  if (x === -1) return Number.NEGATIVE_INFINITY;
  // The identity is only well-conditioned on the positive side. Fed x = −0.999999
  // directly it hands `log1p` an argument of −0.9999995, which is the very
  // cancellation `log1p` exists to avoid — and the answer came back 37618 ulp
  // wrong. Folding to |x| first keeps that argument positive and large.
  const sign_ = x < 0 ? -1 : 1;
  const a = Math.abs(x);
  return sign_ * 0.5 * log1p((2 * a) / (1 - a));
}

/* ── The fourth wave: statistics ──────────────────────────────────────────────
 *
 * `erf`, `erfc` and the bell `gauss`. Γ and what is built on it live in
 * `gamma-family.ts`.
 */

/** 2/√π, the same to thirty-two digits, and 1/√π. */
const TWO_OVER_SQRT_PI = 1.1283791670955126;
const TWO_OVER_SQRT_PI_DD: DD = [1.1283791670955126, 1.533545961316588e-17];
const ONE_OVER_SQRT_PI = 0.5641895835477563;

/** 2²⁷ + 1 — Dekker's splitting constant. */
const SPLIT = 134217729;

/**
 * `e^(−(x + dx)²)`, computed so the rounding of the square never reaches the
 * exponent. `dx` is what x lost when it was rounded, or zero.
 *
 * This is the whole accuracy story for `erfc` and `gauss`. Squaring x rounds by
 * about x²·2⁻⁵³; `exp` then turns that ABSOLUTE error in its argument into a
 * RELATIVE error in its answer, so at x = 23 — where x² is 529 — the result drifts
 * by 529·2⁻⁵³ ≈ 6·10⁻¹⁴, which is four hundred ulp.
 *
 * The fix is to split x so that the high part squares EXACTLY: `hi` keeps 26
 * significant bits, so `hi·hi` needs 52 and fits. What is left over is tiny, and
 * `expm1` turns it into a correction factor without losing it.
 */
function expNegSquare(x: number, dx: number): number {
  // A number near the end of the range cannot be split: the product overflows. Its square is past
  // everything `exp` can answer, so it needs no splitting either.
  if (!(Math.abs(x) < BELL_ENDS)) return exp(-(x * x));
  const s = SPLIT * x;
  const hi = s - (s - x);
  const lo = x - hi;
  return exp(-hi * hi) * (1 + expm1(-(2 * hi * lo + lo * lo + 2 * x * dx)));
}

/** Past this `e^(−t²)` is below the smallest double. */
const BELL_ENDS = 28;

/**
 * `gauss(x, c, w)` = e^(−((x − c)/w)²) — the bell centred on c.
 *
 * The exponential multiplies the relative error of `(x − c)/w` by twice its
 * square, so what the subtraction and the division rounded away is carried along
 * rather than dropped: seven widths out it would cost a hundred ulp.
 */
export function gauss(x: number, c: number, w: number): number {
  const [d, lost] = twoSum(x, -c);
  const t = d / w;
  if (!(Math.abs(t) < BELL_ENDS)) return exp(-(t * t));
  const [p, e] = twoProd(t, w);
  const dt = (d - p - e + lost) / w;
  // A width too large to split has a quotient too small to matter.
  return expNegSquare(t, Math.abs(dt) < 1 ? dt : 0);
}

/** ±n!(2n+1): erf(x)·√π/2 is x·Σ x²ⁿ over these. */
const ERF_DENOMINATOR = [
  1, -3, 10, -42, 216, -1320, 9360, -75600, 685440, -6894720, 76204800, -918086400, 11975040000,
  -168129561600, 2528170444800, -40537905408000, 690452066304000, -12449059983360000,
];
const ERF_COEFF = ERF_DENOMINATOR.map((d) => 1 / d);

/** The first six of them to thirty-two digits, for `1 − erf`. */
const ERF_WIDE = 6;
const ERF_COEFF_DD: readonly DD[] = ERF_COEFF.map((c, n) =>
  n < ERF_WIDE ? ddDiv([1, 0], [ERF_DENOMINATOR[n] ?? 1, 0]) : [c, 0],
);

/** How deep the continued fraction for `erfc` runs. */
const ERFC_DEPTH = 160;

/** `erf` on [0, 1] — no exponential involved, so nothing amplifies. */
function erfSmall(x: number): number {
  return TWO_OVER_SQRT_PI * x * horner(ERF_COEFF, x * x);
}

/**
 * `1 − erf(x)` on [0, 1].
 *
 * At x = 1 erf is 0.84 and what is left is 0.16, so the subtraction multiplies
 * the error of erf by ten. Carried in two doubles it has none to multiply.
 */
function erfcSmall(x: number): number {
  const series = ddHorner(ERF_COEFF_DD, twoProd(x, x), ERF_WIDE);
  const [h, l] = ddMul(ddMul(TWO_OVER_SQRT_PI_DD, [x, 0]), series);
  return ddAdd([1, 0], [-h, -l])[0];
}

/**
 * `erfc` for x > 1, by continued fraction.
 *
 * A FIXED number of levels rather than a convergence test: one less thing for five
 * implementations to agree about. It starts from the value the fraction settles
 * towards, `f = k/2 / (x + f)` solved for f, instead of from zero: at the slowest
 * point, just above x = 1, two hundred levels from zero still left five ulp.
 */
function erfcLarge(x: number): number {
  let f = (Math.sqrt(x * x + 2 * ERFC_DEPTH) - x) / 2;
  for (let k = ERFC_DEPTH; k >= 1; k -= 1) {
    f = k / 2 / (x + f);
  }
  return (ONE_OVER_SQRT_PI * expNegSquare(x, 0)) / (x + f);
}

/**
 * `erf(x)` — the error function.
 *
 * Below 1 the series is used directly; above it, `1 − erfc(x)`, because there
 * erfc is the small quantity and the subtraction costs nothing.
 */
export function erf(x: number): number {
  if (Number.isNaN(x)) return Number.NaN;
  const sign_ = x < 0 ? -1 : 1;
  const a = Math.abs(x);
  if (!Number.isFinite(a)) return sign_;
  if (a <= 1) return sign_ * erfSmall(a);
  return sign_ * (1 - erfcLarge(a));
}

/**
 * `erfc(x)` — the complement, 1 − erf(x), and not computed that way past 1.
 *
 * At x = 5 the true value is 1.5·10⁻¹², which `1 − erf(x)` cannot produce at
 * all: erf(5) rounds to 1, and the subtraction gives zero. Twelve significant
 * digits, gone. That is the reason this function exists separately.
 */
export function erfc(x: number): number {
  if (Number.isNaN(x)) return Number.NaN;
  if (x === Number.POSITIVE_INFINITY) return 0;
  if (x === Number.NEGATIVE_INFINITY) return 2;
  if (x < 0) return 2 - erfc(-x);
  if (x <= 1) return erfcSmall(x);
  return erfcLarge(x);
}

/* ── The fifth wave: two conversions ─────────────────────────────────────── */

/** 180/π and π/180. */
const DEGREES_PER_RADIAN = 57.29577951308232;
const RADIANS_PER_DEGREE = 0.017453292519943295;

/**
 * `degrees(x)` and `radians(x)` — one multiplication each, and exact in the
 * sense that matters: there is a single rounding, so all five agree trivially.
 *
 * They exist because every circular function here takes radians and says so.
 * A config holding an angle in degrees needs somewhere to put the conversion,
 * and a named function is better than the constant 57.29577951308232 appearing
 * in it by hand.
 */
export function degrees(x: number): number {
  return x * DEGREES_PER_RADIAN;
}

export function radians(x: number): number {
  return x * RADIANS_PER_DEGREE;
}
