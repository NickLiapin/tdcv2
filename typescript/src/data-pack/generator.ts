/**
 * Parse a pack generator body into an executable form.
 *
 * Two shapes (docs/superpowers/specs/2026-07-14-pack-generators-design.md):
 *
 *   - **single** — one primitive `<gen type="…" …/>`. Simplest case
 *     (a licence plate via one regex).
 *   - **composed** — one or more local `<sequence>` declarations
 *     (compound allowed) plus one `<data>` output template that combines
 *     them, e.g. a Spanish full name from name/surname lists:
 *
 *       <sequence>
 *         <gen name="F1" type="template" value="es.person.man.firstName"/>
 *         <gen name="L1" type="template" value="es.person.lastName"/>
 *       </sequence>
 *       <data>${{F1}} ${{L1}}</data>
 *
 * The body reuses TDC's own parser, so it is identical to the config DSL.
 * Local sequences are materialised over `count` by the same engine, so
 * exact percentages / shuffle / determinism transfer for free.
 *
 * A generator may draw from data lists and from other generators. Whether those exist, and
 * whether one of them leads back to this one, is a question about other files — see `reach.ts`.
 */

import type { DocumentContext, OpenCloseElementContext } from '../generated/TDCParser.js';
import { RESERVED_TEMPLATE_ATTRS } from '../sequence/build.js';
import { parse } from '../parser/index.js';
import { extractSequenceSpecs } from '../sequence/extract.js';
import type { GenSpec, SequenceSpec } from '../sequence/types.js';
import { advancedRegexHasWeightedChoice } from '../generators/advanced-regex.js';
import { injectFault } from '../processor/inject-pattern.js';
import { DEFAULT_INJECT, interpolatedNames } from '../processor/interpolate.js';
import {
  contentElements,
  elementKind,
  elementName,
  extractAttrs,
  extractDataText,
  findChildElement,
} from '../processor/walk.js';
import { BUILTIN_SEQUENCES } from '../validator/known.js';
import { childTagName } from '../validator/placement.js';

import {
  caseTextsOf,
  columnTextsOf,
  fieldNamesIn,
  gensOf,
  mentions,
  mixesOf,
  namesOf,
} from './body-walk.js';
import type { PackDraw } from './reach.js';

/** Generator types allowed as a self-contained primitive body. */
export const PRIMITIVE_GENERATOR_TYPES: readonly string[] = [
  'text',
  'number',
  'regex',
  'advanced_regex',
  'symbol',
  'date',
];

/**
 * A counter numbers the rows of a column, and a pack knows no row: it is asked for one value at a
 * time. It printed its first number on every row, except beside a `percent=`, where it counted.
 */
const COUNTERS: readonly string[] = ['increment', 'decrement'];

const counterRefusal = (type: string): string =>
  `generator uses <gen type="${type}">, which a pack cannot honour: a pack builds ONE value and ` +
  'is asked for one per row, while a counter numbers the rows of a column. Declare it on a ' +
  'sequence in the config that draws from this pack instead.';

/** Types allowed for a `<gen>` inside a composed generator's local sequences. */
const COMPOSED_GEN_TYPES: readonly string[] = [...PRIMITIVE_GENERATOR_TYPES, 'template'];

export type GeneratorBody =
  | { readonly kind: 'single'; readonly gen: GenSpec }
  | {
      readonly kind: 'composed';
      readonly sequences: readonly SequenceSpec[];
      readonly output: string;
      /**
       * Optional `<valid>` predicate for reject-and-retry (migration spec §4.2):
       * a row whose predicate is false has its base sequences redrawn (bounded)
       * before output. Absent for generators that never reject.
       */
      readonly validate?: OpenCloseElementContext;
      /**
       * Interpolation pattern for the `<data>` output template, e.g. `${{%}}`
       * (the default) or a custom delimiter like `<<%>>`. Lets a generator emit
       * literal `${{…}}`/`{{…}}` content (GitHub Actions, Vue, Handlebars…)
       * without it clashing with TDC's own interpolation. Set via the pack
       * file's `inject:` header; isolated per generator (never inherits the
       * consuming config's inject).
       */
      readonly inject: string;
    };

export interface ParsedGenerator {
  readonly body: GeneratorBody;
  /** What this generator draws from via its `template` gens. */
  readonly draws: readonly PackDraw[];
  /**
   * True when the body declares a share — a `percent=` on a `<mix>` or a `<gen>`,
   * or a weighted choice in an advanced_regex. Such a generator is only correct
   * across a WHOLE column: the quota is apportioned over the row count, so running
   * it a row at a time hands every row to the largest share.
   */
  readonly declaresShare: boolean;
  /** The share is a weighted choice in an advanced_regex, which only engine 1 can keep. */
  readonly weightedChoice: boolean;
}

