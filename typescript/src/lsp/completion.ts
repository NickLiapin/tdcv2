/**
 * The completion brain: (document text, cursor) → autocomplete items.
 *
 * Pure and dependency-free. Where the caret stands is read off the tags before
 * it (`tag-scan.ts`), not off a parse: the document is half-typed and invalid,
 * and a full parse would often fail. The names of sequences for `parent=` come
 * from the same scan of the whole document.
 *
 * Contexts detected:
 *   - `<` (+ partial)            → tag names
 *   - `<tag …·`                  → that tag's attribute names
 *   - `attr="·`                  → values for that attribute:
 *       type="·"     → generator types
 *       value="·"    → template paths + pack addresses
 *       parent="·"   → declared sequence names
 *       alphabet="·" → alphabet names
 */

import { ALPHABET_NAMES } from '../unicode/alphabets.js';
import {
  ATTRIBUTE_OWNERS,
  CLOSED_TAG_ATTRIBUTES,
  COMPUTE_ATTRIBUTES,
  COMPUTE_TAGS,
  GEN_ATTRIBUTES,
  KNOWN_CASE_CHILDREN,
  KNOWN_ENV_CHILDREN,
  KNOWN_GEN_TYPES,
  KNOWN_MIX_CHILDREN,
  KNOWN_SWITCH_CHILDREN,
  KNOWN_TDC_CHILDREN,
  KNOWN_TEMPLATE_PATHS,
} from '../validator/index.js';

import { attributeOf, scanTags, selfClosing, type ScannedTag } from './tag-scan.js';
import { CompletionItemKind, type CompletionItem, type Position } from './types.js';

/** A pack address plus its human description, for the value list detail. */
export interface PackAddressInfo {
  readonly address: string;
  readonly description?: string;
}

export interface CompletionContext {
  readonly packAddresses?: readonly PackAddressInfo[];
}

/**
 * Every TDC element — the fallback offer when the caret's surroundings cannot
 * be read (an unknown enclosing tag filters NOTHING: quietly hiding a legal
 * option is the failure context-awareness exists to prevent).
 */
const TAGS: readonly string[] = [
  // structure
  'tdc',
  'env',
  'block',
  // env-level value constructs
  'sequence',
  'mix',
  'switch',
  'distinct',
  'uniq',
  'assert',
  // inside sequence / mix / switch
  'gen',
  'compute',
  'map',
  'case',
  'default',
  // output
  'line',
  'group',
  'data',
  // fixtures (env children)
  'before',
  'after',
  'before_block',
  'after_block',
  'delimiter_block',
  'before_line',
  'after_line',
  'delimiter_line',
];

/**
 * Which tags belong inside which parent. Structural relations come from the
 * validator's own lists; the three the validator checks positively rather
 * than by list (sequence, block, line) are spelled out here with the same
 * content its checks accept. A parent absent from this map filters nothing.
 */
const CHILDREN: ReadonlyMap<string, readonly string[]> = new Map([
  ['tdc', KNOWN_TDC_CHILDREN],
  ['env', KNOWN_ENV_CHILDREN],
  ['mix', KNOWN_MIX_CHILDREN],
  ['switch', KNOWN_SWITCH_CHILDREN],
  ['case', KNOWN_CASE_CHILDREN],
  // The validator checks these three positively (TDC036 wants a <gen>, the
  // named-<data> constant shipped with composed sequences, <compute> is read
  // by findChildElement) rather than against a list.
  ['sequence', ['gen', 'data', 'compute']],
  ['block', ['line', 'group']],
  ['group', ['line', 'group']],
  ['line', ['data']],
  // Env-level wrappers around whole sequences.
  ['distinct', ['sequence']],
  ['uniq', ['sequence']],
]);

/**
 * Attribute names per tag, DERIVED from what the validator accepts.
 *
 * This used to be a hand-written copy, and it drifted the way a hand-written
 * copy always does: `<pool>` was missing entirely, `<line>` had no `each`,
 * `<case>` had no `if`, and `<gen>` was short 34 names — among them `order`
 * and `cycle`, the only two attributes the engine gives to `text` and `file`
 * alone, so type-narrowing had nothing to narrow. Every attribute added to the
 * engine since had to be remembered twice, and the second place was silent
 * when forgotten.
 *
 * Deriving it means autocomplete offers exactly what the validator will accept.
 * `attribute-parity.test.ts` compares the two in both directions, so a name
 * added to one and not the other is a failing test rather than a quiet gap.
 *
 * `compute` is outside the validator's map: it carries no attributes, and is listed here.
 */
const TAG_ATTRIBUTES: Record<string, readonly string[]> = {
  // The compute tags, from the table their evaluator reads them through. One name collides with a
  // tag below — `<group>`, which is also the output's group of lines — so these go first and the
  // output meaning wins outside a `<compute>`; `computeCompletions` picks by where the caret is.
  ...COMPUTE_ATTRIBUTES,
  ...Object.fromEntries([...CLOSED_TAG_ATTRIBUTES].map(([tag, attrs]) => [tag, [...attrs].sort()])),
  // For `<gen>` this is the UNION across generator types; `genAttrCompletions`
  // narrows it by the `type=` already typed.
  gen: [...GEN_ATTRIBUTES].sort(),
  compute: [],
};

