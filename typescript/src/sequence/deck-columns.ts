/**
 * In-memory columns whose value for a row is DEALT rather than drawn — a counter,
 * a number's length group — built the way the streaming engine resolves the same
 * cell, so both engines write the same bytes.
 *
 * They live here, not in build.ts, because build.ts is at its size ceiling and
 * these are the deck's consumers, not the builder's control flow.
 */

import { categoryAt, percentWeights } from '../distribution/deck.js';
import {
  type AdvancedRegexNode,
  generateInto,
  parseAdvancedRegex,
  type GenerateRow,
} from '../generators/advanced-regex.js';
import { counterOf, counterTextAt } from '../generators/counter.js';
import type { NumberLengthChoice } from '../generators/number.js';
import { parseRegexMaxLength } from '../generators/regex.js';
import { seekableGen } from '../prng/seekable.js';
import type { GeneratorBody } from '../data-pack/generator.js';
import { paramOverrides, runGenerator, type SequenceBuildOptions } from './build.js';
import type { SequenceBuildContext } from './context.js';
import { absoluteRow, keyedDraws, layoutDeck, layoutDraws } from './per-row.js';
import { choiceDealer } from './repeat-shares.js';
import { pinLength, wholeColumnPackBody } from './stream-weighted.js';
import type { CellInstant, GenSpec } from './types.js';

/**
 * An `increment`/`decrement` column. Inside a group it counts the group's rows as
 * they stand in the file, on every engine.
 */
export function counterValues(gen: GenSpec, count: number): string[] {
  const counter = counterOf(gen);
  return Array.from({ length: count }, (_, i) => counterTextAt(counter, i));
}

/**
 * Builds one value of a gen for one row — the caller's own `buildGenValues`,
 * handed in so this module does not import the builder it is part of.
 */
export type OneValue = (gen: GenSpec, prng: () => number, ctx: SequenceBuildContext) => string;

/**
 * `<gen type="number" length="2,10-12" percent="85,15">`: the length GROUP is
 * dealt from a deck, the digits are the row's own draw.
 *
 * The deck is keyed by `${streamId}#lenpct` and read at the row's number in its
 * group, exactly as the streaming engine reads it; the digits come from the row's
 * seekable stream through the same one-row build the streaming engine runs on
 * the gen pinned to that group. Without a column of its own (an inline build), the
 * key comes from the PRNG and the digits follow it in order.
 *
 * The digits come back bare: `anomaly=`, `missing=`, `mask=` and `case=` are the caller's,
 * applied once over the column (see `pinLength`).
 */
export function numberLengthValues(
  gen: GenSpec,
  lengths: readonly NumberLengthChoice[],
  count: number,
  prng: () => number,
  ctx: SequenceBuildContext,
  one: OneValue,
): string[] {
  const draws = layoutDraws(ctx, count, prng);
  const deck = layoutDeck(ctx, count, percentWeights(gen.attrs['percent'], lengths.length), {
    seed: draws.seed,
    streamId: `${draws.streamId}#lenpct`,
  });
  const keyed = draws.streamId === ctx.streamId && ctx.seed !== undefined;
  const out = new Array<string>(count);
  for (let i = 0; i < count; i++) {
    const group = lengths[categoryAt(deck, i)];
    if (!group) continue;
    const row = absoluteRow(ctx, i);
    out[i] = keyed
      ? one(pinLength(gen, group), seekableGen(draws.seed, draws.streamId, row), {
          ...ctx,
          rows: [row],
          perRow: true,
        })
      : one(pinLength(gen, group), prng, { ...ctx, perRow: true });
  }
  return out;
}

/**
 * An `advanced_regex` column, walked one row at a time in row order.
 *
 * Every draw a row makes comes from its own seekable stream, and every weighted choice
 * `(?%{70:RU;30:US})` keeps a deck of its own, keyed `${streamId}#arx<k>` with `k` the choice's
 * place in the pattern, and deals its next card to the next row that REACHES it. Which rows reach
 * a choice nested under another, or under a repeat, is decided by the rows before them — never by
 * the rows after — so a longer run deals the same branches to the same rows and its shares are
 * exact in every full window of the rows that reached the choice.
 *
 * An element of a repeating column is dealt its branches by the column (see `elementWalks`), and a
 * cell drawn again keeps the ones it was dealt (`GenSpec.held`). Any other one-row build, or one without a column of its own, walks its rows as one bucket and deals
 * each choice from a deck keyed by a draw (see `generateWeightedChoice`).
 */
