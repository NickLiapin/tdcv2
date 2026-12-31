/**
 * Validation for `<gen type="date">` and date template attributes.
 */

import {
  DATE_LOCALE_NAMES,
  DateRuntimeError,
  dateLocaleFault,
  isKnownDateLocale,
  parseDateRangeValue,
  parseDateTimeStrict,
  parseLegacyDateRange,
  toEpochMillis,
  STEP_SYNTAX,
  WEEKDAY_NAMES,
} from '../date/index.js';
import {
  type Diagnostic,
  attrValueRange,
  closestMatch,
  formatCandidates,
  nodeRange,
} from '../errors/index.js';
import type {
  AttrContext,
  OpenCloseElementContext,
  SelfClosingElementContext,
} from '../generated/TDCParser.js';
import { dateAxis, NO_DAY_KEPT_HINT, noDayKept, parsePrecision } from '../generators/date.js';
import { fixesWeekday, parseStep, parseWeekdays } from '../date/index.js';
import { extractAttrs } from '../processor/walk.js';
import { checkDateFormatAttr } from './date-format-attr.js';
import { checkGenDateOffset } from './date-offset.js';
import { plainWhole } from '../lib/plain-number.js';

export function checkGenDate(
  gen: OpenCloseElementContext | SelfClosingElementContext,
  declaredAbove: readonly string[],
  diagnostics: Diagnostic[],
  envLocale = '',
  repeating: readonly string[] = [],
  pooled: ReadonlySet<string> = new Set(),
): void {
  const attrs = gen.attr();
  const attrMap = extractAttrs(attrs);
  checkEnvLocaleHasDates(gen, attrMap, envLocale, diagnostics);
  // `of=` makes this an OFFSET rather than a draw: a different set of attributes
  // configures it, and a different set of mistakes is possible. Its own checks
  // REPLACE the ones below rather than joining them — everything here is about
  // how a draw is bounded, so it would be a second complaint about the same
  // attribute, naming a rule that no longer applies to it.
  if ((attrMap['of'] ?? '').trim() !== '') {
    checkGenDateOffset(gen, declaredAbove, diagnostics, repeating, pooled);
    return;
  }
  checkDateCommonAttrs(attrs, diagnostics);
  checkDatePlusWithoutOf(attrs, diagnostics);
  checkDateStep(attrs, attrMap, diagnostics);
  checkDateWeekdays(attrs, attrMap, diagnostics);

  const value = attrMap['value']?.trim();
  const fromAttr = findAttr(attrs, 'from');
  const toAttr = findAttr(attrs, 'to');
  const rangeAttr = findAttr(attrs, 'range');

  // `from=` with no `to=` is an OPEN axis when the range is WALKED: row i is
  // start + i steps, and `count` decides the length. Requiring an end there meant
  // working out what date the millionth day falls on in order to write it down.
  // On a DRAWN date one end still means nothing, so TDC150 stays for that.
  const walked = (attrMap['order'] ?? '').trim() === 'sequential';
  const openAxis = walked && fromAttr !== undefined && toAttr === undefined;
  if (!openAxis && (fromAttr || toAttr) && (!fromAttr || !toAttr)) {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...nodeRange(gen),
      message: '<gen type="date"> requires both "from" and "to" when either is used',
      hint: 'Use from="2020-01-01" to="2025-12-31" or value="2020-01-01..2025-12-31".',
      code: 'TDC150',
    });
    return;
  }

  checkOneSpelling(gen, value, fromAttr ?? toAttr, rangeAttr, diagnostics);

  try {
    if (fromAttr) parseDateTimeStrict(attrMap['from'] ?? '');
    if (toAttr) parseDateTimeStrict(attrMap['to'] ?? '');
    if (rangeAttr) parseDateRangeValue(attrMap['range'] ?? '');
    if (value !== undefined && value.length > 0) validateDateValue(value);
    checkBirthAges(attrs);
    checkNotReversed(gen, attrs, attrMap, diagnostics);
  } catch (err) {
    const attr = findPrimaryDateAttr(attrs);
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...(attr ? attrValueRange(attr) : nodeRange(gen)),
      message: err instanceof Error ? err.message : String(err),
      hint: 'Examples: value="2020-01-01..2025-12-31", value="birth", value="today", or value="now".',
      code: 'TDC151',
    });
  }
}

