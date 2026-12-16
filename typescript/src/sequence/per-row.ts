/**
 * How the in-memory engine derives a column the way the streaming engine does.
 *
 * The two engines were built on different ideas of randomness. Engine 1 threaded
 * one PRNG through every sequence in declaration order, so a column's values
 * depended on how many draws the columns before it had made; engines 2 and 3
 * derive each cell from `(seed, streamId, row)` and are independent of one
 * another. Two architectures, and no seed could ever make them agree.
 *
 * This module is engine 1 adopting the second scheme. It holds the three pieces
 * that decide how: which generators may be built row by row, what a column is
 * called on the wire, and the exact layout a list of values gets.
 */

import {
  deckForWholeRun,
  deckOf,
  equalWeights,
  percentWeights,
  rankAt,
  type Deck,
} from '../distribution/deck.js';
import { permuteKey } from '../prng/permute.js';

import { advancedRegexHasWeightedChoice } from '../generators/advanced-regex.js';
import { resolvePackAddress } from '../data-pack/locales.js';
import { resolveExistingDataSourcePath } from '../data-source/index.js';
import { loadWeightedValues, weightColumnOf } from '../generators/weighted.js';
import type { PackEntry } from '../data-pack/load.js';

import type { SequenceBuildContext } from './context.js';
import { plainListOf, weightedTemplatePack } from './stream-weighted.js';
import type { GenSpec } from './types.js';

/**
 * The same context, told which column it is building.
 *
 * Independent generators derive from `(seed, streamId, row)` so this engine and
 * the streaming one agree; everything else ignores it. A fresh object rather
 * than a mutable field — two columns must never see each other's name.
 *
 * The mask, when the column has one, records the ABSOLUTE row each drawn
 * position belongs to. See `rows` on the context for why that matters.
 */
export function forStreamOf(
  ctx: SequenceBuildContext,
  streamId: string,
  mask?: readonly boolean[],
): SequenceBuildContext {
  // A mask that lets every row through is no mask at all; leaving `rows`
  // undefined then keeps the common case free of an array nobody reads.
  const rows = mask?.some((on) => !on) === true ? rowsOf(mask) : undefined;
  return { ...ctx, streamId, rows, pops: undefined };
}

/**
 * The seed and column name this build draws under, when it has both.
 *
 * An inline generator or a nested build has no column of its own, so there is
 * nothing to key by and the caller falls back to the shared PRNG.
 */
export function keyedDraws(
  ctx: SequenceBuildContext,
): { seed: string; streamId: string } | undefined {
  if (ctx.seed === undefined || ctx.streamId === undefined) return undefined;
  return { seed: ctx.seed, streamId: ctx.streamId };
}

/**
 * The absolute row a drawn position belongs to.
 *
 * Counters read the POSITION for their value, and the streaming engine does
 * the same. Their random draws are keyed by the row instead, which is why the
 * two numbers have to be told apart — and so is a time axis (timeseries, a
 * pattern stretched over the run), whose row 7 is row 7 of the run whichever
 * subset produced it.
 */
export function absoluteRow(ctx: SequenceBuildContext, position: number): number {
  return ctx.rows ? (ctx.rows[position] ?? position) : position;
}

/**
 * The POPULATION index of a drawn position — what a layout deals from, what a
 * counter counts and what a walk steps through.
 *
 * For a column over every row it is the row. Inside a subset — a `parent=` child,
 * a `<mix>` case, a `<switch>` branch — it is the row's rank in the deck that
 * chose it, which is exactly what the streaming engine's `popIndexAt` hands the
 * same cell. Ranks are not the positions 0, 1, 2 … of a compacted subset: the
 * last partial window of the parent's deck leaves gaps, and reading the position
 * instead would make a child's values move whenever the run grew.
 */
export function popIndex(ctx: SequenceBuildContext, position: number): number {
  return ctx.pops ? (ctx.pops[position] ?? position) : position;
}

