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
import type {
  DataElementContext,
  OpenCloseElementContext,
  SelfClosingElementContext,
} from '../generated/TDCParser.js';
import { attrValueRange, nodeRange } from '../errors/source-map.js';
import { referencesIn } from '../lib/references.js';
import {
  contentElements,
  elementKind,
  elementName,
  extractAttrs,
  findAttr,
  hasDataLiteral,
} from '../processor/walk.js';
import { printedParts } from '../date/format.js';
import { declaresLifetime } from '../sequence/row-pool-count.js';

/** The row's view of one per-row pool, for the checks that run after it is declared. */
export interface RowPoolInfo {
  /** Every field, dotted ones included: `qty`, `product.sku`. */
  readonly fields: readonly string[];
  /**
   * Shared by a group of rows (`per="Day"`, `renew=`) rather than built per row. Such a pool
   * may be drawn from by a `<gen type="pool">` below it, and has `_renewed`.
   */
  readonly group: boolean;
  /** Fields that can be a list on one member (`repeat=`) — a list of lists outside `each`. */
  readonly listFields: ReadonlySet<string>;
}

/** Every field of those pools as the row names it, `Lines.qty` — each of them a list there. */
export function fieldsOfRowPools(
  pools: ReadonlyMap<string, RowPoolInfo> | undefined,
): ReadonlySet<string> {
  return new Set(
    [...(pools ?? [])].flatMap(([pool, info]) => info.fields.map((field) => `${pool}.${field}`)),
  );
}

/** True for a `<pool>` element that declares how long it lives. */
export function isRowPoolNode(node: OpenCloseElementContext): boolean {
  return declaresLifetime(extractAttrs(node.attr()));
}

