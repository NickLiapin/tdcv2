import { describe, expect, it } from 'vitest';

import {
  categoryAt,
  deckOf,
  deckShape,
  decimalWeights,
  equalWeights,
  maskWeights,
  slotAt,
  windowKey,
} from '../../src/distribution/deck.js';
import { PercentMaskError } from '../../src/distribution/percent-mask.js';
import { permute, permuteKey } from '../../src/prng/permute.js';

const KEY = permuteKey('deck-seed', 'Column');

describe('deckShape — integer weights to a fixed window', () => {
  it('reduces by the gcd and widens a small deck to a multiple of 100', () => {
    const shape = deckShape([60, 40]);
    expect(shape.a).toEqual([3, 2]);
    expect(shape.S).toBe(5);
    expect(shape.W).toBe(10);
    expect(shape.q).toEqual([6, 4]);
    expect(shape.lo).toEqual([0, 6]);
    expect(shape.hi).toEqual([6, 10]);
  });

  it('gives a plain list of three a window of 30', () => {
    const shape = deckShape([1, 1, 1]);
    expect(shape.S).toBe(3);
    expect(shape.W).toBe(30);
    expect(shape.q).toEqual([10, 10, 10]);
  });

  it('keeps every light window inside a hundred rows when the percents are whole', () => {
    for (let p = 1; p < 100; p++) expect(100 % deckShape([p, 100 - p]).W).toBe(0);
  });

  it('keeps a deck past 100 seats as it is', () => {
    expect(deckShape([333, 333, 334]).W).toBe(1000);
    const plain = deckShape(new Array<number>(5000).fill(1));
    expect(plain.W).toBe(5000);
    expect(plain.q.every((q) => q === 1)).toBe(true);
  });

  it('keeps a zero weight as a value that never appears', () => {
    const shape = deckShape([0, 5, 0, 5]);
    expect(shape.a).toEqual([0, 1, 0, 1]);
    expect(shape.q).toEqual([0, 5, 0, 5]);
    expect(shape.lo).toEqual([0, 0, 5, 5]);
  });

  it('refuses a deck in which nothing can be dealt', () => {
    expect(() => deckShape([0, 0])).toThrow(/every weight is zero/);
    expect(() => deckShape([])).toThrow(/every weight is zero/);
  });

  it('rescales a deck past 2^30 seats, keeping every share to the seat', () => {
    const big = 2 ** 40;
    const shape = deckShape([big, 2 * big + 1, 7]);
    expect(shape.S).toBeLessThanOrEqual(2 ** 30);
    expect(shape.W).toBe(shape.S);
    // 7 out of ~3.3e12 is far below one seat in 2^30, so it drops out.
    expect(shape.a[2]).toBe(0);
    // The other two keep their 1 : 2 ratio to within one seat.
    const a0 = shape.a[0] ?? 0;
    const a1 = shape.a[1] ?? 0;
    expect(Math.abs(a1 - 2 * a0)).toBeLessThanOrEqual(2);
  });
});

describe('maskWeights — a percent mask as exact integers', () => {
  it('reads whole-number shares as they are typed', () => {
    expect(maskWeights('60,40', 2)).toEqual([60, 40]);
  });

  it('scales decimals by the smallest power of ten that makes them whole', () => {
    expect(maskWeights('12.5,87.5', 2)).toEqual([125, 875]);
    expect(maskWeights('0.001,99.999', 2)).toEqual([1, 99999]);
  });

  it('gives each empty part the remainder, and scales the typed parts to match', () => {
    // One empty part: 30 + 40 typed, 30 left over.
    expect(maskWeights('30,40', 3)).toEqual([30, 40, 30]);
    // Two empty parts share 50 between them: every typed part doubles.
    expect(maskWeights(',50', 3)).toEqual([50, 50, 100]);
    expect(maskWeights('33.3,33.3,', 3)).toEqual([333, 333, 334]);
  });

  it('weighs an empty part zero when the typed parts already make 100', () => {
    expect(maskWeights('50,50', 3)).toEqual([50, 50, 0]);
  });

  it('validates the mask the way expandPercentMask does', () => {
    expect(() => maskWeights('30,40', 2)).toThrow(PercentMaskError);
    expect(() => maskWeights('10,nope,', 3)).toThrow(PercentMaskError);
  });
});

describe('decimalWeights — numbers as exact integers', () => {
  it('keeps whole counts', () => {
    expect(decimalWeights([20000, 10000])).toEqual([20000, 10000]);
  });

  it('scales decimals by the smallest power of ten', () => {
    expect(decimalWeights([0.5, 1.25])).toEqual([50, 125]);
  });

  it('rounds at nine places when no power of ten makes every number whole', () => {
    expect(decimalWeights([1 / 3, 2 / 3])).toEqual([333333333, 666666667]);
  });

  it('gives equal weights to a plain list', () => {
    expect(equalWeights(4)).toEqual([1, 1, 1, 1]);
  });
});

