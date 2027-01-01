/**
 * `missing=`, `anomaly=` and the formatting for the streaming engines: a column finished a row at a
 * time, with its `anomaly_flag=` and its dates beside it.
 *
 * The decks are the ones the in-memory engine deals from (`modifiers.ts`). What a row needs beside
 * them is a number: its own in the group of rows the column has, or, under `missing_when=`, how many
 * of the rows above it the condition picked. That one is counted from the first row, as the rows of
 * an `if=` branch are, unless a deck answers it.
 */

import { missingEligibility } from '../generators/missing.js';
import { Tally } from '../distribution/tally.js';

import { readsOwnValue } from './bound-columns.js';
import type { SequenceBuildOptions } from './build.js';
import { ifBranchValues } from './if-branch-key.js';
import { NO_DATE } from './instants.js';
import {
  afterSpike,
  fateDecks,
  finishList,
  type FinishedList,
  isOutlier,
  listFates,
  type Modifiers,
  modifiersOf,
  NO_MODIFIERS,
  printed,
  type RawList,
} from './modifiers.js';
import { joinParts, repeatDeal, type RepeatSpec } from './repeat.js';
import type { Domain, ParentCapable } from './stream-domain.js';
import { lazy } from './stream-lazy.js';
import {
  type CellInstant,
  type Fate,
  type GenSpec,
  type Sequence,
  sequenceValueAt,
} from './types.js';

/** A column as it is drawn: single values, or the lists of a column with `repeat=`. */
export interface RawColumn {
  readonly sequence?: Sequence | undefined;
  readonly listAt?: ((i: number) => RawList | undefined) | undefined;
  readonly parentCapable?: ParentCapable | undefined;
}

/** A column as it is printed. */
export interface FinishedColumn {
  readonly sequence: Sequence;
  readonly flag?: { readonly name: string; readonly sequence: Sequence } | undefined;
  /** Which rows `missing_when=` picked, where it asks about the value: `Fate.eligible`. */
  readonly eligible?: ((i: number) => boolean | undefined) | undefined;
}

/** Where a column stands: its stream, its rows, and the columns beside it. */
export interface ColumnPlace {
  readonly streamId: string;
  readonly seed: string;
  readonly domain: Domain;
  readonly options: SequenceBuildOptions;
}

/** The column `raw` with everything its generator does to a value once it is drawn. */
export function finishColumn(
  gen: GenSpec,
  spec: RepeatSpec | undefined,
  raw: RawColumn,
  place: ColumnPlace,
): FinishedColumn {
  const modifiers = modifiersOf(gen);
  if (spec) return finishedLists(gen, spec, modifiers, raw, place);
  const sequence = raw.sequence ?? lazy(place.streamId, () => undefined);
  if (!modifiers) return { sequence };
  const { anomaly, missing, format } = modifiers;
  if (!anomaly && !missing && format) {
    const spelled = lazy(place.streamId, (i) => {
      const text = sequenceValueAt(sequence, i);
      return text === undefined ? undefined : format(text);
    });
    return { sequence: { ...sequence, ...spelled } };
  }
  return finishedValues(gen, modifiers, sequence, place);
}

/** One value and what it was dealt. */
interface Dealt {
  readonly raw: string;
  readonly fate: Fate;
}

function finishedValues(
  gen: GenSpec,
  modifiers: Modifiers,
  raw: Sequence,
  place: ColumnPlace,
): FinishedColumn {
  const { streamId, seed, domain } = place;
  const { anomaly, missing } = modifiers;
  const decks = fateDecks(modifiers, () => ({ seed, streamId }));
  const numberOf = (i: number): number => domain.popIndexAt(i) ?? 0;
  // A condition on the value asks for it before the cell does.
  const rawAt = lastRow((i: number) => sequenceValueAt(raw, i));
  const isSpiked = (i: number): boolean => anomaly !== undefined && decks.spiked(numberOf(i));
  const picks =
    missing?.when === undefined
      ? undefined
      : pickedRows(missing.when, place, (i) => {
          const text = rawAt(i);
          return text === undefined ? undefined : afterSpike(text, modifiers, isSpiked(i));
        });
  const dealtAt = lastRow((i): Dealt | undefined => {
    const text = rawAt(i);
    if (text === undefined) return undefined; // an inactive row stays inactive
    const number = picks ? picks.numberOf(i) : missing && numberOf(i);
    return {
      raw: text,
      fate: { spiked: isSpiked(i), blank: number !== undefined && decks.blank(number) },
    };
  });
  const read = (streamName: string, of: (dealt: Dealt) => string): Sequence =>
    lazy(streamName, (i) => {
      const dealt = dealtAt(i);
      return dealt && of(dealt);
    });
  const cells = read(streamId, (dealt) => printed(dealt.raw, modifiers, dealt.fate));
  const { instantAt: dateOf } = raw;
  const instantAt = (i: number): CellInstant => {
    const date = dateOf?.(i);
    return date !== undefined && dealtAt(i)?.fate.blank === true ? NO_DATE : date;
  };
  const name = anomaly && flagNameOf(gen);
  return {
    sequence: { ...raw, ...cells, ...(dateOf ? { instantAt } : {}) },
    flag: name
      ? {
          name,
          sequence: read(name, (dealt) => String(isOutlier(dealt.raw, modifiers, dealt.fate))),
        }
      : undefined,
    eligible: readsOwnValue(missing?.when) ? (i) => picks?.numberOf(i) !== undefined : undefined,
  };
}