/** The per-row pools of an `<env>`, by name, collected before the walk so every check sees them. */
export function collectRowPools(
  env: OpenCloseElementContext | undefined,
  poolFields: ReadonlyMap<string, readonly string[]>,
  listFields: ReadonlyMap<string, readonly string[]>,
): Map<string, RowPoolInfo> {
  const found = new Map<string, RowPoolInfo>();
  if (!env) return found;
  for (const child of contentElements(env.content())) {
    const k = elementKind(child);
    if (k?.kind !== 'open' || elementName(k.node) !== 'pool' || !isRowPoolNode(k.node)) continue;
    const name = (extractAttrs(k.node.attr())['name'] ?? '').trim();
    if (name === '') continue;
    const attrs = extractAttrs(k.node.attr());
    const per = (attrs['per'] ?? '').trim();
    const group = attrs['renew'] !== undefined || (per !== '' && per !== 'row');
    const lists = new Set(listFields.get(name) ?? []);
    found.set(name, { fields: poolFields.get(name) ?? [], listFields: lists, group });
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

/**
 * The names the row reads a per-row pool by: every field, and how many members it has — and,
 * for a group pool, whether this row starts a new group.
 */
export function rowPoolNames(name: string, info: RowPoolInfo): string[] {
  const names = [...info.fields.map((f) => `${name}.${f}`), `${name}._length`];
  if (info.group) names.push(`${name}._renewed`);
  return names;
}

/**
 * The row's columns a pool with a lifetime may read: every column declared above it, except
 * under `per="Day"`, where a table is shared by rows that differ in everything but Day — so its
 * members see Day alone. A Day that is not declared above leaves nothing; TDC317 says why.
 */
export function visibleRowColumns(
  attrs: Readonly<Record<string, string>>,
  declared: readonly string[],
): string[] {
  const per = groupColumn(attrs);
  if (per !== undefined) return declared.includes(per) ? [per] : [];
  return [...declared];
}

/** The name of a pool whose members read every column of the row declared above it. */
export function rowReadingPool(
  attrs: Readonly<Record<string, string>>,
  rowColumns: readonly string[] | undefined,
): string | undefined {
  if (rowColumns === undefined || groupColumn(attrs) !== undefined) return undefined;
  return attrs['name']?.trim() ?? '';
}

/** The column a `per="Day"` pool shares its table by; undefined for `per="row"` and `renew=`. */
function groupColumn(attrs: Readonly<Record<string, string>>): string | undefined {
  const per = (attrs['per'] ?? '').trim();
  return attrs['renew'] === undefined && per !== '' && per !== 'row' ? per : undefined;
}

/**
 * Inside a `per="Day"` pool `parent="Day.…"` is asked about the Day the rows share, which is the
 * one they print, so TDC216 has to look at the printed values there. `enterPool` puts the drawn
 * ones back.
 */
export function readKeyAsPrinted(
  attrs: Readonly<Record<string, string>>,
  drawnValues: Map<string, readonly string[]>,
  finiteValues: ReadonlyMap<string, readonly string[]>,
): void {
  const per = groupColumn(attrs);
  if (per === undefined || !drawnValues.has(per)) return;
  const printed = finiteValues.get(per);
  if (printed) drawnValues.set(per, printed);
  else drawnValues.delete(per);
}

/**
 * TDC240: a member of a `per="Day"` pool measures a date from a Day that prints no whole date.
 *
 * The rows of one Day share the table because they print the same Day, so the members measure from
 * what it prints. `DD.MM` prints alike on the same day of two years, and there is no one date
 * behind it.
 */
export function checkMeasuredKey(
  env: OpenCloseElementContext,
  pool: OpenCloseElementContext,
  diagnostics: Diagnostic[],
): void {
  const per = groupColumn(extractAttrs(pool.attr()));
  if (per === undefined) return;
  const format = halfPrintedDate(env, per);
  if (format === undefined) return;
  for (const member of memberNodes(pool)) {
    for (const gen of gensWithin(member)) {
      const attrs = extractAttrs(gen.attr());
      const at = findAttr(gen.attr(), 'of');
      if (!at || attrs['type'] !== 'date' || (attrs['of'] ?? '').trim() !== per) continue;
      diagnostics.push({
        severity: 'error',
        source: 'validator',
        ...attrValueRange(at),
        message: `of="${per}" measures from a date that format="${format}" does not print whole`,
        hint:
          `Every row that prints the same ${per} shares this pool's table, so a member measures ` +
          `from what ${per} prints. Print the year in four digits, the month and the day: ` +
          'format="YYYY-MM-DD".',
        code: 'TDC240',
      });
    }
  }
}

/** The `format=` of the date column `name`, when it leaves out the year or a part of the date. */
function halfPrintedDate(env: OpenCloseElementContext, name: string): string | undefined {
  for (const child of contentElements(env.content())) {
    const k = elementKind(child);
    if (k?.kind !== 'open' || elementName(k.node) !== 'sequence') continue;
    if ((extractAttrs(k.node.attr())['name'] ?? '').trim() !== name) continue;
    // A value put together from several parts is text, and is read as text.
    const [gen, ...others] = gensWithin(k.node);
    if (!gen || others.length > 0 || hasDataLiteral(k.node)) return undefined;
    const attrs = extractAttrs(gen.attr());
    const format = (attrs['format'] ?? '').trim();
    return attrs['type'] === 'date' && format !== '' && printedParts(format) === 0
      ? format
      : undefined;
  }
  return undefined;
}

/** Every `<gen>` inside an element, at any depth. */
function* gensWithin(
  node: OpenCloseElementContext,
): Generator<OpenCloseElementContext | SelfClosingElementContext> {
  for (const child of contentElements(node.content())) {
    const k = elementKind(child);
    if (!k || k.kind === 'data') continue;
    if (elementName(k.node) === 'gen') yield k.node;
    if (k.kind === 'open') yield* gensWithin(k.node);
  }
}

/**
 * TDC321: a list field of a per-row pool read outside an `each` over that pool.
 *
 * `Lines.qty` outside `each` is the list of every member's qty. When `tags` is itself a list on
 * a member, `Lines.tags` would be a list of lists, and a line has no way to print one. Inside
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
  for (const { body } of referencesIn(text)) {
    const ref = body.split('|')[0]?.trim() ?? '';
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
      message: `\${{${ref}}} can be a list on one member of "${pool}", so outside an each over the pool it is a list of lists`,
      hint: `Print it inside <line each="${pool}">, where it is one member's list.`,
      code: 'TDC321',
    });
  }
}

/** The pool's members, a level of `<uniq>`/`<distinct>` looked through. */
export function* memberNodes(pool: OpenCloseElementContext): Generator<OpenCloseElementContext> {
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

/** The pool a sequence's `<gen type="pool">` draws from, when it has exactly that. */
export function poolDrawnBy(seqEl: OpenCloseElementContext): string | undefined {
  for (const child of contentElements(seqEl.content())) {
    const k = elementKind(child);
    if (!k || k.kind === 'data' || elementName(k.node) !== 'gen') continue;
    const attrs = extractAttrs(k.node.attr());
    if (attrs['type'] === 'pool') return (attrs['value'] ?? '').trim();
  }
  return undefined;
}

const GROUP_UNIQ_HINT =
  'The rows of one group draw from the same table and the rows of another from a different one, ' +
  "so there is no one set of members to draw from without replacement. To keep a group's " +
  'members apart, write uniq="true" on a member inside the pool.';

/** TDC325: a `<uniq>` or `<distinct>` member that draws from a group pool. */
export function checkGroupMembersOnGroupPools(
  wrapper: OpenCloseElementContext,
  tag: string,
  rowPools: ReadonlyMap<string, RowPoolInfo>,
  diagnostics: Diagnostic[],
): void {
  for (const el of contentElements(wrapper.content())) {
    const k = elementKind(el);
    if (k?.kind !== 'open' || elementName(k.node) !== 'sequence') continue;
    const pool = poolDrawnBy(k.node);
    if (pool === undefined || rowPools.get(pool)?.group !== true) continue;
    const name = extractAttrs(k.node.attr())['name'] ?? '?';
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...nodeRange(k.node),
      message: `<${tag}> holds <sequence name="${name}">, which draws from "${pool}", a pool shared by a group of rows`,
      hint: GROUP_UNIQ_HINT,
      code: 'TDC325',
    });
  }
}
