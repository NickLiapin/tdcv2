/**
 * What a column reads while it is being built has to be declared above it.
 *
 * A `filter=`, a pack address with a `${{Field}}` in it and a `<data>` inside a `<case>` are all
 * answered while their own column is built. The in-memory engine builds the columns in the order
 * they are declared, so a name declared below does not exist yet: a filter found no member, an
 * address found no pack, and a case printed the braces. The streaming engines build a column when
 * it is asked for, so the same config worked there — and two filters that read each other asked
 * for each other until the stack ran out.
 *
 * `if=` answers this with TDC308 and `running`, `stat`, `formula` and `of=` with TDC240. The
 * three places here take TDC240's words, on every engine, before a row is drawn.
 */

import type jsep from 'jsep';

import { type Diagnostic, attrValueRange, nodeRange } from '../errors/index.js';
import type {
  DataElementContext,
  OpenCloseElementContext,
  SelfClosingElementContext,
} from '../generated/TDCParser.js';
import { formatCandidates } from '../errors/suggestions.js';

import { eachNode, pathOf } from '../expr/chain.js';
import { parseExpression } from '../expr/parse.js';
import { checkRecordRead } from './expr-reads.js';
import { BUILTIN_SEQUENCES } from './known.js';
import { checkTableRead, listSubjects } from './pool-reads.js';

/** What the walk knows about names at the place being checked. */
export interface NameScopeCtx {
  readonly declaredSequences: readonly string[];
  /** The `<pool>` being walked, whose members read each other and nothing below them. */
  readonly currentPool?: string | undefined;
  /** Where that pool's names start in `declaredSequences`. */
  readonly poolNamesFrom?: number | undefined;
  /** While a pool with a lifetime is walked: the row's columns its members may also read. */
  readonly rowColumns?: readonly string[] | undefined;
  /** The same pool, when those are all the columns declared above it. */
  readonly rowPool?: string | undefined;
  readonly poolFields: ReadonlyMap<string, readonly string[]>;
}

/** The names readable at one place, taken while the walk stands there. */
export interface NameScope {
  /** Declared above this place, so already built. */
  readonly above: readonly string[];
  /** Every name of the pool this place is in; undefined at the top level, where it is the run's. */
  readonly all?: readonly string[] | undefined;
  /** That pool, when its members read the columns of the row declared above it. */
  readonly rowPool?: string | undefined;
}

/** The run's columns without what the pool itself publishes: `Lines.qty` is no column to a member. */
export function columnsBeside(pool: string, declared: readonly string[]): string[] {
  return declared.filter((name) => !name.startsWith(`${pool}.`));
}

/** Every name to look a reading up in: one that is here and not above is declared below. */
export function namesAround(scope: NameScope, declared: readonly string[]): readonly string[] {
  if (scope.all === undefined) return declared;
  if (scope.rowPool === undefined) return scope.all;
  return [...scope.all, ...columnsBeside(scope.rowPool, declared)];
}

export function nameScope(ctx: NameScopeCtx): NameScope {
  if (ctx.currentPool === undefined) return { above: [...ctx.declaredSequences] };
  const row = ctx.rowColumns ?? [];
  return {
    above: [...row, ...ctx.declaredSequences.slice(ctx.poolNamesFrom ?? 0)],
    all: [...row, ...(ctx.poolFields.get(ctx.currentPool) ?? [])],
    rowPool: ctx.rowPool,
  };
}

/** `Doctor.dept` is readable as itself, and `Gender.Male` through the column it asks about. */
function rootOf(name: string): string {
  const dot = name.indexOf('.');
  return dot < 0 ? name : name.slice(0, dot);
}

function reads(names: readonly string[], name: string): boolean {
  return names.includes(name) || names.includes(rootOf(name));
}

/** Declared somewhere, but not above: the name as it should be reported, or nothing. */
export function declaredBelow(
  name: string,
  scope: NameScope,
  declared: readonly string[],
): string | undefined {
  if (BUILTIN_SEQUENCES.includes(rootOf(name)) || reads(scope.above, name)) return undefined;
  const all = namesAround(scope, declared);
  if (!reads(all, name)) return undefined;
  return all.includes(rootOf(name)) ? rootOf(name) : name;
}

/** What to do about a column declared below the pool whose member reads it. */
export function moveAbovePool(name: string): string {
  return `Move "${name}" above the <pool>: its members read the row's columns declared above it.`;
}

