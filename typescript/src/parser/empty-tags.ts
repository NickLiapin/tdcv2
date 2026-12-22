/**
 * `<line/>` is `<line></line>`: a tag that holds other tags and holds none.
 *
 * The grammar has two productions for an element, with a body and without one, and everything
 * after the parser asks for the one with a body — so an empty container written the short way was
 * nobody's. In `<block>` it was refused as "`<line>` is not allowed directly inside `<block>`"
 * beside a note that says a `<line>` belongs there; in a fixture, or as a `<mix/>` or a `<pool/>`
 * under `<env>`, it vanished without a word. Rewriting it once, right after the parse, is what
 * keeps every later reader from having to know that there are two spellings.
 *
 * Not rewritten, because they have an answer of their own: `<env/>` and `<block/>` (TDC014),
 * `<sequence/>` (TDC036), and `<gen/>`, which is a leaf. A `<compute>` is not entered — its tags
 * are a language of their own, `<group>` and `<default>` included. The formatter parses for itself
 * and prints the spelling the author chose.
 */

import type { ParserRuleContext } from 'antlr4ng';

import {
  ElementContext,
  OpenCloseElementContext,
  SelfClosingElementContext,
} from '../generated/TDCParser.js';

/** The tags whose self-closing form means the same as an empty body. */
const CONTAINERS: ReadonlySet<string> = new Set([
  'line',
  'group',
  'case',
  'default',
  'mix',
  'switch',
  'pool',
  'uniq',
  'distinct',
]);

/** Give every self-closed container under `root` the node an empty body would have. */
export function openEmptyContainers(root: ParserRuleContext): void {
  for (const [i, child] of root.children.entries()) {
    if (child instanceof SelfClosingElementContext && root instanceof ElementContext) {
      if (CONTAINERS.has(child._name?.text ?? '')) root.children[i] = opened(child, root);
      continue;
    }
    if (child instanceof OpenCloseElementContext && child._name?.text === 'compute') continue;
    if ('children' in child) openEmptyContainers(child as ParserRuleContext);
  }
}

/** The same tag at the same place in the source, as an element with nothing in it. */
function opened(tag: SelfClosingElementContext, parent: ElementContext): OpenCloseElementContext {
  const open = new OpenCloseElementContext(parent, tag.invokingState);
  open._name = tag._name ?? null;
  open.start = tag.start;
  open.stop = tag.stop;
  open.children.push(...tag.children);
  return open;
}
