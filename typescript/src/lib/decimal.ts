/**
 * Arithmetic on the numbers as they are written: 0.1 + 0.2 is 0.3.
 *
 * A double holds 0.1 as the nearest sum of powers of two, and an operation on two such stand-ins
 * answers about them: 0.1 + 0.2 came out 0.30000000000000004, 747 * 0.075 rounded to cents came
 * out a cent short, and 100 * 1.1 was greater than 110. Every number in a config and in a column is
 * written in tens, though, and a double still knows which one it stands for while that has no more
 * than fifteen digits. So each operator works on the written numbers, as whole numbers of some
 * 1/10ⁿ, and answers with the double nearest to the exact result.
 *
 * A number with more digits than that (1/3, sqrt(2)) stands for itself, and the operation on it is
 * the double's own.
 */

import * as TdcMath from '../math/tdc-math.js';

/** `units` / 10^`scale`, the sign on the units; fewer than sixteen digits. */
export interface Decimal {
  readonly units: number;
  readonly scale: number;
}

/** The widest run of digits a double always gives back, as the first number past it. */
const PAST_FIFTEEN_DIGITS = 1e15;

/** The powers of ten a double holds exactly: a whole number over one of them is rounded once. */
const TENS = Array.from({ length: 23 }, (_, n) => Number(`1e${String(n)}`));
const WIDEST_SCALE = TENS.length - 1;

export const ten = (n: number): number => TENS[n] ?? Number.NaN;

/** The written number `x` stands for, or undefined when it takes more than fifteen digits. */
export function decimalOf(x: number): Decimal | undefined {
  const size = Math.abs(x);
  // Written this way round, NaN leaves here too.
  if (!(size < PAST_FIFTEEN_DIGITS)) return undefined;
  const at = (scale: number): number | undefined => {
    const units = Math.floor(size * ten(scale) + 0.5);
    return units / ten(scale) === size ? units : undefined;
  };
  // At the widest scale that fifteen digits reach, every number of no more digits shows itself:
  // most of those that are drawn or computed have more, and are told by this one look.
  let widest = size < 1 ? WIDEST_SCALE : 14;
  while (size * ten(widest) >= PAST_FIFTEEN_DIGITS) widest--;
  if (at(widest) === undefined) return undefined;
  for (let scale = 0; scale <= widest; scale++) {
    const units = at(scale);
    if (units !== undefined) return { units: x < 0 ? -units : units, scale };
  }
  return undefined;
}

const isExact = (n: number): boolean => Number.isSafeInteger(n);

/** The double nearest to `units` / 10^`scale`. */
function nearest(units: bigint, scale: number): number {
  return Number(`${String(units)}e${String(-scale)}`);
}

function over(units: number, scale: number): number {
  if (units === 0) return 0; // and never the zero with a minus
  return scale <= WIDEST_SCALE ? units / ten(scale) : nearest(BigInt(units), scale);
}

const wide = (d: Decimal, scale: number): bigint =>
  BigInt(d.units) * 10n ** BigInt(scale - d.scale);

/** Both numbers in units of the smaller of their last places, added up by one of the two sums. */
function inOneScale(
  a: Decimal,
  b: Decimal,
  small: (x: number, y: number) => number,
  large: (x: bigint, y: bigint) => bigint,
): number {
  const scale = Math.max(a.scale, b.scale);
  const x = a.units * ten(scale - a.scale);
  const y = b.units * ten(scale - b.scale);
  const result = small(x, y);
  if (isExact(x) && isExact(y) && isExact(result)) return over(result, scale);
  return nearest(large(wide(a, scale), wide(b, scale)), scale);
}

export function plus(a: number, b: number): number {
  const x = decimalOf(a);
  const y = x && decimalOf(b);
  if (!x || !y) return a + b;
  return inOneScale(
    x,
    y,
    (m, n) => m + n,
    (m, n) => m + n,
  );
}

export function minus(a: number, b: number): number {
  return plus(a, -b);
}

export function times(a: number, b: number): number {
  const x = decimalOf(a);
  const y = x && decimalOf(b);
  if (!x || !y) return a * b;
  const units = x.units * y.units;
  const scale = x.scale + y.scale;
  return isExact(units) ? over(units, scale) : nearest(BigInt(x.units) * BigInt(y.units), scale);
}

/** Digits enough for the quotient of two fifteen-digit numbers to fall on its side of any half. */
const QUOTIENT_DIGITS = 72;

export function dividedBy(a: number, b: number): number {
  const x = decimalOf(a);
  const y = x && decimalOf(b);
  if (!x || !y || y.units === 0) return a / b;
  const top = x.units * ten(Math.max(0, y.scale - x.scale));
  const bottom = y.units * ten(Math.max(0, x.scale - y.scale));
  if (isExact(top) && isExact(bottom)) return top === 0 ? 0 : top / bottom;
  const shifted = BigInt(x.units) * 10n ** BigInt(QUOTIENT_DIGITS);
  const by = BigInt(y.units);
  // What is left over is told by one digit more: it only has to be there.
  const rest = shifted % by === 0n ? 0n : shifted < 0n === by < 0n ? 1n : -1n;
  return nearest((shifted / by) * 10n + rest, QUOTIENT_DIGITS + 1 + x.scale - y.scale);
}

/** The Euclidean remainder, in `[0, |b|)`. `b` is not zero. */
export function remainder(a: number, b: number): number {
  const x = decimalOf(a);
  const y = x && decimalOf(b);
  if (!x || !y) {
    const size = Math.abs(b);
    const r = a % size;
    return r < 0 ? r + size : r;
  }
  return inOneScale(
    x,
    y,
    (m, n) => (m % n < 0 ? (m % n) + Math.abs(n) : m % n),
    (m, n) => (m % n < 0n ? (m % n) + (n < 0n ? -n : n) : m % n),
  );
}

/** `base` multiplied out, or undefined once the product takes more digits than a double gives back. */
function multipliedOut(base: number, factors: number): number | undefined {
  const x = decimalOf(base);
  if (!x || x.units === 0 || x.scale * factors > WIDEST_SCALE) return undefined;
  // One and minus one never grow, and only their sign is a question.
  const count = Math.abs(x.units) === 1 ? 2 - (factors % 2) : factors;
  let units = 1;
  for (let n = 0; n < count; n++) {
    units *= x.units;
    if (Math.abs(units) >= PAST_FIFTEEN_DIGITS) return undefined;
  }
  return over(units, x.scale * factors);
}

/** A power with a whole exponent is a product, and as exact as one: 1.05² is 1.1025. */
export function power(base: number, exponent: number): number {
  const whole =
    Number.isInteger(exponent) && exponent !== 0
      ? multipliedOut(base, Math.abs(exponent))
      : undefined;
  if (whole === undefined) return TdcMath.pow(base, exponent);
  return exponent < 0 ? dividedBy(1, whole) : whole;
}

export function total(values: readonly number[]): number {
  return values.reduce(plus, 0);
}

export function average(values: readonly number[]): number {
  return dividedBy(total(values), values.length);
}

/** The POPULATION standard deviation: divided by n. */
export function standardDeviation(values: readonly number[]): number {
  const middle = average(values);
  const squares = values.map((v) => {
    const off = minus(v, middle);
    return times(off, off);
  });
  return TdcMath.sqrt(average(squares));
}
