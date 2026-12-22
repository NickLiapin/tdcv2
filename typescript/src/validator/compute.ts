/**
 * Static validation for `<compute>` subtrees (spec §11, load-time checks).
 *
 * Catches the structural problems that can be found without running the tree:
 * unknown tags, contextual tags used outside an iteration, references to an
 * unbound `<use>` or unknown `<field>`, wrong arithmetic arity, a `<choose>`
 * with no `<otherwise>`, `<let>` name shadowing, and unknown `<encode>` systems.
 * Deeper value/coercion errors are left to the evaluator, which reports them at
 * render time with a clear message.
 *
 * Diagnostic codes: TDC180–TDC189.
 */

import {
  ANY_COMPUTE_TAG_ATTRIBUTE,
  COMPUTE_ATTRIBUTES,
  computeAttributesOf,
} from '../compute/attributes.js';
import {
  attrValueRange,
  closestMatch,
  formatCandidates,
  type Diagnostic,
  nodeRange,
} from '../errors/index.js';
import { applyMask } from '../format/transforms.js';
import type { ParserRuleContext } from 'antlr4ng';

import type {
  AttrContext,
  ElementContext,
  OpenCloseElementContext,
  SelfClosingElementContext,
} from '../generated/TDCParser.js';
import type { AttrMap } from '../processor/attrs.js';
import { contentElements, elementKind, elementName, extractAttrs } from '../processor/walk.js';

type Node = OpenCloseElementContext | SelfClosingElementContext;

/**
 * The tag a slot belongs to: what an empty or overfull slot is reported
 * against. `extrasReported` is set where the extra values already have a
 * refusal of their own — `<compute>` beside a `<result>` (TDC189 above).
 */
interface Slot {
  readonly name: string;
  readonly node: Node;
  readonly extrasReported?: boolean;
}

interface CN {
  readonly name: string;
  readonly attrs: AttrMap;
  readonly children: readonly ElementContext[];
  readonly node: Node;
}

interface VScope {
  readonly vars: ReadonlySet<string>;
  readonly inIteration: boolean;
  readonly inReduce: boolean;
  readonly knownFields?: ReadonlySet<string>;
  /**
   * A `<let>` above lost its `name=` to a misspelled attribute, so an unbound
   * `<use>` may well be the one it meant. That misspelling has been reported
   * on the `<let>`; blaming the `<use>` as well points one tag too far down.
   */
  readonly lostBinding?: boolean;
}

const ENCODINGS = new Set(['base36', 'ascii', 'unicode', 'hex', 'binary', 'octal']);

/**
 * The two `<field>` names that arrive as NUMBERS rather than text.
 *
 * Everything else a `<field>` can name is a rendered value, which is text until
 * `<to_number>` says otherwise. These two are counts, so they go straight into
 * `<add>` or `<mod>` — and, for the same reason, they are not something
 * `<is_digit>` or `<encode>` can take. Their type is known before the run, which is
 * what makes a refusal a proof here and impossible for a `<field>` in general.
 */
const NUMERIC_BUILTIN_FIELDS = new Set(['_count', '_total']);

/**
 * Every tag of the compute sub-language, exported for the completion brain:
 * inside a `<compute>` subtree these are the only names worth offering. Read
 * off the attribute table, so a tag and what it accepts are declared once.
 */
export const COMPUTE_TAGS: ReadonlySet<string> = new Set(Object.keys(COMPUTE_ATTRIBUTES));

/**
 * `<is_digit>` and `<encode>` both want ONE CHARACTER OF TEXT, and both were handed
 * a number without a word said.
 *
 * The two failures look nothing alike, which is why only one of them was ever
 * noticed. `<is_digit>` answered "no" on every row — including rows 1 to 9, where
 * the count plainly is a digit — and `check` called the config valid. `<encode>`
 * did stop the run, but with `<encode>: expected a single-character string` and no
 * file, no line and no code, on a config `check` had also called valid. Same cause,
 * so one refusal covers both.
 */
