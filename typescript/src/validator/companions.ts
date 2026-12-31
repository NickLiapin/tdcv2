/**
 * An attribute that says something about another one, written without that other one.
 *
 * `missing_as="N/A"` is what an empty cell prints, and with no `missing=` no cell is empty;
 * `oldest="30"` bounds the age of a birthday, and no birthday is drawn beside `from=` and `to=`.
 * Each of these was accepted by `check` and read by nobody, so the column came out as if it had
 * not been written. They are refused with the attribute they wait for.
 */

import type { AttrMap } from '../processor/attrs.js';

/** What to say about an attribute nobody reads. */
export interface Unread {
  readonly message: string;
  readonly hint: string;
}

/** Where the values of a generator come from, for the types that do not read `value=`. */
const VALUE_COMES_FROM: Readonly<Record<string, string>> = {
  file: 'The values are the lines of the file src= names.',
  formula: 'The value is what expr= computes.',
  http: 'The values are what the service at src= answers.',
  pattern: 'The shape is drawn by points=, src=, or upper= and lower=.',
  running: 'The total is built from the column of= names.',
  stat: 'The statistic is taken over the column of= names.',
  timeseries: 'The series is built from base=, trend=, period=, amplitude= and noise=.',
};

interface Companion {
  /** The one type the rule is about; every type when it is left out. */
  readonly type?: string;
  /** Whether the attribute it waits for is there. */
  readonly holds: (attrs: AttrMap) => boolean;
  readonly why: string;
  readonly hint: string;
}

const written = (attrs: AttrMap, name: string): boolean => (attrs[name] ?? '').trim() !== '';

const BIRTH: Companion = {
  type: 'date',
  // Beside `of=` TDC264 refuses both ages with the rest of what bounds a draw.
  holds: (attrs) => (attrs['value'] ?? '').trim() === 'birth' || written(attrs, 'of'),
  why: 'has no value="birth" on the same <gen> — no birthday is drawn',
  hint:
    'oldest= and youngest= bound the age in value="birth". The bounds of any other date are ' +
    'from= and to=.',
};

const COMPANIONS: Readonly<Record<string, Companion>> = {
  missing_as: {
    holds: (attrs) => written(attrs, 'missing'),
    why: 'has no missing= on the same <gen> — no cell is left empty',
    hint:
      'missing_as= is what an empty cell prints. Add missing="0.1" to empty one cell in ten, or ' +
      'remove missing_as=.',
  },
  anomaly_factor: {
    holds: (attrs) => written(attrs, 'anomaly'),
    why: 'has no anomaly= on the same <gen> — no value becomes an outlier',
    hint:
      'anomaly_factor= is how far an outlier is pushed. Add anomaly="0.05" to push one value in ' +
      'twenty, or remove anomaly_factor=.',
  },
  oldest: BIRTH,
  youngest: BIRTH,
  precision: {
    type: 'date',
    holds: isDrawnDate,
    why: 'has nothing to round — this date is not drawn from a range',
    hint:
      'precision= is the step of a date drawn from a range. One fixed date is printed as it is, ' +
      'and a range walked by order="sequential" moves by step=.',
  },
  decimals: {
    type: 'file',
    holds: (attrs) => (attrs['read'] ?? '').trim() === 'quantile',
    why: 'has no read="quantile" on the same <gen> — a line is printed as the file has it',
    hint:
      'decimals= rounds the numbers read="quantile" computes between the lines of the file. Add ' +
      'read="quantile", or remove decimals=.',
  },
  delimiter: {
    type: 'file',
    holds: (attrs) => written(attrs, 'column'),
    why: 'has no column= on the same <gen> — every line is one whole value',
    hint:
      'delimiter= splits a line of a CSV file into columns. Add column= to read one of them, or ' +
      'remove delimiter=.',
  },
  period: {
    type: 'timeseries',
    holds: (attrs) => written(attrs, 'amplitude') || !hasWave(attrs['period']),
    why: 'has no amplitude= on the same <gen> — the wave has no height',
    hint: 'Add amplitude= (how far the wave rises above the level), or remove period=.',
  },
  amplitude: {
    type: 'timeseries',
    // Beside `peak_at=` TDC253 already asks for the period.
    holds: (attrs) =>
      written(attrs, 'period') || written(attrs, 'peak_at') || !hasWave(attrs['amplitude']),
    why: 'has no period= on the same <gen> — the wave has no length',
    hint: 'Add period= (the length of one season, in rows), or remove amplitude=.',
  },
};

/** A date the run draws: not one fixed day or moment, and not a range it walks. */
function isDrawnDate(attrs: AttrMap): boolean {
  if ((attrs['order'] ?? '').trim() === 'sequential') return false;
  const value = (attrs['value'] ?? '').trim();
  if (value === '' || value === 'birth' || value.includes('..')) return true;
  return attrs['from'] !== undefined || attrs['to'] !== undefined || attrs['range'] !== undefined;
}

/** Blank reads as absent, and `0` on its own says "no wave" outright. */
function hasWave(list: string | undefined): boolean {
  return (list ?? '').split(',').some((entry) => !['', '0'].includes(entry.trim()));
}

/** Why nobody reads `name` on a `<gen>` of this type, or undefined when somebody does. */
export function unreadAttr(
  name: string,
  type: string | undefined,
  attrs: AttrMap,
): Unread | undefined {
  if (name === 'value') {
    const source = VALUE_COMES_FROM[type ?? ''];
    if (source === undefined) return undefined;
    return { message: `a type="${type ?? ''}" generator does not read value=`, hint: source };
  }
  const rule = Object.hasOwn(COMPANIONS, name) ? COMPANIONS[name] : undefined;
  if (rule === undefined || (rule.type !== undefined && rule.type !== type)) return undefined;
  if (rule.holds(attrs)) return undefined;
  return { message: `${name}="${attrs[name] ?? ''}" ${rule.why}`, hint: rule.hint };
}
