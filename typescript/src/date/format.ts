/**
 * Portable Moment-like date formatter subset.
 */

import { utcWeekday } from './calendar.js';
import { resolveDateLocale } from './locale.js';
import { DateRuntimeError, type PlainDateTime } from './types.js';

const TOKENS = [
  'YYYY',
  'MMMM',
  'dddd',
  'MMM',
  'ddd',
  'SSS',
  'YY',
  'MM',
  'DD',
  'HH',
  'mm',
  'ss',
  'ZZ',
  'M',
  'D',
  'H',
  'm',
  's',
  'Z',
] as const;

type DateToken = (typeof TOKENS)[number];

export function formatDateTime(
  value: PlainDateTime,
  format: string | undefined,
  localeName: string | undefined,
): string {
  const locale = resolveDateLocale(localeName);
  const expanded = expandNamed(format ?? 'L', locale.formats);
  let out = '';
  // Whether the month stands beside a day: one already rendered, or, in a locale whose own
  // long date puts the month first, one anywhere in the format. `MMMM` reads it to choose
  // between the two month forms — see `renderToken`.
  let besideDay = monthLeads(locale.formats.LL) && indexOutside(expanded, 'D') >= 0;
  for (let i = 0; i < expanded.length;) {
    const ch = expanded[i];
    if (ch === '[') {
      const end = expanded.indexOf(']', i + 1);
      if (end < 0) throw new DateRuntimeError(`date format: unterminated literal "${expanded}"`);
      out += expanded.slice(i + 1, end);
      i = end + 1;
      continue;
    }

    const token = TOKENS.find((candidate) => expanded.startsWith(candidate, i));
    if (token) {
      out += renderToken(token, value, locale, besideDay);
      if (token === 'D' || token === 'DD') besideDay = true;
      i += token.length;
      continue;
    }

    out += ch ?? '';
    i += 1;
  }
  return out;
}

/** Where `letter` first stands outside `[literal text]`, or -1. */
function indexOutside(format: string, letter: string): number {
  let literal = false;
  for (let i = 0; i < format.length; i++) {
    const ch = format[i];
    if (ch === '[') literal = true;
    else if (ch === ']') literal = false;
    else if (!literal && ch === letter) return i;
  }
  return -1;
}

/** Does a locale's long date print the month and then the day, as Lithuanian does? */
function monthLeads(longDate: string): boolean {
  const month = indexOutside(longDate, 'M');
  return month >= 0 && month < indexOutside(longDate, 'D');
}

/**
 * Replace every named format with the tokens it stands for, once.
 *
 * Bracketed text is skipped, so `[LL]` stays the literal letters. The result is NOT
 * expanded again: a locale's own `LL` is written in plain tokens, and a second pass could
 * only find a name a locale had put there — which would be a loop, not a feature.
 */
function expandNamed(
  format: string,
  formats: Readonly<Record<'L' | 'LL' | 'LLL' | 'LLLL', string>>,
): string {
  let out = '';
  for (let i = 0; i < format.length;) {
    if (format[i] === '[') {
      const end = format.indexOf(']', i + 1);
      if (end < 0) {
        // Left for the scanner to report, so the message names the same thing it always did.
        out += format.slice(i);
        break;
      }
      out += format.slice(i, end + 1);
      i = end + 1;
      continue;
    }
    const name = NAMED_FORMATS.find((candidate) => format.startsWith(candidate, i));
    if (name !== undefined) {
      out += namedFormat(name, formats);
      i += name.length;
      continue;
    }
    out += format[i] ?? '';
    i += 1;
  }
  return out;
}

/**
 * The letters a TOKEN is spelled with, plus the two a reader arrives with from elsewhere.
 *
 * `A`/`a` is Moment's AM/PM and `h` its 12-hour clock; TDC has neither, and a format
 * carrying them was written by somebody expecting them to work. Letters outside this set
 * — the `o` and `f` of `of`, the `t` and `e` of `date:` — are ordinary words, and a word
 * beside a date is a reasonable thing to write unbracketed.
 */
const TOKEN_LETTERS = new Set(Array.from('YMDdHhmsSZAaL'));

/**
 * Letters that are tokens in Moment, Java or .NET and mean nothing here.
 *
 * Refused only when a run of one of them stands on its own: `yyyy` and `Q` are, `by` and
 * `Week` are words. `e` is left out though Moment has it, because a lone `e` is the "and"
 * of Italian and Portuguese.
 */
