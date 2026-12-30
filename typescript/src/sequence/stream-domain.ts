/**
 * Which rows a streaming column is built over, and how they are numbered: all of them, the
 * rows a `parent=` value selects, a `<mix>` or `<switch>` case's, an `if=` branch's.
 *
 * One rule for every one of them: a group's rows are numbered 0, 1, 2 … in the order of the
 * file. A share inside the group is dealt from a deck read at those numbers, so it is exact on
 * every full window of the group's rows as they stand in the file. The in-memory engine has the
 * rows in hand and gets the same numbers by counting them; here they come from a `Tally`.
 */

import { categoryAt, deckForWholeRun, deckOf, deckShape, type Deck } from '../distribution/deck.js';
import { Tally, deckTally } from '../distribution/tally.js';
import { permuteKey } from '../prng/permute.js';

import type { JointDecks } from './distinct-shares.js';
import { parentColumn } from './drawn-values.js';
import type { RepeatDeal } from './repeat.js';
import { unsupported } from './stream-errors.js';
import { sequenceValueAt, type Sequence, type SequenceSpec } from './types.js';

/** The rows a column is built over. */
export interface Domain {
  /** Is row `i` one of them? Never counts, so a column that needs no number pays for none. */
  readonly has: (i: number) => boolean;
  /** Row `i`'s number among them, in file order; undefined when it is not one of them. */
  readonly popIndexAt: (i: number) => number | undefined;
  /** How many of the run's rows are in it. Reads the whole run where no deck answers it. */
  readonly size: () => number;
  /** Every row of the run is in it. */
  readonly full: boolean;
  /**
   * The column takes part in a uniq: its layouts are dealt whole-run (`deckForWholeRun`) over
   * `size()` rows. The one place a size is a layout input — see `wholeRun` on the in-memory
   * engine's context for why uniq keeps it.
   */
  readonly wholeRun: boolean;
  /**
   * The lengths of a `repeat=` column by the row's number here, when something wider than these
   * rows dealt them. See `lengths` on the in-memory engine's context.
   */
  readonly lengths?: RepeatDeal | undefined;
}

/** The whole run: every row is its own number. */
export function fullDomain(count: number, wholeRun = false): Domain {
  return { has: () => true, popIndexAt: (i) => i, size: () => count, full: true, wholeRun };
}

/** Rows split into parts, each part a domain of its own. */
export interface Partition {
  /** The part row `i` belongs to, −1 for none. */
  readonly partAt: (i: number) => number;
  readonly domain: (part: number) => Domain;
}

/** The parts of a domain by the card each of its rows is dealt. */
export function dealtPartition(
  deckAt: () => Deck,
  over: Domain,
  parts: number,
  partOf: (card: number) => number,
): Partition {
  let tally: Tally | undefined;
  const counted = (): Tally => (tally ??= deckTally(deckAt(), parts, partOf));
  const partAt = (i: number): number => {
    const p = over.popIndexAt(i);
    return p === undefined ? -1 : partOf(counted().card(p));
  };
  let sizes: readonly number[] | undefined;
  return {
    partAt,
    domain: (part) => ({
      has: (i) => partAt(i) === part,
      popIndexAt: (i) => {
        const p = over.popIndexAt(i);
        if (p === undefined || partOf(counted().card(p)) !== part) return undefined;
        return counted().before(p);
      },
      size: () => (sizes ??= counted().totals(over.size()))[part] ?? 0,
      full: false,
      wholeRun: over.wholeRun,
    }),
  };
}

/**
 * The parts of the run by a question about each row, for a group no single deck decides: a
 * condition on two columns, a subject that is a formula, a parent that is a number. Its rows are
 * counted from the first one.
 */
export function countedPartition(
  partAt: (i: number) => number,
  parts: number,
  count: number,
  wholeRun: boolean,
): Partition {
  // The same row is asked about once for the branch it takes and once for its number.
  let lastRow = -1;
  let lastPart = -1;
  const once = (i: number): number => {
    if (i !== lastRow) {
      lastPart = partAt(i);
      lastRow = i;
    }
    return lastPart;
  };
  const tally = new Tally({ lanes: parts, cardAt: once });
  let sizes: readonly number[] | undefined;
  return {
    partAt: once,
    domain: (part) => ({
      has: (i) => once(i) === part,
      popIndexAt: (i) => (once(i) === part ? tally.before(i) : undefined),
      size: () => (sizes ??= tally.totals(count))[part] ?? 0,
      full: false,
      wholeRun,
    }),
  };
}

