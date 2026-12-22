/**
 * Which of the three readings a `<sequence>` body has.
 *
 * The body says which, and the three mean genuinely different things:
 *
 *   - **simple** — one unnamed `<gen>` and nothing else. The classic sequence.
 *   - **compound** — every `<gen>` named. Several columns, `Name.Field` each,
 *     and no value of its own.
 *   - **composed** — anything else: an unnamed `<gen>` beside something, or a
 *     `<data>` literal. The unnamed gens and the literals concatenate into the
 *     sequence's own value; named gens stay fields beside it.
 *
 * Kept apart from the validator because the config builder asks the same
 * question, and a rule about what a body MEANS that two files answer separately
 * is a rule that drifts.
 */

import type { Diagnostic } from '../errors/index.js';
import { attrValueRange, nodeRange } from '../errors/index.js';
import {
  type DataElementContext,
  OpenCloseElementContext,
  type SelfClosingElementContext,
} from '../generated/TDCParser.js';
import {
  asDataSelfClosed,
  asDataWithBody,
  constantFieldName,
  contentElements,
  elementKind,
  elementName,
  extractAttrs,
  extractDataText,
} from '../processor/walk.js';

export type SequenceShape = 'simple' | 'compound' | 'composed';

export function sequenceShape(named: readonly boolean[], hasLiteral: boolean): SequenceShape {
  const namedCount = named.filter(Boolean).length;
  // Every <gen> named and a literal beside them is composed: the literal is the
  // value (`composesOwnValue` builds it so), and calling it a compound refused it
  // as a parent for having none.
  if (namedCount === named.length && !hasLiteral) return 'compound';
  if (named.length > 1 || hasLiteral) return 'composed';
  return 'simple';
}

/**
 * A `<data>` inside a `<sequence>` reads `name` and nothing else.
 *
 * It is a literal, or — with a name — a constant field. An output type belongs
 * on the `<data>` in the `<line>`, where the column is actually emitted, and
 * silently dropping one here is the failure this whole reading was introduced to
 * end.
 */
export function checkSequenceDataAttrs(
  seqEl: OpenCloseElementContext,
  diagnostics: Diagnostic[],
): void {
  for (const el of contentElements(seqEl.content())) {
    const k = elementKind(el);
    if (k?.kind === 'data') checkDataAttrs(k.node, diagnostics);
  }
}

function checkDataAttrs(data: DataElementContext, diagnostics: Diagnostic[]): void {
  // Both forms: `<data type="int"/>` in a sequence reads its type no more than
  // the paired form does.
  const attrs = asDataWithBody(data)?.attr() ?? asDataSelfClosed(data)?.attr() ?? [];
  for (const attr of attrs) {
    const attrName = attr._attrName?.text ?? '';
    if (attrName === 'name' || attrName === 'comment') continue;
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(attr),
      message: `<data> inside <sequence> does not read "${attrName}" — it is ignored`,
      hint: 'Inside a <sequence> a <data> is a literal or, with name="…", a constant field. Output types belong on the <data> in the <line>.',
      code: 'TDC015',
    });
  }
}

/**
 * TDC326: `${{…}}` in a `<data>` inside a `<sequence>`.
 *
 * The same tag reads two ways. In a `<line>` its text is output, and `${{Name}}` is filled in
 * with the row's value. In a `<sequence>` it is part of the value — the space between a first
 * name and a last name, or a constant field — and every character of it is text, the braces
 * included. Someone who moves `<data>${{FirstName}}.</data>` from a line into a sequence to
 * build an email gets `${{FirstName}}.42@mail.com` in the data, and `check` used to call that
 * valid. A warning, not an error: the run does what the config says; it is the config that
 * does not say what was meant.
 */
export function checkSequenceDataInterpolation(
  seqEl: OpenCloseElementContext,
  diagnostics: Diagnostic[],
): void {
  for (const el of contentElements(seqEl.content())) {
    const k = elementKind(el);
    if (k?.kind === 'data') checkDataInterpolation(k.node, diagnostics);
  }
}

function checkDataInterpolation(data: DataElementContext, diagnostics: Diagnostic[]): void {
  if (!extractDataText(data).includes('${{')) return;
  diagnostics.push({
    severity: 'warning',
    source: 'validator',
    ...nodeRange(data),
    message: '${{…}} in a <data> inside a <sequence> is not filled in — it is printed as written',
    hint:
      'Inside a <sequence>, <data> is fixed text that becomes part of the value, and all of it ' +
      'is text: the braces too. ${{Name}} is filled in in the <data> of a <line> or of a ' +
      '<case>, not here. To ' +
      'build a value from another column, use a <compute> sequence, or write the parts side by ' +
      'side in the <line>: <data>${{FirstName}}.${{N}}@mail.com</data>.',
    code: 'TDC326',
  });
}

