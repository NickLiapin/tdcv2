/**
 * Which `if=` branches are decided by the values of one list.
 *
 * `<gen if="G == 'Male'">` takes the rows a `<case is="Male">` would, and `if="G != 'a'"` the
 * rows of `is="b|c"`. Such a branch's rows are counted from the subject's deck, one window at a
 * time, which is what lets a run split over `--jobs` start in the middle. Every other branch —
 * a condition on two columns, on a number, a function call — has its rows counted from the
 * first one. Both give the same numbers; only the cost differs.
 */

import type jsep from 'jsep';

import { chainOf } from '../expr/chain.js';
import { evaluateInScope, memberExpressionToName } from '../expr/evaluate.js';
import { parseExpression } from '../expr/parse.js';

import type { CondBranch } from './types.js';

/** The column that decides a branch, and the values of it whose rows the branch takes. */
export interface BranchValues {
  readonly on: string;
  readonly values: ReadonlySet<string>;
}

/**
 * The values branch `k` takes, or `undefined` when no single list decides it.
 *
 * Branch `k` and every branch before it must each test ONE column — the same
 * one for all of them — against literals and bare words only: `G == 'Male'`,
 * `G === Male`, `G.Male`, `G != 'Female'`. No function call, no second column.
 * A branch with no `if=` tests nothing and takes what the ones before it left.
 * The column must be a list whose values `valuesOf` knows. The branch then
 * takes the values for which no earlier condition holds and its own does; those
 * are found by asking the conditions themselves, so every operator keeps its
 * meaning (`'1' == '01'` is true).
 *
 * `isColumn` says which names are columns rather than bare words: the columns
 * declared before this one.
 */
export function ifBranchValues(
  branches: readonly Pick<CondBranch, 'cond'>[],
  k: number,
  valuesOf: (column: string) => readonly string[] | undefined,
  isColumn: (name: string) => boolean,
): BranchValues | undefined {
  // A built-in (`_count`, `_first` …) changes from row to row like any column.
  const columnLike = (name: string): boolean => name.startsWith('_') || isColumn(name);
  let on: string | undefined;
  for (let j = 0; j <= k; j++) {
    if (branches[j]?.cond === undefined) continue;
    const subject = conditionSubject(branches[j]?.cond, columnLike);
    if (subject === undefined || (on !== undefined && subject !== on)) return undefined;
    on = subject;
  }
  if (on === undefined) return undefined;
  const values = valuesOf(on);
  if (values === undefined) return undefined;

  const column = on;
  const taken = new Set<string>();
  for (const value of new Set(values)) {
    const scope = (name: string): string | undefined => (name === column ? value : undefined);
    let winner = -1;
    try {
      for (let j = 0; j <= k && winner < 0; j++) {
        const cond = branches[j]?.cond;
        if (cond === undefined || evaluateInScope(cond, scope)) winner = j;
      }
    } catch {
      // A condition that fails on a value (`G % 0 == 1`) fails on the rows too,
      // where the error is reported.
      return undefined;
    }
    if (winner === k) taken.add(value);
  }
  return { on: column, values: taken };
}

/** The one column a condition reads, or `undefined` when it reads none, several, or calls a function. */
function conditionSubject(
  cond: string | undefined,
  isColumn: (name: string) => boolean,
): string | undefined {
  if (cond === undefined) return undefined;
  let node: jsep.Expression;
  try {
    node = parseExpression(cond);
  } catch {
    return undefined;
  }
  const columns = new Set<string>();
  if (!collectColumns(node, isColumn, columns) || columns.size !== 1) return undefined;
  const [only] = columns;
  return only;
}

/**
 * Add every column `node` reads to `out`. False for anything but literals, names,
 * dotted names and operators — a function call, a list, a ternary.
 *
 * A dotted name is a column of its own when one is declared by that name (a
 * compound's field); otherwise it is `Base.Value`, which reads `Base`.
 */
function collectColumns(
  node: jsep.Expression,
  isColumn: (name: string) => boolean,
  out: Set<string>,
): boolean {
  switch (node.type) {
    case 'Literal':
      return true;
    case 'Identifier': {
      const name = (node as jsep.Identifier).name;
      if (isColumn(name)) out.add(name);
      return true;
    }
    case 'MemberExpression': {
      let name: string;
      try {
        name = memberExpressionToName(node as jsep.MemberExpression);
      } catch {
        return false;
      }
      const base = name.slice(0, name.indexOf('.'));
      if (isColumn(name)) out.add(name);
      else if (isColumn(base)) out.add(base);
      return true;
    }
    case 'BinaryExpression':
    case 'LogicalExpression': {
      const { first, operators } = chainOf(node as jsep.BinaryExpression);
      return [first, ...operators.map((bin) => bin.right)].every((part) =>
        collectColumns(part, isColumn, out),
      );
    }
    case 'UnaryExpression':
      return collectColumns((node as jsep.UnaryExpression).argument, isColumn, out);
    default:
      return false;
  }
}
