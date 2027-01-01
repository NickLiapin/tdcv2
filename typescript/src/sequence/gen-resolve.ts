/**
 * Per-row seekable resolution of an independent generator, for the streaming
 * engines. Extracted from build.ts (the in-RAM bulk builder) so that file stays
 * focused; these are the row-at-a-time twins the streaming layer calls.
 */

import { seekableGen } from '../prng/seekable.js';
import { buildGenValues, drawnList, streamCtx, type SequenceBuildOptions } from './build.js';
import type { SequenceBuildContext } from './context.js';
import type { RawList } from './modifiers.js';
import type { CellInstant, GenSpec } from './types.js';

/**
 * The context of the one-row build behind row `i` of a column — one definition, because the
 * value and its instant must come out of the SAME build.
 *
 * `rows: [i]` tells the build which ABSOLUTE row it is, so anything that reads a sibling
 * column — a distribution parameter written as an expression, a `missing_when=` condition —
 * asks for the right row rather than for row 0 every time.
 *
 * The column's identity travels beside it, under its OWN names. A pack generator seeds its
 * body from the column it is building, and the in-memory engine's one-row path has
 * `seed`/`streamId` to hand while this one does not — so without this the two engines
 * seeded the body differently.
 *
 * Not as `seed`/`streamId`, deliberately: setting those switches on every whole-column
 * layout inside a one-row build, which is not what a one-row build means. Measured — it
 * changed what a `<distinct>` redraw answered, and `<distinct>` has nothing to do with packs.
 */
function oneRowCtx(
  options: SequenceBuildOptions,
  i: number,
  seed: string,
  streamId: string,
): SequenceBuildContext {
  return { ...streamCtx(options), rows: [i], columnSeed: seed, columnStreamId: streamId };
}

/**
 * Resolve one value of an independent gen at row `i` off a seekable per-row
 * PRNG draw. Reuses all generator logic (number ranges, dates, regex, symbols,
 * template/data-list picks) so nothing is duplicated in the streaming layer.
 * Not for counters (those depend on `i` directly — resolve them separately).
 */
export function resolveGenValueAt(
  gen: GenSpec,
  i: number,
  seed: string,
  streamId: string,
  locale: string,
  now: number,
  options: SequenceBuildOptions = {},
): string {
  const ctx = oneRowCtx(options, i, seed, streamId);
  return buildGenValues(gen, 1, seekableGen(seed, streamId, i), locale, now, ctx)[0] ?? '';
}

/** The same for a list: the elements of row `i` as they are drawn. `gen` carries no modifier. */
export function resolveGenListAt(
  gen: GenSpec,
  i: number,
  seed: string,
  streamId: string,
  locale: string,
  now: number,
  options: SequenceBuildOptions,
): RawList {
  const ctx = oneRowCtx(options, i, seed, streamId);
  return drawnList(gen, seekableGen(seed, streamId, i), locale, now, ctx);
}

/**
 * Row `i` of a column that is built whole: the elements of a list come off the column's `#e{k}`. The
 * gen is held to what the row was dealt (`keepingPick`), since one row has no deck to deal from.
 */
export function resolveColumnValueAt(
  gen: GenSpec,
  i: number,
  seed: string,
  streamId: string,
  locale: string,
  now: number,
  options: SequenceBuildOptions,
): string {
  const ctx = wholeCtx(options, i, seed, streamId);
  return buildGenValues(gen, 1, seekableGen(seed, streamId, i), locale, now, ctx)[0] ?? '';
}

/** The same for a list: the elements of row `i` as they are drawn. */
export function resolveColumnListAt(
  gen: GenSpec,
  i: number,
  seed: string,
  streamId: string,
  locale: string,
  now: number,
  options: SequenceBuildOptions,
): RawList {
  const ctx = wholeCtx(options, i, seed, streamId);
  return drawnList(gen, seekableGen(seed, streamId, i), locale, now, ctx);
}

/** The context of a whole column, at one row of it. */
function wholeCtx(
  options: SequenceBuildOptions,
  i: number,
  seed: string,
  streamId: string,
): SequenceBuildContext {
  return { ...streamCtx(options), perRow: false, rows: [i], seed, streamId };
}

/**
 * The date behind row `i` of a column that prints dates, from the very build `resolveGenValueAt` makes —
 * same stream, same row — so the instant an offset measures from is the date whose text the row
 * printed.
 */
export function resolveGenInstantAt(
  gen: GenSpec,
  i: number,
  seed: string,
  streamId: string,
  locale: string,
  now: number,
  options: SequenceBuildOptions = {},
): CellInstant {
  const ctx = oneRowCtx(options, i, seed, streamId);
  const instants: CellInstant[] = [];
  buildGenValues(gen, 1, seekableGen(seed, streamId, i), locale, now, ctx, undefined, instants);
  return instants[0];
}
