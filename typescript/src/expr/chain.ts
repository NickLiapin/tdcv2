/**
 * `a + b + c` and `x ? 1 : y ? 2 : 3` as lists of what is written, not as trees to climb down.
 *
 * Both are flat to the eye and deep in the tree: the parser hangs every term under the next one,
 * and every `? :` under the one before. A walk that calls itself for each of them takes a stack
 * frame per term, and a sum of three thousand ends the process. So a walk goes along the chain in
 * a loop and calls itself only for what is really inside: a bracket, an argument, the middle of
 * `? :` — and `parse.ts` limits how deep those go.
 */

import type jsep from 'jsep';

/** `&&` and `||` have a node type of their own in some versions of the parser. */
export const isBinary = (node: jsep.Expression): node is jsep.BinaryExpression =>
  node.type === 'BinaryExpression' || node.type === 'LogicalExpression';

export const isTernary = (node: jsep.Expression): node is jsep.ConditionalExpression =>
  node.type === 'ConditionalExpression';

/** `a + b - c`: the first term, and the operators in the order they are worked out. */
export interface Chain {
  readonly first: jsep.Expression;
  /** `a + b`, then `… - c`; the right side of each is the term it brings in. */
  readonly operators: readonly jsep.BinaryExpression[];
}

export function chainOf(last: jsep.BinaryExpression): Chain {
  const operators = [last];
  let first = last.left;
  for (; isBinary(first); first = first.left) operators.push(first);
  return { first, operators: operators.reverse() };
}

/**
 * Every node of an expression, in the order it is written; `visit` answers true for one that is
 * not to be looked into. The name of a function being called is no node of its own.
 */
export function eachNode(
  ast: jsep.Expression,
  visit: (node: jsep.Expression) => boolean | undefined,
): void {
  const left: unknown[] = [ast];
  while (left.length > 0) {
    const next = left.pop();
    if (typeof next !== 'object' || next === null) continue;
    if (!Array.isArray(next) && visit(next as jsep.Expression) === true) continue;
    for (const [key, child] of Object.entries(next).reverse()) {
      if (key !== 'callee' || (child as jsep.Expression).type !== 'Identifier') left.push(child);
    }
  }
}

/** The names of `Doctor.address.city`; undefined for what is not a dotted name. */
export function pathOf(node: jsep.Expression): readonly jsep.Identifier[] | undefined {
  const names: jsep.Identifier[] = [];
  let rest = node;
  while (rest.type === 'MemberExpression') {
    const { computed, object, property } = rest as jsep.MemberExpression;
    if (computed || property.type !== 'Identifier') return undefined;
    names.push(property as jsep.Identifier);
    rest = object;
  }
  if (rest.type !== 'Identifier') return undefined;
  return [...names, rest as jsep.Identifier].reverse();
}
