/**
 * Can a `<compute>` tree come out as an empty text on some row? Asked by a typed output, which
 * has to know before the first row whether the column holds blanks.
 *
 * Answered from the tree alone: `blank` says which columns can be empty.
 */

import type { ElementContext, OpenCloseElementContext } from '../generated/TDCParser.js';
import { applyMask, applySlice } from '../format/transforms.js';
import type { AttrMap } from '../processor/attrs.js';
import { contentElements, elementKind, elementName, extractAttrs } from '../processor/walk.js';
import { attrOf } from './attributes.js';

/**
 * Tags that never hand on an empty text: a number, and the two that only choose — a `<test>`
 * between branches, an `<index>` into a list.
 */
const NEVER: ReadonlySet<string> = new Set([
  'int',
  'current_index',
  'length',
  'add',
  'multiply',
  'subtract',
  'mod',
  'divide',
  'to_number',
  'test',
  'index',
]);

type Blank = (name: string) => boolean;

export function computeCanBeBlank(element: OpenCloseElementContext, blank: Blank): boolean {
  return slotCanBeBlank(contentElements(element.content()), blank, new Map());
}

/** What a tag holds: `<let>` bindings, then the expression that is its value, or its branches. */
function slotCanBeBlank(
  children: readonly ElementContext[],
  blank: Blank,
  outer: ReadonlyMap<string, boolean>,
): boolean {
  const vars = new Map(outer);
  let result = false;
  for (const child of children) {
    const tag = tagOf(child);
    if (tag?.name === 'let') {
      const bound = slotCanBeBlank(tag.children, blank, vars);
      vars.set(attrOf(tag.attrs, 'let', 'name') ?? '', bound);
    } else {
      result ||= tagCanBeBlank(tag, blank, vars);
    }
  }
  return result;
}

function tagCanBeBlank(
  tag: Tag | undefined,
  blank: Blank,
  vars: ReadonlyMap<string, boolean>,
): boolean {
  if (!tag || NEVER.has(tag.name)) return false;
  const { attrs, children } = tag;
  const inside = (): boolean => slotCanBeBlank(children, blank, vars);
  switch (tag.name) {
    case 'str':
      return (attrOf(attrs, 'str', 'v') ?? '') === '';
    case 'field':
      return blank(attrOf(attrs, 'field', 'name') ?? '');
    case 'use':
      return vars.get(attrOf(attrs, 'use', 'name') ?? '') === true;
    case 'concat':
      return children.every((child) => tagCanBeBlank(tagOf(child), blank, vars));
    case 'pad':
      return Number(attrOf(attrs, 'pad', 'width') ?? '0') < 1 && inside();
    case 'mask': {
      const pattern = attrOf(attrs, 'mask', 'pattern') ?? '';
      return (inside() && applyMask(pattern, '') === '') || applyMask(pattern, 'x') === '';
    }
    case 'slice': {
      const to = attrOf(attrs, 'slice', 'to');
      const from = Number(attrOf(attrs, 'slice', 'from') ?? '0');
      return inside() || applySlice('x', from, to === undefined ? undefined : Number(to)) === '';
    }
    case 'replace':
      return inside() || (attrOf(attrs, 'replace', 'to') ?? '') === '';
    // Everything else hands on what is inside it: a case, a list, a branch of a <choose>.
    default:
      return inside();
  }
}

interface Tag {
  readonly name: string;
  readonly attrs: AttrMap;
  readonly children: readonly ElementContext[];
}

function tagOf(element: ElementContext): Tag | undefined {
  const k = elementKind(element);
  if (!k || k.kind === 'data') return undefined;
  return {
    name: elementName(k.node),
    attrs: extractAttrs(k.node.attr()),
    children: k.kind === 'open' ? contentElements(k.node.content()) : [],
  };
}
