/**
 * What an expression reads: which of its words are columns, and which are just words.
 *
 * TDC lets a bare word stand for its own text — `if="Gender == Male"`,
 * `expr="BMI > 25 ? over : normal"` — so an unknown name is not an error everywhere.
 * WHERE it stands decides:
 *
 *   - arithmetic, a function's argument, the left of a comparison, the test of a
 *     ternary: a NAME. One that is no column is a typo;
 *   - the right of a comparison and the branches of a ternary: a WORD, when no column
 *     has that name.
 *
 * The second half is what the checks here watch. `N > 5 ? Pricee : 0` prints the word
 * "Pricee" on half the rows, which is right if it is a label and wrong if it is a typo
 * for `Price`; TDC330 says which reading the run takes. And a record — a compound, a
 * pool reference, a pool with a lifetime — is never a word: `LP.zz` where LP has no such
 * field used to be read as the five characters "LP.zz", and `count()` of them is one.
 */

import type jsep from 'jsep';

import { type Diagnostic, closestMatch, type Range } from '../errors/index.js';
import { chainOf, isTernary } from '../expr/chain.js';
import { memberExpressionToName } from '../expr/evaluate.js';
import { BUILTIN_SEQUENCES } from './known.js';

/** One name or word of an expression. */
export interface Read {
  /** As it is written: `Price`, `Lines.total`. */
  readonly text: string;
  /** The part before the first dot. */
  readonly root: string;
  /** The column this word is compared with, when there is exactly that on the other side. */
  readonly beside?: string | undefined;
  /** A bare word right of `==` or `!=`: the text to match, whatever else has that name. */
  readonly matched?: true;
}

export interface Reads {
  /** Where only a column makes sense. */
  readonly names: readonly Read[];
  /** Where a bare word may be meant as text. */
  readonly words: readonly Read[];
}

/** Operators whose right side may be a bare word rather than a name. */
export const COMPARISONS: readonly string[] = ['==', '!=', '===', '!==', '<', '>', '<=', '>='];

/** The name a node spells, or undefined when it spells none (`a.b[0]` is TDC103's business). */
export function readOf(node: jsep.Expression, beside?: string): Read | undefined {
  if (node.type === 'Identifier') {
    const { name } = node as jsep.Identifier;
    return { text: name, root: name, beside };
  }
  if (node.type !== 'MemberExpression') return undefined;
  try {
    const text = memberExpressionToName(node as jsep.MemberExpression);
    return { text, root: text.slice(0, text.indexOf('.')), beside };
  } catch {
    return undefined;
  }
}

/** The four that ask whether a column IS a value. */
export const EQUALITIES: readonly string[] = ['==', '!=', '===', '!=='];

/** What reads a value of the row. A number written out is never equal to a word. */
const READS_A_VALUE: readonly string[] = ['Identifier', 'MemberExpression', 'CallExpression'];

/** The bare word an equality matches a value of the row with, or undefined when there is none. */
export function matchedWord(b: jsep.BinaryExpression): Read | undefined {
  if (!EQUALITIES.includes(b.operator) || b.right.type !== 'Identifier') return undefined;
  if (!READS_A_VALUE.includes(b.left.type)) return undefined;
  const read = readOf(b.right, comparedColumn(b.left));
  return read && { ...read, matched: true };
}

/** The plain column name on the other side of a comparison. */
export function comparedColumn(node: jsep.Expression): string | undefined {
  return node.type === 'Identifier' ? (node as jsep.Identifier).name : undefined;
}

/**
 * Every name and word of an expression whose VALUE is wanted — `expr=` and a distribution's
 * parameters. A condition sorts its own: there `starts_with(Name, Pan)` has a word in it.
 */
export function readsOf(ast: jsep.Expression): Reads {
  const names: Read[] = [];
  const words: Read[] = [];
  const walk = (n: jsep.Expression | null | undefined, word: boolean, beside?: string): void => {
    if (!n) return;
    switch (n.type) {
      case 'Identifier':
      case 'MemberExpression': {
        const read = readOf(n, beside);
        if (read) (word ? words : names).push(read);
        return;
      }
      case 'BinaryExpression':
      case 'LogicalExpression': {
        const { first, operators } = chainOf(n as jsep.BinaryExpression);
        walk(first, false);
        for (const b of operators) {
          const compare = COMPARISONS.includes(b.operator);
          const matched = matchedWord(b);
          if (matched) words.push(matched);
          // What stands on the left of an operator is a value, even where a word is wanted.
          else
            walk(
              b.right,
              compare || (word && b === n),
              compare ? comparedColumn(b.left) : undefined,
            );
        }
        return;
      }
      case 'UnaryExpression':
        walk((n as jsep.UnaryExpression).argument, word);
        return;
      case 'ConditionalExpression': {
        let rest = n;
        for (; isTernary(rest); rest = rest.alternate) {
          walk(rest.test, false);
          walk(rest.consequent, true);
        }
        walk(rest, true);
        return;
      }
      case 'CallExpression':
        for (const arg of (n as jsep.CallExpression).arguments) walk(arg, false);
        return;
      default:
        // The elements of a `[list]` are values by definition, so nothing in one is a typo.
        return;
    }
  };
  walk(ast, false);
  return { names: unique(names), words: unique(words) };
}

