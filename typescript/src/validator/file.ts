import {
  type DataSourceOptions,
  formatDataSourceAttempts,
  resolveExistingDataSourcePath,
} from '../data-source/index.js';
import { type Diagnostic, attrValueRange, nodeRange } from '../errors/index.js';
import type {
  AttrContext,
  OpenCloseElementContext,
  SelfClosingElementContext,
} from '../generated/TDCParser.js';
import { isHeaderWord, loadFileValues } from '../generators/file.js';
import {
  buildSignalCurve,
  decimalsFromAttrs,
  inkThresholdFromAttrs,
  parseInterp,
  parseMode,
  parsePoints,
  parseYRange,
  refuseSpreadInDensity,
  spreadFromAttrs,
} from '../generators/pattern.js';
import { extractAttrs } from '../processor/walk.js';
import { patternGenForGen } from '../sequence/pattern-source.js';
import { checkGenPattern } from './pattern.js';
import { checkBooleanAttr } from './boolean-attr.js';
import { checkSequentialDropsPercent } from './text.js';
import { checkDecimalsAttr } from './decimals.js';

export interface FileValidationContext {
  readonly diagnostics: Diagnostic[];
  readonly dataSources: DataSourceOptions;
}

export function checkGenFile(
  gen: OpenCloseElementContext | SelfClosingElementContext,
  ctx: FileValidationContext,
): void {
  const attrs = gen.attr();
  const attrMap = extractAttrs(attrs);
  checkSequentialDropsPercent(gen, ctx.diagnostics);
  checkQuantileRead(gen, attrMap, ctx.diagnostics);
  checkOneValueReadingRepeat(attrs, attrMap, ctx.diagnostics);
  const srcAttr = findAttr(attrs, 'src');
  if (!srcAttr) {
    ctx.diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...nodeRange(gen),
      message: '<gen type="file"> requires a "src" attribute',
      hint: 'Provide the path to a UTF-8 text file with one value per line.',
      code: 'TDC060',
    });
  }

  // Checked whether or not there is a src=, because it is not about the file:
  // a row link needs a column with or without one. Stopping at the missing src
  // would hand back one complaint, then the next on the following run, which is
  // the treadmill this whole report format exists to avoid.
  const rowAttr = findAttr(attrs, 'row');
  const columnAttr = findAttr(attrs, 'column');
  if (rowAttr && !columnAttr) {
    ctx.diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(rowAttr),
      message: 'row-linked file generators require a CSV "column" attribute',
      hint: 'Use column="name" or column="2" together with row="sharedKey".',
      code: 'TDC064',
    });
  }

  // Read only where the file is, so on a plain list `header="maybe"` stopped the run alone.
  const headerKnown = checkBooleanAttr(attrs, 'header', ctx.diagnostics, isHeaderWord);

  if (!srcAttr) return;

  const path = attrMap['src'] ?? '';
  let resolved: string;
  try {
    resolved = resolveExistingDataSourcePath(path, ctx.dataSources).path;
  } catch (err) {
    ctx.diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(srcAttr),
      message: `cannot read file "${path}"`,
      hint:
        err instanceof Error && 'attempts' in err
          ? formatDataSourceAttempts((err as { attempts: readonly string[] }).attempts)
          : 'Paths are relative to the current data-source base directory.',
      code: 'TDC061',
    });
    return;
  }

  if (!columnAttr || !headerKnown) return;

  try {
    loadFileValues(resolved, {
      column: attrMap['column'],
      header: attrMap['header'],
      delimiter: attrMap['delimiter'],
    });
  } catch (err) {
    ctx.diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(columnAttr),
      message: err instanceof Error ? err.message : String(err),
      hint: 'For CSV files, use a header name like column="email" or a 1-based index like column="2".',
      code: 'TDC062',
    });
  }
}

/** The three ways a `<gen type="pattern">` can be given a shape to read. */
const DRAWING_SOURCES = ['points', 'src', 'upper'] as const;

/**
 * A drawing's `src=` — the same existence check, without the file generator's
 * own rules about columns and linked rows.
 *
 * Checked before the run rather than during it: a missing picture discovered on
 * row one of a million-row job has already cost whatever the job cost. `src=` is
 * one of three ways to hand the generator a shape, so its absence is only a
 * mistake when the other two are absent too — which is TDC244, the drawing
 * equivalent of a `type="regex"` with no pattern.
 */