/** The rows `missing_when=` picks, numbered in the order of the file; undefined for the others. */
function pickedRows(
  when: string,
  { domain, options }: ColumnPlace,
  valueAt: (i: number) => string | undefined,
): { readonly numberOf: (i: number) => number | undefined } {
  const has = (name: string): boolean => options.hasColumn?.(name) === true;
  const plainValues = (name: string): readonly string[] | undefined => {
    const subject = options.dealt?.(name);
    return subject?.plain === true ? subject.values : undefined;
  };
  // A condition on one dealt list is answered by its deck, and nothing is counted.
  const taken = domain.full ? ifBranchValues([{ cond: when }], 0, plainValues, has) : undefined;
  const subject = taken && options.dealt?.(taken.on);
  if (taken && subject) {
    const rows = subject.split((value) => (taken.values.has(value) ? 0 : -1), 1).domain(0);
    return { numberOf: rows.popIndexAt };
  }
  const test = missingEligibility(
    when,
    has,
    (name, row) => options.valueAt?.(name, row) ?? '',
    options.itemsOf,
  );
  const own = readsOwnValue(when);
  const picked = (i: number): boolean => {
    if (!domain.has(i)) return false;
    const value = own ? valueAt(i) : '';
    return value !== undefined && test?.(i, value) === true;
  };
  // Asked about every row, picked or not: the count keeps up with the reading, and a row is tested
  // once.
  const tally = new Tally({ lanes: 1, cardAt: (i) => (picked(i) ? 0 : -1) });
  return { numberOf: (i) => tally.before(i) };
}

/** The lists of a column, whose elements are numbered by the slots its lengths deal gave the rows. */
function finishedLists(
  gen: GenSpec,
  spec: RepeatSpec,
  modifiers: Modifiers | undefined,
  { listAt }: RawColumn,
  { streamId, seed, domain }: ColumnPlace,
): FinishedColumn {
  const decks = fateDecks(modifiers ?? NO_MODIFIERS, () => ({ seed, streamId }));
  const numbered = modifiers?.anomaly !== undefined || modifiers?.missing !== undefined;
  const lengths = domain.lengths ?? repeatDeal(spec, seed, streamId);
  const finishedAt = lastRow((i): FinishedList | undefined => {
    const list = listAt?.(i);
    if (!list) return undefined;
    const start = numbered ? lengths.at(domain.popIndexAt(i) ?? 0).start : 0;
    return finishList(gen, spec, modifiers, list, listFates(decks, start));
  });
  const sequence = lazy(streamId, (i) => {
    const list = finishedAt(i);
    return list && joinParts(list.texts, spec);
  });
  const name = modifiers?.anomaly && flagNameOf(gen);
  if (!name) return { sequence };
  // A parallel list of true/false, never a running total, so it joins with the separator alone.
  const flag = lazy(name, (i) => finishedAt(i)?.outliers.join(spec.separator));
  return { sequence, flag: { name, sequence: flag } };
}

const flagNameOf = ({ attrs }: GenSpec): string => (attrs['anomaly_flag'] ?? '').trim();

/** `of`, answering a repeat question about the last row from memory: the value, its flag, its date. */
function lastRow<T>(of: (i: number) => T): (i: number) => T {
  let last: { readonly row: number; readonly answer: T } | undefined;
  return (i) => {
    if (last?.row !== i) last = { row: i, answer: of(i) };
    return last.answer;
  };
}
