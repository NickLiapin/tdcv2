/**
 * The columns a cell answers to: move the cell to another row and it no longer fits there.
 *
 * `uniq` makes its records unique by trading values between rows. A `<switch>` answers the subject
 * of its own row, so it may only trade with rows of the same subject — and so does a `<switch>`
 * nested in a `<case>`, a `<data>` there that prints a column, and every generator that reads one:
 * `person.${{Gender}}.firstName` moved to another row is a man's name beside `female`, and a
 * number drawn around `mean="Base"` is drawn around the Base of a row it no longer stands on.
 *
 * The conditions of `if=` are not here: a branch tests its row, and a group takes only the rows
 * where the branch gave a value.
 */

import { DEFAULT_INJECT, interpolationNames } from '../processor/interpolate.js';
import { expressionParams } from '../generators/distribution.js';
import type { CaseSpec, GenSpec, MixSpec, SequenceSpec, SwitchSpec } from './types.js';

/** Is there a column of this name? */
export type HasColumn = (name: string) => boolean;

/** The names, in the order the spec reads them, without repeats. */
export function boundColumns(
  spec: SequenceSpec | undefined,
  inject: string | undefined,
  has: HasColumn,
): string[] {
  if (spec === undefined) return [];
  const found = new Set<string>();
  const add = (names: readonly string[]): void => {
    for (const name of names) found.add(name);
  };
  const inGen = (gen: GenSpec | undefined): void => {
    if (gen !== undefined) add(columnsReadBy(gen, has));
  };
  const inMix = (mix: MixSpec | undefined): void => {
    if (mix === undefined) return;
    // The flag says which case the row took, so the case stays beside it.
    add([(mix.attrs['flag'] ?? '').trim()].filter(has));
    mix.cases.forEach(inCase);
  };
  const inSwitch = (sw: SwitchSpec | undefined): void => {
    if (sw === undefined) return;
    add([sw.on].filter(has));
    for (const entry of sw.entries) inCase(entry.value);
    inCase(sw.fallback);
  };
  const inCase = (body: CaseSpec | undefined): void => {
    for (const part of body?.parts ?? []) {
      if (part.kind === 'gen') inGen(part.gen);
      else if (part.kind === 'mix') inMix(part.mixSpec);
      else if (part.kind === 'switch') inSwitch(part.switchSpec);
      else add(interpolationNames(part.text, inject ?? DEFAULT_INJECT).filter(has));
    }
  };
  inSwitch(spec.switchSpec);
  inMix(spec.mixSpec);
  inGen(spec.gen);
  for (const item of spec.items ?? []) if ('gen' in item) inGen(item.gen);
  for (const branch of spec.conditional ?? []) inGen(branch.gen);
  return [...found];
}

/** The attributes that hold an expression over the columns of the row, whatever the type. */
const EXPRESSIONS = ['expr', 'filter', 'missing_when'];

/** The columns one generator reads on its row, and the flag column that describes its value. */
export function columnsReadBy(gen: GenSpec, has: HasColumn): string[] {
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
