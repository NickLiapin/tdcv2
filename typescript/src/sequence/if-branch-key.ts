/**
 * Which `if=` branches are a single value's rows — the subset a `<switch>` case
 * keyed on one value, or `parent="G.Male"`, names.
 *
 * Such a branch can be numbered a row at a time, by the row's rank in the
 * subject's deck, so a share inside it is exact on every engine and still
 * streams. Every other branch's rows are an intersection or a union the
 * streaming engines cannot number; a share there is counted in row order by the
 * in-memory engine, and the router sends the config to it.
 *
 * The in-memory engine, the streaming engine and the router all ask this one
 * function, so they cannot disagree about which branch is which.
 */

import jsep from 'jsep';

import { evaluateInScope, memberExpressionToName } from '../expr/evaluate.js';
// Registers `in`; jsep's operator table is module state.
import '../expr/operators.js';
import { advancedRegexHasWeightedChoice } from '../generators/advanced-regex.js';

import type { CondBranch, GenSpec } from './types.js';

/** The column a branch tests and the one value of it whose rows the branch takes. */
export interface BranchKey {
  readonly on: string;
  readonly key: string;
}

/**
 * The value branch `k` is keyed on, or `undefined` when its rows are not one
 * value's rows.
 *
 * Branch `k` and every branch before it must each test ONE column — the same
 * one for all of them — against literals and bare words only: `G == 'Male'`,
 * `G === Male`, `G.Male`, `G != 'Female'`. No function call, no second column.
 * That column must be a list whose values `valuesOf` knows. The branch then
 * takes the values for which no earlier condition holds and its own does; those
 * are found by asking the conditions themselves, so every operator keeps its
 * meaning (`'1' == '01'` is true). Exactly one value, listed once, makes the
 * branch rankable.
 *
 * `isColumn` says which names are columns rather than bare words. Callers pass
 * the columns declared before this one, as the in-memory engine sees them when
 * it evaluates the conditions.
 */
export function ifBranchKey(
  branches: readonly CondBranch[],
  k: number,
  valuesOf: (column: string) => readonly string[] | undefined,
  isColumn: (name: string) => boolean,
): BranchKey | undefined {
  // A built-in (`_count`, `_first` …) changes from row to row like any column.
  const columnLike = (name: string): boolean => name.startsWith('_') || isColumn(name);
  let on: string | undefined;
  for (let j = 0; j <= k; j++) {
    const subject = conditionSubject(branches[j]?.cond, columnLike);
    if (subject === undefined || (on !== undefined && subject !== on)) return undefined;
    on = subject;
  }
  // A compound's field (`P.g`) is not a parent the streaming engines can rank by,
  // while the in-memory engine keeps a layout for it: ranking it here would make
  // the two engines deal the branch differently. It stays a whole-run branch.
  if (on === undefined || on.includes('.')) return undefined;
  const values = valuesOf(on);
  if (values === undefined) return undefined;

  const column = on;
  const taken = new Set<string>();
  for (const value of values) {
    const scope = (name: string): string | undefined => (name === column ? value : undefined);
    let winner = -1;
    try {
      for (let j = 0; j <= k && winner < 0; j++) {
        if (evaluateInScope(branches[j]?.cond ?? '', scope)) winner = j;
      }
    } catch {
      // A condition that fails on a value (`G % 0 == 1`) fails on the rows too,
      // where the error is reported; here it only means "not one value's rows".
      return undefined;
    }
    if (winner === k) taken.add(value);
  }
  if (taken.size !== 1) return undefined;
  const [key] = taken;
  // A value listed twice is two sub-populations, each ranked from zero.
  if (key === undefined || values.indexOf(key) !== values.lastIndexOf(key)) return undefined;
  return { on: column, key };
}

/** The one column a condition reads, or `undefined` when it reads none, several, or calls a function. */
function conditionSubject(
  cond: string | undefined,
  isColumn: (name: string) => boolean,
): string | undefined {
  if (cond === undefined) return undefined;
  let node: jsep.Expression;
  try {
    node = jsep(cond);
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
      const bin = node as jsep.BinaryExpression;
      return collectColumns(bin.left, isColumn, out) && collectColumns(bin.right, isColumn, out);
    }
    case 'UnaryExpression':
      return collectColumns((node as jsep.UnaryExpression).argument, isColumn, out);
    default:
      return false;
  }
}

/**
 * Does this branch's generator declare a share — a quota whose denominator has
 * to be the branch's own rows? `percent=`, or a weighted choice in an
 * advanced_regex.
 */
export function genCarriesShare(gen: GenSpec): boolean {
  return genCarriesPercent(gen) || genHasWeightedChoice(gen);
}

/** `percent=` on the generator — the share the streaming engines refuse over a subset they cannot number. */
export function genCarriesPercent(gen: GenSpec): boolean {
  return (gen.attrs['percent'] ?? '').trim() !== '';
}

/** A weighted choice `(?%{…})` in an advanced_regex. */
export function genHasWeightedChoice(gen: GenSpec): boolean {
  return gen.type === 'advanced_regex' && advancedRegexHasWeightedChoice(gen.attrs['value'] ?? '');
}