describe('windowKey', () => {
  it('is a deterministic 32-bit unsigned key that moves with the window', () => {
    const seen = new Set<number>();
    for (let w = 0; w < 1000; w++) {
      const k = windowKey(KEY, w);
      expect(Number.isInteger(k)).toBe(true);
      expect(k).toBeGreaterThanOrEqual(0);
      expect(k).toBeLessThan(2 ** 32);
      expect(windowKey(KEY, w)).toBe(k);
      seen.add(k);
    }
    expect(seen.size).toBe(1000);
  });
});

describe('a deck dealt over rows', () => {
  const deck = deckOf([60, 25, 15], KEY);

  it('holds every value exactly q times in every full window', () => {
    for (const windows of [1, 3, 10]) {
      const counts = [0, 0, 0];
      for (let i = 0; i < windows * deck.W; i++) {
        const v = categoryAt(deck, i);
        counts[v] = (counts[v] ?? 0) + 1;
      }
      expect(counts).toEqual(deck.q.map((q) => q * windows));
    }
  });

  it('deals each window in a different order', () => {
    let differ = 0;
    for (let o = 0; o < deck.W; o++) {
      if (slotAt(deck, o) !== slotAt(deck, deck.W + o)) differ++;
    }
    expect(differ).toBeGreaterThan(deck.W / 2);
  });

  it('never reads the run length: a row deals the same card in any run', () => {
    // The point of the whole construction. There is no count to pass, so the only
    // thing to check is that a row far out is reachable without its predecessors.
    const far = 10_000_000 + 11;
    expect(categoryAt(deck, far)).toBe(categoryAt(deck, far));
  });
});

describe('a deck dealt over a short file', () => {
  const SEEDS = Array.from({ length: 300 }, (_, s) => permuteKey(`short-${String(s)}`, 'Column'));

  /** The furthest any value is from its share after `rows` rows, over every seed. */
  const worstAt = (weights: readonly number[], rows: number): number => {
    const { a, S } = deckShape(weights);
    let worst = 0;
    for (const key of SEEDS) {
      const deck = deckOf(weights, key);
      const counts = a.map(() => 0);
      for (let i = 0; i < rows; i++) {
        const v = categoryAt(deck, i);
        counts[v] = (counts[v] ?? 0) + 1;
      }
      for (const [v, c] of counts.entries()) {
        worst = Math.max(worst, Math.abs(c - ((a[v] ?? 0) * rows) / S));
      }
    }
    return worst;
  };

  it('holds shares in tenths exactly in every ten rows', () => {
    for (const weights of [
      [50, 30, 20],
      [50, 50],
      [90, 10],
    ]) {
      for (const rows of [10, 20, 30, 70, 100, 250]) expect(worstAt(weights, rows)).toBe(0);
    }
  });

  it('holds shares in twentieths exactly in every twenty rows', () => {
    for (const weights of [
      [60, 25, 10, 5],
      [1, 1, 1, 1],
      [15, 85],
    ]) {
      for (const rows of [20, 40, 60, 80, 120]) expect(worstAt(weights, rows)).toBe(0);
    }
  });

  it('holds a plain list exactly in every ten rows per value', () => {
    for (const values of [3, 6, 7, 9]) {
      const rows = deckShape(equalWeights(values)).W;
      expect(rows).toBe(values === 6 ? 30 : values * 10);
      for (const n of [rows, 2 * rows, 3 * rows]) expect(worstAt(equalWeights(values), n)).toBe(0);
    }
  });

  it('keeps any other share within three rows at every ten', () => {
    for (const weights of [
      [33, 33, 34],
      [37, 41, 22],
      [1, 1, 1],
      [1, 7],
      equalWeights(7),
      equalWeights(9),
      [333, 333, 334],
    ]) {
      for (const rows of [10, 20, 30, 50, 90]) expect(worstAt(weights, rows)).toBeLessThan(3);
    }
  });

  it('keeps the shares of a long window at every hundred rows', () => {
    // 1,000 cards: before the window ends only the hundreds inside it can hold the shares.
    for (const rows of [100, 200, 500]) expect(worstAt([333, 333, 334], rows)).toBeLessThan(3);
  });

  it('gives every card the same chance in every place', () => {
    // 125 cards do not divide into tens, so the first hundred rows leave 25 of them out.
    const deck = deckShape([1, 124]);
    const seen = new Array<number>(deck.W).fill(0);
    const deals = 20_000;
    for (let s = 0; s < deals; s++) {
      const dealt = deckOf([1, 124], permuteKey(`fair-${String(s)}`, 'Column'));
      for (let o = 0; o < 10; o++) {
        const slot = slotAt(dealt, o);
        seen[slot] = (seen[slot] ?? 0) + 1;
      }
    }
    const each = (deals * 10) / deck.W;
    for (const n of seen) expect(Math.abs(n / each - 1)).toBeLessThan(0.15);
  });

  it('leaves a long list of equal values shuffled as a whole: it has no share to keep', () => {
    const deck = deckOf(equalWeights(150), KEY);
    for (const idx of [0, 1, 99, 149, 150, 1007]) {
      const w = Math.floor(idx / 150);
      expect(slotAt(deck, idx)).toBe(permute(idx - w * 150, 150, windowKey(KEY, w)));
    }
  });
});
