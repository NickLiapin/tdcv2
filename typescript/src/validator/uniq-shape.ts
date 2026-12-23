/**
 * Shape checks for `uniq="true"`: the bodies that cannot keep the promise.
 *
 * `uniq` is a property of a DRAW. The engine has exactly two mechanisms for it —
 * take from a pool without replacement, or rearrange the columns the sequence
 * owns — and both need the sequence's own value to BE a draw. A body that
 * derives its value, picks it per row, or joins several draws into one string
 * satisfies neither, so the attribute could only ever be ignored. It used to be,
 * in silence, which is the worst of the outcomes: the config claims the column
 * is unique, the data disagrees, and nothing says a word.
 *
 * These live apart from the main validator because they are one idea told three
 * ways, and because `validate.ts` is at its line ceiling.
 */

import { type Diagnostic, attrValueRange, nodeRange } from '../errors/index.js';
import type {
  AttrContext,
  OpenCloseElementContext,
  SelfClosingElementContext,
} from '../generated/TDCParser.js';
import {
  constantFieldName,
  contentElements,
  elementKind,
  elementName,
  extractAttrs,
  extractDataText,
} from '../processor/walk.js';
import type { PackLookup } from '../data-pack/load.js';
import { uniqUnsupportedReason } from '../sequence/uniq-simple.js';

import { isDynamicTemplateValue } from './known.js';
import { BUILTIN_TEMPLATE_PARAMS } from './unknown-attrs.js';

/** The `uniq` attribute node when it is declared `true`, else nothing. */
function declaredUniq(seqEl: OpenCloseElementContext): AttrContext | undefined {
  const raw = (extractAttrs(seqEl.attr())['uniq'] ?? '').trim().toLowerCase();
  if (raw !== 'true') return undefined;
  for (const a of seqEl.attr()) {
    if (a._attrName?.text === 'uniq') return a;
  }
  return undefined;
}

/**
 * `uniq="true"` where the value is not DRAWN at all — a `<compute>` result, or a
 * per-row pick among `<gen if="…">` branches. There is no pool and no column of
 * its own, so there is nothing to draw without replacement or to rearrange.
 */
export function checkUniqUnsupported(
  seqEl: OpenCloseElementContext,
  name: string | undefined,
  why: string,
  diagnostics: Diagnostic[],
  hint: string = 'Put uniq= on the sequences this one reads, or wrap them in <uniq>…</uniq> so ' +
    'their combination is unique across records. When the parts have fixed widths, a unique ' +
    'combination means a unique result.',
): void {
  const attr = declaredUniq(seqEl);
  if (attr === undefined) return;
  diagnostics.push({
    severity: 'error',
    source: 'validator',
    ...attrValueRange(attr),
    message: `uniq="true" is not allowed on <sequence name="${name ?? '?'}">: ${why}`,
    hint,
    code: 'TDC218',
  });
}

function isCounterType(type: string | undefined): boolean {
  return type === 'increment' || type === 'decrement';
}

/**
 * Is the sequence's own value a counter? It never repeats, so `uniq` on it holds no column: no row
 * has to remember what another one printed.
 */
export function drawsCounter(seqEl: OpenCloseElementContext): boolean {
  const drawn = contentElements(seqEl.content()).flatMap((child) => {
    const k = elementKind(child);
    if (!k || k.kind === 'data') return [];
    const attrs = extractAttrs(k.node.attr());
    return attrs['name'] === undefined ? [attrs['type']] : [];
  });
  return drawn.length === 1 && isCounterType(drawn[0]);
}

/**
 * A compound whose drawn fields are all `type="text"` and that has no `parent=`: the one `uniq`
 * the disk engine lays out from the lists alone, in memory that does not follow the row count.
 * The router's own rule (`memoryUniq` in `processor/engine-route.ts`), read from the tags.
 */
export function laidOutOnDisk(seqEl: OpenCloseElementContext): boolean {
  if (extractAttrs(seqEl.attr())['parent'] !== undefined) return false;
  const drawn = contentElements(seqEl.content()).flatMap((child) => {
    const k = elementKind(child);
    return k && k.kind !== 'data' ? [extractAttrs(k.node.attr())] : [];
  });
  return drawn.length > 0 && drawn.every((g) => g['name'] !== undefined && g['type'] === 'text');
}

const DYNAMIC_ADDRESS =
  'the pack it draws from is named by another column, so the rows draw from different lists and ' +
  'there is no one list to draw without replacement';

const DYNAMIC_HINT =
  'Wrap the sequences whose combination must not repeat in <uniq>…</uniq>: the group keeps each ' +
  'value on a row that names its pack.';