/**
 * The context for a column whose drawn positions are known rows outright.
 *
 * A `<mix>` case is the reason this exists: its rows are not a contiguous run
 * and not a mask over the whole set either — they are whichever rows the
 * percentage layout gave that case. `pops` are their population indices, when
 * they are not simply the positions.
 */
export function withRows(
  ctx: SequenceBuildContext,
  streamId: string,
  rows: readonly number[],
  pops?: readonly number[],
): SequenceBuildContext {
  return { ...ctx, streamId, rows, pops };
}

/** The absolute row index of each position a masked column draws. */
function rowsOf(mask: readonly boolean[]): number[] {
  const rows: number[] = [];
  for (let i = 0; i < mask.length; i++) if (mask[i]) rows.push(i);
  return rows;
}

/**
 * Generators whose value for a row depends on nothing but that row. The
 * streaming engine already builds these one row at a time; this list is what
 * lets the in-memory engine do the same.
 *
 * A generator is off this list when its column is a PLAN rather than a series
 * of draws — make one of those per-row and its proportions stop being exact.
 * `text` is the clearest case: even an UNWEIGHTED list is spread evenly over
 * the column and permuted, never picked independently per row, so
 * `exactTextLayout` below handles it instead of this path. The rest are
 * conditional and checked in `perRowBuildable`.
 */
const PER_ROW_TYPES: ReadonlySet<string> = new Set([
  'number',
  'regex',
  'symbol',
  'date',
  'template',
  'file',
  'advanced_regex',
]);

/**
 * Can this generator be built row by row?
 *
 * The recursion stops on `ctx.perRow`, not on the count. The per-row loop builds
 * each row by calling the generator again with a count of one, and that inner
 * call must take the ordinary path or the loop never ends. It used to stop on
 * `count <= 1` instead, which refused a GENUINE one-row column along with it —
 * a run of `count="1"`, or a `<mix>` case whose quota came to a single row.
 * Those fell back to the threaded PRNG while engines 2 and 3 drew from the
 * seekable stream, so one config produced two different datasets depending on
 * which engine ran it. A one-row build is one row either way; what tells the
 * two apart is whether we are already inside one.
 */
export function perRowBuildable(
  gen: GenSpec,
  count: number,
  ctx: SequenceBuildContext,
  locale: string,
): boolean {
  if (count <= 0 || ctx.seed === undefined || ctx.streamId === undefined) return false;
  if (ctx.perRow === true) return false;
  if (!PER_ROW_TYPES.has(gen.type)) return false;
  // `order="sequential"` reads the position, never the randomness.
  if (gen.attrs['order'] === 'sequential') return false;
  // A weighted file column and a pack that declares shares are both exact
  // quotas over the whole column: the streaming engine lays them out the way
  // it lays out weighted text, so this engine must too, not draw per row.
  if (gen.attrs['weight'] !== undefined) return false;
  // `sample="exact"` on a quantile read is a PLAN too: every row takes its own
  // point on the sorted sample, and which point follows from a scatter over the
  // whole column. Built a row at a time it would see a count of one and hand
  // every row the median — measured, before this line existed: the first
  // hundred thousand rows all came out 53.30.
  if ((gen.attrs['sample'] ?? '').trim() === 'exact') return false;
  if (weightedTemplatePack(gen, ctx.packs, gen.attrs['local'] ?? locale) !== undefined)
    return false;
  // A weighted choice inside an advanced_regex — `(?%{RU:70|US:20|DE:10})` —
  // is a quota over the whole column like any other share. Decided one row at
  // a time it awards every row to the largest share: 100% RU, not 70/20/10.
  if (gen.type === 'advanced_regex' && advancedRegexHasWeightedChoice(gen.attrs['value'] ?? '')) {
    return false;
  }
  // A pack GENERATOR may declare a share too. Its values are computed rather
  // than listed, so there is no list to lay out — the whole column is built at
  // once or the quota is wrong, and the streaming engine refuses it outright.
  const packEntry = packEntryFor(gen, ctx, locale);
  if (packEntry?.needsWholeColumn === true) return false;
  // A PLAIN pack — a value list with no weights — is laid out over the whole
  // column now, exactly as a plain text list is, so it must not be drawn per
  // row either. A per-row pick leaves every value's count to chance, and
  // inside a `<uniq>` that chance decided whether the run collects.
  if (packEntry?.values !== undefined && packEntry.generator === undefined) return false;
  // A PLAIN file list, same reason — its weighted cousin is already excluded
  // by the `weight=` test above, and `row=`-linked reads by the test below. A
  // quantile read stays per-row: it is a distribution, not a bag — each row
  // draws its own point, and the streaming engine expects it to arrive a row
  // at a time and answer the same way.
  if (gen.type === 'file' && (gen.attrs['read'] ?? '').trim() !== 'quantile') return false;
  // `row=` links several columns to ONE row of a file. That choice belongs to
  // the row as a whole, not to any single column reading from it.
  if ((gen.attrs['row'] ?? '').trim() !== '') return false;
  // `percent=` on ANY type, not just text: a number can apportion its LENGTH
  // groups the same exact way (`length="2,10-12" percent="85,15"`), and reading
  // this as a text-only attribute turned a 15% group into 0% of the rows.
  if (gen.attrs['percent'] !== undefined) return false;
  // `repeat=` apportions the LENGTHS exactly across the column — how many rows
  // get two elements, how many get five. That plan lives in `buildRepeatedValues`,
  // and taking the per-row path would skip it: a 15% length group came out as
  // 0% of the rows.
  if (gen.attrs['repeat'] !== undefined) return false;
  return true;
}