export interface GeneratorParseResult {
  readonly generator?: ParsedGenerator;
  readonly error?: string;
}

const isDeclared = (percent: string | undefined): boolean => (percent ?? '').trim() !== '';

/** Does this sequence of a body declare a share itself, wherever in it the share is written? */
export function specDeclaresShare(spec: SequenceSpec): boolean {
  const mixes = [...mixesOf(spec)].map((mix) => mix.attrs['percent']);
  return sharesOf([...gensOf(spec)], mixes).declaresShare;
}

const hasWeightedChoice = (gen: GenSpec): boolean =>
  gen.type === 'advanced_regex' && advancedRegexHasWeightedChoice(gen.attrs['value'] ?? '');

/** The attributes of a generator that are a share of its values. */
const SHARES = ['percent', 'missing', 'anomaly'] as const;

/** What a body says about shares, wherever in it a `<gen>` or a `<mix>` is written. */
function sharesOf(
  gens: readonly GenSpec[],
  mixPercents: readonly (string | undefined)[],
): Pick<ParsedGenerator, 'declaresShare' | 'weightedChoice'> {
  const weightedChoice = gens.some(hasWeightedChoice);
  return {
    declaresShare:
      weightedChoice ||
      gens.some(({ attrs }) => SHARES.some((name) => isDeclared(attrs[name]))) ||
      mixPercents.some(isDeclared),
    weightedChoice,
  };
}

export function parseGeneratorSpec(body: string, inject?: string): GeneratorParseResult {
  const wrapped = `<tdc><env count="1">${body}</env></tdc>`;
  const result = parse(wrapped);
  if (result.diagnostics.length > 0) {
    return { error: result.diagnostics[0]?.message ?? 'could not parse generator body' };
  }

  const env = findEnv(result.tree);
  if (!env) return { error: 'generator body did not parse' };

  const sequences = extractSequenceSpecs(env);
  const outputText = findOutputData(env);

  // Composed form: local sequences + a <data> output template.
  if (sequences.length > 0 || outputText !== undefined) {
    if (outputText === undefined) {
      return { error: 'a composed generator needs a <data>…</data> output template' };
    }
    const resolvedInject = inject ?? DEFAULT_INJECT;
    const pattern = injectFault(resolvedInject);
    if (pattern !== undefined) return { error: pattern };
    const unread = firstUnreadTag(env, COMPOSED_PARTS);
    if (unread !== undefined) return { error: unread };
    const misplaced = firstMisplacedInSequence(env);
    if (misplaced !== undefined) return { error: misplaced };
    const wholeColumn = firstWholeColumnDeclaration(env) ?? firstWholeColumnGen(sequences);
    if (wholeColumn !== undefined) return { error: wholeColumn };
    const unreachable = firstUnreachableParameter(env);
    if (unreachable !== undefined) return { error: unreachable };
    // A `<compute>` sequence carries no <gen> (it derives its value), so it is
    // implicitly allowed here — this is how checksum generators (INN, IBAN,
    // Luhn) live as editable pack data. Its tree is validated at render time by
    // the compute evaluator; the whitelist below only constrains <gen> types.
    for (const spec of sequences) {
      const badType = firstDisallowedType(spec, COMPOSED_GEN_TYPES);
      if (badType !== undefined) {
        return {
          error: COUNTERS.includes(badType)
            ? counterRefusal(badType)
            : `generator uses <gen type="${badType}"> which is not allowed inside a pack generator`,
        };
      }
    }
    const validate = findChildElement(env.content(), 'valid');
    const place = firstRowPlace(sequences, outputText, resolvedInject, validate);
    if (place !== undefined) return { error: place };
    const undeclared = firstUndeclaredName(sequences, outputText, resolvedInject);
    if (undeclared !== undefined) return { error: undeclared };
    return {
      generator: {
        body: {
          kind: 'composed',
          sequences,
          output: outputText,
          inject: resolvedInject,
          ...(validate ? { validate } : {}),
        },
        draws: drawsOf(sequences),
        ...sharesOf(
          sequences.flatMap((spec) => [...gensOf(spec)]),
          sequences.flatMap((spec) => [...mixesOf(spec)].map((mix) => mix.attrs['percent'])),
        ),
      },
    };
  }

  // Single-primitive form: one bare <gen>.
  const gen = findBareGen(env);
  if (!gen) {
    return { error: 'generator body must contain a <gen> or <sequence>…</sequence> + <data>' };
  }
  const unread = firstUnreadTag(env, SINGLE_PARTS);
  if (unread !== undefined) return { error: unread };
  const attrs = extractAttrs(gen.attr());
  const type = attrs['type'] ?? '';
  if (type.length === 0) {
    return { error: '<gen> in a generator body is missing a "type" attribute' };
  }
  if (COUNTERS.includes(type)) return { error: counterRefusal(type) };
  if (!PRIMITIVE_GENERATOR_TYPES.includes(type)) {
    return {
      error:
        `generator type "${type}" is not supported as a single-<gen> body ` +
        `(supported: ${PRIMITIVE_GENERATOR_TYPES.join(', ')}); ` +
        'to reference data, use <sequence>…</sequence> + <data>',
    };
  }
  const single: GenSpec = { type, attrs };
  const wholeColumn = wholeColumnOnGen(single);
  if (wholeColumn !== undefined) return { error: wholeColumn };
  // A single `<gen percent="…">` apportions its own quota over the column too.
  return {
    generator: { body: { kind: 'single', gen: single }, draws: [], ...sharesOf([single], []) },
  };
}

