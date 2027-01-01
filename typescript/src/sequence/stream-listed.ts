/**
 * A LISTED column for the streaming engines — a `text` list, a weighted or plain
 * pack, a weighted or plain file — dealt from a deck, with or without `repeat=`.
 *
 * Its own module because `stream-build.ts` sits at its line ceiling, and because
 * this is the one column that is both a value and a parent: the deck that deals
 * its values also says which rows a `parent=` child or a `<switch>` branch takes.
 */

import { categoryAt, equalWeights, percentWeights } from '../distribution/deck.js';
import { seekableUniforms } from '../prng/seekable.js';
import type { DataSourceOptions } from '../data-source/index.js';
import type { PackEntry } from '../data-pack/load.js';
import { type JointDecks, keepingPick, lengthsOfList } from './distinct-shares.js';
import { resolveColumnListAt, resolveColumnValueAt } from './gen-resolve.js';
import { heldElements } from './held-elements.js';
import { withGenItems } from './list-items.js';
import type { ColumnKey } from './modifiers.js';
import type { ColumnRun } from './pack-redraw.js';
import { drawDistinct, parseRepeat, repeatDeal, type RepeatSpec } from './repeat.js';
import { dealtValue, deckOver, parentCapable, type Domain } from './stream-domain.js';
import { lazy } from './stream-lazy.js';
import { walkedElements } from './sequential.js';
import { plainListOf, weightedListOf, type WeightedList } from './stream-weighted.js';
import type { FinishedColumn, RawColumn } from './stream-modifiers.js';
import type { GenSpec, Sequence } from './types.js';

/** The values a listed column deals and their deck weights, or undefined when it is not one. */
export function streamListedValues(
  gen: GenSpec,
  weightColumn: string | undefined,
  weightedPack: WeightedList | undefined,
  sources: {
    readonly packs?: ReadonlyMap<string, PackEntry> | undefined;
    readonly dataSources?: DataSourceOptions | undefined;
  },
  locale: string,
): { values: readonly string[]; weights: readonly number[] } | undefined {
  const { packs } = sources;
  const dataSources = sources.dataSources ?? {};
  // A PLAIN pack and a PLAIN file list take the same road as a plain text list:
  // equal weights. A quantile read is a distribution, not a bag, and keeps its
  // own path; a file that cannot be read is NOT this plan's to report — the lazy
  // contract says a missing source fails when a row first touches it, so the
  // per-row path keeps it.
  const plainList =
    weightedPack === undefined
      ? plainListOf(gen, packs, locale, weightColumn, dataSources)
      : undefined;
  if (
    gen.type !== 'text' &&
    weightColumn === undefined &&
    weightedPack === undefined &&
    plainList === undefined
  ) {
    return undefined;
  }
  const weighted = weightedListOf(gen, weightColumn, weightedPack, dataSources);
  if (weighted) return weighted;
  if (plainList) return { values: plainList, weights: equalWeights(plainList.length) };
  const values = (gen.attrs['value'] ?? '').split(',').map((s) => s.trim());
  return { values, weights: percentWeights(gen.attrs['percent'], values.length) };
}

/**
 * A repeating column over a pack whose BODY keeps a share: `cellAt` reads the body, built over the
 * slots, and a row takes the slots its length deal gave it. See `listsOfBody`.
 */
export function repeatedBody(
  repeat: RepeatSpec,
  cellAt: (slot: number) => string,
  domain: Domain,
  { seed, streamId }: ColumnKey,
): RawColumn {
  const deal = domain.lengths ?? repeatDeal(repeat, seed, streamId);
  return {
    listAt: (i) => {
      const r = domain.popIndexAt(i);
      if (r === undefined) return undefined;
      const { keep, start } = deal.at(r);
      return { raws: Array.from({ length: keep }, (_, k) => cellAt(start + k)) };
    },
  };
}

/**
 * A fixed `repeat="N"` riding `order="sequential"`, on the streaming engines. Undefined when this is
 * not that column.
 */
export function walkedColumn(
  gen: GenSpec,
  repeat: RepeatSpec | undefined,
  dataSources: DataSourceOptions,
  { popIndexAt }: Domain,
): RawColumn | undefined {
  const elementsAt = walkedElements(gen, repeat, dataSources);
  if (!elementsAt) return undefined;
  return {
    listAt: (i) => {
      const r = popIndexAt(i);
      return r === undefined ? undefined : { raws: elementsAt(r) };
    },
  };
}

/**
 * The column itself. Without `repeat`, row `i` is dealt the card at its number
 * in the domain and the column is published as a parent. With it, the row reads
 * the value slots its length deal gave it (see `repeatDeal`) — or, under
 * `distinct`, chooses from the pool off its own stream, since a row that must
 * not repeat itself cannot read a dealt slot.
 */
