/**
 * Which rows each branch of a `<switch>` or an `if=` sequence takes, for the streaming engines.
 *
 * A branch's rows are counted from the subject's deck when one plain list decides them, and from
 * the first row of the run when anything else does. The numbers are the same either way — see
 * `stream-domain.ts` — so this file only picks the cheaper road.
 */

import { evaluateIf } from '../expr/evaluate.js';

import type { SequenceBuildOptions } from './build.js';
import { ifBranchValues } from './if-branch-key.js';
import {
  countedPartition,
  type Domain,
  type ParentCapable,
  type Partition,
} from './stream-domain.js';
import { branchCount, branchOf } from './switch-branches.js';
import { sequenceValueAt } from './types.js';
import type { CondBranch, SequenceRegistry, SwitchSpec } from './types.js';

/** The rows of a top-level `<switch>`, by branch. */
export function switchPartition(
  switchSpec: SwitchSpec,
  registry: SequenceRegistry,
  parents: ReadonlyMap<string, ParentCapable>,
  count: number,
  wholeRun: boolean,
): Partition {
  const branch = branchOf(switchSpec);
  const parts = branchCount(switchSpec);
  const subject = parents.get(switchSpec.on);
  if (subject?.plain === true) return sized(subject.split(branch, parts), wholeRun);
  return countedPartition(
    (i) => {
      const seq = registry[switchSpec.on];
      return branch((seq ? sequenceValueAt(seq, i) : undefined) ?? '');
    },
    parts,
    count,
    wholeRun,
  );
}

/** The rows of a `<switch>` written inside a `<case>`: the case's own, split by its subject. */
export function nestedSwitchPartition(
  switchSpec: SwitchSpec,
  over: Domain,
  options: SequenceBuildOptions,
): Partition {
  const branch = branchOf(switchSpec);
  return countedPartition(
    (i) => (over.has(i) ? branch(options.valueAt?.(switchSpec.on, i) ?? '') : -1),
    branchCount(switchSpec),
    options.total ?? 0,
    over.wholeRun,
  );
}

/** The branch each row of an `if=` sequence takes, and the rows of each branch. */
export function conditionalPartition(
  branches: readonly CondBranch[],
  keep: ((i: number) => boolean) | undefined,
  registry: SequenceRegistry,
  parents: ReadonlyMap<string, ParentCapable>,
  count: number,
  wholeRun: boolean,
): { winnerAt: (i: number) => number; domainOfBranch: (k: number) => Domain } {
  const rows = countedPartition(
    (i) =>
      keep && !keep(i)
        ? -1
        : branches.findIndex((b) => b.cond === undefined || evaluateIf(b.cond, registry, i)),
    branches.length,
    count,
    wholeRun,
  );
  const plainValues = (name: string): readonly string[] | undefined => {
    const subject = parents.get(name);
    return subject?.plain === true ? subject.values : undefined;
  };
  return {
    winnerAt: rows.partAt,
    domainOfBranch: (k) => {
      const taken = keep
        ? undefined
        : ifBranchValues(branches, k, plainValues, (name) => registry[name] !== undefined);
      const subject = taken ? parents.get(taken.on) : undefined;
      if (!taken || !subject) return rows.domain(k);
      const partOf = (value: string): number => (taken.values.has(value) ? 0 : -1);
      return { ...subject.split(partOf, 1).domain(0), wholeRun };
    },
  };
}

/** The same parts, dealt whole-run when the column over them takes part in a uniq. */
function sized(rows: Partition, wholeRun: boolean): Partition {
  return { partAt: rows.partAt, domain: (part) => ({ ...rows.domain(part), wholeRun }) };
}
