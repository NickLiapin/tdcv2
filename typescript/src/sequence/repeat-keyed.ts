/**
 * `repeat=` built in memory the way the streaming engine builds it.
 *
 * A repeating column has two deals, not one. How MANY values a row keeps is
 * dealt from the lengths deck (`#replen`, see `repeatDeal`), by the row's own
 * population index. What those values ARE then depends on the generator: a list
 * is dealt from a values deck over the slot space and read at the row's slots,
 * while anything drawn takes one seekable sub-stream per element, `#e0`, `#e1`,
 * and so on.
 *
 * Both halves are keyed by `(seed, streamId)` and mirror `stream-build.ts`. A
 * build with nothing to key by — an inline generator inside a pack body — is
 * handed a key drawn from its PRNG (see `layoutDraws`) and takes the same road.
 */

import { categoryAt, deckOf } from '../distribution/deck.js';
import { permuteKey } from '../prng/permute.js';
import { seekableGen, seekableUniforms } from '../prng/seekable.js';

import { buildGenValues } from './build.js';
import { elementFlag, elementModifier } from './build-elements.js';
import type { SequenceBuildContext } from './context.js';
import { absoluteRow, layoutDraws, popIndex } from './per-row.js';
import { walkedElements } from './sequential.js';
import { redrawUntilFresh } from './repeat-distinct.js';
import { drawDistinct, joinParts, repeatDeal, type RepeatSpec } from './repeat.js';
import type { GenSpec } from './types.js';

/** The same gen with `repeat` removed, so the per-element build cannot re-apply it. */
export function withoutRepeat(gen: GenSpec): GenSpec {
  const attrs: Record<string, string> = {};
  for (const [k, v] of Object.entries(gen.attrs)) if (k !== 'repeat') attrs[k] = v;
  return { ...gen, attrs };
}

/**
 * A repeating column of DRAWN values: element k of a row comes off the row's
 * own `#e{k}` stream, so the row still resolves alone.
 */
export function buildKeyedRepeatDraws(
  gen: GenSpec,
  spec: RepeatSpec,
  count: number,
  locale: string,
  now: number,
  ctx: SequenceBuildContext,
  seed: string,
  streamId: string,
  flagTextOut?: string[],
): string[] {
  const deal = repeatDeal(spec, seed, streamId);
  const single = withoutRepeat(gen);
  const out = new Array<string>(count);
  for (let i = 0; i < count; i++) {
    const row = absoluteRow(ctx, i);
    const { keep } = deal.at(popIndex(ctx, i));
    const parts: string[] = [];
    const marks: string[] = [];
    for (let k = 0; k < keep; k++) {
      const flags: string[] | undefined = flagTextOut ? [] : undefined;
      // A drawn generator has no pool to draw down, so `distinct` is rejection
      // sampling on fresh sub-streams — the shared helper, so this engine and
      // the streaming one run the identical loop over identical stream ids.
      // `perRow` says what this call IS: one element of one row, off the
      // element's own stream. Without it the build below would take the
      // whole-column per-row path and redraw from the COLUMN's stream instead,
      // losing the `#e{k}` the streaming engine draws each element from.
      // The row and the element's stream travel with it, the way
      // `resolveGenValueAt` hands them over: a generator pack seeds its body from
      // them. Without them every element of every row seeded the body alike, and
      // a list inside the pack — laid out over its one row — gave the same value
      // each time: `common.internet.email` repeated on one domain word.
      // `pops` goes for the same reason `rows` is narrowed: under `parent=` the subset's
      // population indices rode along, and a pack body built for this one row read the
      // FIRST of them — every element answered for the subset's first row.
      const drawAt = (suffix: string): string => {
        const element = `${streamId}#e${String(k)}${suffix}`;
        const oneRow = {
          ...ctx,
          perRow: true,
          rows: [row],
          pops: undefined,
          columnSeed: seed,
          columnStreamId: element,
        };
        const draw = seekableGen(seed, element, row);
        return buildGenValues(single, 1, draw, locale, now, oneRow, flags)[0] ?? '';
      };
      const value = spec.distinct ? redrawUntilFresh(parts, gen.type, drawAt) : drawAt('');
      parts.push(value);
      if (flags) marks.push(flags[0] ?? 'false');
    }
    out[i] = joinParts(parts, spec);
    // A parallel list of true/false, never a running total — accumulating it
    // would mean nothing — so it joins with the separator alone.
    if (flagTextOut) flagTextOut[i] = marks.join(spec.separator);
  }
  return out;
}