function checkNumericBuiltinArgument(
  children: readonly ElementContext[],
  tag: 'is_digit' | 'encode',
  diags: Diagnostic[],
): void {
  for (const child of children) {
    const c = cnode(child);
    const named = c?.name === 'field' ? (c.attrs['name'] ?? '') : '';
    if (!c || !NUMERIC_BUILTIN_FIELDS.has(named)) continue;
    report(
      diags,
      c.node,
      'TDC286',
      `<${tag}> asks about one character of text, and <field name="${named}"> is a number`,
      tag === 'is_digit'
        ? 'It would answer "no" on every row, including the rows where the count is a single ' +
            'digit. Compare the number itself with <equals> or <less_than>, or put the digit ' +
            'you mean into a <str>.'
        : 'The run would stop with "expected a single-character string", naming no file and no ' +
            'line. Wrap it in <concat> to turn the number into its digits — <encode> still needs ' +
            'exactly one of them — or put the character you mean into a <str>.',
    );
  }
}

function cnode(el: ElementContext): CN | undefined {
  const k = elementKind(el);
  if (!k || k.kind === 'data') return undefined;
  const children = k.kind === 'open' ? contentElements(k.node.content()) : [];
  return { name: elementName(k.node), attrs: extractAttrs(k.node.attr()), children, node: k.node };
}

/**
 * Common spellings of an attribute under another name, and the one the tag
 * reads. Offered only when the tag does read it: `separator=` is what `<gen>`
 * calls it, so it is what a hand already used to `<gen>` writes on a `<join>`.
 */
const OTHER_SPELLINGS: Readonly<Record<string, string>> = {
  separator: 'sep',
  seperator: 'sep',
  delimiter: 'sep',
  value: 'v',
  val: 'v',
};

/**
 * Refuse every attribute a compute tag does not read — the TDC015 that `<gen>`
 * and every closed tag already have.
 *
 * A pass of its own over the whole subtree rather than a check inside the walk:
 * the walk deliberately skips what it cannot judge — a misspelled slot, an
 * unknown tag, a predicate out of place — and an attribute inside one of those
 * is no less misspelled for it. An unknown tag is TDC180's; there is no list to
 * hold its attributes against.
 */
function checkAttributeNames(children: readonly ElementContext[], diags: Diagnostic[]): void {
  for (const el of children) {
    // The common base, not the union: the two contexts are structurally identical, so TypeScript
    // collapses `DataElementContext | MapElementContext` to the first and a map would then pass
    // for a data element.
    const raw: ParserRuleContext | null = el.dataElement() ?? el.mapElement();
    if (raw) {
      reportRawText(raw, el.dataElement() ? 'data' : 'map', diags);
      continue;
    }
    const k = elementKind(el);
    if (!k || k.kind === 'data') continue;
    const tag = elementName(k.node);
    const known = computeAttributesOf(tag);
    if (known) {
      for (const attr of k.node.attr()) reportUnreadAttribute(tag, known, attr, diags);
    }
    if (k.kind === 'open') checkAttributeNames(contentElements(k.node.content()), diags);
  }
}

/**
 * `<data>` or `<map>` inside a `<compute>`. They hold raw text, and the compute
 * language has no text — every value is a tag. The walk skipped them, so
 * `check` called the config valid, and the run then stopped on the first row
 * with "unexpected <data> or malformed element", naming no file and no line.
 * Reported here, where every element is reached, rather than in the walk.
 */
function reportRawText(node: ParserRuleContext, tag: string, diags: Diagnostic[]): void {
  diags.push({
    severity: 'error',
    source: 'validator',
    ...nodeRange(node),
    message: `<${tag}> is not part of the compute language`,
    hint:
      'Inside <compute> every value is a tag, and raw text is never read — the run would ' +
      'stop on it. A literal is <str v="…"/>; a column is <field name="…"/>.',
    code: 'TDC180',
  });
}

function reportUnreadAttribute(
  tag: string,
  known: readonly string[],
  attr: AttrContext,
  diags: Diagnostic[],
): void {
  const name = attr._attrName?.text;
  if (name === undefined || name === ANY_COMPUTE_TAG_ATTRIBUTE || known.includes(name)) return;
  const other = OTHER_SPELLINGS[name];
  const suggestion =
    closestMatch(name, known) ?? (other !== undefined && known.includes(other) ? other : undefined);
  diags.push({
    severity: 'error',
    source: 'validator',
    ...attrValueRange(attr),
    message: `<${tag}> has no "${name}" attribute`,
    ...(suggestion ? { suggestion: `did you mean "${suggestion}"?` } : {}),
    hint:
      (known.length > 0
        ? `Attributes of <${tag}>: ${formatCandidates([...known].sort())}.`
        : `<${tag}> takes no attributes.`) +
      ' Any other name would be ignored, and the value computed as if it were not written.',
    code: 'TDC015',
  });
}

