/**
 * Arithmetic on the numbers as they are written. The answers were worked out on fractions by
 * `python/scripts/decimal_vectors.py`, not by this code.
 */

import { readFileSync } from 'node:fs';

import { describe, expect, it } from 'vitest';

import { dividedBy, minus, plus, power, remainder, times } from '../../src/lib/decimal.js';
import { toFixedText } from '../../src/lib/fixed.js';

interface Vectors {
  readonly arithmetic: readonly { op: string; a: number; b: number; value: number }[];
  readonly rounding: readonly { number: number; decimals: number; text: string }[];
}

const FILE = new URL('../../../fixtures/cross-language/decimal-vectors.json', import.meta.url);
const { arithmetic, rounding } = JSON.parse(readFileSync(FILE, 'utf8')) as Vectors;

const OPERATIONS: Readonly<Record<string, (a: number, b: number) => number>> = {
  '+': plus,
  '-': minus,
  '*': times,
  '/': dividedBy,
  '%': remainder,
  pow: power,
};

describe('arithmetic on written numbers', () => {
  it.each(Object.keys(OPERATIONS))('%s gives the double nearest to the exact answer', (op) => {
    const cases = arithmetic.filter((v) => v.op === op);
    expect(cases.length).toBeGreaterThan(5);
    const wrong = cases.flatMap(({ a, b, value }) => {
      const got = OPERATIONS[op]?.(a, b);
      return Object.is(got, value) ? [] : [{ a, op, b, value, got }];
    });
    expect(wrong).toEqual([]);
  });

  it('rounds the number that is printed, a half away from zero', () => {
    const wrong = rounding.flatMap(({ number, decimals, text }) => {
      const got = toFixedText(number, decimals);
      return got === text ? [] : [{ number, decimals, text, got }];
    });
    expect(wrong).toEqual([]);
  });

  it('leaves what is no number to the double', () => {
    expect(plus(Number.NaN, 1)).toBeNaN();
    expect(times(Number.POSITIVE_INFINITY, 2)).toBe(Number.POSITIVE_INFINITY);
    expect(dividedBy(1, 0)).toBe(Number.POSITIVE_INFINITY);
    expect(dividedBy(0, 0)).toBeNaN();
  });
});