/**
 * A fixed `repeat="N"` riding `order="sequential"`, on the in-memory engine. Each element takes
 * `missing=`, `anomaly=` and the formatting layer on its own and is labelled on its own, off the
 * same `#miss`/`#anom` draws the streaming engine reads. The walk used to be returned joined and
 * untouched: every modifier was ignored here, while the streaming engine blanked or re-cased the
 * whole cell and never spiked it.
 */
export function buildWalkedRepeat(
  gen: GenSpec,
  spec: RepeatSpec,
  count: number,
  ctx: SequenceBuildContext,
  prng: () => number,
  flagTextOut?: string[],
): string[] | undefined {
  const elementsAt = walkedElements(gen, spec, ctx.dataSources);
  if (!elementsAt) return undefined;
  const plain = (i: number): string[] => elementsAt(popIndex(ctx, i));
  const probe = elementModifier(gen, spec, '', '');
  const wantsFlag = flagTextOut !== undefined && elementFlag(gen, spec, '', '') !== undefined;
  // Nothing to apply: no draw is taken, so a walk without modifiers is exactly what it was.
  if (!probe && !wantsFlag)
    return Array.from({ length: count }, (_, i) => joinParts(plain(i), spec));
  const { seed, streamId } = layoutDraws(ctx, count, prng);
  const modify = elementModifier(gen, spec, seed, streamId);
  const flag = flagTextOut ? elementFlag(gen, spec, seed, streamId) : undefined;
  const out = new Array<string>(count);
  for (let i = 0; i < count; i++) {
    const row = absoluteRow(ctx, i);
    const raws = plain(i);
    out[i] = joinParts(modify ? raws.map((raw, k) => modify(row, raw, k)) : raws, spec);
    if (flagTextOut && flag) {
      flagTextOut[i] = raws.map((raw, k) => String(flag.at(row, raw, k))).join(spec.separator);
    }
  }
  return out;
}

/**
 * A repeating column of LISTED values: the values deck is dealt over the slot
 * space, and a row reads the slots its length deal gave it.
 */
export function buildKeyedRepeatLayout(
  spec: RepeatSpec,
  listed: { readonly values: readonly string[]; readonly weights: readonly number[] },
  count: number,
  ctx: SequenceBuildContext,
  seed: string,
  streamId: string,
  gen: GenSpec,
  flagTextOut?: string[],
): string[] {
  const { values, weights } = listed;
  const modify = elementModifier(gen, spec, seed, streamId);
  // The label of each element, parallel to the values, exactly as a drawn repeat labels its
  // own: this path used to leave the flag column empty.
  const flag = flagTextOut ? elementFlag(gen, spec, seed, streamId) : undefined;
  const deal = repeatDeal(spec, seed, streamId);
  const deck = deckOf(weights, permuteKey(seed, streamId));

  // `distinct` leaves the deck behind: a row that must not repeat itself has to
  // CHOOSE from the pool, and a choice cannot be read off a dealt slot. One
  // uniform per pick, off the row's own stream, with the budget fixed at the
  // maximum length so the row still resolves alone.
  const distinctAt = spec.distinct
    ? keyedElementUniforms(seed, streamId, '#dist', spec.max)
    : undefined;

  const out = new Array<string>(count);
  for (let i = 0; i < count; i++) {
    const row = absoluteRow(ctx, i);
    const { keep, start } = deal.at(popIndex(ctx, i));
    let raws: string[];
    if (distinctAt) {
      let k = 0;
      raws = drawDistinct(
        values,
        weights,
        keep,
        () => distinctAt(row, k++),
        () => 'the value list',
      );
    } else {
      raws = [];
      for (let k = 0; k < keep; k++) raws.push(values[categoryAt(deck, start + k)] ?? '');
    }
    out[i] = joinParts(modify ? raws.map((raw, k) => modify(row, raw, k)) : raws, spec);
    if (flagTextOut && flag) {
      flagTextOut[i] = raws.map((raw, k) => String(flag.at(row, raw, k))).join(spec.separator);
    }
  }
  return out;
}

/**
 * The `anomaly=`/`missing=`/`mask=` modifier for a repeating LISTED column.
 *
 * One draw per element, pulled a whole row at a time off the `#anom` and
 * `#miss` streams — the budget is the row's maximum length, so which uniform
 * element k gets does not depend on how long its row turned out to be.
 */
export function keyedElementUniforms(
  seed: string,
  streamId: string,
  purpose: string,
  budget: number,
): (row: number, k: number) => number {
  let cachedRow = -1;
  let draws: number[] = [];
  return (row, k) => {
    if (cachedRow !== row) {
      cachedRow = row;
      draws = seekableUniforms(seed, `${streamId}${purpose}`, row, budget);
    }
    return draws[k] ?? 1;
  };
}
