/**
 * Anomaly injection — `anomaly="p"` on a numeric `<gen>`.
 *
 * `p` of the values become OUTLIERS: multiplied by `anomaly_factor` (default 10), so they land far
 * outside the normal range. The share is exact and dealt from a deck of the column's own, on every
 * engine (`sequence/modifiers.ts`). Useful for stress-testing pipelines and detectors against
 * spikes; `anomaly_flag=` names the column that says which rows they are.
 */

import { multiplyText } from '../sequence/accumulate.js';
import { plainNumber } from '../lib/plain-number.js';

export interface AnomalySpec {
  /** The share of the values that become outliers, in [0, 1]. */
  readonly p: number;
  /** Multiplier applied to a value that is selected as an outlier. */
  readonly factor: number;
}

const DEFAULT_FACTOR = 10;

/** Parse `anomaly` / `anomaly_factor`; `undefined` when no `anomaly` is set. Throws on bad input. */
export function parseAnomaly(attrs: Record<string, string | undefined>): AnomalySpec | undefined {
  const raw = attrs['anomaly'];
  if (raw === undefined || raw.trim() === '') return undefined;
  const p = plainNumber(raw);
  if (!Number.isFinite(p) || p < 0 || p > 1) {
    throw new Error(`anomaly: probability "${raw}" must be a number in [0, 1]`);
  }
  const factorRaw = attrs['anomaly_factor'];
  const factor =
    factorRaw === undefined || factorRaw.trim() === '' ? DEFAULT_FACTOR : plainNumber(factorRaw);
  if (!Number.isFinite(factor)) {
    throw new Error(`anomaly: anomaly_factor "${factorRaw ?? ''}" must be a number`);
  }
  return { p, factor };
}

/**
 * The outlier `text` becomes at `factor`, or undefined when the spike leaves it as it was: not a
 * plain decimal, or a product that prints the same — `0 × 10` is `0`, and a factor of 1 moves
 * nothing at all. `anomaly_flag` is true exactly where this answers, because the flag is the
 * ground truth a detector is graded on, and a row whose printed value did not move is not an
 * outlier however it was selected. The flag used to record the selection, so `0` sat beside
 * `true` and `anomaly_factor="1"` flagged every selected row of a column nothing had touched.
 */
export function spikeOf(text: string, factor: number): string | undefined {
  if (spikeable(text) === undefined) return undefined;
  const outlier = keepShape(text, factor);
  return outlier === text ? undefined : outlier;
}

/** A plain decimal: an optional minus, digits, an optional fraction. */
const PLAIN_DECIMAL = /^-?\d+(?:\.\d+)?$/;

/**
 * The number an anomaly may spike this text as, or undefined when it is not one.
 *
 * Only a plain decimal counts, because that is the shape `keepShape` knows how to keep. Each
 * host's own number parser says yes to a different set, and every extra yes was a wrong answer:
 * JavaScript's `Number` read an empty cell as 0 (a flagged outlier where the column had nothing),
 * read `0x10` as hexadecimal and padded its spike to `0160`, and dropped the sign of `+7` and
 * the exponent of `1e3`; Python's `float` reads `1_000`, Java's `parseDouble` reads `1d`. One
 * pattern, spelled the same in all five, is the only answer they can share.
 */
export function spikeable(text: string): number | undefined {
  return PLAIN_DECIMAL.test(text) ? Number(text) : undefined;
}

/**
 * The spike keeps the SHAPE of the value it replaced.
 *
 * Multiplying and re-stringifying threw away everything the column had already
 * been rendered with — the zero padding `length=` asked for, and the decimal
 * places `decimals=` asked for — so the outlier rows were the only ones in the
 * file with a different shape:
 *
 *     length="5"    00014 00046 00053 …  and then  117
 *     decimals="2"  85.66 40.97 11.52 …  and then  6.445
 *
 * That is worse than it looks. A column of fixed-width identifiers stops being
 * fixed width on exactly the rows a test is about to exercise, and a column
 * declared with `decimals` is typed a float in Parquet — a spike with a third
 * place is a value the declared type never promised. An outlier is meant to be
 * far from the others in VALUE, not in format.
 *
 * So: the same number of decimal places, and at least the same digit width. The
 * padding only ever adds, so a spike that genuinely outgrew the width keeps its
 * extra digits — which is the whole point of one.
 */
export function keepShape(original: string, factor: number): string {
  const dot = original.indexOf('.');
  const places = dot < 0 ? 0 : original.length - dot - 1;

  // Multiplied digit by digit, and rounded once, a half away from zero. A double holds fifteen
  // digits, so an account number of twenty-five came back as `1.69…e+25`.
  const text = multiplyText(original, String(factor), places);

  // Only a value that was ZERO-PADDED has a width to preserve. `12.89` is five
  // characters wide because the number is, not because the column asked for
  // five, and padding its spike to five would invent an `06.45`.
  const bare = original.startsWith('-') ? original.slice(1) : original;
  const wholePart = dot < 0 ? bare : bare.slice(0, bare.indexOf('.'));
  if (!wholePart.startsWith('0') || wholePart.length < 2) return text;

  const negative = text.startsWith('-');
  const body = negative ? text.slice(1) : text;
  const cut = body.indexOf('.');
  const whole = cut < 0 ? body : body.slice(0, cut);
  const rest = cut < 0 ? '' : body.slice(cut);
  return (negative ? '-' : '') + whole.padStart(wholePart.length, '0') + rest;
}
