/**
 * Decks — how every exact share in TDC is laid out over rows.
 *
 * ── Why a deck, and not a quota over the run ─────────────────────────────────
 * An exact share used to be planned over the whole run: Hamilton quotas over
 * `count` rows, then a keyed permutation of `[0, count)` deciding which row got
 * which slot. Both halves read `count`, so growing the run moved every row. Row
 * 7,510 got a different person while its card number — a formula of the row —
 * stayed put, and a 10,000-row sample was not the head of the 10,000,000-row run.
 *
 * A deck reads nothing about the run. It is a fixed multiset of `W` cards — the
 * window — holding each value exactly `q_v` times, and it is dealt in a fresh
 * keyed order every `W` rows: row `idx` reads window `w = floor(idx / W)` at
 * position `o = idx mod W`, and gets the card `evenSlot(o, W, windowKey(key, w))`.
 * So a row's value is a function of the weights, the seed, the stream and its own
 * index, and every run is byte for byte the prefix of every longer run.
 *
 * A share is exact in every FULL window — at 100, 1,000, 10,000 rows for whole-number
 * percents. The last partial one is the head of a full window, and a window is dealt
 * evenly (`even-deal.ts`): shares in 10% are exact at every ten rows, shares in 5% at every
 * twenty, a plain list of three at every thirty, any other share within a row or two. The rows of a group are numbered in
 * file order (`tally.ts`), so the same holds inside one.
 *
 * ── The arithmetic, which every implementation reproduces exactly ────────────
 * Weights are non-negative integers. They are reduced by their gcd; when their sum
 * `S` is past 2^30 they are rescaled to 2^30 seats (largest remainders, ties to the
 * lowest index) and reduced again. The window is `lcm(S, 10)` for `S ≤ 100` and
 * `S` otherwise, so whole-number percents are exact at every hundred rows. Nothing
 * here touches a float except the decimal reading of typed shares, and that is
 * pinned in `deck-vectors.json`.
 */

import { permute, permuteKey } from '../prng/permute.js';
import { createPrng } from '../prng/prng.js';
import { evenDeal, evenSlotAt, windowKey, type EvenDeal } from './even-deal.js';
import { computeCountsPerValue } from './hamilton.js';
import { expandPercentMask, normalizeMaskParts } from './percent-mask.js';

export { windowKey } from './even-deal.js';

/** The most seats a deck may have; a heavier one is rescaled to exactly this many. */
const MAX_SEATS = 2n ** 30n;

/** A deck's fixed shape: the reduced weights and what one window holds. */
export interface DeckShape {
  /** The weights, reduced by their gcd (and rescaled when they were too heavy). */
  readonly a: readonly number[];
  /** The sum of `a`. */
  readonly S: number;
  /** Rows per window. */
  readonly W: number;
  /** How many cards of each value one window holds: `a_v · W / S`. */
  readonly q: readonly number[];
  /** Value `v` owns the window's slots `[lo_v, hi_v)`. */
  readonly lo: readonly number[];
  readonly hi: readonly number[];
  /**
   * How the window is dealt evenly from its first row on. Null for a list of more than a
   * hundred equal values: it has no share to keep, so it is shuffled whole.
   */
  readonly even: EvenDeal | null;
}

/** A deck and the key it is dealt with — `permuteKey(seed, streamId)`. */
export interface Deck extends DeckShape {
  readonly key: number;
  /** The card of a row, when the deck is dealt together with others (`joint-deal.ts`). */
  readonly dealt?: ((idx: number) => number) | undefined;
}

/**
 * Shapes by the weights array they were computed from.
 *
 * A pack's weights are one array for the life of a run, and a one-row build —
 * a redraw, a pack body built for a single row — would otherwise redo the
 * arithmetic over every one of a surname list's 160,000 values on every row.
 */
const shapes = new WeakMap<readonly number[], DeckShape>();

/** The fixed shape for these weights. Throws when no weight is positive. */
export function deckShape(weights: readonly number[]): DeckShape {
  const cached = shapes.get(weights);
  if (cached) return cached;
  const shape = computeShape(weights);
  shapes.set(weights, shape);
  return shape;
}

/** A deck over these weights, dealt with `key`. */
export function deckOf(weights: readonly number[], key: number): Deck {
  return { ...deckShape(weights), key };
}

