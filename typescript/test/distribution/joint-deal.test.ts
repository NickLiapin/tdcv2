import { describe, expect, it } from 'vitest';

import {
  categoryAt,
  deckOf,
  deckShape,
  equalWeights,
  maskWeights,
  type Deck,
} from '../../src/distribution/deck.js';
import { crowdOf, dealTogether } from '../../src/distribution/joint-deal.js';
import { permuteKey } from '../../src/prng/permute.js';

interface List {
  readonly values: readonly string[];
  readonly weights: readonly number[];
}

const list = (values: string, percent?: string): List => {
  const texts = values.split(',');
  const weights =
    percent === undefined ? equalWeights(texts.length) : maskWeights(percent, texts.length);
  return { values: texts, weights };
};

/** The lists dealt together; `asked` hears of every card whose text was looked at. */
function decksOf(lists: readonly List[], seed: string, asked?: () => void): Deck[] {
  return dealTogether(
    lists.map(({ values, weights }, m) => ({
      deck: deckOf(weights, permuteKey(seed, `M${String(m)}`)),
      textOf: (card: number): string | undefined => {
        asked?.();
        return values[card];
      },
      crowd: crowdOf(deckShape(weights), (card) => values[card]),
    })),
  );
}

/** The rows several lists are dealt together over, a text a member. */
function deal(lists: readonly List[], count: number, seed = 'joint'): string[][] {
  const decks = decksOf(lists, seed);
  return Array.from({ length: count }, (_, row) =>
    decks.map((deck, m) => lists[m]?.values[categoryAt(deck, row)] ?? ''),
  );
}

const repeats = (rows: readonly (readonly string[])[]): number =>
  rows.filter((row) => new Set(row).size < row.length).length;

const tally = (texts: readonly string[]): Record<string, number> => {
  const counts = new Map<string, number>();
  for (const text of [...texts].sort()) counts.set(text, (counts.get(text) ?? 0) + 1);
  return Object.fromEntries(counts);
};

const member = (rows: readonly (readonly string[])[], m: number): string[] =>
  rows.map((row) => row[m] ?? '');

const HALF = list('a,b,c', '50,30,20');

