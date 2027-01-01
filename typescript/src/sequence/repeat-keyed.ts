/**
 * `repeat=` built in memory the way the streaming engine builds it.
 *
 * A repeating column has two deals, not one. How MANY values a row keeps is
 * dealt from the lengths deck (`#replen`, see `repeatDeal`), by the row's number
 * in its group. What those values ARE then depends on the generator: a list
 * is dealt from a values deck over the slot space and read at the row's slots —
 * and so is a pack whose body keeps a share — while anything drawn takes one
 * seekable sub-stream per element, `#e0`, `#e1`, and so on, with whatever share
 * it declares dealt over the slots (`repeat-shares.ts`).
 *
 * Both halves are keyed by `(seed, streamId)` and mirror `stream-build.ts`. A
 * build with nothing to key by — an inline generator inside a pack body — is
 * handed a key drawn from its PRNG (see `layoutDraws`) and takes the same road.
 *
 * Every function here answers with the elements as they were drawn, a position at
 * a time and in order. What happens to them afterwards is in `modifiers.ts`.
 */

import { categoryAt, deckOf } from '../distribution/deck.js';
import { permuteKey } from '../prng/permute.js';
import { seekableGen, seekableUniforms } from '../prng/seekable.js';

import { buildGenValues } from './build.js';
import type { SequenceBuildContext } from './context.js';
import type { ColumnKey, RawList } from './modifiers.js';
import { laysOutBody } from './pack-redraw.js';
import { absoluteRow, listedValues } from './per-row.js';
import { walkedElements } from './sequential.js';
import { elementWalks, lengthGroupAt } from './repeat-shares.js';
import { drawDistinct, repeatDeal, type RepeatSpec } from './repeat.js';
import type { GenSpec } from './types.js';

/** The same gen with `repeat` removed, so the per-element build cannot re-apply it. */
export function withoutRepeat(gen: GenSpec): GenSpec {
  const attrs: Record<string, string> = {};
  for (const [k, v] of Object.entries(gen.attrs)) if (k !== 'repeat') attrs[k] = v;
  return { ...gen, attrs };
}

/** What the lists of a column are drawn with. */
export interface ListRun {
  readonly count: number;
  readonly prng: () => number;
  readonly locale: string;
  readonly now: number;
  readonly ctx: SequenceBuildContext;
  /** The stream the column is laid out on; a walk in order never asks for it. */
  readonly keyOf: () => ColumnKey;
}

/** The lists of a repeating column; `gen` carries no modifier. */
export function drawnLists(
  gen: GenSpec,
  spec: RepeatSpec,
  run: ListRun,
): (position: number) => RawList {
  // order="sequential" with a fixed repeat: the row's values are decided by its
  // position, so there is nothing to lay out and nothing to draw.
  const walked = walkedElements(gen, spec, run.ctx.dataSources);
  if (walked) return (position) => ({ raws: walked(position) });
  // A listed column deals every element of every row from one deck and reads the
  // slots the length deck gave the row; anything drawn takes one sub-stream per
  // element. Which of the two is the streaming engine's own split.
  const listed = listedValues(gen, run.ctx, run.locale);
  if (listed) return listedLists(listed, spec, run);
  return listsOfBody(gen, spec, run) ?? listsOfDraws(gen, spec, run);
}

/**
 * A repeating column of DRAWN values: element k of a row comes off the row's
 * own `#e{k}` stream, so the row still resolves alone.
 */
