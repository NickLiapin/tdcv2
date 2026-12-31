/**
 * Number generator.
 *
 * Supported forms:
 *
 *   - `<gen type="number" value="MIN..MAX" .../>`
 *   - `<gen type="number" value="bit"/>`
 *   - `<gen type="number" value="[MIN..MAX],[MIN..MAX]" .../>`
 *   - `<gen type="number" length="N|MIN-MAX|A,B-C" [percent="..."]/>`
 *
 * Produces a uniform-random integer in [MIN, MAX] (inclusive at both
 * ends — mirrors the prototype semantics). Multi-range form first
 * picks one declared range uniformly, then picks uniformly inside that
 * range. Optional `length` pads numeric range output with leading zeros
 * to the given width. Bounds are exact over the signed 64-bit range.
 *
 * When `value` is omitted, the generator emits a digit string. Without
 * `length`, it emits one digit (0-9). With `length`, the result has the
 * selected number of digits. This mode is intentionally string-based,
 * so lengths far beyond JavaScript's safe integer range are fine.
 *
 * This is the primary numeric generator used outside sequences —
 * inside sequences it goes through the shared dispatch in
 * src/sequence/build.ts.
 */

import { categoryAt, deckOf, maskWeights } from '../distribution/deck.js';
import { expandPercentMask } from '../distribution/index.js';
import { randomInt } from '../prng/random.js';

import type { Generator } from './generator.js';
import { withPoint } from '../lib/fixed.js';
import { isInt64 } from '../lib/int64.js';
import { memoByText } from '../lib/memo.js';
import { drawFrom, drawFromSet, spanOf, spanSet } from './int-range.js';
import { plainWhole } from '../lib/plain-number.js';

export interface NumberGenAttrs {
  readonly range?: string | undefined; // "bit", "MIN..MAX" or "[MIN..MAX],[MIN..MAX]"
  readonly length?: number | string | undefined; // width, width range, or width groups
  readonly percent?: string | undefined; // exact distribution across length groups
  readonly firstZero?: boolean | undefined; // allow leading zero; default true
  readonly include?: string | undefined; // integer values/ranges to ADD, e.g. "100" or "5,40..60"
  readonly exclude?: string | undefined; // integer values/ranges to REMOVE, e.g. "3" or "40..60"
  readonly decimals?: number | string | undefined; // digits after the point; 0 = integers
}

export interface NumberRange {
  readonly min: bigint;
  readonly max: bigint;
  /** How many DIGITS the bounds were written with, when one has a leading zero: `007..012` is 3. */
  readonly width?: number;
}

interface Interval {
  min: bigint;
  max: bigint;
}

/** A whole number as the config wrote it, or undefined when it leaves the signed 64-bit domain. */
function wholeNumber(text: string): bigint | undefined {
  const value = BigInt(text);
  return isInt64(value) ? value : undefined;
}

/**
 * Parse an include/exclude list: comma-separated tokens, each a single
 * integer (`3`) or an inclusive range (`40..60`). Used to add/remove
 * integer values from a numeric range.
 */
export function parseNumberIntervalList(source: string, label: string): Interval[] {
  const spec = source.trim();
  if (spec.length === 0) throw new Error(`number generator: ${label} is empty`);
  return spec.split(',').map((raw) => {
    const part = raw.trim();
    const m = /^(-?\d+)(?:\s*\.\.\s*(-?\d+))?$/.exec(part);
    const a = m && wholeNumber(m[1] ?? '');
    const b = m && wholeNumber(m[2] ?? m[1] ?? '');
    if (typeof a === 'bigint' && typeof b === 'bigint') {
      if (a > b) throw new Error(`number generator: ${label} range "${part}" is reversed`);
      return { min: a, max: b };
    }
    throw new Error(`number generator: invalid ${label} "${source}"`);
  });
}

/** Merge overlapping/adjacent intervals into a sorted disjoint set. */
function normalizeIntervals(intervals: readonly Interval[]): Interval[] {
  const order = (a: bigint, b: bigint): number => (a < b ? -1 : a > b ? 1 : 0);
  const sorted = [...intervals].sort((a, b) => order(a.min, b.min) || order(a.max, b.max));
  const merged: Interval[] = [];
  for (const iv of sorted) {
    const last = merged[merged.length - 1];
    if (last && iv.min <= last.max + 1n) {
      if (iv.max > last.max) last.max = iv.max;
    } else {
      merged.push({ min: iv.min, max: iv.max });
    }
  }
  return merged;
}

