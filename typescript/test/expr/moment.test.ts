/**
 * Which texts are dates to a comparison. The shared cases (comparisons.json) pin the order they
 * are put in; here are the texts that must not be taken for one.
 */

import { describe, expect, it } from 'vitest';

import { compareMoments, momentOf } from '../../src/expr/moment.js';

const seconds = (text: string): number | undefined => momentOf(text)?.[0];

describe('momentOf', () => {
  it('reads a date written year first, alone or with a time', () => {
    const day = Date.UTC(2024, 1, 29) / 1000;
    for (const text of ['2024-02-29', '2024/02/29', '2024.02.29', ' 2024-02-29 ']) {
      expect(seconds(text)).toBe(day);
    }
    expect(seconds('2024-02-29 10:30')).toBe(day + 10.5 * 3600);
    expect(seconds('2024-02-29T10:30:15')).toBe(day + 10.5 * 3600 + 15);
  });

  it('moves a time by its zone', () => {
    const noon = Date.UTC(2024, 6, 1, 12) / 1000;
    expect(seconds('2024-07-01T12:00Z')).toBe(noon);
    expect(seconds('2024-07-01T12:00 Z')).toBe(noon);
    expect(seconds('2024-07-01T14:00+02:00')).toBe(noon);
    expect(seconds('2024-07-01T06:30-0530')).toBe(noon);
  });

  it('keeps the fraction of a second to the nanosecond', () => {
    expect(momentOf('2024-07-01T00:00:00.5')?.[1]).toBe(500_000_000);
    expect(momentOf('2024-07-01T00:00:00.000000001')?.[1]).toBe(1);
  });

  it('reads the earliest years as themselves', () => {
    expect(seconds('0001-01-01')).toBe(-62_135_596_800);
    expect(seconds('0099-12-31')).toBeLessThan(seconds('0100-01-01') ?? 0);
  });

  it.each([
    '',
    '2024',
    '2024-02',
    '20240229',
    '2024-2-29',
    '2024-02/29',
    '29.02.2024',
    '02/29/2024',
    '0000-01-01',
    '2024-00-01',
    '2024-13-01',
    '2023-02-29',
    '2024-02-00',
    '2024-02-29T',
    '2024-02-29 24:00',
    '2024-02-29 10:60',
    '2024-02-29 10:30:60',
    '2024-02-29 10:30:15.',
    '2024-02-29 10:30:15.0000000001',
    '2024-02-29Z',
    '2024-02-29T10:30+24:00',
    '2024-02-29T10:30+02:60',
    '2024-02-29T10:30+02',
    '2024-02-29T10:30  Z',
    '٢٠٢٤-02-29',
    '2024-02-29 later',
  ])('leaves %j alone', (text) => {
    expect(momentOf(text)).toBeUndefined();
  });
});

describe('compareMoments', () => {
  it('looks at the seconds, then at what is left of them', () => {
    expect(compareMoments([1, 0], [2, 0])).toBeLessThan(0);
    expect(compareMoments([2, 0], [1, 9])).toBeGreaterThan(0);
    expect(compareMoments([1, 1], [1, 2])).toBeLessThan(0);
    expect(compareMoments([1, 1], [1, 1])).toBe(0);
  });
});
