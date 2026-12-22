/**
 * Which sequences of a pack body a rule reads, and which sequences those read in turn.
 *
 * A `<valid>` guard that turns a row down can only be answered by drawing again something it
 * reads. Everything else in the body has to stay as it was laid out: a share spread over a
 * hundred rows is exact because of where each value stands, and a value drawn again on its own
 * lands wherever chance puts it.
 */

import { contentElements, elementKind, elementName, extractAttrs } from '../processor/walk.js';
import { caseTextsOf, gensOf, switchesOf } from '../data-pack/body-walk.js';
import type { OpenCloseElementContext } from '../generated/TDCParser.js';

import type { SequenceSpec } from './types.js';

/**
 * The attributes of a `<gen>` that never name another column. Any other may: `missing_when=`,
 * `of=`, `plus=`, and every parameter of a distribution, which takes an expression.
 */
const OWN_ATTRS: ReadonlySet<string> = new Set(['type', 'name', 'value']);

/** Every name a `<compute>` or a `<valid>` tree asks for with `<field name="…">`. */
export function fieldNamesIn(node: OpenCloseElementContext): string[] {
  const names: string[] = [];
  for (const el of contentElements(node.content())) {
    const kind = elementKind(el);
    if (kind === null || kind.kind === 'data') continue;
    if (elementName(kind.node) === 'field') {
      const name = extractAttrs(kind.node.attr())['name'];
      if (name !== undefined) names.push(name);
    }
    if (kind.kind === 'open') names.push(...fieldNamesIn(kind.node));
  }
  return names;
}

/** Every text of a sequence that may name another one. */
function readingTexts(spec: SequenceSpec): string[] {
  return [
    ...(spec.parent === undefined ? [] : [spec.parent]),
    ...(spec.compute ? fieldNamesIn(spec.compute.node) : []),
    ...(spec.conditional ?? []).map((branch) => branch.cond ?? ''),
    ...[...switchesOf(spec)].map((body) => body.on),
    ...caseTextsOf(spec),
    ...[...gensOf(spec)].flatMap((gen) =>
      Object.entries(gen.attrs).flatMap(([name, text]) => (OWN_ATTRS.has(name) ? [] : [text])),
    ),
  ];
}

const WORD = /[\p{L}\p{N}_]/u;

/** Is `name` written in `text` as a word of its own? */
function mentions(text: string, name: string): boolean {
  if (name === '') return false;
  for (let at = text.indexOf(name); at >= 0; at = text.indexOf(name, at + 1)) {
    const before = text.charAt(at - 1);
    const after = text.charAt(at + name.length);
    if (!WORD.test(before) && !WORD.test(after)) return true;
  }
  return false;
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
