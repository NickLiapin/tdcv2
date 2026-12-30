/**
 * A file read as a QUANTILE FUNCTION rather than as a bag of values.
 *
 * `<gen type="file" src="amounts.txt" read="quantile"/>` — the file is one
 * measurement per line, the engine sorts it once, and a row lands anywhere on
 * that sorted ruler, interpolating between two neighbours when it falls between
 * them.
 *
 * ### Why this exists beside `weight=`
 *
 * `weight=` reproduces declared shares EXACTLY (measured: 2.30/24.40/50.00 against
 * 2.3/24.4/50 requested), and for a countable quantity — a city, a status, a
 * number of orders — it is the final answer. But it can only ever emit values
 * that were written in the file. Ask for a million rows from a thousand-line
 * sample and you get a thousand distinct values with nothing between them: a
 * comb. For a MEASURED quantity — money, weight, a response time — that comb is
 * a structure the real data never had, and a model trained on it learns the
 * structure.
 *
 * Reading the same sample as a quantile function fixes it, and costs nothing
 * else: the values between observations appear on their own, the resolution
 * follows the mass rather than the range (a six-order-of-magnitude tail costs no
 * more points than a narrow hump), and a value repeated in the sample becomes a
 * flat shelf of exactly its own share — so atoms survive alongside the
 * continuum.
 *
 * ### Why it fits the engine
 *
 * One uniform per row, and the answer depends on that row alone. So it streams,
 * it parallelises, and it needs no totals up front — unlike `weight=`, which is
 * in-memory precisely because an exact quota has to see the whole file first.
 *
 * ### The precision question, decided by the source
 *
 * Interpolating between 31 and 40 gives 35.4, which is right for money and wrong
 * for a count of orders. Rather than guess, the answer is printed with the same
 * number of decimal places as the SOURCE: a whole-number sample gives whole
 * numbers, a sample written to the cent gives cents. `decimals=` overrides it.
 */

import { plainNumber } from '../lib/plain-number.js';
import { evenDeal, evenSlotAt } from '../distribution/even-deal.js';
import { permuteKey } from '../prng/permute.js';
import { seekableFloat } from '../prng/seekable.js';
import { toFixedText } from '../lib/fixed.js';

/** A source read as a quantile function: sorted values, and how they were written. */
export interface QuantileSource {
  /** The sample, ascending. Duplicates are kept — they are what makes an atom. */
  readonly sorted: readonly number[];
  /** The most decimal places any line used, so the answer is written like the source. */
  readonly decimals: number;
}

export class QuantileError extends Error {
  public override readonly name = 'QuantileError';
}

/**
 * Parse and sort the file's values.
 *
 * A line that is not a number is refused rather than skipped: dropping it would
 * change the very shape the file was chosen for, and silently. The message names
 * the line, because in a file of ten thousand numbers "one of them is not a
 * number" is not an answer anyone can act on.
 */
export function quantileSource(values: readonly string[], src: string): QuantileSource {
  if (values.length === 0) {
    throw new QuantileError(`file generator: read="quantile" needs values, and "${src}" has none`);
  }
  const numbers: number[] = [];
  let decimals = 0;
  for (const [i, raw] of values.entries()) {
    const text = raw.trim();
    const value = plainNumber(text);
    if (!Number.isFinite(value)) {
      throw new QuantileError(
        `file generator: read="quantile" reads the file as measurements, and line ` +
          `${String(i + 1)} of "${src}" is "${raw}", which is not a number. Every value has to ` +
          'be one, because the sorted sample IS the distribution.',
      );
    }
    numbers.push(value);
    decimals = Math.max(decimals, decimalsOf(text));
  }
  numbers.sort((a, b) => a - b);
  return { sorted: numbers, decimals };
}

/** As many places as `toFixed` writes. */
const MOST_DECIMALS = 100;

