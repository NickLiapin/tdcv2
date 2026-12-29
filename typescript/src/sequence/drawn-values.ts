/**
 * What a column DREW, kept beside what its cells print, for the children that name it.
 *
 * `parent="City.Moscow"` picks the rows where the draw came out Moscow. `missing=` can then
 * blank the cell, `case="upper"` print it MOSCOW, `anomaly=` spike it — and the row is a Moscow
 * row all the same. So a column with one of those that some `parent=` names is kept twice, the
 * second time under a name no config can write (`drawnName`).
 */

import { parseAnomaly } from '../generators/anomaly.js';
import { parseMissing } from '../generators/missing.js';

import type { GenSpec, Sequence, SequenceSpec } from './types.js';

const DRAWN = '#drawn';

/** Where the value a column DREW is kept when the cell prints something else — see `drawnName`. */
export function drawnName(name: string): string {
  return name + DRAWN;
}

/** Is this one of those names, which no config and no reader of a run may see? */
export function isDrawnName(name: string): boolean {
  return name.endsWith(DRAWN);
}

/**
 * The column `parent=` is asked about: what the parent drew, before `missing=`, `anomaly=`,
 * `mask=` and `case=` changed the cell, or the cell itself when nothing did.
 */
export function parentColumn(
  registry: Readonly<Record<string, Sequence>>,
  name: string,
): Sequence | undefined {
  return registry[drawnName(name)] ?? registry[name];
}

/** The attributes that change a cell after its value is drawn. */
const AFTER_THE_DRAW: ReadonlySet<string> = new Set([
  'missing',
  'missing_as',
  'missing_when',
  'anomaly',
  'anomaly_factor',
  'anomaly_flag',
  'mask',
  'case',
]);

/**
 * Does this generator print anything but what it drew? A repeating column has no one value, and
 * an `http` answer is what the service sent: asking twice for it would call the service twice.
 */
function printsAnother(gen: GenSpec): boolean {
  const { attrs } = gen;
  if (gen.type === 'http' || (attrs['repeat'] ?? '').trim() !== '') return false;
  return (
    parseMissing(attrs) !== undefined ||
    parseAnomaly(attrs) !== undefined ||
    (attrs['mask'] ?? '') !== '' ||
    (attrs['case'] ?? '') !== ''
  );
}

/**
 * Must this column keep what it drew: a `parent=` names it, and its cells print something else. A
 * member of a pool built inside the rows (`per=`, `renew=`) may name a column of the row too.
 */
export function keepsDrawn(spec: SequenceSpec, specs: readonly SequenceSpec[]): boolean {
  if (!spec.gen || !printsAnother(spec.gen)) return false;
  return named(spec.name, specs);
}

function named(name: string, specs: readonly SequenceSpec[]): boolean {
  return specs.some(
    (s) => (s.parent ?? '').split('.')[0] === name || (s.rowPool && named(name, s.rowPool.specs)),
  );
}

/** The column built again without what happens after the draw; undefined when nothing needs it. */
export function drawnSequence(
  spec: SequenceSpec,
  specs: readonly SequenceSpec[],
  build: (gen: GenSpec) => Sequence,
): Sequence | undefined {
  if (!spec.gen || !keepsDrawn(spec, specs)) return undefined;
  const attrs: Record<string, string> = {};
  for (const [key, value] of Object.entries(spec.gen.attrs)) {
    if (!AFTER_THE_DRAW.has(key)) attrs[key] = value;
  }
  return build({ ...spec.gen, attrs });
}

/**
 * Forgets what each member of an env-level `<distinct>` or `<uniq>` group drew, once the column
 * being built stands below the whole group. The group moved or redrew the members' values, so what
 * a member drew is no longer what its row holds, and the cell itself is what a later column reads.
 */
export function groupsToSettle(
  groups: {
    readonly distinct?: readonly (readonly string[])[] | undefined;
    readonly uniq?: readonly (readonly string[])[] | undefined;
  },
  specs: readonly SequenceSpec[],
  registry: Record<string, Sequence>,
  forget?: (name: string) => void,
): (index: number) => void {
  const at = new Map(specs.map((spec, i) => [spec.name, i]));
  let pending = [...(groups.distinct ?? []), ...(groups.uniq ?? [])].map((members) => ({
    members,
    last: Math.max(-1, ...members.map((name) => at.get(name) ?? -1)),
  }));
  return (index) => {
    for (const group of pending) {
      if (group.last >= index) continue;
      for (const name of group.members) {
        Reflect.deleteProperty(registry, drawnName(name));
        forget?.(name);
      }
    }
    pending = pending.filter((group) => group.last >= index);
  };
}

/**
 * The registry as a member of an env-level `<distinct>` or `<uniq>` reads it: its fellow members as
 * they stood before the group moved or repaired them, and every other column as it is. A settled
 * cell is worked out from all the members, so a member that read a settled one would wait for
 * itself.
 */
export function beforeTheGroup(
  registry: Record<string, Sequence>,
  members: readonly string[],
): Record<string, Sequence> {
  const reads = Object.create(registry) as Record<string, Sequence>;
  for (const key of members.flatMap((name) => [name, drawnName(name)])) {
    const column = registry[key];
    if (column) reads[key] = column;
  }
  return reads;
}