/**
 * Whether `n` lacks `attr` because it was written under a name the tag does not
 * read. The checks that complain about a MISSING value stand down for such a
 * tag: the misspelling has been reported, on the tag it belongs to, and the
 * missing value is only its echo. `<int val="7"/>` was refused as
 * `<int v="">` — a spelling nobody wrote.
 */
function writtenUnderAnotherName(n: CN, attr: string): boolean {
  if (n.attrs[attr] !== undefined) return false;
  const known = computeAttributesOf(n.name) ?? [];
  return Object.keys(n.attrs).some((a) => a !== ANY_COMPUTE_TAG_ATTRIBUTE && !known.includes(a));
}

/**
 * Validate a `<compute>` element. `knownFields`, when provided, is the set of
 * field names visible to `<field>` (a sibling gen / named sequence); field
 * references outside it are flagged.
 */
export function checkCompute(
  computeEl: OpenCloseElementContext,
  diagnostics: Diagnostic[],
  knownFields?: ReadonlySet<string>,
): void {
  const scope: VScope = {
    vars: new Set(),
    inIteration: false,
    inReduce: false,
    ...(knownFields ? { knownFields } : {}),
  };
  // `<compute>` itself reads no attribute, so it is judged against an empty list.
  for (const attr of computeEl.attr()) reportUnreadAttribute('compute', [], attr, diagnostics);
  checkAttributeNames(contentElements(computeEl.content()), diagnostics);
  // Documented as "at most once". A second one silently won and the first was
  // discarded, so a config could compute something entirely different from what
  // its author read top-to-bottom.
  const results = contentElements(computeEl.content())
    .map(cnode)
    .filter((c) => c?.name === 'result');
  for (const extra of results.slice(1)) {
    if (extra) {
      report(
        diagnostics,
        extra.node,
        'TDC189',
        '<compute> has more than one <result>',
        'Only the last one would be used and the earlier ones silently dropped. Keep a single <result>.',
      );
    }
  }

  // `<result>` is documented as the single exit of a `<compute>`, and it was not
  // authoritative: the block kept the LAST value-producing child whatever its tag, so
  // a stray sibling written after `<result>` silently overrode it — the very fault
  // TDC189 exists to prevent between two `<result>`s. A compute tree is exactly where
  // a half-edited tag survives an edit.
  //
  // A `<compute>` with NO `<result>` is left alone on purpose: a body that is simply
  // the value-producing tree is a shape the docs teach and the shared cases use.
  if (results.length > 0) {
    for (const child of contentElements(computeEl.content()).map(cnode)) {
      if (!child || child.name === 'result' || child.name === 'let') continue;
      report(
        diagnostics,
        child.node,
        'TDC189',
        `<${child.name}> sits beside <result> in the same <compute>`,
        'The value comes from <result>, and a sibling written after it used to override that ' +
          'in silence. Move this inside <result>, bind it with <let>, or delete it.',
      );
    }
  }

  walkSlot(contentElements(computeEl.content()), scope, diagnostics, {
    name: 'compute',
    node: computeEl,
    extrasReported: results.length > 0,
  });
}

function report(
  diagnostics: Diagnostic[],
  node: Node,
  code: string,
  message: string,
  hint?: string,
): void {
  diagnostics.push({
    severity: 'error',
    source: 'validator',
    ...nodeRange(node),
    message,
    ...(hint ? { hint } : {}),
    code,
  });
}

/**
 * Walk a slot: `<let>` prefixes bind for later siblings; last is the value.
 *
 * A slot holds ONE value, and the evaluator honours that literally: it
 * computes every child and keeps the last. So a second value did not fail —
 * it replaced the first, in silence:
 *
 *     <result><str v="a"/><str v="b"/></result>          ->  b
 *     <upper><str v="a"/><str v="b"/></upper>            ->  B
 *
 * and a slot with no value at all passed `check` and stopped the run with
 * "empty expression slot", naming no file and no line. Both are refused
 * here, on the tag that owns the slot.
 */
