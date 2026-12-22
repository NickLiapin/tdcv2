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

import type { PoolTables } from '../sequence/pool.js';
import { parseRepeat } from '../sequence/repeat.js';
import {
  sequenceValueAt,
  type Sequence,
  type SequenceRegistry,
  type SequenceSpec,
} from '../sequence/index.js';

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
 * Split a card's cell into the elements the loop walks.
 *
 * An empty cell is an EMPTY LIST, not a list holding one blank — otherwise
 * `"".split(",")` would invent a phantom element and emit a row for a customer
 * with no orders. Same rule the Parquet list path uses.
 */
export function splitElements(cell: string | undefined, separator: string): string[] {
  if (cell === undefined || cell === '') return [];
  return cell.split(separator);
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

/** What a line needs to know to walk a list and number its elements. */
export interface EachInfo {
  readonly separator: string;
  /** Where this list's lane starts inside a card's key block. */
  readonly lane: number;
  /** Keys per card, across ALL lists — so two lists never overlap. */
  readonly stride: number;
}

/**
 * Index the repeating sequences by name, once per render.
 *
 * Only sequences whose generator declares `repeat` appear: a name absent from
 * this map is not a list, which is what the validator reports as TDC207.
 */
/**
 * The list a sequence produces, whether it has ONE generator or several branches.
 *
 * Reading only `spec.gen` was the whole of the defect: a conditional sequence
 * keeps its generators in `spec.conditional`, so the moment a repeating gen was
 * put inside `<gen if="…">` the sequence stopped being a list as far as `each=`
 * was concerned. It still PRODUCED one — the branch joined its values with the
 * separator as always — so `each=` printed `1;4;5` on one line instead of three
 * lines, with no refusal and no warning. `<mix>` in the same position refuses
 * outright (TDC207); the conditional said nothing.
 *
 * It matters more than it looks. "How many children does this parent have"
 * is the first thing anyone writing one-to-many data wants to make DEPEND on the
 * parent — twenty orders for a premium customer, one for everybody else — and a
 * conditional is exactly how that is written.
 *
 * Branches may disagree about how many they repeat; the lane layout reserves the
 * LARGEST, because a lane has to fit whichever branch a row happens to take. The
 * separator comes from the first branch that declares one — they are checked for
 * agreement by the validator, not guessed at here.
 */
function repeatOfSequence(spec: SequenceSpec): { separator: string; max: number } | undefined {
  if (spec.gen) return parseRepeat(spec.gen.attrs);
  const branches = spec.conditional;
  if (!branches || branches.length === 0) return undefined;
  let separator: string | undefined;
  let max = 0;
  for (const branch of branches) {
    const repeat = parseRepeat(branch.gen.attrs);
    if (!repeat) continue;
    separator ??= repeat.separator;
    max = Math.max(max, repeat.max);
  }
  return separator === undefined ? undefined : { separator, max };
}

export function buildEachInfo(specs: readonly SequenceSpec[]): Map<string, EachInfo> {
  // First pass: collect the lists and lay out their lanes in declaration order.
  const found: { name: string; separator: string; max: number }[] = [];
  for (const spec of specs) {
    const repeat = repeatOfSequence(spec);
    if (!repeat) continue;
    found.push({ name: spec.name, separator: repeat.separator, max: repeat.max });
  }

  const stride = found.reduce((sum, f) => sum + f.max, 0);
  const out = new Map<string, EachInfo>();
  let lane = 0;
  for (const f of found) {
    out.set(f.name, { separator: f.separator, lane, stride });
    lane += f.max;
  }
  return out;
}

/**
 * The registries one `each` line renders with — one per line it PRINTS.
 *
 * The walked name is a list (a `repeat=` sequence) or a pool. A list element overlays the name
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
    const cell = source ? sequenceValueAt(source, iteration) : undefined;
    const elements = splitElements(cell, info?.separator ?? ',');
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
