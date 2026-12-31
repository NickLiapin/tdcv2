/**
 * Weighted-quota helpers for the streaming builder.
 *
 * These share one shape: a value's share is an exact quota over the WHOLE
 * column, so the streaming engine — which resolves one row at a time — must
 * plan it up front and map each row into it by index, never decide it from a
 * single-cell draw. Kept out of stream-build.ts to hold that file under its
 * line ceiling; all pure, no engine state.
 */

import { type NumberLengthChoice, parseNumberLengthChoices } from '../generators/number.js';
import { loadWeightedValues, weightedPackValues } from '../generators/weighted.js';
import { resolvePackAddress } from '../data-pack/locales.js';
import { packNeedsWholeColumn } from '../data-pack/reach.js';
import { DEFAULT_INJECT } from '../processor/interpolate.js';
import type { PackEntry } from '../data-pack/load.js';
import type { OpenCloseElementContext } from '../generated/TDCParser.js';

import type { GenSpec, SequenceSpec } from './types.js';
import type { DataSourceOptions } from '../data-source/resolve.js';
import { paramOverrides, sequentialList } from './build.js';
import { resolveExistingDataSourcePath } from '../data-source/resolve.js';

/**
 * The length groups of a weighted `<gen type="number" length="A,B-C"
 * percent="…">`, or undefined when this gen is not one. Anything malformed is
 * left to the validator and the generator itself — this only decides whether
 * the quota path applies.
 */
export function numberLengthChoicesOf(gen: GenSpec): readonly NumberLengthChoice[] | undefined {
  if (gen.type !== 'number') return undefined;
  const length = gen.attrs['length'];
  const percent = gen.attrs['percent'];
  if (length === undefined || percent === undefined || percent.trim() === '') return undefined;
  try {
    return parseNumberLengthChoices(length);
  } catch {
    return undefined;
  }
}

/**
 * What a value is TURNED INTO after it is drawn: spiked, blanked, re-spelled. A length
 * group's column applies these once, over the column, on the keyed `#anom`/`#miss` streams.
 */
const VALUE_MODIFIERS: ReadonlySet<string> = new Set([
  'anomaly',
  'anomaly_factor',
  'missing',
  'missing_as',
  'missing_when',
  'mask',
  'case',
]);

/**
 * The same gen pinned to ONE length group, with `percent` dropped so the
 * per-row builder cannot re-run the split it has already lost the context for.
 *
 * The modifiers are dropped too. The column applies them to the digits this build returns,
 * and a build that applied them as well blanked and spiked twice: the streaming engines did,
 * off two different streams, while the in-memory engine did it once off the row's own.
 */
export function pinLength(gen: GenSpec, group: NumberLengthChoice): GenSpec {
  return withoutModifiers(withLength(gen, group));
}

/** The same gen, its value left as it is drawn. */
export function withoutModifiers(gen: GenSpec): GenSpec {
  const attrs: Record<string, string> = {};
  for (const [k, v] of Object.entries(gen.attrs)) if (!VALUE_MODIFIERS.has(k)) attrs[k] = v;
  return { ...gen, attrs };
}

/** The same gen, which leaves no cell blank. */
export function withoutMissing(gen: GenSpec): GenSpec {
  const { missing: _p, missing_as: _token, missing_when: _when, ...attrs } = gen.attrs;
  return { ...gen, attrs };
}

/** The gen held to ONE length group, modifiers and all: an element of a list takes its own. */
export function withLength(gen: GenSpec, group: NumberLengthChoice): GenSpec {
  const attrs: Record<string, string> = {};
  for (const [k, v] of Object.entries(gen.attrs)) {
    if (k !== 'percent' && k !== 'length') attrs[k] = v;
  }
  attrs['length'] =
    group.min === group.max ? String(group.min) : `${String(group.min)}-${String(group.max)}`;
  return { ...gen, attrs };
}

/**
 * A `<gen type="template">` pointing at a WEIGHTED pack, as {values, percents},
 * or undefined for a plain template / non-template gen. Resolves the pack
 * address the same way the in-memory builder does, so both engines draw the
 * same pack by the same quota.
 */
/**
 * A pack whose BODY apportions a share over the whole column, as the parts the
 * lazy builder needs to run it: the body's own sequences and the text they are
 * assembled into.
 *
 * A single `<gen percent="…">` body comes back as a one-sequence body under a
 * fixed name, so both shapes take one road from here. A body carrying its own
 * `<valid>` comes back as nothing: rejecting a row and redrawing it is a
 * whole-column decision with no lazy form yet, and the caller refuses it.
 */
export function wholeColumnPackBody(
  gen: GenSpec,
  packs: ReadonlyMap<string, PackEntry> | undefined,
  locale: string,
): PackBody | undefined {
  const body = packBodyParts(gen, packs, locale);
  return body?.validate ? undefined : body;
}

/** The body of a pack that apportions a share over the whole column, its `<valid>` beside it. */
export interface PackBody {
  readonly sequences: readonly SequenceSpec[];
  readonly output: string;
  readonly inject: string;
  readonly validate?: OpenCloseElementContext;
}

