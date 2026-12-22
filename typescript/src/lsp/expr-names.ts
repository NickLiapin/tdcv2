/**
 * The names an expression reads, and where each one is written.
 *
 * The parser every condition goes through reports no positions, so an editor that has to change a
 * name inside `if="Gender == 'Male' && Age > 18"` could only search the text — and would then
 * rewrite the word inside the quotes too. This is the SAME parser with one method extended to
 * remember where an identifier began: what is a name, a quoted text, a function or a number is
 * decided by the parser and by nothing here.
 */

import jsep from 'jsep';

// `in` is an operator here as it is for the evaluator; without it `A in [x]` does not parse.
import '../expr/operators.js';

/** One name of a dotted path, and its offset in the expression. */
export interface PathPart {
  readonly name: string;
  readonly at: number;
}

/** The part of jsep's parser this extends. The library exports the class and does not type it. */
interface Parser {
  readonly index: number;
  gobbleIdentifier(): jsep.Identifier;
  parse(): jsep.Expression;
}

const { Jsep } = jsep as unknown as { readonly Jsep: new (expr: string) => Parser };

class LocatingParser extends Jsep {
  public override gobbleIdentifier(): jsep.Identifier {
    const at = this.index;
    return { ...super.gobbleIdentifier(), at };
  }
}

/**
 * Every dotted path in the expression, in the order it is written. A function's own name is not
 * one of them. An expression that does not parse has no names — `check` says what is wrong there.
 */
export function pathsIn(expr: string): readonly (readonly PathPart[])[] {
  let ast: jsep.Expression;
  try {
    ast = new LocatingParser(expr).parse();
  } catch {
    return [];
  }
  const paths: PathPart[][] = [];
  visit(ast, paths);
  return paths.sort((a, b) => (a[0]?.at ?? 0) - (b[0]?.at ?? 0));
}

function visit(node: unknown, paths: PathPart[][]): void {
  if (Array.isArray(node)) {
    for (const item of node) visit(item, paths);
    return;
  }
  if (typeof node !== 'object' || node === null) return;
  const expr = node as jsep.Expression;
  const path = pathOf(expr);
  if (path) {
    paths.push(path);
    return;
  }
  for (const [key, child] of Object.entries(expr)) {
    if (key === 'callee' && (child as jsep.Expression).type === 'Identifier') continue;
    visit(child, paths);
  }
}

/** `A` or `A.b.c` as its parts; undefined for every other node. */
function pathOf(node: jsep.Expression): PathPart[] | undefined {
  if (node.type === 'Identifier') {
    const { name, at } = node as jsep.Identifier & { readonly at: number };
    return [{ name, at }];
  }
  if (node.type !== 'MemberExpression') return undefined;
  const member = node as jsep.MemberExpression;
  if (member.computed) return undefined;
  const head = pathOf(member.object);
  const tail = pathOf(member.property);
  return head && tail ? [...head, ...tail] : undefined;
}
