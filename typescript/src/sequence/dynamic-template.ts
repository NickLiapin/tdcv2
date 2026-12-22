/**
 * A `<gen type="template">` whose `value` interpolates a sibling field —
 * `value="common.vehicle.model.${{Brand}}"`. The address is resolved PER ROW, so the
 * child pack is the one the parent named on that row (draw "Fiat" → a Fiat model).
 * TDC's coherent parent→child-by-name.
 *
 * It is a generator like any other: `buildGenValues` calls this for the rows it is
 * building, wherever the `<gen>` stands — a whole sequence, a field, a part of a composed
 * value, a `<case>`, an `if=` branch, an element of a `repeat=` list — and `missing=`,
 * `mask=` and the rest are applied to what it returns. It used to be built by the sequence
 * that held it, so every other place passed `check` and stopped the run.
 */

import { packFault, resolvePackAddress } from '../data-pack/index.js';
import { textUniform } from '../generators/text.js';
import { DEFAULT_INJECT, interpolateWith } from '../processor/interpolate.js';
import { resolveTemplate } from '../templates/resolver.js';

import type { SequenceBuildContext } from './context.js';
import { packBodyValues } from './deck-columns.js';
import { absoluteRow } from './per-row.js';
import type { CellInstant, GenSpec } from './types.js';

/**
 * One value for each of the `count` rows this build covers: the address is interpolated from the
 * row's own columns, the pack looked up, and one value drawn from `prng` — a pick, or the pack
 * generator run once. Built one row at a time (`perRowBuildable`), so `prng` is the row's own
 * stream and a row's value does not depend on the rows or the columns before it.
 */
export function dynamicTemplateValues(
  gen: GenSpec,
  count: number,
  prng: () => number,
  locale: string,
  now: number,
  ctx: SequenceBuildContext,
  instantsOut?: CellInstant[],
): string[] {
  const template = gen.attrs['value'] ?? '';
  const localeAttr = gen.attrs['local'] ?? locale;
  const out: string[] = [];
  for (let i = 0; i < count; i++) {
    const row = absoluteRow(ctx, i);
    const one: CellInstant[] | undefined = instantsOut && [];
    const address = interpolateWith(template, DEFAULT_INJECT, (name) =>
      ctx.hasColumn?.(name) === true ? (ctx.valueAt?.(name, row) ?? '') : undefined,
    );
    const packEntry = ctx.packs?.get(resolvePackAddress(address, localeAttr, ctx.packs));
    // The address is right and the file behind it is not: its own fault, in its own words.
    const fault =
      ctx.packs && packEntry ? packFault(ctx.packs, packEntry.address, locale) : undefined;
    if (fault !== undefined) throw new Error(fault);
    if (packEntry?.generator) {
      // The body is built as one row of the address the row named: seeded by the column and the
      // row, so a pack nested in it does not answer every row alike.
      const named = { ...gen, attrs: { ...gen.attrs, value: address } };
      const oneRow = { ...ctx, rows: [row], perRow: true };
      const { generator } = packEntry;
      out.push(packBodyValues(named, generator, 1, prng, locale, now, oneRow, one)[0] ?? '');
      if (instantsOut) instantsOut[i] = one?.[0];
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
    if (instantsOut) instantsOut[i] = one?.[0];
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