const FOREIGN_LETTERS = new Set(Array.from('yQwWXxkEGg'));

/** The number tokens Moment turns into an ordinal with an `o`: `Do` is its "11th". */
const ORDINAL_TOKENS: ReadonlySet<string> = new Set(['D', 'DD', 'M', 'MM']);

/**
 * The whole run when `token` is only the start of a longer one of the same letter.
 *
 * `DDD` is the day of the year in Moment and Java. Here it was read as `DD` and `D` and printed
 * the day twice, `055`; `MMMMM` gave `March3` and `HHH` gave `077`.
 */
function longerRun(format: string, at: number, token: string): string | undefined {
  const letter = token.charAt(0);
  if (token !== letter.repeat(token.length) || format[at + token.length] !== letter) {
    return undefined;
  }
  let end = at;
  while (format[end] === letter) end += 1;
  return format.slice(at, end);
}

/** A token somebody expected to work, and the one they most likely want. */
export interface UnknownDateToken {
  readonly text: string;
  readonly instead?: string;
}

/**
 * `LT` and `LTS`, which are the hour in Moment. Here they were the date and a letter,
 * `10/18/2024T`. A `T` with an hour after it stays the letter: `LTHH:mm`.
 */
function localClock(format: string, at: number): UnknownDateToken | undefined {
  if (format.startsWith('LTS', at)) return { text: 'LTS', instead: 'HH:mm:ss' };
  if (!format.startsWith('LT', at) || /^[Hh]/.test(format.slice(at + 2))) return undefined;
  return { text: 'LT', instead: 'HH:mm' };
}

/**
 * The first thing in a format that was written as a token and is not one.
 *
 * Same walk the formatter does, so what is found here is exactly what would have been
 * printed as literal text there. A near-miss token used to pass validation and then print
 * itself: `hh:mm A` gave `hh:00 A`, `YYY` gave `24Y`, `DD.MM.yyyy` gave `28.11.yyyy`, and
 * the run said nothing.
 */
export function unknownDateToken(format: string): UnknownDateToken | undefined {
  const tokenAt = (i: number): string | undefined =>
    NAMED_FORMATS.find((candidate) => format.startsWith(candidate, i)) ??
    TOKENS.find((candidate) => format.startsWith(candidate, i));
  const isWordLetter = (i: number): boolean =>
    /^[A-Za-z]$/.test(format[i] ?? '') && tokenAt(i) === undefined;

  // Whether the character before `i` was a letter printed as text, so that `i` continues a
  // word rather than starting one.
  let inWord = false;
  for (let i = 0; i < format.length;) {
    if (format[i] === '[') {
      const end = format.indexOf(']', i + 1);
      if (end < 0) throw new DateRuntimeError(`date format: unterminated literal "${format}"`);
      i = end + 1;
      inWord = false;
      continue;
    }
    const token = tokenAt(i);
    const clock = token === 'L' ? localClock(format, i) : undefined;
    if (clock !== undefined) return clock;
    if (token !== undefined) {
      const run = longerRun(format, i, token);
      if (run !== undefined) return { text: run };
      i += token.length;
      inWord = false;
      if (ORDINAL_TOKENS.has(token) && format[i] === 'o' && !isWordLetter(i + 1)) {
        return { text: `${token}o`, instead: token };
      }
      continue;
    }
    const letter = format[i] ?? '';
    if (TOKEN_LETTERS.has(letter)) {
      // The whole run, so the message names what the writer typed rather than one letter.
      let end = i;
      while (end < format.length && TOKEN_LETTERS.has(format[end] ?? '')) end += 1;
      return { text: format.slice(i, end) };
    }
    if (!inWord && FOREIGN_LETTERS.has(letter)) {
      let end = i;
      while (format[end] === letter) end += 1;
      if (!isWordLetter(end)) {
        const text = format.slice(i, end);
        return letter === 'y' ? { text, instead: text.length === 2 ? 'YY' : 'YYYY' } : { text };
      }
    }
    inWord = isWordLetter(i);
    i += 1;
  }
  return undefined;
}

export function validateDateFormat(format: string): void {
  const unknown = unknownDateToken(format);
  if (unknown === undefined) return;
  throw new DateRuntimeError(
    `date format: "${unknown.text}" is not a token — ` +
      `write it as [${unknown.text}] if it is meant to be literal text`,
  );
}

