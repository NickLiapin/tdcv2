/**
 * Validation for the two imperfection wrappers — `missing="p"` and `anomaly="p"`.
 *
 * Both probabilities were parsed only where they are USED, deep inside the
 * sequence builder, so `tdcv2 check` called a config valid and the run then
 * stopped on `anomaly="10x"`. A check that passes what the very next command
 * refuses is worse than no check: it teaches the reader to distrust it. The
 * parse lives here now, and the generator keeps its own as a backstop for
 * callers who build a gen through the library API without validating first.
 *
 * The second check is about a request that would be honoured and still do
 * nothing. An anomaly is a numeric perturbation — the selected value is
 * multiplied by `anomaly_factor` — so a `value=` list with no number anywhere in
 * it has nothing to perturb, and ten rows come back ordinary with no sign that
 * 30% of them were supposed to be outliers. Only a `type="text"` list is judged,
 * because it is the only source whose whole candidate set is written in the
 * config: a file, a pack address or a regex may well produce numbers, and
 * guessing at them would refuse configs that work.
 */

import { type Diagnostic, attrValueRange } from '../errors/index.js';
import type {
  AttrContext,
  OpenCloseElementContext,
  SelfClosingElementContext,
} from '../generated/TDCParser.js';
import { extractAttrs } from '../processor/walk.js';
import { type PlainDateTime, formatDateTime } from '../date/index.js';
import { spikeable } from '../generators/anomaly.js';
import type { AttrMap } from '../processor/attrs.js';
import { isBlank } from './blank-value.js';
import { plainNumber } from '../lib/plain-number.js';

function findAttr(attrs: readonly AttrContext[], name: string): AttrContext | undefined {
  for (const a of attrs) {
    if (a._attrName?.text === name) return a;
  }
  return undefined;
}

/** True when `raw` is a probability the generators will accept. */
function isProbability(raw: string): boolean {
  const p = plainNumber(raw);
  return Number.isFinite(p) && p >= 0 && p <= 1;
}

const DATE_TEMPLATES: ReadonlySet<string> = new Set(['person.b_day', 'date.range']);

const SOME_DAY: PlainDateTime = {
  year: 2034,
  month: 11,
  day: 25,
  hour: 13,
  minute: 46,
  second: 58,
  millisecond: 0,
};

/**
 * A date printed with anything but digits in it. `YYYY` and `YYYYMMDD` print numbers, and an
 * anomaly multiplies those. A date measured with `of=` refuses `anomaly=` for its own reason.
 */
function printsNoNumber(attrs: AttrMap): boolean {
  const type = attrs['type'];
  const drawn =
    type === 'date'
      ? isBlank(attrs['of'])
      : type === 'template' && DATE_TEMPLATES.has(attrs['value'] ?? '');
  const format = attrs['format'] ?? 'L';
  if (!drawn || isBlank(format)) return false;
  try {
    return spikeable(formatDateTime(SOME_DAY, format, 'en')) === undefined;
  } catch {
    return false; // a format nobody can print has a diagnostic of its own
  }
}

export function checkGenImperfections(
  gen: OpenCloseElementContext | SelfClosingElementContext,
  diagnostics: Diagnostic[],
): void {
  const attrs = gen.attr();
  const attrMap = extractAttrs(attrs);
  checkMissingWhen(attrs, attrMap, diagnostics);

  for (const name of ['anomaly', 'missing'] as const) {
    const attr = findAttr(attrs, name);
    if (!attr) continue;
    const raw = attrMap[name] ?? '';
    if (raw.trim() === '' || isProbability(raw)) continue;
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(attr),
      message: `${name}="${raw}" is not a probability — it must be a number in [0, 1]`,
      hint:
        name === 'anomaly'
          ? 'It is the share of values turned into outliers: anomaly="0.05" spikes one value in twenty.'
          : 'It is the share of values blanked: missing="0.1" empties one value in ten.',
      code: 'TDC242',
    });
  }

  checkFactorOfOne(attrs, attrMap, diagnostics);

  const anomalyAttr = findAttr(attrs, 'anomaly');
  if (!anomalyAttr) return;
  const raw = attrMap['anomaly'] ?? '';
  if (!isProbability(raw) || Number(raw) === 0) return;
  if (printsNoNumber(attrMap)) {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(anomalyAttr),
      message: `anomaly="${raw}" has nothing to perturb — a date printed as "${attrMap['format'] ?? 'L'}" is not a number`,
      hint: 'An anomaly multiplies a number by anomaly_factor, so a date comes back unchanged. For dates far from the others, give a <mix> a second range, or drop anomaly=.',
      code: 'TDC243',
    });
    return;
  }
  if (attrMap['type'] !== 'text') return;
  const list = attrMap['value'];
  if (list === undefined || list.trim() === '') return;
  const values = list.split(',').map((v) => v.trim());
  if (values.some((v) => spikeable(v) !== undefined)) return;

  diagnostics.push({
    severity: 'error',
    source: 'validator',
    ...attrValueRange(anomalyAttr),
    message: `anomaly="${raw}" has nothing to perturb — no value in "${list}" is a number`,
    hint: 'An anomaly multiplies a numeric value by anomaly_factor, so a list of words comes back unchanged. Put the anomaly on a numeric generator, or drop it.',
    code: 'TDC243',
  });
}

