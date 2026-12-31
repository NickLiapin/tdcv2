/**
 * Which sequences of a pack body a rule reads, and which sequences those read in turn.
 *
 * A `<valid>` guard that turns a row down can only be answered by drawing again something it
 * reads. Everything else in the body has to stay as it was laid out: a share spread over a
 * hundred rows is exact because of where each value stands, and a value drawn again on its own
 * lands wherever chance puts it.
 */

import { caseTextsOf, columnTextsOf, gensOf, mentions } from '../data-pack/body-walk.js';

import type { SequenceSpec } from './types.js';

/** Every text of a sequence that may name another one. */
function readingTexts(spec: SequenceSpec): string[] {
  return [...columnTextsOf(spec), ...caseTextsOf(spec)];
}

/** The names a sequence is read by: its own, and the flag columns written inside it. */
export function namesOfSpec(spec: SequenceSpec): string[] {
  const flags = [...gensOf(spec)].map((gen) => (gen.attrs['anomaly_flag'] ?? '').trim());
  const mixFlag = (spec.mixSpec?.attrs['flag'] ?? '').trim();
  return [spec.name, ...flags, mixFlag].filter((name) => name !== '');
}

function readsAny(texts: readonly string[], spec: SequenceSpec): boolean {
  return namesOfSpec(spec).some((name) => texts.some((text) => mentions(text, name)));
}

/** The sequences `texts` read, and those they read, however many steps away. */
export function readBy(
  texts: readonly string[],
  specs: readonly SequenceSpec[],
): ReadonlySet<SequenceSpec> {
  const read = new Set<SequenceSpec>();
  const visit = (from: readonly string[]): void => {
    for (const spec of specs) {
      if (read.has(spec) || !readsAny(from, spec)) continue;
      read.add(spec);
      visit(readingTexts(spec));
    }
  };
  visit(texts);
  return read;
}

/** The sequences that read any of `sources`, however many steps away: one of them may be there. */
export function readersOf(
  sources: ReadonlySet<SequenceSpec>,
  specs: readonly SequenceSpec[],
): ReadonlySet<SequenceSpec> {
  const reached = new Set(sources);
  const readers = new Set<SequenceSpec>();
  // One pass is enough: a sequence reads only what is declared above it.
  for (const spec of specs) {
    const texts = readingTexts(spec);
    if (![...reached].some((source) => readsAny(texts, source))) continue;
    reached.add(spec);
    readers.add(spec);
  }
  return readers;
}
