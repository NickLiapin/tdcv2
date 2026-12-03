/**
 * `<pool per="row">` — a pool built again for every row, and owned by it.
 *
 * Its body is checked exactly as a run-wide pool's is (that is the point of making it a pool):
 * the same member checks, the same codes. Three things differ, and they are what this module is
 * for:
 *
 *   1. A member may read a column of its ROW, declared above the pool — the visit that comes
 *      after the patient's own admission. A run-wide pool is built before any row exists and
 *      sees only its own fields; this one is built inside a row. So a name means two things at
 *      most once: a field that is also a row column is TDC320 rather than a guess.
 *   2. The row reads the pool back by its fields, `Lines.qty` and `Lines._length`, from every
 *      column and line declared below it.
 *   3. It is never drawn from. A reference takes ONE member per row from a table every row
 *      shares; a per-row pool is the row's own list, and there is no single member to take
 *      (TDC319).
 */

import type { Diagnostic } from '../errors/index.js';
import type { DataElementContext, OpenCloseElementContext } from '../generated/TDCParser.js';
import { attrValueRange, nodeRange } from '../errors/source-map.js';
import {
  contentElements,
  elementKind,
  elementName,
  extractAttrs,
  findAttr,
} from '../processor/walk.js';
import { declaresLifetime } from '../sequence/row-pool-count.js';

/** The row's view of one per-row pool, for the checks that run after it is declared. */
export interface RowPoolInfo {
  /** Every field, dotted ones included: `qty`, `product.sku`. */
  readonly fields: readonly string[];
  /** Fields that are lists on every member (`repeat=`) — a list of lists outside `each`. */
  readonly listFields: ReadonlySet<string>;
}

/** True for a `<pool>` element that declares how long it lives. */
export function isRowPoolNode(node: OpenCloseElementContext): boolean {
  return declaresLifetime(extractAttrs(node.attr()));
}

/** The per-row pools of an `<env>`, by name, collected before the walk so every check sees them. */
export function collectRowPools(
  env: OpenCloseElementContext | undefined,
  poolFields: ReadonlyMap<string, readonly string[]>,
): Map<string, RowPoolInfo> {
  const found = new Map<string, RowPoolInfo>();
  if (!env) return found;
  for (const child of contentElements(env.content())) {
    const k = elementKind(child);
    if (k?.kind !== 'open' || elementName(k.node) !== 'pool' || !isRowPoolNode(k.node)) continue;
    const name = (extractAttrs(k.node.attr())['name'] ?? '').trim();
    if (name === '') continue;
    const listFields = new Set<string>();
    for (const member of memberNodes(k.node)) {
      const field = (extractAttrs(member.attr())['name'] ?? '').trim();
      if (field !== '' && repeats(member)) listFields.add(field);
    }
    found.set(name, { fields: poolFields.get(name) ?? [], listFields });
  }
  return found;
}

/**
 * TDC320: a member named like a row column declared above the pool.
 *
 * Inside the pool both are readable, so `Id` would be the member's field in one expression and
 * the row's column in the reader's head. Refused rather than resolved by a precedence rule
 * nobody reads.
 */
export function checkRowPoolFieldNames(
  pool: OpenCloseElementContext,
  rowColumns: readonly string[],
  diagnostics: Diagnostic[],
): void {
  const poolName = extractAttrs(pool.attr())['name'] ?? '';
  for (const member of memberNodes(pool)) {
    const at = findAttr(member.attr(), 'name');
    const field = (extractAttrs(member.attr())['name'] ?? '').trim();
    if (!at || field === '' || !rowColumns.includes(field)) continue;
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(at),
      message: `"${field}" in per-row pool "${poolName}" is also a column of the row`,
      hint: `Inside the pool a name that is not one of its fields reads the row's column, so "${field}" would mean two things. Rename the field.`,
      code: 'TDC320',
    });
  }
}

