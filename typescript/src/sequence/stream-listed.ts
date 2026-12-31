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
import { elementFlag } from './build-elements.js';
import { type JointDecks, keepingPick, lengthsOfList } from './distinct-shares.js';
import { resolveColumnValueAt } from './gen-resolve.js';
import { heldElements } from './held-elements.js';
import { withGenItems } from './list-items.js';
import type { ColumnRun } from './pack-redraw.js';
import { drawDistinct, joinParts, repeatDeal, type RepeatSpec } from './repeat.js';
import {
  dealtValue,
  deckOver,
  parentCapable,
  type Domain,
  type ParentCapable,
} from './stream-domain.js';
import { lazy } from './stream-lazy.js';
import { walkedElements } from './sequential.js';
import { plainListOf, weightedListOf, type WeightedList } from './stream-weighted.js';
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

type ElementMod = (i: number, raw: string | undefined, k?: number) => string | undefined;

/**
 * A repeating column whose elements are laid out rather than drawn: `rawsAt` answers with the
 * elements a row was dealt, before any modifier touched them. Each takes the column's modifier, and
 * its `anomaly_flag` label off the same draws the in-memory engine reads (`elementFlag`) — decided
 * for the row as a whole, the flag came out `false` beside a spiked element.
 */
function laidOutRepeat(
  streamId: string,
  gen: GenSpec | undefined,
  repeat: RepeatSpec,
  rawsAt: (i: number) => string[] | undefined,
  seed: string,
  mod: ElementMod | undefined,
): { sequence: Sequence; flag?: { name: string; sequence: Sequence } } {
  const sequence = lazy(streamId, (i) => {
    const raws = rawsAt(i);
    if (raws === undefined) return undefined;
    return joinParts(
      raws.map((raw, k) => (mod ? mod(i, raw, k) : raw) ?? ''),
      repeat,
    );
  });
  const flag = gen ? elementFlag(gen, repeat, seed, streamId) : undefined;
  if (!flag) return { sequence };
  return {
    sequence,
    flag: {
      name: flag.name,
      sequence: lazy(flag.name, (i) =>
        rawsAt(i)
          ?.map((raw, k) => String(flag.at(i, raw, k)))
          .join(repeat.separator),
      ),
    },
  };
}

/**
 * A repeating column over a pack whose BODY keeps a share: `cellAt` reads the body, built over the
 * slots, and a row takes the slots its length deal gave it. See `buildKeyedRepeatBody`.
 */
export function repeatedBody(
  streamId: string,
  gen: GenSpec,
  repeat: RepeatSpec,
  cellAt: (slot: number) => string,
  domain: Domain,
  seed: string,
  mod: ElementMod | undefined,
): { sequence: Sequence; flag?: { name: string; sequence: Sequence } } {
  const deal = domain.lengths ?? repeatDeal(repeat, seed, streamId);
  const rawsAt = (i: number): string[] | undefined => {
    const r = domain.popIndexAt(i);
    if (r === undefined) return undefined;
    const { keep, start } = deal.at(r);
    return Array.from({ length: keep }, (_, k) => cellAt(start + k));
  };
  return laidOutRepeat(streamId, gen, repeat, rawsAt, seed, mod);
}

/**
 * A fixed `repeat="N"` riding `order="sequential"`, on the streaming engines: each element takes
 * the column's modifier and its own `anomaly_flag` label, as `buildWalkedRepeat` does in memory.
 * Undefined when this is not that column.
 */
export function walkedColumn(
  streamId: string,
  gen: GenSpec,
  repeat: RepeatSpec | undefined,
  dataSources: DataSourceOptions,
  popIndexAt: (i: number) => number | undefined,
  seed: string,
  mod: ElementMod | undefined,
): { sequence: Sequence; flag?: { name: string; sequence: Sequence } } | undefined {
  const elementsAt = walkedElements(gen, repeat, dataSources);
  if (!elementsAt || !repeat) return undefined;
  const rawsAt = (i: number): string[] | undefined => {
    const r = popIndexAt(i);
    return r === undefined ? undefined : elementsAt(r);
  };
  return laidOutRepeat(streamId, gen, repeat, rawsAt, seed, mod);
}

