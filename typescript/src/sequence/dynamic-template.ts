/**
 * A `<gen type="template">` whose `value` interpolates a sibling field —
 * `value="common.vehicle.model.${{Brand}}"`. The address is resolved PER ROW from the
 * registry, so the child pack is the one the parent named on that row (draw
 * "Fiat" → a Fiat model). TDC's coherent parent→child-by-name.
 *
 * In-memory engine only: the lazy (Engine 2) and on-disk (Engine 3) paths can't
 * resolve a per-row address, so a config that uses this is routed to Engine 1
 * (see `resolveRenderEngine`).
 */

import { packFault, resolvePackAddress } from '../data-pack/index.js';
import { textUniform } from '../generators/text.js';
import { interpolate } from '../processor/interpolate.js';
import { resolveTemplate } from '../templates/resolver.js';
import { seekableGen } from '../prng/seekable.js';

import { paramOverrides, runGenerator, streamCtx, type SequenceBuildOptions } from './build.js';
import { isDynamicTemplateValue } from '../validator/known.js';
import type { SequenceBuildContext } from './context.js';
import type { CellInstant, GenSpec, Sequence, SequenceRegistry, SequenceSpec } from './types.js';

/**
 * Build the values for a dynamic-address template gen. For each applicable row
 * (in order) the address is interpolated from the registry, the pack is looked
 * up, and ONE value is drawn — a uniform pick, or the pack generator run once.
 * Deterministic: rows are walked in order, one PRNG draw each. Returns one value
 * per applicable row, in the order `rows` gives them (what `assembleAt` consumes).
 */
export function buildDynamicTemplateValues(
  gen: GenSpec,
  /** The column's name: each row draws from `seed|column|row`, not from a shared stream. */
  column: string,
  rows: readonly number[],
  registry: SequenceRegistry,
  fallback: () => number,
  locale: string,
  now: number,
  ctx: SequenceBuildContext,
  instantsOut?: CellInstant[],
): string[] {
  const template = gen.attrs['value'] ?? '';
  const localeAttr = gen.attrs['local'] ?? locale;
  const out: string[] = [];
  for (const i of rows) {
    const one: CellInstant[] | undefined = instantsOut && [];
    // Keyed by the row, like every other drawn column: a row's name does not depend on how
    // many draws the columns above it made, and the streaming engines can build row i alone.
    const prng = ctx.seed === undefined ? fallback : seekableGen(ctx.seed, column, i);
    const address = interpolate(template, '${{%}}', i, registry);
    const packEntry = ctx.packs?.get(resolvePackAddress(address, localeAttr, ctx.packs));
    // The address is right and the file behind it is not: its own fault, in its own words.
    const fault =
      ctx.packs && packEntry ? packFault(ctx.packs, packEntry.address, locale) : undefined;
    if (fault !== undefined) throw new Error(fault);
    if (packEntry?.generator) {
      const body: SequenceBuildOptions = {
        regexMaxLength: ctx.regexMaxLength,
        dataSources: ctx.dataSources,
        packs: ctx.packs,
        overrides: paramOverrides(gen.attrs),
        // The seed any pack body built for one row has: the column's, with the row in it.
        seed: `${ctx.seed ?? ''}|${column}|${String(i)}`,
        perRow: true,
        runTotal: ctx.total,
      };
      out.push(runGenerator(packEntry.generator, 1, prng, locale, now, body, one)[0] ?? '');
      if (instantsOut) instantsOut[out.length - 1] = one?.[0];
      continue;
    }
    if (packEntry?.values) {
      // A WEIGHTED pack keeps its weights here. The address is not known until the row is, so
      // there is no column to lay an exact quota over — but the shares are still the shares,
      // and a per-row draw can honour them. Uniform dropped them: `person.${{Sex}}.firstName`
      // handed out `Mary` and `James` as often as the rarest name in the file, on 389 shipped
      // packs that declare `weighted: true`, while the same file read by a FIXED address was
      // exact to the row. The page promising this — coherent-data — says in as many words that
      // the makes "show up in realistic proportions".
      out.push(
        packEntry.percents === undefined
          ? (textUniform(packEntry.values)(1, prng)[0] ?? '')
          : weightedPick(prng, packEntry.values, packEntry.percents),
      );
      continue;
    }
    const source = resolveTemplate(address);
    if (!source) {
      throw new Error(
        `sequence: template value "${template}" resolved to unknown address "${address}"`,
      );
    }
    out.push(source(prng, gen.attrs, locale, now, one));
    if (instantsOut) instantsOut[out.length - 1] = one?.[0];
  }
  return out;
}

/**
 * One value from a weighted list, on ONE draw.
 *
 * A running subtraction rather than a cumulative table: the same arithmetic in the same order
 * in all five implementations, so one seed gives one row everywhere. Shares that sum to zero
 * (a pack whose counts are all zero) fall back to a uniform pick rather than to the last value.
 */
function weightedPick(
  prng: () => number,
  values: readonly string[],
  percents: readonly number[],
): string {
  let total = 0;
  for (const p of percents) total += p;
  if (!(total > 0)) return textUniform(values)(1, prng)[0] ?? '';
  let r = prng() * total;
  for (let i = 0; i < values.length; i++) {
    r -= percents[i] ?? 0;
    if (r < 0) return values[i] ?? '';
  }
  return values[values.length - 1] ?? '';
}

/**
 * A whole column of such templates for the streaming engines: row `i` resolves its own address
 * and draws from the stream keyed by the row — the call the in-memory engine makes for the same
 * row, so the bytes are the same. A row its parent filter leaves out has no value.
 */
export function lazyDynamicTemplate(
  spec: SequenceSpec,
  registry: SequenceRegistry,
  domain: { readonly has: (i: number) => boolean },
  seed: string,
  locale: string,
  now: number,
  options: SequenceBuildOptions,
): Sequence {
  const gen = spec.gen;
  const rowCtx: SequenceBuildContext = { ...streamCtx(options), seed };
  const none = (): number => 0;
  const row = (i: number, instant?: CellInstant[]): string | undefined =>
    gen === undefined || !domain.has(i)
      ? undefined
      : buildDynamicTemplateValues(
          gen,
          spec.name,
          [i],
          registry,
          none,
          locale,
          now,
          rowCtx,
          instant,
        )[0];
  return {
    name: spec.name,
    values: [],
    resolve: (i) => row(i),
    instantAt: (i) => {
      const instant: CellInstant[] = [];
      row(i, instant);
      return instant[0];
    },
  };
}

/** A `<gen type="template">` whose address interpolates a field, resolved per row. */
export function isDynamicTemplateGen(gen: GenSpec): boolean {
  return gen.type === 'template' && isDynamicTemplateValue(gen.attrs['value'] ?? '');
}
