/**
 * Small, self-contained pieces of the in-memory builder, kept out of `build.ts` so that file
 * stays under its line ceiling. Neither reads anything of the builder's own state.
 */

import { keepShape, parseAnomaly } from '../generators/anomaly.js';
import { parseMissing } from '../generators/missing.js';
import { genFormatter } from '../format/transforms.js';
import { keyedElementUniforms } from './repeat-keyed.js';
import type { RepeatSpec } from './repeat.js';
import type { GenSpec } from './types.js';
import type { SequenceBuildContext } from './context.js';
import { createPrng } from '../prng/prng.js';

/** Put each drawn instant on the row its value landed on. */
export function spreadInstants(
  rows: readonly number[],
  instants: readonly (number | undefined)[],
  count: number,
): (number | undefined)[] {
  const out = new Array<number | undefined>(count).fill(undefined);
  for (let i = 0; i < rows.length; i++) {
    const row = rows[i];
    if (row !== undefined) out[row] = instants[i];
  }
  return out;
}

/**
 * `anomaly=`, `missing=` and the formatting layer applied to ONE element of a
 * repeating listed column. The two probability draws come off the row's `#anom`
 * and `#miss` streams with a budget of the row's maximum length, so element k
 * always gets the same uniform however long its row turned out to be.
 */
export function elementModifier(
  gen: GenSpec,
  repeat: RepeatSpec,
  seed: string,
  streamId: string,
): ((row: number, value: string, k: number) => string) | undefined {
  const anomaly = parseAnomaly(gen.attrs);
  const missing = parseMissing(gen.attrs);
  const fmt = genFormatter(gen.attrs['mask'], gen.attrs['case']);
  const hasAnomaly = anomaly !== undefined && anomaly.p > 0;
  const hasMissing = missing !== undefined && missing.p > 0;
  if (!hasAnomaly && !hasMissing && !fmt) return undefined;

  const anomAt = hasAnomaly ? keyedElementUniforms(seed, streamId, '#anom', repeat.max) : undefined;
  const missAt = hasMissing ? keyedElementUniforms(seed, streamId, '#miss', repeat.max) : undefined;
  return (row, value, k) => {
    let out = value;
    if (anomaly && anomAt && anomAt(row, k) < anomaly.p) {
      const n = Number(out);
      // The `repeat=` path spikes each ELEMENT here rather than through
      // `applyAnomaly`, and used to re-stringify — so a repeated column lost the
      // shape the plain one kept: `rep=[73.5,73.5]` beside a plain `73.50`.
      if (Number.isFinite(n)) out = keepShape(out, n * anomaly.factor);
    }
    if (missing && missAt && missAt(row, k) < missing.p) out = missing.token;
    return fmt ? fmt(out) : out;
  };
}

/**
 * The stream a WHOLE-COLUMN draw takes — `uniq="true"` without replacement — when the run has a
 * seed: its own, named after the column. It used to be the stream the in-memory engine threads
 * through the whole config, so a ranged date offset declared above moved every value of it.
 */
export function ownStream(
  ctx: SequenceBuildContext,
  column: string,
  fallback: () => number,
): () => number {
  return ctx.seed === undefined ? fallback : createPrng(`${ctx.seed}|${column}|uniq`);
}
