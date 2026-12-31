/**
 * TDC344: `<`, `>`, `<=` or `>=` between values that have no order.
 *
 * The four compare numbers, and dates written year first (`expr/moment.ts`). Between anything else
 * they are false on every row, and nothing in the output says why: `Paid > Ordered` over dates
 * printed as `05/13/2024` marked no order as paid. What the config shows of that is said here —
 * the format a column prints its dates in, and a value written into the expression itself.
 */

import type jsep from 'jsep';

import { formatDateTime } from '../date/format.js';
import { toEpochMillis } from '../date/calendar.js';
import type { PlainDateTime } from '../date/types.js';
import type { Diagnostic, Range } from '../errors/index.js';
import { isBinary } from '../expr/chain.js';
import { momentOf } from '../expr/moment.js';
import type { OpenCloseElementContext } from '../generated/TDCParser.js';
import type { AttrMap } from '../processor/attrs.js';
import { contentElements, elementKind, elementName } from '../processor/walk.js';

import { readOf } from './expr-reads.js';
import { attrsOf, bodyOf, nameOf } from './list-names.js';
import { memberNodes, poolDrawnBy } from './row-pool.js';

/** A column that prints dates: what one looks like, and whether dates like it can be compared. */
export interface PrintedDate {
  readonly sample: string;
  readonly yearFirst: boolean;
}

/** The columns that print dates, by every name an expression can read them under. */
export type DateColumns = ReadonlyMap<string, PrintedDate>;

/** A name, and the dates printed under it; undefined for a column that prints something else. */
type Named = readonly [name: string, date: PrintedDate | undefined];

/** Every part of it is told apart from every other, so a day in the month's place shows. */
const SAMPLE: PlainDateTime = {
  year: 2034,
  month: 11,
  day: 25,
  hour: 13,
  minute: 46,
  second: 58,
  millisecond: 0,
};

/** Every column of the config that prints dates, read from the row, from a pool or inside one. */
export function collectDateColumns(env: OpenCloseElementContext, locale: string): DateColumns {
  const found = new Map<string, PrintedDate | undefined>();
  // One name for two columns, a pool's field and the row's own, says nothing about either.
  const add = ([name, date]: Named): void => {
    found.set(name, found.has(name) ? undefined : date);
  };
  const byPool = new Map<string, readonly Named[]>();
  for (const child of contentElements(env.content())) {
    const k = elementKind(child);
    if (k?.kind !== 'open' || elementName(k.node) !== 'pool') continue;
    const pool = nameOf(k.node);
    const fields = [...memberNodes(k.node)].flatMap((member) => datesOf(member, byPool, locale));
    byPool.set(pool, fields);
    for (const [field, date] of fields) {
      add([field, date]);
      add([`${pool}.${field}`, date]);
    }
  }
  for (const column of memberNodes(env)) datesOf(column, byPool, locale).forEach(add);
  const dates = new Map<string, PrintedDate>();
  for (const [name, date] of found) if (date) dates.set(name, date);
  return dates;
}

/** The names one column is read by: its own, and one for each field. */
function datesOf(
  column: OpenCloseElementContext,
  byPool: ReadonlyMap<string, readonly Named[]>,
  locale: string,
): Named[] {
  const name = nameOf(column);
  if (name === '') return [];
  if (elementName(column) !== 'sequence') return [[name, undefined]];
  const drawn = poolDrawnBy(column);
  if (drawn !== undefined) {
    const fields = (byPool.get(drawn) ?? []).map(([field, date]): Named => [
      `${name}.${field}`,
      date,
    ]);
    return [[name, undefined], ...fields];
  }
  const parts = bodyOf(column).map((part) => attrsOf(part));
  const fieldOf = (attrs: AttrMap): string => (attrs['name'] ?? '').trim();
  const own = parts.filter((attrs) => fieldOf(attrs) === '');
  // Several parts are written one after another, and what they make is a text.
  const [only] = own;
  const whole = only && own.length === 1 && only['if'] === undefined ? only : undefined;
  return [
    [name, whole && printedDate(whole, locale)],
    ...parts
      .filter((attrs) => fieldOf(attrs) !== '')
      .map((attrs): Named => [`${name}.${fieldOf(attrs)}`, printedDate(attrs, locale)]),
  ];
}