/** The tags a body is made of, and how often each may stand in it. */
type BodyParts = Readonly<Record<string, 'once' | 'many'>>;

const SINGLE_PARTS: BodyParts = { gen: 'once' };
const COMPOSED_PARTS: BodyParts = {
  sequence: 'many',
  mix: 'many',
  switch: 'many',
  data: 'once',
  valid: 'once',
};

/**
 * A tag at the top of the body that nothing reads: a second `<data>`, a `<block>`, a misspelt one.
 *
 * Such a tag was dropped without a word, and so was the first of two sequences with one name: a
 * pack is read by people who did not write it, and what it leaves out they cannot see.
 */
function firstUnreadTag(env: OpenCloseElementContext, parts: BodyParts): string | undefined {
  const seen = new Set<string>();
  const declared = new Set<string>();
  for (const el of contentElements(env.content())) {
    const tag = childTagName(el);
    if (tag === null) continue;
    const times = Object.hasOwn(parts, tag) ? parts[tag] : undefined;
    if (times === undefined) {
      return (
        `generator body has <${tag}> at its top level, where nothing reads it. A body is one ` +
        '<gen>, or <sequence>, <mix> and <switch> tags with one <data> and at most one <valid>.'
      );
    }
    if (times === 'once' && seen.has(tag)) {
      return `generator body has a second <${tag}>, and only the first is read. Write one.`;
    }
    seen.add(tag);
    const k = elementKind(el);
    const name = !k || k.kind === 'data' ? undefined : extractAttrs(k.node.attr())['name'];
    if (times === 'once' || name === undefined || name === '') continue;
    if (declared.has(name)) {
      return `generator body declares "${name}" twice, and only the last is read. Rename one.`;
    }
    declared.add(name);
  }
  return undefined;
}

/**
 * Constructs that belong somewhere other than directly inside a `<sequence>`.
 *
 * The same five the validator refuses in a config with TDC013, and refused here
 * for the same reason — except that in a pack body nothing was refusing them at
 * all. A `<mix>` written inside a pack's `<sequence>` produced no value and no
 * complaint: `${{p.m}}` reached the output as eight literal characters, which is
 * the one outcome worse than an error, because the run looks like it worked.
 *
 * Distribution is an env-level construct: a pack declares its own shares with a
 * `<mix>` at the top of its body, beside the sequences rather than inside one.
 */
const MISPLACED_IN_SEQUENCE: readonly string[] = ['mix', 'switch', 'case', 'default', 'map'];

function firstMisplacedInSequence(env: OpenCloseElementContext): string | undefined {
  for (const el of contentElements(env.content())) {
    const k = elementKind(el);
    // Only a paired `<sequence>…</sequence>` can hold anything at all, so a
    // self-closing one has nothing to be misplaced inside it.
    if (k?.kind !== 'open' || elementName(k.node) !== 'sequence') continue;

    for (const child of contentElements(k.node.content())) {
      const name = childTagName(child);
      if (name === null || !MISPLACED_IN_SEQUENCE.includes(name)) continue;
      return (
        `generator has <${name}> directly inside <sequence>, which is not allowed. ` +
        'A <mix> or <switch> is a named construct of its own — declare it beside the ' +
        'sequences in the pack body and reach it as ${{Name}}.'
      );
    }
  }
  return undefined;
}

