/**
 * The pure `repeat` core: parsing, and turning one uniform into a count.
 *
 * Hand-computed expectations throughout — a snapshot of our own output would
 * only prove we are consistent, not that we are right.
 * Spec: docs/specs/2026-07-19-repeated-values-lists-and-mix-ground-truth.md §3.
 */

import { describe, expect, it } from 'vitest';

import {
  DEFAULT_SEPARATOR,
  MAX_REPEAT,
  RepeatError,
  joinRepeatRow,
  parseRepeat,
  repeatCountFrom,
  repeatDeal,
} from '../../src/sequence/repeat.js';

describe('parseRepeat', () => {
  it('is absent without the attribute', () => {
    expect(parseRepeat({})).toBeUndefined();
    expect(parseRepeat({ repeat: '   ' })).toBeUndefined();
  });

  it('reads a fixed count', () => {
    expect(parseRepeat({ repeat: '3' })).toEqual({
      min: 3,
      max: 3,
      separator: ',',
      distinct: false,
    });
  });

  it('reads a range, tolerating spaces', () => {
    expect(parseRepeat({ repeat: ' 1 .. 5 ' })).toEqual({
      min: 1,
      max: 5,
      separator: ',',
      distinct: false,
    });
  });

  it('allows 0 as a minimum (an empty list is a real value)', () => {
    expect(parseRepeat({ repeat: '0..2' })?.min).toBe(0);
  });

  it('takes the separator, including a deliberately empty one', () => {
    expect(parseRepeat({ repeat: '2', separator: ' | ' })?.separator).toBe(' | ');
    expect(parseRepeat({ repeat: '2', separator: '' })?.separator).toBe('');
    expect(parseRepeat({ repeat: '2' })?.separator).toBe(DEFAULT_SEPARATOR);
  });

  it('rejects nonsense rather than guessing', () => {
    expect(() => parseRepeat({ repeat: 'many' })).toThrow(RepeatError);
    expect(() => parseRepeat({ repeat: '1.5' })).toThrow(/whole number/);
    expect(() => parseRepeat({ repeat: '-1' })).toThrow(/negative/);
    expect(() => parseRepeat({ repeat: '5..2' })).toThrow(/maximum below its minimum/);
    expect(() => parseRepeat({ repeat: `1..${String(MAX_REPEAT + 1)}` })).toThrow(/exceed/);
  });

  it('accepts exactly the cap', () => {
    expect(parseRepeat({ repeat: `1..${String(MAX_REPEAT)}` })?.max).toBe(MAX_REPEAT);
  });
});

describe('repeatCountFrom', () => {
  const spec = { min: 1, max: 5, separator: ',' };

  it('spreads the unit interval evenly over the range', () => {
    // span = 5, so each fifth of [0,1) maps to one count.
    expect(repeatCountFrom(0, spec)).toBe(1);
    expect(repeatCountFrom(0.19, spec)).toBe(1);
    expect(repeatCountFrom(0.2, spec)).toBe(2);
    expect(repeatCountFrom(0.5, spec)).toBe(3);
    expect(repeatCountFrom(0.99, spec)).toBe(5);
  });

  it('never escapes the range, even at the boundary', () => {
    // A PRNG returning exactly 1 would otherwise land one past the top.
    expect(repeatCountFrom(1, spec)).toBe(5);
    expect(repeatCountFrom(-0.1, spec)).toBe(1);
  });

  it('a fixed count ignores the draw but still consumes it', () => {
    const fixed = { min: 3, max: 3, separator: ',' };
    for (const u of [0, 0.3, 0.7, 0.999]) expect(repeatCountFrom(u, fixed)).toBe(3);
  });

  it('a zero minimum can produce an empty row', () => {
    expect(repeatCountFrom(0, { min: 0, max: 3, separator: ',' })).toBe(0);
  });
});

