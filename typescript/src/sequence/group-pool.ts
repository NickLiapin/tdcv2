/**
 * Group pools — `<pool per="Day">` and `<pool renew="…">` — one table shared by a GROUP of rows.
 *
 * A per-row pool builds a table for every row. A group pool builds one for every group of rows
 * and hands the same table to each row in the group: the doctors on duty on a given day, the
 * stock on the shelf until the next delivery. Everything a row does with a per-row pool — `each`,
 * `G.field` as a list, `G._length` — goes through `RowPoolAccess.tableAt(row)`, so a group pool
 * is that access with a different answer to "which table": the table of the row's group.
 *
 * ── Which group a row is in ──────────────────────────────────────────────────
 *
 *   per="Day"     the row's Day. Rows with the same Day share a table wherever they are in the
 *                 run, so the table is keyed by the value itself: `<seed>#pool:<Name>#=<value>`.
 *                 A blank Day is no group: the row reads nothing from the pool.
 *   renew="cond"  the last row at or above this one where `cond` holds; row 1 always starts a
 *                 group. Keyed by that row: `<seed>#pool:<Name>#<row>`, counted from 1 — the
 *                 seed a per-row pool would use for the group's first row.
 *
 * ── Why no pass over the run first ───────────────────────────────────────────
 *
 * The group of row r under `renew=` is found by walking back from r to the row that started it.
 * Walking forward, which every engine does, that is one evaluation of the condition per row,
 * because the previous row's answer is kept. A `--jobs` worker starting in the middle of a group
 * walks back once to find where the group began. The groups are the same as a pass that stored
 * every boundary would find, without the pass and without the list.
 */

import { evaluateIf } from '../expr/evaluate.js';
import { seekableInt } from '../prng/seekable.js';
import type { SequenceBuildOptions } from './build.js';
import { asPrinted } from '../date/kept.js';
import { measuredColumns, measuredFields, NO_DATE } from './instants.js';
import { buildPoolTable } from './pool-build.js';
import { PoolUniqError } from './pool-ref.js';
import type { PoolTable } from './pool.js';
import { ROW_POOL_MAX_MEMBERS } from './row-pool-count.js';
import {
  RowPoolError,
  registerLazyRowPool,
  registerRowPool,
  outerColumn,
  rowPoolFields,
  rowPoolListFields,
  rowPoolMaxMembers,
  rowPoolSeed,
  type RowPoolAccess,
  type RowPoolSpec,
} from './row-pool.js';
import { sequenceInstantAt, sequenceValueAt } from './types.js';
import type { CellInstant, Sequence, SequenceSpec } from './types.js';

/** How long a group pool's table lasts. */
export type GroupLifetime =
  | { readonly kind: 'per'; readonly column: string }
  | { readonly kind: 'renew'; readonly expr: string };

/**
 * Which group a row is in: the key's value, or the row its group started on (from 0). `date` is
 * the date a member measures from, when one does. Two branches of the key may print one text for
 * two dates (`DD/MM/YYYY` and `MM/DD/YYYY`), and each row measures from its own.
 */
type GroupKey =
  | { readonly kind: 'value'; readonly value: string; readonly date: CellInstant }
  | { readonly kind: 'row'; readonly row: number };

const EMPTY = (name: string): PoolTable => ({ name, count: 0, fields: [], columns: {} });

/** The seed a group's table is drawn from. Part of the cross-language contract. */
export function groupPoolSeed(seed: string, name: string, key: GroupKey): string {
  return key.kind === 'value'
    ? `${seed}#pool:${name}#=${key.value}`
    : rowPoolSeed(seed, name, key.row);
}

function sameKey(a: GroupKey | undefined, b: GroupKey | undefined): boolean {
  if (a === undefined || b === undefined) return a === b;
  if (a.kind === 'value' && b.kind === 'value') return a.value === b.value && a.date === b.date;
  if (a.kind === 'row' && b.kind === 'row') return a.row === b.row;
  return false;
}

/** A group pool's access: the per-row one, plus whether a row starts a new group. */
export interface GroupPoolAccess extends RowPoolAccess {
  /** True on a row whose group differs from the row before it's, and on row 1 with a group. */
  renewedAt(row: number): boolean;
  /** Marks the access as a group pool's, so a `<gen type="pool">` may draw from it. */
  readonly group: true;
}

/**
 * Row by row access to a group pool.
 *
 * `registry` is read for the row's columns, as the per-row access reads it: only those declared
 * above the pool. The last group's table is kept, so the rows of one group build it once.
 */