/**
 * The minutes token of a format that has no other clock in it, or `undefined`.
 *
 * `mm` is minutes, while `%m` and a hand-written `yyyy-mm-dd` mean the month, so
 * the lowercase month is an easy habit to bring in. A format with minutes and
 * neither an hour nor a second beside them almost always means the month, and a
 * date drawn without a time then prints month `00` on every row while the run says
 * nothing. A clock part anywhere in the format, a named one included, means the
 * minutes were meant. Walked the way {@link validateDateFormat} walks, so a
 * bracketed literal is never read as a token.
 */
export function minutesWithoutClock(format: string): string | undefined {
  let minutes: string | undefined;
  for (let i = 0; i < format.length;) {
    if (format[i] === '[') {
      const end = format.indexOf(']', i + 1);
      if (end < 0) return undefined;
      i = end + 1;
      continue;
    }
    const named = NAMED_FORMATS.find((candidate) => format.startsWith(candidate, i));
    if (named !== undefined) {
      if (!DATE_ONLY_NAMED.has(named)) return undefined;
      i += named.length;
      continue;
    }
    const token = TOKENS.find((candidate) => format.startsWith(candidate, i));
    if (token !== undefined) {
      if (CLOCK_TOKENS.has(token)) return undefined;
      if (token === 'mm' || token === 'm') minutes ??= token;
      i += token.length;
      continue;
    }
    i += 1;
  }
  return minutes;
}

/** Hours and seconds: the company that makes a minutes token mean minutes. */
const CLOCK_TOKENS: ReadonlySet<string> = new Set(['HH', 'H', 'ss', 's', 'SSS']);

/** The named formats that print no time of day. */
const DATE_ONLY_NAMED: ReadonlySet<string> = new Set(['L', 'LL', 'ISO']);

/** The parts of a date a format can print, coarsest first; a part's number is its place here. */
const DATE_PARTS = ['year', 'month', 'day', 'hour', 'minute', 'second', 'millisecond'] as const;

/** The part each token prints. A two-digit year names no year, and a weekday names no date. */
const TOKEN_PART: Readonly<Partial<Record<DateToken, number>>> = {
  YYYY: 1,
  MMMM: 2,
  MMM: 2,
  MM: 2,
  M: 2,
  DD: 3,
  D: 3,
  HH: 4,
  H: 4,
  mm: 5,
  m: 5,
  ss: 6,
  s: 6,
  SSS: 7,
};

/**
 * How much of a date `format` prints: 1 for the year alone, 2 for the year and the month, 3 for a
 * whole day, up to 7 for milliseconds. 0 when what it prints does not name one moment, because a
 * part is left out above one that is there: `DD.MM` could be a day of any year.
 *
 * Every locale's `L` and `LL` print a whole day and its `LLL` and `LLLL` the hour and the minute
 * too, so the answer is the same in any language.
 */
export function printedParts(format: string): number {
  const printed = new Set<number>();
  for (let i = 0; i < format.length;) {
    if (format[i] === '[') {
      const end = format.indexOf(']', i + 1);
      if (end < 0) return 0;
      i = end + 1;
      continue;
    }
    const named = NAMED_FORMATS.find((candidate) => format.startsWith(candidate, i));
    if (named !== undefined) {
      const upTo = DATE_ONLY_NAMED.has(named) ? 3 : named === 'ISO_TIME' ? 6 : 5;
      for (let part = 1; part <= upTo; part++) printed.add(part);
      i += named.length;
      continue;
    }
    const token = TOKENS.find((candidate) => format.startsWith(candidate, i));
    const part = token && TOKEN_PART[token];
    if (part !== undefined) printed.add(part);
    i += token?.length ?? 1;
  }
  const finest = Math.max(0, ...printed);
  return printed.size === finest ? finest : 0;
}

/** `value` with every part after the first `parts` at its start: what a cell printing them says. */
export function keepParts(value: PlainDateTime, parts: number): PlainDateTime {
  const out = { ...value };
  DATE_PARTS.forEach((part, i) => {
    if (i >= parts) out[part] = i < 3 ? 1 : 0;
  });
  return out;
}

