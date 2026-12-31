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
import { eachNode, pathOf } from '../expr/chain.js';
import { isTooDeep } from '../expr/parse.js';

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
  if (isTooDeep(expr)) return [];
  let ast: jsep.Expression;
  try {
    ast = new LocatingParser(expr).parse();
  } catch {
    return [];
  }
  const paths: (readonly PathPart[])[] = [];
  eachNode(ast, (node) => {
    // Every name was read by the parser above, which says where it began.
    const path = pathOf(node) as readonly PathPart[] | undefined;
    if (path) paths.push(path);
    return path !== undefined;
  });
  return paths.sort((a, b) => (a[0]?.at ?? 0) - (b[0]?.at ?? 0));
}
