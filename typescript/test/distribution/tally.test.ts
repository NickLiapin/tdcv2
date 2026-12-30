import { describe, expect, it } from 'vitest';

import { categoryAt, deckForWholeRun, deckOf, type Deck } from '../../src/distribution/deck.js';
import { Tally, deckTally } from '../../src/distribution/tally.js';
import { permuteKey } from '../../src/prng/permute.js';

const KEY = permuteKey('tally-seed', 'Column');

/** The rank every row must get: how many earlier rows count in the same lane. */
function counted(deck: Deck, n: number, laneOf: (card: number) => number): (number | undefined)[] {
  const seen = new Map<number, number>();
  return Array.from({ length: n }, (_, i) => {
    const lane = laneOf(categoryAt(deck, i));
    if (lane < 0) return undefined;
    const rank = seen.get(lane) ?? 0;
    seen.set(lane, rank + 1);
    return rank;
  });
}

describe('a deck tallied in row order', () => {
  const deck = deckOf([37, 41, 22], KEY);
  const expected = counted(deck, 2500, (card) => card);

  it('numbers each value’s rows 0, 1, 2 … in the order of the rows', () => {
    const tally = deckTally(deck, 3, (card) => card);
    expect(expected.map((_, i) => tally.before(i))).toEqual(expected);
  });

  it('gives a row the same number whichever rows were asked for before it', () => {
    const tally = deckTally(deck, 3, (card) => card);
    for (let k = 0; k < 2500; k++) {
      const i = (k * 1601) % 2500;
      expect(tally.before(i)).toBe(expected[i]);
    }
  });

  it('counts several values as one lane, and leaves out a card in no lane', () => {
    const laneOf = (card: number): number => (card === 1 ? -1 : 0);
    const tally = deckTally(deck, 1, laneOf);
    const want = counted(deck, 1000, laneOf);
    expect(want.map((_, i) => tally.before(i))).toEqual(want);
  });

  it('finds the row of a number', () => {
    const tally = deckTally(deck, 3, (card) => card);
    expected.forEach((rank, i) => {
      expect(tally.rowOf(categoryAt(deck, i), rank ?? 0)).toBe(i);
    });
  });

  it('says how much each lane holds before a row', () => {
    const tally = deckTally(deck, 3, (card) => card);
    for (const n of [0, 1, 99, 100, 101, 250, 2500]) {
      const want = [0, 0, 0];
      for (let i = 0; i < n; i++) want[categoryAt(deck, i)]! += 1;
      expect(tally.totals(n)).toEqual(want);
    }
  });

  it('adds up a step of its own for each card', () => {
    const steps = [1, 2, 3];
    const tally = deckTally(
      deck,
      1,
      () => 0,
      (card) => steps[card] ?? 0,
    );
    let sum = 0;
    for (let i = 0; i < 1000; i++) {
      expect(tally.before(i)).toBe(sum);
      sum += steps[categoryAt(deck, i)] ?? 0;
    }
  });
});

describe('a window longer than one stretch of memory', () => {
  // 20,011 is prime, so its rows never line up with a power of two.
  const weights = [7000, 13011];
  const deck = deckOf(weights, KEY);
  const n = 3 * deck.W + 500;
  const expected = counted(deck, n, (card) => card);

  it('numbers every row, reading forward', () => {
    expect(deck.W).toBe(20011);
    const tally = deckTally(deck, 2, (card) => card);
    let off = 0;
    for (let i = 0; i < n; i++) if (tally.before(i) !== expected[i]) off++;
    expect(off).toBe(0);
  });

  it('numbers a row reached by a jump, forward or back', () => {
    const tally = deckTally(deck, 2, (card) => card);
    for (const i of [45_000, 45_001, 3, 19_999, 60_100, 20_011, 20_010, 0, 59_000]) {
      expect(tally.before(i)).toBe(expected[i]);
    }
  });

  it('keeps answering a reader that looks ahead and comes back', () => {
    const tally = deckTally(deck, 2, (card) => card);
    for (let i = 0; i + 300 < 9000; i += 100) {
      expect(tally.before(i + 300)).toBe(expected[i + 300]);
      expect(tally.before(i)).toBe(expected[i]);
    }
  });
});

describe('a column with no window of its own', () => {
  it('counts from the first row', () => {
    let asked = 0;
    const tally = new Tally({
      lanes: 2,
      cardAt: (i) => {
        asked++;
        return i % 3 === 0 ? -1 : i % 3 === 1 ? 0 : 1;
      },
    });
    expect(tally.before(0)).toBeUndefined();
    expect(tally.before(10_000)).toBe(3333);
    expect(tally.before(9_999)).toBeUndefined();
    expect(tally.before(9_998)).toBe(3332);
    expect(tally.totals(9_999)).toEqual([3333, 3333]);
    // A row is worked out once however often its neighbours are asked for.
    expect(asked).toBeLessThan(2 * 10_001);
  });

  it('reads one row without counting anything', () => {
    let asked = 0;
    const tally = new Tally({
      lanes: 1,
      cardAt: () => {
        asked++;
        return 0;
      },
    });
    expect(tally.card(5_000_000)).toBe(0);
    expect(asked).toBe(1);
  });
});

describe('a deck dealt once over the whole run', () => {
  it('numbers its values in row order too', () => {
    const deck = deckForWholeRun(777, [20, 80], 'seed', 'G');
    const tally = deckTally(deck, 2, (card) => card);
    const want = counted(deck, 777, (card) => card);
    expect(want.map((_, i) => tally.before(i))).toEqual(want);
    expect(tally.totals(777)).toEqual(deck.q);
  });
});
