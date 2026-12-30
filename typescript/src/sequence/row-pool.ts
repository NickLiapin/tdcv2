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

import { fieldGens } from './composed.js';
import { measuredColumns } from './instants.js';
import { listSeparator, specHoldsList } from './list-items.js';
import { sequenceInstantAt, sequenceValueAt } from './types.js';
import type { CellInstant, Sequence, SequenceSpec } from './types.js';
import type { PoolSpec, PoolTable, PoolTables } from './pool.js';
import type { SequenceBuildOptions } from './build.js';
import { buildPoolTable, poolSeed } from './pool-build.js';
import { seekableInt } from '../prng/seekable.js';
import { ROW_POOL_MAX_MEMBERS, type RowPoolCount } from './row-pool-count.js';
import { PoolUniqError } from './pool-ref.js';
import type { GroupLifetime } from './group-pool.js';

/** A per-row pool: a pool body, and how many members each row's table holds. */
export interface RowPoolSpec extends PoolSpec {
  /** `undefined` when the validator refused the count (TDC318): every row then has none. */
  readonly countSpec: RowPoolCount | undefined;
  /**
   * How long one table lasts when it is shared by a group of rows (`per="Day"`, `renew=`);
   * `undefined` for a table per row (`per="row"`). See group-pool.ts.
   */
  readonly lifetime?: GroupLifetime | undefined;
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
 * `outer` holds the row's own columns (`outerColumn`), so a member can read the row it belongs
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
    outer,
  });
}

/**
 * One of the row's columns as a column of the pool: the row's one value on every member.
 *
 * A date some member measures from (`dated`) keeps its instant beside its text, so the member
 * measures from the value and not from whatever format the row printed it in. A list keeps its
 * elements, so a member that counts them counts the row's list and not one piece of text.
 * `seen` is what of the instant the members may know: all of it, unless many rows share them.
 */
export function outerColumn(
  seq: Sequence,
  row: number,
  size: number,
  dated: boolean,
  seen: (drawn: CellInstant) => CellInstant = (drawn) => drawn,
): Sequence {
  const items = seq.items?.(row);
  return {
    name: seq.name,
    values: new Array<string | undefined>(size).fill(sequenceValueAt(seq, row)),
    ...(dated
      ? { instants: new Array<CellInstant>(size).fill(seen(sequenceInstantAt(seq, row))) }
      : {}),
    ...(items ? { items: () => items } : {}),
  };
}

/** What the row reads its pool through: the table one row built, and the room keys leave for it. */
export interface RowPoolAccess {
  tableAt(row: number): PoolTable;
  /** The most members any row can have — the stride of `_item_id` in an `each` over the pool. */
  readonly maxMembers: number;
  /** The fields the row reads, `Lines.<field>`, known before any row is built. */
  readonly fields: readonly string[];
  /** The fields that can hold a list on ONE member; every field is a list over all of them. */
  readonly listFields: ReadonlySet<string>;
  /** The fields some date offset measures from, through a reference to a group pool. */
  readonly measured?: ReadonlySet<string>;
  /**
   * Set for a pool shared by a group of rows (group-pool.ts). Such a pool has one table for
   * every row of the group, so a `<gen type="pool">` may draw one member from it; a per-row
   * pool's table is the row's own list, with no single member to take.
   */
  readonly group?: true;
}

/**
 * The fields a per-row pool publishes, in declaration order, worked out from its body rather
 * than from a built table — a row with no members has no table to ask.
 *
 * The same rule the validator declares them by: a member's own name, a compound member's
 * `name.field`s, and for a member drawn from a run-wide pool that pool's fields under its name.
 */
export function rowPoolFields(spec: RowPoolSpec, pools: PoolTables): string[] {
  const fields: string[] = [];
  for (const member of spec.specs) {
    if (member.gen?.type === 'pool') {
      const table = pools[(member.gen.attrs['value'] ?? '').trim()];
      for (const field of table?.fields ?? []) fields.push(`${member.name}.${field}`);
      continue;
    }
    fields.push(member.name);
    // Named gens, whether they are the whole body or stand among the parts of a composed value.
    for (const field of member.gens ?? member.items ?? []) {
      if (!('kind' in field) || field.kind === 'field') {
        fields.push(`${member.name}.${field.name}`);
      }
    }
  }
  return fields;
}

/** The fields that can hold a list on one member, by the names `rowPoolFields` gives them. */
export function rowPoolListFields(spec: RowPoolSpec, pools: PoolTables): Set<string> {
  const lists = new Set<string>();
  for (const member of spec.specs) {
    if (member.gen?.type === 'pool') {
      const table = pools[(member.gen.attrs['value'] ?? '').trim()];
      for (const field of Object.keys(table?.lists ?? {})) lists.add(`${member.name}.${field}`);
      continue;
    }
    if (specHoldsList(member)) lists.add(member.name);
    for (const [field, gen] of fieldGens(member)) {
      if (listSeparator(gen) !== undefined) lists.add(`${member.name}.${field}`);
    }
  }
  return lists;
}

