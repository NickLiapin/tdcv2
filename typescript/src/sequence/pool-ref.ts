/**
 * Resolving a `<gen type="pool">` reference into `Ref.field` columns.
 *
 * Split out of `build.ts` when that file reached its line ceiling, and the
 * split lands on a real seam: everything here is about handing a row a whole
 * MEMBER, while the file it left is about drawing a VALUE. It takes the pools
 * and the seed rather than the whole build options, which is what keeps the
 * import from pointing back.
 */

import { seekableInt } from '../prng/seekable.js';
import { computeParentMask, parentRowFilter } from './assemble.js';
import { memberPicker } from './pool-member.js';
import { type PoolTables } from './pool.js';
import type { RowPoolAccess } from './row-pool.js';
import type { CellInstant, Sequence, SequenceSpec } from './types.js';
import type { MemberPicker } from './pool-member.js';
import type { PoolTable } from './pool.js';

/**
 * Publish one member of a pool per row, under `Ref.field` for every field the
 * pool has.
 *
 * A reference registers no scalar column of its own: `${{Doctor}}` alone is not
 * a value, because a member is a record. The validator says that out loud
 * rather than letting it interpolate as the literal text — the silent failure a
 * compound sequence still has, and one worth not repeating here.
 */
export function registerPoolRef(
  spec: SequenceSpec,
  poolName: string,
  registry: Record<string, Sequence>,
  count: number,
  pools: PoolTables | undefined,
  seed: string,
  /**
   * The pick this reference makes when a config-level `<distinct>` has a say.
   * Absent for a reference in no group, which is every reference until one is
   * written — the plain pick then stands, bit for bit as before.
   */
  groupPick?: (i: number) => number,
): void {
  const lived = registry[poolName]?.rowPool;
  if (lived?.group === true) {
    const mask = computeParentMask(spec, registry, count);
    const memberAt = groupMemberAt(spec, poolName, lived, registry, seed);
    for (const field of lived.fields) {
      const values = new Array<string | undefined>(count);
      for (let i = 0; i < count; i++) values[i] = mask[i] ? memberAt(i, field)?.value : undefined;
      const key = `${spec.name}.${field}`;
      registry[key] = {
        name: key,
        values,
        ...(lived.listFields.has(field)
          ? { items: (i: number) => (mask[i] ? memberAt(i, field)?.items() : undefined) ?? [] }
          : {}),
        ...(lived.measured?.has(field) === true
          ? { instantAt: (i: number) => (mask[i] ? memberAt(i, field)?.instant() : undefined) }
          : {}),
      };
    }
    return;
  }
  const table = pools?.[poolName];
  if (!table || table.count < 1) return; // unknown pool — the validator reports it
  const mask = computeParentMask(spec, registry, count);

  // One pick per ROW, shared by every field: this is what makes the first name
  // and the last name in a row belong to the same doctor. Not one pick per
  // field, which is exactly how "Дмитрий Иванова" would get out.
  const members = new Array<number>(count);
  if (spec.uniq === true) {
    distinctMembers(spec.name, poolName, table.count, mask, seed, members);
  } else {
    const memberAt = groupPick ?? memberPicker(spec, poolName, table, registry, seed).pick;
    for (let i = 0; i < count; i++) members[i] = mask[i] ? memberAt(i) : -1;
  }

  for (const field of table.fields) {
    const column = table.columns[field];
    if (!column) continue;
    const values = new Array<string | undefined>(count);
    for (let i = 0; i < count; i++) {
      const m = members[i] ?? -1;
      values[i] = m < 0 ? undefined : (column[m] ?? '');
    }
    const key = `${spec.name}.${field}`;
    const list = table.lists?.[field];
    const instantOf = table.instants?.[field];
    registry[key] = {
      name: key,
      values,
      ...(list
        ? { items: (i: number) => (mask[i] ? list(members[i] ?? -1) : undefined) ?? [] }
        : {}),
      ...(instantOf
        ? { instantAt: (i: number) => (mask[i] ? instantOf(members[i] ?? -1) : undefined) }
        : {}),
    };
  }
}

/**
 * The same reference, as LAZY columns for the streaming engines.
 *
 * A pool is small and is computed before the run starts, so it never threatens
 * the streaming engines' bounded memory: what streams is the two thousand
 * patients, not the thirty doctors. And because the member pick is seekable by
 * row, row 900 000 gets its doctor without the 899 999 before it existing — the
 * same member the in-memory engine would have handed it, from the same stream.
 *
 * `registry` is captured by reference and read at resolve time, which is how a
 * filter can compare against a column of the same row. The conditional
 * sequence beside it does exactly this. `parent=` is asked the same way, row by
 * row: outside the parent's rows the reference has no member and prints nothing.
 */