function walkSlot(
  children: readonly ElementContext[],
  scope: VScope,
  diags: Diagnostic[],
  owner: Slot,
): void {
  const bound = new Set(scope.vars);
  let lostBinding = scope.lostBinding === true;
  const values: CN[] = [];
  for (const child of children) {
    const n = cnode(child);
    if (!n) continue;
    if (n.name !== 'let') values.push(n);
    if (n.name === 'let') {
      if (writtenUnderAnotherName(n, 'name')) {
        lostBinding = true;
        walkSlot(n.children, { ...scope, vars: bound }, diags, n);
        continue;
      }
      const name = n.attrs['name'] ?? '';
      if (bound.has(name)) {
        report(
          diags,
          n.node,
          'TDC185',
          `<let name="${name}"> shadows an outer binding of the same name`,
        );
      }
      walkSlot(n.children, { ...scope, vars: bound }, diags, n);
      bound.add(name);
    } else {
      walkExpr(child, { ...scope, vars: bound, lostBinding }, diags);
    }
  }
  const last = values.at(-1);
  // Raw text in the slot has its own refusal (TDC180); "holds no value" would be its echo.
  const rawText = children.some((c) => c.dataElement() !== null || c.mapElement() !== null);
  if (last === undefined && !rawText) {
    report(
      diags,
      owner.node,
      'TDC187',
      `<${owner.name}> holds no value`,
      `It needs one value inside it, after any <let>s. With nothing there the run would ` +
        'stop on the first row.',
    );
  } else if (last !== undefined && owner.extrasReported !== true) {
    for (const dropped of values.slice(0, -1)) {
      report(
        diags,
        dropped.node,
        'TDC189',
        `<${dropped.name}> is dropped — <${owner.name}> holds one value, and only the last is used`,
        `This one would be computed and thrown away, and <${last.name}> after it would win. ` +
          'Keep one value here: name the others with <let>, or join them with <concat>.',
      );
    }
  }
}

function walkWrapper(n: CN, wrapper: string, scope: VScope, diags: Diagnostic[]): void {
  const child = n.children.map(cnode).find((c) => c?.name === wrapper);
  if (!child) {
    report(diags, n.node, 'TDC187', `<${n.name}> requires a <${wrapper}> child`);
    return;
  }
  walkSlot(child.children, scope, diags, child);
}

/**
 * A child in a SLOT position that names no slot this tag has.
 *
 * `<choose>`, `<when>`, `<each>`, `<reduce>` and `<at>` do not evaluate their
 * children in order — each looks up the slots it knows by name and ignores
 * everything else. So the walk below descended only into those slots, and a
 * misspelled slot name was never walked, never validated, and never run:
 *
 *     <choose>
 *       <wen> … </wen>          <- one dropped letter
 *       <otherwise><current/></otherwise>
 *     </choose>
 *
 * `check` called that valid. Measured on the compute overview's own Luhn
 * example, whose whole point is a correct check digit:
 *
 *     <when>   5651468319671434  4592454318080046  6795599553235471   all VALID
 *     <wen>    5651468319671431  4592454318080043  6795599553235476   all INVALID
 *
 * The `<otherwise>` won every row, so every card number was wrong — and nothing
 * anywhere said so. Worse, the dead subtree escaped every other check too: an
 * unknown tag or an unbound `<use>` inside it went unreported, because no walk
 * ever reached it.
 *
 * The refusal is a proof rather than a guess: the evaluator looks these slots up
 * by name, so an element that matches none of them is unreachable by
 * construction — it cannot be doing anything, whatever the author meant.
 */
function checkSlotNames(n: CN, slots: readonly string[], diags: Diagnostic[]): void {
  const known = new Set(slots);
  for (const child of n.children) {
    const cn = cnode(child);
    if (!cn || known.has(cn.name)) continue;
    report(
      diags,
      cn.node,
      'TDC180',
      `<${n.name}> has no <${cn.name}> part`,
      `Inside <${n.name}> only ${slots.map((s) => `<${s}>`).join(' and ')} ` +
        'are read; anything else is silently ignored, so a misspelling here changes ' +
        'the result without any other sign.',
    );
    // Deliberately NOT walked. What the author meant is unknown, so every rule
    // that could be applied inside is a guess about the intended shape — and the
    // guess is wrong in the ordinary case. Walking the misspelled `<wen>` above
    // as a value slot reported its perfectly correct `<test><equals>` as a
    // predicate in a value position: a second error, on markup that needs no
    // change, which disappears once the FIRST one is fixed. One true error beats
    // a true one plus a false one.
  }
}