/**
 * `anomaly_factor="1"` multiplies every spiked value by one, so no value moves and the
 * `anomaly_flag` column is `false` on every row: a column that looks dirtied and is not. A
 * warning, not an error — the config runs, it just does nothing. Only 1 is named. Zero and a
 * negative factor move every value but 0, so they are real anomalies however odd they look.
 * The factor is read as a plain decimal, the one number shape all five implementations agree on,
 * so `1`, `1.0` and `01` are named and nothing that only one host's parser calls 1 is.
 */
function checkFactorOfOne(
  attrs: readonly AttrContext[],
  attrMap: Record<string, string>,
  diagnostics: Diagnostic[],
): void {
  const attr = findAttr(attrs, 'anomaly_factor');
  if (!attr) return;
  const raw = attrMap['anomaly_factor'] ?? '';
  if (raw.trim() !== '' && !Number.isFinite(plainNumber(raw))) {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(attr),
      message: `invalid anomaly_factor "${raw}" — expected a number`,
      code: 'TDC090',
    });
    return;
  }
  if (spikeable(raw.trim()) !== 1) return;
  diagnostics.push({
    severity: 'warning',
    source: 'validator',
    ...attrValueRange(attr),
    message: `anomaly_factor="${raw}" leaves every value as it was`,
    hint: 'A spike multiplies the value by anomaly_factor, so a factor of 1 changes nothing and anomaly_flag is false on every row. Use a factor other than 1, or drop anomaly=.',
    code: 'TDC329',
  });
}

/**
 * `anomaly_flag="NAME"` — the ground-truth companion column naming which rows
 * were turned into outliers. It mints a real sequence, so the name is recorded
 * as declared and `${{NAME}}` resolves like any other.
 *
 * Three ways to get it wrong, and the third is the one that used to be silent.
 * Inside a `<case>` the attribute was accepted and did nothing at all: a case
 * body is a CONCATENATION of parts, so a flag written on one part describes
 * that part rather than the row's value, and the engine has no honest column to
 * mint. `<mix flag="NAME">` asks the same question where it has an answer.
 */
export function checkAnomalyFlag(
  gen: OpenCloseElementContext | SelfClosingElementContext,
  diagnostics: Diagnostic[],
  declaredSequences: string[],
  inCase: boolean,
  inJoinedBody = false,
): void {
  const attrs = gen.attr();
  const flagAttr = findAttr(attrs, 'anomaly_flag');
  if (!flagAttr) return;
  const attrMap = extractAttrs(attrs);
  const flagVal = (attrMap['anomaly_flag'] ?? '').trim();
  // Declared even when refused below, so `${{NAME}}` does not raise TDC193 on
  // top of the real error and send the reader after the wrong thing.
  if (flagVal !== '') declaredSequences.push(flagVal);

  if (inCase) {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(flagAttr),
      message: `anomaly_flag="${flagVal}" is not read on a <gen> inside a <case>`,
      hint: 'A case body is several parts joined, so a flag on one part does not describe the row. Put flag="NAME" on the <mix> instead, or move the <gen> into a <sequence> of its own.',
      code: 'TDC246',
    });
    return;
  }

  // The same shape one level out. A sequence mints the flag column only where
  // this gen IS the sequence's value: a compound makes it a FIELD and a composed
  // body makes it one part of a joined string, and in both the engine minted
  // nothing while `check` called the config valid. The anomaly still fires — the
  // values come out perturbed — so the only thing missing was the record of
  // which rows, and `${{NAME}}` reached the output as its own literal text.
  if (inJoinedBody) {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(flagAttr),
      message: `anomaly_flag="${flagVal}" is not read on a <gen> that is one part of its <sequence>`,
      hint: 'The flag records which ROWS were made outliers, and a sequence built from several parts has no row-level column to put it in. Move this <gen> into a <sequence> of its own — that also gives you the value as its own column.',
      code: 'TDC283',
    });
    return;
  }

  if (flagVal === '') {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(flagAttr),
      message: 'anomaly_flag must name the ground-truth column, e.g. anomaly_flag="IsOutlier"',
      code: 'TDC193',
    });
    return;
  }

  if ((attrMap['anomaly'] ?? '').trim() === '') {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(flagAttr),
      message: `anomaly_flag="${flagVal}" has no "anomaly" on the same <gen> — nothing to flag`,
      hint: 'Add anomaly="p" (a probability 0..1) to inject outliers, or remove anomaly_flag.',
      code: 'TDC193',
    });
  }
}

