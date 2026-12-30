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
 * row `o` repeats one text less and row `j` repeats nothing new. When the member finds no such row,
 * the other one that holds `v` looks for its own.
 *
 * A row without `v` is there to be found exactly when the block holds `v` no more times than it
 * has rows. Hence the whole rule about what a `<distinct>` can keep: **the shares of one text,
 * added up over the members, must not pass 100%.** Below that every share stays exact; above it
 * no arrangement exists, and the rows left over keep their repeat for the caller to deal with.
 *
 * ── A member on some of the rows ─────────────────────────────────────────────
 * Under `parent="G.M"`, or in a `<case>`, a deck is dealt over the rows of its own, numbered on
 * their own. It takes part with those: `Standing` says which rows of the run they are, and a card of
 * it changes places only with another row it stands on. A `<switch>` is one member with a deck for
 * every case.
 *
 * The rule holds there for the rows of each kind, the ones the same decks stand on. Where a text is
 * dealt to more of them than there are, no trade among them helps: a member that stands on other
 * rows too has to give that text away there, for one these rows have room for (`makeRoom`). It is
 * tried within a hundred rows before the whole block is asked, so a short file is even too.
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
 *
 * With a member on some of the rows there are no parts, and the block is never shorter than
 * `LONG_BLOCK`: how many rows of ten the member stands on is as even as the column that decides it,
 * and a wider block has room for the uneven tens. Only a pool built again on every row is worked
 * out ten or a hundred rows at a time, when it can never have more members than that.
 */

import { categoryAt, type Deck, type DeckShape } from './deck.js';

/** The longest block worked out as one. */
const BLOCK_LIMIT = 10_000;

/** The block when the windows never line up within the limit. */
const LONG_BLOCK = 1_000;

/** The parts a block may be cut into. */
const PARTS = [10, 100] as const;

/** Times a block is gone over for the rows that found no trade before. */
const PASSES = 3;

/** Rows asked to give a text away for the rest of their kind, and the exchanges tried for each. */
const ASKED = 40;
const ROOM_TRIES = 10;

/** The reach that stays in the ten and the hundred of a row: `rowNear` leaves them after it. */
const NEAR = 10 + 2 * 100;

/** Rows on end that find no trade for a text before the rest of their kind stop looking. */
const GIVE_UP = 10;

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

/** The rows of the run a deck is dealt over, when they are not all of them. */
export interface Standing {
  /** The number of a row among them; undefined for a row that is not one of them. */
  readonly placeOf: (idx: number) => number | undefined;
  /** The row of this number. */
  readonly rowOf: (place: number) => number;
  /** The window of the deck that decides which rows they are. */
  readonly window: number;
}

/** A deck of a member, the texts of its cards, and `crowdOf` the two. */
export interface JointDeck {
  readonly deck: Deck;
  readonly textOf: CardText;
  readonly crowd: number;
  /** Absent when it is dealt over every row. */
  readonly stands?: Standing | undefined;
  /** Its cards stay where they were dealt: another column counts them. */
  readonly still?: boolean;
}

/**
 * The decks of one group as decks that agree on every row, in the same order. A member is one deck,
 * or several that stand on different rows. `mostRows` is the most rows anybody can ever read.
 */
