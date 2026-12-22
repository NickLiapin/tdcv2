/**
 * The whole numbers TDC computes with exactly: signed 64-bit, the widest integer all five
 * implementations hold natively. One pair of bounds, so an expression, a counter, a range and
 * `compact` cannot disagree about where the domain ends.
 */

export const INT64_MIN = -9223372036854775808n;
export const INT64_MAX = 9223372036854775807n;

export function isInt64(v: bigint): boolean {
  return v >= INT64_MIN && v <= INT64_MAX;
}