export function listedColumn(
  { values, weights }: { readonly values: readonly string[]; readonly weights: readonly number[] },
  repeat: RepeatSpec | undefined,
  domain: Domain,
  { seed, streamId }: ColumnKey,
  joint?: JointDecks,
): RawColumn {
  // A repeating column deals its slots in windows on either engine, uniq or not.
  const deckAt = deckOver(
    repeat ? { ...domain, wholeRun: false } : domain,
    weights,
    seed,
    streamId,
    repeat ? undefined : joint,
  );

  if (!repeat) {
    return {
      sequence: lazy(streamId, (i) => {
        const r = domain.popIndexAt(i);
        return r === undefined ? undefined : dealtValue(deckAt(), values, r);
      }),
      parentCapable: parentCapable(deckAt, domain, values),
    };
  }

  // A repeating column holds a LIST ("a,b,c"), so `parent="Name.value"` has
  // nothing coherent to match against — it is not advertised as a parent.
  const deal = domain.lengths ?? repeatDeal(repeat, seed, streamId);
  const rawsOf = (i: number, r: number): string[] => {
    // `distinct`: one uniform per pick off the row's own `#dist` stream,
    // budgeted at the maximum length, so the row still resolves alone and the
    // memory engine lands on the same values.
    if (repeat.distinct) {
      const draws = seekableUniforms(seed, `${streamId}#dist`, i, repeat.max);
      let k = 0;
      return drawDistinct(
        values,
        weights,
        deal.keepAt(r),
        () => draws[k++] ?? 1,
        () => 'the value list',
      );
    }
    const { keep, start } = deal.at(r);
    return Array.from({ length: keep }, (_, k) => values[categoryAt(deckAt(), start + k)] ?? '');
  };
  return {
    listAt: (i) => {
      const r = domain.popIndexAt(i);
      return r === undefined ? undefined : { raws: rawsOf(i, r) };
    },
  };
}

/** What the cells of a column were dealt, by row: see `Sequence.heldAt` and `Sequence.pickAt`. */
export function dealOf(
  gen: GenSpec,
  domain: Domain,
  run: ColumnRun,
  eligibleAt?: FinishedColumn['eligible'],
): Pick<Sequence, 'heldAt' | 'pickAt'> {
  const { streamId, seed, locale, now, options } = run;
  const heldOf = heldElements(gen, {
    packs: options.packs,
    dataSources: options.dataSources ?? {},
    regexMaxLength: options.regexMaxLength,
    locale,
    now,
    total: options.total ?? 0,
    seed,
    streamId,
    rowAt: rowsInTurn(domain),
    lengths: domain.lengths,
  });
  return {
    heldAt:
      heldOf &&
      ((i) => {
        const r = domain.popIndexAt(i);
        return r === undefined ? undefined : heldOf(r, eligibleAt?.(i));
      }),
    pickAt: lengthByRow(gen, domain, run),
  };
}

/** The rows of a domain by their numbers in it, which are asked for one after another. */
function rowsInTurn({ full, has }: Domain): (place: number) => number {
  if (full) return (place) => place;
  let next = 0;
  return () => {
    while (!has(next)) next += 1;
    return next++;
  };
}

/** A pattern with a weighted choice, whose branches are dealt to the rows one after another. */
export function walkedChoices(gen: GenSpec, domain: Domain, run: ColumnRun): RawColumn {
  const { streamId, seed, locale, now, options } = run;
  const { heldAt, pickAt } = dealOf(gen, domain, run);
  // The first draw along the branches the row was dealt, off the stream the walk itself was drawn on.
  const dealtAt = (i: number): GenSpec | undefined => {
    const held = heldAt?.(i);
    return held && keepingPick(gen, pickAt?.(i), held);
  };
  if (parseRepeat(gen.attrs)) {
    return {
      listAt: (i) => {
        const dealt = dealtAt(i);
        return dealt && resolveColumnListAt(dealt, i, seed, streamId, locale, now, options);
      },
    };
  }
  const sequence = lazy(streamId, (i) => {
    const dealt = dealtAt(i);
    return dealt && resolveColumnValueAt(dealt, i, seed, streamId, locale, now, options);
  });
  return { sequence };
}

/** A finished column with the elements of each cell and what its row was dealt. */
export function withDeal(
  gen: GenSpec,
  domain: Domain,
  run: ColumnRun,
  { sequence, eligible }: FinishedColumn,
): Sequence {
  const { heldAt, pickAt = sequence.pickAt } = dealOf(gen, domain, run, eligible);
  return { ...withGenItems(gen, sequence), heldAt, pickAt };
}

/** Which of the lengths its cells may have each row of a list was dealt; `undefined` for one length. */
function lengthByRow(
  gen: GenSpec,
  domain: Domain,
  { seed, streamId }: ColumnRun,
): ((i: number) => number | undefined) | undefined {
  const repeat = lengthsOfList(gen);
  if (!repeat) return undefined;
  let deal = domain.lengths;
  return (i) => {
    const r = domain.popIndexAt(i);
    deal ??= repeatDeal(repeat, seed, streamId);
    return r === undefined ? undefined : deal.keepAt(r) - repeat.min;
  };
}
