/**
 * Range reduction for the circular functions: how many quarter turns an angle
 * holds, and what is left over.
 *
 * ── Why this file exists ─────────────────────────────────────────────────────
 * `sin(x)` for a large x is decided entirely by the remainder of x / (π/2), and
 * the remainder is only as good as the π it was taken with. Three pieces of π/2
 * subtracted in plain doubles were enough up to a few thousand: `sin(1e9)` came
 * back right to seven digits, `sin(1e15)` to one, and past 1e30 the answer was
 * not between −1 and 1 at all. The same shortage shows at a small argument next
 * to a zero, where the remainder is tiny and the missing digits are all of it.
 *
 * So the argument decides how much of π is needed:
 *
 *   up to about 1.6 million   three 33-bit pieces of π/2 and a tail. A piece times
 *                             the quadrant count is exact, so nothing is lost
 *   above that                the argument, a whole number times a power of two,
 *                             is multiplied by 2/π itself, written out to 1,248
 *                             bits — in 24-bit digits, whose products and sums fit
 *                             a double exactly
 */

import { ddMul, PIO2_DD, twoSum } from './double-double.js';

const PIO2 = 1.5707963267948966;
const PIO4 = 0.7853981633974483;

/** π/2 = P1 + P2 + P3 + TAIL; the first three carry 33 bits each. */
const PIO2_1 = 1.5707963267341256;
const PIO2_2 = 6.077100506303966e-11;
const PIO2_3 = 2.0222662487111665e-21;
const PIO2_TAIL = 8.4784276603689e-32;

/** Up to 2²⁰ quarter turns, a 33-bit piece times the count is exact. */
const EXACT_PIECES_BELOW = 1647099;

/** 2/π in base 2²⁴, the first digit being the one right after the point. */
const TWO_OVER_PI = [
  10680707, 7228996, 1387004, 2578385, 16069853, 12639074, 9804092, 4427841, 16666979, 11263675,
  12935607, 2387514, 4345298, 14681673, 3074569, 13734428, 16653803, 1880361, 10960616, 8533493,
  3062596, 8710556, 7349940, 6258241, 3772886, 3769171, 3798172, 8675211, 12450088, 3874808,
  9961438, 366607, 15675153, 9132554, 7151469, 3571407, 2607881, 12013382, 4155038, 6285869,
  7677882, 13102053, 15825725, 473591, 9065106, 15363067, 6271263, 9264392, 5636912, 4652155,
  7056368, 13614112,
];

const DIGIT = 16777216; // 2²⁴
const HALF_DIGIT = 8388608;
/** Digits kept after the point: 168 bits, of which a double can cancel 62. */
const FRACTION_DIGITS = 7;

export interface QuarterTurns {
  /** Whole quarter turns, modulo four. */
  readonly quadrant: number;
  /** What is left, in [−π/4, π/4]. */
  readonly remainder: number;
}

/** Split a finite angle into quarter turns and a remainder. */
export function reduceByQuarterTurn(x: number): QuarterTurns {
  const a = Math.abs(x);
  if (a <= PIO4) return { quadrant: 0, remainder: x };
  const turned = a < EXACT_PIECES_BELOW ? byPieces(a) : byDigits(a);
  if (x > 0) return turned;
  return { quadrant: (4 - turned.quadrant) % 4, remainder: -turned.remainder };
}

function byPieces(a: number): QuarterTurns {
  const k = Math.trunc(a / PIO2 + 0.5);
  const [r1, e1] = twoSum(a - k * PIO2_1, -(k * PIO2_2));
  const [r2, e2] = twoSum(r1, -(k * PIO2_3));
  return { quadrant: k % 4, remainder: r2 + (e2 + (e1 - k * PIO2_TAIL)) };
}

function byDigits(a: number): QuarterTurns {
  // a = whole · 2^exponent, with 53 bits in `whole`.
  let whole = a;
  let exponent = 0;
  while (whole >= 9007199254740992) {
    whole /= 2;
    exponent += 1;
  }
  while (whole < 4503599627370496) {
    whole *= 2;
    exponent -= 1;
  }
  // Line the point up with a digit boundary: 2^exponent = 2^shift · 2^(24·places).
  const places = Math.floor(exponent / 24);
  const shift = exponent - 24 * places;
  const digits = [0, 0, 0, 0];
  let rest = whole;
  let carry = 0;
  let scale = 1;
  for (let i = 0; i < shift; i += 1) scale *= 2;
  for (let l = 0; l < 4; l += 1) {
    const high = Math.floor(rest / DIGIT);
    const product = (rest - high * DIGIT) * scale + carry;
    carry = Math.floor(product / DIGIT);
    digits[l] = product - carry * DIGIT;
    rest = high;
  }

  // Column p holds the digits worth 2^(−24p). Column 0 is the whole turns, and
  // everything above it is a multiple of 2²⁴ quarter turns — of no interest.
  const columns = new Array<number>(FRACTION_DIGITS + 1).fill(0);
  for (let p = 0; p <= FRACTION_DIGITS; p += 1) {
    let sum = 0;
    for (let l = 0; l < 4; l += 1) {
      const at = p + places + l - 1;
      if (at >= 0) sum += (digits[l] ?? 0) * (TWO_OVER_PI[at] ?? 0);
    }
    columns[p] = sum;
  }
  for (let p = FRACTION_DIGITS; p >= 1; p -= 1) {
    const over = Math.floor((columns[p] ?? 0) / DIGIT);
    columns[p] = (columns[p] ?? 0) - over * DIGIT;
    columns[p - 1] = (columns[p - 1] ?? 0) + over;
  }

  let quadrant = (columns[0] ?? 0) % 4;
  // More than half a turn left over is less than half a turn short of the next.
  const short = (columns[1] ?? 0) >= HALF_DIGIT;
  if (short) {
    quadrant = (quadrant + 1) % 4;
    for (let p = 1; p <= FRACTION_DIGITS; p += 1) columns[p] = DIGIT - 1 - (columns[p] ?? 0);
  }
  const pair = (p: number): number => (columns[p] ?? 0) + (columns[p + 1] ?? 0) / DIGIT;
  const [h, l] = twoSum(pair(1) / DIGIT, pair(3) / DIGIT / DIGIT / DIGIT);
  const low = pair(5) / DIGIT / DIGIT / DIGIT / DIGIT / DIGIT;
  const remainder = ddMul(twoSum(h, l + low), PIO2_DD)[0];
  return { quadrant, remainder: short ? -remainder : remainder };
}