export function checkDateRangeTemplate(
  gen: OpenCloseElementContext | SelfClosingElementContext,
  diagnostics: Diagnostic[],
): void {
  const attrs = gen.attr();
  const attrMap = extractAttrs(attrs);
  const rangeAttr = findAttr(attrs, 'range');
  if (rangeAttr === undefined || attrMap['range'] === undefined) {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...nodeRange(gen),
      message: `<gen value="date.range"> requires a "range" attribute`,
      hint: 'Syntax: range="YYYY.MM.DD - YYYY.MM.DD".',
      code: 'TDC072',
    });
    return;
  }
  try {
    const { start, end } = parseLegacyDateRange(attrMap['range']);
    checkDateCommonAttrs(attrs, diagnostics);
    if (toEpochMillis(start.value) > toEpochMillis(end.value)) {
      const [first = '', last = ''] = attrMap['range'].split('-').map((s) => s.trim());
      diagnostics.push(
        reversedRange(attrValueRange(rangeAttr), first, last, `"${last} - ${first}"`),
      );
    }
  } catch (err) {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(rangeAttr),
      message: err instanceof Error ? err.message : String(err),
      hint: 'Expected two valid dates in "YYYY.MM.DD - YYYY.MM.DD" form.',
      code: 'TDC073',
    });
  }
}

export function checkBirthDateTemplate(
  gen: OpenCloseElementContext | SelfClosingElementContext,
  diagnostics: Diagnostic[],
): void {
  const attrs = gen.attr();
  try {
    checkDateCommonAttrs(attrs, diagnostics);
    checkBirthAges(attrs);
  } catch (err) {
    const attr = findPrimaryDateAttr(attrs);
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...(attr ? attrValueRange(attr) : nodeRange(gen)),
      message: err instanceof Error ? err.message : String(err),
      code: 'TDC151',
    });
  }
}

function validateDateValue(value: string): void {
  if (value === 'birth' || value === 'today' || value === 'now') return;
  if (value.includes('..')) {
    parseDateRangeValue(value);
    return;
  }
  parseDateTimeStrict(value);
}

function checkDateCommonAttrs(attrs: readonly AttrContext[], diagnostics: Diagnostic[]): void {
  const attrMap = extractAttrs(attrs);
  checkDateFormatAttr(attrs, diagnostics);

  const localAttr = findAttr(attrs, 'local');
  const local = attrMap['local'];
  const fault = local === undefined ? undefined : dateLocaleFault(local);
  if (localAttr && fault !== undefined) {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(localAttr),
      message: fault,
      code: 'TDC170',
    });
  } else if (localAttr && local !== undefined && !isKnownDateLocale(local)) {
    const suggestion = closestMatch(local, DATE_LOCALE_NAMES);
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(localAttr),
      message: `unknown date locale "${local}"`,
      ...(suggestion ? { suggestion: `did you mean "${suggestion}"?` } : {}),
      hint:
        `Built-in date locales: ${formatCandidates(DATE_LOCALE_NAMES)} — and any locale ` +
        'whose data pack ships a DATE_LOCALE.json is known once its packs are installed.',
      code: 'TDC153',
    });
  }

  const precisionAttr = findAttr(attrs, 'precision');
  if (precisionAttr) {
    try {
      parsePrecision(attrMap['precision']);
    } catch (err) {
      diagnostics.push({
        severity: 'error',
        source: 'validator',
        ...attrValueRange(precisionAttr),
        message: err instanceof Error ? err.message : String(err),
        code: 'TDC154',
      });
    }
  }
}

function checkBirthAges(attrs: readonly AttrContext[]): void {
  const attrMap = extractAttrs(attrs);
  const oldest = parseAge(attrMap['oldest'], 80, 'oldest');
  const youngest = parseAge(attrMap['youngest'], 10, 'youngest');
  if (youngest > oldest) {
    throw new DateRuntimeError('date generator: youngest must be less than or equal to oldest');
  }
}

function parseAge(raw: string | undefined, fallback: number, name: string): number {
  if (raw === undefined) return fallback;
  const value = plainWhole(raw);
  if (!Number.isSafeInteger(value) || value < 0 || value > 150) {
    throw new DateRuntimeError(`date generator: ${name} must be an integer from 0 to 150`);
  }
  return value;
}

function findPrimaryDateAttr(attrs: readonly AttrContext[]): AttrContext | undefined {
  return (
    findAttr(attrs, 'value') ??
    findAttr(attrs, 'range') ??
    findAttr(attrs, 'from') ??
    findAttr(attrs, 'to') ??
    findAttr(attrs, 'oldest') ??
    findAttr(attrs, 'youngest')
  );
}

function findAttr(attrs: readonly AttrContext[], name: string): AttrContext | undefined {
  for (const attr of attrs) {
    if (attr._attrName?.text === name) return attr;
  }
  return undefined;
}