/** What one date generator prints; undefined when it is no date, or prints one as a number. */
function printedDate(attrs: AttrMap, envLocale: string): PrintedDate | undefined {
  if (attrs['type'] !== 'date' || attrs['mask'] !== undefined) return undefined;
  if ((attrs['repeat'] ?? '').trim() !== '') return undefined;
  const format = (attrs['format'] ?? '').trim() || 'L';
  let sample: string;
  try {
    sample = formatDateTime(SAMPLE, format, (attrs['local'] ?? '').trim() || envLocale);
  } catch {
    return undefined; // a format nobody can print has a diagnostic of its own
  }
  // `YYYYMMDD`, `M` and `HH` print numbers, and numbers they are to a comparison.
  if (!Number.isNaN(Number(sample))) return undefined;
  const [seconds] = momentOf(sample) ?? [];
  const second = toEpochMillis(SAMPLE) / 1000;
  const minute = second - SAMPLE.second;
  const day = minute - SAMPLE.minute * 60 - SAMPLE.hour * 3600;
  return { sample, yearFirst: [day, minute, second].some((at) => at === seconds) };
}

const ORDERINGS: readonly string[] = ['<', '>', '<=', '>='];

/** Where the complaint goes. */
export interface OrderingSink {
  readonly diagnostics: Diagnostic[];
  readonly dateColumns?: DateColumns | undefined;
}

/** TDC344 for one comparison: the first thing in it that has no order. */
export function checkOrdering(bin: jsep.BinaryExpression, at: Range, sink: OrderingSink): void {
  if (!ORDERINGS.includes(bin.operator)) return;
  const said = columnComplaint(bin, sink.dateColumns) ?? wordComplaint(bin);
  if (!said) return;
  const [message, hint] = said;
  const twice = sink.diagnostics.some(
    (d) =>
      d.code === 'TDC344' && d.message === message && d.line === at.line && d.column === at.column,
  );
  if (twice) return;
  sink.diagnostics.push({
    severity: 'error',
    source: 'validator',
    ...at,
    message,
    hint,
    code: 'TDC344',
  });
}

type Complaint = readonly [message: string, hint: string];

/** A column whose dates cannot be compared, or that is compared with a number. */
function columnComplaint(
  { operator, left, right }: jsep.BinaryExpression,
  dates: DateColumns | undefined,
): Complaint | undefined {
  for (const [side, other] of [
    [left, right],
    [right, left],
  ] as const) {
    const column = readOf(side)?.text ?? '';
    const date = dates?.get(column);
    if (!date) continue;
    if (!date.yearFirst) {
      return [
        `"${column}" prints dates like ${date.sample}, and "${operator}" cannot put them in order`,
        `Dates are compared when they are written year first: give "${column}" format="YYYY-MM-DD", ` +
          `or "YYYY-MM-DD HH:mm" to keep the time. To print it as it is, compare a second column: ` +
          `<gen type="date" of="${column}" plus="0d" format="YYYY-MM-DD"/>.`,
      ];
    }
    if (isNumber(other)) {
      return [
        `"${column}" prints dates, and here "${operator}" compares it with a number`,
        `Put the date in quotes: ${column} ${operator} '2024-07-01'. Without them 2024-07-01 is a subtraction.`,
      ];
    }
  }
  return undefined;
}

/** A quoted text that is neither a number nor a date. */
function wordComplaint({ operator, left, right }: jsep.BinaryExpression): Complaint | undefined {
  for (const side of [left, right]) {
    const word = side.type === 'Literal' ? (side as jsep.Literal).value : undefined;
    if (typeof word !== 'string' || !Number.isNaN(Number(word)) || momentOf(word)) continue;
    return [
      `"${word}" is neither a number nor a date, so "${operator}" is false on every row`,
      '"<", ">", "<=" and ">=" compare numbers, and dates written year first: ' +
        `'2024-07-01' or '2024-07-01 10:30'. To compare texts, use "==" or "===".`,
    ];
  }
  return undefined;
}

/** A number written out, or arithmetic over nothing but such numbers. */
function isNumber(node: jsep.Expression): boolean {
  if (node.type === 'Literal') return typeof (node as jsep.Literal).value === 'number';
  if (node.type === 'UnaryExpression') return isNumber((node as jsep.UnaryExpression).argument);
  if (!isBinary(node)) return false;
  let rest: jsep.Expression = node;
  for (; isBinary(rest); rest = rest.left) if (!isNumber(rest.right)) return false;
  return isNumber(rest);
}
