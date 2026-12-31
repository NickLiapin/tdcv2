/**
 * Can an expression leave its cell empty on some row? Asked by a typed output, before the first
 * row, about a `formula` and about a distribution parameter.
 *
 * Two ways lead there. A column the expression reads is empty on the row: the answer is then
 * empty too, whatever the rest says (`ColumnsRead.empty`) — unless `is_empty()` asked first, as
 * `is_empty(Age) ? 0 : Age` does. Or the answer is itself an empty text:
 * `Age > 65 ? 'senior' : ''`, and `at` and `join`, which answer so past the end of a list.
 */

import type jsep from 'jsep';

import { chainOf, isBinary, isTernary } from './chain.js';
import {
  asksAboutCell,
  LIST_TAKING,
  memberExpressionToName,
  NEEDS_AN_ELEMENT,
} from './evaluate.js';
import { parseExpression } from './parse.js';

export interface ExpressionColumns {
  /** Can the column of this name be empty? A word that is no column cannot. */
  readonly blank: (name: string) => boolean;
  /** Does the column hold a list? The list functions read its elements, not its text. */
  readonly list: (name: string) => boolean;
}

/** Can a column that `expr` reads be empty on some row? */
export function readsBlank(expr: string, columns: ExpressionColumns): boolean {
  return reads(parseExpression(expr), columns);
}

/** The same, or can the answer itself be an empty text? */
export function expressionCanBeBlank(expr: string, columns: ExpressionColumns): boolean {
  const node = parseExpression(expr);
  return reads(node, columns) || answersEmpty(node);
}

function reads(node: jsep.Expression, columns: ExpressionColumns): boolean {
  const name = nameOf(node);
  if (name !== undefined) {
    // `Gender.Male` asks whether the column Gender holds Male, so it reads Gender.
    const dot = name.indexOf('.');
    return columns.blank(name) || (dot > 0 && columns.blank(name.slice(0, dot)));
  }
  if (node.type === 'CallExpression') {
    const call = node as jsep.CallExpression;
    const callee = nameOf(call.callee) ?? '';
    if (asksAboutCell(callee, call.arguments)) return false;
    // `prev(X, 700)` answers with 700 where the row before had nothing.
    if (callee === 'prev') return call.arguments.slice(1).some((arg) => reads(arg, columns));
    const listNamed = (arg: jsep.Expression): string | undefined => {
      const list = LIST_TAKING.has(callee) ? nameOf(arg) : undefined;
      return list !== undefined && columns.list(list) ? list : undefined;
    };
    if (call.arguments.some((arg) => listNamed(arg) === undefined && reads(arg, columns))) {
      return true;
    }
    // `sum` of no elements is 0; `max` of none has no answer, and the cell stays empty.
    return (
      NEEDS_AN_ELEMENT.has(callee) &&
      call.arguments.every((arg) => {
        const list = listNamed(arg);
        return list !== undefined && columns.blank(list);
      })
    );
  }
  if (isTernary(node)) {
    let rest: jsep.Expression = node;
    let seen: readonly string[] = [];
    for (; isTernary(rest); rest = rest.alternate) {
      const { test, consequent } = rest;
      if (reads(test, without(columns, seen))) return true;
      if (reads(consequent, without(columns, joined(seen, filledWhen(test, true))))) return true;
      seen = joined(seen, filledWhen(test, false));
    }
    return reads(rest, without(columns, seen));
  }
  if (isBinary(node)) {
    const { first, operators } = chainOf(node);
    if (reads(first, columns)) return true;
    let known = filledBy(first);
    for (const { operator, right } of operators) {
      // The right side of these two is read only when the left has not settled the answer.
      const filled = operator === '&&' ? known.held : operator === '||' ? known.failed : [];
      if (reads(right, without(columns, filled))) return true;
      known = filledAfter(known, operator, right);
    }
    return false;
  }
  return partsOf(node).some((part) => reads(part, columns));
}

/** The cells that hold something on a row where a test came out true, and where it came out false. */
interface Filled {
  readonly held: readonly string[];
  readonly failed: readonly string[];
}

const filledBy = (test: jsep.Expression): Filled => ({
  held: filledWhen(test, true),
  failed: filledWhen(test, false),
});

/** The same for `test && right` and `test || right`; no other operator says anything of a cell. */
function filledAfter(test: Filled, operator: string, right: jsep.Expression): Filled {
  return {
    held: operator === '&&' ? joined(test.held, filledWhen(right, true)) : [],
    failed: operator === '||' ? joined(test.failed, filledWhen(right, false)) : [],
  };
}

/** Each cell once: a long expression asks about the same few columns again and again. */
function joined(known: readonly string[], more: readonly string[]): readonly string[] {
  const fresh = more.filter((cell) => !known.includes(cell));
  return fresh.length === 0 ? known : [...known, ...fresh];
}

/** The cells that hold something on a row where `test` came out as `held`. */
function filledWhen(test: jsep.Expression, held: boolean): readonly string[] {
  if (test.type === 'UnaryExpression') {
    const { operator, argument } = test as jsep.UnaryExpression;
    return operator === '!' ? filledWhen(argument, !held) : [];
  }
  if (isBinary(test)) {
    const wanted = held ? '&&' : '||';
    let cells: readonly string[] = [];
    let rest: jsep.Expression = test;
    for (; isBinary(rest); rest = rest.left) {
      // Any other operator says nothing of the cells below it.
      if (rest.operator !== wanted) return cells;
      cells = joined(cells, filledWhen(rest.right, held));
    }
    return joined(cells, filledWhen(rest, held));
  }
  if (held || test.type !== 'CallExpression') return [];
  const { callee, arguments: args } = test as jsep.CallExpression;
  const cell = args[0] && asksAboutCell(nameOf(callee) ?? '', args) ? nameOf(args[0]) : undefined;
  return cell === undefined ? [] : [cell];
}

/** The columns as they stand where these cells hold something, and the records they are of. */
function without(columns: ExpressionColumns, filled: readonly string[]): ExpressionColumns {
  if (filled.length === 0) return columns;
  const holds = (name: string): boolean =>
    filled.some((cell) => cell === name || cell.startsWith(`${name}.`));
  return { ...columns, blank: (name) => !holds(name) && columns.blank(name) };
}

/** Is the value this expression hands back an empty text on some row? */
function answersEmpty(node: jsep.Expression): boolean {
  if (node.type === 'Literal') return (node as jsep.Literal).value === '';
  if (isTernary(node)) {
    let rest: jsep.Expression = node;
    for (; isTernary(rest); rest = rest.alternate) if (answersEmpty(rest.consequent)) return true;
    return answersEmpty(rest);
  }
  if (node.type !== 'CallExpression') return false;
  const call = node as jsep.CallExpression;
  const callee = nameOf(call.callee);
  if (callee === 'prev') return call.arguments.slice(1).some(answersEmpty);
  return callee === 'at' || callee === 'join';
}

/** The column a node names, `Age` or `Doctor.age`; undefined for every other node. */
function nameOf(node: jsep.Expression): string | undefined {
  if (node.type === 'Identifier') return (node as jsep.Identifier).name;
  if (node.type !== 'MemberExpression') return undefined;
  return memberExpressionToName(node as jsep.MemberExpression);
}

function partsOf(node: jsep.Expression): readonly jsep.Expression[] {
  switch (node.type) {
    case 'UnaryExpression':
      return [(node as jsep.UnaryExpression).argument];
    case 'ArrayExpression':
      return (node as jsep.ArrayExpression).elements.filter((e) => e !== null);
    default:
      return [];
  }
}