export function checkGenDrawing(
  gen: OpenCloseElementContext | SelfClosingElementContext,
  ctx: FileValidationContext,
): void {
  const attrs = gen.attr();
  const attrMap = extractAttrs(attrs);
  const before = ctx.diagnostics.length;
  checkGenPattern(gen, ctx.diagnostics);
  if (DRAWING_SOURCES.every((name) => (attrMap[name] ?? '').trim() === '')) {
    ctx.diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...nodeRange(gen),
      message: '<gen type="pattern"> has nothing to draw from',
      hint: 'Give it a shape: points="0,0 1,5 2,3", src="curve.svg" (or a PNG), or upper="…" with an optional lower="…" for a band.',
      code: 'TDC244',
    });
    return;
  }

  checkDrawingValues(attrs, attrMap, ctx.diagnostics);

  const srcAttr = findAttr(attrs, 'src');
  const path = attrMap['src'] ?? '';
  if (!srcAttr || path.trim() === '') return;

  try {
    resolveExistingDataSourcePath(path, ctx.dataSources);
  } catch (err) {
    ctx.diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(srcAttr),
      message: `cannot read file "${path}"`,
      hint:
        err instanceof Error && 'attempts' in err
          ? formatDataSourceAttempts((err as { attempts: readonly string[] }).attempts)
          : 'Paths are relative to the current data-source base directory.',
      code: 'TDC061',
    });
    return;
  }

  // Read it as the run will, once nothing else is wrong with the gen: a picture with no ink and
  // an interlaced PNG are refused only by looking inside.
  if (ctx.diagnostics.length > before) return;
  try {
    patternGenForGen({ type: 'pattern', attrs: attrMap }, ctx.dataSources);
  } catch (err) {
    ctx.diagnostics.push(refusedDrawing(srcAttr, err));
  }
}

/** What the generator said about one drawing attribute, said by `check` in the same words. */
function refusedDrawing(attr: AttrContext, err: unknown): Diagnostic {
  return {
    severity: 'error',
    source: 'validator',
    ...attrValueRange(attr),
    message: err instanceof Error ? err.message : String(err),
    hint: 'Every drawing attribute is checked before the run, so `check` and the run agree.',
    code: 'TDC285',
  };
}

function findAttr(attrs: readonly AttrContext[], name: string): AttrContext | undefined {
  for (const attr of attrs) {
    if (attr._attrName?.text === name) return attr;
  }
  return undefined;
}

/**
 * The drawing attributes whose value is a fixed word, a number or a list of points.
 *
 * They were read only by the generator, so `check` called `mode="banana"` valid and
 * the run then refused it with a bare sentence and no code: `check` answers "would
 * this run?" everywhere else, and here it answered wrongly for a config a reader
 * would fix in a second.
 *
 * The validator calls the GENERATOR's own parsers rather than repeating their rules.
 * A second copy of "linear, smooth or step" is a second thing to keep in step, and the
 * failure that produces — `check` accepting what the run refuses — is exactly the one
 * being closed here.
 */
function checkDrawingValues(
  attrs: readonly AttrContext[],
  attrMap: Record<string, string>,
  diagnostics: Diagnostic[],
): void {
  const checks: [string, () => unknown][] = [
    // The three that carry a DRAWING, checked by the same reader the run uses. A `;`
    // that reads as one curve instead of two, and a set of points with no width, both
    // used to pass `check` and die in the run.
    ['points', () => buildSignalCurve(parsePoints(attrMap['points'] ?? ''), undefined, 0)],
    ['upper', () => buildSignalCurve(parsePoints(attrMap['upper'] ?? ''), undefined, 0)],
    ['lower', () => buildSignalCurve(parsePoints(attrMap['lower'] ?? ''), undefined, 0)],
    ['mode', () => parseMode(attrMap['mode'])],
    ['interp', () => parseInterp(attrMap['interp'])],
    [
      'spread',
      () => {
        spreadForMode(attrMap);
      },
    ],
    ['ink_threshold', () => inkThresholdFromAttrs(attrMap)],
    ['decimals', () => decimalsFromAttrs(attrMap)],
  ];
  // A blank one is TDC293: the axis is missing, not misspelt.
  if ((attrMap['y_range'] ?? '').trim() !== '') {
    checks.push(['y_range', () => parseYRange(attrMap['y_range'])]);
  }
  for (const [name, run] of checks) {
    const attr = findAttr(attrs, name);
    if (!attr) continue;
    try {
      run();
    } catch (err) {
      diagnostics.push(refusedDrawing(attr, err));
    }
  }
}

/** `spread=` as the run reads it: a width, and refused beside a drawing read as a distribution. */
function spreadForMode(attrMap: Record<string, string>): void {
  const spread = spreadFromAttrs(attrMap);
  if ((attrMap['mode'] ?? '').trim().toLowerCase() === 'density') refuseSpreadInDensity(spread);
}

/**
 * `repeat=` beside a reading of the file that hands each row exactly ONE value.
 *
 * `read="quantile" sample="exact"` deals each row one stratum of the distribution, which is how
 * the column comes to cover it evenly; `row="K"` gives each row one line of the file, and every
 * field on the link reads that same line. A repeating cell asks for several values, and neither
 * reading has a second one to give. Left to the engines, the in-memory one repeated the single
 * answer (or stopped on a link with an internal error) while the streaming ones dropped
 * `repeat=` — three different columns from one config. Pointing at `repeat=` because the reading
 * is the part the author chose the file for; the drawn quantile and an unlinked file both repeat.
 */
