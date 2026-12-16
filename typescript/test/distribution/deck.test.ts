import { describe, expect, it } from 'vitest';

import {
  categoryAt,
  deckOf,
  deckShape,
  decimalWeights,
  equalWeights,
  maskWeights,
  rankAt,
  slotAt,
  windowKey,
} from '../../src/distribution/deck.js';
import { PercentMaskError } from '../../src/distribution/percent-mask.js';
import { permuteKey } from '../../src/prng/permute.js';

const KEY = permuteKey('deck-seed', 'Column');

describe('deckShape — integer weights to a fixed window', () => {
  it('reduces by the gcd and widens a small deck to a multiple of 100', () => {
    const shape = deckShape([60, 40]);
    expect(shape.a).toEqual([3, 2]);
    expect(shape.S).toBe(5);
    expect(shape.W).toBe(100);
    expect(shape.q).toEqual([60, 40]);
    expect(shape.lo).toEqual([0, 60]);
    expect(shape.hi).toEqual([60, 100]);
  });

  it('gives a plain list of three a window of 300', () => {
    const shape = deckShape([1, 1, 1]);
    expect(shape.S).toBe(3);
    expect(shape.W).toBe(300);
    expect(shape.q).toEqual([100, 100, 100]);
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
    expect(shape.q).toEqual([0, 50, 0, 50]);
    expect(shape.lo).toEqual([0, 0, 50, 50]);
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

  it('numbers each value’s rows 0, 1, 2 … with no gaps over full windows', () => {
    const ranks: number[][] = [[], [], []];
    for (let i = 0; i < 4 * deck.W; i++) {
      const { v, r } = rankAt(deck, i);
      expect(categoryAt(deck, i)).toBe(v);
      ranks[v]?.push(r);
    }
    ranks.forEach((list, v) => {
      const sorted = [...list].sort((x, y) => x - y);
      expect(sorted).toEqual(Array.from({ length: 4 * (deck.q[v] ?? 0) }, (_, k) => k));
    });
  });

  it('never reads the run length: a row deals the same card in any run', () => {
    // The point of the whole construction. There is no count to pass, so the only
    // thing to check is that a row far out is reachable without its predecessors.
    const far = 10_000_000 + 11;
    expect(categoryAt(deck, far)).toBe(categoryAt(deck, far));
    expect(rankAt(deck, far).r).toBeGreaterThan(0);
  });
});
