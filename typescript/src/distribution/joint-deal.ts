/**
 * Several decks dealt together, so that no row is dealt one text twice.
 *
 * ── Why the decks have to know of each other ─────────────────────────────────
 * The members of a `<distinct>` are dealt each from a deck of its own, and on some rows two
 * of them are dealt the same text. Drawing one of the two again puts a card on the table that
 * no deck held: over a thousand rows a list of 50/30/20 came out 337/370/293. So nothing is drawn
 * again here. The member TRADES its card with another row of the same block, and every deck
 * still holds exactly the cards it held.
 *
 * ── One trade ────────────────────────────────────────────────────────────────
 * Row `o` is dealt `v` twice. Take a row `j` with no `v` on it and let the two rows exchange the
 * member's cards. Row `j` is glad of `v`. Row `o` gets `j`'s card `w`; if another member of `o`
 * already holds a `w`, that member exchanges too, and so on along the members. The walk ends:
 * it never comes back to a member, and `v` cannot come up in it, since `j` has none. Afterwards
 * row `o` repeats one text less and row `j` repeats nothing new.
 *
 * A row without `v` is there to be found exactly when the block holds `v` no more times than it
 * has rows. Hence the whole rule about what a `<distinct>` can keep: **the shares of one text,
 * added up over the members, must not pass 100%.** Below that every share stays exact; above it
 * no arrangement exists, and the rows left over keep their repeat for the caller to deal with.
 *
 * ── The block ────────────────────────────────────────────────────────────────
 * Cards are exchanged inside a block of rows that is a whole number of windows of every deck, so
 * a share that was exact in every window is exact in every block: a hundred rows for whole-number
 * percents, ten for shares in 10%. The nearest rows are asked first, those of the same ten before
 * any, so the run stays as even as it was dealt. A block reads nothing but the decks, and never
 * the length of the run: a longer run still begins with the shorter one.
 *
 * Windows that only come together after `BLOCK_LIMIT` rows — a list of names weighted by a census
 * beside a list of three — are exchanged in blocks of `LONG_BLOCK` rows instead, and a card then
 * stays inside the window it was dealt from, which keeps that window whole.
 *
 * ── The part of a block ──────────────────────────────────────────────────────
 * Most groups never need the whole block. A deck gives out one card of each tenth in every ten
 * rows, so its weights alone say how many rows of ten can hold one text (`crowdOf`). Where all the
 * members together cannot crowd ten rows with a text, those ten rows can always be settled among
 * themselves, and they are a block of their own: every ten rows then keep the cards they were
 * dealt, and three rows cost ten rows of work, not a thousand. Failing that, a hundred rows are
 * asked the same.
 */

import { categoryAt, type Deck, type DeckShape } from './deck.js';

/** The longest block worked out as one. */
const BLOCK_LIMIT = 10_000;

/** The block when the windows never line up within the limit. */
const LONG_BLOCK = 1_000;

/** The parts a block may be cut into. */
const PARTS = [10, 100] as const;

/** Blocks kept: the members are read together, and a group's rows run ahead. */
const KEPT = 4;

/** The text a card prints; undefined for one that repeats nothing: a blank, a value still to be drawn. */
export type CardText = (card: number) => string | undefined;

/** The most rows of ten on which this deck prints one text. */
export function crowdOf(deck: DeckShape, textOf: CardText): number {
  const tenth = Math.floor(deck.W / 10);
  const rows = new Map<string, number>();
  let most = 0;
  deck.q.forEach((cards, card) => {
    const text = cards > 0 ? textOf(card) : undefined;
    if (text === undefined) return;
    // So many cards lie side by side, in this many tenths at most, wherever they start.
    const held = (rows.get(text) ?? 0) + Math.min(cards, Math.ceil(cards / tenth) + 1);
    rows.set(text, held);
    if (held > most) most = held;
  });
  return most;
}

/** One member of a group: its deck, the texts of its cards, and `crowdOf` the two. */
export interface JointMember {
  readonly deck: Deck;
  readonly textOf: CardText;
  readonly crowd: number;
}

/** The decks of one group as decks that agree on every row. */
export function dealTogether(members: readonly JointMember[]): Deck[] {
  const rows = blockOf(members.map(({ deck }) => deck.W));
  const cut = partOf(rows, members);
  const kept: Block[] = [];
  let oldest = 0;
  const blockAt = (idx: number): Block => {
    for (const block of kept) if (idx >= block.first && idx < block.end) return block;
    const { first, end } = cut(idx);
    const block = new Block(members, first, end, rows);
    kept[oldest] = block;
    oldest = (oldest + 1) % KEPT;
    return block;
  };
  return members.map(({ deck }, m) => {
    // A block of several windows is the member's window now; a longer window stays its own.
    const times = rows % deck.W === 0 ? rows / deck.W : 1;
    return {
      ...deck,
      W: deck.W * times,
      q: times === 1 ? deck.q : deck.q.map((cards) => cards * times),
      dealt: (idx: number): number => {
        const block = blockAt(idx);
        return block.cards[m]?.[idx - block.first] ?? 0;
      },
    };
  });
}

/** The rows from `first` up to `end` that are worked out as one. */
interface Rows {
  readonly first: number;
  readonly end: number;
}

