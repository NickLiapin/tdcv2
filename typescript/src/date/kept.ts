/**
 * The date behind a cell, in one number: the instant that was drawn, and how much of it the cell
 * prints.
 *
 * A column that another one measures from keeps this beside its text. Most readers want the
 * instant. A `per="Day"` pool wants what the cell prints and nothing it does not, and only the
 * generator that made the cell knows its format: a template, a branch and a pool's member each
 * have one of their own, so the answer travels with the date.
 */

import { fromEpochMillis, toEpochMillis } from './calendar.js';
import { keepParts, printedParts } from './format.js';
import type { PlainDateTime } from './types.js';

/** `printedParts` answers 0 to 7. The years 1 to 9999 in milliseconds leave room for it. */
const PARTS = 8;

/** How much of a date a cell with this `format=` prints; without one it is `L`. */
export function partsOf(format: string | undefined): number {
  return printedParts((format ?? '').trim() || 'L');
}

/** What a cell keeps of `value` when it prints the first `parts` parts of it. */
export function keepDate(value: PlainDateTime, parts: number): number {
  return toEpochMillis(value) * PARTS + parts;
}

/** The date that was drawn, whole. */
export function drawnDate(kept: number): PlainDateTime {
  return fromEpochMillis(Math.floor(kept / PARTS));
}

/**
 * The same cell keeping only what it prints: midnight for `YYYY-MM-DD`, the first of the month for
 * `YYYY-MM`. `undefined` when what it prints names no one date, as `DD.MM` does not.
 */
export function asPrinted(kept: number): number | undefined {
  const parts = kept - Math.floor(kept / PARTS) * PARTS;
  return parts === 0 ? undefined : keepDate(keepParts(drawnDate(kept), parts), parts);
}