/** What `checkUniqDraw` needs to resolve a template address the way the run does. */
export interface UniqDrawCtx {
  readonly locale: string;
  readonly packGenerators?: PackLookup<true> | undefined;
  /** The `<pool>` being walked, when this sequence is one of its members. */
  readonly currentPool?: string | undefined;
}

/** The way out for a value that has no list to draw from. */
const COUNTER_HINT =
  'A counter never repeats, so build the value around one instead of asking for uniq=: ' +
  '<sequence name="Email"><data>user</data><gen type="increment"/><data>@example.test</data>' +
  '</sequence>. Or draw from something that lists its values — a text list, a value-list ' +
  'pack, a file column, a plain integer range, a regex.';

/**
 * `uniq="true"` where the value IS drawn, but from something that has no list
 * of values to draw without replacement.
 *
 * `check` called these valid and the run then refused them, so a tool that
 * built its work around `check` — validate, then run — learnt only at the
 * second step. The most common one is the first thing anybody asks of test
 * data: a unique email, `common.internet.email` + `uniq="true"`, where the pack
 * is a generator that composes each address.
 *
 * The reason is asked of the same function the run asks, so the two cannot
 * disagree about which draws can be unique. Only the shapes that take that
 * path are judged — exactly one drawn (unnamed) part, with or without literals
 * and fields beside it, as measured. A compound's `uniq` rearranges its named
 * fields instead and works over any of them.
 */
export function checkUniqDraw(
  seqEl: OpenCloseElementContext,
  name: string | undefined,
  gens: readonly (OpenCloseElementContext | SelfClosingElementContext)[],
  ctx: UniqDrawCtx,
  diagnostics: Diagnostic[],
): void {
  if (declaredUniq(seqEl) === undefined) return;
  // On an http column alone uniq is a CHECK of the answers (http-uniq.ts). Beside
  // a literal it would be a draw again, and in a compound it rearranges the
  // fields between rows — and a service's answer can be neither drawn nor moved.
  if (gens.some((g) => extractAttrs(g.attr())['type'] === 'http')) {
    if (gens.length === 1 && !hasLiteral(seqEl)) return;
    checkUniqUnsupported(
      seqEl,
      name,
      'it holds a service\'s answer (type="http"), which can be neither drawn again nor moved ' +
        'to another row',
      diagnostics,
      'Write uniq="true" on an http sequence of its own — the run then checks every answer and ' +
        'stops at the first repeat — and build the composed value from it.',
    );
    return;
  }
  // The unnamed gens are the drawn value; named ones are fields beside it. None
  // drawn: a compound, whose fields are rearranged. Two or more: TDC220's.
  const drawn = gens.filter((g) => extractAttrs(g.attr())['name'] === undefined);
  const [gen] = drawn;
  if (gen === undefined || drawn.length !== 1) return;
  const attrs = extractAttrs(gen.attr());
  const type = attrs['type'] ?? '';
  // Inside a pool a reference takes a member for each MEMBER of this pool, and uniq= makes
  // those different from one another: an order whose lines never repeat a product. The draw is
  // without replacement over the referenced pool's members, so there is something to draw.
  // A filter would narrow that per member, and is not combined with it.
  if (type === 'pool' && ctx.currentPool !== undefined) {
    if ((attrs['filter'] ?? '').trim() === '') return;
    checkUniqUnsupported(
      seqEl,
      name,
      'it draws without replacement from the whole pool, and filter= would narrow each draw ' +
        'to different members',
      diagnostics,
    );
    return;
  }
  if (isCounterType(type) && Number(attrs['step'] ?? '1') === 0) {
    checkUniqUnsupported(
      seqEl,
      name,
      'a counter with step="0" gives every row the same number',
      diagnostics,
      'Give the counter a step other than zero, or drop uniq=.',
    );
    return;
  }
  const reason = uniqUnsupportedReason({ type, attrs });
  if (reason !== undefined) {
    checkUniqUnsupported(seqEl, name, reason, diagnostics, COUNTER_HINT);
    return;
  }
  if (type !== 'template') return;
  const path = (attrs['value'] ?? '').trim();
  if (isDynamicTemplateValue(path)) {
    checkUniqUnsupported(seqEl, name, DYNAMIC_ADDRESS, diagnostics, DYNAMIC_HINT);
    return;
  }
  const locale = (attrs['local'] ?? '').trim() || ctx.locale;
  // The two builtin paths compute a date; a pack generator composes its value.
  // Neither is a list. A path the run cannot resolve at all is TDC071's.
  const generator =
    BUILTIN_TEMPLATE_PARAMS.has(path) || ctx.packGenerators?.get(path, locale, ctx.locale) === true;
  if (!generator) return;
  checkUniqUnsupported(
    seqEl,
    name,
    `template "${path}" is a generator — it composes each value when asked instead of listing ` +
      'them, so there are no values to draw without replacement',
    diagnostics,
    COUNTER_HINT,
  );
}

