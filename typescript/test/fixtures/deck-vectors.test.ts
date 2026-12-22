/**
 * The shared deck vectors, read the way a port reads them: every key, weight
 * source, shape, rescale, deal and repeat slot recomputed from what the file
 * states and compared with what it pins.
 */

import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

import { describe, expect, it } from 'vitest';

import {
  categoryAt,
  decimalWeights,
  deckForWholeRun,
  deckOf,
  deckShape,
  equalWeights,
  maskWeights,
  slotAt,
  windowKey,
} from '../../src/distribution/deck.js';
import { deckTally } from '../../src/distribution/tally.js';
import { permuteKey } from '../../src/prng/permute.js';
import { repeatDeal } from '../../src/sequence/repeat.js';

const here = dirname(fileURLToPath(import.meta.url));
const crossFixturesDir = resolve(here, '..', '..', '..', 'fixtures', 'cross-language');

interface Shape {
  readonly a: readonly number[];
  readonly S: number;
  readonly W: number;
  readonly q: readonly number[];
}

interface WeightVector {
  readonly source: 'mask' | 'equal' | 'decimal' | 'pack';
  readonly mask?: string;
  readonly valueCount?: number;
  readonly values?: readonly number[];
  readonly weights: readonly number[];
  readonly shape: Shape;
}

interface DeckVectors {
  readonly schemaVersion: number;
  readonly windowKey: readonly { key: number; w: number; expected: number }[];
  readonly permuteKey: readonly { seed: string; stream: string; expected: number }[];
  readonly weights: readonly WeightVector[];
  readonly rescale: readonly { weights: readonly number[]; shape: Shape }[];
  readonly deals: readonly {
    weights: readonly number[];
    seed: string;
    stream: string;
    key: number;
    W: number;
    rows: readonly { idx: number; slot: number; category: number; rank?: number }[];
  }[];
  readonly tallies: readonly {
    weights: readonly number[];
    lanes: readonly number[];
    seed: string;
    stream: string;
    rows: readonly { idx: number; before: number | null; totals: readonly number[] }[];
  }[];
  readonly repeats: readonly {
    repeat: { min: number; max: number; lengths?: readonly number[] };
    seed: string;
    stream: string;
    rows: readonly { p: number; keep: number; start: number }[];
  }[];
  readonly wholeRun: readonly {
    n: number;
    weights: readonly number[];
    seed: string;
    stream: string;
    key: number;
    q: readonly number[];
    rows: readonly { idx: number; slot: number; category: number; rank: number }[];
  }[];
}

const readJson = (path: string): unknown => JSON.parse(readFileSync(path, 'utf8')) as unknown;
const manifest = readJson(resolve(crossFixturesDir, 'manifest.json')) as {
  vectorFiles: { deck: string };
};
const vectors = readJson(resolve(crossFixturesDir, manifest.vectorFiles.deck)) as DeckVectors;

const shapeOf = (weights: readonly number[]): Shape => {
  const { a, S, W, q } = deckShape(weights);
  return { a, S, W, q };
};

describe('deck vectors (fixtures/cross-language/deck-vectors.json)', () => {
  it('uses schema 1 and pins every section', () => {
    expect(vectors.schemaVersion).toBe(1);
    for (const section of [
      vectors.windowKey,
      vectors.permuteKey,
      vectors.weights,
      vectors.rescale,
      vectors.deals,
      vectors.tallies,
      vectors.repeats,
      vectors.wholeRun,
    ]) {
      expect(section.length).toBeGreaterThan(0);
    }
  });

  it('windowKey', () => {
    for (const v of vectors.windowKey) expect(windowKey(v.key, v.w)).toBe(v.expected);
  });

  it('permuteKey', () => {
    for (const v of vectors.permuteKey) expect(permuteKey(v.seed, v.stream)).toBe(v.expected);
  });

  it('weight sources become the pinned integers and shapes', () => {
    for (const v of vectors.weights) {
      const weights =
        v.source === 'mask'
          ? maskWeights(v.mask ?? '', v.valueCount ?? 0)
          : v.source === 'equal'
            ? equalWeights(v.valueCount ?? 0)
            : v.source === 'decimal'
              ? decimalWeights(v.values ?? [])
              : v.weights;
      expect(weights, JSON.stringify(v)).toEqual(v.weights);
      expect(shapeOf(weights), JSON.stringify(v)).toEqual(v.shape);
    }
  });

  it('decks heavier than 2^30 seats rescale to the pinned shape', () => {
    for (const v of vectors.rescale) {
      expect(shapeOf(v.weights)).toEqual(v.shape);
      expect(v.shape.S).toBeLessThanOrEqual(2 ** 30);
    }
  });

  it('deals the pinned slot, category and rank at every row', () => {
    for (const v of vectors.deals) {
      const key = permuteKey(v.seed, v.stream);
      expect(key).toBe(v.key);
      const deck = deckOf(v.weights, key);
      expect(deck.W).toBe(v.W);
      const tally = deckTally(deck, v.weights.length, (card) => card);
      for (const row of v.rows) {
        expect(slotAt(deck, row.idx)).toBe(row.slot);
        expect(categoryAt(deck, row.idx)).toBe(row.category);
        if (row.rank !== undefined) expect(tally.before(row.idx)).toBe(row.rank);
      }
    }
  });

  it('counts the rows of a group in the order of the file', () => {
    for (const v of vectors.tallies) {
      const deck = deckOf(v.weights, permuteKey(v.seed, v.stream));
      const lanes = Math.max(...v.lanes) + 1;
      const tally = deckTally(deck, lanes, (card) => v.lanes[card] ?? -1);
      for (const row of v.rows) {
        expect(tally.before(row.idx) ?? null, `row ${String(row.idx)}`).toBe(row.before);
        expect(tally.totals(row.idx), `row ${String(row.idx)}`).toEqual(row.totals);
      }
    }
  });

  it('a uniq member is dealt from one window the size of its population', () => {
    for (const v of vectors.wholeRun) {
      const deck = deckForWholeRun(v.n, v.weights, v.seed, v.stream);
      expect(deck.key).toBe(v.key);
      expect(deck.W).toBe(v.n);
      expect(deck.q).toEqual(v.q);
      expect(v.q.reduce((x, y) => x + y, 0)).toBe(v.n);
      const tally = deckTally(deck, v.weights.length, (card) => card);
      for (const row of v.rows) {
        expect(slotAt(deck, row.idx)).toBe(row.slot);
        expect(categoryAt(deck, row.idx)).toBe(row.category);
        expect(tally.before(row.idx)).toBe(row.rank);
      }
    }
  });

  it('repeat slot arithmetic over the lengths deck', () => {
    for (const v of vectors.repeats) {
      const deal = repeatDeal({ ...v.repeat, separator: ',' }, v.seed, v.stream);
      for (const row of v.rows) {
        expect(deal.at(row.p)).toEqual({ keep: row.keep, start: row.start });
      }
    }
  });
});
