/**
 * A `<mix>` for the streaming engines.
 *
 * Split out of `stream-build.ts` when that file reached its line ceiling, on a
 * seam that was already there: a mix is the one construct whose value is chosen
 * by a deck and then ASSEMBLED from a case body, so it needs its own resolver
 * rather than the per-column draw the rest of the file describes.
 */

import { percentWeights } from '../distribution/deck.js';
import type { SequenceBuildOptions } from './build.js';
import { buildCaseResolver } from './stream-build.js';
import { dealtPartition, deckOver, type Domain } from './stream-domain.js';
import { mixHoldsList } from './list-items.js';
import { lazy } from './stream-lazy.js';
import type { MixSpec, Sequence } from './types.js';

/**
 * `<mix>` in stream mode: deal a case to row `i` from a deck at its number in the
 * domain (like `text`), then assemble that case's parts at row `i` (data literal,
 * gen via a per-row seekable draw, nested mix recursively). A case's own domain
 * is the rows dealt that case, numbered in file order, so exact sub-percentages
 * nest to any depth.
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
  const cases = mixSpec.cases;
  const flagName =
    mixSpec.attrs['flag'] !== undefined && mixSpec.attrs['flag'].trim() !== ''
      ? mixSpec.attrs['flag']
      : undefined;
  if (cases.length === 0) {
    const sequence = lazy(streamId, (i) => (!domain.has(i) ? undefined : ''));
    if (flagName === undefined) return { sequence };
    return {
      sequence,
      flag: {
        name: flagName,
        sequence: lazy(flagName, (i) => (!domain.has(i) ? undefined : 'false')),
      },
    };
  }

  const weights = percentWeights(mixSpec.attrs['percent'], cases.length);
  const dealt = dealtPartition(
    deckOver(domain, weights, seed, streamId, options.jointDecks),
    domain,
    cases.length,
    (card) => card,
  );

  // One assembler per case, each over that case's rows (for nested mixes).
  const caseResolvers = cases.map((caseSpec, c) =>
    buildCaseResolver(
      caseSpec,
      `${streamId}#c${String(c)}`,
      dealt.domain(c),
      seed,
      locale,
      now,
      options,
    ),
  );

  const sequence: Sequence = {
    ...lazy(streamId, (i) => {
      const c = dealt.partAt(i);
      return c < 0 ? undefined : (caseResolvers[c]?.valueAt(i) ?? '');
    }),
    ...(mixHoldsList(mixSpec)
      ? { items: (i: number) => caseResolvers[dealt.partAt(i)]?.itemsAt(i) ?? [] }
      : {}),
    instantAt: (i) => caseResolvers[dealt.partAt(i)]?.instantAt(i),
    pickAt: dealt.partAt,
    dealtAt: (i) => {
      const c = dealt.partAt(i);
      return c < 0 ? undefined : [{ pick: c, text: '' }, ...(caseResolvers[c]?.dealtAt(i) ?? [])];
    },
  };
  if (flagName === undefined) return { sequence };

  // The label reads the SAME deal the value does, so the two cannot disagree on
  // any row — that is the point of a ground-truth column.
  return {
    sequence,
    flag: {
      name: flagName,
      sequence: lazy(flagName, (i) => {
        const c = dealt.partAt(i);
        if (c < 0) return undefined;
        return cases[c]?.anomaly === true ? 'true' : 'false';
      }),
    },
  };
}
