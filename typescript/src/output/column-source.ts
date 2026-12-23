/**
 * Where a `${{…}}` name gets its value: the sequence that makes it, and what is stepped through
 * on the way there — a pool reference, a compound sequence, a pool built for the row.
 */

import type { PoolSpec } from '../sequence/pool.js';
import type { RowPoolSpec } from '../sequence/row-pool.js';
import type { GenSpec, SequenceSpec } from '../sequence/types.js';

export interface ColumnSource {
  readonly name: string;
  /** The sequences `name` stands among. */
  readonly specs: readonly SequenceSpec[];
  /** The steps taken to get to them, outermost first. */
  readonly via: readonly SourceStep[];
  /** A per-row pool's field: the column is a LIST of what `name` would be. */
  readonly list?: boolean;
  /** The type of a column the engine itself makes, which no sequence declares. */
  readonly made?: 'int64' | 'bool';
}

/** A sequence that hands a row a record rather than a value. */
export interface SourceStep {
  readonly spec: SequenceSpec;
  /** The sequences it stands among. */
  readonly specs: readonly SequenceSpec[];
  /** The pool with a lifetime its record comes from: on some rows that pool may have no members. */
  readonly pool?: RowPoolSpec | undefined;
}

/** What a pool with a lifetime says about its table: how many members, and is it a new one. */
const TABLE_COLUMNS: ReadonlyMap<string, 'int64' | 'bool'> = new Map([
  ['_length', 'int64'],
  ['_renewed', 'bool'],
]);

/**
 * Follow `name` to the sequence that feeds it. A plain name is itself; `Ref.field` steps through
 * a pool reference into the pool's own sequences (and on, for `Seen.at.city`), or into a compound
 * sequence's named field. Undefined when a step leads nowhere — the caller then falls back to
 * text.
 */
export function resolveColumnSource(
  name: string,
  specs: readonly SequenceSpec[],
  pools: readonly PoolSpec[],
): ColumnSource | undefined {
  const dot = name.indexOf('.');
  if (dot < 0 || specs.some((s) => s.name === name)) return { name, specs, via: [] };
  const spec = specs.find((s) => s.name === name.slice(0, dot));
  const rest = name.slice(dot + 1);
  if (!spec) return undefined;

  // `Lines.qty` reads one value per member of the row's own pool: a list of whatever `qty` is.
  if (spec.rowPool) {
    const made = TABLE_COLUMNS.get(rest);
    if (made) return { name: rest, specs: [], via: [], made };
    const inner = resolveColumnSource(rest, membersOf(spec.rowPool, specs), pools);
    const step = { spec, specs, pool: spec.rowPool };
    return inner && { ...inner, via: [step, ...inner.via], list: true };
  }

  if (spec.gen?.type === 'pool') {
    const wanted = (spec.gen.attrs['value'] ?? '').trim();
    const pool = specs.find((s) => s.name === wanted)?.rowPool;
    const members = pool ? membersOf(pool, specs) : pools.find((p) => p.name === wanted)?.specs;
    const inner = members && resolveColumnSource(rest, members, pools);
    return inner && { ...inner, via: [{ spec, specs, pool }, ...inner.via] };
  }

  const own = fieldSpec(spec, rest);
  // The field is read as a sequence of its own, beside the ones it may read.
  return own && { name: rest, specs: [own, ...specs], via: [{ spec, specs }] };
}

/** What a member of a pool built inside the rows can read: its fellows, then the row's columns. */
function membersOf(pool: RowPoolSpec, specs: readonly SequenceSpec[]): readonly SequenceSpec[] {
  return [...pool.specs, ...specs];
}

/** A compound sequence's named field, as a sequence on its own. */
function fieldSpec(spec: SequenceSpec, name: string): SequenceSpec | undefined {
  const gen = spec.gens?.find((f) => f.name === name)?.gen;
  if (gen) return { name, gen };
  const item = spec.items?.find((i) => 'name' in i && i.name === name);
  if (item?.kind === 'field') return { name, gen: item.gen };
  const constant =
    item?.kind === 'constant' ? item : spec.constants?.find((field) => field.name === name);
  return constant && { name, items: [{ kind: 'text', text: constant.text }] };
}

/**
 * The sequence whose generator mints the ground-truth column `name` — an `anomaly_flag` or a
 * `<mix flag="…">` — which is declared nowhere as a sequence of its own.
 */
export function flagOwner(name: string, specs: readonly SequenceSpec[]): SequenceSpec | undefined {
  return specs.find(
    (spec) =>
      spec.mixSpec?.attrs['flag']?.trim() === name ||
      writesFlag(spec.gen, name) ||
      spec.conditional?.some((branch) => writesFlag(branch.gen, name)) === true ||
      spec.gens?.some((field) => writesFlag(field.gen, name)) === true,
  );
}

/** Does this generator label its anomalies in the column `name`? */
export function writesFlag(gen: GenSpec | undefined, name: string): boolean {
  return gen?.attrs['anomaly_flag']?.trim() === name;
}
