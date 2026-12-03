/**
 * The instants of a streaming date column that another column measures from.
 *
 * The in-memory engine keeps them in an array beside the text. A streaming column has no array,
 * so it answers row by row: a drawn date rebuilds the row's draw with the dates kept, a walked
 * axis reads its own step. A cell `missing=` blanked has no date, as in memory.
 */

import { dateAxis } from '../generators/date.js';
import { toEpochMillis } from '../date/index.js';
import { resolveGenInstantAt } from './gen-resolve.js';
import { sequentialIndex } from './sequential.js';
import type { SequenceBuildOptions } from './build.js';
import { sequenceValueAt, type Sequence, type SequenceSpec } from './types.js';

/** `seq` with `instantAt` when it is a date column one of `sources` names; unchanged otherwise. */
export function withLazyInstants(
  spec: SequenceSpec,
  seq: Sequence,
  sources: ReadonlySet<string>,
  domain: { readonly popIndexAt: (i: number) => number | undefined },
  seed: string,
  locale: string,
  now: number,
  options: SequenceBuildOptions,
): Sequence {
  const gen = spec.gen;
  if (gen?.type !== 'date' || !sources.has(spec.name) || seq.instantAt) return seq;
  const blank = (i: number): boolean => (sequenceValueAt(seq, i) ?? '') === '';
  if (gen.attrs['order'] === 'sequential') {
    const axis = dateAxis(gen.attrs, locale, now);
    const cycle = gen.attrs['cycle'] !== 'false';
    return {
      ...seq,
      instantAt: (i) => {
        const r = blank(i) ? undefined : domain.popIndexAt(i);
        if (r === undefined) return undefined;
        const k = axis.size === undefined ? r : sequentialIndex(axis.size, r, cycle);
        return toEpochMillis(axis.valueAt(k));
      },
    };
  }
  return {
    ...seq,
    instantAt: (i) =>
      blank(i) ? undefined : resolveGenInstantAt(gen, i, seed, spec.name, locale, now, options),
  };
}