describe('joinRepeatRow', () => {
  const spec = { min: 0, max: 3, separator: ',' };
  // Row-major: row 0 = a,b,c   row 1 = d,e,f
  const buffer = ['a', 'b', 'c', 'd', 'e', 'f'];

  it('takes only the kept prefix of the row', () => {
    expect(joinRepeatRow(buffer, 0, 2, spec)).toBe('a,b');
    expect(joinRepeatRow(buffer, 1, 3, spec)).toBe('d,e,f');
  });

  it('reads the right row, not a shifted one', () => {
    expect(joinRepeatRow(buffer, 1, 1, spec)).toBe('d');
  });

  it('keeping zero yields an empty string', () => {
    expect(joinRepeatRow(buffer, 0, 0, spec)).toBe('');
  });
});

/**
 * The lengths-first deal. The point is that inside every window of the lengths
 * deck the slot space is partitioned with no gaps and no overlaps — that is
 * exactly what lets the values deck come out exact — and that a row's slots
 * follow from its own population index, whatever else is dealt.
 */
describe('repeatDeal — lengths dealt before filling', () => {
  const spec = { min: 1, max: 3, separator: ',' };
  // Three equal lengths: a window of 300 rows, 100 of each length, 600 slots.
  const deal = repeatDeal(spec, 'seed', 'col');

  it('partitions each window of slots with no gaps and no overlaps', () => {
    for (const w of [0, 1, 7]) {
      const seen = new Set<number>();
      const lengths = [0, 0, 0];
      for (let p = w * 300; p < (w + 1) * 300; p++) {
        const { keep, start } = deal.at(p);
        lengths[keep - 1] = (lengths[keep - 1] ?? 0) + 1;
        for (let k = 0; k < keep; k++) {
          expect(seen.has(start + k), `slot ${String(start + k)} used twice`).toBe(false);
          seen.add(start + k);
        }
      }
      expect(lengths).toEqual([100, 100, 100]);
      expect(seen.size).toBe(600);
      expect(Math.min(...seen)).toBe(w * 600);
      expect(Math.max(...seen)).toBe(w * 600 + 599);
    }
  });

  it('honours lengths= exactly per window, an empty row consuming nothing', () => {
    const shaped = repeatDeal(
      { min: 0, max: 2, separator: ',', lengths: [50, 30, 20] },
      'seed',
      'col',
    );
    const lengths = [0, 0, 0];
    let slots = 0;
    for (let p = 0; p < 200; p++) {
      const { keep } = shaped.at(p);
      lengths[keep] = (lengths[keep] ?? 0) + 1;
      slots += keep;
    }
    expect(lengths).toEqual([100, 60, 40]);
    expect(slots).toBe(60 + 80);
  });

  it('gives a row the slots after the ones the rows above it took', () => {
    // Read down the file, the values are the deck's cards in order — which is what makes every
    // hundred of them hold each share exactly.
    let taken = 0;
    for (let p = 0; p < 900; p++) {
      expect(deal.at(p), `row ${String(p)}`).toEqual({ keep: deal.keepAt(p), start: taken });
      taken += deal.keepAt(p);
    }
  });

  it('a fixed repeat takes N slots a row', () => {
    const fixed = repeatDeal({ min: 3, max: 3, separator: ',' }, 'seed', 'col');
    for (const p of [0, 1, 99, 100, 12_345]) expect(fixed.at(p)).toEqual({ keep: 3, start: 3 * p });
  });

  it('is keyed by the column, not by anything else', () => {
    const again = repeatDeal(spec, 'seed', 'col');
    const other = repeatDeal(spec, 'seed', 'other');
    const rows = Array.from({ length: 50 }, (_, p) => p);
    expect(rows.map((p) => again.at(p))).toEqual(rows.map((p) => deal.at(p)));
    expect(rows.map((p) => other.at(p).keep)).not.toEqual(rows.map((p) => deal.at(p).keep));
  });
});