/**
 * The context a REDRAW runs under: one row, no column name of its own.
 *
 * A `<distinct>` repair asks a generator for another value, and the streaming
 * engine asks with a context like this — so no whole-column layout can kick in
 * on a build of one row and hand back the same value it was trying to replace.
 * The caller supplies the stream through the PRNG it passes.
 */
export function redrawCtx(ctx: SequenceBuildContext): SequenceBuildContext {
  return {
    ...ctx,
    streamId: undefined,
    rows: undefined,
    pops: undefined,
    layouts: undefined,
    perRow: true,
  };
}

/**
 * Types the streaming engine builds INLINE — it reads the row's position rather
 * than deriving a value from the row — and whose `anomaly=`/`missing=` draws it
 * therefore takes from dedicated `#anom` and `#miss` streams instead of from
 * the generator's own. The in-memory engine has to key those two the same way.
 */
export const INLINE_ANOMALY_TYPES: ReadonlySet<string> = new Set([
  'text',
  'increment',
  'decrement',
  'timeseries',
  'pattern',
]);

/**
 * Whether this build takes its `anomaly=`/`missing=` draws off the column's `#anom` and
 * `#miss` streams, keyed by the row, rather than off the PRNG it was handed.
 *
 * The inline types always do. So does every column built WHOLE — a pack, a file, a share
 * declared inside a pack body, a number's length groups, a walk in order — because the
 * streaming engines lay those out and then apply both modifiers on the keyed streams, a row
 * at a time. Only a one-row build draws them off its own PRNG: that PRNG is the row's
 * seekable stream, which is exactly what the streaming engines hand the same build.
 *
 * An http column is the exception that is not laid out: the streaming engines resolve it a
 * row at a time through the one-row build, so its modifiers follow that build's stream.
 */
export function keysModifierDraws(gen: GenSpec, ctx: SequenceBuildContext): boolean {
  if (INLINE_ANOMALY_TYPES.has(gen.type)) return true;
  return ctx.perRow !== true && gen.type !== 'http';
}

/**
 * The value list and the deck weights a column lays out, when its values are
 * LISTED rather than drawn: a `text` list, a weighted file column, a weighted pack.
 *
 * These are the three the streaming engine sends down one path — it has no
 * separate uniform case, so an unweighted `text` list arrives here too, with
 * equal weights. Anything else returns undefined and is drawn per row.
 */
