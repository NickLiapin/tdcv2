/**
 * What happens to a value after it is drawn: `anomaly=` spikes it, `missing=` blanks it, `mask=` and
 * `case=` spell it.
 *
 * The two shares are exact, as every share of the language is. Which values are spiked and which are
 * blanked is dealt from decks (`#anom` and `#miss` of the column's stream), read at the number of the
 * value in its column: the row's number in its group, or the element's among the elements of a list
 * column. `missing_when=` picks the values that may go missing, and those are numbered on their own,
 * in the order of the file, so the share is a share of them.
 *
 * One file for every engine. The in-memory one finishes a column it holds (`finishValues`), the
 * streaming ones a row at a time (`stream-modifiers.ts`), and both ask the same decks.
 */

import { categoryAt, decimalWeights, deckOf } from '../distribution/deck.js';
import { genFormatter } from '../format/transforms.js';
import { type AnomalySpec, parseAnomaly, spikeOf } from '../generators/anomaly.js';
import { missingEligibility, type MissingSpec, parseMissing } from '../generators/missing.js';
import { permuteKey } from '../prng/permute.js';

import { readsOwnValue } from './bound-columns.js';
import type { SequenceBuildContext } from './context.js';
import { NO_DATE } from './instants.js';
import { absoluteRow } from './per-row.js';
import { freshElement } from './repeat-distinct.js';
import type { RepeatSpec } from './repeat.js';
import type { CellInstant, Fate, GenSpec } from './types.js';

/** The attributes of a generator that act on the value it drew. */
export interface Modifiers {
  readonly anomaly: AnomalySpec | undefined;
  readonly missing: MissingSpec | undefined;
  readonly format: ((text: string) => string) | undefined;
}

/** What a generator without any of them does: nothing. */
export const NO_MODIFIERS: Modifiers = {
  anomaly: undefined,
  missing: undefined,
  format: undefined,
};

/** The modifiers of a generator; undefined when it prints what it drew. */
export function modifiersOf({ attrs }: GenSpec): Modifiers | undefined {
  const anomaly = parseAnomaly(attrs);
  const share = parseMissing(attrs);
  const missing = share && share.p > 0 ? share : undefined;
  const format = genFormatter(attrs['mask'], attrs['case']);
  return anomaly || missing || format ? { anomaly, missing, format } : undefined;
}

/** Does this generator deal a spike or a blank to its values, so that a redraw has one to keep? */
export function dealsFates(gen: GenSpec): boolean {
  const { anomaly, missing } = modifiersOf(gen) ?? NO_MODIFIERS;
  return missing !== undefined || (anomaly !== undefined && anomaly.p > 0);
}

/** The stream a column's decks are keyed by. */
export interface ColumnKey {
  readonly seed: string;
  readonly streamId: string;
}

/** Which values of a column are spiked and which are blanked, by their numbers. */
export interface FateDecks {
  readonly spiked: (n: number) => boolean;
  readonly blank: (n: number) => boolean;
}

/** `keyOf` is asked only when there is a share to deal: a build without a key pays a draw for one. */
export function fateDecks({ anomaly, missing }: Modifiers, keyOf: () => ColumnKey): FateDecks {
  const deal = (p: number, purpose: string): ((n: number) => boolean) => {
    if (p <= 0 || p >= 1) return () => p >= 1;
    const { seed, streamId } = keyOf();
    const deck = deckOf(decimalWeights([p, 1 - p]), permuteKey(seed, `${streamId}${purpose}`));
    return (n) => categoryAt(deck, n) === 0;
  };
  return { spiked: deal(anomaly?.p ?? 0, '#anom'), blank: deal(missing?.p ?? 0, '#miss') };
}

/** The value as the spike left it. A spike multiplies a number, and leaves any other text alone. */
export function afterSpike(raw: string, { anomaly }: Modifiers, spiked: boolean): string {
  return (anomaly && spiked ? spikeOf(raw, anomaly.factor) : undefined) ?? raw;
}

/** What is printed of a value that was dealt `fate`. */
export function printed(raw: string, modifiers: Modifiers, { spiked, blank }: Fate): string {
  const { missing, format } = modifiers;
  const text = missing && blank ? missing.token : afterSpike(raw, modifiers, spiked);
  return format ? format(text) : text;
}