/**
 * Tags the compute spec describes but this phase does not ship, so that the
 * diagnostic explains the gap instead of reading like a typo. `<param>` belongs
 * to the `compute-def`/`use` feature, which the spec defers to phase 2; the
 * evaluator has no case for it and would fail mid-run.
 */
/**
 * Tags that used to be called something else.
 *
 * Without this a renamed tag falls through to "unknown compute tag", which tells a
 * reader their spelling is wrong and not what the right one is. The rename is the
 * one moment when the engine knows exactly what was meant, so it says so.
 */
const RENAMED_TAGS: Record<string, { to: string; why: string }> = {
  var: {
    to: 'use',
    why:
      'It never declared anything — <let> binds a name and this reads it back, which is ' +
      'what the new name says. Rename the tag; the name= attribute is unchanged.',
  },
};

const HINTS_BY_TAG: Record<string, string> = {
  param:
    '<param> belongs to the compute-def/use feature, which is not implemented yet. ' +
    'An inline <compute> takes no parameters — read the value with <field name="…"/> instead.',
};

/**
 * The four tags that answer TRUE or FALSE rather than producing a value.
 *
 * They are compute tags, so the unknown-tag check waves them through wherever
 * they appear — and a `<result><greater_than>…</greater_than></result>` then
 * passed `check` and died mid-run with `unknown compute tag <greater_than>`:
 * no code, no line, no file. The evaluator's own message names the rule
 * ("valid only inside <test>"); it just arrived too late to be useful, and the
 * errors reference had been claiming TDC180 caught this all along.
 */
const PREDICATE_TAGS: ReadonlySet<string> = new Set([
  'equals',
  'greater_than',
  'less_than',
  'is_digit',
]);

