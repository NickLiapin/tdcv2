/**
 * Regenerate `fixtures/cross-language/deck-vectors.json` from the reference implementation.
 *
 * A deck is the one layout every exact share is dealt from — `percent=`, weighted packs and
 * files, `<mix>`, repeat lengths, number length groups — so it is the one piece of arithmetic
 * every port must get identical before any config can agree. Pinned as data: the window key,
 * how each kind of weight becomes integers, the shape `{a, S, W, q}` those integers give, the
 * rescale past 2^30 seats, and what a deck deals at rows chosen to sit on window boundaries.
 *
 *     npx tsx scripts/deck-vectors.ts           write the file
 *     npx tsx scripts/deck-vectors.ts --check   fail when the file is out of date
 */

import { readFileSync, writeFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { isDeepStrictEqual } from 'node:util';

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
  type Deck,
} from '../src/distribution/deck.js';
import { evenDeal, evenSlot } from '../src/distribution/even-deal.js';
import { deckTally } from '../src/distribution/tally.js';
import { permuteKey } from '../src/prng/permute.js';
import { repeatDeal } from '../src/sequence/repeat.js';

const HERE = dirname(fileURLToPath(import.meta.url));
const OUT = resolve(HERE, '../../fixtures/cross-language/deck-vectors.json');

const shapeOf = (weights: readonly number[]) => {
  const { a, S, W, q } = deckShape(weights);
  return { a, S, W, q };
};

const WINDOW_KEYS = [0, 1, 0x9e3779b1, 0xffffffff, 123456789].flatMap((key) =>
  [0, 1, 2, 1000, 10_000_000, 0xfffffffe].map((w) => ({ key, w, expected: windowKey(key, w) })),
);

const KEYS = [
  ['deck', 'Gender'],
  ['deck', 'Gender#replen'],
  ['', 'x'],
  ['42', 'Orders.Status#c1#p0'],
].map(([seed = '', stream = '']) => ({ seed, stream, expected: permuteKey(seed, stream) }));

const MASKS: readonly [string, number][] = [
  ['50,30,20', 3],
  ['60,40', 2],
  ['12.5,', 2],
  ['33.3,33.3,', 3],
  [',50', 3],
  ['30,40', 3],
  ['50,50', 3],
  ['0.001,99.999', 2],
  ['33.33,33.33,33.34', 3],
  ['0,100', 2],
];

const DECIMALS: readonly (readonly number[])[] = [
  [20000, 10000],
  [0.5, 1.25],
  [70, 20, 10],
  [2.5, 97.5],
  [1 / 3, 2 / 3],
  [10, 30, 60],
];

const PACKS: readonly (readonly number[])[] = [
  [13, 7, 1],
  [0, 4, 6],
  [2_000_000, 1_000_000, 3],
];

const WEIGHTS = [
  ...MASKS.map(([mask, valueCount]) => {
    const weights = maskWeights(mask, valueCount);
    return { source: 'mask', mask, valueCount, weights, shape: shapeOf(weights) };
  }),
  ...[1, 3, 7, 101].map((valueCount) => {
    const weights = equalWeights(valueCount);
    return { source: 'equal', valueCount, weights, shape: shapeOf(weights) };
  }),
  ...DECIMALS.map((values) => {
    const weights = decimalWeights(values);
    return { source: 'decimal', values, weights, shape: shapeOf(weights) };
  }),
  ...PACKS.map((counts) => ({ source: 'pack', weights: counts, shape: shapeOf(counts) })),
];

const RESCALE: readonly (readonly number[])[] = [
  [2 ** 40, 2 ** 41 + 1, 7],
  [2 ** 30, 1],
  [3 ** 20, 5 ** 13, 7 ** 10, 11 ** 8],
  [1_000_000_007, 999_999_937, 3, 0],
];

/*
 * One window dealt evenly: every place of the small ones, whose last cards come in every number
 * from one to nine; of the large ones the places on either side of a ten, a hundred and a
 * thousand, and the last rows, which take the odd cards. A size that divides into tenths all the
 * way (1,000), at no level (1,237), only at the first (250); thousandths of more than ten cards
 * (from 12,345 up), to the heaviest window; and keys with the top bit set and clear.
 */
