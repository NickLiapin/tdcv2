/**
 * A `<mix>` for the streaming engines.
 *
 * Split out of `stream-build.ts` when that file reached its line ceiling, on a
 * seam that was already there: a mix is the one construct whose value is chosen
 * by a deck and then ASSEMBLED from a case body, so it needs its own resolver
 * rather than the per-column draw the rest of the file describes.
 */

import { deckForWholeRun, deckOf, percentWeights, rankAt } from '../distribution/deck.js';
import { permuteKey } from '../prng/permute.js';
import type { SequenceBuildOptions } from './build.js';
import { buildCaseResolver, type Domain } from './stream-build.js';
import { lazy } from './stream-lazy.js';
import type { MixSpec, Sequence } from './types.js';

/**
 * `<mix>` in stream mode: deal a case to row `i` from a deck at its population
 * index (like `text`), then assemble that case's parts at row `i` (data literal,
 * gen via a per-row seekable draw, nested mix recursively). A case's own domain
 * numbers its rows by their rank among the rows dealt that case — the same
 * subset bijection as parent-child — so exact sub-percentages nest to any depth.
 */
export function buildMixSeq(
  streamId: string,
  mixSpec: MixSpec,
  domain: Domain,
  seed: string,
  locale: string,
  now: number,
  options: SequenceBuildOptions,
): { sequence: Sequence; flag?: { name: string; sequence: Sequence } } {
  const { popIndexAt } = domain;
  const cases = mixSpec.cases;
  const flagName =
    mixSpec.attrs['flag'] !== undefined && mixSpec.attrs['flag'].trim() !== ''
      ? mixSpec.attrs['flag']
      : undefined;
  if (cases.length === 0) {
    const sequence = lazy(streamId, (i) => (popIndexAt(i) === undefined ? undefined : ''));
    if (flagName === undefined) return { sequence };
    return {
      sequence,
      flag: {
        name: flagName,
        sequence: lazy(flagName, (i) => (popIndexAt(i) === undefined ? undefined : 'false')),
      },
    };
  }

  const weights = percentWeights(mixSpec.attrs['percent'], cases.length);
  // Inside a uniq the cases are dealt whole-run, and each case's rows are then
  // numbered 0 … q_c − 1 — the whole-run domain its own body deals over.
  const deck =
    domain.wholeRun !== undefined
      ? deckForWholeRun(domain.wholeRun, weights, seed, streamId)
      : deckOf(weights, permuteKey(seed, streamId));
  const dealtAt = (i: number): { v: number; r: number } | undefined => {
    const r = popIndexAt(i);
    return r === undefined ? undefined : rankAt(deck, r);
  };

  // One assembler per case, each over that case's subset (for nested mixes).
  const caseResolvers = cases.map((caseSpec, c) =>
    buildCaseResolver(
      caseSpec,
      `${streamId}#c${String(c)}`,
      {
        popIndexAt: (i) => {
          const dealt = dealtAt(i);
          return dealt?.v === c ? dealt.r : undefined;
        },
        wholeRun: domain.wholeRun === undefined ? undefined : deck.q[c],
      },
      seed,
      locale,
      now,
      options,
    ),
  );

  const sequence = lazy(streamId, (i) => {
    const dealt = dealtAt(i);
    if (dealt === undefined) return undefined;
    return caseResolvers[dealt.v]?.(i) ?? '';
  });
  if (flagName === undefined) return { sequence };

  // The label reads the SAME deal the value does, so the two cannot disagree on
  // any row — that is the point of a ground-truth column.
  return {
    sequence,
    flag: {
      name: flagName,
      sequence: lazy(flagName, (i) => {
        const dealt = dealtAt(i);
        if (dealt === undefined) return undefined;
        return cases[dealt.v]?.anomaly === true ? 'true' : 'false';
      }),
    },
  };
}
