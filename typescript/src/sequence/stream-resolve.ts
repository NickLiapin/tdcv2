/**
 * Streaming value(i) resolvers — compute a single row's value on demand for
 * Engine 2, using the seekable PRNG. Pure: no context, no arrays of length
 * `count`. See `docs/superpowers/specs/2026-07-14-engine2-streaming-impl.md`.
 * An exact share is dealt from a deck instead — see `distribution/deck.ts`.
 *
 * - **Uniform list pick** — an independent seekable draw per row.
 * - **Counters** — pure functions of `i`.
 *
 * The list-agnostic generators (number ranges, dates, regex, symbols) are
 * resolved at the integration layer by reusing the existing generator on a
 * per-row seekable draw, so their logic is not duplicated here.
 */

import { seekableInt } from '../prng/seekable.js';

/** Uniform pick from `values` for row `i` (independent seekable draw). */
export function uniformValueAt(
  values: readonly string[],
  seed: string,
  streamId: string,
  i: number,
): string {
  if (values.length === 0) return '';
  return values[seekableInt(seed, streamId, i, values.length)] ?? '';
}

/** `increment` / `decrement` value for row `i` (pure). */
export function counterValueAt(
  kind: 'increment' | 'decrement',
  start: number,
  step: number,
  i: number,
): number {
  return kind === 'decrement' ? start - i * step : start + i * step;
}
