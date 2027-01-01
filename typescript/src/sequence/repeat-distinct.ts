/**
 * `distinct="true"` for a generator that DRAWS rather than picks from a list.
 *
 * A listed column has a pool to draw down, so it uses `drawDistinct` in `repeat.ts`. A number, a
 * date, a regex or a template has no such pool, and the only way to a fresh value is to ask again on
 * another sub-stream: rejection sampling. Every engine finishes a list with the same function
 * (`finishList`) over the same stream ids, so they land on the same values.
 */

import { redrawFresh } from './distinct-repair.js';
import { DISTINCT_MAX_TRIES, RepeatError } from './repeat.js';
import type { GenSpec } from './types.js';

/**
 * Another value for an element that prints what the list `texts` already holds; `values` of those
 * are values, and the others were left blank. `redraw` is given the suffix of the sub-stream to draw
 * on: `r1`, `r2` and so on.
 *
 * Exhausting the tries throws rather than returning a duplicate or a short list.
 * `<gen type="regex" value="[01]" repeat="5" distinct="true">` cannot be satisfied by anything, and
 * saying so is the entire point of the attribute.
 */
export function freshElement<T extends { readonly value: string }>(
  texts: readonly string[],
  values: number,
  gen: GenSpec,
  redraw: (suffix: string) => T,
): T {
  const { drawn, attempt } = redrawFresh(
    (text) => texts.includes(text),
    () => false,
    DISTINCT_MAX_TRIES,
    (n) => redraw(`r${String(n)}`),
  );
  if (drawn) return drawn;
  throw new RepeatError(
    `repeat with distinct="true" could not find ${String(values + 1)} different values for ` +
      `<gen type="${gen.type}"> after ${String(attempt)} tries — the generator does ` +
      'not produce that many',
  );
}
