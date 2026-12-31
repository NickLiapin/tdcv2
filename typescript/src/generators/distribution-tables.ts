/**
 * The cumulative tables `poisson` and `zipf` are drawn through, kept between values.
 *
 * A table depends on the parameters alone, and one over ten thousand ranks takes milliseconds to
 * work out. An engine that makes a row at a time reads the parameters again for every row, so
 * without this it built the whole table for each value.
 */

/** How many tables are kept: a parameter that reads a column asks for a new one on many rows. */
const MOST_TABLES = 64;

/** How many numbers the kept tables may hold together; the largest table alone fits. */
const MOST_NUMBERS = 1 << 24;

/** Oldest first, which is the order a `Map` keeps. */
const kept = new Map<string, readonly number[]>();

/** The table of this distribution and these parameters, worked out the first time it is asked for. */
export function tableOf(
  name: string,
  params: readonly number[],
  build: () => readonly number[],
): readonly number[] {
  const key = `${name} ${params.join(' ')}`;
  const known = kept.get(key);
  if (known !== undefined) return known;
  const table = build();
  kept.set(key, table);
  let numbers = 0;
  for (const each of kept.values()) numbers += each.length;
  for (const [oldest, each] of kept) {
    if (kept.size <= MOST_TABLES && numbers <= MOST_NUMBERS) break;
    kept.delete(oldest);
    numbers -= each.length;
  }
  return table;
}
