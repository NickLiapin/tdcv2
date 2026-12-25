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
 * of every ten. Each tenth is cut into tenths again, and those again, down to single
 * cards; the tenths of a tenth are taken from its two halves in turn. Hence:
 *
 *   - every 10 rows hold one card of each tenth        — shares in 10% are exact;
 *   - every 20 rows hold one of each half of a tenth   — shares in 5% are exact;
 *   - every 100 rows hold one of each hundredth        — shares in 1% are exact;
 *   - every 1,000 rows hold one of each thousandth, and so on.
 *
 * Any other share ends inside a tenth, a hundredth and so on, and can miss by the card or
 * two dealt from there. Within ten rows the order is a shuffle, so nothing shows a pattern.
 * What the window holds in full does not change: this is still a bijection of its cards.
 *
 * ── When the cards do not divide ─────────────────────────────────────────────
 * With `n = 10·F + T` cards, `T` of the tenths are one card longer. The first `10·F`
 * rows take `F` cards from every tenth, and the last `T` rows take the odd ones. Which
 * cards are odd would then be fixed by arithmetic, and those cards would never come
 * early, so the whole circle of cards is turned by a keyed step.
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

/**
 * The card that place `o` of `n` is dealt. `order` says which tenth each of ten places in a
 * row takes from; inside the tenths it is always `alternate`.
 */
function deal(
  o: number,
  n: number,
  key: number,
  order: (at: number, key: number) => number,
): number {
  if (n < 10) return shuffleFew(o, n, key);
  const each = Math.floor(n / 10);
  const odd = n - 10 * each;
  const round = Math.min(Math.floor(o / 10), each);
  const at = o - 10 * round;
  const j =
    round < each
      ? order(at, windowKey(key, round))
      : longerTenth(shuffleFew(at, odd, (key ^ ODD) >>> 0), odd);
  const before = Math.floor((j * odd) / 10);
  const size = each + Math.floor(((j + 1) * odd) / 10) - before;
  const card = j * each + before + deal(round, size, windowKey((key ^ TENTH) >>> 0, j), alternate);
  return odd === 0 ? card : (card + (windowKey((key ^ TURN) >>> 0, 0) % n)) % n;
}

/** The card position `o` of a window of `n` cards is dealt, under the window's key. */
export function evenSlot(o: number, n: number, key: number): number {
  return deal(o, n, key, shuffleTen);
}

/** The card row `idx` is dealt from windows of `n` cards, each under a key of its own. */
export function evenSlotAt(idx: number, n: number, key: number): number {
  const w = Math.floor(idx / n);
  return evenSlot(idx - w * n, n, windowKey(key, w));
}
