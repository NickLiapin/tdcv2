/**
 * A LISTED column for the streaming engines — a `text` list, a weighted or plain
 * pack, a weighted or plain file — dealt from a deck, with or without `repeat=`.
 *
 * Its own module because `stream-build.ts` sits at its line ceiling, and because
 * this is the one column that is both a value and a parent: what it deals a row
 * is also the rank that row holds inside its value's sub-population, which is
 * the population index a `parent=` child, a `<switch>` branch and a `<mix>` case
 * are numbered by.
 */

import {
  categoryAt,
  deckForWholeRun,
  deckOf,
  equalWeights,
  percentWeights,
  rankAt,
  type Deck,
} from '../distribution/deck.js';
import { permuteKey } from '../prng/permute.js';
import { seekableUniforms } from '../prng/seekable.js';
import type { DataSourceOptions } from '../data-source/index.js';
import type { PackEntry } from '../data-pack/load.js';
import { elementFlag } from './build-elements.js';
import { drawDistinct, joinParts, repeatDeal, type RepeatSpec } from './repeat.js';
import type { DenseRanks, ParentCapable } from './stream-domain.js';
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
  mod: ((i: number, raw: string | undefined, k?: number) => string | undefined) | undefined,
): { sequence: Sequence; flag?: { name: string; sequence: Sequence } } | undefined {
  const elementsAt = walkedElements(gen, repeat, dataSources);
  if (!elementsAt || !repeat) return undefined;
  const rawsAt = (i: number): string[] | undefined => {
    const r = popIndexAt(i);
    return r === undefined ? undefined : elementsAt(r);
  };
  const sequence = lazy(streamId, (i) => {
    const raws = rawsAt(i);
    if (raws === undefined) return undefined;
    return joinParts(
      raws.map((raw, k) => (mod ? mod(i, raw, k) : raw) ?? ''),
      repeat,
    );
  });
  const flag = elementFlag(gen, repeat, seed, streamId);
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
 * The column itself. Without `repeat`, row `i` is dealt the card at its
 * population index and published as a parent. With it, the row reads the value
 * slots its length deal gave it (see `repeatDeal`) — or, under `distinct`,
 * chooses from the pool off its own stream, since a row that must not repeat
 * itself cannot read a dealt slot.
 */
export function listedColumn(
  streamId: string,
  listed: { values: readonly string[]; weights: readonly number[] },
  repeat: RepeatSpec | undefined,
  popIndexAt: (i: number) => number | undefined,
  seed: string,
  mod: ((i: number, raw: string | undefined, k?: number) => string | undefined) | undefined,
  wrapLazy: (resolve: (i: number) => string | undefined) => Sequence,
  /**
   * `wholeRun`: inside a uniq, the deck is dealt whole-run over this many rows
   * (see `Domain`). `runCount`: the column is over every row of a run this long,
   * which is what lets a windowed deck number a value's rows densely. `gen`: the
   * generator itself, read for the `anomaly_flag` a repeating column labels.
   */
  span: {
    readonly wholeRun?: number | undefined;
    readonly runCount?: number | undefined;
    readonly gen?: GenSpec | undefined;
  } = {},
): {
  sequence: Sequence;
  parentCapable?: ParentCapable;
  flag?: { name: string; sequence: Sequence };
} {
  const { values, weights } = listed;
  const { wholeRun, runCount } = span;
  // A repeating column deals its slots in windows on either engine, uniq or not.
  const deck =
    wholeRun !== undefined && !repeat
      ? deckForWholeRun(wholeRun, weights, seed, streamId)
      : deckOf(weights, permuteKey(seed, streamId));

  if (!repeat) {
    const denseCache = new Map<number, DenseRanks>();
    const denseOf = (v: string): DenseRanks | undefined => {
      const at = values.indexOf(v);
      // A value listed twice is two values' worth of ranks, which never number its rows densely.
      if (at < 0 || values.lastIndexOf(v) !== at) return undefined;
      if (wholeRun !== undefined) return { size: deck.q[at] ?? 0, at: (r) => r };
      if (runCount === undefined) return undefined;
      let dense = denseCache.get(at);
      if (!dense) {
        dense = windowedDense(deck, at, runCount);
        denseCache.set(at, dense);
      }
      return dense;
    };
    return {
      sequence: wrapLazy((i) => {
        const r = popIndexAt(i);
        return r === undefined ? undefined : (values[categoryAt(deck, r)] ?? '');
      }),
      parentCapable: {
        hasValue: (v) => values.includes(v),
        values,
        childRankAt: (i, v) => {
          const r = popIndexAt(i);
          if (r === undefined) return undefined;
          const dealt = rankAt(deck, r);
          return values[dealt.v] === v ? dealt.r : undefined;
        },
        denseOf,
      },
    };
  }

  // A repeating column holds a LIST ("a,b,c"), so `parent="Name.value"` has
  // nothing coherent to match against — it is not advertised as a parent.
  const deal = repeatDeal(repeat, seed, streamId);
  // The elements a row was dealt, before any modifier touched them.
  const rawsAt = (i: number): string[] | undefined => {
    const r = popIndexAt(i);
    if (r === undefined) return undefined;
    const { keep, start } = deal.at(r);
    // `distinct`: one uniform per pick off the row's own `#dist` stream,
    // budgeted at the maximum length, so the row still resolves alone and the
    // memory engine lands on the same values.
    if (repeat.distinct) {
      const draws = seekableUniforms(seed, `${streamId}#dist`, i, repeat.max);
      let k = 0;
      return drawDistinct(
        values,
        weights,
        keep,
        () => draws[k++] ?? 1,
        () => 'the value list',
      );
    }
    const raws: string[] = [];
    for (let k = 0; k < keep; k++) raws.push(values[categoryAt(deck, start + k)] ?? '');
    return raws;
  };
  const sequence = lazy(streamId, (i) => {
    const raws = rawsAt(i);
    if (raws === undefined) return undefined;
    return joinParts(
      raws.map((raw, k) => (mod ? mod(i, raw, k) : raw) ?? ''),
      repeat,
    );
  });
  // The label of each element, parallel to the values, as a drawn repeat labels its own and
  // off the same draws the in-memory engine reads (`elementFlag`). Without it the flag was
  // decided for the row as a whole and came out `false` beside a spiked element.
  const flag = span.gen ? elementFlag(span.gen, repeat, seed, streamId) : undefined;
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
 * The rows of a windowed column over `[0, n)` that hold value `v`, numbered densely. Every
 * full window holds all `q_v` of its ranks, so a rank there keeps its number; the last,
 * partial window holds whichever of its ranks its rows were dealt, and those are counted
 * once — at most one window's rows — and numbered after the full windows in rank order,
 * which is the order the in-memory engine numbers the same rows in.
 */
function windowedDense(deck: Deck, v: number, n: number): DenseRanks {
  const full = Math.floor(n / deck.W);
  const base = full * (deck.q[v] ?? 0);
  const tail: number[] = [];
  for (let idx = full * deck.W; idx < n; idx++) {
    const dealt = rankAt(deck, idx);
    if (dealt.v === v) tail.push(dealt.r);
  }
  tail.sort((a, b) => a - b);
  return {
    size: base + tail.length,
    at: (r) => {
      if (r < base) return r;
      let lo = 0;
      let hi = tail.length;
      while (lo < hi) {
        const mid = (lo + hi) >> 1;
        if ((tail[mid] ?? 0) < r) lo = mid + 1;
        else hi = mid;
      }
      return base + lo;
    },
  };
}
