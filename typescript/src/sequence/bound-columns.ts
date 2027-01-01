/**
 * What a cell answers to on its row: move the cell to another row and it no longer fits there.
 *
 * `uniq` makes its records unique by trading values between rows. A `<switch>` answers the subject
 * of its own row, so it may only trade with rows of the same subject — and so does a `<switch>`
 * nested in a `<case>`, a `<data>` there that prints a column, and every generator that reads one:
 * `person.${{Gender}}.firstName` moved to another row is a man's name beside `female`, and a
 * number drawn around `mean="Base"` is drawn around the Base of a row it no longer stands on.
 *
 * Two things are not answered by the value of a column:
 *
 *   - **The row itself.** A cell of a `row=` link is one cell of a line, a walked list and a time
 *     series are a course down the file, and a counter counts the rows. Such a column answers to
 *     itself: it never changes place, and the columns beside it do the moving.
 *   - **A `missing_when=`.** All that matters is whether the condition holds, so the rows where it
 *     does may trade, whatever the columns it reads say. By their values, `Id % 2 == 0` left every
 *     row with nobody to trade with, and a run that has a solution stopped.
 *
 * A `parent=` and an `if=` leave a cell blank on its row, and a blank never moves
 * (`FilledCells` in `uniq-blocks.ts`). Here they only name the fellow member that decided it: that
 * member may not leave the rows where the answer is the same.
 */

import { DEFAULT_INJECT, interpolationNames } from '../processor/interpolate.js';
import { expressionParams } from '../generators/distribution.js';
import { MISSING_VALUE_NAME, parseMissing } from '../generators/missing.js';
import type { CaseSpec, GenSpec, MixSpec, SequenceSpec, SwitchSpec } from './types.js';

/** Is there a column of this name? */
export type HasColumn = (name: string) => boolean;

/** What a cell, or every cell of a group, answers to. */
export interface RowTies {
  /** Columns, by their value on the row. */
  readonly columns: readonly string[];
  /** Conditions of `missing_when=`, by their truth on the row. */
  readonly conditions: readonly string[];
  /** The columns those conditions read. */
  readonly tested: readonly string[];
  /** The cell belongs to its row, whatever stands beside it. */
  readonly own: boolean;
}

/** Everything the ties of several cells name, each once. */
export function mergedTies(ties: readonly RowTies[]): RowTies {
  return {
    columns: [...new Set(ties.flatMap((tie) => tie.columns))],
    conditions: [...new Set(ties.flatMap((tie) => tie.conditions))],
    tested: [...new Set(ties.flatMap((tie) => tie.tested))],
    own: ties.some((tie) => tie.own),
  };
}

/** What one generator answers to. `moves` names the columns the same `uniq` rearranges. */
export function tiesOfGen(gen: GenSpec, has: HasColumn, moves: HasColumn): RowTies {
  const columns = columnsReadBy(gen, has);
  const when = conditionOf(gen);
  const tested = when === undefined ? [] : columnsIn(when, has);
  // `_value` is the cell itself, so the truth is about the pair of them, and only the same values
  // beside it keep it. A fellow column that moves too keeps the truth by its value, unless it is
  // the only thing the condition reads: then the truth goes with it.
  const byValue = readsOwnValue(when);
  const held = byValue ? tested : new Set(tested).size > 1 ? tested.filter(moves) : [];
  return {
    columns: [...columns, ...held],
    conditions: when !== undefined && tested.length > 0 && !byValue ? [when] : [],
    tested,
    own: belongsToItsRow(gen),
  };
}

