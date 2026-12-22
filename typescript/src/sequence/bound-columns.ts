/**
 * The columns a cell answers to: move the cell to another row and it no longer fits there.
 *
 * A config-level `<uniq>` makes its records unique by trading values between rows. A `<switch>`
 * answers the subject of its own row, so it may only trade with rows of the same subject — and so
 * does a `<switch>` nested in a `<case>`, a `<data>` there that prints a column, and a pack address
 * that names one: `person.${{Gender}}.firstName` moved to another row is a man's name beside
 * `female`. Only the first of the four used to be asked about.
 */

import { DEFAULT_INJECT, interpolationNames } from '../processor/interpolate.js';
import type { CaseSpec, GenSpec, MixSpec, SequenceSpec, SwitchSpec } from './types.js';

/** The names, in the order the spec reads them, without repeats. */
export function boundColumns(spec: SequenceSpec | undefined, inject?: string): string[] {
  if (spec === undefined) return [];
  const found = new Set<string>();
  const inGen = (gen: GenSpec | undefined): void => {
    if (gen?.type !== 'template') return;
    for (const name of interpolationNames(gen.attrs['value'] ?? '', DEFAULT_INJECT)) {
      found.add(name);
    }
  };
  const inMix = (mix: MixSpec | undefined): void => mix?.cases.forEach(inCase);
  const inSwitch = (sw: SwitchSpec | undefined): void => {
    if (sw === undefined) return;
    found.add(sw.on);
    for (const entry of sw.entries) inCase(entry.value);
    inCase(sw.fallback);
  };
  const inCase = (body: CaseSpec | undefined): void => {
    for (const part of body?.parts ?? []) {
      if (part.kind === 'gen') inGen(part.gen);
      else if (part.kind === 'mix') inMix(part.mixSpec);
      else if (part.kind === 'switch') inSwitch(part.switchSpec);
      else interpolationNames(part.text, inject ?? DEFAULT_INJECT).forEach((n) => found.add(n));
    }
  };
  inSwitch(spec.switchSpec);
  inMix(spec.mixSpec);
  inGen(spec.gen);
  for (const item of spec.items ?? []) if ('gen' in item) inGen(item.gen);
  for (const branch of spec.conditional ?? []) inGen(branch.gen);
  return [...found];
}