describe('decks dealt together', () => {
  it('keeps both shares and repeats nothing, from the first ten rows on', () => {
    const rows = deal([HALF, HALF], 1000);
    expect(repeats(rows)).toBe(0);
    for (const m of [0, 1]) {
      expect(tally(member(rows, m))).toEqual({ a: 500, b: 300, c: 200 });
      expect(tally(member(rows.slice(0, 10), m))).toEqual({ a: 5, b: 3, c: 2 });
    }
    // The only way to pair the two lists.
    expect(tally(rows.map((row) => row.join('')))).toEqual({ ab: 300, ac: 200, ba: 300, ca: 200 });
  });

  it('holds for ten rows whatever the seed', () => {
    for (let s = 0; s < 200; s++) {
      const rows = deal([HALF, HALF], 10, `seed ${String(s)}`);
      expect(repeats(rows)).toBe(0);
      expect(tally(member(rows, 1))).toEqual({ a: 5, b: 3, c: 2 });
    }
  });

  it('finds the arrangement when a text fills every row', () => {
    const rows = deal([list('u,x', '50,50'), list('v,y', '50,50'), list('u,v', '50,50')], 1000);
    expect(repeats(rows)).toBe(0);
    expect(tally(member(rows, 2))).toEqual({ u: 500, v: 500 });
  });

  it('leaves the rows that have no arrangement, and no more of them', () => {
    const rows = deal([list('a,b', '60,40'), HALF], 1000);
    expect(repeats(rows)).toBe(100);
    expect(tally(member(rows, 0))).toEqual({ a: 600, b: 400 });
    expect(tally(member(rows, 1))).toEqual({ a: 500, b: 300, c: 200 });
  });

  it('keeps a window whole when the windows never line up', () => {
    const keys = (n: number): string => Array.from({ length: n }, (_, i) => `k${String(i)}`).join();
    const rows = deal([list(keys(99)), list(keys(97))], 9900);
    expect(repeats(rows)).toBe(0);
    // Ten windows of 990 rows, each with ten of every value.
    for (let w = 0; w < 10; w++) {
      const window = tally(member(rows.slice(w * 990, (w + 1) * 990), 0));
      expect(new Set(Object.values(window))).toEqual(new Set([10]));
    }
  });

  it('reads a row alone as it reads it in a run', () => {
    const lists = [HALF, HALF, list('a,x', '10,90')];
    const rows = deal(lists, 300);
    const decks = decksOf(lists, 'joint');
    for (const row of [299, 0, 150, 7, 298]) {
      expect(decks.map((deck) => categoryAt(deck, row))).toEqual(
        lists.map(({ values }, m) => values.indexOf(rows[row]?.[m] ?? '')),
      );
    }
  });

  /** A list like one of names: every weight is light, and their sum is what `sum` says. */
  const names = (n: number, sum: number): List => {
    const weights = Array.from({ length: n }, (_, i) => n - i);
    const rest = sum - weights.reduce((acc, w) => acc + w, 0);
    return {
      values: weights.map((_, i) => `n${String(i)}`),
      weights: weights.map((w, i) => (i < rest % n ? w + 1 : w) + Math.floor(rest / n)),
    };
  };

  it('works out ten rows for a row of names, not the whole block', () => {
    for (const lists of [
      [names(200, 30_000), names(200, 30_000)],
      [names(200, 30_011), names(200, 30_011)],
      [names(200, 30_011), HALF],
    ]) {
      let asked = 0;
      const decks = decksOf(lists, 'names', () => (asked += 1));
      for (let row = 0; row < 10; row++) decks.forEach((deck) => categoryAt(deck, row));
      expect(asked).toBe(20);
    }
  });

  it('repeats nothing in parts of any size, and every ten rows keep the cards they were dealt', () => {
    const three = list('a,b,c', '33,33,34');
    for (const lists of [
      [three, three],
      [names(200, 30_011), names(200, 30_011)],
      [names(120, 7_919), names(120, 7_919), names(120, 7_919)],
      [names(110, 6_143), names(110, 6_143)],
      [names(200, 30_011), names(120, 7_919), three],
    ]) {
      const count = 13_000;
      const rows = deal(lists, count);
      expect(repeats(rows)).toBe(0);
      lists.forEach(({ values, weights }, m) => {
        const alone = deckOf(weights, permuteKey('joint', `M${String(m)}`));
        const own = Array.from({ length: count }, (_, row) => values[categoryAt(alone, row)] ?? '');
        for (let w = 0; (w + 1) * alone.W <= count; w++) {
          const [from, to] = [w * alone.W, (w + 1) * alone.W];
          expect(tally(member(rows.slice(from, to), m))).toEqual(tally(own.slice(from, to)));
        }
        // The first thousand rows hold no end of a window but those of ten and a hundred rows.
        for (let ten = 0; ten < 1000 && lists.length === 2; ten += 10) {
          expect(tally(member(rows.slice(ten, ten + 10), m))).toEqual(
            tally(own.slice(ten, ten + 10)),
          );
        }
      });
    }
  });
});

describe('the rows of ten a text can stand on', () => {
  it('is never passed by a deck, wherever its windows start', () => {
    for (const { values, weights } of [
      HALF,
      list('a,b,c', '33,33,34'),
      list('a,b,a', '41,42,17'),
      list('a,b,c,d', '1,2,30,67'),
      { values: ['a', 'b', 'c', 'a'], weights: [50, 61, 7, 5] },
      { values: ['a', 'b', 'c', 'a'], weights: [500, 611, 72, 59] },
    ]) {
      const crowd = crowdOf(deckShape(weights), (card) => values[card]);
      for (let s = 0; s < 40; s++) {
        const deck = deckOf(weights, permuteKey('crowd', String(s)));
        for (let ten = 0; ten < deck.W; ten += 10) {
          const texts = Array.from(
            { length: Math.min(10, deck.W - ten) },
            (_, o) => values[categoryAt(deck, ten + o)] ?? '',
          );
          expect(Math.max(...Object.values(tally(texts)))).toBeLessThanOrEqual(crowd);
        }
      }
    }
  });
});
