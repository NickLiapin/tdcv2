/**
 * Navigation + hover brains: hover tooltips, go-to-definition, find-
 * references, and rename for the names a config declares.
 *
 * Pure, position-based. A name under the caret comes from `names.ts`, which
 * reads the document the way `check` does and knows every place a name can
 * stand; a tag or an attribute is found by scanning the text around the caret.
 * Then each feature acts on what it found:
 *   - hover      → a short doc for the tag / attribute / name
 *   - definition → the tag that declares the name
 *   - references → every place that names it
 *   - rename     → replace exactly that name at each of those places, or say
 *                  why the config would not survive it
 */

import { RESERVED_SEQUENCE_NAMES } from '../validator/known.js';

import { ATTR_DOCS, TAG_DOCS } from './docs.js';
import { collectNames, type NameIndex, type NameSymbol, type Occurrence } from './names.js';
import type { Position, Range } from './types.js';

export interface Hover {
  readonly contents: string;
  readonly range: Range;
}

export interface TextEdit {
  readonly range: Range;
  readonly newText: string;
}

/** Why a rename was not made. The message is for the reader of the editor. */
export class RenameRefused extends Error {
  public override readonly name = 'RenameRefused';
}

// --- position ⇄ offset -----------------------------------------------------

function offsetAt(text: string, position: Position): number {
  const lines = text.split('\n');
  let offset = 0;
  for (let i = 0; i < position.line && i < lines.length; i++) {
    offset += (lines[i] ?? '').length + 1; // +1 for the '\n'
  }
  return offset + position.character;
}

function positionAt(text: string, offset: number): Position {
  const clamped = Math.max(0, Math.min(offset, text.length));
  const before = text.slice(0, clamped);
  return {
    line: (before.match(/\n/g) ?? []).length,
    character: clamped - (before.lastIndexOf('\n') + 1),
  };
}

function rangeAt(text: string, start: number, end: number): Range {
  return { start: positionAt(text, start), end: positionAt(text, end) };
}

// --- what's under the caret ------------------------------------------------

interface Token {
  readonly name: string;
  readonly range: Range;
}

/** The word a pattern captures around the caret, when the caret is on one. */
function wordAt(text: string, offset: number, pattern: RegExp): Token | null {
  for (const m of text.matchAll(pattern)) {
    const name = m[1];
    if (name === undefined) continue;
    const start = m.index + m[0].indexOf(name);
    if (offset >= start && offset <= start + name.length) {
      return { name, range: rangeAt(text, start, start + name.length) };
    }
  }
  return null;
}

/** The name at an offset; a value after a name (`Gender.Male`) leads to the name it belongs to. */
function nameAt(
  names: NameIndex,
  offset: number,
): { readonly symbol: NameSymbol; readonly start: number; readonly end: number } | undefined {
  const covers = (o: { readonly start: number; readonly end: number }): boolean =>
    offset >= o.start && offset <= o.end;
  return names.occurrences.find(covers) ?? names.tails.find(covers);
}

function placesOf(names: NameIndex, symbol: NameSymbol): readonly Occurrence[] {
  return names.occurrences.filter((o) => o.symbol === symbol);
}

// --- features --------------------------------------------------------------

const KIND_WORDS: Readonly<Record<NameSymbol['kind'], string>> = {
  column: 'a sequence, declared in this file',
  field: 'a field, declared in this file',
  pool: 'a pool, declared in this file',
  unknown: 'a sequence, not declared in this file',
};

