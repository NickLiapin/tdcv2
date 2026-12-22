/**
 * A `<mix>` built in memory, dealt exactly as the streaming engine deals it.
 *
 * The mirror of `stream-mix.ts`, and deliberately so: a mix deals its case from a
 * deck keyed by the column (see `deck.ts`), then assembles that case's body. Both
 * halves are keyed by `(seed, streamId)`, so the two engines put the same case on
 * the same row and draw the same body for it.
 *
 * A case's body is built over the rows dealt that case, in the order of the file:
 * a row's place among them is its number in the case, which the streaming engine
 * counts to the same value, and its absolute index is what a per-row draw keys on.
 */

import { categoryAt, percentWeights } from '../distribution/deck.js';

import { caseDataReader } from '../processor/interpolate.js';
import { buildGenValues } from './build.js';
import type { SequenceBuildContext } from './context.js';

import { absoluteRow, layoutDeck, layoutDraws, withRows } from './per-row.js';
import type { CaseSpec, MixSpec } from './types.js';
import { buildNestedSwitchValues } from './switch-build.js';

/**
 * Deal each of `count` positions a case, and list the positions each case got.
 * Inside a uniq the deck is whole-run over the positions (see `layoutDeck`).
 */
function dealCases(
  mixSpec: MixSpec,
  count: number,
  draws: { seed: string; streamId: string },
  ctx: SequenceBuildContext,
  flagsOut: boolean[] | undefined,
): number[][] {
  const { cases } = mixSpec;
  const deck = layoutDeck(
    ctx,
    count,
    percentWeights(mixSpec.attrs['percent'], cases.length),
    draws,
  );
  const dealt = cases.map((): number[] => []);
  for (let i = 0; i < count; i++) {
    const c = categoryAt(deck, i);
    dealt[c]?.push(i);
    // The label reads the same deal the value did, so the two cannot disagree on
    // a row — that is the point of a ground-truth column.
    if (flagsOut) flagsOut[i] = cases[c]?.anomaly === true;
  }
  return dealt;
}

/** Build a mix over `mixRows`, returning one value per row of them. */
function buildKeyedMixValues(
  mixSpec: MixSpec,
  mixRows: readonly number[],
  seed: string,
  streamId: string,
  prng: () => number,
  locale: string,
  now: number,
  ctx: SequenceBuildContext,
  flagsOut?: boolean[],
): string[] {
  const out = new Array<string>(mixRows.length).fill('');
  const dealt = dealCases(mixSpec, mixRows.length, { seed, streamId }, ctx, flagsOut);
  mixSpec.cases.forEach((caseSpec, c) => {
    const positions = dealt[c] ?? [];
    if (positions.length === 0) return;
    const values = buildKeyedCaseValues(
      caseSpec,
      positions.map((i) => mixRows[i] ?? i),
      seed,
      `${streamId}#c${String(c)}`,
      prng,
      locale,
      now,
      ctx,
    );
    positions.forEach((position, local) => {
      out[position] = values[local] ?? '';
    });
  });
  return out;
}

/** Assemble one `<case>`'s parts over the rows that case was given. */
function buildKeyedCaseValues(
  caseSpec: CaseSpec,
  rows: readonly number[],
  seed: string,
  streamId: string,
  prng: () => number,
  locale: string,
  now: number,
  ctx: SequenceBuildContext,
): string[] {
  const size = rows.length;
  const out = new Array<string>(size).fill('');
  // Parts are numbered among ALL of them, literals included — the streaming
  // engine numbers them off the same array, and a different count here would
  // key the same part under a different name.
  caseSpec.parts.forEach((part, p) => {
    const id = `${streamId}#p${String(p)}`;
    let values: readonly string[];
    if (part.kind === 'data') {
      values = dataPartValues(part.text, ctx, size, (i) => rows[i] ?? i);
    } else if (part.kind === 'gen') {
      values = buildGenValues(part.gen, size, prng, locale, now, withRows(ctx, id, rows));
    } else if (part.kind === 'mix') {
      values = buildKeyedMixValues(part.mixSpec, rows, seed, id, prng, locale, now, ctx);
    } else {
      // A nested <switch> reads its subject over the rows of the case it sits
      // in, so it gets the same withRows context a gen part gets.
      values = buildNestedSwitchValues(
        part.switchSpec,
        size,
        prng,
        locale,
        now,
        withRows(ctx, id, rows),
      );
    }
    for (let i = 0; i < size; i++) out[i] = `${out[i] ?? ''}${values[i] ?? ''}`;
  });
  return out;
}