/** Subtract a set of intervals from a disjoint interval set. */
function subtractRanges(ranges: readonly Interval[], excludes: readonly Interval[]): Interval[] {
  let result = ranges.map((r) => ({ min: r.min, max: r.max }));
  for (const ex of excludes) {
    const next: Interval[] = [];
    for (const r of result) {
      if (ex.max < r.min || ex.min > r.max) {
        next.push(r);
        continue;
      }
      if (ex.min > r.min) next.push({ min: r.min, max: ex.min - 1n });
      if (ex.max < r.max) next.push({ min: ex.max + 1n, max: r.max });
    }
    result = next;
  }
  return result;
}

/**
 * Compute the allowed integer intervals for `(base ∪ include) − exclude`.
 * Returns disjoint, size-weighted-selectable intervals, or throws when the
 * result is empty. Pure interval math — never enumerates values, so it is
 * efficient even for astronomically large ranges.
 */
export function computeAllowedIntervals(
  base: readonly NumberRange[],
  include: string | undefined,
  exclude: string | undefined,
): Interval[] {
  let combined: Interval[] = base.map((r) => ({ min: r.min, max: r.max }));
  if (include !== undefined && include.trim().length > 0) {
    combined = combined.concat(parseNumberIntervalList(include, 'include'));
  }
  combined = normalizeIntervals(combined);
  if (exclude !== undefined && exclude.trim().length > 0) {
    combined = subtractRanges(combined, parseNumberIntervalList(exclude, 'exclude'));
  }
  if (combined.length === 0) {
    throw new Error('number generator: the range is empty after include/exclude');
  }
  return combined;
}

export interface NumberLengthChoice {
  readonly min: number;
  readonly max: number;
}

/**
 * What `value=` on a `<gen type="number">` may say.
 *
 *   value="bit"                  0 or 1
 *   value="45"                   always 45
 *   value="10,20,35"             one of three
 *   value="34..89"               a range
 *   value="[10..20],[30..40]"    two ranges
 *   value="0,10..20,99"          mixed; brackets optional throughout
 *
 * ── Why the first three of those are new ────────────────────────────────────
 *
 * `number` used to be a generator of RANGES, not of numbers: `value="45"` and
 * `value="10,20,35"` were both refused. So the only way to say "always 50", or
 * "one of these numbers", was `<gen type="text" value="50">` — a list of
 * strings that happen to look numeric.
 *
 * That is how arithmetic ended up on the text generator. `anomaly=` has to work
 * where the numbers are, the numbers had nowhere to live but `text`, and once a
 * number is one item of a string list the only check left is "does this parse
 * as a number" — which is inspection, not typing. A list like
 * `value="hello,50,error,20"` passes that inspection and then quietly delivers
 * half the anomaly rate it was asked for, because the words can never spike.
 *
 * Widening this grammar is the additive half of the repair: every form above is
 * either what the parser already accepted or what it used to reject outright,
 * so no config that runs today changes by a byte. `text` keeps everything it
 * has — people have copied our own documentation — and the numeric road simply
 * exists now.
 */
export function parseNumberRanges(source: string): readonly NumberRange[] {
  return parseNumberRangesOnce(source);
}

// The streaming engine reads `value=` again on every row; see lib/memo.ts.
const parseNumberRangesOnce = memoByText(parseNumberRangesText);

function parseNumberRangesText(source: string): readonly NumberRange[] {
  const spec = source.trim();
  if (spec.length === 0) {
    throw new Error('number generator: range is empty');
  }
  if (spec === 'bit') {
    return [{ min: 0n, max: 1n }];
  }

  /*
   * Split, then parse each piece with an anchored pattern — never one regex
   * over the whole string. `/^\[\s*([^\]]+?)\s*\]/` once said what the bracket
   * form means, but `\s*` and `[^\]]+?` can both match a space, so an unclosed
   * bracket made the engine try every way to divide the run between them:
   * `value="["` followed by ten thousand spaces did not finish in five minutes.
   * A generator that hangs on its own config is not a slow path, it is a
   * stopped program. Splitting on a comma is linear, and every pattern below is
   * anchored at both ends with no nested quantifier.
   */
  return spec.split(',').map((piece) => parseRangeItem(piece, source));
}