/**
 * The deck a layout over `domain` is dealt from: in windows, whole-run inside a uniq, or together
 * with the other members of a `<distinct>`.
 */
export function deckOver(
  domain: Domain,
  weights: readonly number[],
  seed: string,
  streamId: string,
  joint?: JointDecks,
): () => Deck {
  if (!domain.wholeRun) {
    const deck = joint?.get(streamId) ?? deckOf(weights, permuteKey(seed, streamId));
    return () => deck;
  }
  // Weights that cannot be dealt are refused here, not at the first row. The deck itself waits:
  // how many rows it holds may be known only once every column above this one is settled.
  deckShape(weights);
  let deck: Deck | undefined;
  return () => (deck ??= deckForWholeRun(domain.size(), weights, seed, streamId));
}

/** A column dealt from a list, as its children, a `<switch>` on it and an `if=` about it see it. */
export interface ParentCapable {
  /** The list's values, in order. */
  readonly values: readonly string[];
  /**
   * Every row of the run prints exactly the value it was dealt — no `missing=`, `anomaly=`,
   * `mask=` or `case=`, no parent of its own — so a question about the printed cell is a
   * question about the list.
   */
  readonly plain: boolean;
  /** The column's rows by the value dealt: `partOf` puts a value into a part, −1 for none. */
  readonly split: (partOf: (value: string) => number, parts: number) => Partition;
  /** The rows dealt `value`, however many times the list writes it. */
  readonly rowsOf: (value: string) => Domain;
}

export function parentCapable(
  deckAt: () => Deck,
  over: Domain,
  values: readonly string[],
  plain: boolean,
): ParentCapable {
  const split = (partOf: (value: string) => number, parts: number): Partition => {
    const partOfCard = values.map(partOf);
    return dealtPartition(deckAt, over, parts, (card) => partOfCard[card] ?? -1);
  };
  const rows = new Map<string, Domain>();
  return {
    values,
    plain: plain && over.full,
    split,
    rowsOf: (value) => {
      let domain = rows.get(value);
      if (!domain) {
        domain = split((v) => (v === value ? 0 : -1), 1).domain(0);
        rows.set(value, domain);
      }
      return domain;
    },
  };
}

/** The rows a sequence applies to: every one, or the ones its `parent=` names. */
export function domainOf(
  spec: SequenceSpec,
  parents: ReadonlyMap<string, ParentCapable>,
  registry: Readonly<Record<string, Sequence>>,
  count: number,
  wholeRun = false,
): Domain {
  if (!spec.parent) return fullDomain(count, wholeRun);
  const dot = spec.parent.indexOf('.');
  const name = dot < 0 ? spec.parent : spec.parent.slice(0, dot);
  const value = dot < 0 ? undefined : spec.parent.slice(dot + 1);
  const dealt = value === undefined ? undefined : parents.get(name)?.rowsOf(value);
  if (dealt) return { ...dealt, wholeRun };
  if (registry[name] === undefined) {
    throw unsupported(`parent "${name}" (no column of that name is declared above)`, spec.name);
  }
  const applies = (i: number): boolean => {
    const seq = parentColumn(registry, name);
    const cell = seq ? sequenceValueAt(seq, i) : undefined;
    return value === undefined ? cell !== undefined : cell === value;
  };
  return countedPartition((i) => (applies(i) ? 0 : -1), 1, count, wholeRun).domain(0);
}

/**
 * Advertise a compound's fields as parents under their dotted names (`P.g`), so a
 * `<switch on="P.g">` or an `if="P.g == 'M'"` branch is counted by the field's deck. A compound
 * with `<distinct>` or `uniq="true"` rearranges its fields after the draw, so the deck no longer
 * says which row holds which value, and none of its fields is advertised: the finished column is
 * counted instead.
 */
export function advertiseFields(
  spec: SequenceSpec,
  fields: ReadonlyMap<string, ParentCapable>,
  parents: Map<string, ParentCapable>,
): void {
  if (spec.distinctGroups || spec.uniq === true) return;
  for (const [name, parent] of fields) parents.set(name, parent);
}

/** The value a deck gives the row numbered `r`. */
export function dealtValue(deck: Deck, values: readonly string[], r: number): string {
  return values[categoryAt(deck, r)] ?? '';
}
