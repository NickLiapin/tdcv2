/**
 * Validation for `<gen type="formula">` — a column computed from its own row.
 *
 * Three things have to be true before a formula can run, and all three are
 * knowable from the config alone, so all three are refused by `check` rather
 * than by the run:
 *
 *   1. it says WHAT to compute — `expr=` is there and parses;
 *   2. every NAME in it is a sequence, not a typo;
 *   3. every one of those is declared ABOVE it, because a formula is built in
 *      declaration order out of columns that already exist.
 *
 * Rule 3 borrows TDC240 from `running` and `stat` on purpose — same rule, same
 * fix, and a third code for it would lengthen the error reference without
 * telling a reader anything new.
 *
 * Rule 2 is the one that matters most in practice. An unknown name in an `if=`
 * is a bare WORD and the branch quietly stops firing; in a formula the same
 * typo reaches arithmetic, and `Heigth * 2` is NaN. Left to the run that prints
 * as a refusal on row one — after `check` has already called the config valid,
 * which is the failure this project keeps closing.
 */

import jsep from 'jsep';

import type { Diagnostic } from '../errors/index.js';
import type { OpenCloseElementContext, SelfClosingElementContext } from '../generated/TDCParser.js';
import { attrValueRange, closestMatch, formatCandidates, nodeRange } from '../errors/index.js';
import { extractAttrs } from '../processor/walk.js';
import { FormulaError, formulaDecimals } from '../sequence/formula.js';
import { BUILTIN_SEQUENCES } from './known.js';
import { PREV_NEEDS_ORDER } from '../expr/evaluate.js';
import { checkIfExpression, exprSite, xmlEntity } from './expr-check.js';
import { checkRecordRead, checkWordNearColumn, readsOf, type VisibleNames } from './expr-reads.js';
import type { DateColumns } from './ordering.js';

export interface FormulaContext {
  /** The sequence this formula belongs to — the one name `prev()` may add. */
  readonly ownName?: string | undefined;
  /** Names that are lists, which `at()` may read without `split()` (TDC260). */
  readonly listColumns?: ReadonlySet<string> | undefined;
  /** The columns that print dates (TDC344). */
  readonly dateColumns?: DateColumns | undefined;
  /** `<env mode="sequential">` — without it no row has a previous one to look back to. */
  readonly sequential?: boolean | undefined;
}