function listsOfDraws(
  gen: GenSpec,
  spec: RepeatSpec,
  { locale, now, ctx, keyOf }: ListRun,
): (position: number) => RawList {
  const { seed, streamId } = keyOf();
  const deal = ctx.lengths ?? repeatDeal(spec, seed, streamId);
  const single = withoutRepeat(gen);
  const groupAt = lengthGroupAt(single, seed, streamId);
  const walks = elementWalks(single, ctx.regexMaxLength, seed, streamId);
  return (position) => {
    const row = absoluteRow(ctx, position);
    const { keep, start } = groupAt ? deal.at(position) : { keep: deal.keepAt(position), start: 0 };
    const elements = Array.from({ length: keep }, (_, k): GenSpec => {
      const held = gen.held?.[k];
      const walk = held?.walk ?? walks?.();
      const own = held?.gen ?? (groupAt ? groupAt(start + k) : single);
      if (walk) return { ...own, held: [{ walk, key: '' }] };
      return held ? { ...own, held: [held] } : own;
    });
    // `perRow` says what this call IS: one element of one row, off the
    // element's own stream. Without it the build below would take the
    // whole-column per-row path and redraw from the COLUMN's stream instead,
    // losing the `#e{k}` the streaming engine draws each element from.
    // The row and the element's stream travel with it, the way
    // `resolveGenValueAt` hands them over: a generator pack seeds its body from
    // them. Without them every element of every row seeded the body alike, and
    // a list inside the pack — laid out over its one row — gave the same value
    // each time: `common.internet.email` repeated on one domain word.
    const again = (k: number, suffix: string): string => {
      const element = `${streamId}#e${String(k)}${suffix}`;
      const oneRow = {
        ...ctx,
        perRow: true,
        rows: [row],
        columnSeed: seed,
        columnStreamId: element,
      };
      const draw = seekableGen(seed, element, row);
      return buildGenValues(elements[k] ?? single, 1, draw, locale, now, oneRow)[0] ?? '';
    };
    return { raws: elements.map((_, k) => again(k, '')), again };
  };
}

/**
 * A repeating column of LISTED values: the values deck is dealt over the slot
 * space, and a row reads the slots its length deal gave it.
 */
function listedLists(
  { values, weights }: { readonly values: readonly string[]; readonly weights: readonly number[] },
  spec: RepeatSpec,
  { ctx, keyOf }: ListRun,
): (position: number) => RawList {
  const { seed, streamId } = keyOf();
  const deal = ctx.lengths ?? repeatDeal(spec, seed, streamId);
  const deck = deckOf(weights, permuteKey(seed, streamId));
  return (position) => {
    // `distinct` leaves the deck behind: a row that must not repeat itself has to
    // CHOOSE from the pool, and a choice cannot be read off a dealt slot. One
    // uniform per pick, off the row's own stream, with the budget fixed at the
    // maximum length so the row still resolves alone.
    if (spec.distinct) {
      const row = absoluteRow(ctx, position);
      const draws = seekableUniforms(seed, `${streamId}#dist`, row, spec.max);
      let k = 0;
      const raws = drawDistinct(
        values,
        weights,
        deal.keepAt(position),
        () => draws[k++] ?? 1,
        () => 'the value list',
      );
      return { raws };
    }
    const { keep, start } = deal.at(position);
    return {
      raws: Array.from({ length: keep }, (_, k) => values[categoryAt(deck, start + k)] ?? ''),
    };
  };
}

/**
 * A repeating column over a pack whose BODY keeps a share of its own: the body is built over the
 * slots, one cell per element, and a row reads the slots its length deal gave it. Built an element
 * at a time, the share came down to chance. Undefined for any other gen, and under
 * `distinct="true"`, where a cell chooses its values rather than being dealt them.
 */
function listsOfBody(
  gen: GenSpec,
  spec: RepeatSpec,
  { count, prng, locale, now, ctx, keyOf }: ListRun,
): ((position: number) => RawList) | undefined {
  // A cell drawn again keeps the slots its elements were dealt; see `heldElements`.
  const body = gen.held?.some((element) => element.body) === true;
  if (body || !laysOutBody(gen, ctx.packs, locale)) return undefined;
  const { seed, streamId } = keyOf();
  const deal = ctx.lengths ?? repeatDeal(spec, seed, streamId);
  const last = count > 0 ? deal.at(count - 1) : { keep: 0, start: 0 };
  // The column's own build over the slots, not a row's: the body lays its shares out over them.
  const overSlots = {
    ...ctx,
    seed,
    streamId,
    columnSeed: undefined,
    columnStreamId: undefined,
    perRow: false,
    rows: undefined,
  };
  const slots = last.start + last.keep;
  const single = withoutRepeat(gen);
  const cells = slots === 0 ? [] : buildGenValues(single, slots, prng, locale, now, overSlots);
  return (position) => {
    const { keep, start } = deal.at(position);
    return { raws: cells.slice(start, start + keep) };
  };
}
