/**
 * `<env count=>` — how many rows the config asks for.
 *
 * Digits, with spaces around them if the author left some. `Number()` also reads `1e3`, `0x10`,
 * `5.0` and nothing at all, so those were rows here and TDC020 in the other four implementations.
 */

import { type Diagnostic, attrValueRange } from '../errors/index.js';
import type { AttrContext } from '../generated/TDCParser.js';

/** The declared count, or undefined — said as TDC020 — when it is not a whole number. */
export function readEnvCount(
  attr: AttrContext,
  raw: string,
  diagnostics: Diagnostic[],
): number | undefined {
  if (/^\s*\+?[0-9]+\s*$/.test(raw)) return Number(raw);
  diagnostics.push({
    severity: 'error',
    source: 'validator',
    ...attrValueRange(attr),
    message: `invalid count "${raw}" — expected a non-negative integer`,
    code: 'TDC020',
  });
  return undefined;
}
