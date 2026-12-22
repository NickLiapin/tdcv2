/**
 * More rows than there are values, where nothing may come twice.
 *
 * Two constructs promise that and can be counted before the run: a list walked with
 * `cycle="false"`, and a `<uniq>` group. A `count` past what they hold stopped the run — after
 * three rows of two hundred thousand, or before the first — from a config `check` had called
 * valid. Both are asked here with the engine's own arithmetic, and only where the answer is
 * certain: a file, a pack or a branch taken on some rows is left to the run.
 */

import { type Diagnostic, attrValueRange, nodeRange } from '../errors/index.js';
import type { OpenCloseElementContext, SelfClosingElementContext } from '../generated/TDCParser.js';
import { dateAxis } from '../generators/date.js';
import { contentElements, elementKind, elementName, extractAttrs } from '../processor/walk.js';
import { extractSequenceSpecs, wrapperMembers } from '../sequence/extract.js';
import { parseRepeat } from '../sequence/repeat.js';
import { uniqGroupShortfall } from '../sequence/uniq-capacity.js';

type GenNode = OpenCloseElementContext | SelfClosingElementContext;

/** How many rows a column has, and what one of them is called: a row, or a member of a pool. */
export interface ColumnSize {
  readonly count: number;
  readonly of: 'row' | 'member';
}

/** TDC340: `order="sequential" cycle="false"` over fewer values than the column has rows. */
export function checkWalkIsLongEnough(
  seqEl: OpenCloseElementContext,
  gens: readonly GenNode[],
  size: ColumnSize,
  locale: string,
  diagnostics: Diagnostic[],
): void {
  // A parent or a condition gives the column some of the rows, and which ones is the run's to say.
  if (extractAttrs(seqEl.attr())['parent'] !== undefined) return;
  if (gens.some((g) => extractAttrs(g.attr())['if'] !== undefined)) return;
  for (const gen of gens) {
    const attrs = extractAttrs(gen.attr());
    if (attrs['order'] !== 'sequential' || attrs['cycle'] !== 'false') continue;
    const values = walkLength(attrs, locale);
    const each = perRow(attrs);
    if (values === undefined || each === undefined || !(values < size.count * each)) continue;
    const at = gen.attr().find((a) => a._attrName?.text === 'cycle');
    const whole = Math.floor(values / each);
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...(at ? attrValueRange(at) : nodeRange(gen)),
      message:
        `cycle="false" ends the walk after ${String(values)} ${values === 1 ? 'value' : 'values'}, ` +
        `so ${size.of} ${String(whole + 1)} of ${String(size.count)} has none`,
      hint:
        `Ask for ${String(whole)} with count=, lengthen the ${attrs['type'] === 'date' ? 'range' : 'list'}, ` +
        'or drop cycle="false" and the walk starts again from the first value.',
      code: 'TDC340',
    });
  }
}

/** The number of values the walk holds, or undefined where only the run can tell. */
function walkLength(attrs: Readonly<Record<string, string>>, locale: string): number | undefined {
  if (attrs['type'] === 'text') {
    const list = attrs['value'] ?? '';
    return list.trim() === '' ? undefined : list.split(',').length;
  }
  if (attrs['type'] !== 'date') return undefined;
  try {
    return dateAxis(attrs, locale, Date.now()).size;
  } catch {
    return undefined; // a range that does not read is another check's to report
  }
}

/** Values one row takes: `repeat=`, or one. Undefined for a `repeat=` that is not one number. */
function perRow(attrs: Readonly<Record<string, string>>): number | undefined {
  try {
    const { min, max } = parseRepeat(attrs) ?? { min: 1, max: 1 };
    return min === max && min > 0 ? min : undefined;
  } catch {
    return undefined;
  }
}

/** TDC341: a `<uniq>` group whose members cannot make `count` different rows between them. */
export function checkUniqGroupsFit(
  env: OpenCloseElementContext,
  count: number,
  diagnostics: Diagnostic[],
): void {
  for (const child of contentElements(env.content())) {
    const k = elementKind(child);
    if (k?.kind !== 'open' || elementName(k.node) !== 'uniq') continue;
    const message = uniqGroupShortfall(wrapperMembers(k.node), extractSequenceSpecs(env), count);
    if (message === undefined) continue;
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...nodeRange(k.node),
      message,
      code: 'TDC341',
    });
  }
}