/**
 * `flagsOut`, when given, records for each row whether the case selected for it
 * carries `anomaly="true"` — the ground-truth label behind `<mix flag="NAME">`.
 * It reflects the SELECTION, so the label and the value can never disagree.
 */
export function buildMixValues(
  mixSpec: MixSpec,
  count: number,
  prng: () => number,
  locale: string,
  now: number,
  ctx: SequenceBuildContext,
  flagsOut?: boolean[],
): string[] {
  if (count === 0) return [];
  const cases = mixSpec.cases;
  if (cases.length === 0) {
    if (flagsOut) for (let i = 0; i < count; i++) flagsOut[i] = false;
    return new Array<string>(count).fill('');
  }
  // Named and seeded, this mix is dealt exactly as the streaming engine deals it.
  // Without a name of its own — an inline mix inside a pack generator body — or
  // building one row, the deck is keyed by a draw and the cases are built the way
  // a nameless body is (see `layoutDraws`).
  const draws = layoutDraws(ctx, count, prng);
  if (draws.streamId === ctx.streamId) {
    return buildKeyedMixValues(
      mixSpec,
      Array.from({ length: count }, (_, i) => absoluteRow(ctx, i)),
      draws.seed,
      draws.streamId,
      prng,
      locale,
      now,
      ctx,
      flagsOut,
    );
  }

  const out = new Array<string>(count).fill('');
  const dealt = dealCases(mixSpec, count, draws, ctx, flagsOut);
  cases.forEach((currentCase, c) => {
    const indexes = dealt[c] ?? [];
    if (indexes.length === 0) return;
    const caseValues = buildCaseValues(currentCase, indexes.length, prng, locale, now, ctx);
    indexes.forEach((targetIndex, i) => {
      out[targetIndex] = caseValues[i] ?? '';
    });
  });
  return out;
}

export function buildCaseValues(
  caseSpec: CaseSpec,
  count: number,
  prng: () => number,
  locale: string,
  now: number,
  ctx: SequenceBuildContext,
): string[] {
  const out: string[] = new Array<string>(count).fill('');
  caseSpec.parts.forEach((part, p) => {
    // Each part draws on a stream of its own, numbered among ALL the parts —
    // literals included, because the streaming engine numbers them off the same
    // array. A case with no column name of its own (an inline mix inside a pack
    // body) has nothing to key by and keeps the context as it found it.
    const partCtx =
      ctx.streamId === undefined ? ctx : { ...ctx, streamId: `${ctx.streamId}#p${String(p)}` };
    let values: readonly string[];
    if (part.kind === 'data') {
      values = dataPartValues(part.text, ctx, count, (i) => absoluteRow(ctx, i));
    } else if (part.kind === 'gen') {
      values = buildGenValues(part.gen, count, prng, locale, now, partCtx);
    } else if (part.kind === 'mix') {
      values = buildMixValues(part.mixSpec, count, prng, locale, now, partCtx);
    } else {
      values = buildNestedSwitchValues(part.switchSpec, count, prng, locale, now, partCtx);
    }

    for (let i = 0; i < count; i++) {
      out[i] = `${out[i] ?? ''}${values[i] ?? ''}`;
    }
  });
  return out;
}

/**
 * A `<data>` part of a case body: literal text, or the row's own columns.
 *
 * `${{Name}}` here reads the row this case is being built for — the same seam a
 * nested `<switch>` reads its subject through. That is the difference between it
 * and a `<gen type="template">` beside it: the generator draws a NEW value,
 * while a reference keeps the record coherent with what the row already holds.
 *
 * Text with no reference in it takes the same one filled array it always did.
 */
function dataPartValues(
  text: string,
  ctx: SequenceBuildContext,
  size: number,
  rowAt: (position: number) => number,
): string[] {
  const read = caseDataReader(text, ctx.inject, ctx.hasColumn, ctx.valueAt);
  if (!read) return new Array<string>(size).fill(text);
  return Array.from({ length: size }, (_, i) => read(rowAt(i)));
}