const EVEN_SLOTS = [
  { n: 10, key: 11 },
  { n: 20, key: 12 },
  { n: 30, key: 0x80000013 },
  { n: 40, key: 14 },
  { n: 50, key: 0x80000015 },
  { n: 60, key: 16 },
  { n: 70, key: 0x80000017 },
  { n: 80, key: 18 },
  { n: 90, key: 19 },
  { n: 96, key: 20 },
  { n: 100, key: 0 },
  { n: 100, key: 0xffffffff },
  { n: 125, key: 123456789 },
  { n: 250, key: 0x9e3779b1 },
  { n: 1000, key: 7 },
  { n: 1237, key: 0x80000001 },
  { n: 12_345, key: 99 },
  { n: 1_000_003, key: 42 },
  { n: 2 ** 30, key: 0xdeadbeef },
].map(({ n, key }) => {
  const near = [0, 1, 9, 10, 11, 19, 20, 99, 100, 101, 999, 1000, 1001, n >> 1, n - 11, n - 4];
  const rows = n <= 125 ? Array.from({ length: n }, (_, o) => o) : [...near, n - 3, n - 2, n - 1];
  const places = [...new Set(rows)].filter((o) => o < n).sort((x, y) => x - y);
  return { n, key, places, slots: places.map((o) => evenSlot(o, evenDeal(n), key)) };
});

const DECKS: readonly { weights: readonly number[]; seed: string; stream: string }[] = [
  { weights: maskWeights('50,30,20', 3), seed: 'deck', stream: 'Gender' },
  { weights: maskWeights('12.5,', 2), seed: 'deck', stream: 'Share' },
  { weights: equalWeights(3), seed: 's', stream: 'Plain' },
  { weights: equalWeights(101), seed: 's', stream: 'Wide' },
  { weights: decimalWeights([0.5, 1.25]), seed: '7', stream: 'City' },
  { weights: [13, 7, 1], seed: 'pack', stream: 'Name' },
  { weights: [2 ** 40, 2 ** 41 + 1, 7], seed: 'big', stream: 'Heavy' },
  // Dealt evenly: a second card of one value is enough. Shuffled whole: more than a hundred values, one card each.
  { weights: [2, ...equalWeights(148)], seed: 's', stream: 'Almost' },
  { weights: equalWeights(150), seed: 's', stream: 'Long' },
];

const rowsOf = (W: number): number[] => [0, 1, W - 1, W, 7 * W + 3, 10_000_000 + 11];

/** A rank is a count of the window's earlier rows, so it is pinned where a port can afford it. */
const COUNTED = 20_000;

/** How many earlier rows of the run were dealt the same value. */
const rankOf = (deck: Deck): ((idx: number) => number | undefined) => {
  const tally = deckTally(deck, deck.a.length, (card) => card);
  return (idx) => (idx % deck.W > COUNTED ? undefined : tally.before(idx));
};

const DEALS = DECKS.map(({ weights, seed, stream }) => {
  const key = permuteKey(seed, stream);
  const deck = deckOf(weights, key);
  const rank = rankOf(deck);
  return {
    weights,
    seed,
    stream,
    key,
    W: deck.W,
    rows: rowsOf(deck.W).map((idx) => {
      const r = rank(idx);
      return {
        idx,
        slot: slotAt(deck, idx),
        category: categoryAt(deck, idx),
        ...(r === undefined ? {} : { rank: r }),
      };
    }),
  };
});

/*
 * Several values counted as one group (`<case is="a|b">`), or in no group at all, and a window
 * longer than the stretch a tally works out at once. `lanes` says which count each value adds to,
 * −1 for none; `before` is what the row's own count held before it, and `totals` every count over
 * the rows above `idx`.
 */
const TALLIES = [
  { weights: maskWeights('50,30,20', 3), lanes: [0, -1, 0] },
  { weights: equalWeights(5), lanes: [0, 1, 0, 1, 2] },
  { weights: [5000, 4999, 2], lanes: [0, 0, 1] },
  { weights: [9000, 0, 1003], lanes: [0, 1, 2] },
].map(({ weights, lanes }) => {
  const deck = deckOf(weights, permuteKey('tally', 'Group'));
  const tally = deckTally(deck, Math.max(...lanes) + 1, (card) => lanes[card] ?? -1);
  const { W } = deck;
  const rows = [0, 1, 99, 100, 4095, 4096, 4097, 8192, W - 1, W, W + 1, 3 * W + 4099, 7];
  return {
    weights,
    lanes,
    seed: 'tally',
    stream: 'Group',
    rows: rows.map((idx) => ({
      idx,
      before: tally.before(idx) ?? null,
      totals: tally.totals(idx),
    })),
  };
});

/*
 * A column that takes part in a uniq is dealt from ONE window the size of its population:
 * the quotas are Hamilton's over that size (ties broken by the `<seed>|<stream>|pct` draw,
 * each share `a_v·100/S` as a float), the cards are permuted under `windowKey(key, 0)`.
 * Sizes are chosen to tie (3 equal values over 2, 5 and 7 rows), to leave a value without
 * a card, and to sit far below and above the windowed deck's own W.
 */