/** The names the row reads a per-row pool by: every field, and how many members it has. */
export function rowPoolNames(name: string, info: RowPoolInfo): string[] {
  return [...info.fields.map((f) => `${name}.${f}`), `${name}._length`];
}

/**
 * TDC321: a list field of a per-row pool read outside an `each` over that pool.
 *
 * `Lines.qty` outside `each` is the list of every member's qty. When `tags` is itself a list on
 * each member, `Lines.tags` would be a list of lists, and a line has no way to print one. Inside
 * `each="Lines"` it is one member's list, which prints like any other.
 */
export function checkRowPoolListRefs(
  text: string,
  node: DataElementContext,
  rowPools: ReadonlyMap<string, RowPoolInfo>,
  walked: readonly string[],
  diagnostics: Diagnostic[],
): void {
  if (rowPools.size === 0) return;
  for (const m of text.matchAll(/\$\{\{([^}]*)\}\}/g)) {
    const ref = (m[1] ?? '').split('|')[0]?.trim() ?? '';
    const dot = ref.indexOf('.');
    if (dot < 0) continue;
    const pool = ref.slice(0, dot);
    const field = ref.slice(dot + 1);
    const info = rowPools.get(pool);
    if (!info?.listFields.has(field) || walked.includes(pool)) continue;
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...nodeRange(node),
      message: `\${{${ref}}} is a list on every member of "${pool}", so outside an each over the pool it is a list of lists`,
      hint: `Print it inside <line each="${pool}">, where it is one member's list.`,
      code: 'TDC321',
    });
  }
}

/** The pool's members, a level of `<uniq>`/`<distinct>` looked through. */
function* memberNodes(pool: OpenCloseElementContext): Generator<OpenCloseElementContext> {
  for (const child of contentElements(pool.content())) {
    const k = elementKind(child);
    if (k?.kind !== 'open') continue;
    const tag = elementName(k.node);
    if (tag === 'sequence' || tag === 'mix' || tag === 'switch') {
      yield k.node;
      continue;
    }
    if (tag !== 'uniq' && tag !== 'distinct') continue;
    for (const inner of contentElements(k.node.content())) {
      const ik = elementKind(inner);
      if (ik?.kind === 'open') yield ik.node;
    }
  }
}

/** A member whose generator makes a list — `repeat=` on any of its `<gen>`s. */
function repeats(member: OpenCloseElementContext): boolean {
  for (const child of contentElements(member.content())) {
    const k = elementKind(child);
    if (k && k.kind !== 'data' && elementName(k.node) === 'gen') {
      if ((extractAttrs(k.node.attr())['repeat'] ?? '').trim() !== '') return true;
    }
  }
  return false;
}

/**
 * Every name that is a list: a `<sequence>` whose generator repeats, and every field of every
 * per-row pool. An expression's list functions read these as elements, so `at(Prices, 0)` is
 * a question with an answer rather than TDC260.
 */
export function collectListColumns(
  env: OpenCloseElementContext | undefined,
  rowPools: ReadonlyMap<string, RowPoolInfo>,
): Set<string> {
  const lists = new Set<string>();
  for (const [pool, info] of rowPools) for (const f of info.fields) lists.add(`${pool}.${f}`);
  if (!env) return lists;
  const visit = (node: OpenCloseElementContext): void => {
    const name = (extractAttrs(node.attr())['name'] ?? '').trim();
    if (name !== '' && elementName(node) === 'sequence' && repeats(node)) lists.add(name);
  };
  for (const child of contentElements(env.content())) {
    const k = elementKind(child);
    if (k?.kind !== 'open') continue;
    const tag = elementName(k.node);
    if (tag === 'sequence') visit(k.node);
    if (tag !== 'uniq' && tag !== 'distinct') continue;
    for (const inner of contentElements(k.node.content())) {
      const ik = elementKind(inner);
      if (ik?.kind === 'open') visit(ik.node);
    }
  }
  return lists;
}