/** Which rows are worked out together with a row: a part of its block, or all of the block. */
function partOf(rows: number, members: readonly JointMember[]): (idx: number) => Rows {
  const windows = members.map(({ deck }) => deck.W);
  // Is no text on more of `n` rows in a row than there are? They touch one ten of a window more
  // where its tens do not start with the block's.
  const settles = (n: number): boolean =>
    members.reduce((sum, { deck: { W }, crowd }) => {
      const tens = Math.ceil(n / 10) + (W % 10 === 0 || W === rows ? 0 : 1);
      return sum + crowd * tens;
    }, 0) <= n;
  const part = PARTS.find(
    (n) => 2 * n <= rows && settles(n) && (rows % n === 0 || settles(n + (rows % n))),
  );
  const block = (idx: number): Rows => {
    const first = Math.floor(idx / rows) * rows;
    return { first, end: first + rows };
  };
  if (part === undefined) return block;
  // Where such a window ends inside the block, a part would be cut in two.
  const uneven = windows.filter((W) => W % part !== 0 && (rows % W !== 0 || W % 10 !== 0));
  const last = Math.floor(rows / part) - 1;
  return (idx) => {
    const whole = block(idx);
    if (uneven.some((W) => Math.floor(whole.first / W) !== Math.floor((whole.end - 1) / W))) {
      return whole;
    }
    const k = Math.min(Math.floor((idx - whole.first) / part), last);
    const first = whole.first + k * part;
    return { first, end: k === last ? whole.end : first + part };
  };
}

/** The rows after which every window ends at once, or `LONG_BLOCK` when that is too far. */
function blockOf(windows: readonly number[]): number {
  let rows = 1;
  for (const w of windows) {
    rows = (rows / gcd(rows, w)) * w;
    if (rows > BLOCK_LIMIT) return LONG_BLOCK;
  }
  return rows;
}

function gcd(x: number, y: number): number {
  let p = x;
  let r = y;
  while (r !== 0) [p, r] = [r, p % r];
  return p;
}

/** The rows worked out as one: the cards every member was dealt there, and their exchange. */
class Block implements Rows {
  readonly cards: number[][];
  private readonly rows: number;
  private readonly texts: (string | undefined)[][];
  /** The window a member's card may not leave; 0 when the block is made of whole windows. */
  private readonly bounds: readonly number[];

  constructor(
    members: readonly JointMember[],
    readonly first: number,
    readonly end: number,
    block: number,
  ) {
    this.rows = end - first;
    this.cards = members.map(({ deck }) =>
      Array.from({ length: this.rows }, (_, o) => categoryAt(deck, first + o)),
    );
    this.texts = this.cards.map((cards, m) => cards.map((card) => members[m]?.textOf(card)));
    this.bounds = members.map(({ deck }) => (block % deck.W === 0 ? 0 : deck.W));
    for (let o = 0; o < this.rows; o++) this.settle(o);
  }

  /** Trade until row `o` repeats nothing, or nothing more can be traded. */
  private settle(o: number): void {
    let m = 1;
    while (m < this.cards.length) {
      const text = this.texts[m]?.[o];
      // Each trade takes one repeat off the row, so starting over comes to an end.
      if (text !== undefined && this.holderOf(text, o, m) >= 0 && this.trade(o, m, text)) m = 1;
      else m += 1;
    }
  }

  /** The first member below `upTo` that holds `text` on row `o`, or −1. */
  private holderOf(text: string, o: number, upTo: number): number {
    for (let m = 0; m < upTo; m++) if (this.texts[m]?.[o] === text) return m;
    return -1;
  }

  /** Give member `m` of row `o` another card for its `text`; false when no row can take it. */
  private trade(o: number, m: number, text: string): boolean {
    const ten = o - (o % 10);
    for (let d = 1; d < 10; d++) {
      if (this.exchange(o, m, text, ten + ((o - ten + d) % 10))) return true;
    }
    for (let d = 1; d < this.rows; d++) {
      const ahead = o + d;
      if (ahead >= ten + 10 && this.exchange(o, m, text, ahead)) return true;
      const back = o - d;
      if (back < ten && this.exchange(o, m, text, back)) return true;
    }
    return false;
  }

  private exchange(o: number, m: number, text: string, j: number): boolean {
    if (j < 0 || j >= this.rows || this.holderOf(text, j, this.cards.length) >= 0) return false;
    const members = this.along(o, m, j);
    if (!members) return false;
    for (const n of members) {
      swap(this.cards[n], o, j);
      swap(this.texts[n], o, j);
    }
    return true;
  }

  /** The members that have to exchange with row `j` for `m` to; undefined when one of them may not. */
  private along(o: number, m: number, j: number): number[] | undefined {
    const members = [m];
    for (let at = m; ;) {
      const window = this.bounds[at] ?? 0;
      if (
        window !== 0 &&
        Math.floor((this.first + o) / window) !== Math.floor((this.first + j) / window)
      ) {
        return undefined;
      }
      const incoming = this.texts[at]?.[j];
      if (incoming === undefined) return members;
      const next = this.texts.findIndex((t, n) => t[o] === incoming && !members.includes(n));
      if (next < 0) return members;
      members.push(next);
      at = next;
    }
  }
}

function swap(column: unknown[] | undefined, a: number, b: number): void {
  if (column) [column[a], column[b]] = [column[b], column[a]];
}