function computeShape(weights: readonly number[]): DeckShape {
  let big = weights.map((w) => {
    if (!Number.isInteger(w) || w < 0) {
      throw new Error(`deck: weight ${String(w)} is not a non-negative whole number`);
    }
    return BigInt(w);
  });
  let g = gcdAll(big);
  if (g === 0n) throw new Error('deck: every weight is zero, so there is nothing to deal');
  big = big.map((x) => x / g);
  let sum = big.reduce((acc, x) => acc + x, 0n);
  if (sum > MAX_SEATS) {
    big = rescale(big, sum);
    g = gcdAll(big);
    big = big.map((x) => x / g);
    sum = big.reduce((acc, x) => acc + x, 0n);
  }

  const a = big.map(Number);
  const S = Number(sum);
  // Rows are dealt by tens, so a light deck takes a whole number of tens. Whole-number percents
  // reduce to a sum dividing 100, and then the window divides 100 too: they are exact at every
  // hundred. A heavier deck is its own window.
  const W = S <= 100 ? (S * 10) / Number(gcd(BigInt(S), 10n)) : S;
  const per = W / S;
  const q = a.map((x) => x * per);
  const lo: number[] = [];
  const hi: number[] = [];
  let acc = 0;
  for (const c of q) {
    lo.push(acc);
    acc += c;
    hi.push(acc);
  }
  const even = S <= 100 || q.some((cards) => cards > 1) ? evenDeal(W) : null;
  return { a, S, W, q, lo, hi, even };
}

/**
 * Exactly `2^30` seats in proportion to `weights`: the whole part of each share
 * first, then one more seat to each of the largest remainders, ties to the lowest
 * index. Integer arithmetic throughout, so every implementation seats the same.
 */
function rescale(weights: readonly bigint[], sum: bigint): bigint[] {
  const seats = weights.map((w) => (w * MAX_SEATS) / sum);
  const remainders = weights.map((w) => (w * MAX_SEATS) % sum);
  let leftover = MAX_SEATS - seats.reduce((acc, x) => acc + x, 0n);
  const order = weights.map((_, i) => i);
  order.sort((x, y) => {
    const rx = remainders[x] ?? 0n;
    const ry = remainders[y] ?? 0n;
    if (rx !== ry) return rx > ry ? -1 : 1;
    return x - y;
  });
  for (const i of order) {
    if (leftover === 0n) break;
    seats[i] = (seats[i] ?? 0n) + 1n;
    leftover -= 1n;
  }
  return seats;
}

function gcd(x: bigint, y: bigint): bigint {
  let p = x;
  let r = y;
  while (r !== 0n) [p, r] = [r, p % r];
  return p;
}

function gcdAll(values: readonly bigint[]): bigint {
  let g = 0n;
  for (const v of values) if (v !== 0n) g = gcd(v, g);
  return g;
}

/**
 * A deck dealt ONCE over a whole population of `n` rows — the layout of a column
 * that takes part in a `uniq`.
 *
 * `uniq` is the one place a run is allowed to look at itself whole: a compound
 * `uniq="true"` and a `<uniq>` group rearrange rows by finding the tuples that
 * repeat across the entire run. Their columns keep the guarantee they had before
 * decks, which is what makes a small group feasible at all — every share exact
 * over the run, so a 2×2×3 group fills its twelve rows on every seed. Dealt in
 * windows of 100, the twelve rows would be the head of each deck, a sample, and a
 * sample of a tight pool often cannot be arranged.
 *
 * It is still a deck — the same reading functions apply — with one window the
 * size of the population: `W = n`, the counts are Hamilton quotas of `n`
 * (`computeCountsPerValue`, ties broken by the `${seed}|${streamId}|pct` stream it
 * has always used), and row `o` holds the card `permute(o, n, windowKey(key, 0))`.
 * The shares are the deck's own weights read as percents, `a_v · 100 / S`. Such a
 * column reads `n`, so it is NOT the prefix of a longer run: that is the exception
 * uniq has always been.
 */
export function deckForWholeRun(
  n: number,
  weights: readonly number[],
  seed: string,
  streamId: string,
): Deck {
  const { a, S } = deckShape(weights);
  const q = computeCountsPerValue(
    n,
    a.map((x) => (x * 100) / S),
    createPrng(`${seed}|${streamId}|pct`),
  );
  const lo: number[] = [];
  const hi: number[] = [];
  let acc = 0;
  for (const c of q) {
    lo.push(acc);
    acc += c;
    hi.push(acc);
  }
  return { a, S, W: n, q, lo, hi, even: null, key: permuteKey(seed, streamId) };
}