export function advancedRegexColumn(
  gen: GenSpec,
  count: number,
  prng: () => number,
  ctx: SequenceBuildContext,
): string[] {
  const walk = gen.held?.[0]?.walk;
  if (walk) return [walk.draw(prng)];
  const program = parseAdvancedRegex(
    gen.attrs['value'] ?? '',
    parseRegexMaxLength(gen.attrs['regex_max_length'] ?? ctx.regexMaxLength),
  );
  const rows: GenerateRow[] = Array.from({ length: count }, () => ({ out: '', captures: [] }));
  dealAdvancedRegexRows(program.root, rows, prng, ctx);
  return rows.map((row) => row.out);
}

/**
 * Fills `rows` the way `advancedRegexColumn` deals them. Exported so a `uniq="true"` column plans
 * from exactly the values the plain column would have written, and redraws only the rows whose
 * values repeat.
 */
export function dealAdvancedRegexRows(
  root: AdvancedRegexNode,
  rows: GenerateRow[],
  prng: () => number,
  ctx: SequenceBuildContext,
): void {
  const keyed = ctx.perRow === true && rows.length === 1 ? undefined : keyedDraws(ctx);
  if (!keyed) {
    generateInto(root, rows, prng);
    return;
  }
  const deal = choiceDealer(root, keyed.seed, keyed.streamId);
  rows.forEach((row, i) => {
    const draw = seekableGen(keyed.seed, keyed.streamId, absoluteRow(ctx, i));
    generateInto(root, [row], draw, deal);
  });
}

/**
 * A pack generator's BODY, built for a column: one value per position. The streaming
 * engine resolves a body's own sequences at the cell's number in its group, which is
 * the position here.
 *
 * A body that is one `<gen>` is built as the one-sequence body the streaming
 * engine builds from it (`wholeColumnPackBody`), so its layout is keyed the same.
 *
 * The body gets a SEED and a stream identity, like every other sequence. Without them its inner
 * sequences keyed their draws off the empty string and took their tie-breaks from the shared
 * sequential prng: a weighted pack column moved when an unrelated sequence was added in front of
 * it, and a pack nested in the body answered every row alike.
 *
 * The ROW is part of the salt when the body is built for one row, and that is not a detail. A pack
 * that does not need the whole column is built per row at `count = 1`; handed a column-wide seed,
 * the body's own exact-layout machinery plans one slot and gives it to one value, so every row
 * draws the same: `usa.finance.aba_routing` came out as six numbers all starting `27`, where its
 * 37-value prefix list should vary. A body planned over the whole column has no row to salt with
 * and gets the column's seed, which is what makes it identical on all three engines — which is why
 * `perRow` is in the test and not `count === 1` alone: a column-wide build may happen to hold one
 * row, in a run of `count="1"`, and is not a build of one.
 */
export function packBodyValues(
  gen: GenSpec,
  body: GeneratorBody,
  count: number,
  prng: () => number,
  locale: string,
  now: number,
  ctx: SequenceBuildContext,
  instantsOut?: CellInstant[],
): string[] {
  const only =
    ctx.perRow === true && count === 1 && ctx.rows?.length === 1 ? ctx.rows[0] : undefined;
  // The streaming path carries the column's identity under its own names, because setting
  // `seed`/`streamId` on a one-row context would switch on whole-column layouts inside it.
  const seed = `${ctx.columnSeed ?? ctx.seed ?? ''}|${ctx.columnStreamId ?? ctx.streamId ?? ''}`;
  const whole = body.kind === 'single' ? wholeColumnPackBody(gen, ctx.packs, locale) : undefined;
  const parts = whole ? { kind: 'composed' as const, ...whole } : body;
  const options: SequenceBuildOptions = {
    regexMaxLength: ctx.regexMaxLength,
    dataSources: ctx.dataSources,
    packs: ctx.packs,
    overrides: paramOverrides(gen.attrs),
    seed: only === undefined ? seed : `${seed}|${String(only)}`,
    // The row is already in the seed, and a body that planned per row on top of that would draw
    // from a different stream than the salt intends.
    perRow: ctx.perRow,
    // The body's `_total` and `_last` speak for the run, however few rows it is built over.
    runTotal: ctx.total ?? count,
  };
  return runGenerator(parts, count, prng, locale, now, options, instantsOut);
}