/**
 * `plus=` on a date that is not measured from anything.
 *
 * `plus=` belongs to the offset and nothing else reads it, so a lone `plus="3d"` was
 * dropped in silence and the column came out as ordinary drawn dates. "Shift this
 * column by three days" is the natural misreading of it — and this generator's whole
 * design is that `step` and `weekdays` are refused rather than ignored for exactly
 * this reason. `plus` now joins them, with the mirror of the `of=` without `plus=`
 * message and the same code.
 */
function checkDatePlusWithoutOf(attrs: readonly AttrContext[], diagnostics: Diagnostic[]): void {
  const plusAttr = findAttr(attrs, 'plus');
  if (!plusAttr) return;
  diagnostics.push({
    severity: 'error',
    source: 'validator',
    ...attrValueRange(plusAttr),
    message: '<gen type="date" plus="…"> does not say what it is measured from',
    hint:
      'Add of="Name" to measure from another date column — plus= is how far from it, and on ' +
      'its own there is nothing to be far from. To move every drawn date, move the range.',
    code: 'TDC264',
  });
}

/**
 * `step=` on a walked date range — and the two ways to write it that mean nothing.
 *
 * An unknown unit would silently fall back to days, so a config asking for
 * `step="fortnight"` would render a year of consecutive days and look right at a
 * glance. And `step=` without `order="sequential"` is read by nothing at all: the
 * range is still drawn at random, which is the harder mistake to see because the
 * dates ARE inside the range the config named.
 */
function checkDateStep(
  attrs: readonly AttrContext[],
  attrMap: Readonly<Record<string, string>>,
  diagnostics: Diagnostic[],
): void {
  const stepAttr = findAttr(attrs, 'step');
  if (!stepAttr) return;
  const raw = (attrMap['step'] ?? '').trim();

  const parsed = parseStep(raw);
  if (!parsed.ok) {
    // The two failures read differently because they ARE different: one is a
    // spelling nobody meant, the other a step whose meaning would depend on
    // which half was applied first.
    const mixed = parsed.reason === 'mixed';
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(stepAttr),
      message: mixed
        ? `step="${raw}" mixes a calendar unit with a fixed one`
        : `step="${raw}" is not a step this engine can walk`,
      hint: mixed
        ? 'A month is 28 to 31 days, so "one month and fifteen days" depends on which is applied first. Write one or the other: 45d, or 1mo.'
        : `Write ${STEP_SYNTAX}. A bare number means days, so step="2" is every other day.`,
      code: 'TDC247',
    });
    return;
  }

  if ((attrMap['order'] ?? '').trim() !== 'sequential') {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(stepAttr),
      message: `step="${raw}" has no order="sequential" on the same <gen> — nothing walks the range`,
      hint: 'Add order="sequential" to walk the range one step at a time, or remove step= and let the dates be drawn at random.',
      code: 'TDC248',
    });
  }
}

/**
 * `weekdays="mon..fri"` — which weekdays a walked axis keeps.
 *
 * A FILTER, not a step: the spacing stops being even, since Friday to Monday is
 * a three-day jump. That is why it is a separate attribute — one word for both
 * operations would stop them being combinable, and "every 15 minutes, but only
 * on working days" is exactly what gets asked for.
 */
