/**
 * Noise that remembers — a first-order autoregression any row of which can be
 * computed on its own.
 *
 * ── The contract ─────────────────────────────────────────────────────────────
 * `noise_correlation="ρ"` promises that a row and the row h later correlate at
 * exactly ρ^h, for every h and every ρ in (−1, 1), and that each row has the
 * spread `noise=` names. The textbook way to make such a series is a recurrence,
 * `e(t) = ρ·e(t−1) + √(1−ρ²)·z(t)`, and a seekable engine cannot run one: row
 * 900,000 would have to replay 900,000 rows. Cutting its memory off after 64 rows
 * is not a way out — at ρ = 0.999 the weight of the 64th row back is still 0.94,
 * and rows 32 apart came out correlated at 0.50 instead of 0.97.
 *
 * ── How it is kept ───────────────────────────────────────────────────────────
 * The process is Markov: given the values at two rows, everything between them is
 * independent of everything outside. So it can be built from the ends inwards.
 *
 *   The rows are cut into blocks of B, a power of two so large that ρ^B is below
 *   the last bit of a double. Rows a whole block apart are independent as far as
 *   any double can tell, so each block boundary simply takes its own draw.
 *
 *   Inside a block, the row halfway between two known ones is
 *
 *       e(mid) = a·(e(left) + e(right)) + s·z(mid)
 *       a = r/(1 + r²),   s = √((1 − r²)/(1 + r²)),   r = ρ^(half the distance)
 *
 *   which is the exact distribution of the middle given the ends. Halving again
 *   and again reaches any row in log₂B steps — 16 for ρ = 0.999.
 *
 * Every row still spends its own one draw, keyed by its own number, so a value
 * depends on the seed, the column, the row and ρ, and on nothing else: not on
 * `count`, not on where the walk started, not on the engine.
 */

/** ρ^B below this is nothing: half the last bit of 1. */
const NO_CORRELATION = 1.1102230246251565e-16;

/**
 * The deepest halving, a block of 2⁴⁰ rows.
 *
 * Reached only by a ρ within 3·10⁻¹¹ of ±1, which is still correlated with itself a
 * trillion rows later. Such a run is one block long, so the far end is drawn
 * GIVEN the near one, and the promise holds there as well.
 */
const DEEPEST = 40;

/** What halving a stretch of `2·half` rows takes. */
interface Halving {
  readonly half: number;
  readonly pull: number;
  readonly spread: number;
}

/**
 * The correlated noise of one column, `row → e(row)`.
 *
 * `draw(row)` is the row's own standard normal. The last path down the block is
 * kept, so walking forward costs one draw a row however strong the correlation;
 * a jump costs log₂B of them and cannot give a different number.
 */
export function correlatedNoise(
  rho: number,
  draw: (row: number) => number,
): (row: number) => number {
  // r = ρ^h and 1 − r² for h = 1, 2, 4, …, by squaring. The second is carried
  // on its own: next to ρ = 1 the subtraction would have no digits left to give.
  const steps: Halving[] = [];
  let r = rho;
  let gap = 1 - Math.abs(rho);
  let block = 1;
  while (Math.abs(r) > NO_CORRELATION && steps.length < DEEPEST) {
    const squared = r * r;
    const gapSquared = gap * (2 - gap);
    steps.push({
      half: block,
      pull: r / (1 + squared),
      spread: Math.sqrt(gapSquared / (1 + squared)),
    });
    r = squared;
    gap = gapSquared;
    block *= 2;
  }
  steps.reverse();
  if (steps.length === 0) return draw;
  // The ends of a block are independent, unless ρ is too close to 1 for one.
  const endsPull = Math.abs(r) > NO_CORRELATION ? r : 0;
  const endsSpread = Math.sqrt(gap * (2 - gap));

  let start = -1;
  let first = 0;
  let last = 0;
  const pathRow = new Array<number>(steps.length).fill(-1);
  const pathValue = new Array<number>(steps.length).fill(0);

  return (row) => {
    const at = row - (row % block);
    if (at !== start) {
      first = start >= 0 && at === start + block ? last : draw(at);
      const far = draw(at + block);
      last = endsPull === 0 ? far : endsPull * first + endsSpread * far;
      start = at;
    }
    if (row === at) return first;
    let left = first;
    let right = last;
    let leftRow = at;
    for (let level = 0; level < steps.length; level += 1) {
      const step = steps[level];
      if (step === undefined) break;
      const middle = leftRow + step.half;
      if (pathRow[level] !== middle) {
        pathValue[level] = step.pull * (left + right) + step.spread * draw(middle);
        pathRow[level] = middle;
      }
      const value = pathValue[level] ?? 0;
      if (row === middle) return value;
      if (row < middle) {
        right = value;
      } else {
        left = value;
        leftRow = middle;
      }
    }
    return left;
  };
}

/**
 * The same process where there is no row to key by — a generator called through
 * the library on a shared stream of random numbers. Values are only ever asked for
 * in order there, so the textbook recurrence serves.
 */
export function correlatedWalk(rho: number, draw: () => number): () => number {
  const spread = Math.sqrt((1 - rho) * (1 + rho));
  let before: number | undefined;
  return () => {
    const z = draw();
    before = before === undefined ? z : rho * before + spread * z;
    return before;
  };
}
