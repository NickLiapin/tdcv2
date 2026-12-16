/**
 * In-memory columns whose value for a row is DEALT rather than drawn — a counter,
 * a number's length group — built the way the streaming engine resolves the same
 * cell, so both engines write the same bytes.
 *
 * They live here, not in build.ts, because build.ts is at its size ceiling and
 * these are the deck's consumers, not the builder's control flow.
 */

import { categoryAt, deckOf, percentWeights, type Deck } from '../distribution/deck.js';
import {
  type AdvancedRegexNode,
  generateInto,
  parseAdvancedRegex,
  weightedChoiceWeights,
  type GenerateRow,
  type WeightedChoiceNode,
} from '../generators/advanced-regex.js';
import { numberWeighted } from '../generators/advanced-regex-plan.js';
import type { NumberLengthChoice } from '../generators/number.js';
import { parseRegexMaxLength } from '../generators/regex.js';
import { permuteKey } from '../prng/permute.js';
import { seekableGen } from '../prng/seekable.js';
import type { GeneratorBody } from '../data-pack/generator.js';
import { runGenerator, type SequenceBuildOptions } from './build.js';
import type { SequenceBuildContext } from './context.js';
import { absoluteRow, keyedDraws, layoutDeal, layoutDraws, popIndex } from './per-row.js';
import { counterValueAt } from './stream-resolve.js';
import { pinLength, wholeColumnPackBody } from './stream-weighted.js';
import type { GenSpec } from './types.js';

/**
 * An `increment`/`decrement` column, counted by population index.
 *
 * Inside a subset the population index is the row's rank in the parent's deck,
 * which is what the streaming engine counts by too. A child's counter can skip a
 * number where the parent's last window is only partly dealt; it never renumbers
 * a row that was already written when the run grows.
 */
export function counterValues(gen: GenSpec, count: number, ctx: SequenceBuildContext): string[] {
  const kind = gen.type === 'decrement' ? 'decrement' : 'increment';
  const start = gen.attrs['value'] === undefined ? 0 : Number(gen.attrs['value']);
  const step = gen.attrs['step'] === undefined ? 1 : Number(gen.attrs['step']);
  return Array.from({ length: count }, (_, i) =>
    String(counterValueAt(kind, start, step, popIndex(ctx, i))),
  );
}

/**
 * Builds one value of a gen for one row — the caller's own `buildGenValues`,
 * handed in so this module does not import the builder it is part of.
 */
export type OneValue = (
  gen: GenSpec,
  prng: () => number,
  ctx: SequenceBuildContext,
  flagsOut?: string[],
) => string;

/**
 * `<gen type="number" length="2,10-12" percent="85,15">`: the length GROUP is
 * dealt from a deck, the digits are the row's own draw.
 *
 * The deck is keyed by `${streamId}#lenpct` and read at the row's population
 * index, exactly as the streaming engine reads it; the digits come from the row's
 * seekable stream through the same one-row build the streaming engine runs on
 * the gen pinned to that group. Without a column of its own (an inline build), the
 * key comes from the PRNG and the digits follow it in order.
 */
export function numberLengthValues(
  gen: GenSpec,
  lengths: readonly NumberLengthChoice[],
  count: number,
  prng: () => number,
  ctx: SequenceBuildContext,
  one: OneValue,
  flagTextOut?: string[],
): string[] {
  const draws = layoutDraws(ctx, count, prng);
  const { deck, at } = layoutDeal(
    ctx,
    count,
    percentWeights(gen.attrs['percent'], lengths.length),
    {
      seed: draws.seed,
      streamId: `${draws.streamId}#lenpct`,
    },
  );
  const keyed = draws.streamId === ctx.streamId && ctx.seed !== undefined;
  const out = new Array<string>(count);
  for (let i = 0; i < count; i++) {
    const group = lengths[categoryAt(deck, at(i))];
    if (!group) continue;
    const row = absoluteRow(ctx, i);
    const flags: string[] | undefined = flagTextOut ? [] : undefined;
    out[i] = keyed
      ? one(
          pinLength(gen, group),
          seekableGen(draws.seed, draws.streamId, row),
          { ...ctx, rows: [row], pops: undefined, perRow: true },
          flags,
        )
      : one(pinLength(gen, group), prng, { ...ctx, perRow: true }, flags);
    if (flagTextOut && flags) flagTextOut[i] = flags[0] ?? 'false';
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
 * A one-row build, or one without a column of its own, walks its rows as one bucket and deals
 * each choice from a deck keyed by a draw (see `generateWeightedChoice`).
 */
export function advancedRegexColumn(
  gen: GenSpec,
  count: number,
  prng: () => number,
  ctx: SequenceBuildContext,
): string[] {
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
  const ids = new Map<WeightedChoiceNode, number>();
  numberWeighted(root, ids);
  const decks = new Map<WeightedChoiceNode, { deck: Deck; reached: number }>();
  const deal = (node: WeightedChoiceNode): number => {
    let at = decks.get(node);
    if (!at) {
      const key = permuteKey(keyed.seed, `${keyed.streamId}#arx${String(ids.get(node) ?? 0)}`);
      at = { deck: deckOf(weightedChoiceWeights(node), key), reached: 0 };
      decks.set(node, at);
    }
    return categoryAt(at.deck, at.reached++);
  };
  rows.forEach((row, i) => {
    const draw = seekableGen(keyed.seed, keyed.streamId, absoluteRow(ctx, i));
    generateInto(root, [row], draw, deal);
  });
}

/**
 * A pack generator's BODY, built for a column: one value per position, read at the
 * position's population index.
 *
 * The streaming engine resolves a body's own sequences at the population index of
 * the cell it is asked for, so this builds the body over every index up to the
 * largest one the column reaches and reads each position's own. For a column over
 * the whole run that is just the run; under a filter it is the parent's ranks,
 * which is what keeps a body inside a `parent=` child or a `<mix>` case identical
 * on both engines and stable as the run grows.
 *
 * A body that is one `<gen>` is built as the one-sequence body the streaming
 * engine builds from it (`wholeColumnPackBody`), so its layout is keyed the same.
 */
export function packBodyValues(
  gen: GenSpec,
  body: GeneratorBody,
  count: number,
  prng: () => number,
  locale: string,
  now: number,
  ctx: SequenceBuildContext,
  options: SequenceBuildOptions,
): string[] {
  let span = count;
  if (ctx.pops) {
    span = 0;
    for (let i = 0; i < count; i++) span = Math.max(span, popIndex(ctx, i) + 1);
  }
  const whole = body.kind === 'single' ? wholeColumnPackBody(gen, ctx.packs, locale) : undefined;
  // The body's `_total` and `_last` speak for the run, whatever span it is built over.
  const built = runGenerator(
    whole ? { kind: 'composed', ...whole } : body,
    span,
    prng,
    locale,
    now,
    {
      ...options,
      runTotal: ctx.total ?? count,
    },
  );
  return ctx.pops ? Array.from({ length: count }, (_, i) => built[popIndex(ctx, i)] ?? '') : built;
}