function checkDateWeekdays(
  attrs: readonly AttrContext[],
  attrMap: Readonly<Record<string, string>>,
  diagnostics: Diagnostic[],
): void {
  const daysAttr = findAttr(attrs, 'weekdays');
  if (!daysAttr) return;
  const raw = (attrMap['weekdays'] ?? '').trim();

  if (parseWeekdays(raw) === undefined) {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(daysAttr),
      message: `unknown weekday in weekdays="${raw}"`,
      hint: `Names are ${WEEKDAY_NAMES.join(', ')} — a span like "mon..fri" or a list like "sun,wed".`,
      code: 'TDC249',
    });
    return;
  }

  if ((attrMap['order'] ?? '').trim() !== 'sequential') {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(daysAttr),
      message: `weekdays="${raw}" has no order="sequential" on the same <gen> — nothing walks the range`,
      hint: 'Add order="sequential" to walk the range and keep only these days, or remove weekdays= and let the dates be drawn at random.',
      code: 'TDC248',
    });
    return;
  }

  const step = parseStep(attrMap['step']);
  if (step.ok && fixesWeekday(step.step)) {
    // Two different reasons wear one code, and they must not wear one sentence.
    //
    // A whole number of weeks really does land on the same weekday every time,
    // so the filter matches every row or none. Measured on the STEP rather than
    // on its spelling, so `14d` is caught as surely as `2w`.
    //
    // A CALENDAR step does not: 15 January 2026 is a Thursday, 15 February a
    // Sunday, 15 March a Sunday, 15 April a Wednesday. Saying it "already fixes
    // the weekday" was simply false, and a reader who checked would find it out.
    // The combination is still refused — a month holds a different number of
    // days each time, so which rows survive is a property of the calendar and
    // not of anything the config said — but it is refused for its own reason.
    const written = (attrMap['step'] ?? '').trim();
    const wholeWeeks = step.step.months === 0;
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(daysAttr),
      message: wholeWeeks
        ? `weekdays="${raw}" cannot narrow step="${written}" — that step already fixes the weekday`
        : `weekdays="${raw}" cannot narrow step="${written}" — a calendar step is not measured in days`,
      hint: wholeWeeks
        ? 'A whole number of weeks lands on the same weekday every time, so this would match every row or none. Use a step that is not a multiple of a week, or drop weekdays=.'
        : 'A month and a year hold a different number of days each time, so which rows survive the filter follows the calendar rather than anything written here. Use a step measured in days or hours, or drop weekdays=.',
      code: 'TDC250',
    });
    return;
  }

  if (walksNoSuchDay(attrMap)) {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(daysAttr),
      message: noDayKept(raw),
      hint: NO_DAY_KEPT_HINT,
      code: 'TDC250',
    });
  }
}

/**
 * Does the walk, as written, hold none of the days `weekdays=` keeps?
 *
 * Asked only of dates written out in the config. `today`, `birth` and a date with no range at all
 * depend on the clock, so the run answers for them; a range that does not read or runs backwards
 * has its own diagnostic.
 */
function walksNoSuchDay(attrMap: Readonly<Record<string, string>>): boolean {
  const value = (attrMap['value'] ?? '').trim();
  if (value === 'today' || value === 'now' || value === 'birth') return false;
  if (value === '' && attrMap['from'] === undefined && attrMap['range'] === undefined) return false;
  try {
    return dateAxis(attrMap, 'en', 0).size === 0;
  } catch {
    return false;
  }
}

/**
 * Tokens whose OUTPUT is words rather than digits, plus the `L` family, whose
 * layout is itself a per-locale fact (`M/D/YYYY` against `D.M.YYYY`).
 *
 * Bracketed text is stripped first: `[LL]` is a literal, not a token.
 */
function formatReadsTheLocale(format: string | undefined): boolean {
  if (format === undefined || format.trim() === '') return true; // the default is `L`
  const outside = format.replace(/\[[^\]]*\]/g, '');
  return /MMMM|MMM|dddd|ddd|L/.test(outside);
}

/**
 * `<env local="af">` with a date the run will render in ENGLISH.
 *
 * The same value is refused outright on `<gen type="date" local="af">` (TDC153)
 * and silently downgraded here, which is the asymmetry worth ending: a locale
 * can be a perfectly good source of NAMES and still ship no month names, and
 * `<env local=>` is the one place where refusing it would be wrong — it would
 * forbid the Afrikaans name pack because Afrikaans dates are missing.
 *
 * So this warns rather than refuses, and only when the format actually reads
 * the locale. `format="YYYY-MM-DD"` is the same in every language and says
 * nothing here; a missing `format=` does, because the default `L` is a layout
 * the locale chooses. *
 * A table that is there and cannot be read is another matter: the author meant
 * these dates to be translated, so it is an error in both places.
 */
function checkEnvLocaleHasDates(
  gen: OpenCloseElementContext | SelfClosingElementContext,
  attrMap: Record<string, string>,
  envLocale: string,
  diagnostics: Diagnostic[],
): void {
  if (envLocale === '' || isKnownDateLocale(envLocale)) return;
  if (attrMap['local'] !== undefined) return; // its own local= is TDC153's business
  if (!formatReadsTheLocale(attrMap['format'])) return;
  const fault = dateLocaleFault(envLocale);
  if (fault !== undefined) {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...nodeRange(gen),
      message: fault,
      code: 'TDC170',
    });
    return;
  }
  diagnostics.push({
    severity: 'warning',
    source: 'validator',
    ...nodeRange(gen),
    message: `locale "${envLocale}" ships no date translations, so this date renders in English`,
    hint:
      `Built-in date locales: ${formatCandidates(DATE_LOCALE_NAMES)} — and any locale whose ` +
      'data pack ships a DATE_LOCALE.json translates its dates too. Use format="YYYY-MM-DD" — ' +
      'or any format without month or weekday names — to get the same text in every language, ' +
      'or accept the English month names.',
    code: 'TDC272',
  });
}

