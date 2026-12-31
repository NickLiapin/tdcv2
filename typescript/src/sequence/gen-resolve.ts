/**
 * Per-row seekable resolution of an independent generator, for the streaming
 * engines. Extracted from build.ts (the in-RAM bulk builder) so that file stays
 * focused; these are the row-at-a-time twins the streaming layer calls.
 */

import { seekableGen } from '../prng/seekable.js';
import { buildGenValues, streamCtx, type SequenceBuildOptions } from './build.js';
import type { SequenceBuildContext } from './context.js';
import type { CellInstant, GenSpec } from './types.js';

/**
 * The context of the one-row build behind row `i` of a column — one definition, because the
 * value, its anomaly flag and its instant must all come out of the SAME build.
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

/**
 * Row `i` of a column that is built whole: its modifiers come off the column's own `#anom` and
 * `#miss` streams, and the elements of a list off the column's `#e{k}`. The gen is held to what the
 * row was dealt (`keepingPick`), since one row has no deck to deal from.
 */
export function resolveColumnValueAt(
  gen: GenSpec,
  i: number,
  seed: string,
  streamId: string,
  locale: string,
  now: number,
  options: SequenceBuildOptions,
  flagTextOut?: string[],
): string {
  const ctx = { ...streamCtx(options), perRow: false, rows: [i], seed, streamId };
  const draw = seekableGen(seed, streamId, i);
  return buildGenValues(gen, 1, draw, locale, now, ctx, flagTextOut)[0] ?? '';
}

/**
 * Whether row `i` of an independent-path gen was selected as an anomaly — the
 * seekable twin of `resolveGenValueAt`, for the `anomaly_flag` column in the
 * streaming engines. Re-runs the same per-row build so the flag reflects exactly
 * the draw that spiked (or didn't spike) the value.
 */
export function resolveGenAnomalyFlagAt(
  gen: GenSpec,
  i: number,
  seed: string,
  streamId: string,
  locale: string,
  now: number,
  options: SequenceBuildOptions = {},
): boolean {
  return resolveGenAnomalyFlagTextAt(gen, i, seed, streamId, locale, now, options) === 'true';
}

/**
 * The anomaly label for row `i` as TEXT. With `repeat` this is a LIST parallel
 * to the value list (`"false,true,false"`), so the label says WHICH element of
 * the batch was the outlier — not merely that the batch contained one. Without
 * `repeat` it is plain `"true"`/`"false"`.
 */
export function resolveGenAnomalyFlagTextAt(
  gen: GenSpec,
  i: number,
  seed: string,
  streamId: string,
  locale: string,
  now: number,
  options: SequenceBuildOptions = {},
): string {
  // The very build `resolveGenValueAt` makes for the row. This one used to run without the
  // row, so a `missing_when=` that reads another column read row 0's: the flag said `true`
  // beside a cell the value build had blanked, wherever the two rows' conditions differed.
  const flags: string[] = [];
  const ctx = oneRowCtx(options, i, seed, streamId);
  buildGenValues(gen, 1, seekableGen(seed, streamId, i), locale, now, ctx, flags);
  return flags[0] ?? 'false';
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