function walkExpr(el: ElementContext, scope: VScope, diags: Diagnostic[]): void {
  const n = cnode(el);
  if (!n) return;
  if (PREDICATE_TAGS.has(n.name)) {
    report(
      diags,
      n.node,
      'TDC180',
      `<${n.name}> is a predicate, not a value — it is valid only inside <test>`,
      'A predicate answers true or false, and this position wants something to print. ' +
        'Wrap it: <choose><when><test><' +
        n.name +
        '>…</' +
        n.name +
        '></test></when><then>…</then></choose>.',
    );
    return;
  }
  const renamed = RENAMED_TAGS[n.name];
  if (renamed) {
    report(diags, n.node, 'TDC288', `<${n.name}> has been renamed to <${renamed.to}>`, renamed.why);
    return;
  }
  if (!COMPUTE_TAGS.has(n.name)) {
    // A tag with a note of its own keeps it — those explain a real confusion.
    // Everything else gets the same "Allowed inside <X>" list every container
    // prints, truncated the way the long <env> list already is.
    report(
      diags,
      n.node,
      'TDC180',
      `unknown compute tag <${n.name}>`,
      HINTS_BY_TAG[n.name] ??
        `Allowed inside <compute>: ${formatCandidates([...COMPUTE_TAGS].sort())}.`,
    );
    return;
  }
  switch (n.name) {
    case 'current':
    case 'current_index':
      if (!scope.inIteration) {
        report(diags, n.node, 'TDC181', `<${n.name}/> is only valid inside a <do> iteration body`);
      }
      return;
    case 'acc':
      if (!scope.inReduce) {
        report(diags, n.node, 'TDC181', '<acc/> is only valid inside a <reduce> <do> body');
      }
      return;
    case 'use': {
      const name = n.attrs['name'] ?? '';
      if (scope.lostBinding === true || writtenUnderAnotherName(n, 'name')) return;
      if (!scope.vars.has(name)) {
        report(diags, n.node, 'TDC182', `<use name="${name}"> is not bound by an enclosing <let>`);
      }
      return;
    }

    case 'field': {
      const name = n.attrs['name'] ?? '';
      if (writtenUnderAnotherName(n, 'name')) return;
      if (scope.knownFields && !scope.knownFields.has(name)) {
        report(
          diags,
          n.node,
          'TDC182',
          `<field name="${name}"> refers to a value that is not in scope`,
        );
      }
      return;
    }
    case 'int': {
      // Documented as failing before the run. It was not checked at all: in an
      // unused sequence it never fired, and when used it surfaced at render
      // time with no code and no source span, while <encode> and <field> in the
      // same position reported properly. Now it matches its neighbours.
      const raw = (n.attrs['v'] ?? '').trim();
      if (!/^-?\d+$/.test(raw) && !writtenUnderAnotherName(n, 'v')) {
        report(
          diags,
          n.node,
          'TDC188',
          `<int v="${n.attrs['v'] ?? ''}"> is not an integer`,
          'Write a whole number, e.g. <int v="42"/>. For text use <str v="…"/>.',
        );
      }
      return;
    }
    case 'str':
      return;
    case 'list':
      // `<list>` has two spellings and reads only the first: with `v=` set, the
      // children are never evaluated. Writing both is not a choice anyone makes
      // on purpose — it means one was meant to replace the other, and the engine
      // kept whichever the author was not looking at.
      if (n.attrs['v'] !== undefined && n.children.some((c) => cnode(c))) {
        report(
          diags,
          n.node,
          'TDC189',
          '<list> has both v= and children',
          'Only v= is read; the children are silently dropped. Keep one spelling: ' +
            'v="1,2,3" for a literal list, or child elements for a computed one.',
        );
      }
      for (const c of n.children) walkExpr(c, scope, diags);
      return;
    case 'mod':
    case 'divide':
      if (n.children.length !== 2) {
        report(
          diags,
          n.node,
          'TDC183',
          `<${n.name}> requires exactly 2 children, found ${String(n.children.length)}`,
        );
      }
      for (const c of n.children) walkExpr(c, scope, diags);
      return;
    case 'subtract':
      if (n.children.length < 1) {
        report(diags, n.node, 'TDC183', '<subtract> requires at least one child');
      }
      for (const c of n.children) walkExpr(c, scope, diags);
      return;
    case 'add':
    case 'multiply':
    case 'concat':
      for (const c of n.children) walkExpr(c, scope, diags);
      return;
    case 'each':
      checkSlotNames(n, ['over', 'do'], diags);
      walkWrapper(n, 'over', scope, diags);
      walkWrapper(n, 'do', { ...scope, inIteration: true }, diags);
      return;
    case 'reduce':
      checkSlotNames(n, ['over', 'init', 'do'], diags);
      walkWrapper(n, 'over', scope, diags);
      walkWrapper(n, 'init', scope, diags);
      walkWrapper(n, 'do', { ...scope, inIteration: true, inReduce: true }, diags);
      return;
    case 'at':
      checkSlotNames(n, ['in', 'index'], diags);
      walkWrapper(n, 'in', scope, diags);
      walkWrapper(n, 'index', scope, diags);
      return;
    case 'encode': {
      const as = n.attrs['as'] ?? '';
      if (!ENCODINGS.has(as) && !writtenUnderAnotherName(n, 'as')) {
        report(diags, n.node, 'TDC186', `<encode>: unknown encoding "${as}"`);
      }
      checkNumericBuiltinArgument(n.children, 'encode', diags);
      walkSlot(n.children, scope, diags, n);
      return;
    }
    case 'group': {
      // A size the engine cannot use disables grouping entirely and says nothing,
      // so the column comes out ungrouped and looks like the tag was never
      // written. `size="2.5"` is worse: it groups by neither 2 nor 3.
      const size = n.attrs['size'];
      if (size !== undefined && !/^[1-9][0-9]*$/.test(size.trim())) {
        report(
          diags,
          n.node,
          'TDC188',
          `<group size="${size}"> is not a whole number of characters`,
          'Write a positive whole number. A size the engine cannot use would turn ' +
            'grouping off and leave the value unchanged, with nothing to show why.',
        );
      }
      walkSlot(n.children, scope, diags, n);
      return;
    }
    case 'choose':
      walkChoose(n, scope, diags);
      return;
    case 'mask': {
      // The filter form of the same fault is TDC256 in data-refs.ts. A mask with
      // no pattern has nothing to keep, and the engine answered that literally:
      // it returned the empty string, so the column came out blank.
      const pattern = (n.attrs['pattern'] ?? '').trim();
      if (writtenUnderAnotherName(n, 'pattern')) {
        // Reported as the misspelling it is; "needs a pattern=" would be its echo.
      } else if (pattern === '') {
        report(
          diags,
          n.node,
          'TDC256',
          '<mask> needs a pattern= — without one it returns the empty string',
        );
      } else {
        // And the pattern itself. `mask=` on a gen and the `mask:` filter are both
        // pre-checked; this route was not, so the documented easy typo — `x[1-2]`,
        // a hyphen where the range wants `..` — passed `check` and aborted the run
        // with no code, no file and no line. The empty input is enough: parsing
        // happens before anything is consumed.
        try {
          applyMask(pattern, '');
        } catch (err) {
          report(
            diags,
            n.node,
            'TDC199',
            err instanceof Error ? err.message : String(err),
            'Indices are 0-based; ranges use "..", e.g. pattern="x[0..3]" or pattern="w[-1], w[0]".',
          );
        }
      }
      walkSlot(n.children, scope, diags, n);
      return;
    }
    case 'join':
    case 'split':
    case 'length':
    case 'to_number':
    case 'pad': {
      const width = n.attrs['width'];
      if (width !== undefined && !/^\d+$/.test(width.trim())) {
        report(
          diags,
          n.node,
          'TDC188',
          `<pad width="${width}"> is not a whole number of characters`,
          'Write the length the value should reach, e.g. <pad width="6" fill="0">. A longer ' +
            'value is left as it is.',
        );
      }
      walkSlot(n.children, scope, diags, n);
      return;
    }
    case 'slice': {
      for (const name of ['from', 'to']) {
        const raw = n.attrs[name];
        if (raw === undefined || /^-?\d+$/.test(raw.trim())) continue;
        report(
          diags,
          n.node,
          'TDC188',
          `<slice ${name}="${raw}"> is not a whole number`,
          'Positions are whole numbers counted from zero, and to= is not included: ' +
            '<slice from="0" to="3"> keeps three characters. A negative one counts from the ' +
            'end. Leave to= out to keep the rest.',
        );
      }
      walkSlot(n.children, scope, diags, n);
      return;
    }
    case 'upper':
    case 'lower':
    case 'capitalize':
    case 'title':
    case 'replace':
    case 'trim':
    case 'result':
    case 'do':
    case 'init':
    case 'in':
    case 'index':
    case 'then':
    case 'otherwise':
      walkSlot(n.children, scope, diags, n);
      return;
    case 'when':
    case 'test':
      // A value position cannot hold either: the evaluator has no case for them
      // outside the <choose> that reads them, and stopped the run with "unknown
      // compute tag <when>" — no code, no line — on a config `check` called valid.
      report(
        diags,
        n.node,
        'TDC181',
        n.name === 'when'
          ? '<when> is only valid inside <choose>'
          : '<test> is only valid inside <when>',
        'It is one branch of a <choose>, and outside one there is nothing to choose between. ' +
          'Wrap it: <choose><when><test>…</test><then>…</then></when><otherwise>…</otherwise></choose>.',
      );
      return;
    case 'let':
      // Reaching here means an operand position — a slot binds its <let>s before
      // walking the value. The evaluator stopped on it with "<let> is a binding
      // prefix, not a value expression", naming no file and no line.
      report(
        diags,
        n.node,
        'TDC180',
        '<let> is a binding, not a value — it is valid only ahead of the value in a slot',
        'A <let> names a value for the siblings after it, inside <result>, <then>, <do> and ' +
          'the like. Here it stands where a value is read. Move it up into the enclosing slot.',
      );
      return;
    case 'over':
      // Reaching here means no <each>/<reduce> consumed it — walkWrapper
      // descends into the over's CHILDREN and never revisits the tag itself.
      // Documented as not allowed outside them; it used to pass through
      // silently as a transparent wrapper.
      report(
        diags,
        n.node,
        'TDC181',
        '<over> is only valid inside <each> or <reduce>',
        'It names the list being walked. Outside those tags there is nothing to walk.',
      );
      return;
    default:
      return;
  }
}