export function computeHover(text: string, position: Position): Hover | null {
  const offset = offsetAt(text, position);
  const name = nameAt(collectNames(text), offset);
  if (name) {
    return {
      contents: `**\`${name.symbol.name}\`** — ${KIND_WORDS[name.symbol.kind]}.`,
      range: rangeAt(text, name.start, name.end),
    };
  }
  const tag = wordAt(text, offset, /<\/?([A-Za-z][\w-]*)/g);
  if (tag) {
    const doc = TAG_DOCS[tag.name];
    return doc ? { contents: `**\`<${tag.name}>\`** — ${doc}`, range: tag.range } : null;
  }
  const attr = wordAt(text, offset, /([A-Za-z_][\w-]*)\s*=\s*["']/g);
  const doc = attr ? ATTR_DOCS[attr.name] : undefined;
  return attr && doc ? { contents: `**\`${attr.name}\`** — ${doc}`, range: attr.range } : null;
}

export function computeDefinition(text: string, position: Position): Range | null {
  const names = collectNames(text);
  const name = nameAt(names, offsetAt(text, position));
  const declared = name && placesOf(names, name.symbol).find((o) => o.declares);
  return declared ? rangeAt(text, declared.start, declared.end) : null;
}

export function computeReferences(text: string, position: Position): Range[] {
  const names = collectNames(text);
  const name = nameAt(names, offsetAt(text, position));
  return name ? placesOf(names, name.symbol).map((o) => rangeAt(text, o.start, o.end)) : [];
}

/** The name a rename at this position would change, or null where there is none to change. */
export function computeRenameTarget(text: string, position: Position): Range | null {
  const target = renameTarget(collectNames(text), offsetAt(text, position));
  return target ? rangeAt(text, target.start, target.end) : null;
}

/** Only a name itself: the `Male` of `Gender.Male` is a value, and a new one would not follow. */
function renameTarget(names: NameIndex, offset: number): Occurrence | undefined {
  return names.occurrences.find((o) => offset >= o.start && offset <= o.end);
}

/**
 * The edits that rename what is under the caret, none when that is not a name.
 *
 * @throws RenameRefused when the renamed config would not say what this one says.
 */
export function computeRename(text: string, position: Position, newName: string): TextEdit[] {
  const names = collectNames(text);
  const target = renameTarget(names, offsetAt(text, position));
  if (!target) return [];
  const { symbol } = target;
  if (newName === symbol.name) return [];
  if (names.broken) {
    throw new RenameRefused(
      `cannot rename "${symbol.name}" while the file does not parse — a reference could be missed. Fix the syntax error first.`,
    );
  }
  if (symbol.kind !== 'field' && newName.startsWith('_')) {
    throw new RenameRefused(
      `"${newName}" starts with "_", which is reserved for the built-ins (${RESERVED_SEQUENCE_NAMES.join(', ')}).`,
    );
  }
  const places = placesOf(names, symbol);
  checkRename(text, places, symbol, newName);
  return places.map((o) => ({ range: rangeAt(text, o.start, o.end), newText: newName }));
}

/**
 * Read the renamed text the way the original was read, and refuse unless the new name stands for
 * the same thing in the same places. That one question covers a name already taken, one that an
 * expression cannot spell, and one that was a plain word in a condition until it became a column.
 */
function checkRename(
  text: string,
  places: readonly Occurrence[],
  symbol: NameSymbol,
  newName: string,
): void {
  let renamed = '';
  let from = 0;
  const wanted: number[] = [];
  for (const place of places) {
    renamed += text.slice(from, place.start);
    wanted.push(renamed.length);
    renamed += newName;
    from = place.end;
  }
  renamed += text.slice(from);

  const after = collectNames(renamed);
  const lineOf = (offset: number): string => String(positionAt(renamed, offset).line + 1);
  const at = (start: number): Occurrence | undefined =>
    after.occurrences.find((o) => o.start === start && o.end === start + newName.length);
  const [first] = wanted;
  const same = first === undefined ? undefined : at(first)?.symbol;

  if (!same || after.broken || wanted.some((start) => at(start)?.symbol !== same)) {
    const lost = wanted.find((start) => !same || at(start)?.symbol !== same) ?? first ?? 0;
    throw new RenameRefused(
      `cannot rename "${symbol.name}" to "${newName}": on line ${lineOf(lost)} it would not be read as that name.`,
    );
  }
  const extra = after.occurrences.find((o) => o.symbol === same && !wanted.includes(o.start));
  if (extra) {
    throw new RenameRefused(
      extra.declares
        ? `"${newName}" is already declared on line ${lineOf(extra.start)}.`
        : `"${newName}" is already written on line ${lineOf(extra.start)} and means something else there; it would be read as this name.`,
    );
  }
}
