/**
 * `<gen type="stat">` — one number for the WHOLE run, on every row.
 *
 * `accumulate=` totals a list inside one record. `<gen type="running">` totals a
 * column as it goes, so row i knows about rows 1..i. This is the third and last
 * axis: a row that knows something about EVERY row, including the ones after it.
 *
 *     <sequence name="Price"><gen type="number" value="10..200"/></sequence>
 *     <sequence name="Average"><gen type="stat" of="Price" op="mean"/></sequence>
 *     <sequence name="Flag">
 *       <gen if="Price > Average" type="text" value="above average"/>
 *       <gen type="text" value="ordinary"/>
 *     </sequence>
 *
 * "Is this row above average" cannot be asked any other way: the average is not
 * knowable until the last row exists, and a conditional gen is evaluated while
 * the row is being built.
 *
 * ── What it costs, said out loud ──────────────────────────────────────────────
 *
 * A statistic over the whole run is the strongest form of the thing `running`
 * already is: it cannot be answered one row at a time, and unlike `running` it
 * cannot even be answered by the rows SO FAR. So the streaming builder refuses
 * it by name and the router hands the config to the in-memory engine — the same
 * road `running`, `uniq` on a composed value and every other whole-column
 * construct takes.
 *
 * ── Where the arithmetic comes from ───────────────────────────────────────────
 *
 * `sum`, `min` and `max` are the last value of the corresponding RUNNING column,
 * computed by {@link accumulateColumn}. That is not a shortcut — it is how the
 * two features are kept from drifting: the fixed-point scale rule, the treatment
 * of an empty cell and the "min returns the winning element's own spelling" rule
 * are written once and used twice. A column of `19.99`s totals to the same bytes
 * whether it is read row by row or all at once.
 *
 * `mean`, `median` and `stddev` need not end, so without `decimals=` they are
 * computed in floating point over the numeric values — the same three formulas
 * the expression language's list functions use, including the POPULATION
 * standard deviation — and printed in full, because a mean that quietly lost
 * digits is worse than an ugly one. With `decimals=` a mean and a median are
 * divided out in whole numbers and rounded once, like the other three.
 */

import { accumulateColumn, isNumberText, meanText, medianText, roundText } from './accumulate.js';
import * as TdcMath from '../math/tdc-math.js';
import { sequenceValueAt } from './types.js';
import type { Sequence, SequenceSpec } from './types.js';
import { toFixedText } from '../lib/fixed.js';
import { plainWhole } from '../lib/plain-number.js';

/** What a statistic can be. */
export type StatOp = 'sum' | 'mean' | 'median' | 'min' | 'max' | 'count' | 'stddev';

export const STAT_OPS: readonly StatOp[] = [
  'sum',
  'mean',
  'median',
  'min',
  'max',
  'count',
  'stddev',
];

export class StatError extends Error {
  public override readonly name = 'StatError';
}

/** The column a statistic reads, or `''` when the generator did not say. */
export function statOf(spec: SequenceSpec): string {
  return (spec.gen?.attrs['of'] ?? '').trim();
}

/**
 * Read `op=` where an unknown op simply means "none".
 *
 * The engine path uses this one: by the time a value is drawn the validator has
 * already refused a misspelled op, so throwing here would turn a reported
 * problem into a crash.
 */
export function readStatOp(attrs: Record<string, string | undefined>): StatOp | undefined {
  const raw = (attrs['op'] ?? '').trim();
  return STAT_OPS.includes(raw as StatOp) ? (raw as StatOp) : undefined;
}

/** The same, but strict — the validator's copy, which turns a bad op into a diagnostic. */
export function parseStatOp(attrs: Record<string, string | undefined>): StatOp | undefined {
  const raw = (attrs['op'] ?? '').trim();
  if (raw === '') return undefined;
  if (!STAT_OPS.includes(raw as StatOp)) {
    throw new StatError(`op="${raw}" is not one of ${STAT_OPS.join(', ')}`);
  }
  return raw as StatOp;
}

/** `decimals=`, or undefined when the answer is printed at full precision. */
export function statDecimals(attrs: Record<string, string | undefined>): number | undefined {
  const raw = (attrs['decimals'] ?? '').trim();
  if (raw === '') return undefined;
  const n = plainWhole(raw);
  if (!Number.isInteger(n) || n < 0 || n > 10) {
    throw new StatError(`decimals="${raw}" is not a whole number from 0 to 10`);
  }
  return n;
}

/**
 * The statistic itself, as the text that goes in every cell.
 *
 * A cell the parent filter emptied does not take part — the same rule
 * `accumulateColumn` follows, so a filtered column has one meaning across the
 * three features rather than three.
 */
