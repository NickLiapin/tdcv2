/**
 * `prev()` in a formula inside a `<pool>`.
 *
 * It reads a column one row back, and a member of a pool is not a row: the pool is a table of its
 * own, filled before the rows or inside one. The run said `add mode="sequential" to <env>` — to a
 * config that had it, because no mode gives a member a row before it.
 *
 * Asked only where the mode IS sequential. Without it the ordinary answer is already the right
 * one, and one mistake is worth one message.
 */

import { type Diagnostic, attrValueRange } from '../errors/index.js';
import type { OpenCloseElementContext, SelfClosingElementContext } from '../generated/TDCParser.js';
import { extractAttrs } from '../processor/walk.js';
import { callsPrev } from './formula.js';

export function checkPrevInPool(
  gen: OpenCloseElementContext | SelfClosingElementContext,
  ctx: {
    readonly diagnostics: Diagnostic[];
    readonly sequential?: boolean;
    readonly currentPool?: string | undefined;
  },
): void {
  if (ctx.sequential !== true || ctx.currentPool === undefined) return;
  const attr = gen.attr().find((a) => a._attrName?.text === 'expr');
  if (!attr || !callsPrev(extractAttrs([attr])['expr'] ?? '')) return;
  ctx.diagnostics.push({
    severity: 'error',
    source: 'validator',
    ...attrValueRange(attr),
    message: 'prev() cannot be read inside a <pool> — a member of a pool has no row before it',
    hint:
      'Compute the lookback in a <sequence> of <env>, outside the pool, where mode="sequential" ' +
      'gives every row the one before it.',
    code: 'TDC331',
  });
}
