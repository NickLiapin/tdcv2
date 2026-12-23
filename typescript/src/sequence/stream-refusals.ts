/**
 * What the streaming builder refuses, and why — decided while the column is
 * built, never when a row is read.
 *
 * Every refusal here names a construct whose answer is a property of the WHOLE
 * column: a running total is the sum of the rows before it, a statistic needs
 * the rows after it as well, a pack generator with a share apportions its quota
 * over the run.
 *
 * The timing is the load-bearing part. `buildExactDiskRegistry` wraps the
 * registry BUILD in a try/catch and falls back to the in-memory engine — that
 * fallback is what makes engine 3 "exact and bounded, or in memory when it
 * cannot be both". A refusal raised lazily, at the row that reads the value,
 * arrives long after that catch has returned, so it reaches the caller as an
 * error instead of a fallback. That is exactly what happened to the whole-column
 * pack check while it lived deep inside `buildGenValues`: 37 refusals fell back
 * correctly and that one escaped.
 *
 * Collected in one file because they are one idea, and because `stream-build.ts`
 * has a line ceiling that this group kept pushing it through.
 */

import { addressPieces, packsNamed } from '../data-pack/dynamic-address.js';
import {
  packHasWeightedChoice,
  packNeedsWholeColumn,
  resolvePackAddress,
} from '../data-pack/index.js';
import type { PackEntry } from '../data-pack/index.js';
import { advancedRegexHasWeightedChoice } from '../generators/advanced-regex.js';
import { isDynamicTemplateValue } from '../validator/known.js';
import { StreamUnsupportedError, unsupported } from './stream-errors.js';
import type { GenSpec, SequenceSpec } from './types.js';

/**
 * Refuse `spec` if the streaming path cannot answer it a row at a time.
 *
 * Returns normally when it can. Ordered so the message a user sees names the
 * most specific reason: a pack generator is refused for its quota rather than
 * for being a template.
 */
export function refuseIfWholeColumn(spec: SequenceSpec): void {
  const gen = spec.gen;
  if (gen === undefined) return;

  // A running total is the one construct that genuinely cannot be answered from
  // a row index: row 900,000,000 IS the sum of everything before it. That is not
  // a gap in the streaming builder, it is what "running" means.
  if (gen.type === 'running') {
    throw new StreamUnsupportedError(
      `a running total ("${spec.name}") is the accumulation of every row before it, ` +
        'so it cannot be computed one row at a time; the in-memory engine handles it ' +
        '(run without a forced streaming engine)',
    );
  }

  // A statistic over the whole run is the stronger form of the same thing: it is
  // not knowable from the rows SO FAR either, because the rows after this one
  // are part of the answer.
  if (gen.type === 'stat') {
    throw new StreamUnsupportedError(
      `a statistic ("${spec.name}") is computed over every row of the run, including the ` +
        'ones after this one, so it cannot be computed one row at a time; the in-memory ' +
        'engine handles it (run without a forced streaming engine)',
    );
  }

  /*
   * A pack whose body apportions a share over the whole column used to be
   * refused here, for a real reason: computed a row at a time it handed every
   * row to the largest share — six rows of `hu.person.male.fullName` came out as
   * six copies of "Nagy László".
   *
   * The refusal is gone because the cause is. The body is now built by this same
   * lazy builder at the COLUMN's count, so the share is planned over the column
   * and each row is mapped into it, exactly as a top-level `percent=` sequence
   * has always been. A body carrying its own `<valid>` is the one shape still
   * left to the in-memory engine: see `rejectsAndApportions`.
   */
}

/** The packs a run can draw from, and the language an address without one is read in. */
export interface KnownPacks {
  readonly packs?: ReadonlyMap<string, PackEntry> | undefined;
  readonly locale: string;
}

/**
 * A pack whose body both rejects values with a `<valid>` of its own and has a share to keep. The
 * share is planned over the whole column and a rejected row is drawn again after it, and that
 * order has no form a row at a time. The router asks it to pass such a config by; the streaming
 * builder, to refuse it.
 */