/** One comma-separated piece: `45`, `34..89`, or either wrapped in brackets. */
function parseRangeItem(piece: string, source: string): NumberRange {
  let item = piece.trim();
  if (item.startsWith('[')) {
    if (!item.endsWith(']')) {
      throw new Error(`number generator: invalid range list "${source}"`);
    }
    item = item.slice(1, -1).trim();
  }
  // A bracket left INSIDE a piece means the list itself is malformed — a
  // missing comma, as in `[1..9] [2..3]`. Saying "invalid range list" there is
  // the useful answer; letting it fall through to the range parser would
  // complain about `1..9] [2..3`, which names the symptom and hides the cause.
  if (item.includes('[') || item.includes(']')) {
    throw new Error(`number generator: invalid range list "${source}"`);
  }
  if (item.length === 0) {
    throw new Error(`number generator: invalid range list "${source}"`);
  }
  // A bare number is the range of one point. Saying it that way means the
  // drawing code, the uniq capacity check and include/exclude all keep working
  // on it unchanged — a list of choices IS a list of one-point ranges.
  if (/^-?\d+$/.test(item)) {
    return toRange(item, item, item);
  }
  return parseRange(item);
}

export function parseNumberLengthChoices(source: string | number): readonly NumberLengthChoice[] {
  if (typeof source === 'number') return [toLengthChoice(source, source, String(source))];

  const spec = source.trim();
  if (spec.length === 0) {
    throw new Error('number generator: length is empty');
  }
  return spec.split(',').map((raw) => {
    const part = raw.trim();
    const fixed = /^\d+$/.exec(part);
    if (fixed) return toLengthChoice(Number(part), Number(part), source);

    const range = /^(\d+)\s*-\s*(\d+)$/.exec(part);
    if (range) return toLengthChoice(Number(range[1]), Number(range[2]), source);

    throw new Error(`number generator: invalid length "${source}"`);
  });
}

function parseRange(range: string): NumberRange {
  const m = /^\s*(-?\d+)\s*\.\.\s*(-?\d+)\s*$/.exec(range);
  if (!m) {
    throw new Error(`number generator: invalid range "${range}" (expected MIN..MAX)`);
  }
  return toRange(m[1] ?? '', m[2] ?? '', range);
}

function toRange(minText: string, maxText: string, source: string): NumberRange {
  const min = wholeNumber(minText);
  const max = wholeNumber(maxText);
  if (min === undefined || max === undefined || min > max) {
    throw new Error(`number generator: invalid numeric range "${source}"`);
  }
  const width = inferRangeWidth(minText, maxText);
  return width === undefined ? { min, max } : { min, max, width };
}

/** The longest text any of the five implementations can hold. */
const MAX_LENGTH = 2147483647;

function toLengthChoice(min: number, max: number, source: string): NumberLengthChoice {
  if (!Number.isInteger(min) || min <= 0 || max > MAX_LENGTH || min > max) {
    throw new Error(`number generator: invalid length "${source}"`);
  }
  return { min, max };
}

function inferRangeWidth(minText: string, maxText: string): number | undefined {
  // The minus is not a digit: `-05..05` is two digits wide on both sides of zero.
  const digits = [minText, maxText].map((text) => text.replace(/^-/, ''));
  const hasLeadingZeros = digits.some((text) => text.length > 1 && text.startsWith('0'));
  return hasLeadingZeros ? Math.max(...digits.map((text) => text.length)) : undefined;
}

/**
 * Digits after the decimal point. Absent or 0 means integers, which is what
 * every existing config gets.
 */
export function parseNumberDecimals(raw: number | string | undefined): number {
  if (raw === undefined || (typeof raw === 'string' && raw.trim() === '')) return 0;
  const value = typeof raw === 'number' ? raw : plainWhole(raw);
  if (!Number.isInteger(value) || value < 0 || value > 10) {
    throw new Error(`number decimals must be an integer 0..10, got "${String(raw)}"`);
  }
  return value;
}

/**
 * A uniform draw over the DECIMAL grid of a range.
 *
 * Scaling the bounds by 10^decimals and drawing one integer keeps the draw
 * uniform over every representable value; drawing the whole part and a fraction
 * separately would bias the endpoints. The integer is printed with the point put
 * back, so the last decimal is as exact as the first however large the range.
 */