/**
 * What `anomaly_flag=` says of a value: that the spike changed it, and that it is there to be seen. A
 * selected text, or a zero, stays what it was, and a label beside it would teach a detector an
 * outlier that is not one.
 */
export function isOutlier(raw: string, modifiers: Modifiers, { spiked, blank }: Fate): boolean {
  return spiked && !blank && afterSpike(raw, modifiers, true) !== raw;
}

/** The fates of the values of one list, whose first element is number `start` of its column. */
export function listFates(decks: FateDecks, start: number): (k: number) => Fate {
  return (k) => ({ spiked: decks.spiked(start + k), blank: decks.blank(start + k) });
}

/** A list as it was drawn. */
export interface RawList {
  readonly raws: readonly string[];
  /** Draws an element again, for `distinct="true"` over a generator that has no list to pick from. */
  readonly again?: ((k: number, suffix: string) => string) | undefined;
}

/** The elements of a list as they are printed, and whether each is an outlier. */
export interface FinishedList {
  readonly texts: readonly string[];
  readonly outliers: readonly boolean[];
}

/** Under `distinct="true"` it is the finished texts that differ; a blank is not a value and may repeat. */
export function finishList(
  gen: GenSpec,
  spec: RepeatSpec,
  modifiers: Modifiers | undefined,
  { raws, again }: RawList,
  fateOf: (k: number) => Fate,
): FinishedList {
  const own = modifiers ?? NO_MODIFIERS;
  const texts: string[] = [];
  const outliers: boolean[] = [];
  let values = 0;
  raws.forEach((first, k) => {
    const fate = gen.held?.[k]?.fate ?? fateOf(k);
    let raw = first;
    let text = printed(raw, own, fate);
    if (spec.distinct && again && !fate.blank && texts.includes(text)) {
      const redraw = (suffix: string): { raw: string; value: string } => {
        const drawn = again(k, suffix);
        return { raw: drawn, value: printed(drawn, own, fate) };
      };
      ({ raw, value: text } = freshElement(texts, values, gen, redraw));
    }
    if (!fate.blank) values += 1;
    texts.push(text);
    outliers.push(isOutlier(raw, own, fate));
  });
  return { texts, outliers };
}

/** What a build leaves beside the values: the label and the date of each. */
export interface Beside {
  readonly flags?: string[] | undefined;
  readonly instants?: CellInstant[] | undefined;
}

/** A column of single values, finished. A value left blank has no date and is no outlier. */
export function finishValues(
  gen: GenSpec,
  raws: readonly string[],
  ctx: SequenceBuildContext,
  modifiers: Modifiers,
  keyOf: () => ColumnKey,
  { flags, instants }: Beside,
): string[] {
  const { anomaly, missing, format } = modifiers;
  if (!anomaly && !missing) return format ? raws.map((raw) => format(raw)) : [...raws];
  // A cell drawn again keeps what it was dealt.
  const held = gen.held?.[0]?.fate;
  const decks = held ? undefined : fateDecks(modifiers, keyOf);
  const test = missingEligibility(
    missing?.when,
    (name) => ctx.hasColumn?.(name) === true,
    (name, row) => ctx.valueAt?.(name, row) ?? '',
    ctx.itemsOf,
  );
  const eligible = test && readsOwnValue(missing?.when) ? eligibleRows(ctx) : undefined;
  let number = 0;
  return raws.map((raw, i) => {
    const spiked = held?.spiked ?? decks?.spiked(i) === true;
    const may = test === undefined || test(absoluteRow(ctx, i), afterSpike(raw, modifiers, spiked));
    eligible?.push(may);
    let blank = may && decks?.blank(test ? number++ : i) === true;
    // A value the condition answers otherwise about would change the share among those it picks.
    if (held?.eligible !== undefined) blank = may !== held.eligible;
    const fate = { spiked, blank };
    if (blank && instants?.[i] !== undefined) instants[i] = NO_DATE;
    if (flags) flags[i] = String(isOutlier(raw, modifiers, fate));
    return printed(raw, modifiers, fate);
  });
}

/** Where a column notes which of its values `missing_when="_value > 5"` picked; see `Fate.eligible`. */
function eligibleRows({ eligible, streamId, perRow }: SequenceBuildContext): boolean[] | undefined {
  if (!eligible || streamId === undefined || perRow === true) return undefined;
  const noted: boolean[] = [];
  eligible.set(streamId, noted);
  return noted;
}
