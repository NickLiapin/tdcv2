/**
 * An attribute with two values, `true` and `false`, given something else.
 *
 * `uniq="yes"` used to pass `check` and do nothing: the run looks for `true`, found another word
 * and printed a column full of repeats, from a config that asked for none. `cycle="no"` was the
 * mirror of it — anything but `false` walks round again, so the list repeated where the author had
 * forbidden it. `distinct=` has refused such a word from the start (TDC289), and `first_zero=` too
 * (TDC082); these take the same road.
 */

import { type Diagnostic, attrValueRange } from '../errors/index.js';
import type { AttrContext } from '../generated/TDCParser.js';
import { extractAttrs } from '../processor/walk.js';

/** What to write instead, by attribute. */
const HINTS: Readonly<Record<string, string>> = {
  distinct:
    'distinct="true" draws a repeat list without replacement. Omit it, or write distinct="false".',
  uniq: 'uniq="true" gives every row a value no other row has. Omit it, or write uniq="false".',
  cycle:
    'cycle="false" stops the run when an order="sequential" list has no value left; cycle="true", ' +
    'which is also what leaving it out means, starts the list again.',
  header:
    'header="true" skips the first row of the file. Omit it, or write header="false", when the ' +
    'first row is a value like the others.',
  anomaly:
    'anomaly="true" on a <case> marks its rows in the column flag= names. Omit it, or write ' +
    'anomaly="false".',
};

/** TDC289 when `name` is written on the tag and `accepts` does not know its value. */
export function checkBooleanAttr(
  attrs: readonly AttrContext[],
  name: string,
  diagnostics: Diagnostic[],
  accepts: (raw: string) => boolean = isBooleanWord,
): boolean {
  const attr = attrs.find((a) => a._attrName?.text === name);
  if (!attr) return true;
  const raw = extractAttrs([attr])[name] ?? '';
  if (accepts(raw)) return true;
  diagnostics.push({
    severity: 'error',
    source: 'validator',
    ...attrValueRange(attr),
    message: `"${name}" takes true or false, not "${raw.trim()}"`,
    hint: HINTS[name] ?? 'Write true or false.',
    code: 'TDC289',
  });
  return false;
}

/** `true` or `false` as the run reads `uniq=` and a case's `anomaly=`: any case, outer spaces allowed. */
export function isBooleanWord(raw: string): boolean {
  const word = raw.trim().toLowerCase();
  return word === 'true' || word === 'false';
}