/**
 * How many digits stand after the point once the number is written out: `12.50` is two, `12` is
 * none, and `1.5e-3` is four, because it is `0.0015`.
 */
function decimalsOf(text: string): number {
  const [digits = '', exponent = '0'] = text.split(/[eE]/);
  const dot = digits.indexOf('.');
  const written = dot < 0 ? 0 : digits.length - dot - 1;
  return Math.min(MOST_DECIMALS, Math.max(0, written - Number(exponent)));
}

/**
 * The value at probability `u`, interpolating between neighbours.
 *
 * Each observation sits at `(i + 0.5) / n` — the MIDDLE of the slice of
 * probability it owns — rather than at `i / (n - 1)`, which is where the ends
 * of the sample would be. That is not a detail of taste; the end convention
 * gives the smallest and largest observations exactly HALF the weight they
 * should have, because there is nothing on the far side of them to ramp from.
 * Measured before this was fixed, on a file of a hundred distinct values that
 * each owe 1.000%:
 *
 *     first 0.505%   …   middle 1.010%   …   last 0.505%
 *
 * The middle was over by 100/99 for the same reason the edges were short.
 *
 * It also decides what a REPEATED value is worth. An atom of multiplicity `k`
 * holds a plateau `(k-1)/n` wide, and the two ramps leaving it each round their
 * near half onto it — `1/n` more — so the atom gets exactly its `k/n`. Under the
 * end convention it got `(k-1)/(k)` of its share: a value written twice was
 * worth once, in a sample of any size.
 *
 * `u` below `0.5/n` and above `1 - 0.5/n` lands on the smallest and largest
 * observation, which is what returns their full weight.
 */
export function quantileAt(sorted: readonly number[], u: number): number {
  const n = sorted.length;
  if (n === 1) return sorted[0] ?? 0;
  const p = Math.min(n - 1, Math.max(0, u * n - 0.5));
  const lo = Math.floor(p);
  const hi = lo + 1;
  const low = sorted[lo] ?? 0;
  if (hi >= n) return sorted[n - 1] ?? low;
  const high = sorted[hi] ?? low;
  return low + (p - lo) * (high - low);
}

/** The finished cell: the interpolated value, written like the source unless told otherwise. */
export function renderQuantile(value: number, decimals: number): string {
  return toFixedText(value, decimals);
}

/** The equal strata of the exact sweep. */
const STRATA = 100;
const STRATA_DEAL = evenDeal(STRATA);

/**
 * The EXACT sweep: rows are spread evenly over the ruler rather than thrown at it.
 *
 * The ruler is cut into a hundred strata of equal probability, and the strata are
 * a deck (see `deck.ts`): every window of a hundred rows takes each stratum once,
 * in a fresh keyed order, and row `idx` reads the stratum `s` it was dealt. Inside
 * the stratum the row lands at a jitter `U` drawn from its own stream, so the point
 * is `(s + U) / 100` — without the jitter a column would only ever hold a hundred
 * distinct values.
 *
 * Nothing here reads the run's length: row `idx` reads the same point in a run of
 * a hundred rows and in a run of ten million, and every full hundred covers the
 * distribution once over, one row per percentile band. Every ten rows hold one row
 * of each tenth of it, so a short file already has its shape. What used to be an
 * exact sweep over the whole run (`(slot + 0.5) / count`) moved every row whenever
 * the run grew.
 *
 * `idx` is the row's population index — inside a `parent=` filter, its rank in the
 * parent's deck — which both engines hand in alike.
 */
export function exactQuantileAt(
  source: QuantileSource,
  decimals: number,
  seed: string,
  streamId: string,
  idx: number,
): string {
  const stratum = evenSlotAt(idx, STRATA_DEAL, permuteKey(seed, streamId));
  const u = (stratum + seekableFloat(seed, `${streamId}#qj`, idx)) / STRATA;
  return renderQuantile(quantileAt(source.sorted, u), decimals);
}
