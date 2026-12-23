/**
 * A list column's elements, beside its joined text.
 *
 * A list cell is stored as text joined with its separator, because that is what a line prints.
 * The list functions of an expression — `sum`, `count`, `at` — want the elements: `sum(Prices)`
 * over the text adds up one string, and `count(Prices)` is 1 whatever the row holds. So a column
 * that can hold a list says so (`Sequence.items`), and those functions read the elements;
 * everything else still reads the text.
 *
 * The rule: a value is a list when the ONE `<gen>` that made the whole of it repeats. A value put
 * together from several parts is a text. In a column where one branch or `<case>` makes a list and
 * another a single value, the single value is a list of one — whatever commas it holds.
 *
 * A per-row pool's fields carry their exact elements from the table itself (see `row-pool.ts`).
 * A `repeat=` column can only split its own text — an element holding its separator is two
 * elements here, as it always was in a printed list.
 */

import { parseRepeat, splitCell } from './repeat.js';
import {
  sequenceValueAt,
  type CasePart,
  type CaseSpec,
  type CondBranch,
  type GenSpec,
  type MixSpec,
  type Sequence,
  type SequenceItem,
  type SequenceSpec,
  type SwitchSpec,
} from './types.js';

/** What joins the list a row holds; `undefined` when the row holds a single value. */
export type Separator = string | undefined;

/** The separator a generator joins its list with; `undefined` when it makes one value. */
export function listSeparator(gen: GenSpec): Separator {
  return parseRepeat(gen.attrs)?.separator;
}

/** The elements in a cell. An empty cell, or none, is an empty list. */
export function itemsOfCell(cell: string | undefined, separator: Separator): readonly string[] {
  if (cell === undefined || cell === '') return [];
  return separator === undefined ? [cell] : splitCell(cell, separator);
}

/** `seq` with its elements beside it, each row's list cut at the separator that row has. */
export function withItems(seq: Sequence, separatorAt: (row: number) => Separator): Sequence {
  return { ...seq, items: (row) => itemsOfCell(sequenceValueAt(seq, row), separatorAt(row)) };
}

/** `seq`, a column `gen` alone made, with its elements beside it when `gen` repeats. */
export function withGenItems(gen: GenSpec | undefined, seq: Sequence): Sequence {
  const separator = gen && listSeparator(gen);
  return separator === undefined || seq.items ? seq : withItems(seq, () => separator);
}

/** The generator that makes the whole of a composed sequence's own value, when there is just one. */
export function soleItem(items: readonly SequenceItem[]): GenSpec | undefined {
  const [first, ...more] = items.filter((item) => item.kind === 'gen' || item.kind === 'text');
  return first?.kind === 'gen' && more.length === 0 ? first.gen : undefined;
}

/** Is `part` the whole of its case's value? A `<data>` with no text adds nothing to it. */
export function isSolePart(spec: CaseSpec, part: CasePart): boolean {
  return (
    part.kind !== 'data' &&
    spec.parts.every((other) => other === part || (other.kind === 'data' && other.text === ''))
  );
}

/** Can a row this case fills hold a list? */
export function caseHoldsList(spec: CaseSpec): boolean {
  const part = spec.parts.find((p) => p.kind !== 'data');
  if (!part || !isSolePart(spec, part)) return false;
  if (part.kind === 'gen') return listSeparator(part.gen) !== undefined;
  return part.kind === 'mix' ? mixHoldsList(part.mixSpec) : switchHoldsList(part.switchSpec);
}

export function mixHoldsList(spec: MixSpec): boolean {
  return spec.cases.some(caseHoldsList);
}

export function switchHoldsList(spec: SwitchSpec): boolean {
  return (
    spec.entries.some((entry) => caseHoldsList(entry.value)) ||
    (spec.fallback !== undefined && caseHoldsList(spec.fallback))
  );
}

export function branchesHoldList(branches: readonly CondBranch[]): boolean {
  return branches.some((branch) => listSeparator(branch.gen) !== undefined);
}

/** Can a row of this sequence's own value be a list? Its named fields are asked one by one. */
export function specHoldsList(spec: SequenceSpec): boolean {
  const gen = spec.gen ?? (spec.items && soleItem(spec.items));
  if (gen) return listSeparator(gen) !== undefined;
  if (spec.conditional) return branchesHoldList(spec.conditional);
  if (spec.mixSpec) return mixHoldsList(spec.mixSpec);
  return spec.switchSpec !== undefined && switchHoldsList(spec.switchSpec);
}
