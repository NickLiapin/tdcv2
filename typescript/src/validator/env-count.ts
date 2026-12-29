/**
 * `<env count=>` — how many rows the config asks for.
 *
 * Digits, with spaces around them if the author left some. `Number()` also reads `1e3`, `0x10`,
 * `5.0` and nothing at all, so those were rows here and TDC020 in the other four implementations.
 */

import { type Diagnostic, attrValueRange } from '../errors/index.js';
import type { AttrContext } from '../generated/TDCParser.js';

/** The most rows a run can have, the same in all five implementations. */
const MAX_COUNT = 2_147_483_647;

/** The declared count, or undefined — said as TDC020 — when it is not a whole number. */
export function readEnvCount(
  attr: AttrContext,
  raw: string,
  diagnostics: Diagnostic[],
): number | undefined {
  const whole = /^\s*\+?[0-9]+\s*$/.test(raw);
  if (whole && Number(raw) <= MAX_COUNT) return Number(raw);
  diagnostics.push({
    severity: 'error',
    source: 'validator',
    ...attrValueRange(attr),
    message: whole
      ? `count "${raw.trim()}" is more rows than a run can have — the most is ${String(MAX_COUNT)}`
      : `invalid count "${raw}" — expected a non-negative integer`,
    code: 'TDC020',
  });
  return undefined;
}
