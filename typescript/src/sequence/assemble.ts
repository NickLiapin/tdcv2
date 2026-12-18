/**
 * Placing produced values back onto the full row range.
 *
 * A child sequence only generates values for the rows its `parent` selected, so
 * the builder works with a compacted array plus the list of rows those values
 * belong to. These three helpers are that bookkeeping: which rows apply, in
 * what ORDER the child builds them, and how the dense values go back over
 * `count` rows with the filtered ones left `undefined`. Extracted from build.ts
 * (the in-RAM bulk builder) so that file stays focused; pure, with no
 * dependency back on it.
 */

import type { ExactLayout } from './per-row.js';
import type { Sequence, SequenceRegistry, SequenceSpec } from './types.js';
import { sequenceValueAt } from './types.js';

/**
 * The rows a sequence builds, and the population index of each.
 *
 * For an unparented column that is simply every row, each its own index. For a
 * child it is the rows the parent selected, in row order, each numbered by its
 * RANK in the parent's deck — the number the streaming engine hands the same
 * cell, and one that does not move when the run grows. Numbering a child by its
 * ordinal among the matching rows instead would agree with nothing: a `<mix>`
 * under `parent="Gender.M"`, or a text column under one, would deal its own deck
 * over a different numbering and land every value on the wrong row.
 *
 * `pops` is left out when the parent kept no deck — a bare `parent="Name"` with no
 * value, or a parent the streaming engine would refuse as a parent anyway — and
 * the child is then numbered by its ordinal in row order, which a longer run only
 * extends.
 */
export function orderedRows(
  spec: SequenceSpec,
  mask: readonly boolean[],
  layouts: ReadonlyMap<string, ExactLayout> | undefined,
): { rows: number[]; pops?: number[] } {
  const rows: number[] = [];
  for (let i = 0; i < mask.length; i++) if (mask[i]) rows.push(i);

  const dot = spec.parent?.indexOf('.') ?? -1;
  if (spec.parent === undefined || dot < 0) return { rows };
  const plan = layouts?.get(spec.parent.slice(0, dot));
  if (!plan?.values.includes(spec.parent.slice(dot + 1))) return { rows };
  const pops = subsetRanks(rows, plan);
  return pops ? { rows, pops } : { rows };
}

/**
 * Drop the decks a compound's fields were dealt from once `<distinct>` or
 * `uniq="true"` has rearranged them: a deck no longer says which row holds which
 * value, so a `<switch on="P.g">` must not be numbered by it. The streaming
 * engines never advertise such a field as a parent either (`advertiseFields`).
 */
export function forgetFieldLayouts(
  spec: SequenceSpec,
  fieldNames: Iterable<string>,
  layouts: Map<string, ExactLayout> | undefined,
): void {
  if (!layouts || (!spec.distinctGroups && spec.uniq !== true)) return;
  for (const name of fieldNames) layouts.delete(`${spec.name}.${name}`);
}

/** Each row's rank in a deck, or undefined when the deck never dealt one of them. */
export function subsetRanks(rows: readonly number[], plan: ExactLayout): number[] | undefined {
  const pops = new Array<number>(rows.length);
  for (let k = 0; k < rows.length; k++) {
    const rank = plan.rankByRow.get(rows[k] ?? -1);
    if (rank === undefined) return undefined;
    pops[k] = rank;
  }
  return pops;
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
 * the parent produced exactly that value.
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

  const parentSeq = registry[parentName];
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
  const parentSeq = registry[parentName];
  if (!parentSeq) {
    throw new Error(
      `sequence "${spec.name}" references unknown parent "${parentName}". ` +
        'Parent sequences must be declared before their children.',
    );
  }
  return parentValue === undefined
    ? (i) => sequenceValueAt(parentSeq, i) !== undefined
    : (i) => sequenceValueAt(parentSeq, i) === parentValue;
}