export function listedValues(
  gen: GenSpec,
  ctx: SequenceBuildContext,
  locale: string,
): { values: readonly string[]; weights: readonly number[] } | undefined {
  // `order="sequential"` reads the position, so there is no layout to speak of.
  if (gen.attrs['order'] === 'sequential') return undefined;
  const weightColumn = weightColumnOf(gen.attrs);
  if (weightColumn !== undefined) {
    // `row=` links whole rows of the file; the choice is not this column's.
    if ((gen.attrs['row'] ?? '').trim() !== '') return undefined;
    const path = resolveExistingDataSourcePath(gen.attrs['src'] ?? '', ctx.dataSources).path;
    return loadWeightedValues(
      path,
      {
        column: gen.attrs['column'],
        header: gen.attrs['header'],
        delimiter: gen.attrs['delimiter'],
      },
      weightColumn,
    );
  }
  const pack = weightedTemplatePack(gen, ctx.packs, gen.attrs['local'] ?? locale);
  if (pack) return pack;
  // A PLAIN pack or a PLAIN file list is laid out like a plain text list, in
  // equal shares — the streaming engine's `plainListOf`, so a repeat over one
  // lands on the same values on every engine. This engine drew each element
  // instead: a repeat over a plain pack disagreed with engines 2 and 3 of the
  // reference itself, and inside a pool, where nothing narrowed the build to one
  // row first, a `distinct` repeat of `medical.allergy` refused to run at all.
  if ((gen.attrs['row'] ?? '').trim() === '') {
    const plain = plainListOf(gen, ctx.packs, locale, undefined, ctx.dataSources);
    if (plain) return { values: plain, weights: equalWeights(plain.length) };
  }
  if (gen.type !== 'text') return undefined;
  const values = (gen.attrs['value'] ?? '').split(',').map((v) => v.trim());
  return { values, weights: percentWeights(gen.attrs['percent'], values.length) };
}

/** The pack a `<gen type="template">` points at, if it points at one. */
function packEntryFor(
  gen: GenSpec,
  ctx: SequenceBuildContext,
  locale: string,
): PackEntry | undefined {
  if (gen.type !== 'template') return undefined;
  return ctx.packs?.get(
    resolvePackAddress(gen.attrs['value'] ?? '', gen.attrs['local'] ?? locale, ctx.packs),
  );
}

/**
 * The seed and stream a layout is keyed by.
 *
 * A column's own, when the build has one and covers more than a single row — the
 * same pair the streaming engine keys the same column by, so both deal the same
 * deck. A build that has no column of its own (an inline generator inside a pack
 * body) or that is building ONE row draws a key from its own PRNG instead.
 *
 * The one-row case is the one that matters. A per-row build hands every row the
 * column's identity and a count of one; keyed by the column, every row would read
 * card 0 of the same window and get the same value — measured, before decks, a
 * `<mix>` branch's whole 40,000 rows came out as one diagnosis. Drawn from the
 * row's own stream, the key is the row's, and a deck dealt once is an exactly
 * weighted pick.
 */
export function layoutDraws(
  ctx: SequenceBuildContext,
  count: number,
  prng: () => number,
): { seed: string; streamId: string } {
  const keyed = ctx.perRow === true && count === 1 ? undefined : keyedDraws(ctx);
  // An sfc32 draw is a 32-bit integer over 2^32, so this is that integer exactly.
  return keyed ?? { seed: String(Math.floor(prng() * 2 ** 32)), streamId: '#drawn' };
}

/**
 * Whether a layout over `count` positions of this build is dealt whole-run.
 *
 * Only inside a uniq (`ctx.wholeRun`), and never for a ONE-ROW build: a row built
 * on its own — a keyed `<mix>` branch, a redraw — is a pick, and a whole-run deck
 * of one card would hand every such row the largest share.
 */