function unique(reads: readonly Read[]): Read[] {
  return [...new Map(reads.map((r) => [r.text, r])).values()];
}

/** The names an expression can see, and what is known about them. */
export interface VisibleNames {
  /** Every declared name, fields included: `Price`, `Lines.total`. */
  readonly declared: readonly string[];
  /** Of those, the records — a compound, a pool reference — which have fields and no value. */
  readonly records: readonly string[];
  /** The columns whose values the config writes down. */
  readonly finiteValues: ReadonlyMap<string, readonly string[]>;
}

/** Where a complaint about a read goes. */
export interface ReadSite {
  /** The attribute, as the message names it: `expr`, `mean`, `if`. */
  readonly attribute: string;
  readonly at: Range;
  readonly diagnostics: Diagnostic[];
}

/** The fields of `root` when it is a record; undefined for a column, a word and an unknown name. */
function fieldsOf(root: string, names: VisibleNames): string[] | undefined {
  // A pool with a lifetime is no sequence: only its fields are declared, never its own name.
  const record = names.records.includes(root) || !names.declared.includes(root);
  if (!record) return undefined;
  const fields = names.declared
    .filter((n) => n.startsWith(`${root}.`))
    .map((n) => n.slice(root.length + 1));
  // Two members of one name are TDC032's to report; here the name is said once.
  return fields.length === 0 ? undefined : [...new Set(fields)];
}

/**
 * TDC215 for a record read as if it were a value, or by a field it does not have.
 * Returns whether the read is settled — a record's own field included — so that nothing else
 * is asked about it.
 */
export function checkRecordRead(read: Read, names: VisibleNames, site: ReadSite): boolean {
  if (names.declared.includes(read.text) && !names.records.includes(read.text)) return true;
  const fields = fieldsOf(read.root, names);
  if (fields === undefined) return false;
  const complain = (message: string, hint: string, suggestion?: string): void => {
    site.diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...site.at,
      message,
      ...(suggestion === undefined ? {} : { suggestion: `did you mean "${suggestion}"?` }),
      hint,
      code: 'TDC215',
    });
  };
  if (read.text === read.root) {
    // `Gender == Male` beside a record called Male asks about the word, and reads it. Only a
    // column known never to hold it leaves the record as what was meant.
    const held = names.finiteValues.get(read.beside ?? '');
    if (read.matched && held?.includes(read.text) !== false) return true;
    complain(
      `"${read.text}" in ${site.attribute}= has no value of its own — it is a group of fields`,
      `Read one of them: ${fields.map((f) => `${read.root}.${f}`).join(', ')}.`,
    );
    return true;
  }
  const near = closestMatch(read.text.slice(read.root.length + 1), fields);
  complain(
    `"${read.text}" in ${site.attribute}= is not a field of "${read.root}"`,
    `Fields of "${read.root}": ${fields.join(', ')}.`,
    near === undefined ? undefined : `${read.root}.${near}`,
  );
  return true;
}

/** TDC330: a word read as text that looks like a column misspelled. A warning — it may be a label. */
export function checkWordNearColumn(read: Read, names: VisibleNames, site: ReadSite): void {
  // Where the other side's values are written down they answer the question: the word is one of
  // them, or TDC216 says it never comes up.
  if (read.beside !== undefined && names.finiteValues.has(read.beside)) return;
  const near = nearColumn(read.text, names);
  if (near === undefined) return;
  site.diagnostics.push({
    severity: 'warning',
    source: 'validator',
    ...site.at,
    message: `"${read.text}" in ${site.attribute}= names no column, so it is read as the text "${read.text}"`,
    suggestion: `did you mean "${near}"?`,
    hint: `For the column, write ${near}. If the word itself is meant, quote it — '${read.text}' — and this warning goes away.`,
    code: 'TDC330',
  });
}

/**
 * The column a word is one slip away from.
 *
 * Closer than the usual "did you mean", which is asked about a name already known to be wrong and
 * may guess freely. Here the word is probably right: three edits turn `Male` into `Age`, and one
 * turns `Mc` into nothing like `N`. So one slip for a short word — a letter too many, too few or
 * wrong, or two neighbours swapped — two for a longer one, and in a word of one or two letters
 * only the case.
 */
function nearColumn(word: string, names: VisibleNames): string | undefined {
  const known = [...names.declared, ...BUILTIN_SEQUENCES];
  if (known.includes(word)) return undefined;
  const dotted = word.includes('.');
  const columns = known.filter((n) => n.includes('.') === dotted && !names.records.includes(n));
  if (word.length < 3) return columns.find((n) => n.toLowerCase() === word.toLowerCase());
  return (
    columns.find((n) => neighboursSwapped(word, n)) ??
    closestMatch(word, columns, word.length < 5 ? 1 : 2)
  );
}

function neighboursSwapped(a: string, b: string): boolean {
  let i = 0;
  while (i < a.length && a[i] === b[i]) i += 1;
  const swapped = i + 1 < a.length && a[i] === b[i + 1] && a[i + 1] === b[i];
  return swapped && a.slice(i + 2) === b.slice(i + 2);
}