function walkChoose(n: CN, scope: VScope, diags: Diagnostic[]): void {
  checkSlotNames(n, ['when', 'otherwise'], diags);
  let hasOtherwise = false;
  for (const child of n.children) {
    const cn = cnode(child);
    if (!cn) continue;
    if (cn.name === 'when') {
      walkWhen(cn, scope, diags);
    } else if (cn.name === 'otherwise') {
      hasOtherwise = true;
      walkSlot(cn.children, scope, diags, cn);
    }
  }
  if (!hasOtherwise) {
    report(diags, n.node, 'TDC184', '<choose> requires an <otherwise> branch');
  }
}

function walkWhen(n: CN, scope: VScope, diags: Diagnostic[]): void {
  checkSlotNames(n, ['test', 'then'], diags);
  const test = n.children.map(cnode).find((c) => c?.name === 'test');
  if (!test) {
    report(diags, n.node, 'TDC187', '<when> requires a <test> child');
  } else {
    // One question, read first. An empty <test> passed `check` and stopped the run;
    // a second predicate was never asked, and the branch was taken on the first
    // alone. Neither is walked further: nothing will ever run them.
    const [pred, ...unasked] = test.children.map(cnode).filter((c): c is CN => c !== undefined);
    if (!pred) {
      report(
        diags,
        test.node,
        'TDC187',
        '<test> holds no predicate',
        'It needs one question to answer — <equals>, <greater_than>, <less_than> or ' +
          '<is_digit>. With nothing there the run would stop on the first row.',
      );
    } else {
      walkPredicate(pred, scope, diags);
    }
    for (const extra of unasked) {
      report(
        diags,
        extra.node,
        'TDC189',
        `<${extra.name}> is never asked — <test> holds one predicate, and only the first is read`,
        'The branch is taken on the first predicate alone. To ask two things, put a second ' +
          '<choose> inside <then>.',
      );
    }
  }
  walkWrapper(n, 'then', scope, diags);
}

