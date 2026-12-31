/**
 * The names an expression's list functions read as elements, so `at(Prices, 0)` is a question with
 * an answer rather than TDC260.
 *
 * The rule is the engine's own (`sequence/list-items.ts`): a value is a list when the one `<gen>`
 * that made the whole of it repeats. A name is here when SOME row of it can hold a list — one
 * branch, one `<case>` — because the other rows are then lists of one.
 */

import type { ElementContext, OpenCloseElementContext } from '../generated/TDCParser.js';
import {
  contentElements,
  elementKind,
  elementName,
  extractAttrs,
  constantFieldName,
  extractDataText,
} from '../processor/walk.js';

import { memberNodes, poolDrawnBy, type RowPoolInfo } from './row-pool.js';

/** The names a column publishes its lists under: `''` for its own value, a field by its name. */
type ListPaths = readonly string[];

/** Per pool, the fields that hold a list on one member: `tags`, `product.tags`. */
export type PoolListFields = ReadonlyMap<string, ListPaths>;

function collectPoolListFields(env: OpenCloseElementContext | undefined): PoolListFields {
  // Pools stand in declaration order and a member draws from a pool above, so one pass settles
  // what each pool hands to a reference.
  const byPool = new Map<string, ListPaths>();
  for (const child of env ? contentElements(env.content()) : []) {
    const k = elementKind(child);
    if (k?.kind !== 'open' || elementName(k.node) !== 'pool') continue;
    const members = [...memberNodes(k.node)];
    byPool.set(
      nameOf(k.node),
      members.flatMap((member) => namesOfLists(member, byPool)),
    );
  }
  return byPool;
}

/** Every name in the config that is a list, read from the row, from a pool or inside one. */
export function collectListColumns(
  env: OpenCloseElementContext | undefined,
  rowPools: ReadonlyMap<string, RowPoolInfo>,
  byPool: PoolListFields,
): Set<string> {
  const lists = new Set<string>();
  for (const [pool, info] of rowPools) for (const f of info.fields) lists.add(`${pool}.${f}`);
  // A member is read by its bare name inside the pool and in a filter, and as `Pool.member`
  // inside an `each` over it.
  for (const [pool, fields] of byPool) for (const f of fields) lists.add(f).add(`${pool}.${f}`);
  for (const name of rowLists(env, byPool)) lists.add(name);
  return lists;
}

/**
 * The lists a gen can name from where it stands. Exact, where the set above only lets a name
 * through: outside its pool, the bare name of a member that repeats is another column's.
 */
export class ListNames {
  /** What each pool hands to a reference. */
  public readonly byPool: PoolListFields;
  /** The lists among the columns of the rows — what an `each=` can walk. */
  public readonly inRows: readonly string[];
  /** The columns with a list beside other text, which makes it a part of that text. */
  public readonly inText: readonly string[];

  public constructor(env: OpenCloseElementContext | undefined) {
    this.byPool = collectPoolListFields(env);
    this.inRows = rowLists(env, this.byPool);
    this.inText = env ? [...memberNodes(env)].filter(joinsListWithText).map(nameOf) : [];
  }

  /** In the rows, or among the members of `pool` — which see the row's own only when it has one. */
  public inReach(pool: string | undefined, seesRow: boolean): readonly string[] {
    if (pool === undefined) return this.inRows;
    const members = this.byPool.get(pool) ?? [];
    return seesRow ? [...members, ...this.inRows] : members;
  }
}

/** The lists among the columns of the rows, under the names the rows read them by. */
function rowLists(
  env: OpenCloseElementContext | undefined,
  byPool: PoolListFields,
): readonly string[] {
  return env ? [...memberNodes(env)].flatMap((column) => namesOfLists(column, byPool)) : [];
}

/** The names of one column that are lists, the record of a pool it draws included. */
function namesOfLists(column: OpenCloseElementContext, byPool: PoolListFields): string[] {
  const name = nameOf(column);
  if (name === '') return [];
  const drawn = elementName(column) === 'sequence' ? poolDrawnBy(column) : undefined;
  const paths = drawn === undefined ? listPaths(column) : (byPool.get(drawn) ?? []);
  return paths.map((path) => (path === '' ? name : `${name}.${path}`));
}

/** The `name=` of an element. */
export function nameOf(node: OpenCloseElementContext): string {
  return (extractAttrs(node.attr())['name'] ?? '').trim();
}

/** Which of a column's own value and named fields can be a list. */
function listPaths(column: OpenCloseElementContext): ListPaths {
  const tag = elementName(column);
  if (tag === 'mix' || tag === 'switch') return choiceHoldsList(column) ? [''] : [];
  const paths: string[] = [];
  let parts = 0;
  let ownRepeats = false;
  let branches = false;
  for (const part of bodyOf(column)) {
    const attrs = attrsOf(part);
    const field = (attrs['name'] ?? '').trim();
    const repeats = (attrs['repeat'] ?? '').trim() !== '';
    if (field !== '') {
      if (repeats) paths.push(field);
      continue;
    }
    parts += 1;
    branches ||= attrs['if'] !== undefined;
    ownRepeats ||= repeats;
  }
  // One part makes the value alone, and so does the one branch of several a row takes.
  if (ownRepeats && (branches || parts === 1)) paths.push('');
  return paths;
}

/** Can some `<case>` of a `<mix>` or `<switch>` fill a row with a list? */
function choiceHoldsList(choice: OpenCloseElementContext): boolean {
  return contentElements(choice.content()).some((child) => {
    const k = elementKind(child);
    if (k?.kind !== 'open') return false;
    const parts = bodyOf(k.node);
    const [part] = parts;
    if (!part || parts.length !== 1) return false;
    if ((attrsOf(part)['repeat'] ?? '').trim() !== '') return true;
    const inner = elementKind(part);
    if (inner?.kind !== 'open') return false;
    const tag = elementName(inner.node);
    return (tag === 'mix' || tag === 'switch') && choiceHoldsList(inner.node);
  });
}

/** Does a `repeat=` stand beside other parts of the value, in the column's body or in a case? */
function joinsListWithText(column: OpenCloseElementContext): boolean {
  const tag = elementName(column);
  if (tag === 'mix' || tag === 'switch') {
    return contentElements(column.content()).some((child) => {
      const k = elementKind(child);
      return k?.kind === 'open' && joinsListWithText(k.node);
    });
  }
  const parts = bodyOf(column).filter((part) => (attrsOf(part)['name'] ?? '').trim() === '');
  return (
    (parts.length > 1 && parts.some((part) => (attrsOf(part)['repeat'] ?? '').trim() !== '')) ||
    parts.some((part) => {
      const k = elementKind(part);
      return k?.kind === 'open' && elementName(k.node) !== 'gen' && joinsListWithText(k.node);
    })
  );
}

/** The gens and literals of a body, `<distinct>` looked through. */
export function bodyOf(node: OpenCloseElementContext): ElementContext[] {
  return contentElements(node.content()).flatMap((child) => {
    const k = elementKind(child);
    if (!k) return [];
    if (k.kind === 'data') {
      // A constant field makes no part of the value and is never a list; neither is empty text.
      const literal = constantFieldName(k.node) === undefined && extractDataText(k.node) !== '';
      return literal ? [child] : [];
    }
    if (k.kind === 'open' && elementName(k.node) === 'distinct') return bodyOf(k.node);
    return [child];
  });
}

/** The attributes of one part of a body; a `<data>` has none here. */
export function attrsOf(child: ElementContext): Readonly<Record<string, string>> {
  const k = elementKind(child);
  return k && k.kind !== 'data' ? extractAttrs(k.node.attr()) : {};
}
