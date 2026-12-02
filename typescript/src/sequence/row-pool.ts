/**
 * `<pool per="row">` — a pool built again for every row, with that row's own number of members.
 *
 * An order and its lines, a patient and their visits, a customer and their addresses: a record
 * that owns a list of records, each with several fields. A run-wide pool already builds such a
 * record — a member reads another pool, computes a formula, walks a date — but builds ONE table
 * for the whole run. This builds one per row, from the same body, by the same machinery
 * (`buildPoolTable`), so nothing a member may hold has to be learned twice.
 *
 * ── Why rows stay independent ────────────────────────────────────────────────
 *
 * Row r's table is drawn from `<seed>#pool:<Name>#<r+1>` and nothing else: no state carried from
 * the row before. That is what keeps a row seekable — row 900,000,000 builds its lines without
 * the rows before it — and so what lets the streaming engines and `--jobs` produce the bytes the
 * in-memory engine does.
 */

import type { Sequence } from './types.js';
import type { PoolSpec, PoolTable, PoolTables } from './pool.js';
import type { SequenceBuildOptions } from './build.js';
import { buildPoolTable, poolSeed } from './pool-build.js';
import { seekableInt } from '../prng/seekable.js';
import { ROW_POOL_MAX_MEMBERS, type RowPoolCount } from './row-pool-count.js';

/** A per-row pool: a pool body, and how many members each row's table holds. */
export interface RowPoolSpec extends PoolSpec {
  /** `undefined` when the validator refused the count (TDC318): every row then has none. */
  readonly countSpec: RowPoolCount | undefined;
}

/** A row whose pool cannot be sized — the one run-time refusal this construct has. */
export class RowPoolError extends Error {
  public override readonly name = 'RowPoolError';
}

/** The seed row `row` (counted from 0) draws its table from. Part of the cross-language contract. */
export function rowPoolSeed(seed: string, name: string, row: number): string {
  return `${seed}#pool:${name}#${String(row + 1)}`;
}

/**
 * How many members row `row` gets.
 *
 * A range draws from the pool's own stream, keyed by the row, so the size of row 7 does not
 * depend on how many rows were sized before it. A column is read as it stands on that row: a
 * blank cell — `missing=`, a parent that skipped the row — is no members, and anything that is
 * not a whole number from 0 to the limit is refused with the row named, because guessing a size
 * would print a list nobody asked for.
 */
export function rowPoolSize(
  spec: RowPoolSpec,
  seed: string,
  row: number,
  cell: (column: string) => string | undefined,
): number {
  const count = spec.countSpec;
  if (count === undefined) return 0;
  if (count.kind === 'fixed') return count.n;
  if (count.kind === 'range') {
    return (
      count.lo + seekableInt(poolSeed(seed, spec.name), 'pool-size', row, count.hi - count.lo + 1)
    );
  }
  const text = (cell(count.column) ?? '').trim();
  if (text === '') return 0;
  const n = /^[0-9]+$/.test(text) ? Number(text) : Number.NaN;
  if (Number.isSafeInteger(n) && n <= ROW_POOL_MAX_MEMBERS) return n;
  throw new RowPoolError(
    `pool "${spec.name}" on row ${String(row + 1)}: "${text}" in column "${count.column}" is not ` +
      `a whole number from 0 to ${String(ROW_POOL_MAX_MEMBERS)}.`,
  );
}

/**
 * Row `row`'s table of `size` members.
 *
 * `outer` holds the row's own columns, one value each, so a member can read the row it belongs
 * to; `pools` holds the run-wide pools, which a member draws from exactly as a row does.
 */
export function buildRowPool(
  spec: RowPoolSpec,
  seed: string,
  row: number,
  size: number,
  outer: Readonly<Record<string, Sequence>>,
  pools: PoolTables,
  locale: string,
  now: number,
  options: SequenceBuildOptions,
): PoolTable {
  return buildPoolTable(spec, size, rowPoolSeed(seed, spec.name, row), locale, now, {
    ...options,
    pools,
    outer: spreadOuter(outer, size),
  });
}

/**
 * The row's columns as columns of the pool: the row's one value on every member.
 *
 * A date keeps its instant beside its text, so a member measuring from the row's date measures
 * from the value and not from whatever format the row printed it in.
 */
function spreadOuter(
  outer: Readonly<Record<string, Sequence>>,
  size: number,
): Record<string, Sequence> {
  const spread: Record<string, Sequence> = {};
  for (const [name, seq] of Object.entries(outer)) {
    const value = seq.values[0];
    const instant = seq.instants?.[0];
    spread[name] = seq.instants
      ? {
          name,
          values: new Array<string | undefined>(size).fill(value),
          instants: new Array<number | undefined>(size).fill(instant),
        }
      : { name, values: new Array<string | undefined>(size).fill(value) };
  }
  return spread;
}