export function lazyPoolRefColumns(
  spec: SequenceSpec,
  poolName: string,
  registry: Record<string, Sequence>,
  pools: PoolTables | undefined,
  seed: string,
  /** See `registerPoolRef`: the group's say in this reference's pick, if any. */
  groupPick?: (i: number) => number,
): Record<string, Sequence> {
  const keep = parentRowFilter(spec, registry);
  const columnOf = (
    key: string,
    at: (i: number) => string | undefined,
    items: ((i: number) => readonly string[] | undefined) | undefined,
    instantAt: ((i: number) => CellInstant) | undefined,
  ): Sequence => ({
    name: key,
    values: [],
    resolve: keep ? (i: number) => (keep(i) ? at(i) : undefined) : at,
    ...(items ? { items: (i: number) => (keep?.(i) === false ? undefined : items(i)) ?? [] } : {}),
    // A row outside the parent's rows prints nothing, and an offset asks for its date no more.
    ...(instantAt ? { instantAt } : {}),
  });
  const lived = registry[poolName]?.rowPool;
  if (lived?.group === true) {
    const memberAt = groupMemberAt(spec, poolName, lived, registry, seed);
    const columns: Record<string, Sequence> = {};
    for (const field of lived.fields) {
      const key = `${spec.name}.${field}`;
      columns[key] = columnOf(
        key,
        (i) => memberAt(i, field)?.value,
        lived.listFields.has(field) ? (i) => memberAt(i, field)?.items() : undefined,
        lived.measured?.has(field) === true ? (i) => memberAt(i, field)?.instant() : undefined,
      );
    }
    return columns;
  }
  const table = pools?.[poolName];
  if (!table || table.count < 1) return {};

  const memberAt = groupPick ?? memberPicker(spec, poolName, table, registry, seed).pick;

  const columns: Record<string, Sequence> = {};
  for (const field of table.fields) {
    const key = `${spec.name}.${field}`;
    const list = table.lists?.[field];
    const instantOf = table.instants?.[field];
    columns[key] = columnOf(
      key,
      (i) => table.columns[field]?.[memberAt(i)] ?? '',
      list && ((i) => list(memberAt(i))),
      instantOf && ((i) => instantOf(memberAt(i))),
    );
  }
  return columns;
}

/** More different members asked for than the referenced pool holds. */
export class PoolUniqError extends Error {
  public override readonly name = 'PoolUniqError';
}

/**
 * `uniq="true"` on a reference inside a pool: each member of THIS pool takes a different member
 * of the referenced one — an order whose lines never repeat a product.
 *
 * A partial Fisher–Yates shuffle of the referenced members, one draw per pick from the
 * reference's own `#uniq` stream: the k-th picking row swaps position k with one of the
 * positions still free and takes what lands there. Rows a parent filter leaves out take nothing
 * and draw nothing.
 */
function distinctMembers(
  refName: string,
  poolName: string,
  size: number,
  mask: readonly boolean[],
  seed: string,
  out: number[],
): void {
  const wanted = mask.filter(Boolean).length;
  if (wanted > size) {
    throw new PoolUniqError(
      `uniq="true" on "${refName}" asks for ${String(wanted)} different members of ` +
        `"${poolName}", which has ${String(size)}.`,
    );
  }
  const order = Array.from({ length: size }, (_, m) => m);
  let k = 0;
  for (let i = 0; i < mask.length; i++) {
    if (!mask[i]) {
      out[i] = -1;
      continue;
    }
    const j = k + seekableInt(seed, `pool-ref:${refName}#uniq`, k, size - k);
    const taken = order[j] ?? 0;
    order[j] = order[k] ?? 0;
    order[k] = taken;
    out[i] = taken;
    k += 1;
  }
}

/** One field of the member a row took: its text, its elements when it holds a list, its date. */
interface MemberCell {
  readonly value: string;
  readonly items: () => readonly string[] | undefined;
  readonly instant: () => CellInstant;
}

/**
 * A reference to a group pool: row `i` takes one member of ITS GROUP's table.
 *
 * The pick is the ordinary one — `filter=` and all — over the table the row's group has, so a
 * patient seen on Monday gets one of Monday's doctors. The picker is built once per table (a
 * filter's buckets are the table's), and the last row's member is kept, because a row reads
 * every field of the same member. A row with no group, or a group with no members, reads blank.
 */
function groupMemberAt(
  spec: SequenceSpec,
  poolName: string,
  access: RowPoolAccess,
  registry: Record<string, Sequence>,
  seed: string,
): (i: number, field: string) => MemberCell | undefined {
  let pickerTable: PoolTable | undefined;
  let picker: MemberPicker | undefined;
  let lastRow = -1;
  let last: { readonly table: PoolTable; readonly m: number } | undefined;
  return (i, field) => {
    if (i !== lastRow) {
      const table = access.tableAt(i);
      if (table.count < 1) {
        last = undefined;
      } else {
        if (table !== pickerTable || picker === undefined) {
          picker = memberPicker(spec, poolName, table, registry, seed);
          pickerTable = table;
        }
        last = { table, m: picker.pick(i) };
      }
      lastRow = i;
    }
    if (last === undefined) return undefined;
    const { table, m } = last;
    return {
      value: table.columns[field]?.[m] ?? '',
      items: () => table.lists?.[field]?.(m),
      instant: () => table.instants?.[field]?.(m),
    };
  };
}