const WHOLE_RUNS: readonly {
  n: number;
  weights: readonly number[];
  seed: string;
  stream: string;
}[] = [
  { n: 2, weights: equalWeights(3), seed: 's', stream: 'K.b' },
  { n: 5, weights: equalWeights(3), seed: 's', stream: 'L' },
  { n: 7, weights: equalWeights(3), seed: 'whole', stream: 'L' },
  { n: 12, weights: maskWeights('50,50', 2), seed: 'whole', stream: 'G' },
  { n: 13, weights: maskWeights('50,30,20', 3), seed: 'deck', stream: 'Gender' },
  { n: 30, weights: maskWeights('20,80', 2), seed: 's1', stream: 'Plan' },
  { n: 1000, weights: [13, 7, 1], seed: 'pack', stream: 'Name' },
];

const WHOLE = WHOLE_RUNS.map(({ n, weights, seed, stream }) => {
  const deck = deckForWholeRun(n, weights, seed, stream);
  const rank = rankOf(deck);
  const rows = [...new Set([0, 1, n >> 1, n - 2, n - 1])].filter((i) => i >= 0 && i < n);
  return {
    n,
    weights,
    seed,
    stream,
    key: deck.key,
    q: deck.q,
    rows: rows.map((idx) => ({
      idx,
      slot: slotAt(deck, idx),
      category: categoryAt(deck, idx),
      rank: rank(idx),
    })),
  };
});

const REPEATS = [
  { min: 1, max: 3, lengths: undefined },
  { min: 0, max: 2, lengths: [50, 30, 20] },
  { min: 2, max: 2, lengths: undefined },
].map(({ min, max, lengths }) => {
  const spec = { min, max, separator: ',', ...(lengths ? { lengths } : {}) };
  const deal = repeatDeal(spec, 'deck', 'Tags');
  const W = deckShape(lengths ? decimalWeights(lengths) : equalWeights(max - min + 1)).W;
  return {
    repeat: lengths ? { min, max, lengths } : { min, max },
    seed: 'deck',
    stream: 'Tags',
    rows: rowsOf(W).map((p) => ({ p, ...deal.at(p) })),
  };
});

const document = {
  schemaVersion: 1,
  $comment:
    'Deck layouts, as the TypeScript reference computes them. Regenerate with ' +
    '`npx tsx scripts/deck-vectors.ts`. `windowKey` and `permuteKey` are the two keys; ' +
    '`weights` turns each kind of share into integers and gives the deck shape {a, S, W, q}; ' +
    '`rescale` is the shape of decks heavier than 2^30 seats; `evenSlots` is the card each place ' +
    'of one window of n cards is dealt under a key (`evenSlot`), the order of every deck in which ' +
    'some value has a second card — any other is permuted; `deals` is what a deck deals at ' +
    'rows chosen to sit on window boundaries (slot, category, and rank: how many earlier rows were ' +
    'dealt the same value — left out where counting them would walk a very long window); ' +
    '`tallies` counts rows by group, several values to one count or none; ' +
    "`repeats` is a row's length and first value slot, which is how many values the rows above " +
    'it keep (lengths deck: stream `<stream>#replen`); ' +
    '`wholeRun` is the one-window deck a uniq member is dealt from (`deckForWholeRun`): W = n, ' +
    'q = Hamilton quotas of n with ties broken by createPrng(`<seed>|<stream>|pct`), cards ' +
    'permuted under windowKey(permuteKey(seed, stream), 0).',
  windowKey: WINDOW_KEYS,
  permuteKey: KEYS,
  weights: WEIGHTS,
  rescale: RESCALE.map((weights) => ({ weights, shape: shapeOf(weights) })),
  evenSlots: EVEN_SLOTS,
  deals: DEALS,
  tallies: TALLIES,
  repeats: REPEATS,
  wholeRun: WHOLE,
};

const text = `${JSON.stringify(document, null, 2)}\n`;
if (process.argv.includes('--check')) {
  // Compared as DATA, not as bytes: the commit hook runs prettier over every fixture, which folds
  // short arrays onto one line.
  const current: unknown = JSON.parse(readFileSync(OUT, 'utf8'));
  if (!isDeepStrictEqual(current, JSON.parse(text))) {
    console.error(`${OUT} is out of date — run: npx tsx scripts/deck-vectors.ts`);
    process.exit(1);
  }
  console.error(`${OUT} is up to date`);
} else {
  writeFileSync(OUT, text);
  console.error(`wrote ${OUT}`);
}
