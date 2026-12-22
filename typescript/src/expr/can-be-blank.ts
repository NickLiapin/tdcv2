/**
 * Can an expression leave its cell empty on some row? Asked by a typed output, before the first
 * row, about a `formula` and about a distribution parameter.
 *
 * Two ways lead there. A column the expression reads is empty on the row: the answer is then
 * empty too, whatever the rest says (`ColumnsRead.empty`). Or the answer is itself an empty text:
 * `Age > 65 ? 'senior' : ''`, and `at` and `join`, which answer so past the end of a list.
 */

import jsep from 'jsep';

import { LIST_TAKING, memberExpressionToName, NEEDS_AN_ELEMENT } from './evaluate.js';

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
    // `prev(X, 700)` answers with 700 where the row before had nothing.
    if (callee === 'prev') return call.arguments.slice(1).some((arg) => reads(arg, columns));
    return call.arguments.some((arg, i) => {
      const list = LIST_TAKING.has(callee) ? nameOf(arg) : undefined;
      if (list === undefined || !columns.list(list)) return reads(arg, columns);
      // `sum` of no elements is 0; `max` of none has no answer, and the cell stays empty.
      return i === 0 && NEEDS_AN_ELEMENT.has(callee) && columns.blank(list);
    });
  }
  return partsOf(node).some((part) => reads(part, columns));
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
    case 'BinaryExpression':
    case 'LogicalExpression': {
      const { left, right } = node as jsep.BinaryExpression;
      return [left, right];
    }
    case 'UnaryExpression':
      return [(node as jsep.UnaryExpression).argument];
    case 'ConditionalExpression': {
      const { test, consequent, alternate } = node as jsep.ConditionalExpression;
      return [test, consequent, alternate];
    }
    case 'ArrayExpression':
      return (node as jsep.ArrayExpression).elements.filter((e) => e !== null);
    default:
      return [];
  }
}