export function statisticOf(
  values: readonly (string | undefined)[],
  op: StatOp,
  decimals: number | undefined,
): string {
  const present = values.filter((v): v is string => v !== undefined && v.trim() !== '');
  if (op === 'count') return String(present.length);
  if (present.length === 0) return '';

  if (op === 'sum' || op === 'min' || op === 'max') {
    // The last value of the running column IS the total over every row, and
    // reusing it is what keeps the exact-decimal arithmetic from drifting. It runs
    // over the PRESENT cells only: a cell `missing=` blanked holds '' rather than
    // nothing, the running column is '' there too, and when that cell was the last
    // one the total came out empty — `sum`, `min` and `max` blank on every row,
    // exit 0, while `count` beside them was right.
    const running = accumulateColumn(present, op, undefined, undefined);
    const last = running[running.length - 1] ?? '';
    return decimals === undefined ? last : roundText(last, decimals);
  }

  if (decimals !== undefined && op === 'mean') return meanText(present, decimals);
  if (decimals !== undefined && op === 'median') return medianText(present, decimals);

  const numbers = present.map((v) => Number(v));
  const answer =
    op === 'mean' ? mean(numbers) : op === 'median' ? median(numbers) : stddev(numbers);
  return decimals === undefined ? String(answer) : fixed(answer, decimals);
}

function mean(values: readonly number[]): number {
  return values.reduce((a, b) => a + b, 0) / values.length;
}

function median(values: readonly number[]): number {
  const sorted = [...values].sort((a, b) => a - b);
  const half = Math.trunc(sorted.length / 2);
  if (sorted.length % 2 === 1) return sorted[half] ?? Number.NaN;
  return ((sorted[half - 1] ?? Number.NaN) + (sorted[half] ?? Number.NaN)) / 2;
}

/** The POPULATION standard deviation — divided by n, matching `stddev()` in an expression. */
function stddev(values: readonly number[]): number {
  const average = mean(values);
  const variance =
    values.reduce((acc, v) => acc + (v - average) * (v - average), 0) / values.length;
  return TdcMath.sqrt(variance);
}

/**
 * `decimals=` applied to a standard deviation, which is a square root and has no exact text.
 *
 * `toFixed` and nothing hand-rolled, deliberately. The first draft multiplied by
 * 10^decimals and floored — which introduces a rounding error of its own before
 * the rounding rule ever runs, so two implementations could land on either side
 * of a tie for the same input. `toFixed` works on the decimal expansion of the
 * double itself, the four ports already imitate it exactly for `decimals=` on
 * <gen type="number">, and reusing it means the attribute means one thing across
 * the whole engine rather than two.
 */
function fixed(value: number, decimals: number): string {
  if (!Number.isFinite(value)) return String(value);
  return toFixedText(value, decimals);
}

/**
 * Publish the statistic column.
 *
 * Reads `of=` out of the registry rather than drawing anything: a statistic
 * consumes no randomness at all, which is why adding one leaves every other
 * column exactly where it was.
 */
export function registerStat(
  spec: SequenceSpec,
  registry: Record<string, Sequence>,
  count: number,
): void {
  const source = registry[statOf(spec)];
  if (!source) return; // unknown column — the validator reports it

  const attrs = spec.gen?.attrs ?? {};
  const op = readStatOp(attrs);
  if (op === undefined) return; // no op — likewise

  let decimals: number | undefined;
  try {
    decimals = statDecimals(attrs);
  } catch {
    return; // a bad decimals= is a diagnostic, not a crash
  }

  const values = new Array<string | undefined>(count);
  for (let i = 0; i < count; i++) values[i] = sequenceValueAt(source, i);
  refuseNonNumeric(spec.name, statOf(spec), op, values);

  // ONE value, on every row. Not "the statistic so far" — that is `running`.
  const answer = statisticOf(values, op, decimals);
  registry[spec.name] = { name: spec.name, values: new Array<string>(count).fill(answer) };
}

/**
 * Refuse a column of words before any statistic is taken over it.
 *
 * `count` counts cells and takes anything. Every other op is arithmetic, and it
 * used to split in two: `sum`, `min` and `max` go through the running total and
 * refused `abc` in its words ("accumulate=: …"), while `mean`, `median` and
 * `stddev` parsed each cell as a double and printed `NaN` on every row — exit 0,
 * a file full of `NaN` nobody was warned about. Measured on four of the five; the
 * fifth refused with its runtime's own "could not convert string to float".
 *
 * One rule now, in the statistic's own words, naming the first cell that is not a
 * number. An empty cell is not a word: a filtered or blanked row takes no part,
 * as it never has.
 */
function refuseNonNumeric(
  name: string,
  of: string,
  op: StatOp,
  values: readonly (string | undefined)[],
): void {
  if (op === 'count') return;
  for (const value of values) {
    if (value === undefined || value.trim() === '') continue;
    if (!isNumberText(value)) {
      throw new StatError(
        `stat ("${name}"): column "${of}" holds "${value}", which is not a number, so ` +
          `op="${op}" has nothing to compute. Take the statistic of a numeric column — ` +
          'op="count" is the one that counts any cell.',
      );
    }
  }
}