function randomDecimalFromRanges(
  ranges: readonly NumberRange[],
  decimals: number,
): (prng: () => number) => string {
  const scale = 10n ** BigInt(decimals);
  const grid = spanSet(ranges.map((r) => spanOf(r.min * scale, r.max * scale)));
  return (prng) => withPoint(drawFromSet(grid, prng).toString(), decimals);
}

/**
 * Can this column print a zero in front of a value — `007`, a width the config asked for?
 *
 * An integer column would drop that zero, so a typed output keeps such a column as text. The
 * answer follows `numberGenerator` below: which width a value is padded to, and when none is.
 */
export function keepsLeadingZeros(attrs: Readonly<Record<string, string | undefined>>): boolean {
  if ((attrs['distribution'] ?? '').trim() !== '') return false;
  const length = attrs['length'];
  const asked =
    length === undefined ? 0 : Math.max(...parseNumberLengthChoices(length).map((c) => c.max));
  const firstZero = attrs['first_zero'];
  const value = (attrs['value'] ?? '').trim();
  if (value === '') return asked > 1 && firstZero !== undefined && firstZero !== 'false';

  const ranges = parseNumberRanges(value);
  const [include, exclude] = [attrs['include'], attrs['exclude']];
  const modified = (include ?? '').trim() !== '' || (exclude ?? '').trim() !== '';
  if (!modified && parseNumberDecimals(attrs['decimals']) > 0) return false;
  const shared = ranges.find((r) => r.width !== undefined)?.width;
  const spans: readonly NumberRange[] = modified
    ? computeAllowedIntervals(ranges, include, exclude).map((iv) =>
        shared === undefined ? iv : { ...iv, width: shared },
      )
    : ranges;
  return spans.some(({ min, max, width }) => {
    // The two widths of `padded` below: `length` counts the minus, a written range does not.
    const digits = asked > 0 ? asked : (width ?? 0);
    if (digits < 2) return false;
    const full =
      spanSize(min, max, 10n ** BigInt(digits - 1)) +
      spanSize(-max, -min, 10n ** BigInt(asked > 0 ? digits - 2 : digits - 1));
    const short = max - min + 1n - full;
    // `first_zero="false"` draws again while the text starts with a zero, a hundred times at
    // most: enough unless most values are short, and never enough when all of them are.
    return firstZero === 'false' ? short > full : short > 0n;
  });
}

/** How many of the numbers `min..max` are `floor` or above. */
function spanSize(min: bigint, max: bigint, floor: bigint): bigint {
  const from = min > floor ? min : floor;
  return max < from ? 0n : max - from + 1n;
}