/** TDC240 for a name read at `where` (`filter=`, `value=`, `<data>`) before it is built. */
export function notDeclaredAbove(
  name: string,
  where: string,
  { above, all, rowPool }: NameScope,
  range: ReturnType<typeof nodeRange>,
): Diagnostic {
  const belowPool = rowPool !== undefined && !reads(all ?? [], name);
  return {
    severity: 'error',
    source: 'validator',
    ...range,
    message: `"${name}" in ${where} is not a sequence declared above this one`,
    hint: belowPool
      ? moveAbovePool(name)
      : above.length === 0
        ? 'It is read while this column is being built, so the column it names has to come first.'
        : `Declared above: ${formatCandidates([...above])}.`,
    code: 'TDC240',
  };
}

/** `${{Name}}` / `${{Name | filter}}`, as a pack address writes it. */
const ADDRESS_REF = /\$\{\{([^}]*)\}\}/g;

/** The columns a pack address reads, in the order it names them, without repeats. */
export function addressColumns(address: string): string[] {
  const names = [...address.matchAll(ADDRESS_REF)].map((m) => (m[1] ?? '').split('|')[0]?.trim());
  return [...new Set(names.filter((n): n is string => n !== undefined && n !== ''))];
}

/** A name a filter reads from the row, put aside until every name is known. */
export interface PendingFilterRead {
  readonly at: number;
  readonly gen: OpenCloseElementContext | SelfClosingElementContext;
  readonly read: FilterRead;
  readonly scope: NameScope;
  /** Of the names in scope, the records. They leave with the pool a filter stands in. */
  readonly records: readonly string[];
  readonly tables: readonly string[];
}

export interface FilterRead {
  readonly name: string;
  /** Where a function wants a list: `count(Doctor)`. */
  readonly listed: boolean;
}

/**
 * The names `filter=` reads from the row rather than from the candidate member.
 *
 * Which of them are columns is not known yet: a bare word no sequence has is text, and
 * `filter="clinic == North"` says "northern only". So every name is put aside and only one that
 * turns out to be declared BELOW, or to be a record read as if it were a value, is reported.
 */
export function filterReads(
  expr: string,
  poolName: string,
  poolFields: readonly string[],
): readonly FilterRead[] {
  let ast: jsep.Expression;
  try {
    ast = parseExpression(expr);
  } catch {
    return []; // Already reported as TDC100.
  }
  const found = new Map<string, FilterRead>();
  const subjects = new Set<jsep.Expression>();
  eachNode(ast, (node) => {
    if (node.type === 'CallExpression') {
      for (const subject of listSubjects(node as jsep.CallExpression)) subjects.add(subject);
    }
    const path = pathOf(node);
    if (path === undefined) return false;
    const name = path.map((part) => part.name).join('.');
    const root = rootOf(name);
    if (root !== poolName && !poolFields.includes(root) && !poolFields.includes(name)) {
      found.set(name, { name, listed: subjects.has(node) || found.get(name)?.listed === true });
    }
    return true;
  });
  return [...found.values()];
}

/** The complaints about one put-aside filter read; empty when the name is fine. */
export function filterReadProblem(
  item: PendingFilterRead,
  declared: readonly string[],
): Diagnostic | undefined {
  const { name, listed } = item.read;
  const { above } = item.scope;
  const attr = item.gen.attr().find((a) => a._attrName?.text === 'filter');
  const at = attr ? attrValueRange(attr) : nodeRange(item.gen);
  const below = declaredBelow(name, item.scope, declared);
  if (below !== undefined) return notDeclaredAbove(below, 'filter=', item.scope, at);
  const read = { text: name, root: rootOf(name) };
  if (name === read.root && !listed) return undefined; // a bare word may be meant as text
  const site = { attribute: 'filter', at, diagnostics: [] as Diagnostic[] };
  const names = { declared: above, records: item.records, finiteValues: new Map() };
  if (!checkRecordRead(read, names, site)) checkTableRead(read, listed, item.tables, site);
  return site.diagnostics[0];
}

/** A `<data>` inside a `<case>`, put aside until every name is known. */
export interface PendingCaseData {
  readonly at: number;
  readonly node: DataElementContext;
  readonly text: string;
  readonly scope: NameScope;
  /** Inside a pool: the records its members read. They leave with the pool. */
  readonly records?: readonly string[] | undefined;
}