/**
 * `uniq="true"` on a composed value that joins two or more DRAWN parts.
 *
 * One drawn part plus constants is fine and is honoured: appending a constant
 * cannot make two different draws collide, so drawing that part without
 * replacement makes the whole value unique. Two drawn parts is a different
 * story — the parts have no fixed widths, so a unique set of parts is not a
 * unique join: `9` + `15` and `91` + `5` are the same three characters.
 */
export function checkUniqOnComposed(
  seqEl: OpenCloseElementContext,
  name: string | undefined,
  gens: readonly (OpenCloseElementContext | SelfClosingElementContext)[],
  diagnostics: Diagnostic[],
): void {
  const attr = declaredUniq(seqEl);
  if (attr === undefined) return;
  // Only the UNNAMED gens build the value; a named one is a field beside it.
  const drawn = gens.filter((g) => extractAttrs(g.attr())['name'] === undefined).length;
  if (drawn < 2) return;
  diagnostics.push({
    severity: 'error',
    source: 'validator',
    ...attrValueRange(attr),
    message:
      `uniq="true" cannot be honoured on <sequence name="${name ?? '?'}">: its value joins ` +
      `${String(drawn)} drawn parts, and a unique set of parts is not a unique join when the ` +
      'parts have no fixed width',
    hint:
      'Give each part its own <sequence> and wrap them in <uniq>…</uniq>, with a fixed width ' +
      'per part (length= plus first_zero="true" on a number). Then the join can be split back ' +
      'one way only, so a unique combination is a unique result.',
    code: 'TDC220',
  });
}

/**
 * Attributes that reach the value AFTER it is drawn, and so cannot survive a
 * draw without replacement.
 *
 * Every one of them can make two distinct draws print the same text — a mask
 * hides the digits that told them apart, `case` folds `ab` and `AB` together,
 * `missing` writes the same blank on many rows, `repeat` turns the cell into a
 * list. The formatting pipeline is skipped entirely on the uniq path, so today
 * they simply vanish; applying them instead would keep the attribute and break
 * the promise. Neither is acceptable in silence, so the config is refused and
 * the attribute is named.
 */
const DROPPED_BY_UNIQ = [
  'mask',
  'case',
  'missing',
  'missing_as',
  'missing_when',
  'repeat',
  'separator',
  'anomaly',
  'anomaly_flag',
] as const;

/**
 * `uniq="true"` on a simple sequence whose `<gen>` also asks for formatting,
 * blanking or repetition.
 *
 * `increment` and `decrement` are exempt: they are unique by construction, keep
 * their ordinary build, and their formatting runs as it does anywhere else.
 */
export function checkUniqDropsAttrs(
  seqEl: OpenCloseElementContext,
  name: string | undefined,
  gens: readonly (OpenCloseElementContext | SelfClosingElementContext)[],
  hasLiteral: boolean,
  diagnostics: Diagnostic[],
): void {
  const attr = declaredUniq(seqEl);
  if (attr === undefined) return;
  // Every <gen> the uniq construction replaces — the ONE unnamed gen of a simple
  // sequence, or ALL the fields of a compound one.
  //
  // This used to look only at the simple shape, and a compound was where it
  // mattered most: `<sequence uniq="true">` over two named gens, one carrying
  // `missing="0.4"`, produced ZERO blanks over twelve rows while the missing-data
  // guide says `missing` "combines with anything". `check` called it valid.
  const only = gens.length === 1 && !hasLiteral ? gens[0] : undefined;
  const simple = only !== undefined && extractAttrs(only.attr())['name'] === undefined;
  const members = simple
    ? [only]
    : gens.filter((g) => extractAttrs(g.attr())['name'] !== undefined);
  if (members.length === 0) return;
  const asked = new Set<string>();
  for (const gen of members) {
    const genAttrs = extractAttrs(gen.attr());
    const type = genAttrs['type'] ?? '';
    if (type === 'increment' || type === 'decrement') continue;
    for (const a of DROPPED_BY_UNIQ) if (genAttrs[a] !== undefined) asked.add(a);
  }
  if (asked.size === 0) return;
  const list = [...asked].map((a) => `${a}=`).join(', ');
  diagnostics.push({
    severity: 'error',
    source: 'validator',
    ...attrValueRange(attr),
    message:
      `uniq="true" on <sequence name="${name ?? '?'}"> cannot be combined with ${list} on its ` +
      '<gen>: a draw without replacement produces the values directly, so nothing that ' +
      'rewrites them afterwards runs',
    hint:
      'Two ways out. Drop the attribute if the uniqueness is what you wanted — or drop uniq= ' +
      'and keep the formatting, since a masked, blanked or repeated column cannot be unique ' +
      'as text anyway: a mask maps different values onto the same characters.',
    code: 'TDC267',
  });
}

