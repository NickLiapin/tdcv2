/**
 * `<env inject=>` — the pattern `${{Name}}` is written in. What is wrong with one is worded in
 * `processor/inject-pattern.ts`, because a pack header has an `inject:` of its own.
 */

import { type Diagnostic, attrValueRange } from '../errors/index.js';
import type { AttrContext } from '../generated/TDCParser.js';
import { injectFault } from '../processor/inject-pattern.js';

/** TDC021 for a pattern with no hole for the name, or with several. */
export function checkInject(attr: AttrContext, pattern: string, diagnostics: Diagnostic[]): void {
  const fault = injectFault(pattern);
  if (fault === undefined) return;
  // The renderer takes the RIGHTMOST hole, so the others survive as literal `%` inside the
  // wrapper — and the text would then have to carry a `%` of its own to match. `inject="[%]-[%]"`
  // with `<data>[Id]-[Id]</data>` came out as `[Id]-[Id]`, accepted by five implementations and
  // substituted by none of them.
  diagnostics.push({
    severity: 'error',
    source: 'validator',
    ...attrValueRange(attr),
    message: fault,
    hint: fault.endsWith('never match')
      ? 'The `%` is where the sequence name goes, and it needs an opening and a closing part ' +
        'around it: inject="${{%}}", inject="[%]", inject="%{%}%".'
      : 'A `%` is the hole where the sequence name goes, and there is one of them. The engine ' +
        'reads the rightmost, so the others stay as a literal `%` in the wrapper and your text ' +
        'would have to contain one to match. Write a single hole — inject="[%]" — and repeat ' +
        'the name in the <data> instead: <data>[Id]-[Id]</data>. inject="%{%}%" is fine, ' +
        'because only its middle `%` has text on both sides.',
    code: 'TDC021',
  });
}
