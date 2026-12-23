/**
 * A pool named where a column belongs.
 *
 * `<pool name="Doctors" count="30">` is a table the rows draw from. No row has a `Doctors`, so an
 * expression that names it reads the word: `count(Doctors)` and `count(Doctors.age)` were one on
 * every row, and the condition around them always true or always false. A pool with a lifetime is
 * different — its fields are columns of the row — and answers through `checkRecordRead`.
 *
 * Only where a word cannot be meant: a dotted name, or the subject of a function that reads a
 * list. `Role == Doctors` may well be about the word.
 */

import type jsep from 'jsep';

import type { Read, ReadSite } from './expr-reads.js';

/** The pools built once for the run, out of every pool the config declares. */
export function poolTables(
  pools: ReadonlyMap<string, unknown>,
  withLifetime: ReadonlyMap<string, unknown>,
): string[] {
  return [...pools.keys()].filter((name) => !withLifetime.has(name));
}

/** The functions whose first argument is a list. */
const LIST_READING_FUNCTIONS: readonly string[] = [
  'at',
  'count',
  'join',
  'mean',
  'median',
  'stddev',
  'sum',
];

/** These range over a list given alone, and over loose values otherwise. */
const LIST_OR_VALUES_FUNCTIONS: readonly string[] = ['max', 'min'];

/** The argument a function reads as a list, when it reads one. */
export function listSubject(call: jsep.CallExpression): jsep.Expression | undefined {
  if (call.callee.type !== 'Identifier') return undefined;
  const { name } = call.callee as jsep.Identifier;
  const [subject, ...others] = call.arguments;
  if (LIST_READING_FUNCTIONS.includes(name)) return subject;
  return LIST_OR_VALUES_FUNCTIONS.includes(name) && others.length === 0 ? subject : undefined;
}

/** TDC215 for such a name, in the words a condition has for any name nobody declared. */
export function checkTableRead(
  read: Read,
  listed: boolean,
  tables: readonly string[],
  site: ReadSite,
): boolean {
  if (!tables.includes(read.root) || (read.text === read.root && !listed)) return false;
  site.diagnostics.push({
    severity: 'error',
    source: 'validator',
    ...site.at,
    message: `"${read.text}" is not a declared sequence — the condition reads it as the literal text "${read.text}"`,
    hint:
      `"${read.root}" is a pool, a table the rows draw from. Draw a member in a <sequence> with ` +
      `<gen type="pool" value="${read.root}"/>, and read a field of that sequence.`,
    code: 'TDC215',
  });
  return true;
}
