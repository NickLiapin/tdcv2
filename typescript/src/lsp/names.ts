/**
 * Every place in a config that names a column, a field or a pool — and which one it names.
 *
 * Rename and Find References are only worth having when they are complete: a rename that misses
 * one `on=` breaks the config, and one that rewrites a word inside quotes changes what a condition
 * says. So nothing here searches the text. The document goes through the parser `check` uses, an
 * attribute counts as a reference where the engine reads a name from it, an expression is read by
 * the expression parser and `${{…}}` by the interpolator, and a name means what it means to a run:
 * a pool's members have a scope of their own, a word no column answers to stays a word.
 */

import type { ParserRuleContext } from 'antlr4ng';

import { parseColumnOffset, parseOffset } from '../date/calendar.js';
import type {
  AttrContext,
  DataElementContext,
  ElementContext,
  OpenCloseElementContext,
  SelfClosingElementContext,
} from '../generated/TDCParser.js';
import { expressionParams } from '../generators/distribution.js';
import { isQuotedValue, unquoteValue } from '../parser/attr-quote.js';
import { parse } from '../parser/index.js';
import { DEFAULT_INJECT, referencesIn } from '../processor/interpolate.js';
import {
  asDataSelfClosed,
  asDataWithBody,
  contentElements,
  elementKind,
  elementName,
  extractAttrs,
  extractDataText,
} from '../processor/walk.js';
import { declaresLifetime, parseRowPoolCount } from '../sequence/row-pool-count.js';

import { pathsIn, type PathPart } from './expr-names.js';

export interface NameSymbol {
  /** `unknown` — written where only a name can stand, and declared nowhere in the file. */
  readonly kind: 'column' | 'pool' | 'field' | 'unknown';
  readonly name: string;
  /** What may follow the name after a dot: a compound's fields, a pool's members. */
  readonly fields: Map<string, NameSymbol>;
  /** The pool this column takes a member from, whose members are then its fields. */
  draws?: string;
}

export interface Occurrence {
  readonly start: number;
  readonly end: number;
  readonly symbol: NameSymbol;
  readonly declares: boolean;
}

/** A word after the last name of a path: the `Male` of `Gender.Male`. A value, not a name. */
export type ValueTail = Omit<Occurrence, 'declares'>;

export interface NameIndex {
  readonly occurrences: readonly Occurrence[];
  readonly tails: readonly ValueTail[];
  /** The document does not parse, so names may be missing from this index. */
  readonly broken: boolean;
}

type Tag = OpenCloseElementContext | SelfClosingElementContext;

/** Where a name is looked up: the layers in order, the first that has it wins. */
type Scope = readonly ReadonlyMap<string, NameSymbol>[];

export function collectNames(text: string): NameIndex {
  const parsed = parse(text);
  const index = new Collector(text);
  index.collect(parsed.tree.element());
  return {
    occurrences: index.occurrences.sort((a, b) => a.start - b.start),
    tails: index.tails,
    broken: parsed.diagnostics.length > 0,
  };
}

class Collector {
  public readonly occurrences: Occurrence[] = [];
  public readonly tails: ValueTail[] = [];
  private readonly columns = new Map<string, NameSymbol>();
  private readonly pools = new Map<string, NameSymbol>();
  private readonly unknown = new Map<string, NameSymbol>();
  private readonly firstDeclared = new Map<NameSymbol, number>();
  private readonly offsets: readonly number[] | undefined;
  private inject = DEFAULT_INJECT;

  public constructor(text: string) {
    this.offsets = codePointOffsets(text);
  }

  /** Declarations first: a name may be read above the tag that declares it. */
  public collect(elements: readonly ElementContext[]): void {
    this.declareAll(elements, this.columns);
    this.readAll(elements, [this.columns], true);
  }

  // --- declarations -------------------------------------------------------

  private declareAll(elements: readonly ElementContext[], into: Map<string, NameSymbol>): void {
    for (const el of elements) {
      const node = tagOf(el);
      if (!node) continue;
      const name = elementName(node);
      if (name === 'sequence' || name === 'mix' || name === 'switch') {
        this.declareColumn(node, into);
      } else if (name === 'pool') {
        const pool = this.declare(this.pools, attrOf(node, 'name'), 'pool');
        this.declareAll(childrenOf(node), pool?.fields ?? new Map<string, NameSymbol>());
      } else {
        if (name === 'env') this.inject = extractAttrs(node.attr())['inject'] ?? this.inject;
        this.declareAll(childrenOf(node), into);
      }
    }
  }

