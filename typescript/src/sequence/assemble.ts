/**
 * Placing produced values back onto the full row range.
 *
 * A child sequence only generates values for the rows its `parent` selected, so
 * the builder works with a compacted array plus the list of rows those values
 * belong to. These helpers are that bookkeeping: which rows apply, and how the
 * dense values go back over `count` rows with the filtered ones left `undefined`. Extracted from build.ts
 * (the in-RAM bulk builder) so that file stays focused; pure, with no
 * dependency back on it.
 */

import { drawnName, parentColumn } from './drawn-values.js';
import type { Sequence, SequenceRegistry, SequenceSpec } from './types.js';
import { sequenceValueAt } from './types.js';

/**
 * The rows a sequence builds, in the order of the file. A row's place in this list is its number
 * in the group — what a deck deals by, a counter counts by, a walk steps by — and the streaming
 * engines count the same rows to the same number (`stream-domain.ts`). It never depends on the
 * rows below, so a longer run only extends the list.
 */
export function rowsIn(mask: readonly boolean[]): number[] {
  const rows: number[] = [];
  for (let i = 0; i < mask.length; i++) if (mask[i]) rows.push(i);
  return rows;
}

/**
 * Spread `produced` over `count` rows, value i landing on row `rows[i]`. The
 * rows a sequence does not apply to stay `undefined`, which is what makes a
 * child render as empty rather than as a shifted neighbour's value.
 */
export function assembleAt(
  name: string,
  rows: readonly number[],
  produced: readonly string[],
  count: number,
): Sequence {
  const values: (string | undefined)[] = new Array<string | undefined>(count).fill(undefined);
  for (let i = 0; i < rows.length; i++) {
    const row = rows[i];
    if (row !== undefined) values[row] = produced[i];
  }
  return { name, values };
}

/**
 * Which rows a sequence applies to. No `parent` → every row. `parent="Name"` →
 * rows where the parent produced anything. `parent="Name.value"` → rows where
 * the parent DREW exactly that value (see `parentColumn`).
 */
export function computeParentMask(
  spec: SequenceSpec,
  registry: SequenceRegistry,
  count: number,
): boolean[] {
  if (!spec.parent) {
    return new Array<boolean>(count).fill(true);
  }
  const dotIdx = spec.parent.indexOf('.');
  const parentName = dotIdx < 0 ? spec.parent : spec.parent.slice(0, dotIdx);
  const parentValue = dotIdx < 0 ? undefined : spec.parent.slice(dotIdx + 1);

  const parentSeq = parentColumn(registry, parentName);
  if (!parentSeq) {
    throw new Error(
      `sequence "${spec.name}" references unknown parent "${parentName}". ` +
        'Parent sequences must be declared before their children.',
    );
  }

  if (parentValue === undefined) {
    // Bare-name parent: apply to every row where the parent produced any value.
    return parentSeq.values.map((v) => v !== undefined);
  }
  return parentSeq.values.map((v) => v === parentValue);
}

/**
 * `parent=` as a question about one row, for a column computed a row at a time.
 *
 * `computeParentMask` answers for the whole column at once and reads the parent's
 * stored values, which a lazy column does not have. A formula — in memory or on the
 * streaming path — and a date offset are computed row by row, so they ask here. The
 * answer is the mask's, row for row: the parent produced exactly this value, or, for a
 * bare `parent="Name"`, any value at all.
 *
 * Undefined when the sequence has no parent, so the caller pays nothing for the
 * common case.
 */
export function parentRowFilter(
  spec: SequenceSpec,
  registry: SequenceRegistry,
): ((i: number) => boolean) | undefined {
  if (!spec.parent) return undefined;
  const dotIdx = spec.parent.indexOf('.');
  const parentName = dotIdx < 0 ? spec.parent : spec.parent.slice(0, dotIdx);
  const parentValue = dotIdx < 0 ? undefined : spec.parent.slice(dotIdx + 1);
  if (!parentColumn(registry, parentName)) {
    throw new Error(
      `sequence "${spec.name}" references unknown parent "${parentName}". ` +
        'Parent sequences must be declared before their children.',
    );
  }
  // The parent is looked up at the row, not here: on the streaming path a `<distinct>` or
  // `<uniq>` group above replaces its members' columns once every column has been built.
  const drawn = drawnName(parentName);
  const parentAt = (i: number): string | undefined => {
    const parentSeq = registry[drawn] ?? registry[parentName];
    return parentSeq ? sequenceValueAt(parentSeq, i) : undefined;
  };
  return parentValue === undefined
    ? (i) => parentAt(i) !== undefined
    : (i) => parentAt(i) === parentValue;
}
