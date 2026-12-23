/**
 * Convenience utilities layered on top of a raw PRNG function.
 *
 * Kept separate from `prng.ts` so that the core generator stays
 * auditable and minimal; these helpers operate purely via a supplied
 * `() => number` and have no state of their own.
 */

/**
 * Integer in `[min, max)` (half-open), uniform over the integer range
 * assuming the underlying prng is uniform over `[0, 1)`.
 *
 * `min` and `max` MUST satisfy `min < max`. No bounds check is
 * performed; callers provide validated inputs.
 */
export function randomInt(prng: () => number, min: number, max: number): number {
  return Math.floor(prng() * (max - min) + min);
}

/** How many values one draw can take: it is `k / 2^32`. */
export const ONE_DRAW = 2 ** 32;

/** How many draws name every offset below `size`: one for each 32 bits it takes to write them. */
export function drawsNeeded(size: bigint): number {
  let draws = 1;
  for (let rest = (size - 1n) >> 32n; rest > 0n; rest >>= 32n) draws++;
  return draws;
}

/**
 * The offset below `size` that several draws name together, each given as its `k`. They are read
 * as one integer and the first is the high end: it says about where in the range, the rest say
 * exactly.
 */
export function offsetOf(size: bigint, draws: readonly number[]): bigint {
  const k = draws.reduce((high, draw) => (high << 32n) | BigInt(draw), 0n);
  return (k * size) >> BigInt(32 * draws.length);
}

/**
 * An offset in `[0, size)`, every one of them possible however large the size.
 *
 * One draw while it can name them all, and one more for every further 32 bits. A single draw over
 * more than 2^32 numbers reached 2^32 of them and no more, evenly spaced: a number from
 * `1..9223372036854775807` was even on every row.
 *
 * The caller's generator belongs to one value — it is keyed by the column and the row — so the
 * extra draw moves nothing else.
 */
export function drawOffset(size: bigint, prng: () => number): bigint {
  if (size <= ONE_DRAW) return BigInt(Math.floor(prng() * Number(size)));
  const draws = Array.from({ length: drawsNeeded(size) }, () => Math.floor(prng() * ONE_DRAW));
  return offsetOf(size, draws);
}

/** The same for a size a double holds exactly: a stretch of time, a number of steps. */
export function drawIndex(size: number, prng: () => number): number {
  return size <= ONE_DRAW ? Math.floor(prng() * size) : Number(drawOffset(BigInt(size), prng));
}

/**
 * Pick a uniformly random element from a non-empty array.
 *
 * The array MUST be non-empty; no bounds check is performed.
 */
export function randomPick<T>(prng: () => number, arr: readonly T[]): T {
  const index = Math.floor(prng() * arr.length);
  // Non-null assertion is safe: we just derived a valid in-bounds index.
  // eslint-disable-next-line @typescript-eslint/no-non-null-assertion
  return arr[index]!;
}

/**
 * Fisher-Yates shuffle, returning a new array. Does not mutate the
 * input. The order is deterministic given the prng state.
 *
 * This is the exact shuffle used by the 2022-2024 prototype — iterate
 * from the end, swap with a random earlier (or equal) index. Any port
 * must mirror the iteration direction and swap discipline to produce
 * bit-identical results from the same seed + input.
 */
export function shuffle<T>(prng: () => number, arr: readonly T[]): T[] {
  const out = [...arr];
  for (let i = out.length - 1; i > 0; i--) {
    const j = Math.floor(prng() * (i + 1));
    // eslint-disable-next-line @typescript-eslint/no-non-null-assertion
    [out[i], out[j]] = [out[j]!, out[i]!];
  }
  return out;
}
