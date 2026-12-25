/**
 * The order a window is dealt in: even from its first row, not only at its end.
 *
 * ── Why a plain shuffle is not enough ────────────────────────────────────────
 * A window of 100 cards shuffled as a whole holds 50/30/20 exactly at row 100 and
 * nowhere before it. Its first twenty rows are twenty cards drawn blind: 10/6/4 came
 * out for one seed in twenty, and the worst seeds were nine rows off. A file of twenty
 * rows IS those first twenty rows.
 *
 * So the cards, which lie sorted by value, are cut into tenths, and every ten rows take
 * one card from each. A value that owns three tenths of the cards then gets three rows
 * of every ten. Each tenth is cut into tenths again, and those once more; the tenths of a
 * tenth are taken from its two halves in turn. Hence:
 *
 *   - every 10 rows hold one card of each tenth        — shares in 10% are exact;
 *   - every 20 rows hold one of each half of a tenth   — shares in 5% are exact;
 *   - every 100 rows hold one of each hundredth        — shares in 1% are exact;
 *   - every 1,000 rows hold one of each thousandth.
 *
 * What is left after three cuts, or sooner when there are fewer than ten cards, is walked by
 * one step close to the golden section of its size: however many of those cards are out,
 * they lie evenly over it. In a long window two or three more levels of tenths would do the
 * same at twice the price.
 *
 * Any other share ends inside a tenth, a hundredth and so on, and can miss by the card or
 * two dealt from there. Within ten rows the order is a shuffle, so nothing shows a pattern.
 * What the window holds in full does not change: this is still a bijection of its cards.
 *
 * ── When the cards do not divide ─────────────────────────────────────────────
 * With `n = 10·F + T` cards, `T` of the tenths are one card longer. The first `10·F`
 * rows take `F` cards from every tenth, and the last `T` rows take the odd ones. Which
 * cards are odd would then be fixed by arithmetic, and those cards would never come
 * early, so the whole circle of cards is turned by a keyed step — once, at the first level
 * that does not divide: under a turned circle no card has a fixed place at any level below.
 *
 * All of it is integer arithmetic on 32-bit keys, pinned in `deck-vectors.json`.
 */

/** Set apart the draws that one key serves. */
const TENTH = 0x5bd1e995;
const TURN = 0x27d4eb2f;
const ODD = 0x165667b1;

/**
 * The key window `w` is dealt with: a 32-bit avalanche of the deck's key and the
 * window number, so consecutive windows are shuffled independently. `w + 1` is
 * taken modulo 2^32, as `Math.imul` takes it.
 */
export function windowKey(key: number, w: number): number {
  let h = (key ^ Math.imul(w + 1, 0x9e3779b1)) >>> 0;
  h = Math.imul(h ^ (h >>> 16), 0x85ebca6b) >>> 0;
  h = Math.imul(h ^ (h >>> 13), 0xc2b2ae35) >>> 0;
  return (h ^ (h >>> 16)) >>> 0;
}

/** One pass over ten places seen as two halves of five: swap, turn each half, swap. */
function stir(x: number, k: number): number {
  let half = x < 5 ? 0 : 1;
  let place = x - 5 * half;
  half ^= (k >>> place) & 1;
  const step = 1 + ((k >>> (5 + 2 * half)) & 3);
  const from = (k >>> (9 + 9 * half)) & 511;
  place = (from + step * place) % 5;
  half ^= (k >>> (27 + place)) & 1;
  return 5 * half + place;
}

/**
 * A shuffle of `0 … 9`. The Feistel walk of `permute` is not used here: on a domain this
 * small it favours some orders, and it costs ten times as much.
 */
function shuffleTen(x: number, key: number): number {
  return stir((3 * stir(x, key) + 1) % 10, Math.imul(key ^ (key >>> 15), 0x2c1b3c6d));
}

/** A shuffle of `0 … n−1`, for `n ≤ 10`. */
function shuffleFew(i: number, n: number, key: number): number {
  if (n <= 1) return 0;
  let x = i;
  do x = shuffleTen(x, key);
  while (x >= n);
  return x;
}

/**
 * The order `0 … 9` in which a tenth gives out its own tenths: every two in a row come
 * from different halves, and each half is walked in steps of two or three, so that no
 * stretch of it waits long.
 */
