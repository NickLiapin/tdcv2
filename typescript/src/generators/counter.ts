/**
 * Counters: `<gen type="increment" [value="N"] [step="M"]/>` and `decrement`.
 *
 * Position, not chance: row `i` holds `value ± i * step` whatever the seed is, and
 * no draw is taken. Every engine and the inline form read a counter through here.
 *
 * A counter counts in WHOLE steps of its last decimal place. `value="9.99"
 * step="0.50"` is 999 and 50, row 17 is 999 − 17 × 50 = 149, and the point goes
 * back in when it is printed. Adding doubles gave `1.4900000000000002` there, and
 * dropped the zeros of `1.50 2.00 2.50`; above 2^53 it skipped numbers and gave
 * two rows the same id. The count of decimals is the one the config was written
 * with, the longer of the two attributes, so a price column stays a price column.
 */

import { withPoint } from '../lib/fixed.js';
import { isInt64 } from '../lib/int64.js';

import type { Generator } from './generator.js';

export interface CounterAttrs {
  readonly start?: number | string | undefined;
  readonly step?: number | string | undefined;
}

/** A counter in units of its last decimal place. */
export interface Counter {
  readonly start: bigint;
  /** Signed: a `decrement` steps down. */
  readonly step: bigint;
  readonly decimals: number;
  /** The same two as doubles, while both are exact — an ordinary counter needs no BigInt per row. */
  readonly plain: { readonly start: number; readonly step: number } | undefined;
}

/** What is wrong with one of a counter's attributes. */
export interface CounterFault {
  readonly attribute: 'value' | 'step';
  readonly message: string;
  /** The text is a number, only one with more digits than a counter holds. */
  readonly tooLong: boolean;
}

/** The digits of a written decimal and the power of ten they stand on: `9.99` is 999 × 10^-2. */
interface Decimal {
  readonly digits: bigint;
  readonly exponent: number;
}

/** Digits with an optional point and exponent — a number as a config writes one. */
const DECIMAL = /^([+-]?)(\d+(?:\.\d*)?|\.\d+)(?:[eE]([+-]?\d+))?$/;

/** The widest a signed 64-bit integer gets, and so the most decimals a counter can carry. */
const MOST_DIGITS = 19;

function parseDecimal(raw: string): Decimal | undefined {
  const m = DECIMAL.exec(raw.trim());
  if (!m) return undefined;
  const [whole = '', fraction = ''] = (m[2] ?? '').split('.');
  const digits = BigInt(`${whole}${fraction}`);
  return {
    digits: m[1] === '-' ? -digits : digits,
    exponent: Number(m[3] ?? '0') - fraction.length,
  };
}

/** `decimal` in units of 10^-decimals, or undefined when that leaves the 64-bit domain. */
function scaled(decimal: Decimal, decimals: number): bigint | undefined {
  if (decimal.digits === 0n) return 0n;
  const power = decimal.exponent + decimals;
  // Asked before the multiplication: `1e999999999` would build a billion digits to refuse them.
  if (power > MOST_DIGITS) return undefined;
  const value = decimal.digits * 10n ** BigInt(power);
  return isInt64(value) ? value : undefined;
}

/** `value=` and `step=` read, or everything that is wrong with them — the validator's TDC090. */
export function readCounter(
  kind: 'increment' | 'decrement',
  value = '0',
  step = '1',
): Counter | readonly CounterFault[] {
  const start = parseDecimal(value);
  const stride = parseDecimal(step);
  if (!start || !stride) {
    const unread = (attribute: 'value' | 'step', raw: string): CounterFault => ({
      attribute,
      message: `invalid ${attribute} "${raw}" — expected a number`,
      tooLong: false,
    });
    return [...(start ? [] : [unread('value', value)]), ...(stride ? [] : [unread('step', step)])];
  }

  const decimals = Math.max(0, -start.exponent, -stride.exponent);
  const from = decimals > MOST_DIGITS ? undefined : scaled(start, decimals);
  const by = decimals > MOST_DIGITS ? undefined : scaled(stride, decimals);
  if (from === undefined || by === undefined) {
    const tooLong = (attribute: 'value' | 'step', raw: string): CounterFault => ({
      attribute,
      message: `${attribute} "${raw}" has more digits than a counter can hold`,
      tooLong: true,
    });
    return [
      ...(from === undefined ? [tooLong('value', value)] : []),
      ...(by === undefined ? [tooLong('step', step)] : []),
    ];
  }

  const signed = kind === 'decrement' ? -by : by;
  const near = { start: Number(from), step: Number(signed) };
  const exact = Number.isSafeInteger(near.start) && Number.isSafeInteger(near.step);
  return { start: from, step: signed, decimals, plain: exact ? near : undefined };
}

/** The counter an `increment`/`decrement` gen describes. Throws where the validator refuses. */
export function counterOf(gen: {
  readonly type?: string | undefined;
  readonly attrs: Readonly<Record<string, string | undefined>>;
}): Counter {
  const kind = gen.type === 'decrement' ? 'decrement' : 'increment';
  const read = readCounter(kind, gen.attrs['value'], gen.attrs['step']);
  if ('decimals' in read) return read;
  throw new Error(`${kind}: ${read[0]?.message ?? 'value= and step= must be numbers'}`);
}

/** Row `i` of the counter, `i` counted from zero, as it is printed. */
export function counterTextAt(counter: Counter, i: number): string {
  if (counter.plain) {
    const travelled = i * counter.plain.step;
    const value = counter.plain.start + travelled;
    if (Number.isSafeInteger(travelled) && Number.isSafeInteger(value)) {
      return withPoint(String(value), counter.decimals);
    }
  }
  const exact = counter.start + BigInt(i) * counter.step;
  const text = withPoint(exact.toString(), counter.decimals);
  if (!isInt64(exact)) {
    throw new Error(`a counter cannot reach ${text}: it is outside the signed 64-bit range`);
  }
  return text;
}

function counterGenerator(type: 'increment' | 'decrement', attrs: CounterAttrs): Generator {
  const counter = counterOf({
    type,
    attrs: { value: attrs.start?.toString(), step: attrs.step?.toString() },
  });
  return (count) => Array.from({ length: count }, (_, i) => counterTextAt(counter, i));
}

export function incrementGenerator(attrs: CounterAttrs = {}): Generator {
  return counterGenerator('increment', attrs);
}

export function decrementGenerator(attrs: CounterAttrs = {}): Generator {
  return counterGenerator('decrement', attrs);
}