/** The slot of its window that row `idx` is dealt, under `windowKey(key, w)`. */
export function slotAt(deck: Deck, idx: number): number {
  if (deck.even !== null) return evenSlotAt(idx, deck.even, deck.key);
  const w = Math.floor(idx / deck.W);
  return permute(idx - w * deck.W, deck.W, windowKey(deck.key, w));
}

/** The value whose slots `[lo_v, hi_v)` hold `slot` — never a value with no cards. */
function valueOfSlot(deck: DeckShape, slot: number): number {
  let lo = 0;
  let hi = deck.hi.length - 1;
  while (lo < hi) {
    const mid = (lo + hi) >> 1;
    if (slot < (deck.hi[mid] ?? 0)) hi = mid;
    else lo = mid + 1;
  }
  return lo;
}

/** The value row `idx` is dealt. */
export function categoryAt(deck: Deck, idx: number): number {
  if (deck.dealt !== undefined) return deck.dealt(idx);
  return valueOfSlot(deck, slotAt(deck, idx));
}

const equalOf = new Map<number, readonly number[]>();

/**
 * One weight per value — a plain list, where every value is as likely as any other.
 *
 * The same array for the same length, so a plain list's deck shape is worked out
 * once per run rather than once per row of every one-row build that deals from it.
 */
export function equalWeights(n: number): readonly number[] {
  let weights = equalOf.get(n);
  if (!weights) {
    weights = Object.freeze(new Array<number>(n).fill(1));
    equalOf.set(n, weights);
  }
  return weights;
}

/**
 * The smallest `d` in 0…9 for which every number, scaled by `10^d`, is a whole
 * number to within a relative 1e-9 — 9 when none is. Float operations only, and
 * `10^d` is an exact double, so every implementation lands on the same `d`.
 */
function decimalScale(values: readonly number[]): number {
  for (let d = 0; d <= 9; d++) {
    const scale = 10 ** d;
    const whole = values.every((x) => {
      const y = x * scale;
      return Math.abs(y - Math.round(y)) <= 1e-9 * Math.max(1, y);
    });
    if (whole) return d;
  }
  return 9;
}

/**
 * Numbers as integer weights, by one common decimal scale: `0.5, 1.25` → `50, 125`.
 * For a weight column read from a file, and an advanced_regex weighted choice.
 */
export function decimalWeights(values: readonly number[]): number[] {
  const scale = 10 ** decimalScale(values);
  return values.map((x) => Math.round(x * scale));
}

/**
 * A percent mask as integer weights, one per value.
 *
 * The typed parts are read by `decimalWeights`'s rule. The parts left empty share
 * what the typed ones leave of 100: each gets that remainder `R` while every typed
 * part is multiplied by the number of empty ones, `E` — so the shares come out
 * exactly as `expandPercentMask` states them, `R / E` per empty part, with no
 * division. When the typed parts already make 100, `R` is 0 and an empty part is a
 * value that never appears, which is what a share of zero has always meant.
 *
 * The mask is validated first, by the very function that reads it as shares, so a
 * bad mask fails with the same message wherever it is written.
 */
export function maskWeights(mask: string, valueCount: number): number[] {
  expandPercentMask(mask, valueCount);
  const parts = normalizeMaskParts(mask, valueCount);
  const typed = parts.filter((p) => p !== '').map(Number);
  const scale = 10 ** decimalScale(typed);
  const ints = parts.map((p) => (p === '' ? undefined : Math.round(Number(p) * scale)));
  const empties = ints.filter((x) => x === undefined).length;
  if (empties === 0) return ints.map((x) => x ?? 0);
  const typedSum = ints.reduce<number>((acc, x) => acc + (x ?? 0), 0);
  const remainder = Math.max(0, 100 * scale - typedSum);
  return ints.map((x) => (x === undefined ? remainder : x * empties));
}

/** `percent=` as deck weights when it is written, equal weights when it is not. */
export function percentWeights(
  percentAttr: string | undefined,
  valueCount: number,
): readonly number[] {
  return percentAttr !== undefined && percentAttr.trim() !== ''
    ? maskWeights(percentAttr, valueCount)
    : equalWeights(valueCount);
}