export function numberGenerator(attrs: NumberGenAttrs): Generator {
  const rangeSpec = attrs.range?.trim();
  const ranges = rangeSpec ? parseNumberRanges(rangeSpec) : [];
  const hasExplicitLength = attrs.length !== undefined;
  const lengthChoices =
    attrs.length !== undefined
      ? parseNumberLengthChoices(attrs.length)
      : ranges.length === 0
        ? [{ min: 1, max: 1 }]
        : [];
  const allowLeadingZero = attrs.firstZero ?? (ranges.length > 0 || !hasExplicitLength);

  if (attrs.percent !== undefined && lengthChoices.length <= 1) {
    expandPercentMask(attrs.percent, lengthChoices.length);
  }

  // include/exclude: compute the allowed integer intervals once, then draw
  // uniformly over ALL remaining values (size-weighted across intervals).
  const hasModifiers =
    (attrs.include !== undefined && attrs.include.trim().length > 0) ||
    (attrs.exclude !== undefined && attrs.exclude.trim().length > 0);
  let allowed: Interval[] | undefined;
  let allowedWidth = 0;
  if (hasModifiers) {
    if (ranges.length === 0) {
      throw new Error(
        'number generator: include/exclude require a numeric range in "value", e.g. value="0..9"',
      );
    }
    allowed = computeAllowedIntervals(ranges, attrs.include, attrs.exclude);
    allowedWidth = ranges.find((r) => r.width !== undefined)?.width ?? 0;
  }

  const decimals = parseNumberDecimals(attrs.decimals);
  // A fractional draw is uniform over the decimal grid of the declared range;
  // width and leading-zero rules are integer notions and do not apply.
  if (decimals > 0 && ranges.length > 0 && allowed === undefined) {
    const draw = randomDecimalFromRanges(ranges, decimals);
    return (count, prng) => {
      const out: string[] = new Array<string>(count);
      for (let i = 0; i < count; i++) out[i] = draw(prng);
      return out;
    };
  }

  // Every number that is left is as likely as any other: `value="0..9" exclude="3"` is uniform
  // over the nine, so the intervals are drawn from as one set.
  const left = allowed && spanSet(allowed.map((iv) => spanOf(iv.min, iv.max)));
  const spans = left ? [] : ranges.map((range) => ({ span: spanOf(range.min, range.max), range }));
  const drawNumber = (prng: () => number, width: number): string => {
    if (left) return padded(drawFromSet(left, prng), width, allowedWidth);
    const picked = spans[spans.length === 1 ? 0 : randomInt(prng, 0, spans.length)];
    if (!picked) return '';
    return padded(drawFrom(picked.span, prng), width, picked.range.width ?? 0);
  };

  return (count, prng) => {
    const out: string[] = new Array<string>(count);
    const widths = materializeWidths(count, lengthChoices, attrs.percent, prng);
    for (let i = 0; i < count; i++) {
      const width = widths[i] ?? 0;
      if (ranges.length === 0) {
        out[i] = randomDigitString(width, allowLeadingZero, prng);
        continue;
      }
      let text = drawNumber(prng, width);
      for (let guard = 0; !allowLeadingZero && LEADING_ZERO.test(text) && guard < 100; guard++) {
        text = drawNumber(prng, width);
      }
      out[i] = text;
    }
    return out;
  };
}

function materializeWidths(
  count: number,
  choices: readonly NumberLengthChoice[],
  percent: string | undefined,
  prng: () => number,
): number[] {
  const first = choices[0];
  if (first === undefined) return new Array<number>(count).fill(0);

  // With `percent`, the length groups are dealt from a deck keyed by one draw —
  // the shape a column with no name of its own gets; a named column deals them
  // on its own `#lenpct` stream before it ever gets here.
  let selected: readonly NumberLengthChoice[];
  if (percent === undefined) {
    selected = randomLengthChoices(count, choices, prng);
  } else {
    const deck = deckOf(maskWeights(percent, choices.length), Math.floor(prng() * 2 ** 32));
    selected = Array.from({ length: count }, (_, i) => choices[categoryAt(deck, i)] ?? first);
  }

  return selected.map((choice) =>
    choice.min === choice.max ? choice.min : randomInt(prng, choice.min, choice.max + 1),
  );
}

function randomLengthChoices(
  count: number,
  choices: readonly NumberLengthChoice[],
  prng: () => number,
): NumberLengthChoice[] {
  const first = choices[0];
  if (!first) return [];
  if (choices.length === 1) return new Array<NumberLengthChoice>(count).fill(first);
  const out: NumberLengthChoice[] = new Array<NumberLengthChoice>(count);
  for (let i = 0; i < count; i++) {
    out[i] = choices[randomInt(prng, 0, choices.length)] ?? first;
  }
  return out;
}

/** The first DIGIT is a zero — the sign is not one. */
const LEADING_ZERO = /^-?0/;

/**
 * A drawn number at its width, the zeros between the sign and the digits: `-045`, never `0-45`.
 *
 * `length` is a display width, so it counts characters: at `length="4"` both `0045` and `-045`
 * are four wide and the column lines up. The width a range was WRITTEN with counts digits, so
 * `-05..05` prints `-03` and `03`, the way its own bounds are spelled.
 */
function padded(value: number | bigint, length: number, digits: number): string {
  const text = String(value);
  const sign = text.startsWith('-') ? '-' : '';
  const width = length > 0 ? length - sign.length : digits;
  return sign + text.slice(sign.length).padStart(width, '0');
}

function randomDigitString(width: number, allowLeadingZero: boolean, prng: () => number): string {
  let out = '';
  for (let i = 0; i < width; i++) {
    const min = i === 0 && !allowLeadingZero ? 1 : 0;
    out += String(randomInt(prng, min, 10));
  }
  return out;
}