export function rejectsAndApportions(gen: GenSpec, known: KnownPacks | undefined): boolean {
  if (gen.type !== 'template' || known?.packs === undefined) return false;
  const path = gen.attrs['value'] ?? '';
  const address = resolvePackAddress(path, gen.attrs['local'] ?? known.locale, known.packs);
  const body = known.packs.get(address)?.generator;
  return (
    body?.kind === 'composed' &&
    body.validate !== undefined &&
    packNeedsWholeColumn(known.packs, address, known.locale)
  );
}

/** A weighted choice in an advanced_regex, the config's own or one inside a pack it draws. */
export function hasWeightedChoice(gen: GenSpec, known: KnownPacks | undefined): boolean {
  const value = gen.attrs['value'] ?? '';
  if (gen.type === 'advanced_regex') return advancedRegexHasWeightedChoice(value);
  if (gen.type !== 'template' || known?.packs === undefined) return false;
  const address = resolvePackAddress(value, gen.attrs['local'] ?? known.locale, known.packs);
  return packHasWeightedChoice(known.packs, address, known.locale);
}

/**
 * The gen itself, or, when a column completes its address, one for every pack the address can name.
 * Which of them the rows name is known once an engine is running, and by then it is too late to
 * refuse the config or to choose another engine.
 */
export function everyAddress(gen: GenSpec, known: KnownPacks | undefined): readonly GenSpec[] {
  const value = gen.attrs['value'] ?? '';
  if (gen.type !== 'template' || !isDynamicTemplateValue(value)) return [gen];
  const locale = gen.attrs['local'] ?? known?.locale ?? '';
  return packsNamed(known?.packs?.keys() ?? [], addressPieces(value), locale).map((address) => ({
    ...gen,
    attrs: { ...gen.attrs, value: address },
  }));
}

/** Refuse a template whose address can name a pack the lazy builder cannot make. */
export function refuseIfAnAddressIs(gen: GenSpec, streamId: string, known: KnownPacks): void {
  for (const one of everyAddress(gen, known)) {
    if (hasWeightedChoice(one, known)) throw weightedChoiceRefusal(streamId);
    refusePackThatRejects(one, known);
  }
}

/**
 * Refuse a GEN the lazy builder cannot answer a row at a time.
 *
 * These are refused per generator rather than per sequence, because a
 * compound sequence's fields carry their own — but they are the same idea as
 * everything above, and they belong to the same timing rule: raised while the
 * column is CONSTRUCTED, so engine 3's catch turns them into a fallback rather
 * than an error.
 */
export function refuseIfLazyImpossible(gen: GenSpec, streamId: string, known: KnownPacks): void {
  // `advanced_regex` weighted choice `(?%{…})` hits its exact percentages only
  // over the whole column (Hamilton over `count`); a per-row draw would collapse
  // every row into the top branch.
  if (gen.type === 'advanced_regex' && advancedRegexHasWeightedChoice(gen.attrs['value'] ?? '')) {
    throw weightedChoiceRefusal(streamId);
  }

  refusePackThatRejects(gen, known);
}

function weightedChoiceRefusal(streamId: string): StreamUnsupportedError {
  return unsupported('advanced_regex weighted choice "(?%{…})"', streamId);
}

/**
 * Refuse a pack that both rejects values and has a share to keep.
 *
 * Asked while the column is built. It used to be asked at the row that drew it, which `check`
 * never reaches and engine 3's catch has already left.
 */
export function refusePackThatRejects(gen: GenSpec, known: KnownPacks): void {
  if (!rejectsAndApportions(gen, known)) return;
  throw new StreamUnsupportedError(
    `pack generator "${gen.attrs['value'] ?? ''}" has a value apportioned across the whole column — ` +
      'either a share its body declares or a weighted list its body draws from — ' +
      'which the streaming engines cannot do row by row. Use mode="memory" or omit ' +
      'the engine override.',
  );
}
