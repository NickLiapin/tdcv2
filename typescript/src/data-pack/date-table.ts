/**
 * The date words a locale ships — `DATE_LOCALE.json` beside its name lists.
 *
 * Months (with the in-a-date form every shipped file carries), weekdays, and the `L`/`LL` layouts.
 * `LLL`/`LLLL` are taken when the file writes them and derived otherwise — `LL` plus the time, the
 * weekday in front — because a derived long form in the right language beats a fully English date.
 */

import { readFileSync } from 'node:fs';

import type { DateLocale } from '../date/locale-tables.js';
import { decodeUtf8, notUtf8, plainText } from '../lib/plain-text.js';

/**
 * The table in the file, or the sentence about what is wrong with it; nothing when there is no file.
 *
 * The sentence is for a date that needs the table. Said while the packs are listed, it would stop
 * runs that print no date at all.
 */
export function readDateTable(path: string, name: string): DateLocale | string | undefined {
  let bytes: Buffer;
  try {
    bytes = readFileSync(path);
  } catch {
    return undefined; // most locale folders ship none, and that is fine
  }
  let text: string;
  try {
    text = plainText(decodeUtf8(bytes, path));
  } catch {
    return `data-pack file ${notUtf8(path)}`;
  }
  let raw: unknown;
  try {
    raw = JSON.parse(text);
  } catch {
    return `data-pack file "${path}" is not valid JSON`;
  }
  const table = fieldsOf(raw);
  const formats = fieldsOf(table['formats']);
  const fault = faultOf(table, formats);
  if (fault !== undefined) return `data-pack file "${path}" has no ${fault}`;
  const inDate = table['monthsInDate'] as readonly string[] | undefined;
  const LL = formats['LL'] as string;
  const long = (key: string, derived: string): string => {
    const written = formats[key];
    return typeof written === 'string' ? written : derived;
  };
  return {
    name,
    months: table['months'] as readonly string[],
    ...(inDate ? { monthsInDate: inDate } : {}),
    monthsShort: table['monthsShort'] as readonly string[],
    weekdays: table['weekdays'] as readonly string[],
    weekdaysShort: table['weekdaysShort'] as readonly string[],
    formats: {
      L: formats['L'] as string,
      LL,
      LLL: long('LLL', `${LL} HH:mm`),
      LLLL: long('LLLL', `dddd, ${LL} HH:mm`),
    },
  };
}

const LISTS: readonly (readonly [string, number])[] = [
  ['months', 12],
  ['monthsShort', 12],
  ['weekdays', 7],
  ['weekdaysShort', 7],
  ['monthsInDate', 12],
];

/** The first field the table cannot do without, or that is there and unreadable. */
function faultOf(
  table: Readonly<Record<string, unknown>>,
  formats: Readonly<Record<string, unknown>>,
): string | undefined {
  for (const [key, length] of LISTS) {
    const value = table[key];
    if (key === 'monthsInDate' && value === undefined) continue;
    const whole =
      Array.isArray(value) && value.length === length && value.every((x) => typeof x === 'string');
    if (!whole) return `list of ${String(length)} names in "${key}"`;
  }
  const missing = ['L', 'LL'].find((key) => typeof formats[key] !== 'string');
  return missing === undefined ? undefined : `"${missing}" in "formats"`;
}

function fieldsOf(value: unknown): Readonly<Record<string, unknown>> {
  return typeof value === 'object' && value !== null ? (value as Record<string, unknown>) : {};
}