/**
 * TDC327: a `<data>` literal beside `<gen if="…">` branches.
 *
 * A sequence with `if=` branches picks ONE branch per row, and its value is what that branch
 * draws. Text written beside the branches belongs to none of them: the engine dropped it and
 * `check` said nothing, so `<data>X-</data>` in front of the branches simply never appeared. No
 * config, page or fixture writes it (none of 407 conditional sequences found on 2026-12-04), so
 * it is refused rather than given a meaning nobody asked for.
 *
 * A NAMED `<data>` is not text beside the branches: it is a constant field of the sequence, as
 * in any other body, and is checked as one.
 */
export function checkConditionalSequenceData(
  seqEl: OpenCloseElementContext,
  diagnostics: Diagnostic[],
): void {
  for (const el of contentElements(seqEl.content())) {
    const k = elementKind(el);
    if (k?.kind !== 'data') continue;
    // A named `<data>` is a constant field, of this body as of any other: it is
    // read as `${{Name.field}}` and never was part of the value. It answers to
    // the rules every constant field does.
    if (constantFieldName(k.node) !== undefined) {
      checkDataAttrs(k.node, diagnostics);
      checkDataInterpolation(k.node, diagnostics);
      continue;
    }
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...nodeRange(k.node),
      message: '<data> cannot stand beside <gen if="…"> branches — it belongs to none of them',
      hint:
        'A sequence with if= branches picks one branch per row, and its value is what that ' +
        'branch draws, so text beside the branches would never appear. Put the text in the ' +
        '<line> that prints the value (<data>X-${{Name}}</data>), build the value in a <compute> ' +
        'sequence, or give each branch its own text with a <mix> or a <switch>. A <data name="…"> ' +
        'may stand here: it is a constant field, read as ${{Name.field}}.',
      code: 'TDC327',
    });
  }
}

/**
 * TDC015: a `name=` on a `<gen>` in a sequence with `<gen if="…">` branches.
 *
 * Such a sequence has one value — what the branch that fired drew — and no field per branch,
 * so the name did nothing: `check` called the config valid, and `${{Seq.name}}` was then
 * refused as a field the sequence does not have. Reported as the attribute it is, one the
 * generator does not read here.
 */
export function checkBranchNames(
  gens: readonly (OpenCloseElementContext | SelfClosingElementContext)[],
  diagnostics: Diagnostic[],
): void {
  for (const gen of gens) {
    const attr = gen.attr().find((a) => a._attrName?.text === 'name');
    if (!attr) continue;
    diagnostics.push({
      severity: 'error',
      source: 'validator',
      ...attrValueRange(attr),
      message: 'a <gen> beside if= branches takes no name — the sequence has one value, not fields',
      hint:
        'A sequence with if= branches picks one branch per row, and its value is what that ' +
        'branch draws: read it as ${{Name}}. Remove name=. For several columns per row, use ' +
        'one conditional sequence per column, or a <data name="…"> beside the branches for a ' +
        'constant one.',
      code: 'TDC015',
    });
  }
}

/**
 * The values a sequence will actually produce, when the config says so outright.
 *
 * Only a body that is one unnamed `<gen type="text" value="a,b,c">` qualifies —
 * a text generator's list is always literal, never a file or a pack, so what is
 * written is what comes out.
 *
 * Unless something rewrites it. `case="upper"` turns `Male` into `MALE` and
 * `mask="xxxx"` turns `Female` into `Fema`, so a comparison against the written
 * word would then be wrong in both directions — flagging a config that works and
 * accepting one that never matches. `repeat=` makes the value a list rather than
 * a word. Any of the three, and the values stop being knowable from here.
 *
 * `drawn` asks what the generator draws instead of what the cell prints, which is
 * what `parent=` compares: there `case=` and `mask=` change nothing.
 */
export function finiteTextValues(
  shape: SequenceShape,
  gens: readonly (OpenCloseElementContext | SelfClosingElementContext)[],
  drawn = false,
): readonly string[] | undefined {
  if (shape !== 'simple' || gens.length !== 1) return undefined;
  const only = gens[0];
  if (!only) return undefined;
  const attrs = extractAttrs(only.attr());
  if (attrs['type'] !== 'text') return undefined;
  if (!drawn && (attrs['case'] !== undefined || attrs['mask'] !== undefined)) return undefined;
  if (attrs['repeat'] !== undefined) return undefined;
  const raw = attrs['value'];
  if (raw === undefined || raw.trim() === '') return undefined;
  return raw.split(',').map((v) => v.trim());
}

/**
 * Is this sequence written inside a `<distinct>` or `<uniq>`? The group rearranges its members'
 * finished cells, so a child of one compares what the cell prints, not what was drawn.
 */
export function insideGroup(el: OpenCloseElementContext | SelfClosingElementContext): boolean {
  let up = el.parent;
  while (up && !(up instanceof OpenCloseElementContext)) up = up.parent;
  const tag = up ? elementName(up) : undefined;
  return tag === 'distinct' || tag === 'uniq';
}
