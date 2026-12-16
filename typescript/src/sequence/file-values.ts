/**
 * Values drawn from a `<gen type="file">`.
 *
 * Two modes. Plain: pick uniformly from the file's lines (or a CSV column).
 * Row-linked (`row="K"`): every field sharing the key resolves the SAME CSV row
 * for a given card, so a name, an email and a city taken from one file stay
 * coherent instead of being three unrelated rows. That shared choice lives in
 * `ctx.fileRowLinks` — built once by whichever field asks first, then reused
 * and cross-checked by the rest.
 *
 * Extracted from build.ts so that file stays focused; depends on nothing in it.
 */

import { resolveExistingDataSourcePath } from '../data-source/index.js';
import {
  csvColumnCell,
  loadCsvColumnSource,
  resolveCsvColumnIndex,
  type CsvColumnSource,
} from '../generators/file.js';
import { categoryAt, decimalWeights, deckOf, equalWeights } from '../distribution/deck.js';
import { WeightedFileError, loadWeightedValues, weightColumnOf } from '../generators/weighted.js';
import { randomInt } from '../prng/random.js';
import { openUnit, seekableInt } from '../prng/seekable.js';
import {
  exactQuantileAt,
  quantileAt,
  quantileSource,
  renderQuantile,
} from '../generators/quantile.js';
import { permuteKey } from '../prng/permute.js';
import { loadFileValues } from '../generators/file.js';

import type { SequenceBuildContext } from './context.js';
import { exactTextLayout, keyedDraws, popIndex } from './per-row.js';
import { normalizeRowLink } from './row-link.js';
import type { GenSpec } from './types.js';

/**
 * Identifies the exact CSV reading a row link was built against. Two fields
 * claiming the same `row="K"` must agree on all of it — otherwise "the same
 * row" would silently mean different rows in different files.
 */
export function linkedFileSourceKey(src: string, delimiter: string, skipHeader: boolean): string {
  // NUL-separated: a path or a delimiter may contain any printable character,
  // so a visible separator could let two different readings collide.
  return `${src}\u0000${delimiter}\u0000${skipHeader ? 'header' : 'no-header'}`;
}

export function buildFileValues(
  gen: GenSpec,
  count: number,
  prng: () => number,
  ctx: SequenceBuildContext,
): string[] {
  const src = gen.attrs['src'] ?? '';
  const options = {
    column: gen.attrs['column'],
    header: gen.attrs['header'],
    delimiter: gen.attrs['delimiter'],
  };
  const rowKey = normalizeRowLink(gen.attrs['row']);
  const resolvedSrc = resolveExistingDataSourcePath(src, ctx.dataSources).path;

  // `read="quantile"` reads the SAME file as a distribution rather than a bag:
  // sorted once, a row lands anywhere on it, and the values between observations
  // appear on their own. One uniform per row and nothing shared, so this needs
  // no branch of its own on the streaming engine — it arrives here a row at a
  // time and answers the same way.
  if ((gen.attrs['read'] ?? '').trim() === 'quantile') {
    const source = quantileSource(loadFileValues(resolvedSrc, options), src);
    const raw = (gen.attrs['decimals'] ?? '').trim();
    const decimals = raw === '' ? source.decimals : Number(raw);
    const out = new Array<string>(count);
    // `sample="exact"` deals the distribution's strata instead of drawing from it —
    // see `exactQuantileAt`. It needs a seed and a column name to key the deck by;
    // an inline build has neither, and falls back to the drawn form.
    const keyed = exactSample(gen) ? keyedDraws(ctx) : undefined;
    if (keyed) {
      for (let i = 0; i < count; i++) {
        out[i] = exactQuantileAt(source, decimals, keyed.seed, keyed.streamId, popIndex(ctx, i));
      }
      return out;
    }
    for (let i = 0; i < count; i++) {
      out[i] = renderQuantile(quantileAt(source.sorted, openUnit(prng())), decimals);
    }
    return out;
  }

  // `weight=` takes the proportions from a column of the file and honours them
  // EXACTLY — dealt from the same deck `percent=` is, not a weighted coin flip.
  const weightColumn = weightColumnOf(gen.attrs);
  if (weightColumn !== undefined && !rowKey) {
    const { values, weights } = loadWeightedValues(resolvedSrc, options, weightColumn);
    return exactTextLayout(values, weights, count, ctx, prng);
  }

  if (!rowKey) {
    // A plain file list takes the same road as a plain text list and a plain
    // pack: dealt from a deck of equal weights, not picked row by row. Same
    // mechanism, same output on every engine — and inside a `<uniq>` the multiset
    // stops depending on the seed.
    const values = loadFileValues(resolvedSrc, options);
    if (values.length === 0) {
      throw new Error(`file generator: list at "${src}" is empty`);
    }
    return exactTextLayout(values, equalWeights(values.length), count, ctx, prng);
  }

  if (!options.column || options.column.trim().length === 0) {
    throw new Error('sequence: row-linked file generator requires a CSV "column" attribute');
  }

  const source = loadCsvColumnSource(resolvedSrc, options);
  if (source.rows.length === 0) {
    throw new Error(`file generator: CSV file at "${src}" has no data rows`);
  }
  if (!source.rows.some((row) => csvColumnCell(row, source.columnIndex).length > 0)) {
    throw new Error(`file generator: CSV column "${source.column}" at "${src}" has no values`);
  }

  const sourceKey = linkedFileSourceKey(resolvedSrc, source.delimiter, source.skipHeader);
  let plan = ctx.fileRowLinks.get(rowKey);
  if (!plan) {
    // With `weight=` the shared rows are dealt from a deck of the weight column
    // (every linked field then follows those same rows); without it the rows are
    // uniform. Either way the plan is one row index per card.
    //
    // Neither draws from the stream the rest of the config shares. A plain link takes each
    // card's row from the link's own stream keyed by the card — the very draw the streaming
    // engines make, so all three agree. A weighted one deals card `k` of a deck keyed by a
    // stream of its own, so the columns around it no longer move it and a longer run deals the
    // same rows to the same cards.
    const stream = `filerowlink|${rowKey}`;
    const indexes =
      weightColumn !== undefined
        ? weightedRowIndexes(
            source,
            weightColumn,
            count,
            ctx.seed === undefined
              ? Math.floor(prng() * 2 ** 32)
              : permuteKey(ctx.seed, `${stream}|weight`),
          )
        : Array.from({ length: count }, (_, card) =>
            ctx.seed === undefined
              ? randomInt(prng, 0, source.rows.length)
              : seekableInt(ctx.seed, stream, card, source.rows.length),
          );
    plan = { sourceKey, indexes };
    ctx.fileRowLinks.set(rowKey, plan);
  } else {
    if (plan.sourceKey !== sourceKey) {
      throw new Error(`sequence: row link "${rowKey}" cannot mix different file sources`);
    }
    if (plan.indexes.length !== count) {
      throw new Error(`sequence: row link "${rowKey}" cannot be reused with a different row count`);
    }
  }

  return plan.indexes.map((index) => csvColumnCell(source.rows[index] ?? [], source.columnIndex));
}