  private declareColumn(node: Tag, into: Map<string, NameSymbol>): void {
    const column = this.declare(into, attrOf(node, 'name'), 'column');
    if (elementName(node) === 'mix') this.declare(into, attrOf(node, 'flag'), 'column');
    if (column && elementName(node) === 'sequence') this.declareFields(node, column);
    this.declareFlags(node, into);
  }

  /** A sequence's named parts, and the pool whose members it hands over. */
  private declareFields(node: Tag, column: NameSymbol): void {
    for (const el of childrenOf(node)) {
      const data = el.dataElement();
      if (data) {
        this.declare(
          column.fields,
          dataAttrs(data).find((a) => nameOf(a) === 'name'),
          'field',
        );
        continue;
      }
      const part = tagOf(el);
      if (!part) continue;
      if (elementName(part) !== 'gen') {
        this.declareFields(part, column);
        continue;
      }
      this.declare(column.fields, attrOf(part, 'name'), 'field');
      const attrs = extractAttrs(part.attr());
      if (attrs['type'] === 'pool') column.draws = (attrs['value'] ?? '').trim();
    }
  }

  /** `anomaly_flag=` on a generator declares a column of its own, however deep it stands. */
  private declareFlags(node: Tag, into: Map<string, NameSymbol>): void {
    for (const el of childrenOf(node)) {
      const child = tagOf(el);
      if (!child) continue;
      if (elementName(child) === 'gen') this.declare(into, attrOf(child, 'anomaly_flag'), 'column');
      this.declareFlags(child, into);
    }
  }

  private declare(
    into: Map<string, NameSymbol>,
    attr: AttrContext | undefined,
    kind: NameSymbol['kind'],
  ): NameSymbol | undefined {
    const written = attr ? this.trimmed(attr) : undefined;
    if (!written || written.name === '') return undefined;
    const symbol = into.get(written.name) ?? { kind, name: written.name, fields: new Map() };
    into.set(written.name, symbol);
    if (!this.firstDeclared.has(symbol)) this.firstDeclared.set(symbol, written.at);
    this.add(written, symbol, true);
    return symbol;
  }

  // --- references ---------------------------------------------------------

  /** `template` — whether a `<data>` here fills `${{…}}` in; inside a `<sequence>` it does not. */
  private readAll(elements: readonly ElementContext[], scope: Scope, template: boolean): void {
    for (const el of elements) {
      const data = el.dataElement();
      if (data) {
        this.readData(data, scope, template);
        continue;
      }
      const node = tagOf(el);
      if (!node) continue;
      const tag = elementName(node);
      if (tag === 'pool') {
        this.readPool(node, scope);
        continue;
      }
      this.readTag(node, tag, scope);
      const fills = tag === 'sequence' ? false : tag === 'case' || tag === 'default' || template;
      this.readAll(childrenOf(node), scope, fills);
    }
  }

  private readData(data: DataElementContext, scope: Scope, template: boolean): void {
    this.expression(
      dataAttrs(data).find((a) => nameOf(a) === 'if'),
      scope,
    );
    const body = asDataWithBody(data)?.dataContent();
    if (!template || !body) return;
    this.interpolation(extractDataText(data), this.startOf(body), this.inject, scope);
  }

  private readTag(node: Tag, tag: string, scope: Scope): void {
    const expression = (name: string): void => {
      this.expression(attrOf(node, name), scope);
    };
    const name = (attr: string): void => {
      this.name(attrOf(node, attr), scope);
    };
    switch (tag) {
      case 'sequence':
      case 'mix':
        name('parent');
        return;
      case 'switch':
        name('on');
        return;
      case 'field':
        name('name'); // <compute> reads a column with it
        return;
      case 'assert':
        expression('that');
        expression('each');
        return;
      case 'line':
      case 'group':
        this.name(attrOf(node, 'each'), scope, true);
        expression('if');
        return;
      case 'gen':
        this.readGen(node, scope);
        return;
      default:
    }
  }