/**
 * The column itself. Without `repeat`, row `i` is dealt the card at its number
 * in the domain and the column is published as a parent. With it, the row reads
 * the value slots its length deal gave it (see `repeatDeal`) — or, under
 * `distinct`, chooses from the pool off its own stream, since a row that must
 * not repeat itself cannot read a dealt slot.
 */
export function listedColumn(
  streamId: string,
  listed: { values: readonly string[]; weights: readonly number[] },
  repeat: RepeatSpec | undefined,
  domain: Domain,
  seed: string,
  mod: ElementMod | undefined,
  wrapLazy: (resolve: (i: number) => string | undefined) => Sequence,
  /** The generator itself, read for the `anomaly_flag` a repeating column labels. */
  gen?: GenSpec,
  joint?: JointDecks,
): {
  sequence: Sequence;
  parentCapable?: ParentCapable;
  flag?: { name: string; sequence: Sequence };
} {
  const { values, weights } = listed;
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
      sequence: wrapLazy((i) => {
        const r = domain.popIndexAt(i);
        return r === undefined ? undefined : dealtValue(deckAt(), values, r);
      }),
      parentCapable: parentCapable(deckAt, domain, values, mod === undefined),
    };
  }

  // A repeating column holds a LIST ("a,b,c"), so `parent="Name.value"` has
  // nothing coherent to match against — it is not advertised as a parent.
  const deal = domain.lengths ?? repeatDeal(repeat, seed, streamId);
  // The elements a row was dealt, before any modifier touched them.
  const rawsAt = (i: number): string[] | undefined => {
    const r = domain.popIndexAt(i);
    if (r === undefined) return undefined;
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
    const raws: string[] = [];
    for (let k = 0; k < keep; k++) raws.push(values[categoryAt(deckAt(), start + k)] ?? '');
    return raws;
  };
  return laidOutRepeat(streamId, gen, repeat, rawsAt, seed, mod);
}

/** What the elements of each cell were dealt, by row. */
function heldByRow(
  gen: GenSpec,
  domain: Domain,
  { streamId, seed, locale, now, options }: ColumnRun,
): Sequence['heldAt'] {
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
  return (
    heldOf &&
    ((i) => {
      const r = domain.popIndexAt(i);
      return r === undefined ? undefined : heldOf(r);
    })
  );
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
export function walkedChoices(
  gen: GenSpec,
  domain: Domain,
  run: ColumnRun,
): { sequence: Sequence; flag?: { name: string; sequence: Sequence } } {
  const { streamId, seed, locale, now, options } = run;
  const heldAt = heldByRow(gen, domain, run);
  const pickAt = lengthByRow(gen, domain, run);
  // The first draw along the branches the row was dealt, off the stream the walk itself was drawn on.
  const drawn = (i: number, flags?: string[]): string | undefined => {
    const held = heldAt?.(i);
    if (!held) return undefined;
    const dealt = keepingPick(gen, pickAt?.(i), held);
    return resolveColumnValueAt(dealt, i, seed, streamId, locale, now, options, flags);
  };
  const cells = withGenItems(
    gen,
    lazy(streamId, (i) => drawn(i)),
  );
  const sequence = { ...cells, heldAt, pickAt };
  const name = (gen.attrs['anomaly_flag'] ?? '').trim();
  if (name === '') return { sequence };
  const flag = lazy(`${streamId}#flag`, (i) => {
    const flags: string[] = [];
    return drawn(i, flags) === undefined ? undefined : flags[0];
  });
  return { sequence, flag: { name, sequence: flag } };
}

/** A column that repeats, with the elements of each cell and what its row was dealt. */
export function withListLengths(
  gen: GenSpec,
  domain: Domain,
  run: ColumnRun,
  sequence: Sequence,
): Sequence {
  return {
    ...withGenItems(gen, sequence),
    heldAt: heldByRow(gen, domain, run),
    pickAt: lengthByRow(gen, domain, run) ?? sequence.pickAt,
  };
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