/**
 * Whole-COLUMN declarations, which a pack body cannot honour.
 *
 * A pack describes how to build ONE value and is asked for one per row. These
 * two say something about the column as a whole — which values may repeat across
 * rows, and in what order they come out — and answering that needs the row count
 * and every other row, neither of which a pack has. Worse, one pack can be drawn
 * from by several sequences in one config, so there is no single column for the
 * pack to be speaking about.
 *
 * They were accepted and silently ignored, which is the failure that costs a
 * pack author the most time: the file says what they meant, the output does not
 * do it, and nothing anywhere says why. Uniqueness and order belong to the config
 * drawing from the pack, where `uniq=` and `order=` already work.
 *
 * `<distinct>` is deliberately NOT here. It reads like a sibling of `uniq=` and
 * is not one: it constrains fields against each other WITHIN one row, which is
 * exactly what a pack can answer on its own — and five shipped full-name packs
 * rely on it to keep a person's two surnames from coming out the same.
 */
const WHOLE_COLUMN_ATTRS: readonly string[] = ['uniq', 'order'];

function firstWholeColumnDeclaration(env: OpenCloseElementContext): string | undefined {
  for (const el of contentElements(env.content())) {
    const k = elementKind(el);
    if (!k || k.kind === 'data' || elementName(k.node) !== 'sequence') continue;

    const attrs = extractAttrs(k.node.attr());
    const named = attrs['name'];
    const where = named === undefined ? '<sequence>' : `<sequence name="${named}">`;
    const found = wholeColumnAttr(attrs, where);
    if (found !== undefined) return found;
  }
  return undefined;
}

function wholeColumnAttr(
  attrs: Readonly<Record<string, string | undefined>>,
  where: string,
): string | undefined {
  for (const attr of WHOLE_COLUMN_ATTRS) {
    if ((attrs[attr] ?? '').trim() === '') continue;
    return (
      `generator declares ${attr}= on ${where}, which a pack cannot honour: a pack builds ` +
      `ONE value and is asked for one per row, while ${attr}= is a property of the whole ` +
      'column. Declare it on the sequence in the config that draws from this pack instead.'
    );
  }
  return undefined;
}

/** The same two written on a `<gen>`, where they were still accepted and did nothing. */
function wholeColumnOnGen(gen: GenSpec): string | undefined {
  const named = gen.attrs['name'];
  return wholeColumnAttr(gen.attrs, named === undefined ? '<gen>' : `<gen name="${named}">`);
}

function firstWholeColumnGen(specs: readonly SequenceSpec[]): string | undefined {
  for (const spec of specs) {
    for (const gen of gensOf(spec)) {
      const found = wholeColumnOnGen(gen);
      if (found !== undefined) return found;
    }
  }
  return undefined;
}

/**
 * The names that say which row it is. `_total` is not one of them: it is the same on every row.
 *
 * A pack is asked for one value at a time, so these spoke of that one value: `_count` was 1 on
 * every row, and beside a `percent=`, where the body is laid out over the column, the row's number.
 */
const ROW_PLACES: readonly string[] = ['_count', '_first', '_last'];

function firstRowPlace(
  specs: readonly SequenceSpec[],
  output: string,
  inject: string,
  validate: OpenCloseElementContext | undefined,
): string | undefined {
  const printed = [...specs.flatMap((spec) => [...caseTextsOf(spec)]), output].flatMap((text) =>
    interpolatedNames(text, inject),
  );
  const texts = [
    ...specs.flatMap((spec) => columnTextsOf(spec)),
    ...(validate ? fieldNamesIn(validate) : []),
    ...printed,
  ];
  const read = ROW_PLACES.find((name) => texts.some((text) => mentions(text, name)));
  if (read === undefined) return undefined;
  return (
    `generator reads ${read}, which a pack cannot honour: a pack builds ONE value and is asked ` +
    `for one per row, while ${read} says which row of the run it is. Read it in the config that ` +
    'draws from this pack instead.'
  );
}

/**
 * A `${{Name}}` that names no sequence of the pack.
 *
 * It was printed as it is written, on every row, with exit 0. A config's own `<data>` has been
 * refused for it for long (TDC193); a pack is read by people who did not write it, so it is
 * worse there. A caller cannot supply the name either: a parameter replaces a sequence the pack
 * declares.
 */