  private readGen(gen: Tag, scope: Scope): void {
    const attrs = extractAttrs(gen.attr());
    const at = (name: string): AttrContext | undefined => attrOf(gen, name);
    this.expression(at('if'), scope);
    this.expression(at('missing_when'), scope);
    switch (attrs['type']) {
      case 'running':
        this.name(at('of'), scope);
        this.name(at('reset'), scope);
        return;
      case 'stat':
        this.name(at('of'), scope);
        return;
      case 'date':
        if ((attrs['of'] ?? '').trim() === '') return;
        this.name(at('of'), scope);
        this.distance(at('plus'), scope);
        return;
      case 'formula':
        this.expression(at('expr'), scope);
        return;
      case 'number':
        if ((attrs['distribution'] ?? '').trim() === '') return;
        for (const param of expressionParams(attrs)) this.expression(at(param), scope);
        return;
      case 'http':
        this.name(at('in'), scope);
        return;
      case 'template': {
        const value = at('value');
        if (value) {
          this.interpolation(attrs['value'] ?? '', this.valueStart(value), DEFAULT_INJECT, scope);
        }
        return;
      }
      case 'pool': {
        const value = at('value');
        const pool = this.pools.get((attrs['value'] ?? '').trim());
        if (value) this.name(value, [this.pools]);
        // A candidate's own fields are read before the row's columns.
        this.expression(at('filter'), pool ? [pool.fields, ...scope] : scope);
        return;
      }
      default:
    }
  }

  /** `plus="Days"`, `plus="Dur m"` — a column where a number would stand. */
  private distance(attr: AttrContext | undefined, scope: Scope): void {
    if (!attr) return;
    const raw = unquoteValue(attr._attrValue?.text ?? '');
    const column = parseOffset(raw).ok ? undefined : parseColumnOffset(raw)?.column;
    if (column === undefined) return;
    this.path(partsOf(column, this.valueStart(attr) + raw.indexOf(column)), scope, 'name');
  }

  private readPool(pool: Tag, scope: Scope): void {
    const attrs = extractAttrs(pool.attr());
    const symbol = this.pools.get((attrs['name'] ?? '').trim());
    const fields = symbol?.fields ?? new Map<string, NameSymbol>();
    if (!declaresLifetime(attrs)) {
      // Built before any row exists: its members see each other and nothing of the run.
      this.readAll(childrenOf(pool), [fields], true);
      return;
    }
    const per = attrs['renew'] === undefined ? (attrs['per'] ?? '').trim() : 'row';
    if (per !== 'row') this.name(attrOf(pool, 'per'), scope);
    this.expression(attrOf(pool, 'renew'), scope);
    if (parseRowPoolCount(attrs['count'])?.kind === 'column') {
      this.name(attrOf(pool, 'count'), scope);
    }
    // Built inside a row: the columns above it are in view — under per="Day", only Day.
    const above = new Map(
      [...this.columns].filter(
        ([name, column]) =>
          (this.firstDeclared.get(column) ?? 0) < this.startOf(pool) &&
          (per === 'row' || per === name),
      ),
    );
    this.readAll(childrenOf(pool), [fields, above], true);
  }

  // --- one site -----------------------------------------------------------

  /** An attribute whose whole value is a name, dotted or not. */
  private name(attr: AttrContext | undefined, scope: Scope, pool = false): void {
    if (!attr) return;
    const written = this.trimmed(attr);
    if (written.name === '') return;
    this.path(partsOf(written.name, written.at), scope, 'name', pool);
  }

  private expression(attr: AttrContext | undefined, scope: Scope): void {
    if (!attr) return;
    const start = this.valueStart(attr);
    for (const path of pathsIn(unquoteValue(attr._attrValue?.text ?? ''))) {
      this.path(
        path.map((p) => ({ name: p.name, at: start + p.at })),
        scope,
        'word',
      );
    }
  }

  private interpolation(text: string, start: number, inject: string, scope: Scope): void {
    for (const ref of referencesIn(text, inject)) {
      this.path(partsOf(ref.name, start + ref.at), scope, 'name');
    }
  }

