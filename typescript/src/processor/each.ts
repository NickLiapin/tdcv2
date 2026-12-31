/**
 * `each="NAME"` on a `<line>` — render it once per element of a list.
 *
 * This is what turns a card holding a list into normalized rows: a customer
 * with three orders emits three `INSERT INTO orders` lines instead of one line
 * with the orders comma-joined in a cell.
 *
 * The whole mechanism is an OVERLAY registry. `interpolate` resolves names
 * against a registry, so rendering an element only means handing it a registry
 * where `NAME` resolves to that element and the two positional built-ins exist.
 * Nothing in the interpolation path changes.
 *
 * Kept apart from render.ts so the splitting and the key arithmetic can be
 * checked without running a renderer.
 * Spec: docs/specs/2026-07-19-each-repeating-a-line-per-list-element.md
 */

import type { PoolSpec, PoolTables } from '../sequence/pool.js';
import { longestLists } from '../sequence/list-items.js';
import type { Sequence, SequenceRegistry, SequenceSpec } from '../sequence/index.js';

/** 1-based position of the element within its card. */
export const ITEM_INDEX = '_item';

/** Key unique across the whole run — the primary key of the child table. */
export const ITEM_ID = '_item_id';

/** Built-ins that only mean anything inside an `each` line. */
export const EACH_BUILTINS: readonly string[] = [ITEM_INDEX, ITEM_ID];

/**
 * Where the element stands among the lines the `each` actually prints, read through the walked
 * name: `${{Doctors._last}}`, `if="!Doctors._last"`. One set per walked name, so a list inside a
 * pool record and the pool around it never answer for each other.
 */
export const EACH_POSITIONS: readonly string[] = ['_item', '_first', '_last'];

/** The positional names a line walking `name` publishes — `Doctors._item`, `Doctors._first`, … */
export function positionNames(name: string): string[] {
  return EACH_POSITIONS.map((p) => `${name}.${p}`);
}

/**
 * The key for element `position` (1-based) of card `card` (1-based).
 *
 * Each card owns a block of `stride` keys, and each LIST owns a lane inside
 * that block starting at `lane`. Both are needed: a config with two repeating
 * sequences writes both into the same child table, and giving them one shared
 * counter makes their keys collide. Measured before this shape existed: 3501
 * rows produced only 3071 distinct keys.
 *
 * Derived from the card index alone, so a row still resolves without knowing
 * anything about its predecessors — which is what keeps `--jobs` and the
 * streaming engine working. It leaves gaps when a card holds fewer elements
 * than its list allows; that is the deliberate trade documented in the spec.
 * Keys that increase down the file read better in a SQL dump than gap-free
 * keys that jump around.
 */
export function itemKey(card: number, position: number, lane: number, stride: number): number {
  return (card - 1) * stride + lane + position;
}

/** A registry entry holding one fixed value for every row. */
function constant(name: string, value: string): Sequence {
  return { name, values: [], resolve: () => value };
}

/**
 * A registry for one element: the base registry, with `name` resolving to this
 * element and the positional built-ins added.
 *
 * Shallow — every other sequence still resolves per CARD, which is exactly what
 * makes the foreign key (`${{Id}}`) point at the right parent on every emitted
 * row.
 */
export function elementRegistry(
  base: SequenceRegistry,
  name: string,
  element: string,
  position: number,
  card: number,
  lane: number,
  stride: number,
): SequenceRegistry {
  return {
    ...base,
    [name]: constant(name, element),
    [ITEM_INDEX]: constant(ITEM_INDEX, String(position)),
    [ITEM_ID]: constant(ITEM_ID, String(itemKey(card, position, lane, stride))),
  };
}

/** Where a list's keys stand among those of a card. */
export interface EachInfo {
  /** Where this list's lane starts inside a card's key block. */
  readonly lane: number;
  /** Keys per card, across ALL lists — so two lists never overlap. */
  readonly stride: number;
}

