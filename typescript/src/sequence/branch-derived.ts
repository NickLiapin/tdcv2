/**
 * A formula or a date offset standing in a BRANCH — inside a `<case>`, or as one
 * of the `<gen if="…">` branches of a sequence — rather than as a whole column.
 *
 * Of the four derived constructs, these two read nothing but their own row (see
 * `derived.ts` for the cost model). So a branch can have them as cheaply as a
 * whole column can: for each row the branch holds, compute that row. Measured
 * before this file existed, on all five implementations: a date offset in a
 * branch lost `of=` and `plus=` without a word and drew an unrelated date, and a
 * formula passed `check` and then stopped the run with `gen type "formula" not
 * yet supported` — in four of them; the fifth computed it on one engine only.
 *
 * `running`, `stat`, a formula that reads `prev()` and a pool reference are whole
 * columns by nature, and the validator keeps them out of branches (TDC295,
 * TDC268). They never reach this file.
 */

import { addStep, applyOffset, parseColumnOffset, parseOffset } from '../date/calendar.js';
import { formatDateTime, inPrintableYears } from '../date/index.js';
import { keepDate, partsOf } from '../date/kept.js';
import { evaluateValueInScope } from '../expr/index.js';
import { seekableGen } from '../prng/seekable.js';

import type { SequenceBuildContext } from './context.js';
import { drawSteps, outsideTheCalendar, startOfRow, stepsFromColumn } from './date-offset.js';
import { columnScope, formulaDecimals, renderFormulaValue } from './formula.js';
import type { ColumnsRead } from './formula.js';
import { absoluteRow } from './per-row.js';
import { measuredFrom } from './instants.js';
import type { CellInstant, GenSpec } from './types.js';

/** A formula, or a date measured from another column: the two that read only their row. */
export function isRowLocalDerived(gen: GenSpec): boolean {
  return gen.type === 'formula' || measuredFrom(gen) !== '';
}

/**
 * `prev()` inside a branch. The validator refuses it (TDC295) — a formula that reads
 * the row before is built in row order over the whole run — so this is the backstop
 * for a caller that skipped validation, and it says the same thing.
 */
const PREV_IN_BRANCH = (): string | undefined => {
  throw new Error(
    'prev() reads the row before this one, so a formula using it has to be a <sequence> of ' +
      'its own — it cannot sit inside a <case> or be one branch of an if= sequence',
  );
};

/** The branch's values, one per row it holds. */
export function rowLocalDerivedValues(
  gen: GenSpec,
  count: number,
  prng: () => number,
  locale: string,
  ctx: SequenceBuildContext,
  instantsOut?: CellInstant[],
): string[] {
  return gen.type === 'formula'
    ? branchFormula(gen, count, ctx)
    : branchDateOffset(gen, count, prng, locale, ctx, instantsOut);
}

function branchFormula(gen: GenSpec, count: number, ctx: SequenceBuildContext): string[] {
  const expr = (gen.attrs['expr'] ?? '').trim();
  const out = new Array<string>(count).fill('');
  if (expr === '') return out; // no expr= — the validator reports it
  const decimals = formulaDecimals(gen.attrs);
  for (let i = 0; i < count; i++) {
    const row = absoluteRow(ctx, i);
    const read: ColumnsRead = {};
    const scope = Object.assign(
      columnScope(
        row,
        (name) => ctx.hasColumn?.(name) === true,
        (name) => ctx.valueAt?.(name, row),
        read,
      ),
      {
        list: (name: string) => ctx.itemsOf?.(name, row),
        emptyList: () => void (read.empty = true),
      },
    );
    const answer = evaluateValueInScope(expr, scope, PREV_IN_BRANCH);
    // A column this row does not have leaves the cell empty, as it does for a
    // formula that is a whole column: a zero nobody generated is not an answer.
    out[i] = read.empty === true ? '' : renderFormulaValue(answer, decimals, read);
  }
  return out;
}

/**
 * The same measurement `registerDateOffset` makes, row by row.
 *
 * A ranged `plus=` draws its step from the row's own stream — `(seed, stream,
 * row)` — so the step a row gets does not depend on which other rows the branch
 * holds. A fixed one draws nothing, as it does everywhere.
 */
function branchDateOffset(
  gen: GenSpec,
  count: number,
  prng: () => number,
  locale: string,
  ctx: SequenceBuildContext,
  instantsOut?: CellInstant[],
): string[] {
  const out = new Array<string>(count).fill('');
  const of = measuredFrom(gen);
  const parsed = parseOffset(gen.attrs['plus']);
  const byColumn = parsed.ok ? undefined : parseColumnOffset(gen.attrs['plus']);
  // An unknown column or a bad plus= is a diagnostic, not a crash.
  if (ctx.hasColumn?.(of) !== true || (!parsed.ok && !byColumn)) return out;
  if (byColumn && !ctx.hasColumn(byColumn.column)) return out;
  const format = (gen.attrs['format'] ?? '').trim() || 'L';
  const printIn = gen.attrs['local'] ?? locale;
  const parts = instantsOut ? partsOf(format) : 0;
  const instantAt = ctx.instantsOf?.(of);
  // The streaming engines carry the column's stream under its own name (see gen-resolve.ts).
  const column = (ctx.streamId ?? ctx.columnStreamId ?? '').split('#')[0] ?? '';
  for (let i = 0; i < count; i++) {
    const row = absoluteRow(ctx, i);
    const from = ctx.valueAt?.(of, row);
    if (from === undefined || from.trim() === '') continue;
    const start = startOfRow(column, of, instantAt, row, from);
    if (!start) continue;
    let landed;
    if (byColumn) {
      const cell = ctx.valueAt?.(byColumn.column, row);
      const steps = stepsFromColumn(column, byColumn, cell, row);
      if (steps === undefined) continue;
      landed = addStep(start, byColumn.unit, steps);
    } else if (parsed.ok) {
      const draw =
        ctx.seed !== undefined && ctx.streamId !== undefined
          ? seekableGen(ctx.seed, ctx.streamId, row)
          : prng;
      landed = applyOffset(start, parsed.offset, drawSteps(parsed.offset, draw));
    } else continue;
    if (!inPrintableYears(landed)) throw outsideTheCalendar(column, row);
    if (instantsOut) instantsOut[i] = keepDate(landed, parts);
    out[i] = formatDateTime(landed, format, printIn);
  }
  return out;
}