export function groupPoolAccess(
  spec: RowPoolSpec,
  lifetime: GroupLifetime,
  registry: Readonly<Record<string, Sequence>>,
  specs: readonly SequenceSpec[],
  locale: string,
  now: number,
  options: SequenceBuildOptions,
): GroupPoolAccess {
  const seed = options.seed ?? '';
  const pools = options.pools ?? {};
  // What the members measure from in the row, and what the rows measure from in a member.
  const read = measuredColumns(spec.specs);
  const measured = measuredFields(spec.name, specs, measuredColumns(specs));
  const memberOptions: SequenceBuildOptions = {
    regexMaxLength: options.regexMaxLength,
    dataSources: options.dataSources,
    packs: options.packs,
    mostRows: rowPoolMaxMembers(spec, specs),
  };
  // A per-Day pool's members see the day and nothing else of the row: the rows of the group
  // differ in every other column, and the table is the group's, not one row's. That includes
  // what the day drew (`Day#drawn`) and the time it does not print.
  const above =
    lifetime.kind === 'per'
      ? [lifetime.column]
      : Object.keys(registry).filter((n) => !n.startsWith('_') && !registry[n]?.rowPool);

  const cell = (name: string, row: number): string | undefined => {
    const seq = registry[name];
    return seq ? sequenceValueAt(seq, row) : undefined;
  };

  // `renew=`: the row its group started on, remembered for the next row.
  let walkedRow = -1;
  let walkedStart = 0;
  const startOf = (row: number): number => {
    if (lifetime.kind !== 'renew') return row;
    const holds = (r: number): boolean => r === 0 || evaluateIf(lifetime.expr, registry, r);
    if (row === walkedRow) return walkedStart;
    let start: number;
    if (row === walkedRow + 1) {
      start = holds(row) ? row : walkedStart;
    } else {
      start = row;
      while (!holds(start)) start--;
    }
    walkedRow = row;
    walkedStart = start;
    return start;
  };

  /**
   * The date a member measures from: the one the row's Day prints, and nothing it does not. The
   * rows of a day share a table because they print the same Day, and each may have drawn a time of
   * its own that the cell does not show. Kept for the last row, which every field asks about.
   */
  let datedRow = -1;
  let date: CellInstant;
  const printedDateAt = (column: string, row: number, text: string): CellInstant => {
    const seq = registry[column];
    if (!seq || !read.has(column)) return undefined;
    if (row === datedRow) return date;
    const drawn = sequenceInstantAt(seq, row);
    date = drawn === undefined || drawn === NO_DATE ? drawn : asPrinted(drawn);
    if (date === undefined && drawn !== undefined) {
      throw new RowPoolError(
        `pool "${spec.name}" on row ${String(row + 1)}: "${text}" in column "${column}" does not ` +
          `print a whole date, and every row that prints the same ${column} shares this table. ` +
          'Print the year in four digits, the month and the day: format="YYYY-MM-DD".',
      );
    }
    datedRow = row;
    return date;
  };

  const keyAt = (row: number): GroupKey | undefined => {
    if (lifetime.kind === 'renew') return { kind: 'row', row: startOf(row) };
    const value = cell(lifetime.column, row);
    if (value === undefined || value === '') return undefined;
    return { kind: 'value', value, date: printedDateAt(lifetime.column, row, value) };
  };

  /** How many members the group gets — the per-row rule, read on the group's first row. */
  const sizeOf = (key: GroupKey, tableSeed: string): number => {
    const count = spec.countSpec;
    if (count === undefined) return 0;
    if (count.kind === 'fixed') return count.n;
    if (count.kind === 'range') {
      return count.lo + seekableInt(tableSeed, 'pool-size', 0, count.hi - count.lo + 1);
    }
    // A column count is refused with per= (TDC318), so the key here is a row.
    const row = key.kind === 'row' ? key.row : 0;
    const text = (cell(count.column, row) ?? '').trim();
    if (text === '') return 0;
    const n = /^[0-9]+$/.test(text) ? Number(text) : Number.NaN;
    if (Number.isSafeInteger(n) && n <= ROW_POOL_MAX_MEMBERS) return n;
    throw new RowPoolError(
      `pool "${spec.name}" on row ${String(row + 1)}: "${text}" in column "${count.column}" is ` +
        `not a whole number from 0 to ${String(ROW_POOL_MAX_MEMBERS)}.`,
    );
  };

  /** The row's columns the members may read, one value each, spread over every member. */
  const outerAt = (key: GroupKey, row: number, size: number): Record<string, Sequence> => {
    const seen = key.kind === 'value' ? (): CellInstant => key.date : undefined;
    const outer: Record<string, Sequence> = {};
    for (const name of above) {
      const seq = registry[name];
      if (!seq) continue;
      outer[name] = outerColumn(seq, row, size, read.has(name), seen);
    }
    return outer;
  };

  let cachedKey: GroupKey | undefined;
  let cached: PoolTable | undefined;
  const tableAt = (row: number): PoolTable => {
    const key = keyAt(row);
    if (key === undefined) return EMPTY(spec.name);
    if (cached && sameKey(key, cachedKey)) return cached;
    const tableSeed = groupPoolSeed(seed, spec.name, key);
    // The row the members read: the group's first row under renew=, any row of the day under
    // per= (they all hold the same day).
    const readRow = key.kind === 'row' ? key.row : row;
    const size = sizeOf(key, tableSeed);
    try {
      cached = buildPoolTable(spec, size, tableSeed, locale, now, {
        ...memberOptions,
        pools,
        outer: outerAt(key, readRow, size),
        measured,
      });
    } catch (error) {
      if (!(error instanceof PoolUniqError)) throw error;
      throw new RowPoolError(`pool "${spec.name}" on row ${String(readRow + 1)}: ${error.message}`);
    }
    cachedKey = key;
    return cached;
  };

  return {
    group: true,
    maxMembers: rowPoolMaxMembers(spec, specs),
    fields: rowPoolFields(spec, pools),
    listFields: rowPoolListFields(spec, pools),
    measured,
    tableAt,
    // Under renew= asked of the row itself, not by comparing two keys: that would walk back to
    // the previous row's group start and spoil the forward walk `startOf` keeps.
    renewedAt(row: number): boolean {
      if (lifetime.kind === 'renew') return row === 0 || evaluateIf(lifetime.expr, registry, row);
      const before = row === 0 ? undefined : keyAt(row - 1);
      const key = keyAt(row);
      return key !== undefined && !sameKey(key, before);
    },
  };
}