export function packBodyParts(
  gen: GenSpec,
  packs: ReadonlyMap<string, PackEntry> | undefined,
  locale: string,
): PackBody | undefined {
  if (gen.type !== 'template') return undefined;
  const address = resolvePackAddress(gen.attrs['value'] ?? '', gen.attrs['local'] ?? locale, packs);
  const entry = packs?.get(address);
  const body = entry?.generator;
  if (body === undefined || !packNeedsWholeColumn(packs, address, locale)) return undefined;
  if (body.kind === 'composed') {
    // A parameter stands in for the sequence it names: a constant text, which draws nothing.
    // This road used to lose it, so engines 2 and 3 printed what the pack draws by itself.
    const given = paramOverrides(gen.attrs);
    const sequences = body.sequences.map((spec): SequenceSpec => {
      const text = given[spec.name];
      return text === undefined ? spec : { name: spec.name, items: [{ kind: 'text', text }] };
    });
    return { ...body, sequences };
  }
  const name = 'value';
  return {
    // One unnamed `gen` part, so the body composes its own value (part 0, stream
    // `value#p0`). The kind written here was one no code knew, hidden by a cast, and with no
    // inject the output had no markers: every engine printed the literal `${{value}}`.
    sequences: [{ name, items: [{ kind: 'gen', gen: body.gen }] } as unknown as SequenceSpec],
    output: `\${{${name}}}`,
    inject: DEFAULT_INJECT,
  };
}

/** A `<gen type="template">` on a pack whose body apportions a share over the whole column. */
export function packKeepsShare(
  gen: GenSpec,
  packs: ReadonlyMap<string, PackEntry> | undefined,
  locale: string,
): boolean {
  if (gen.type !== 'template') return false;
  const address = resolvePackAddress(gen.attrs['value'] ?? '', gen.attrs['local'] ?? locale, packs);
  return (
    packs?.get(address)?.generator !== undefined && packNeedsWholeColumn(packs, address, locale)
  );
}

/**
 * The value list of a PLAIN pack — one that declares no weights — or undefined
 * when the gen is not that. Laid out in equal shares over the column exactly as
 * a plain text list is; a per-row pick left every value's count to chance, and
 * inside a `<uniq>` that chance decided whether the run collects.
 */
export function plainTemplatePack(
  gen: GenSpec,
  packs: ReadonlyMap<string, PackEntry> | undefined,
  locale: string,
): string[] | undefined {
  if (gen.type !== 'template') return undefined;
  const entry = packs?.get(
    resolvePackAddress(gen.attrs['value'] ?? '', gen.attrs['local'] ?? locale, packs),
  );
  return entry?.values !== undefined &&
    entry.generator === undefined &&
    entry.percents === undefined
    ? [...entry.values]
    : undefined;
}

/**
 * The value list of a PLAIN file — no weights, no quantile read — or undefined.
 * An unreadable file is deferred, not reported: the lazy contract says a
 * missing source fails when a row first touches it, never at plan time.
 */
export function plainFileList(
  gen: GenSpec,
  weightColumn: string | undefined,
  dataSources: DataSourceOptions,
): string[] | undefined {
  if (
    gen.type !== 'file' ||
    weightColumn !== undefined ||
    (gen.attrs['read'] ?? '').trim() === 'quantile'
  ) {
    return undefined;
  }
  try {
    return sequentialList(gen, dataSources);
  } catch {
    return undefined;
  }
}

/** A weighted value list: shares in percent for a per-row pick, integer weights for a deck. */
export interface WeightedList {
  readonly values: readonly string[];
  readonly percents: readonly number[];
  readonly weights: readonly number[];
}

/**
 * The weighted list a column lays out — the pack's own, or the file's when a
 * `weight=` column names one — or undefined for a plain list.
 */
export function weightedListOf(
  gen: GenSpec,
  weightColumn: string | undefined,
  weightedPack: WeightedList | undefined,
  dataSources: DataSourceOptions,
): WeightedList | undefined {
  if (weightColumn === undefined) return weightedPack;
  return loadWeightedValues(
    resolveExistingDataSourcePath(gen.attrs['src'] ?? '', dataSources).path,
    {
      column: gen.attrs['column'],
      header: gen.attrs['header'],
      delimiter: gen.attrs['delimiter'],
    },
    weightColumn,
  );
}

/** A plain pack's or plain file's value list — whichever the gen is — or undefined. */
export function plainListOf(
  gen: GenSpec,
  packs: ReadonlyMap<string, PackEntry> | undefined,
  locale: string,
  weightColumn: string | undefined,
  dataSources: DataSourceOptions,
): string[] | undefined {
  return plainTemplatePack(gen, packs, locale) ?? plainFileList(gen, weightColumn, dataSources);
}

export function weightedTemplatePack(
  gen: GenSpec,
  packs: ReadonlyMap<string, PackEntry> | undefined,
  locale: string,
): WeightedList | undefined {
  if (gen.type !== 'template') return undefined;
  const address = resolvePackAddress(gen.attrs['value'] ?? '', gen.attrs['local'] ?? locale, packs);
  return weightedPackValues(packs?.get(address));
}