/**
 * `<distinct>` inside a `uniq="true"` sequence.
 *
 * They are described as independent — "use either one, or both at once" — and
 * they are not. `<distinct>` repairs a row so its fields differ; `uniq`
 * afterwards REARRANGES the whole columns to make the records unique, and the
 * rearrangement knows nothing about which pairings the repair ruled out. So the
 * repair is undone, silently:
 *
 *     <sequence uniq="true"><distinct> A,B over p,q,r,s </distinct></sequence>
 *     12 rows, 12 legal distinct pairs — and the run still produced s,s and q,q
 *
 * The request was exactly satisfiable and the answer still broke the rule the
 * config states. Refused rather than half-kept: a row that violates `<distinct>`
 * is the one thing the tag exists to prevent.
 */
export function checkUniqWithDistinct(
  seqEl: OpenCloseElementContext,
  name: string | undefined,
  distinctGroups: readonly (readonly unknown[])[],
  diagnostics: Diagnostic[],
): void {
  const attr = declaredUniq(seqEl);
  if (attr === undefined || distinctGroups.length === 0) return;
  diagnostics.push({
    severity: 'error',
    source: 'validator',
    ...attrValueRange(attr),
    message:
      `uniq="true" on <sequence name="${name ?? '?'}"> cannot be combined with <distinct>: ` +
      'the uniq arrangement rearranges the finished columns and does not know which pairings ' +
      '<distinct> ruled out, so the repair is undone',
    hint:
      'Keep one of the two. <distinct> is about a single record (its fields differ); uniq= is ' +
      'about the whole column (no record repeats). For both at once, give each field its own ' +
      '<sequence>, wrap them in <uniq>…</uniq>, and put the <distinct> at env level.',
    code: 'TDC267',
  });
}

/**
 * A `<distinct>` in a sequence whose `<gen>`s have no names.
 *
 * The repair finds the values of a row by the names of their fields. Without names there was
 * nothing to compare, and `<distinct><gen/><gen/></distinct>` printed `11` and `22` in silence.
 * Around `<gen if="…">` branches there is nothing to compare either: one branch writes a row.
 */
export function checkDistinctNames(
  seqEl: OpenCloseElementContext,
  branches: boolean,
  diagnostics: Diagnostic[],
): void {
  for (const el of contentElements(seqEl.content())) {
    const k = elementKind(el);
    if (k?.kind !== 'open' || elementName(k.node) !== 'distinct') continue;
    const unnamed = contentElements(k.node.content())
      .flatMap((inner) => {
        const child = elementKind(inner);
        return child && child.kind !== 'data' && elementName(child.node) === 'gen'
          ? [child.node]
          : [];
      })
      .find((gen) => (extractAttrs(gen.attr())['name'] ?? '') === '');
    if (unnamed === undefined) continue;
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...nodeRange(branches ? k.node : unnamed),
      message: branches
        ? '<distinct> around <gen if="…"> branches has nothing to compare: one branch writes the value of a row'
        : 'a <gen> without a name= inside <distinct> is compared with nothing: <distinct> finds the values of a row by the names of their fields',
      hint: branches
        ? 'Take the <distinct> away. To keep two values of a row apart, give each its own <sequence> and wrap the two in a <distinct> in <env>.'
        : 'Name every <gen> in the <distinct> and print the fields where they belong: ${{Seq.first}} ${{Seq.second}}.',
      code: 'TDC343',
    });
  }
}

/**
 * Whether a sequence writes a `<data>` beside its generators that adds something:
 * a constant field, or text. An empty `<data/>` adds nothing, as everywhere else.
 */
function hasLiteral(seqEl: OpenCloseElementContext): boolean {
  return contentElements(seqEl.content()).some((el) => {
    const k = elementKind(el);
    return (
      k?.kind === 'data' &&
      (constantFieldName(k.node) !== undefined || extractDataText(k.node).length > 0)
    );
  });
}