/**
 * The named formats, longest first — the order the scanner has to try them in.
 *
 * `LLLL` before `LLL` before `LL` before `L`, and `ISO_TIME` before `ISO`, or a longer
 * name is read as a shorter one followed by letters nobody asked for.
 */
const NAMED_FORMATS = ['LLLL', 'LLL', 'LL', 'L', 'ISO_TIME', 'ISO'] as const;

type NamedFormat = (typeof NAMED_FORMATS)[number];

/**
 * What a named format stands for.
 *
 * These are TOKENS, not whole formats. The reference table documents them beside `YYYY`
 * and `MM`, and a reader who writes `LL [at] HH:mm` is owed the date the table promises.
 * They used to be matched against the WHOLE format string, so `LL` alone worked and
 * `LL HH:mm` printed the literal text `LL 00:00` — the config was accepted, the run
 * succeeded, and the file was wrong. That is the failure this project exists to refuse.
 */
function namedFormat(
  name: NamedFormat,
  formats: Readonly<Record<'L' | 'LL' | 'LLL' | 'LLLL', string>>,
): string {
  if (name === 'ISO') return 'YYYY-MM-DD';
  if (name === 'ISO_TIME') return 'YYYY-MM-DDTHH:mm:ss';
  return formats[name];
}

/**
 * `besideDay` — whether the month stands in a date rather than on its own.
 *
 * Half the world writes the month differently depending on whether a day
 * number stands beside it. Slovak says `január` on its own and `15. januára
 * 2026` in a date; Finnish says `tammikuu` and `15. tammikuuta 2026`; Czech,
 * Croatian, Russian and Ukrainian all do the same. English and Hungarian do
 * not, and put the month first anyway.
 *
 * The rule is the one Moment settled on and every shipped `DATE_LOCALE.json`
 * already assumes: `MMMM` renders the in-date form when a day token came
 * BEFORE it, and the standalone form otherwise. It falls out of the format
 * string alone, so all five implementations can apply it identically:
 *
 *   D. MMMM YYYY      -> in-date     (Slovak, Czech, Finnish, Russian)
 *   MMMM D, YYYY      -> standalone  (English)
 *   YYYY. MMMM D.     -> standalone  (Hungarian, which wants the nominative)
 *   dddd, D MMMM YYYY -> in-date     (`dddd` is a weekday, not a day number)
 *
 * A locale whose own long date (`LL`) puts the month BEFORE the day has no use for that order:
 * Lithuanian writes `2024 m. sausio 5 d.`, Basque `2024ko urtarrilaren 5a`. There the month
 * takes its in-date form whenever the format holds a day at all, on either side.
 *
 * A locale with no such distinction sets `monthsInDate` equal to `months`, so
 * the branch costs it nothing.
 */
function renderToken(
  token: DateToken,
  value: PlainDateTime,
  locale: ReturnType<typeof resolveDateLocale>,
  besideDay: boolean,
): string {
  switch (token) {
    case 'YYYY':
      return pad(value.year, 4);
    case 'YY':
      return pad(value.year % 100, 2);
    case 'MMMM':
      return (
        (besideDay ? (locale.monthsInDate ?? locale.months) : locale.months)[value.month - 1] ?? ''
      );
    case 'MMM':
      // The same rule one size down: Russian writes `март` alone and `15 мар.` in a date.
      return (
        (besideDay ? (locale.monthsShortInDate ?? locale.monthsShort) : locale.monthsShort)[
          value.month - 1
        ] ?? ''
      );
    case 'MM':
      return pad(value.month, 2);
    case 'M':
      return String(value.month);
    case 'DD':
      return pad(value.day, 2);
    case 'D':
      return String(value.day);
    case 'dddd':
      return locale.weekdays[utcWeekday(value)] ?? '';
    case 'ddd':
      return locale.weekdaysShort[utcWeekday(value)] ?? '';
    case 'HH':
      return pad(value.hour, 2);
    case 'H':
      return String(value.hour);
    case 'mm':
      return pad(value.minute, 2);
    case 'm':
      return String(value.minute);
    case 'ss':
      return pad(value.second, 2);
    case 's':
      return String(value.second);
    case 'SSS':
      return pad(value.millisecond, 3);
    case 'Z':
      return '+00:00';
    case 'ZZ':
      return '+0000';
  }
}

function pad(value: number, length: number): string {
  return String(value).padStart(length, '0');
}