/**
 * One spelling of the range, not two.
 *
 * `value=`, the `from`/`to` pair and `range=` are three ways to say the same
 * thing, and the generator reads them in that order and stops. Writing two put
 * one of them in the file and did nothing with the other, without a word:
 *
 *     value="2020-05-05" from="1990-01-01" to="1990-12-31"   ->  1990-05-11
 *     value="2020-05-05" range="1970-01-01..1970-12-31"      ->  1970-06-01
 *     value="today" from="1990-01-01" to="1990-12-31"        ->  2026-08-08
 *
 * The page already told the reader to use only one. It did not say what happens
 * if you do not, and the engine did not enforce it — while refusing `step=` on a
 * drawn date two lines later on exactly the "it would be silently ignored"
 * grounds that apply here.
 */
function checkOneSpelling(
  gen: OpenCloseElementContext | SelfClosingElementContext,
  value: string | undefined,
  fromOrTo: AttrContext | undefined,
  rangeAttr: AttrContext | undefined,
  diagnostics: Diagnostic[],
): void {
  const spellings: string[] = [];
  if (value !== undefined && value.length > 0) spellings.push('value=');
  if (fromOrTo !== undefined) spellings.push('from=/to=');
  if (rangeAttr !== undefined) spellings.push('range=');
  if (spellings.length < 2) return;

  diagnostics.push({
    severity: 'error',
    source: 'validator',
    ...nodeRange(gen),
    message: `<gen type="date"> carries ${formatList(spellings)} — they are ${
      spellings.length === 2 ? 'two spellings' : 'three spellings'
    } of the same range, and only the first is read`,
    hint:
      'Keep one: value="2020-01-01..2025-12-31", or from="2020-01-01" to="2025-12-31", or ' +
      'range="2020-01-01..2025-12-31". `value="today"`, `"now"` and `"birth"` are spellings ' +
      'too, so they cannot carry a from/to either.',
    code: 'TDC280',
  });
}

/**
 * A range whose end is before its start, refused rather than swapped.
 *
 * The draw took `min` and `max` of the two ends, so `from="2020-01-01"
 * to="2010-01-01"` produced perfectly plausible dates from the range the author
 * did NOT write. The date page already states the rule for the other range
 * attribute — "write the smaller bound first… `plus="10..3d"` is a typo and is
 * refused rather than quietly swapped" — and this is the same typo.
 */
function checkNotReversed(
  gen: OpenCloseElementContext | SelfClosingElementContext,
  attrs: readonly AttrContext[],
  attrMap: Record<string, string | undefined>,
  diagnostics: Diagnostic[],
): void {
  const pairs: [string, string, AttrContext | undefined][] = [
    [attrMap['from'] ?? '', attrMap['to'] ?? '', findAttr(attrs, 'to')],
  ];
  const rangeRaw = (attrMap['range'] ?? attrMap['value'] ?? '').trim();
  const dots = rangeRaw.indexOf('..');
  if (dots > 0) {
    pairs.push([
      rangeRaw.slice(0, dots),
      rangeRaw.slice(dots + 2),
      findAttr(attrs, attrMap['range'] !== undefined ? 'range' : 'value'),
    ]);
  }

  for (const [rawStart, rawEnd, attr] of pairs) {
    if (rawStart === '' || rawEnd === '') continue;
    const start = parseDateTimeStrict(rawStart);
    const end = parseDateTimeStrict(rawEnd);
    if (toEpochMillis(start.value) <= toEpochMillis(end.value)) continue;
    const at = attr ? attrValueRange(attr) : nodeRange(gen);
    diagnostics.push(reversedRange(at, rawStart, rawEnd, `"${rawEnd}".."${rawStart}"`));
  }
}

/** The one complaint about a range written backwards; `fixed` is the range the right way round. */
function reversedRange(
  at: ReturnType<typeof nodeRange>,
  start: string,
  end: string,
  fixed: string,
): Diagnostic {
  return {
    severity: 'error',
    source: 'validator',
    ...at,
    message: `the range ends before it starts — "${end}" is earlier than "${start}"`,
    hint: `Write the earlier bound first: ${fixed}.`,
    code: 'TDC281',
  };
}

/** `a`, `a and b`, `a, b and c` — the same list style the other messages use. */
function formatList(items: readonly string[]): string {
  if (items.length <= 1) return items[0] ?? '';
  return `${items.slice(0, -1).join(', ')} and ${items[items.length - 1] ?? ''}`;
}