function checkOneValueReadingRepeat(
  attrs: readonly AttrContext[],
  attrMap: Record<string, string>,
  diagnostics: Diagnostic[],
): void {
  const repeat = (attrMap['repeat'] ?? '').trim();
  const repeatAttr = findAttr(attrs, 'repeat');
  if (repeat === '' || !repeatAttr) return;
  const exact =
    (attrMap['read'] ?? '').trim() === 'quantile' && (attrMap['sample'] ?? '').trim() === 'exact';
  if (exact) {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(repeatAttr),
      message: `repeat="${repeat}" cannot be combined with read="quantile" sample="exact"`,
      hint:
        'sample="exact" deals each row one stratum of the distribution, so the column covers it ' +
        'evenly; a row holding several values has no stratum of its own for each. Drop ' +
        'sample="exact" to draw every value from the distribution, or drop repeat=.',
      code: 'TDC328',
    });
  }
  if ((attrMap['row'] ?? '').trim() !== '') {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(repeatAttr),
      message: `repeat="${repeat}" cannot be combined with row=`,
      hint:
        'row= gives each row one line of the file, and every field on the link reads that same ' +
        'line; a cell holding several values has no single line to share. Drop repeat= to keep ' +
        'the record together, or drop row= to repeat this column on its own.',
      code: 'TDC328',
    });
  }
}

/**
 * `read="quantile"` — the file as a sorted sample rather than a bag of values.
 *
 * Everything refused here is a config that asks for TWO readings of one file at
 * once. `weight=` says "the shares live in a column beside the values";
 * `read="quantile"` says "the values ARE the distribution, and how often each
 * appears is its share". `row=` links several columns to one LINE of the file,
 * and a quantile answer is not a line — it is a point between two of them.
 * `order="sequential"` walks the list in order, which is the one thing a
 * distribution has no notion of.
 *
 * Each of these would otherwise have been resolved by whichever branch the
 * engine reached first, silently — the defect this project keeps closing.
 */
function checkQuantileRead(
  gen: OpenCloseElementContext | SelfClosingElementContext,
  attrMap: Record<string, string>,
  diagnostics: Diagnostic[],
): void {
  const attrs = gen.attr();
  const readAttr = findAttr(attrs, 'read');
  const read = (attrMap['read'] ?? '').trim();
  const sampleAttr = findAttr(attrs, 'sample');
  const sample = (attrMap['sample'] ?? '').trim();

  if (readAttr && read !== 'quantile') {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(readAttr),
      message: `read="${read}" is not a way of reading a file — the only one is "quantile"`,
      hint: 'Leave read= off to pick one of the file\'s values at random, or write read="quantile" to read the file as a sorted sample and land anywhere on it.',
      code: 'TDC297',
    });
    return;
  }

  if (sampleAttr && sample !== 'exact') {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(sampleAttr),
      message: `sample="${sample}" is not a sampling mode — the only one is "exact"`,
      hint: 'Leave sample= off to draw from the distribution row by row, or write sample="exact" to sweep it evenly so the run reproduces the sample with no sampling noise.',
      code: 'TDC297',
    });
  }

  if (sampleAttr && read !== 'quantile') {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(sampleAttr),
      message: 'sample= only means something beside read="quantile"',
      hint: 'It chooses between drawing from the distribution and sweeping it evenly, and a file read as a plain list of values has no distribution to sweep.',
      code: 'TDC297',
    });
  }

  if (read !== 'quantile') return;

  checkDecimalsAttr(attrs, attrMap, diagnostics);

  for (const [name, why] of [
    [
      'weight',
      'weight= puts the shares in a COLUMN beside the values, and read="quantile" says the values are the distribution themselves — how often one appears in the file IS its share',
    ],
    [
      'row',
      'row= links several columns to one LINE of the file, and a quantile answer is not a line: it is a point between two of them',
    ],
  ] as const) {
    const attr = findAttr(attrs, name);
    if (!attr) continue;
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(attr),
      message: `${name}= cannot be combined with read="quantile": ${why}`,
      hint: `Keep one of the two readings. ${name === 'weight' ? 'A countable value — a city, a status, a number of orders — wants weight= and its exact quota; a measured one wants the quantile read, which also fills in the values between the observations.' : 'To keep a record together, read the file as lines with row= and leave read= off.'}`,
      code: 'TDC297',
    });
  }

  if ((attrMap['order'] ?? '').trim() === 'sequential') {
    const attr = findAttr(attrs, 'order');
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...(attr ? attrValueRange(attr) : nodeRange(gen)),
      message: 'order="sequential" cannot be combined with read="quantile"',
      hint: "Walking a list in order and sampling a distribution are different jobs: one hands out the file's lines one after another, the other says where on the sorted sample a row lands.",
      code: 'TDC297',
    });
  }
}