/** What a scalar column answers to, in all the places its value can come from. */
export function tiesOf(
  spec: SequenceSpec | undefined,
  inject: string | undefined,
  has: HasColumn,
  moves: HasColumn,
): RowTies {
  const ties: RowTies[] = [];
  const read = (names: readonly string[]): void => {
    ties.push({ columns: names.filter(has), conditions: [], tested: [], own: false });
  };
  const inGen = (gen: GenSpec | undefined): void => {
    if (gen !== undefined) ties.push(tiesOfGen(gen, has, moves));
  };
  const inMix = (mix: MixSpec | undefined): void => {
    if (mix === undefined) return;
    // The flag says which case the row took, so the case stays beside it.
    read([(mix.attrs['flag'] ?? '').trim()]);
    mix.cases.forEach(inCase);
  };
  const inSwitch = (sw: SwitchSpec | undefined): void => {
    if (sw === undefined) return;
    read([sw.on]);
    for (const entry of sw.entries) inCase(entry.value);
    inCase(sw.fallback);
  };
  const inCase = (body: CaseSpec | undefined): void => {
    for (const part of body?.parts ?? []) {
      if (part.kind === 'gen') inGen(part.gen);
      else if (part.kind === 'mix') inMix(part.mixSpec);
      else if (part.kind === 'switch') inSwitch(part.switchSpec);
      else read(interpolationNames(part.text, inject ?? DEFAULT_INJECT));
    }
  };
  inSwitch(spec?.switchSpec);
  inMix(spec?.mixSpec);
  inGen(spec?.gen);
  for (const item of spec?.items ?? []) if ('gen' in item) inGen(item.gen);
  for (const branch of spec?.conditional ?? []) inGen(branch.gen);
  for (const filled of [spec?.parent, ...(spec?.conditional ?? []).map((branch) => branch.cond)]) {
    const tested = columnsIn(filled ?? '', has);
    const fellows = tested.filter(moves);
    // One name answers with the truth, as in `tiesOfGen`; beside another it keeps its value.
    const columns = new Set(tested).size > 1 ? fellows : [];
    ties.push({ columns, conditions: [], tested: fellows, own: false });
  }
  return mergedTies(ties);
}

/** Is what this generator makes decided by the row it stands on — see the top of this file? */
export function belongsToItsRow({ type, attrs }: GenSpec): boolean {
  return (
    (type === 'file' && (attrs['row'] ?? '').trim() !== '') ||
    (WALKED.has(type) && attrs['order'] === 'sequential') ||
    COURSES.has(type)
  );
}

/** The types `order="sequential"` walks. */
const WALKED: ReadonlySet<string> = new Set(['text', 'file', 'date']);

/** The types that say something about the order of the rows. */
const COURSES: ReadonlySet<string> = new Set(['timeseries', 'pattern', 'increment', 'decrement']);

/** The `missing_when=` that decides whether a cell may be blank, when any may. */
function conditionOf(gen: GenSpec): string | undefined {
  const missing = parseMissing(gen.attrs);
  return missing !== undefined && missing.p > 0 ? missing.when : undefined;
}

/** Does a `missing_when=` ask about the value it decides for? */
export const readsOwnValue = (when: string | undefined): boolean =>
  when !== undefined && columnsIn(when, (name) => name === MISSING_VALUE_NAME).length > 0;

/** The attributes that hold an expression over the columns of the row, whatever the type. */
const EXPRESSIONS = ['expr', 'filter'];

/** The columns one generator reads on its row, and the flag column that describes its value. */
function columnsReadBy(gen: GenSpec, has: HasColumn): string[] {
  const { attrs } = gen;
  const address =
    gen.type === 'template' ? interpolationNames(attrs['value'] ?? '', DEFAULT_INJECT) : [];
  const parameters = attrs['distribution'] === undefined ? [] : expressionParams(attrs);
  // `plus="Term days"` names its column first, and `plus="3 days"` names none.
  const offset = attrs['of'] === undefined ? [] : [attrs['of'], attrs['plus'] ?? ''];
  return [
    ...address.filter(has),
    ...[...parameters, ...EXPRESSIONS].flatMap((name) => columnsIn(attrs[name] ?? '', has)),
    ...offset.flatMap((text) => columnsIn(text, has)),
    ...[(attrs['anomaly_flag'] ?? '').trim()].filter(has),
  ];
}

const QUOTED = /"[^"]*"|'[^']*'/g;
const NAME = /[\p{L}_][\p{L}\p{N}_]*(?:\.[\p{L}_][\p{L}\p{N}_]*)*/gu;

/** The columns an expression names: `Doctor.dept` is one, and `Gender.Male` asks about `Gender`. */
function columnsIn(expression: string, has: HasColumn): string[] {
  const found: string[] = [];
  for (const [word] of expression.replace(QUOTED, ' ').matchAll(NAME)) {
    let name = word;
    while (!has(name) && name.includes('.')) name = name.slice(0, name.lastIndexOf('.'));
    if (has(name)) found.push(name);
  }
  return found;
}
