/**
 * The date a text names, when it is written year first — what `<`, `>`, `<=` and `>=` compare
 * two dates by.
 *
 * `2024-02-27`, `2024/02/27` and `2024.02.27`, alone or followed by a time: `2024-02-27 10:30`,
 * `2024-02-27T10:30:15.250Z`, `2024-02-27T10:30+02:00`. No other spelling is read. `03/04/2024` is
 * the third of April in one country and the fourth of March in another, and a guess would put
 * rows in the wrong order without a word.
 */

import { daysInMonth, toEpochMillis } from '../date/calendar.js';

/** Whole seconds since 1970 in UTC, and the nanoseconds after them. */
export type Moment = readonly [seconds: number, nanos: number];

const YEAR_FIRST =
  /^([0-9]{4})([./-])([0-9]{2})\2([0-9]{2})(?:[T ]([0-9]{2}):([0-9]{2})(?::([0-9]{2})(?:\.([0-9]{1,9}))?)?(?: ?(Z|[+-][0-9]{2}:?[0-9]{2}))?)?$/;

/** The moment `text` names, or undefined when it is no date written year first. */
export function momentOf(text: string): Moment | undefined {
  const match = YEAR_FIRST.exec(text.trim());
  if (!match) return undefined;
  const part = (i: number): number => Number(match[i] ?? 0);
  const [year, month, day] = [part(1), part(3), part(4)];
  const [hour, minute, second] = [part(5), part(6), part(7)];
  if (year < 1 || month < 1 || month > 12 || day < 1 || day > daysInMonth(year, month)) {
    return undefined;
  }
  if (hour > 23 || minute > 59 || second > 59) return undefined;
  const ahead = secondsAhead(match[9]);
  if (ahead === undefined) return undefined;
  const local = toEpochMillis({ year, month, day, hour, minute, second, millisecond: 0 }) / 1000;
  return [local - ahead, Number((match[8] ?? '').padEnd(9, '0'))];
}

/** Below zero when `a` comes first, above when `b` does, and zero when they are one moment. */
export function compareMoments(a: Moment, b: Moment): number {
  return a[0] - b[0] || a[1] - b[1];
}

/** How far ahead of UTC `+02:00` is, in seconds. A time without a zone is in UTC. */
function secondsAhead(zone: string | undefined): number | undefined {
  if (zone === undefined || zone === 'Z') return 0;
  const hours = Number(zone.slice(1, 3));
  const minutes = Number(zone.slice(-2));
  if (hours > 23 || minutes > 59) return undefined;
  return (zone.startsWith('-') ? -1 : 1) * (hours * 3600 + minutes * 60);
}