/**
 * The in-memory engine's group pool: every row's table and the names the row reads it by —
 * `G` itself (for `each` and for references), `G.<field>`, `G._length` and `G._renewed`.
 */
export function registerGroupPool(
  spec: RowPoolSpec,
  lifetime: GroupLifetime,
  registry: Record<string, Sequence>,
  count: number,
  specs: readonly SequenceSpec[],
  locale: string,
  now: number,
  options: SequenceBuildOptions,
): void {
  const access = groupPoolAccess(spec, lifetime, registry, specs, locale, now, options);
  // Rows of one group share their table object, so this holds one table per group run.
  const tables = Array.from({ length: count }, (_, row) => access.tableAt(row));
  const renewed = Array.from({ length: count }, (_, row) => String(access.renewedAt(row)));
  const tableAt = (row: number): PoolTable => tables[row] ?? EMPTY(spec.name);
  registry[spec.name] = {
    name: spec.name,
    values: new Array<string | undefined>(count).fill(undefined),
    rowPool: { ...access, tableAt },
  };
  for (const field of access.fields) {
    const path = `${spec.name}.${field}`;
    registry[path] = {
      name: path,
      values: tables.map((t) => (t.columns[field] ?? []).join(',')),
      items: (row) => tableAt(row).columns[field] ?? [],
    };
  }
  registry[`${spec.name}._length`] = {
    name: `${spec.name}._length`,
    values: tables.map((t) => String(t.count)),
  };
  registry[`${spec.name}._renewed`] = { name: `${spec.name}._renewed`, values: renewed };
}

/** The streaming engines' group pool: the same access, read lazily row by row. */
export function registerLazyGroupPool(
  spec: RowPoolSpec,
  lifetime: GroupLifetime,
  registry: Record<string, Sequence>,
  specs: readonly SequenceSpec[],
  locale: string,
  now: number,
  options: SequenceBuildOptions,
): void {
  const access = groupPoolAccess(spec, lifetime, registry, specs, locale, now, options);
  registry[spec.name] = { name: spec.name, values: [], resolve: () => undefined, rowPool: access };
  for (const field of access.fields) {
    const path = `${spec.name}.${field}`;
    registry[path] = {
      name: path,
      values: [],
      resolve: (row) => (access.tableAt(row).columns[field] ?? []).join(','),
      items: (row) => access.tableAt(row).columns[field] ?? [],
    };
  }
  registry[`${spec.name}._length`] = {
    name: `${spec.name}._length`,
    values: [],
    resolve: (row) => String(access.tableAt(row).count),
  };
  registry[`${spec.name}._renewed`] = {
    name: `${spec.name}._renewed`,
    values: [],
    resolve: (row) => String(access.renewedAt(row)),
  };
}

/** A pool with a lifetime, for the in-memory engine: one table per row, or one per group. */
export function registerLivedPool(
  spec: RowPoolSpec,
  registry: Record<string, Sequence>,
  count: number,
  specs: readonly SequenceSpec[],
  locale: string,
  now: number,
  options: SequenceBuildOptions,
): void {
  if (spec.lifetime) {
    registerGroupPool(spec, spec.lifetime, registry, count, specs, locale, now, options);
  } else {
    registerRowPool(spec, registry, count, specs, locale, now, options);
  }
}

/** The same, for the streaming engines. */
export function registerLazyLivedPool(
  spec: RowPoolSpec,
  registry: Record<string, Sequence>,
  specs: readonly SequenceSpec[],
  locale: string,
  now: number,
  options: SequenceBuildOptions,
): void {
  if (spec.lifetime) {
    registerLazyGroupPool(spec, spec.lifetime, registry, specs, locale, now, options);
  } else {
    registerLazyRowPool(spec, registry, specs, locale, now, options);
  }
}
