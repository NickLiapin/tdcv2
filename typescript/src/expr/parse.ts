/**
 * How an expression is read, everywhere it is: `parseExpression`, and never `jsep` itself.
 *
 * There is a hard ceiling on nesting. Expression parsers recurse per `(` — here and in every port
 * — so a generated `((((…))))` is a stack overflow waiting for the deepest parser to find it (and
 * two of the five abort on overflow). Real expressions nest a handful. The scan is linear and
 * quote-aware, so a paren inside a string literal does not count. The same scan lives in the other
 * four implementations.
 */

import jsep from 'jsep';

// `in` and the rest of what jsep does not know by itself.
import './operators.js';

const MAX_EXPR_NESTING = 32;

const SIGNS = '!-+~';

/**
 * How deep the expression goes. A level is a bracket, the middle of `? :`, and every sign after
 * the first in a row of them, `!!!V`. Terms side by side are not nested, however many there are,
 * and neither is a `? :` after another one's colon.
 */
function nestingOf(expr: string): number {
  /** The levels each bracket and each `?` still open has added. */
  const open: number[] = [];
  let depth = 0;
  let deepest = 0;
  let signs = 0;
  let inString: string | undefined;
  let escaped = false;
  for (const ch of expr) {
    if (escaped) {
      escaped = false;
      continue;
    }
    if (inString !== undefined) {
      if (ch === '\\') escaped = true;
      else if (ch === inString) inString = undefined;
      continue;
    }
    if (ch.trim() === '') continue;
    if (SIGNS.includes(ch)) {
      signs += 1;
      deepest = Math.max(deepest, depth + signs - 1);
      continue;
    }
    if (ch === "'" || ch === '"') inString = ch;
    else if (ch === '(' || ch === '[' || ch === '?') {
      const levels = Math.max(1, signs);
      open.push(levels);
      depth += levels;
      deepest = Math.max(deepest, depth);
    } else if (ch === ')' || ch === ']' || ch === ':') depth -= open.pop() ?? 0;
    signs = 0;
  }
  return deepest;
}

/** What is wrong with an expression past the ceiling; TDC100 says it. */
export const TOO_DEEP = `nests deeper than ${String(MAX_EXPR_NESTING)} levels`;

export const isTooDeep = (expr: string): boolean => nestingOf(expr) > MAX_EXPR_NESTING;

/** The expression as a tree. Throws on text that is none, and on what nests past the ceiling. */
export function parseExpression(expr: string): jsep.Expression {
  if (isTooDeep(expr)) throw new Error(TOO_DEEP);
  // jsep reads over a separator before the first expression, and only when no space precedes it.
  const at = expr.search(/\S/);
  const first = expr.charAt(at);
  if (first === ',' || first === ';')
    throw new Error(`Unexpected "${first}" at character ${String(at)}`);
  return jsep(expr);
}