export function dealsWholeRun(ctx: SequenceBuildContext, count: number): boolean {
  return ctx.wholeRun === true && !(ctx.perRow === true && count === 1);
}

/**
 * Each position's index in population ORDER, 0 … count − 1: the rank of its
 * population index among all of them. A whole-run deck has exactly `count` cards,
 * so it is read at these rather than at the population indices themselves, which
 * skip numbers wherever a windowed parent's last window was only partly dealt.
 * Under a whole-run parent the population indices already are 0 … count − 1, and
 * this returns them unchanged — the numbers the streaming engine reads there.
 */
export function denseIndexes(pops: readonly number[]): number[] {
  const order = pops.map((_, i) => i).sort((x, y) => (pops[x] ?? 0) - (pops[y] ?? 0) || x - y);
  const out = new Array<number>(pops.length);
  order.forEach((position, rank) => {
    out[position] = rank;
  });
  return out;
}

/**
 * The deck a layout over `count` positions deals from, and the index each
 * position reads it at.
 *
 * Windowed, at the population index, everywhere but inside a uniq; there,
 * whole-run over the positions, at their dense index (see `dealsWholeRun`).
 * A listed column, a `<mix>` and a number's length groups take their deck from
 * here, so each has one road whichever kind it gets. Three layouts stay windowed
 * even inside a uniq: a weighted choice inside an advanced_regex, whose rows are
 * known only as the pattern is walked, and repeat lengths and exact quantile
 * sweeps, which are not converted yet.
 */
export function layoutDeal(
  ctx: SequenceBuildContext,
  count: number,
  weights: readonly number[],
  draws: { seed: string; streamId: string },
): { deck: Deck; at: (position: number) => number } {
  if (!dealsWholeRun(ctx, count)) {
    return {
      deck: deckOf(weights, permuteKey(draws.seed, draws.streamId)),
      at: (i) => popIndex(ctx, i),
    };
  }
  const dense = ctx.pops ? denseIndexes(ctx.pops) : undefined;
  return {
    deck: deckForWholeRun(count, weights, draws.seed, draws.streamId),
    at: dense ? (i) => dense[i] ?? i : (i) => i,
  };
}

/**
 * A list of values dealt from a deck, the way the streaming engine deals it.
 *
 * `weights` are the deck's integer weights — a mask's (`percentWeights`), a
 * pack's line counts, equal ones for a plain list. Row `i` gets the value its
 * population index is dealt (see `deck.ts`), so nothing here reads `count`
 * except to know how many positions to fill: a longer run deals the same cards
 * to the same rows and more after them.
 *
 * The rank each row got is remembered for any child that filters on this column:
 * it is the child's population index, and the streaming engine hands a child
 * exactly that number.
 */
export function exactTextLayout(
  values: readonly string[],
  weights: readonly number[],
  count: number,
  ctx: SequenceBuildContext,
  prng: () => number,
): string[] {
  if (count <= 0) return [];
  const draws = layoutDraws(ctx, count, prng);
  const { deck, at } = layoutDeal(ctx, count, weights, draws);
  // Only a column's own deck is remembered: a key drawn from the PRNG names no column.
  const layouts = draws.streamId === ctx.streamId ? ctx.layouts : undefined;
  const rankByRow = new Map<number, number>();
  const out = new Array<string>(count);
  for (let i = 0; i < count; i++) {
    const { v, r } = rankAt(deck, at(i));
    out[i] = values[v] ?? '';
    if (layouts) rankByRow.set(absoluteRow(ctx, i), r);
  }
  layouts?.set(draws.streamId, { values, rankByRow });
  return out;
}

/**
 * What a column's deck gave each row — kept so a child can be numbered the way
 * the streaming engine numbers it. See `orderedRows` in assemble.ts.
 */
export interface ExactLayout {
  readonly values: readonly string[];
  /** Each row's rank among the rows dealt the same value: its child's population index. */
  readonly rankByRow: ReadonlyMap<number, number>;
}