function alternate(m: number, key: number): number {
  const pair = m >>> 1;
  const upper = (m & 1) ^ ((key >>> (25 + pair)) & 1);
  const from = upper ? key >>> 12 : key;
  const step = 2 + ((key >>> (upper ? 30 : 24)) & 1);
  return 5 * upper + (((from & 4095) + step * pair) % 5);
}

/** Of the tenths that are one card longer, `odd` out of ten, the `t`-th. */
function longerTenth(t: number, odd: number): number {
  return Math.ceil(((t + 1) * 10) / odd) - 1;
}

/** How many times the cards are cut into tenths. */
const LEVELS = 3;

/**
 * The steps at most ten cards are walked by, by their number. None is written for four and six:
 * every step that visits them all goes from a card to its neighbour, so they are shuffled.
 */
const FEW_STEPS = [0, 1, 1, 1, 0, 3, 0, 4, 5, 5, 7];

/** The fixed part of an even deal: how many cards, and how a thousandth of them is walked. */
export interface EvenDeal {
  /** Cards in the window. */
  readonly n: number;
  /** The smaller of the two sizes a thousandth may have; the other is one card more. */
  readonly least: number;
  /** The step each of the two sizes is walked by. */
  readonly steps: readonly [number, number];
}

/** Even deals of a window of `n` cards, `n ≤ 2^30`. */
export function evenDeal(n: number): EvenDeal {
  const least = Math.floor(n / 1000);
  return { n, least, steps: [goldenStep(least), goldenStep(least + 1)] };
}

/** The first number from the golden section of `m` up that shares no divisor with `m`. */
function goldenStep(m: number): number {
  if (m <= 10) return 1; // FEW_STEPS has theirs
  let step = Math.floor((m * 618034) / 1000000);
  while (gcd(m, step) !== 1) step++;
  return step;
}

function gcd(x: number, y: number): number {
  let p = x;
  let r = y;
  while (r !== 0) [p, r] = [r, p % r];
  return p;
}

/** The card position `o` of a window is dealt, under the window's key. */
export function evenSlot(o: number, deal: EvenDeal, key: number): number {
  let place = o;
  let n = deal.n;
  let k = key;
  let base = 0; // the first of the cards still in question
  let circle = 0; // the size of the circle that is turned, and its first card
  let start = 0;
  let turn = 0;
  for (let level = 0; level < LEVELS && n >= 10; level++) {
    const each = Math.floor(n / 10);
    const odd = n - 10 * each;
    const round = Math.min(Math.floor(place / 10), each);
    const at = place - 10 * round;
    let j: number; // the tenth this place takes its card from
    if (round === each) j = longerTenth(shuffleFew(at, odd, (k ^ ODD) >>> 0), odd);
    else if (level === 0) j = shuffleTen(at, windowKey(k, round));
    else j = alternate(at, windowKey(k, round));
    if (odd !== 0 && circle === 0) {
      circle = n;
      start = base;
      turn = windowKey((k ^ TURN) >>> 0, 0) % n;
    }
    const before = Math.floor((j * odd) / 10);
    base += j * each + before;
    place = round;
    n = each + Math.floor(((j + 1) * odd) / 10) - before;
    k = windowKey((k ^ TENTH) >>> 0, j);
  }
  const card = base + walk(place, n, k, deal);
  return circle === 0 ? card : start + ((card - start + turn) % circle);
}

/** The card place `o` takes of the last `n`: a keyed start, one step, one of two directions. */
function walk(o: number, n: number, key: number, deal: EvenDeal): number {
  const step = (n <= 10 ? FEW_STEPS[n] : deal.steps[n - deal.least]) ?? 0;
  if (step === 0) return shuffleFew(o, n, key);
  const card = ((key % n) + o * step) % n;
  return key >>> 31 === 0 ? card : n - 1 - card;
}

/** The card row `idx` is dealt from windows of `deal.n` cards, each under a key of its own. */
export function evenSlotAt(idx: number, deal: EvenDeal, key: number): number {
  const w = Math.floor(idx / deal.n);
  return evenSlot(idx - w * deal.n, deal, windowKey(key, w));
}
