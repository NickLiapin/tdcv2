/**
 * `keepsLeadingZeros` answers from the attributes what the generator would print. So each case
 * is checked against the generator itself, over enough draws that a zero which can stand in
 * front of a value does.
 */

import { describe, expect, it } from 'vitest';

import { keepsLeadingZeros, numberGenerator } from '../../src/generators/number.js';
import { createPrng } from '../../src/prng/prng.js';

const CASES: readonly (readonly [Record<string, string>, boolean])[] = [
  [{ value: '1..999' }, false],
  [{ value: '0..9' }, false],
  [{ value: 'bit' }, false],
  [{ value: '000..999' }, true],
  [{ value: '007..012' }, true],
  [{ value: '1..0099' }, true],
  [{ value: '1..999', length: '6' }, true],
  [{ value: '100..999', length: '3' }, false],
  [{ value: '99..999', length: '3' }, true],
  [{ value: '100..999', length: '2-4' }, true],
  [{ value: '10..99', length: '1,2' }, false],
  [{ value: '[1..9],[0010..0020]' }, true],
  [{ value: '001..999', exclude: '1..99' }, false],
  [{ value: '001..999', exclude: '1..98' }, true],
  [{ value: '100..999', length: '3', include: '7' }, true],
  [{ value: '001..999', decimals: '2' }, false],
  [{ value: '0000..9999', first_zero: 'false' }, false],
  [{ value: '1..999', length: '6', first_zero: 'false' }, true],
  [{ value: '0000..1000', first_zero: 'false' }, true],
  [{ value: '-05..05' }, true],
  [{ value: '-9..9', length: '4' }, true],
  [{ value: '-999..-100', length: '4' }, false],
  [{ value: '-999..-100', length: '5' }, true],
  [{ value: '-99..-010' }, true],
  [{ value: '-999..-0100' }, true],
  [{ value: '9000000000000000001..9000000000000000009', length: '19' }, false],
  [{}, false],
  [{ length: '5' }, false],
  [{ length: '5', first_zero: 'true' }, true],
  [{ length: '5', first_zero: 'false' }, false],
  [{ length: '1', first_zero: 'true' }, false],
];

describe('keepsLeadingZeros', () => {
  it.each(CASES)('%j → %s', (attrs, expected) => {
    const firstZero = attrs['first_zero'];
    const values = numberGenerator({
      range: attrs['value'],
      length: attrs['length'],
      include: attrs['include'],
      exclude: attrs['exclude'],
      decimals: attrs['decimals'],
      firstZero: firstZero === undefined ? undefined : firstZero !== 'false',
    })(20_000, createPrng('zeros'));
    expect(values.some((v) => /^-?0\d/.test(v))).toBe(expected);
    expect(keepsLeadingZeros(attrs)).toBe(expected);
  });

  it('is not asked of a distribution, which has no width', () => {
    expect(keepsLeadingZeros({ distribution: 'normal', mean: '5', sd: '1', length: '6' })).toBe(
      false,
    );
  });
});
