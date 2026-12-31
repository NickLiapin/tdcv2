/**
 * What a pack generator's body holds: every `<gen>` and `<mix>` in it, wherever it is written,
 * every text it interpolates, and every name such a text may use.
 *
 * A `<gen type="template">` inside a `<case>` draws from the very same list as one at the top of
 * a sequence, and a `percent=` there keeps a share all the same. Each rule that used to walk the
 * body for itself missed a different shape, so there is one walk and every rule reads it.
 */

import type { OpenCloseElementContext } from '../generated/TDCParser.js';
import { contentElements, elementKind, elementName, extractAttrs } from '../processor/walk.js';
import { composesOwnValue } from '../sequence/composed.js';
import type {
  CasePart,
  CaseSpec,
  GenSpec,
  MixSpec,
  SequenceSpec,
  SwitchSpec,
} from '../sequence/types.js';

/** Every `<case>` part of the body, at any depth. */
function* partsOf(spec: SequenceSpec): Generator<CasePart> {
  if (spec.mixSpec) for (const c of spec.mixSpec.cases) yield* partsOfCase(c);
  if (spec.switchSpec) yield* partsOfSwitch(spec.switchSpec);
}

function* partsOfCase(body: CaseSpec): Generator<CasePart> {
  for (const part of body.parts) {
    yield part;
    if (part.kind === 'mix') for (const c of part.mixSpec.cases) yield* partsOfCase(c);
    else if (part.kind === 'switch') yield* partsOfSwitch(part.switchSpec);
  }
}

function* partsOfSwitch(body: SwitchSpec): Generator<CasePart> {
  for (const entry of body.entries) yield* partsOfCase(entry.value);
  if (body.fallback) yield* partsOfCase(body.fallback);
}

/** Every `<gen>`: a sequence's own, a field, a joined part, an `if=` branch, one in a `<case>`. */
export function* gensOf(spec: SequenceSpec): Generator<GenSpec> {
  if (spec.gen) yield spec.gen;
  for (const field of spec.gens ?? []) yield field.gen;
  for (const item of spec.items ?? []) if ('gen' in item) yield item.gen;
  for (const branch of spec.conditional ?? []) yield branch.gen;
  for (const part of partsOf(spec)) if (part.kind === 'gen') yield part.gen;
}

/** Every `<mix>`: the sequence itself, and one inside a `<case>`. */
export function* mixesOf(spec: SequenceSpec): Generator<MixSpec> {
  if (spec.mixSpec) yield spec.mixSpec;
  for (const part of partsOf(spec)) if (part.kind === 'mix') yield part.mixSpec;
}

/** Every `<switch>`: the sequence itself, and one inside a `<case>`. */
export function* switchesOf(spec: SequenceSpec): Generator<SwitchSpec> {
  if (spec.switchSpec) yield spec.switchSpec;
  for (const part of partsOf(spec)) if (part.kind === 'switch') yield part.switchSpec;
}

/** Every `<data>` text written in a `<case>`, which interpolates as the output does. */
export function* caseTextsOf(spec: SequenceSpec): Generator<string> {
  for (const part of partsOf(spec)) if (part.kind === 'data') yield part.text;
}

/**
 * The attributes of a `<gen>` that never name a column. Any other may: `missing_when=`, `of=`,
 * `plus=`, and every parameter of a distribution, which takes an expression.
 */
const OWN_ATTRS: ReadonlySet<string> = new Set(['type', 'name', 'value', 'comment']);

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

/** Every text of a sequence that names columns as an expression does, without a marker. */
export function columnTextsOf(spec: SequenceSpec): string[] {
  return [
    ...(spec.parent === undefined ? [] : [spec.parent]),
    ...(spec.compute ? fieldNamesIn(spec.compute.node) : []),
    ...(spec.conditional ?? []).map((branch) => branch.cond ?? ''),
    ...[...switchesOf(spec)].map((body) => body.on),
    ...[...gensOf(spec)].flatMap((gen) =>
      Object.entries(gen.attrs).flatMap(([name, text]) => (OWN_ATTRS.has(name) ? [] : [text])),
    ),
  ];
}

const WORD = /[\p{L}\p{N}_]/u;

/** Is `name` written in `text` as a word of its own? */
export function mentions(text: string, name: string): boolean {
  if (name === '') return false;
  for (let at = text.indexOf(name); at >= 0; at = text.indexOf(name, at + 1)) {
    const before = text.charAt(at - 1);
    const after = text.charAt(at + name.length);
    if (!WORD.test(before) && !WORD.test(after)) return true;
  }
  return false;
}

/** The names an interpolation may use, and the fields of the sequences that are only fields. */
export interface BodyNames {
  readonly known: ReadonlySet<string>;
  /** A compound sequence has no value of its own: `${{Person}}` names it and prints nothing. */
  readonly valueless: ReadonlyMap<string, readonly string[]>;
}

export function namesOf(specs: readonly SequenceSpec[]): BodyNames {
  const known = new Set<string>();
  const valueless = new Map<string, readonly string[]>();
  for (const spec of specs) {
    const fields = [
      ...(spec.gens ?? []).map((field) => field.name),
      ...(spec.items ?? []).flatMap((item) =>
        item.kind === 'field' || item.kind === 'constant' ? [item.name] : [],
      ),
      ...(spec.constants ?? []).map((constant) => constant.name),
    ];
    for (const field of fields) known.add(`${spec.name}.${field}`);
    const composed = spec.items === undefined || composesOwnValue(spec.items);
    if (spec.gens !== undefined || !composed) valueless.set(spec.name, fields);
    else known.add(spec.name);
    // A column of its own, saying which rows were made anomalous.
    for (const gen of gensOf(spec)) {
      const flag = (gen.attrs['anomaly_flag'] ?? '').trim();
      if (flag !== '') known.add(flag);
    }
    for (const mix of mixesOf(spec)) {
      const flag = (mix.attrs['flag'] ?? '').trim();
      if (flag !== '') known.add(flag);
    }
  }
  return { known, valueless };
}