export function dealTogether(
  members: readonly (readonly JointDeck[])[],
  mostRows = Infinity,
): Deck[][] {
  const everywhere = members.flat().filter(({ stands }) => !stands);
  const standing = members.flat().flatMap(({ stands }) => stands ?? []);
  // Cards dealt to rows nobody reads need not be traded: a pool of three on every row.
  const rows =
    PARTS.find((part) => mostRows <= part) ??
    blockOf(
      everywhere.map(({ deck }) => deck.W),
      standing.map(({ window }) => window),
    );
  const cut = standing.length > 0 ? wholeBlocks(rows) : partOf(rows, everywhere);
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
  return members.map((decks, m) =>
    decks.map(({ deck, stands }, d) => {
      if (stands) {
        const dealt = (place: number): number => {
          for (const block of kept) {
            const card = block.cardAt(m, d, place);
            if (card !== undefined) return card;
          }
          // Read forward, the next place is in the next block.
          const next = kept[(oldest + KEPT - 1) % KEPT];
          const card = next && blockAt(next.end).cardAt(m, d, place);
          return card ?? blockAt(stands.rowOf(place)).cardAt(m, d, place) ?? 0;
        };
        return { ...deck, dealt };
      }
      // A block of several windows is the member's window now; a longer window stays its own.
      const times = rows % deck.W === 0 ? rows / deck.W : 1;
      return {
        ...deck,
        W: deck.W * times,
        q: times === 1 ? deck.q : deck.q.map((cards) => cards * times),
        dealt: (idx: number): number => blockAt(idx).cardOn(m, idx),
      };
    }),
  );
}

/** The rows from `first` up to `end` that are worked out as one. */
interface Rows {
  readonly first: number;
  readonly end: number;
}

const wholeBlocks =
  (rows: number) =>
  (idx: number): Rows => {
    const first = Math.floor(idx / rows) * rows;
    return { first, end: first + rows };
  };

