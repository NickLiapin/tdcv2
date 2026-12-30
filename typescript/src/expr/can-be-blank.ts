/**
 * Can an expression leave its cell empty on some row? Asked by a typed output, before the first
 * row, about a `formula` and about a distribution parameter.
 *
 * Two ways lead there. A column the expression reads is empty on the row: the answer is then
 * empty too, whatever the rest says (`ColumnsRead.empty`) — unless `is_empty()` asked first, as
 * `is_empty(Age) ? 0 : Age` does. Or the answer is itself an empty text:
 * `Age > 65 ? 'senior' : ''`, and `at` and `join`, which answer so past the end of a list.
 */

import jsep from 'jsep';

import {
  asksAboutCell,
  LIST_TAKING,
  memberExpressionToName,
  NEEDS_AN_ELEMENT,
} from './evaluate.js';

export interface ExpressionColumns {
  /** Can the column of this name be empty? A word that is no column cannot. */
  readonly blank: (name: string) => boolean;
  /** Does the column hold a list? The list functions read its elements, not its text. */
  readonly list: (name: string) => boolean;
}

/** Can a column that `expr` reads be empty on some row? */
export function readsBlank(expr: string, columns: ExpressionColumns): boolean {
  return reads(jsep(expr), columns);
}

/** The same, or can the answer itself be an empty text? */
export function expressionCanBeBlank(expr: string, columns: ExpressionColumns): boolean {
  const node = jsep(expr);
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
  if (node.type === 'ConditionalExpression') {
    const { test, consequent, alternate } = node as jsep.ConditionalExpression;
    return (
      reads(test, columns) ||
      reads(consequent, without(columns, filledWhen(test, true))) ||
      reads(alternate, without(columns, filledWhen(test, false)))
    );
  }
  if (isBinary(node)) {
    const { operator, left, right } = node;
    // The right side of these two is read only when the left has not settled the answer.
    const known = operator === '&&' || operator === '||' ? filledWhen(left, operator === '&&') : [];
    return reads(left, columns) || reads(right, without(columns, known));
  }
  return partsOf(node).some((part) => reads(part, columns));
}

/** `&&` and `||` have a node type of their own in some versions of the parser. */
const isBinary = (node: jsep.Expression): node is jsep.BinaryExpression =>
  node.type === 'BinaryExpression' || node.type === 'LogicalExpression';

/** The cells that hold something on a row where `test` came out as `held`. */
function filledWhen(test: jsep.Expression, held: boolean): readonly string[] {
  if (test.type === 'UnaryExpression') {
    const { operator, argument } = test as jsep.UnaryExpression;
    return operator === '!' ? filledWhen(argument, !held) : [];
  }
  if (isBinary(test)) {
    const { operator, left, right } = test;
    if (operator !== (held ? '&&' : '||')) return [];
    return [...filledWhen(left, held), ...filledWhen(right, held)];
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
  if (node.type === 'ConditionalExpression') {
    const { consequent, alternate } = node as jsep.ConditionalExpression;
    return answersEmpty(consequent) || answersEmpty(alternate);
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