/** Everything a formula cannot do without, and the names it is allowed to read. */
export function checkGenFormula(
  gen: OpenCloseElementContext | SelfClosingElementContext,
  names: VisibleNames,
  diagnostics: Diagnostic[],
  context: FormulaContext = {},
): void {
  const { ownName, listColumns, dateColumns } = context;
  const declaredAbove = names.declared;
  const attrs = extractAttrs(gen.attr());
  if (attrs['type'] !== 'formula') return;

  const expr = (attrs['expr'] ?? '').trim();
  if (expr === '') {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...nodeRange(gen),
      message: '<gen type="formula"> does not say what to compute',
      hint:
        'Add expr="…" — the arithmetic this column is, written the way an if= condition is ' +
        'written: expr="0.75 * Height - 58".',
      code: 'TDC294',
    });
    return;
  }

  const exprAttr = gen.attr().find((a) => a._attrName?.text === 'expr');
  const at = exprAttr ? attrValueRange(exprAttr) : nodeRange(gen);

  // Before the parser gets a chance to blame the "&": a config is XML-SHAPED and
  // not XML, so `&amp;&amp;` is five literal characters. `if=` has explained
  // this for a while; an expression in `expr=` deserves the same sentence rather
  // than a parse error pointing at a character the author never typed.
  const entity = xmlEntity(expr);
  if (entity) {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...at,
      message: `expr="${expr}": nothing is expanded here, so "${entity.found}" is ${String(entity.found.length)} literal characters, not "${entity.means}"`,
      hint: `Write ${entity.means} directly — TDC reads the characters as typed, and the raw character is what the expression parser reads.`,
      code: 'TDC294',
    });
    return;
  }

  let ast: jsep.Expression;
  try {
    ast = jsep(expr);
  } catch (e) {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...at,
      message: `expr="${expr}" is not an expression: ${e instanceof Error ? e.message : String(e)}`,
      hint: 'The same little language as if= — see the expressions reference.',
      code: 'TDC294',
    });
    return;
  }

  try {
    formulaDecimals(attrs);
  } catch (e) {
    const attr = gen.attr().find((a) => a._attrName?.text === 'decimals');
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...(attr ? attrValueRange(attr) : nodeRange(gen)),
      message: e instanceof FormulaError ? e.message : String(e),
      hint: 'decimals= rounds the answer. Without it the value prints in full.',
      code: 'TDC294',
    });
  }

  // The rest of the little language — the operators it allows, the functions it
  // knows, the constructs it can evaluate. `if=` has been handing its expression
  // to this checker all along; `expr=` parsed its own and stopped there, so a
  // misspelled function sailed through a green `check` and killed the run with a
  // bare `unknown function "…"` — no code, no line, on a page that promises the
  // four homes read the same way.
  if (exprAttr) {
    checkIfExpression(exprAttr, expr, { diagnostics, listColumns, dateColumns }, exprSite('expr'));
  }

  if (context.sequential !== true && callsPrev(expr)) {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...at,
      message: PREV_NEEDS_ORDER,
      code: 'TDC331',
    });
  }

  /*
   * `prev(RR, 700)` may name THIS column, and only there.
   *
   * Referring to your own column in an ordinary formula is meaningless — the
   * value being computed is the one you are asking for — which is what the rule
   * below refuses. Reading your own PREVIOUS row is the opposite: it is a random
   * walk, a Markov chain, an autoregression, and the whole reason
   * `mode="sequential"` exists. So the name inside `prev()` is exempt from the
   * declaration-order rule, and from nothing else.
   */
  const ownPrev = ownName !== undefined && prevTargets(ast).has(ownName) ? [ownName] : [];
  const site = { attribute: 'expr', at, diagnostics };
  const reads = readsOf(ast);
  const reported = new Set<string>();
  for (const read of reads.names) {
    const name = read.root;
    if (BUILTIN_SEQUENCES.includes(name) || ownPrev.includes(name)) continue;
    if (checkRecordRead(read, names, site) || declaredAbove.includes(name)) continue;
    if (reported.has(name)) continue;
    reported.add(name);
    const suggestion = closestMatch(name, [...declaredAbove]);
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...at,
      message: `"${name}" in expr= is not a sequence declared above this one`,
      ...(suggestion ? { suggestion: `did you mean "${suggestion}"?` } : {}),
      hint:
        declaredAbove.length === 0
          ? 'A formula is computed from columns that already exist, so the columns it reads ' +
            'have to come first.'
          : `Declared above: ${formatCandidates([...declaredAbove])}.`,
      code: 'TDC240',
    });
  }
  for (const word of reads.words) {
    if (!checkRecordRead(word, names, site)) checkWordNearColumn(word, names, site);
  }
}

/**
 * The column names appearing as the first argument of a `prev()` call.
 *
 * Read off the tree rather than the text, so `prevention` and a quoted "prev("
 * inside a string are not mistaken for the form.
 */
function prevTargets(ast: unknown): Set<string> {
  const found = new Set<string>();
  eachPrevCall(ast, (args) => {
    const first = args[0] as { type?: string; name?: string } | undefined;
    if (first?.type === 'Identifier' && first.name !== undefined) found.add(first.name);
  });
  return found;
}

/**
 * Does this expression call `prev()` at all?
 *
 * A formula that does reads the row before its own, so it is built in row order
 * over the whole run — a whole column, like a running total. Text that does not
 * parse answers no: TDC294 already reports it, and one wrong config deserves one
 * diagnostic.
 */
export function callsPrev(expr: string): boolean {
  let ast: jsep.Expression;
  try {
    ast = jsep(expr);
  } catch {
    return false;
  }
  let found = false;
  eachPrevCall(ast, () => {
    found = true;
  });
  return found;
}

function eachPrevCall(ast: unknown, visitCall: (args: readonly unknown[]) => void): void {
  const visit = (node: unknown): void => {
    if (node === null || typeof node !== 'object') return;
    const n = node as {
      type?: string;
      callee?: { type?: string; name?: string };
      arguments?: unknown[];
    };
    if (
      n.type === 'CallExpression' &&
      n.callee?.type === 'Identifier' &&
      n.callee.name === 'prev'
    ) {
      visitCall(n.arguments ?? []);
    }
    for (const value of Object.values(node as Record<string, unknown>)) {
      if (Array.isArray(value)) value.forEach(visit);
      else visit(value);
    }
  };
  visit(ast);
}