/** Which rows are worked out together with a row: a part of its block, or all of the block. */
function partOf(rows: number, decks: readonly JointDeck[]): (idx: number) => Rows {
  const windows = decks.map(({ deck }) => deck.W);
  // Is no text on more of `n` rows in a row than there are? They touch one ten of a window more
  // where its tens do not start with the block's.
  const settles = (n: number): boolean =>
    decks.reduce((sum, { deck: { W }, crowd }) => {
      const tens = Math.ceil(n / 10) + (W % 10 === 0 || W === rows ? 0 : 1);
      return sum + crowd * tens;
    }, 0) <= n;
  const part = PARTS.find(
    (n) => 2 * n <= rows && settles(n) && (rows % n === 0 || settles(n + (rows % n))),
  );
  const block = wholeBlocks(rows);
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

/**
 * The rows after which every window ends at once, or `LONG_BLOCK` when that is too far. `deciding`
 * are the windows that say where the members on some of the rows stand.
 */
function blockOf(windows: readonly number[], deciding: readonly number[]): number {
  let rows = 1;
  for (const w of windows) {
    rows = lcm(rows, w);
    if (rows > BLOCK_LIMIT) return LONG_BLOCK;
  }
  if (deciding.length === 0) return rows;
  for (const w of deciding) {
    const both = lcm(rows, w);
    if (both <= BLOCK_LIMIT) rows = both;
  }
  return rows * Math.ceil(LONG_BLOCK / rows);
}

const lcm = (x: number, y: number): number => (x / gcd(x, y)) * y;

function gcd(x: number, y: number): number {
  let p = x;
  let r = y;
  while (r !== 0) [p, r] = [r, p % r];
  return p;
}

/** What one member was dealt on the rows of a block. */
interface Dealt {
  /** The deck each row was dealt from; −1 where the member does not stand. */
  readonly from: readonly number[];
  readonly cards: number[];
  readonly texts: (string | undefined)[];
  /** The rows of each deck in the block, in order, and the place of the first of them. */
  readonly rowsOf: readonly { readonly place: number; readonly at: readonly number[] }[];
}

/** The rows worked out as one: the cards every member was dealt there, and their exchange. */
class Block implements Rows {
  private readonly rows: number;
  /** The reach that asks every row of the block. */
  private readonly farthest: number;
  private readonly dealt: readonly Dealt[];
  /** The window a member's card may not leave; 0 when the block is made of whole windows. */
  private readonly bounds: readonly number[];
  /** The kind of each row: which members stand on it, and with which of their decks. */
  private readonly kindOf: readonly string[];
  /** How many rows there are of each kind, and how often they hold each text. */
  private readonly kinds = new Map<string, { rows: number; readonly held: Map<string, number> }>();
  /** The texts of each member in the block. */
  private readonly printed: readonly (readonly string[])[];
  /** Searches that came to nothing since the last one that did not, by what was looked for. */
  private readonly failed = new Map<string, number>();

  constructor(
    private readonly members: readonly (readonly JointDeck[])[],
    readonly first: number,
    readonly end: number,
    block: number,
  ) {
    this.rows = end - first;
    this.farthest = NEAR + 2 * this.rows;
    this.dealt = members.map((decks) => this.dealtTo(decks));
    this.bounds = members.map(([one]) =>
      !one || one.stands || block % one.deck.W === 0 ? 0 : one.deck.W,
    );
    this.kindOf = Array.from({ length: this.rows }, (_, o) =>
      this.dealt.map(({ from }) => from[o]).join(),
    );
    this.kindOf.forEach((name, o) => {
      const kind = this.kinds.get(name) ?? { rows: 0, held: new Map<string, number>() };
      this.kinds.set(name, kind);
      kind.rows += 1;
      for (const { texts } of this.dealt) count(kind.held, texts[o], 1);
    });
    this.printed = this.dealt.map(({ texts }) => [
      ...new Set(texts.flatMap((text) => (text === undefined ? [] : [text]))),
    ]);
    this.settle();
  }

  private dealtTo(decks: readonly JointDeck[]): Dealt {
    const from: number[] = [];
    const cards: number[] = [];
    const texts: (string | undefined)[] = [];
    const rowsOf = decks.map(() => ({ place: 0, at: [] as number[] }));
    for (let o = 0; o < this.rows; o++) {
      const idx = this.first + o;
      let d = -1;
      let place: number | undefined;
      while (place === undefined && ++d < decks.length) {
        const stands = decks[d]?.stands;
        place = stands ? stands.placeOf(idx) : idx;
      }
      const one = decks[d];
      const held = rowsOf[d];
      if (!one || !held || place === undefined) {
        from.push(-1);
        cards.push(0);
        texts.push(undefined);
        continue;
      }
      if (held.at.length === 0) held.place = place;
      held.at.push(o);
      const card = categoryAt(one.deck, place);
      from.push(d);
      cards.push(card);
      texts.push(one.textOf(card));
    }
    return { from, cards, texts, rowsOf };
  }

  /** The card of a member that stands on every row. */
  cardOn(m: number, idx: number): number {
    return this.dealt[m]?.cards[idx - this.first] ?? 0;
  }

  /** The card a deck of a member gives this place; undefined when the place is in another block. */
  cardAt(m: number, d: number, place: number): number | undefined {
    const held = this.dealt[m]?.rowsOf[d];
    const o = held?.at[place - held.place];
    return o === undefined ? undefined : this.dealt[m]?.cards[o];
  }

  /** Trade until no row repeats a text, or nothing more can be traded. */
  private settle(): void {
    let rows = Array.from({ length: this.rows }, (_, o) => o);
    // The trades of the others may have made room for a row that found none.
    for (let pass = 0; pass < PASSES && rows.length > 0; pass++) {
      this.failed.clear();
      rows = rows.filter((o) => !this.settleRow(o));
    }
  }

  /** Trade until row `o` repeats nothing; false when a repeat is left. */
  private settleRow(o: number): boolean {
    let settled = true;
    let m = 1;
    while (m < this.dealt.length) {
      const text = this.dealt[m]?.texts[o];
      const other = text === undefined ? -1 : this.holderOf(text, o, m);
      if (text === undefined || other < 0) {
        m += 1;
      } else if (
        // What the hundred rows around can settle stays there.
        this.settlePair(o, m, other, text, NEAR) ||
        this.settlePair(o, m, other, text, this.farthest)
      ) {
        // Each trade takes one repeat off the row, so starting over comes to an end.
        m = 1;
        settled = true;
      } else {
        m += 1;
        settled = false;
      }
    }
    return settled;
  }

  /** Take the text off one of the two members, asking the rows within `reach`. */
  private settlePair(o: number, m: number, other: number, text: string, reach: number): boolean {
    if (this.trade(o, m, text, reach) || this.trade(o, other, text, reach)) return true;
    if (!this.search('room', o, 0, text, reach, () => this.makeRoom(o, text, reach))) return false;
    // It may have been this row that gave it away.
    if (this.dealt[m]?.texts[o] !== text || this.dealt[other]?.texts[o] !== text) return true;
    this.failed.delete(this.keyOf('row', o, m, text, reach));
    this.failed.delete(this.keyOf('row', o, other, text, reach));
    return this.trade(o, m, text, reach) || this.trade(o, other, text, reach);
  }

  /** The first member below `upTo` that holds `text` on row `o`, or −1. */
  private holderOf(text: string, o: number, upTo: number): number {
    for (let m = 0; m < upTo; m++) if (this.dealt[m]?.texts[o] === text) return m;
    return -1;
  }

  /**
   * Give member `m` of row `o` another card for its `text`; false when no row can take it. Member
   * `keep` holds on to its own card.
   */
  private trade(o: number, m: number, text: string, reach: number, keep = -1): boolean {
    return this.search(keep < 0 ? 'row' : 'clear', o, m, text, reach, () => {
      for (let k = 1; k < reach; k++) {
        if (this.exchange(o, m, text, this.rowNear(o, k), keep)) return true;
      }
      return false;
    });
  }

  private keyOf(what: string, o: number, m: number, text: string, reach: number): string {
    return [what, reach, m, this.kindOf[o], text].join(' ');
  }

  /** Look for something, unless the last rows of this kind looked in vain. */
  private search(
    what: string,
    o: number,
    m: number,
    text: string,
    reach: number,
    look: () => boolean,
  ): boolean {
    const key = this.keyOf(what, o, m, text, reach);
    const failed = this.failed.get(key) ?? 0;
    if (failed >= GIVE_UP) return false;
    const found = look();
    this.failed.set(key, found ? 0 : failed + 1);
    return found;
  }

  /**
   * Take `text` off one of the rows of this kind, all of which hold it: a member that stands on
   * others too gives it away there, for a text these rows have room for.
   */
  private makeRoom(o: number, text: string, reach: number): boolean {
    const giving = this.dealt.map((_, m) => this.canGiveAway(o, m, text));
    if (!giving.includes(true)) return false;
    // First where nothing is in the way of the card coming in.
    for (const clearing of [false, true]) {
      let tries = ASKED;
      for (let k = 0; k < reach && tries > 0; k++) {
        const at = this.rowNear(o, k);
        if (at < 0 || this.kindOf[at] !== this.kindOf[o]) continue;
        const m = this.holderOf(text, at, this.dealt.length);
        if (giving[m] !== true) continue;
        if (this.giveAway(at, m, text, clearing, reach)) return true;
        tries -= 1;
      }
    }
    return false;
  }

  /** Does the member stand on other rows, which lack the text, and has it one these rows lack? */
  private canGiveAway(o: number, m: number, text: string): boolean {
    if (this.members[m]?.[0]?.stands) return false;
    const elsewhere = [...this.kinds].some(
      ([name, { rows, held }]) => name !== this.kindOf[o] && (held.get(text) ?? 0) < rows,
    );
    return elsewhere && (this.printed[m] ?? []).some((one) => one !== text && !this.isFull(o, one));
  }

  /** Exchange the text for one from a row of another kind; `clearing` for one this row holds too. */
  private giveAway(o: number, m: number, text: string, clearing: boolean, reach: number): boolean {
    const texts = this.dealt[m]?.texts;
    let tries = ROOM_TRIES;
    for (let k = 1; k < reach && tries > 0; k++) {
      const j = this.rowNear(o, k);
      if (j < 0 || this.kindOf[j] === this.kindOf[o] || !this.mayTrade(m, o, j)) continue;
      if (texts?.[j] === text || this.isFull(o, texts?.[j]) || this.isFull(j, text)) continue;
      const incoming = texts?.[j] ?? '';
      const inTheWay = this.holderOf(incoming, o, this.dealt.length);
      if (inTheWay >= 0 !== clearing) continue;
      tries -= 1;
      const holder = this.holderOf(text, j, this.dealt.length);
      if (holder >= 0 && !this.trade(j, holder, text, reach)) continue;
      if (inTheWay >= 0 && !this.trade(o, inTheWay, incoming, reach, m)) continue;
      if (this.exchange(o, m, text, j)) return true;
    }
    return false;
  }

  /** Do all the rows of this kind hold the text? */
  private isFull(o: number, text: string | undefined): boolean {
    const kind = this.kinds.get(this.kindOf[o] ?? '');
    return text !== undefined && kind !== undefined && (kind.held.get(text) ?? 0) >= kind.rows;
  }

  /**
   * The `k`-th row to ask, row `o` itself being the first: those of the same ten, of the same
   * hundred, then the rest, the nearest first; −1 for none.
   */
  private rowNear(o: number, k: number): number {
    const ten = o - (o % 10);
    if (k < 10) {
      const j = ten + ((o - ten + k) % 10);
      return j < this.rows ? j : -1;
    }
    const near = k < NEAR;
    const d = Math.floor((near ? k - 10 : k - NEAR) / 2) + 1;
    const j = k % 2 === 0 ? o + d : o - d;
    if (j < 0 || j >= this.rows || (j >= ten && j < ten + 10)) return -1;
    return (Math.floor(j / 100) === Math.floor(o / 100)) === near ? j : -1;
  }

  /** Exchange the cards of member `m`, and of those that have to go along, with row `j`. */
  private exchange(o: number, m: number, text: string, j: number, keep = -1): boolean {
    if (j < 0 || this.holderOf(text, j, this.dealt.length) >= 0) return false;
    const members = this.along(o, m, j);
    if (!members || members.includes(keep)) return false;
    for (const n of members) {
      this.recount(n, o, j);
      swap(this.dealt[n]?.cards, o, j);
      swap(this.dealt[n]?.texts, o, j);
    }
    return true;
  }

  /** Member `n` is about to exchange its cards on these two rows. */
  private recount(n: number, o: number, j: number): void {
    const [here, there] = [
      this.kinds.get(this.kindOf[o] ?? ''),
      this.kinds.get(this.kindOf[j] ?? ''),
    ];
    if (!here || !there || here === there) return;
    const texts = this.dealt[n]?.texts;
    count(here.held, texts?.[o], -1);
    count(there.held, texts?.[o], 1);
    count(there.held, texts?.[j], -1);
    count(here.held, texts?.[j], 1);
  }

  /** The members that have to exchange with row `j` for `m` to; undefined when one of them may not. */
  private along(o: number, m: number, j: number): number[] | undefined {
    const members = [m];
    for (let at = m; ;) {
      if (!this.mayTrade(at, o, j)) return undefined;
      const incoming = this.dealt[at]?.texts[j];
      if (incoming === undefined) return members;
      const next = this.dealt.findIndex(
        ({ texts }, n) => texts[o] === incoming && !members.includes(n),
      );
      if (next < 0) return members;
      members.push(next);
      at = next;
    }
  }

  /** May a member's cards on these two rows change places? */
  private mayTrade(m: number, o: number, j: number): boolean {
    const from = this.dealt[m]?.from;
    const d = from?.[o] ?? -1;
    if (d < 0 || from?.[j] !== d || this.members[m]?.[d]?.still === true) return false;
    const window = this.bounds[m] ?? 0;
    return (
      window === 0 ||
      Math.floor((this.first + o) / window) === Math.floor((this.first + j) / window)
    );
  }
}

function count(held: Map<string, number>, text: string | undefined, by: number): void {
  if (text !== undefined) held.set(text, (held.get(text) ?? 0) + by);
}

function swap(column: unknown[] | undefined, a: number, b: number): void {
  if (column) [column[a], column[b]] = [column[b], column[a]];
}
