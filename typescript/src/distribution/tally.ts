/**
 * Counting rows in the order of the file, without holding the file.
 *
 * ── What it is for ───────────────────────────────────────────────────────────
 * A share inside a group — `parent="City.Moscow"`, a `<mix>` or `<switch>` case, an
 * `if=` branch — is dealt from a deck of its own, and a deck is exact on every full
 * window of the rows it is dealt over. Which rows those are is decided by how the
 * group's rows are NUMBERED. Numbered 0, 1, 2 … as they stand in the file, the first
 * hundred Moscow rows are the first hundred cards, so 33/33/34 is 33/33/34 on every
 * hundred of them. Numbered by anything else — a row's place in its parent's deck,
 * say — each hundred of the FILE is a mix of cards from several windows, and
 * 33/33/34 comes out as 29/39/32.
 *
 * So the number a row needs is a count: how many rows above it are in the same
 * group. The deck helps — a full window holds each value exactly `q_v` times, so only
 * the row's own window has to be walked. A group decided by something that is not a
 * deck (a formula, a condition on two columns) has no window, and is counted from the
 * first row.
 *
 * ── What it costs ────────────────────────────────────────────────────────────
 * Read forward, each row is worked out once and remembered for a stretch of 4,096
 * rows; a few stretches are kept, so a reader that looks ahead and comes back finds
 * its place. Of a longer window only one running total per stretch and lane is kept,
 * and a jump lands on the nearest one. A row's number never depends on the rows below
 * it, so a longer run numbers the same rows the same way.
 */

import { categoryAt, type Deck } from './deck.js';

/** Rows worked out and remembered together. */
const STRETCH = 4096;
/** Stretches kept at once. */
const KEPT = 4;

/** What a tally counts. */
export interface TallySource {
  /** How many separate counts are kept. */
  readonly lanes: number;
  /** What row `idx` holds: a card, or −1 when the row counts nowhere. */
  readonly cardAt: (idx: number) => number;
  /** The lane a card counts in, −1 for none. A card is its own lane when this is absent. */
  readonly laneOf?: ((card: number) => number) | undefined;
  /** How much a card adds to its lane; 1 when absent. */
  readonly stepOf?: ((card: number) => number) | undefined;
  /** Rows per window, and what one full window adds to each lane. Absent: no window. */
  readonly window?: { readonly rows: number; readonly adds: readonly number[] } | undefined;
}

/** A run of consecutive rows, worked out from its first row on. */
interface Stretch {
  readonly no: number;
  /** The absolute index of its first row. */
  readonly start: number;
  /** The first row it does not hold. */
  readonly end: number;
  readonly cards: Int32Array;
  /** What each row's lane held before the row. */
  readonly before: Float64Array;
  /** What every lane holds before the first row not worked out yet. */
  readonly running: number[];
  /** How many of its rows are worked out. */
  filled: number;
}

/** The lane totals at the start of each stretch of one window, as far as it was walked. */
interface Ledger {
  readonly window: number;
  readonly starts: number[][];
}

export class Tally {
  private readonly rows: number;
  private readonly perWindow: number;
  private readonly kept = new Array<Stretch | undefined>(KEPT);
  private readonly ledgers = new Array<Ledger | undefined>(2);

  constructor(private readonly source: TallySource) {
    this.rows = source.window?.rows ?? Infinity;
    this.perWindow = source.window ? Math.ceil(this.rows / STRETCH) : 0;
  }

  /** What row `idx` holds. Never walks: a row far from the last one is worked out alone. */
  card(idx: number): number {
    const held = this.held(idx);
    if (held) {
      const o = idx - held.start;
      if (o < held.filled) return held.cards[o] ?? -1;
      if (o === held.filled) {
        this.fill(held, o);
        return held.cards[o] ?? -1;
      }
    }
    return this.source.cardAt(idx);
  }

  /** What row `idx`'s lane holds before it, or undefined when the row counts nowhere. */
  before(idx: number): number | undefined {
    if (idx === 0) return this.laneOf(this.card(0)) < 0 ? undefined : 0;
    const at = this.reach(idx);
    const o = idx - at.start;
    return this.laneOf(at.cards[o] ?? -1) < 0 ? undefined : at.before[o];
  }

  /** What each lane holds before row `idx` — over the rows `[0, idx)`. */
  totals(idx: number): number[] {
    if (idx <= 0) return new Array<number>(this.source.lanes).fill(0);
    const at = this.reach(idx - 1);
    if (at.filled === idx - at.start) return [...at.running];
    // Rows past the last one asked for are already counted in; take them back off.
    const out = [...at.running];
    for (let o = idx - at.start; o < at.filled; o++) this.add(out, at.cards[o] ?? -1, -1);
    return out;
  }