export function computeCompletions(
  text: string,
  position: Position,
  ctx: CompletionContext = {},
): CompletionItem[] {
  const { tags, typing } = scanTags(sliceBefore(text, position));
  if (!typing) return []; // caret is in body text, not inside a tag

  if (typing.openQuote !== undefined) {
    const attr = /([A-Za-z_]\w*)\s*=\s*$/.exec(typing.text.slice(0, typing.openQuote))?.[1];
    return attr === undefined ? [] : valueCompletions(attr, text, ctx);
  }

  // Not inside a value → either the tag name or an attribute name.
  const stack = openTags(tags);
  if (/^<\/?(?:[A-Za-z_]\w*)?$/.test(typing.text)) {
    const names = typing.closing ? stack.slice(-1) : tagsFor(stack);
    return names.map((t) => item(t, CompletionItemKind.Keyword));
  }
  if (typing.name === 'gen') return genAttrCompletions(typing);
  const computeAttrs: Readonly<Record<string, readonly string[]>> = COMPUTE_ATTRIBUTES;
  const attrs =
    (stack.includes('compute') ? computeAttrs[typing.name] : undefined) ??
    TAG_ATTRIBUTES[typing.name] ??
    [];
  return attrs.map((a) => item(a, CompletionItemKind.Property));
}

/**
 * Tag names that belong where the caret is, read off the still-open elements
 * before it. A suggestion list reads as permission — offering `tdc` inside a
 * `<sequence>` is how a wrong attribute ends up typed in good faith — so the
 * list is narrowed by the enclosing tag. Two deliberate outs: an enclosing
 * tag this map does not know filters nothing, and anywhere inside a
 * `<compute>` subtree the offer is the compute sub-language.
 */
function tagsFor(stack: readonly string[]): readonly string[] {
  if (stack.includes('compute')) return [...COMPUTE_TAGS];
  const parent = stack[stack.length - 1];
  if (parent === undefined) return ['tdc'];
  return CHILDREN.get(parent) ?? TAGS;
}

/** The elements still open after these tags, outermost first. */
function openTags(tags: readonly ScannedTag[]): string[] {
  const stack: string[] = [];
  for (const tag of tags) {
    if (!tag.finished || tag.name === '') continue;
    if (tag.closing) {
      const at = stack.lastIndexOf(tag.name);
      if (at >= 0) stack.length = at;
    } else if (!selfClosing(tag)) {
      stack.push(tag.name);
    }
  }
  return stack;
}

/**
 * `<gen …>` attributes, narrowed by the `type=` already written. Before a
 * type is chosen nothing is hidden — every generator is still possible, so
 * every attribute stays on offer. The ownership map is the validator's own,
 * so the offer and the later check cannot disagree.
 */
function genAttrCompletions(tag: ScannedTag): CompletionItem[] {
  const all = TAG_ATTRIBUTES['gen'] ?? [];
  const type = attributeOf(tag, 'type');
  const known = type !== undefined && KNOWN_GEN_TYPES.includes(type);
  const attrs = !known
    ? all
    : all.filter((a) => {
        const owners = ATTRIBUTE_OWNERS.get(a);
        return owners === undefined || owners.has(type);
      });
  return attrs.map((a) => item(a, CompletionItemKind.Property));
}

function valueCompletions(
  attrName: string,
  text: string,
  ctx: CompletionContext,
): CompletionItem[] {
  switch (attrName) {
    case 'type':
      return KNOWN_GEN_TYPES.map((t) => item(t, CompletionItemKind.EnumMember));
    case 'value':
      return valueAttrCompletions(ctx);
    case 'parent':
    case 'on': // <switch on="Subject"> — a declared sequence, like parent=
      return sequenceNames(text).map((n) => item(n, CompletionItemKind.Reference));
    case 'alphabet':
      return ALPHABET_NAMES.map((a) => item(a, CompletionItemKind.EnumMember));
    default:
      return [];
  }
}

/**
 * `value="…"` lists the loaded pack addresses plus the builtin template
 * paths — the common case. (`type="preset"` was retired; identifiers are
 * template paths now.)
 */
function valueAttrCompletions(ctx: CompletionContext): CompletionItem[] {
  const packs = (ctx.packAddresses ?? []).map((p) =>
    item(p.address, CompletionItemKind.Value, p.description),
  );
  const builtins = KNOWN_TEMPLATE_PATHS.map((p) => item(p, CompletionItemKind.Value));
  return [...packs, ...builtins];
}

/** Every declared sequence name, above the caret and below it. */
function sequenceNames(text: string): string[] {
  return scanTags(text)
    .tags.filter((tag) => tag.name === 'sequence' && !tag.closing)
    .map((tag) => attributeOf(tag, 'name') ?? '')
    .filter((name) => name !== '');
}

function item(label: string, kind: CompletionItem['kind'], detail?: string): CompletionItem {
  return { label, ...(kind !== undefined ? { kind } : {}), ...(detail ? { detail } : {}) };
}

/** Document text from the start up to (and including) the caret column. */
function sliceBefore(text: string, position: Position): string {
  const lines = text.split('\n');
  if (position.line >= lines.length) return text;
  const head = lines.slice(0, position.line);
  head.push((lines[position.line] ?? '').slice(0, position.character));
  return head.join('\n');
}