/**
 * A lane of keys for every list in the rows, once per render.
 *
 * The lists stand in the order they are declared, and each gets a lane as long as its longest row:
 * branches and cases may disagree about how many they repeat, and a lane has to fit whichever a row
 * happens to take. A name absent from this map is not a list, which the validator reports as TDC207.
 */
export function buildEachInfo(
  specs: readonly SequenceSpec[],
  pools: readonly PoolSpec[],
): Map<string, EachInfo> {
  const members = new Map(pools.map((pool) => [pool.name, pool.specs]));
  for (const spec of specs) if (spec.rowPool) members.set(spec.name, spec.rowPool.specs);
  const lists = longestLists(specs, members);
  const stride = lists.reduce((sum, [, most]) => sum + most, 0);
  const out = new Map<string, EachInfo>();
  let lane = 0;
  for (const [name, most] of lists) {
    out.set(name, { lane, stride });
    lane += most;
  }
  return out;
}

/**
 * The registries one `each` line renders with — one per line it PRINTS.
 *
 * The walked name is a list (see `list-items.ts`) or a pool. A list element overlays the name
 * itself; a pool record overlays every one of its fields as `Pool.field`, nested records
 * included (`Doctors.dept.name`), since the pool table publishes them under those paths.
 *
 * `keep` is the line's own `if=`, asked of each element with that element in scope — a pool line
 * that prints only some of its records is the point of a filter there. The positions are then
 * counted over the elements that were KEPT: `Doctors._last` is the last line printed, which is
 * what a JSON array needs to know before its comma, whatever the filter dropped after it.
 */
export function eachRegistries(
  name: string,
  base: SequenceRegistry,
  iteration: number,
  eachInfo: ReadonlyMap<string, EachInfo> | undefined,
  pools: PoolTables | undefined,
  keep: (registry: SequenceRegistry) => boolean,
): SequenceRegistry[] {
  const candidates: SequenceRegistry[] = [];
  const source = base[name];
  // A per-row pool walks THIS row's table. Its keys get a block of `maxMembers` per row, so
  // they stay unique over the run however many members each row drew — gaps where a row drew
  // fewer, exactly as a list's lane does.
  const own = source?.rowPool;
  const table = own ? own.tableAt(iteration) : source === undefined ? pools?.[name] : undefined;
  const keyBase = own ? iteration * own.maxMembers : 0;
  if (table) {
    for (let m = 0; m < table.count; m++) {
      const overlay: Record<string, Sequence> = {
        [ITEM_INDEX]: constant(ITEM_INDEX, String(m + 1)),
        [ITEM_ID]: constant(ITEM_ID, String(keyBase + m + 1)),
      };
      for (const field of table.fields) {
        const path = `${name}.${field}`;
        const list = table.lists?.[field];
        const cell = constant(path, table.columns[field]?.[m] ?? '');
        overlay[path] = list ? { ...cell, items: () => list(m) } : cell;
      }
      candidates.push({ ...base, ...overlay });
    }
  } else {
    const info = eachInfo?.get(name);
    // An unknown name walks nothing rather than throwing — the validator reports
    // it as TDC206 before generation ever starts.
    const elements = source?.items?.(iteration) ?? [];
    for (let k = 0; k < elements.length; k++) {
      candidates.push(
        elementRegistry(
          base,
          name,
          elements[k] ?? '',
          k + 1,
          iteration + 1,
          info?.lane ?? 0,
          info?.stride ?? elements.length,
        ),
      );
    }
  }

  const kept = candidates.filter(keep);
  return kept.map((registry, k) => {
    const [item, first, last] = positionNames(name);
    return {
      ...registry,
      [item ?? '']: constant(item ?? '', String(k + 1)),
      [first ?? '']: constant(first ?? '', k === 0 ? 'true' : 'false'),
      [last ?? '']: constant(last ?? '', k === kept.length - 1 ? 'true' : 'false'),
    };
  });
}
