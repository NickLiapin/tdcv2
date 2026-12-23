/**
 * The instants of a streaming date column that another column measures from.
 *
 * The in-memory engine keeps them in an array beside the text. A streaming column has no array,
 * so it answers row by row and only when asked: a drawn date rebuilds the row's draw with the date
 * kept (`resolveGenInstantAt`), a walked axis reads its own step, a pack body asks the column it
 * prints. Most columns are never asked, and then this costs a closure.
 */

import type { SequenceBuildOptions } from './build.js';
import { NO_DATE } from './instants.js';
import { blankedRow, type RawAt } from './stream-anomaly.js';
import type { CellInstant, GenSpec, Sequence } from './types.js';

/** Can a cell of this generator be a date: a drawn one, or a template that prints one? */
export function printsDate(gen: GenSpec): boolean {
  return gen.type === 'date' || gen.type === 'template';
}

/**
 * `seq`, a column whose rows read their value by population index, with the date of its rows
 * beside it. `rawAt` is the row's text before `missing=` had its say, which decides the same way
 * here as it does for the cell.
 */
export function datedColumn(
  seq: Sequence,
  gen: GenSpec,
  seed: string,
  streamId: string,
  options: SequenceBuildOptions,
  popIndexAt: (i: number) => number | undefined,
  rawAt: RawAt | undefined,
  dateOf: (r: number) => CellInstant,
): Sequence {
  const blanked = blankedRow(gen, seed, streamId, options);
  return {
    ...seq,
    instantAt: (i) => {
      const r = popIndexAt(i);
      const date = r === undefined ? undefined : dateOf(r);
      return date !== undefined && blanked?.(i, rawAt?.(i) ?? '') === true ? NO_DATE : date;
    },
  };
}