  /**
   * The row for which `before` answers `held` in this lane. For a source with a window whose cards
   * add 1 each.
   */
  rowOf(lane: number, held: number): number {
    const window = Math.floor(held / (this.source.window?.adds[lane] ?? 1));
    let low = window * this.rows;
    let high = low + this.rows - 1;
    while (low < high) {
      const mid = low + Math.floor((high - low) / 2);
      if ((this.totals(mid + 1)[lane] ?? 0) > held) high = mid;
      else low = mid + 1;
    }
    return low;
  }

  private laneOf(card: number): number {
    if (card < 0) return -1;
    return this.source.laneOf ? this.source.laneOf(card) : card;
  }

  private add(totals: number[], card: number, times: number): void {
    const lane = this.laneOf(card);
    if (lane < 0) return;
    const step = this.source.stepOf ? this.source.stepOf(card) : 1;
    totals[lane] = (totals[lane] ?? 0) + times * step;
  }

  private stretchNo(idx: number): { no: number; window: number; at: number } {
    if (this.perWindow === 0) {
      const at = Math.floor(idx / STRETCH);
      return { no: at, window: 0, at };
    }
    const window = Math.floor(idx / this.rows);
    const at = Math.floor((idx - window * this.rows) / STRETCH);
    return { no: window * this.perWindow + at, window, at };
  }

  /** The stretch holding `idx`, if it is one of the kept ones. */
  private held(idx: number): Stretch | undefined {
    for (const s of this.kept) if (s && idx >= s.start && idx < s.end) return s;
    return undefined;
  }

  /** The stretch holding `idx`, worked out at least that far. */
  private reach(idx: number): Stretch {
    const at = this.held(idx) ?? this.open(idx);
    this.fill(at, idx - at.start);
    return at;
  }

  private open(idx: number): Stretch {
    const { no, window, at } = this.stretchNo(idx);
    const base = this.perWindow === 0 ? 0 : window * this.rows;
    const start = base + at * STRETCH;
    const running = [...this.startOf(window, at)];
    const adds = this.source.window?.adds;
    if (adds) {
      running.forEach((held, lane) => {
        running[lane] = held + window * (adds[lane] ?? 0);
      });
    }
    const slot = no % KEPT;
    const old = this.kept[slot];
    const size = Math.min(STRETCH, this.rows);
    const stretch: Stretch = {
      no,
      start,
      end: Math.min(start + STRETCH, base + this.rows),
      cards: old?.cards ?? new Int32Array(size),
      before: old?.before ?? new Float64Array(size),
      running,
      filled: 0,
    };
    this.kept[slot] = stretch;
    return stretch;
  }

  /** The lane totals at the start of stretch `at` of a window, within that window. */
  private startOf(window: number, at: number): readonly number[] {
    const zeros = (): number[] => new Array<number>(this.source.lanes).fill(0);
    if (at === 0) return zeros();
    let ledger = this.ledgers[window % 2];
    if (ledger?.window !== window) {
      ledger = { window, starts: [zeros()] };
      this.ledgers[window % 2] = ledger;
    }
    const base = this.perWindow === 0 ? 0 : window * this.rows;
    while (ledger.starts.length <= at) {
      const last = ledger.starts.length - 1;
      const totals = [...(ledger.starts[last] ?? zeros())];
      const from = base + last * STRETCH;
      for (let i = from; i < from + STRETCH; i++) this.add(totals, this.card(i), 1);
      ledger.starts.push(totals);
    }
    return ledger.starts[at] ?? zeros();
  }

  private fill(s: Stretch, to: number): void {
    for (let o = s.filled; o <= to; o++) {
      const card = this.source.cardAt(s.start + o);
      s.cards[o] = card;
      const lane = this.laneOf(card);
      if (lane >= 0) {
        const held = s.running[lane] ?? 0;
        s.before[o] = held;
        s.running[lane] = held + (this.source.stepOf ? this.source.stepOf(card) : 1);
      }
      s.filled = o + 1;
    }
  }
}

/** The rows of a deck, counted by the lane each card belongs to. */
export function deckTally(
  deck: Deck,
  lanes: number,
  laneOf: (card: number) => number,
  stepOf?: (card: number) => number,
): Tally {
  const adds = new Array<number>(lanes).fill(0);
  deck.q.forEach((q, card) => {
    const lane = q === 0 ? -1 : laneOf(card);
    if (lane >= 0) adds[lane] = (adds[lane] ?? 0) + q * (stepOf ? stepOf(card) : 1);
  });
  return new Tally({
    lanes,
    cardAt: (idx) => categoryAt(deck, idx),
    laneOf,
    stepOf,
    window: { rows: deck.W, adds },
  });
}