function firstUndeclaredName(
  specs: readonly SequenceSpec[],
  output: string,
  inject: string,
): string | undefined {
  const { known, valueless } = namesOf(specs);
  const texts = [...specs.flatMap((spec) => [...caseTextsOf(spec)]), output];
  for (const name of texts.flatMap((text) => interpolatedNames(text, inject))) {
    if (name === '' || known.has(name) || BUILTIN_SEQUENCES.includes(name)) continue;
    const shown = inject.replace(
      /^(.+)%(.+)$/,
      (_, open: string, close: string) => `${open}${name}${close}`,
    );
    const fields = valueless.get(name);
    if (fields !== undefined) {
      return (
        `<data> prints ${shown}, and "${name}" has fields but no value of its own — it would ` +
        `be printed literally. Its fields: ${fields.map((f) => `${name}.${f}`).join(', ')}.`
      );
    }
    return (
      `<data> prints ${shown}, and the pack declares no sequence "${name}" — it would be ` +
      'printed literally. Declare it in the pack, or give the header another inject: if the ' +
      'text itself is wanted.'
    );
  }
  return undefined;
}

/**
 * A `<sequence>` whose name the ENGINE reads off the calling `<gen>` first.
 *
 * A pack's parameters ARE its sequence names: `domain="example.test"` replaces
 * the sequence called `domain`. But a handful of names are read by the engine
 * before the pack ever runs — `local=` is the locale override, `order=` and
 * `case=` and `mask=` are wrappers around whatever the pack produces — so a
 * sequence called one of those can never be set from outside. The pack works;
 * the parameter simply does not exist, and the reference table generated from
 * the pack bodies listed it as if it did.
 *
 * Measured before this was added: 34 shipped packs were in that state.
 * `common.internet.email` declared `local`, so the documented `local=` silently
 * chose a LOCALE instead of the address's local part; 32 street-name packs
 * declared `type`, which cannot even be written twice on one tag; and
 * `france.docs.nir` declared `order`. All three were renamed — `user`, `kind`,
 * `serial` — and the output of every one of the 34 is byte-identical, because a
 * pack's internal sequence name reaches nothing outside the pack.
 *
 * An error rather than a warning: unlike a caller's mistake, this is the pack
 * author's, it is decidable from the file alone, and shipping it means shipping
 * a parameter nobody can use.
 */
function firstUnreachableParameter(env: OpenCloseElementContext): string | undefined {
  for (const el of contentElements(env.content())) {
    const k = elementKind(el);
    if (!k || k.kind === 'data' || elementName(k.node) !== 'sequence') continue;
    const name = extractAttrs(k.node.attr())['name'];
    if (name === undefined || !RESERVED_TEMPLATE_ATTRS.has(name)) continue;
    return (
      `generator declares <sequence name="${name}">, and "${name}" is read by the engine ` +
      'off the calling <gen> before this pack runs, so no caller can ever set it. Rename ' +
      "the sequence: a pack's parameters are its sequence names, and this one is taken."
    );
  }
  return undefined;
}

/** Every address the body draws from, each once. */
function drawsOf(specs: readonly SequenceSpec[]): PackDraw[] {
  const draws = new Map<string, PackDraw>();
  for (const gen of specs.flatMap((spec) => [...gensOf(spec)])) {
    const address = gen.attrs['value'] ?? '';
    if (gen.type !== 'template' || address === '') continue;
    const local = gen.attrs['local'];
    draws.set(`${address}|${local ?? ''}`, { address, local });
  }
  return [...draws.values()];
}

function firstDisallowedType(spec: SequenceSpec, allowed: readonly string[]): string | undefined {
  for (const g of gensOf(spec)) {
    if (!allowed.includes(g.type)) return g.type;
  }
  return undefined;
}

function findOutputData(env: OpenCloseElementContext): string | undefined {
  for (const el of contentElements(env.content())) {
    const k = elementKind(el);
    if (k?.kind === 'data') return extractDataText(k.node);
  }
  return undefined;
}

function findBareGen(env: OpenCloseElementContext) {
  for (const el of contentElements(env.content())) {
    const k = elementKind(el);
    if (!k || k.kind === 'data') continue;
    if (elementName(k.node) === 'gen') return k.node;
  }
  return undefined;
}

function findEnv(doc: DocumentContext): OpenCloseElementContext | undefined {
  for (const el of doc.element()) {
    const k = elementKind(el);
    if (k?.kind !== 'open' || elementName(k.node) !== 'tdc') continue;
    return findChildElement(k.node.content(), 'env');
  }
  return undefined;
}