/**
 * `if=` on a `<gen>` inside a `<case>` — accepted by the grammar, read by nothing.
 *
 * A `<case>` body is several parts JOINED into one value, so a condition on one
 * part has no answer to give: if it were false, the part would have to become
 * something, and there is no honest candidate. Nor can the branch carry it: a
 * `<mix>` picks its case by share and a `<switch>` by key (TDC128).
 *
 * It used to be accepted and ignored, so `<gen if="K == p">` inside a case put
 * its value on EVERY row, including the ones the condition excluded, from a
 * config `check` had called valid. The same reasoning as TDC246 beside it: a
 * flag on one part does not describe the row, and neither does a condition.
 */
export function checkGenIfInCase(
  gen: OpenCloseElementContext | SelfClosingElementContext,
  diagnostics: Diagnostic[],
  inCase: boolean,
): void {
  if (!inCase) return;
  const attr = findAttr(gen.attr(), 'if');
  if (!attr) return;
  diagnostics.push({
    severity: 'error',
    source: 'validator',
    ...attrValueRange(attr),
    message:
      'if= is not read on a <gen> inside a <case>: a case body is several parts joined, so a condition on one part has no value to fall back to',
    hint: 'Move the <gen> into a <sequence> of its own, above this one, where a false condition falls through to the next <gen>, and name it in the case: <data>${{Name}}</data>.',
    code: 'TDC269',
  });
}

/**
 * `missing_when="…"` — the condition that turns MCAR into MAR or MNAR.
 *
 * Only the two STRUCTURAL mistakes are caught here. The expression itself takes
 * the road every other condition in this language takes: `checkIfExpression` for
 * syntax, then the deferred name pass that raises `TDC215` when a word that
 * looks like a column is not one. Writing a second name check here would have
 * been the easy thing and the wrong one — `if="Tier == hi"` proves a bare word
 * is a legal literal on the right of a comparison, and a rule invented here
 * would have rejected configs the language accepts everywhere else.
 */
function checkMissingWhen(
  attrs: readonly AttrContext[],
  attrMap: Record<string, string>,
  diagnostics: Diagnostic[],
): void {
  const attr = findAttr(attrs, 'missing_when');
  if (!attr) return;
  const expr = (attrMap['missing_when'] ?? '').trim();

  if (expr === '') {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(attr),
      message: 'missing_when="" is empty — it decides which rows may go missing',
      hint: 'Give it a condition (missing_when="Age < 30"), or drop it: without one every row is eligible, which is MCAR.',
      code: 'TDC303',
    });
    return;
  }

  if ((attrMap['missing'] ?? '').trim() === '') {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(attr),
      message:
        'missing_when= without missing= — nothing can go missing, so the condition decides nothing',
      hint: 'Add the rate the eligible rows go missing at: missing="0.4".',
      code: 'TDC303',
    });
    return;
  }

  // A repeated cell holds SEVERAL values on one row, and the condition asks about
  // one. Both readings are defensible — test each element, or test the row — so
  // the combination is refused rather than guessed at. It was accepted and
  // ignored: every element was blanked at the plain rate, from a config `check`
  // had called valid, with no sign the condition had been dropped.
  if ((attrMap['repeat'] ?? '').trim() !== '') {
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(attr),
      message:
        'missing_when= is not read on a <gen> with repeat= — a repeated cell holds several values, and the condition asks about one',
      hint: 'Drop repeat=, or drop missing_when= and use plain missing="p", which does apply to every element of the cell.',
      code: 'TDC303',
    });
  }
}
