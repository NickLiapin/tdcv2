/**
 * What a name is while a `<pool>` is walked.
 *
 * The walk keeps what it learns about a column under the column's name: that it is a record, which
 * values it can take. A pool's names are its own, and the run may use the same ones. Kept past the
 * pool, `color` drawn from "red,blue" inside it refused `parent="color.3"` on the run's own
 * `color`, a number. So the pool starts from what its members can see and takes the rest with it.
 */

import { readKeyAsPrinted, rowReadingPool } from './row-pool.js';

type Values = Map<string, readonly string[]>;

/** The parts of the validator's context that belong to one pool while it is walked. */
interface PoolWalkContext {
  readonly valuelessSequences: string[];
  readonly poolReferences: string[];
  readonly finiteValues: Values;
  readonly drawnValues: Values;
  currentPool: string | undefined;
  poolNamesFrom: number | undefined;
  rowColumns: readonly string[] | undefined;
  rowPool: string | undefined;
}

/**
 * Starts the walk of a pool's members; the answer ends it. `rowColumns` marks a pool built inside
 * a row: its members read the row's columns declared above, so what is known of those stays.
 */
export function enterPool(
  ctx: PoolWalkContext,
  attrs: Readonly<Record<string, string>>,
  rowColumns?: readonly string[],
): () => void {
  const { valuelessSequences, poolReferences, finiteValues, drawnValues } = ctx;
  const records = [...valuelessSequences];
  const references = [...poolReferences];
  const finite = new Map(finiteValues);
  const drawn = new Map(drawnValues);
  if (rowColumns) {
    readKeyAsPrinted(attrs, drawnValues, finiteValues);
  } else {
    valuelessSequences.length = 0;
    finiteValues.clear();
    drawnValues.clear();
  }
  ctx.currentPool = attrs['name']?.trim() ?? '';
  // The walk of a pool declares what its members see: the columns of its row, or nothing.
  ctx.poolNamesFrom = rowColumns?.length ?? 0;
  ctx.rowColumns = rowColumns;
  ctx.rowPool = rowReadingPool(attrs, rowColumns);
  return () => {
    valuelessSequences.splice(0, Infinity, ...records);
    poolReferences.splice(0, Infinity, ...references);
    restore(finiteValues, finite);
    restore(drawnValues, drawn);
    ctx.currentPool = undefined;
    ctx.poolNamesFrom = undefined;
    ctx.rowColumns = undefined;
    ctx.rowPool = undefined;
  };
}

function restore(values: Values, before: Values): void {
  values.clear();
  for (const [name, known] of before) values.set(name, known);
}
