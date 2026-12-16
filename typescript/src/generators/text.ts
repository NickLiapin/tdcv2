/**
 * Text generators.
 *
 * Two flavours corresponding to the <gen type="text" ...> forms in the
 * TDC DSL:
 *
 *   - `textWithPercents(values, percents)` — deals `count` cells from a deck
 *     of `values` weighted by `percents` (see `distribution/deck.ts`), keyed
 *     by one draw. Corresponds to `<gen type="text" value="a,b" percent="30,70"/>`.
 *
 *   - `textUniform(values)` — picks independently and uniformly from
 *     `values` for each of the `count` cells. Corresponds to
 *     `<gen type="text" value="a,b"/>` without `percent=`.
 *
 * Both return an array of length `count` and consume PRNG calls
 * deterministically — identical (values, count, prng-state) yields
 * identical output across ports.
 */

import { categoryAt, decimalWeights, deckOf } from '../distribution/deck.js';
import { randomPick } from '../prng/random.js';

import type { Generator } from './generator.js';

/**
 * Build a Generator that deals cells across `values` according to `percents`:
 * the shares are exact in every full window of the deck (100 cells for
 * whole-number percents), and cell `i` is the same whatever `count` is asked
 * for. Values.length must match percents.length.
 */
export function textWithPercents(
  values: readonly string[],
  percents: readonly number[],
): Generator {
  const weights = decimalWeights(percents);
  return (count, prng) => {
    const deck = deckOf(weights, Math.floor(prng() * 2 ** 32));
    return Array.from({ length: count }, (_, i) => values[categoryAt(deck, i)] ?? '');
  };
}

/**
 * Build a Generator that populates each cell with an independent
 * uniform-random pick from `values`. `values` must be non-empty.
 */
export function textUniform(values: readonly string[]): Generator {
  return (count, prng) => {
    const out: string[] = new Array<string>(count);
    for (let i = 0; i < count; i++) {
      out[i] = randomPick(prng, values);
    }
    return out;
  };
}