/**
 * Row INDICES dealt from a deck of a weight column — the row-linked counterpart
 * of `loadWeightedValues`. Returns `count` row indices (into `source.rows`), card
 * `k` dealt the `k`-th card, so every field on the link follows the same weighted
 * rows. The cells are weights by the same decimal rule (`decimalWeights`).
 * Validation mirrors `loadWeightedValues`: an empty weight cell is an error (a
 * blank must not silently become weight 0 and delete the row), a negative or
 * non-numeric weight is an error, and a genuine 0 drops that row.
 */
function weightedRowIndexes(
  source: CsvColumnSource,
  weightColumn: string,
  count: number,
  key: number,
): number[] {
  const weightIndex = resolveCsvColumnIndex(source.headerRow, weightColumn);
  if (weightIndex === source.columnIndex) {
    throw new WeightedFileError(
      `file generator: weight column "${weightColumn}" is the same column as the values`,
    );
  }
  const indices: number[] = [];
  const counts: number[] = [];
  source.rows.forEach((row, i) => {
    const value = csvColumnCell(row, source.columnIndex);
    if (value === '') return;
    const raw = csvColumnCell(row, weightIndex);
    if (raw === '') {
      throw new WeightedFileError(
        `file generator: weight column "${weightColumn}" is empty for value "${value}" ` +
          `— write 0 to exclude it, or fill in the count`,
      );
    }
    const weight = Number(raw);
    if (!Number.isFinite(weight) || weight < 0) {
      throw new WeightedFileError(
        `file generator: weight "${raw}" for value "${value}" is not a non-negative number`,
      );
    }
    if (weight === 0) return;
    indices.push(i);
    counts.push(weight);
  });
  if (indices.length === 0) {
    throw new WeightedFileError(
      `file generator: weight column "${weightColumn}" has no rows with a positive weight`,
    );
  }
  const deck = deckOf(decimalWeights(counts), key);
  return Array.from({ length: count }, (_, card) => indices[categoryAt(deck, card)] ?? 0);
}

/** `sample="exact"`: cover the distribution evenly rather than draw from it. */
export function exactSample(gen: GenSpec): boolean {
  return (gen.attrs['sample'] ?? '').trim() === 'exact';
}