/**
 * The most members a row can get: the fixed count, the top of the range, or — sized by a column
 * — the top of that column's number range when its generator says one, and the limit otherwise.
 * It spaces out `_item_id` and says how many rows a `<distinct>` of the pool is dealt over at once,
 * so an overestimate costs gaps in the keys and more work a row.
 */
export function rowPoolMaxMembers(spec: RowPoolSpec, specs: readonly SequenceSpec[]): number {
  const count = spec.countSpec;
  if (count === undefined) return 0;
  if (count.kind === 'fixed') return count.n;
  if (count.kind === 'range') return count.hi;
  const sizer = specs.find((s) => s.name === count.column)?.gen;
  const top = /^\s*[0-9]+\s*\.\.\s*([0-9]+)\s*$/.exec(
    sizer?.type === 'number' ? (sizer.attrs['value'] ?? '') : '',
  );
  return top ? Math.min(Number(top[1]), ROW_POOL_MAX_MEMBERS) : ROW_POOL_MAX_MEMBERS;
}

/**
 * Row by row access to a per-row pool, for an engine that reads rows as it goes.
 *
 * `registry` is read for the row's own columns — only those already declared when the pool was
 * reached, so a column below can read the pool and the pool can never read it back. The last
 * row's table is kept: a row reads its pool's fields several times, and building it once is the
 * difference between one build per row and one per read.
 */
export function rowPoolAccess(
  spec: RowPoolSpec,
  registry: Readonly<Record<string, Sequence>>,
  specs: readonly SequenceSpec[],
  locale: string,
  now: number,
  options: SequenceBuildOptions,
): RowPoolAccess {
  const seed = options.seed ?? '';
  const pools = options.pools ?? {};
  // Builtins stay out: a member has its own, and `_count` inside the pool is the member's place.
  const above = Object.keys(registry).filter((n) => !n.startsWith('_') && !registry[n]?.rowPool);
  const measured = measuredColumns(spec.specs);
  const memberOptions: SequenceBuildOptions = {
    regexMaxLength: options.regexMaxLength,
    dataSources: options.dataSources,
    packs: options.packs,
    mostRows: rowPoolMaxMembers(spec, specs),
  };
  let cachedRow = -1;
  let cached: PoolTable | undefined;
  return {
    maxMembers: rowPoolMaxMembers(spec, specs),
    fields: rowPoolFields(spec, pools),
    listFields: rowPoolListFields(spec, pools),
    tableAt(row: number): PoolTable {
      if (cached && cachedRow === row) return cached;
      const read = (name: string): string | undefined => {
        const seq = registry[name];
        return seq ? sequenceValueAt(seq, row) : undefined;
      };
      const size = rowPoolSize(spec, seed, row, read);
      const outer: Record<string, Sequence> = {};
      for (const name of above) {
        const seq = registry[name];
        if (seq) outer[name] = outerColumn(seq, row, size, measured.has(name));
      }
      try {
        cached = buildRowPool(spec, seed, row, size, outer, pools, locale, now, memberOptions);
      } catch (error) {
        if (!(error instanceof PoolUniqError)) throw error;
        throw new RowPoolError(`pool "${spec.name}" on row ${String(row + 1)}: ${error.message}`);
      }
      cachedRow = row;
      return cached;
    },
  };
}

/**
 * The in-memory engine's per-row pool: every row's table built in row order, and the columns the
 * row reads it by — `Lines` itself (for `each`), `Lines.<field>` joined with a comma and holding
 * its exact elements beside the text, and `Lines._length`.
 */
export function registerRowPool(
  spec: RowPoolSpec,
  registry: Record<string, Sequence>,
  count: number,
  specs: readonly SequenceSpec[],
  locale: string,
  now: number,
  options: SequenceBuildOptions,
): void {
  const access = rowPoolAccess(spec, registry, specs, locale, now, options);
  const tables = Array.from({ length: count }, (_, row) => access.tableAt(row));
  const tableAt = (row: number): PoolTable =>
    tables[row] ?? { name: spec.name, count: 0, fields: [], columns: {} };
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
  const length = `${spec.name}._length`;
  registry[length] = { name: length, values: tables.map((t) => String(t.count)) };
}

/**
 * The streaming engines' per-row pool: the same access, read lazily. Each field resolves row
 * `i` by building that row's table — once, thanks to the last-row cache — and nothing is held
 * for any other row.
 */
export function registerLazyRowPool(
  spec: RowPoolSpec,
  registry: Record<string, Sequence>,
  specs: readonly SequenceSpec[],
  locale: string,
  now: number,
  options: SequenceBuildOptions,
): void {
  const access = rowPoolAccess(spec, registry, specs, locale, now, options);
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
  const length = `${spec.name}._length`;
  registry[length] = {
    name: length,
    values: [],
    resolve: (row) => String(access.tableAt(row).count),
  };
}
