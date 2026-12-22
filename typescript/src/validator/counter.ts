/**
 * Per-type validation for `<gen type="increment"` / `"decrement">`.
 *
 * Every other generator type has had its checks in a module of its own since
 * they were written; these two stayed behind in `validate.ts` for no reason but
 * the order they were added in. Moved here so the family is complete and the
 * dispatch in `validate.ts` reads as one line per type.
 */

import type { Diagnostic } from '../errors/index.js';
import type { OpenCloseElementContext, SelfClosingElementContext } from '../generated/TDCParser.js';
import { attrValueRange } from '../errors/index.js';
import { extractAttrs } from '../processor/walk.js';
import { readCounter } from '../generators/counter.js';
import { findAttr } from './blank-value.js';

export function checkGenCounter(
  gen: OpenCloseElementContext | SelfClosingElementContext,
  diagnostics: Diagnostic[],
): void {
  const attrs = gen.attr();
  const attrMap = extractAttrs(attrs);
  // The generator's own reading, so `check` and the run cannot disagree about what a number is.
  // Blank is not one: a start that names nothing used to count 0 1 2.
  const kind = attrMap['type'] === 'decrement' ? 'decrement' : 'increment';
  const read = readCounter(kind, attrMap['value'], attrMap['step']);
  if ('decimals' in read) return;
  for (const fault of read) {
    const a = findAttr(attrs, fault.attribute);
    if (!a) continue;
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(a),
      message: fault.message,
      ...(fault.tooLong
        ? {
            hint:
              'A counter counts in units of its last decimal place — the longer of value= and ' +
              'step= — and that number has to fit a signed 64-bit integer: 9223372036854775807 ' +
              'for a whole counter, 92233720368547758.07 for one with two decimals.',
          }
        : {}),
      code: 'TDC090',
    });
  }
}