/**
 * A `<str>` literal under a comparison, holding something that is not a number.
 *
 * The three comparisons work on NUMBERS. A string of digits is accepted and read as
 * one — `<equals><str v="7"/><int v="7"/></equals>` is true — so the tag is not
 * "integers only", and refusing every `<str>` would break a config that works. What
 * cannot work is a `<str>` whose text is not a number: measured, the run stopped with
 * `expected an integer in <equals>, got the string "ab"`, naming no file, no line and
 * no code, on a config `check` had called valid.
 *
 * Only a LITERAL is checked. What a `<field>` or a `<use>` will hold is not known
 * before the run, and a refusal here has to be a proof.
 */
function checkComparisonLiterals(n: CN, diags: Diagnostic[]): void {
  for (const child of n.children) {
    const c = cnode(child);
    if (c?.name !== 'str') continue;
    const raw = (c.attrs['v'] ?? '').trim();
    if (/^-?\d+$/.test(raw)) continue;
    report(
      diags,
      c.node,
      'TDC287',
      `<${n.name}> compares numbers, and <str v="${c.attrs['v'] ?? ''}"> is not one`,
      'A <str> holding digits is read as the number it spells, so <str v="7"/> is fine. ' +
        'This one is not a number, so the run would stop on the first row. Use <int>, or ' +
        '<to_number> around the value you meant to compare.',
    );
  }
}

function walkPredicate(n: CN, scope: VScope, diags: Diagnostic[]): void {
  switch (n.name) {
    case 'equals':
    case 'greater_than':
    case 'less_than':
      if (n.children.length !== 2) {
        report(diags, n.node, 'TDC183', `<${n.name}> requires exactly 2 children`);
      }
      checkComparisonLiterals(n, diags);
      for (const c of n.children) walkExpr(c, scope, diags);
      return;
    case 'is_digit': {
      // It reads its first child and nothing else: a second was never looked at,
      // and none at all stopped the run with "<is_digit> requires a child".
      const count = n.children.filter((c) => cnode(c) !== undefined).length;
      if (count !== 1) {
        report(
          diags,
          n.node,
          'TDC183',
          `<is_digit> requires exactly 1 child, found ${String(count)}`,
        );
      }
      checkNumericBuiltinArgument(n.children, 'is_digit', diags);
      for (const child of n.children) walkExpr(child, scope, diags);
      return;
    }
    default:
      report(diags, n.node, 'TDC180', `unknown predicate <${n.name}> (valid only inside <test>)`);
  }
}
