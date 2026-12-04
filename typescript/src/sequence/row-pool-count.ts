/**
 * `count=` of a per-row pool — how many members ONE row's table holds.
 *
 * Kept apart from the build so the validator and the engine read the attribute with the same
 * function: three spellings, and anything else is not a count.
 *
 *     count="3"      every row three members
 *     count="1..4"   each row draws its own size, both ends included
 *     count="Size"   the whole number the row holds in its column Size
 *
 * Zero is a size like any other — an order with no lines, a customer with no address — so a
 * per-row pool, unlike a run-wide one, may be empty.
 */

/** The most members one row's pool may hold. Only that row's table is in memory at a time. */
export const ROW_POOL_MAX_MEMBERS = 10_000;

export type RowPoolCount =
  | { readonly kind: 'fixed'; readonly n: number }
  | { readonly kind: 'range'; readonly lo: number; readonly hi: number }
  | { readonly kind: 'column'; readonly column: string };

const WHOLE = /^[0-9]+$/;
const RANGE = /^([0-9]+)\.\.([0-9]+)$/;
const NAME = /^[A-Za-z_][A-Za-z0-9_]*$/;

/**
 * Read `count=` as one of the three spellings, or `undefined` when it is none of them — a
 * fraction, a range that counts down, a size past {@link ROW_POOL_MAX_MEMBERS}, or anything that
 * is not a number and not a name. Whether a name is a column declared above is the validator's
 * question, not this one's.
 */
export function parseRowPoolCount(raw: string | undefined): RowPoolCount | undefined {
  const text = (raw ?? '').trim();
  if (WHOLE.test(text)) {
    const n = Number(text);
    return n <= ROW_POOL_MAX_MEMBERS ? { kind: 'fixed', n } : undefined;
  }
  const range = RANGE.exec(text);
  if (range) {
    const lo = Number(range[1]);
    const hi = Number(range[2]);
    return lo <= hi && hi <= ROW_POOL_MAX_MEMBERS ? { kind: 'range', lo, hi } : undefined;
  }
  return NAME.test(text) ? { kind: 'column', column: text } : undefined;
}

/**
 * True when a `<pool>` says how long its table lasts — `per=` (a row, or a column's value) or
 * `renew=` (until the next row where a condition holds). Without either it is built once.
 */
export function declaresLifetime(attrs: Readonly<Record<string, string>>): boolean {
  return attrs['per'] !== undefined || attrs['renew'] !== undefined;
}
