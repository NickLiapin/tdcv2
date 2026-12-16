/**
 * A `<mix>` built in memory, dealt exactly as the streaming engine deals it.
 *
 * The mirror of `stream-mix.ts`, and deliberately so: a mix deals its case from a
 * deck keyed by the column (see `deck.ts`), then assembles that case's body. Both
 * halves are keyed by `(seed, streamId)`, so the two engines put the same case on
 * the same row and draw the same body for it.
 *
 * The one thing to keep straight is which index is which. A row has two numbers
 * here:
 *   - its POPULATION index in the mix's domain — the row itself for a mix over
 *     the whole run, its rank in a parent's deck under a filter — which is what
 *     the mix's own deck is dealt by;
 *   - its ROW, the absolute index in the run, which is what a per-row draw keys on.
 * A case's body sees a domain of its own, where each row's population index is its
 * rank among the rows dealt that case — exactly what the streaming engine's
 * `popIndexAt` hands it — and the rows stay in row order.
 */

import { percentWeights, rankAt } from '../distribution/deck.js';

import { caseDataReader } from '../processor/interpolate.js';
import { buildGenValues } from './build.js';
import type { SequenceBuildContext } from './context.js';

import { absoluteRow, layoutDeal, layoutDraws, popIndex, withRows } from './per-row.js';
import type { CaseSpec, MixSpec } from './types.js';
import { buildNestedSwitchValues } from './switch-build.js';

/** The rows a mix (or one of its cases) covers, in row order, with their population indices. */
export interface MixDomain {
  readonly rows: readonly number[];
  readonly pops: readonly number[];
}

/**
 * Deal each position of a domain a case. Returns, per case, the positions it was
 * dealt and the rank each holds among them — its population index inside the case.
 * Inside a uniq the deck is whole-run over the domain (see `layoutDeal`).
 */
function dealCases(
  mixSpec: MixSpec,
  pops: readonly number[],
  draws: { seed: string; streamId: string },
  ctx: SequenceBuildContext,
  flagsOut: boolean[] | undefined,
): { positions: number[]; ranks: number[] }[] {
  const cases = mixSpec.cases;
  const { deck, at } = layoutDeal(
    { ...ctx, pops },
    pops.length,
    percentWeights(mixSpec.attrs['percent'], cases.length),
    draws,
  );
  const dealt = cases.map(() => ({ positions: [] as number[], ranks: [] as number[] }));
  for (let i = 0; i < pops.length; i++) {
    const { v, r } = rankAt(deck, at(i));
    dealt[v]?.positions.push(i);
    dealt[v]?.ranks.push(r);
    // The label reads the same deal the value did, so the two cannot disagree on
    // a row — that is the point of a ground-truth column.
    if (flagsOut) flagsOut[i] = cases[v]?.anomaly === true;
  }
  return dealt;
}

/** Build a mix over `domain`, returning one value per position in it. */
function buildKeyedMixValues(
  mixSpec: MixSpec,
  domain: MixDomain,
  seed: string,
  streamId: string,
  prng: () => number,
  locale: string,
  now: number,
  ctx: SequenceBuildContext,
  flagsOut?: boolean[],
): string[] {
  const out = new Array<string>(domain.rows.length).fill('');
  const dealt = dealCases(mixSpec, domain.pops, { seed, streamId }, ctx, flagsOut);
  mixSpec.cases.forEach((caseSpec, c) => {
    const { positions, ranks } = dealt[c] ?? { positions: [], ranks: [] };
    if (positions.length === 0) return;
    const rows = positions.map((i) => domain.rows[i] ?? i);
    const values = buildKeyedCaseValues(
      caseSpec,
      { rows, pops: ranks },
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
  domain: MixDomain,
  seed: string,
  streamId: string,
  prng: () => number,
  locale: string,
  now: number,
  ctx: SequenceBuildContext,
): string[] {
  const { rows, pops } = domain;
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
      values = buildGenValues(part.gen, size, prng, locale, now, withRows(ctx, id, rows, pops));
    } else if (part.kind === 'mix') {
      values = buildKeyedMixValues(part.mixSpec, domain, seed, id, prng, locale, now, ctx);
    } else {
      // A nested <switch> reads its subject over the rows of the case it sits
      // in, so it gets the same withRows context a gen part gets.
      values = buildNestedSwitchValues(
        part.switchSpec,
        size,
        prng,
        locale,
        now,
        withRows(ctx, id, rows, pops),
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
  const positions = Array.from({ length: count }, (_, i) => i);
  // Named and seeded, this mix is dealt exactly as the streaming engine deals it.
  // Without a name of its own — an inline mix inside a pack generator body — or
  // building one row, the deck is keyed by a draw and the cases are built the way
  // a nameless body is (see `layoutDraws`).
  const draws = layoutDraws(ctx, count, prng);
  if (draws.streamId === ctx.streamId) {
    return buildKeyedMixValues(
      mixSpec,
      {
        rows: positions.map((i) => absoluteRow(ctx, i)),
        pops: positions.map((i) => popIndex(ctx, i)),
      },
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
  const dealt = dealCases(
    mixSpec,
    positions.map((i) => popIndex(ctx, i)),
    draws,
    ctx,
    flagsOut,
  );
  cases.forEach((currentCase, c) => {
    const indexes = dealt[c]?.positions ?? [];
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