  /**
   * One dotted path. `otherwise` says what a root nobody declares is: a `name` that is missing its
   * declaration, or — in an expression — a plain `word`, which is not ours to touch.
   */
  private path(
    parts: readonly PathPart[],
    scope: Scope,
    otherwise: 'name' | 'word',
    poolAlone = false,
  ): void {
    const [root] = parts;
    if (!root) return;
    const starts = [scope.find((layer) => layer.has(root.name))?.get(root.name)];
    // A pool's name leads a path (`Lines.qty`) or names the pool an `each=` walks.
    if (parts.length > 1 || poolAlone) starts.push(this.pools.get(root.name));
    const chains = starts.flatMap((symbol) => (symbol ? [this.follow(symbol, parts)] : []));
    const [first, second] = chains;
    let chain = second && first && second.length > first.length ? second : first;
    if (!chain) {
      if (otherwise === 'word' || root.name === '' || root.name.startsWith('_')) return;
      const missing = this.unknown.get(root.name) ?? {
        kind: 'unknown' as const,
        name: root.name,
        fields: new Map<string, NameSymbol>(),
      };
      this.unknown.set(root.name, missing);
      chain = [missing];
    }
    const last = chain[chain.length - 1];
    parts.forEach((part, i) => {
      const symbol = chain[i];
      if (symbol) this.add(part, symbol, false);
      else if (last) this.tails.push({ ...spanOf(part), symbol: last });
    });
  }

  /** The symbols a path goes through, as far as the declarations take it. */
  private follow(root: NameSymbol, parts: readonly PathPart[]): NameSymbol[] {
    const chain = [root];
    for (const part of parts.slice(1)) {
      const last = chain[chain.length - 1];
      const next =
        last?.fields.get(part.name) ??
        (last?.draws === undefined ? undefined : this.pools.get(last.draws)?.fields.get(part.name));
      if (!next) break;
      chain.push(next);
    }
    return chain;
  }

  private add(part: PathPart, symbol: NameSymbol, declares: boolean): void {
    this.occurrences.push({ ...spanOf(part), symbol, declares });
  }

  // --- offsets ------------------------------------------------------------

  /** An attribute's value without the spaces around it, and where that starts. */
  private trimmed(attr: AttrContext): PathPart {
    const raw = unquoteValue(attr._attrValue?.text ?? '');
    const lead = raw.length - raw.trimStart().length;
    return { name: raw.trim(), at: this.valueStart(attr) + lead };
  }

  /** Offset of the first character between the quotes. */
  private valueStart(attr: AttrContext): number {
    const token = attr._attrValue;
    if (!token) return this.startOf(attr);
    return this.toText(token.start) + (isQuotedValue(token.text ?? '') ? 1 : 0);
  }

  private startOf(node: ParserRuleContext): number {
    return this.toText(node.start?.start ?? 0);
  }

  private toText(codePoint: number): number {
    return this.offsets?.[codePoint] ?? codePoint;
  }
}

/** The lexer counts characters, an editor counts UTF-16 units: the map, when the two differ. */
function codePointOffsets(text: string): number[] | undefined {
  if (!/[\uD800-\uDBFF][\uDC00-\uDFFF]/.test(text)) return undefined;
  const offsets: number[] = [];
  let at = 0;
  for (const ch of text) {
    offsets.push(at);
    at += ch.length;
  }
  offsets.push(at);
  return offsets;
}

function partsOf(path: string, start: number): PathPart[] {
  let at = start;
  return path.split('.').map((name) => {
    const part = { name, at };
    at += name.length + 1;
    return part;
  });
}

function spanOf(part: PathPart): { start: number; end: number } {
  return { start: part.at, end: part.at + part.name.length };
}

function tagOf(el: ElementContext): Tag | undefined {
  const k = elementKind(el);
  return k && k.kind !== 'data' ? k.node : undefined;
}

function childrenOf(node: Tag): readonly ElementContext[] {
  return 'content' in node ? contentElements(node.content()) : [];
}

function nameOf(attr: AttrContext): string | undefined {
  return attr._attrName?.text;
}

function attrOf(node: Tag, name: string): AttrContext | undefined {
  return node.attr().find((a) => nameOf(a) === name);
}

function dataAttrs(data: DataElementContext): readonly AttrContext[] {
  return (asDataWithBody(data) ?? asDataSelfClosed(data))?.attr() ?? [];
}
