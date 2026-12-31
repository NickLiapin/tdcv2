/**
 * Finite regex generator.
 *
 * This is intentionally not a full JavaScript RegExp implementation.
 * It parses a deterministic, portable subset that is useful for data
 * construction and rejects patterns with unbounded output length.
 */

import { memoByText } from '../lib/memo.js';
import { randomInt, randomPick } from '../prng/random.js';
import { resolveAlphabetChars } from '../unicode/alphabets.js';

import type { Generator } from './generator.js';
import { escapedLiteral, hexEscape } from './regex-escape.js';
import { plainWhole } from '../lib/plain-number.js';

export const DEFAULT_REGEX_MAX_LENGTH = 32;

/**
 * How many groups may stand inside one another. The parser calls itself for each, so a pattern of
 * brackets alone would run it out of stack. The same ceiling lives in every implementation.
 */
export const MAX_GROUP_NESTING = 32;

const DIGITS = charsBetween('0', '9');
const LOWER = charsBetween('a', 'z');
const UPPER = charsBetween('A', 'Z');
const WORD = [...UPPER, ...LOWER, ...DIGITS, '_'];
const SPACES = [' ', '\t'];
const PRINTABLE_ASCII = charsBetween(' ', '~');
const GROUP_NAME = /^[A-Za-z_][A-Za-z0-9_]*$/;

export interface RegexGenAttrs {
  readonly pattern: string;
  readonly regexMaxLength?: number | string | undefined;
}

export interface RegexProgram {
  readonly maxLength: number;
  readonly captureCount: number;
}

type RegexNode =
  | EmptyNode
  | LiteralNode
  | CharSetNode
  | SequenceNode
  | AlternationNode
  | RepeatNode
  | CaptureNode
  | BackrefNode
  | ConditionalNode;

interface EmptyNode {
  readonly kind: 'empty';
}

interface LiteralNode {
  readonly kind: 'literal';
  readonly value: string;
}

interface CharSetNode {
  readonly kind: 'charSet';
  readonly chars: readonly string[];
}

interface SequenceNode {
  readonly kind: 'sequence';
  readonly parts: readonly RegexNode[];
}

interface AlternationNode {
  readonly kind: 'alternation';
  readonly choices: readonly RegexNode[];
}

interface RepeatNode {
  readonly kind: 'repeat';
  readonly node: RegexNode;
  readonly min: number;
  readonly max: number;
}

interface CaptureNode {
  readonly kind: 'capture';
  readonly index: number;
  readonly node: RegexNode;
  readonly maxLength: number;
}

interface BackrefNode {
  readonly kind: 'backref';
  readonly index: number;
}

/**
 * `(?(area)yes|no)` — the branch is decided by whether a group produced
 * anything, not by chance. It draws nothing, so a pattern that gains a
 * conditional keeps the rest of its values.
 */
interface ConditionalNode {
  readonly kind: 'conditional';
  readonly index: number;
  readonly yes: RegexNode;
  readonly no: RegexNode;
}

interface ParsedRegexProgram extends RegexProgram {
  readonly root: RegexNode;
  readonly captureMaxLengths: ReadonlyMap<number, number>;
}

interface ClassAtom {
  readonly chars: readonly string[];
  readonly single?: string | undefined;
}

interface GenerateContext {
  readonly captures: string[];
}

export class RegexGeneratorError extends Error {
  public override readonly name = 'RegexGeneratorError';
}

export function parseRegexMaxLength(
  raw: number | string | undefined,
  fallback = DEFAULT_REGEX_MAX_LENGTH,
): number {
  if (raw === undefined) return fallback;
  const value = typeof raw === 'number' ? raw : plainWhole(raw);
  if (!Number.isSafeInteger(value) || value <= 0) {
    throw new RegexGeneratorError(
      `regex_max_length must be a positive integer, got "${String(raw)}"`,
    );
  }
  return value;
}

export function parseRegexProgram(
  pattern: string,
  attrs: Pick<RegexGenAttrs, 'regexMaxLength'> = {},
): RegexProgram {
  return parseRegex(pattern, parseRegexMaxLength(attrs.regexMaxLength));
}

export function regexGenerator(attrs: RegexGenAttrs): Generator {
  const program = parseRegex(attrs.pattern, parseRegexMaxLength(attrs.regexMaxLength));
  return (count, prng) => {
    const out: string[] = new Array<string>(count);
    for (let i = 0; i < count; i++) {
      out[i] = generateNode(program.root, { captures: [] }, prng);
    }
    return out;
  };
}

/**
 * The ceiling `regexSpaceSize` saturates at, rather than overflowing.
 *
 * Five languages have to arrive at the same number, and past this point the only question
 * anyone asks of it — is there room for this many rows? — has the same answer whatever the
 * pattern: yes. 2^53 − 1 is the largest integer every one of the five holds exactly.
 */
export const REGEX_SPACE_CAP = Number.MAX_SAFE_INTEGER;

/**
 * The most different strings a pattern can produce — what `uniq="true"` checks a count against
 * before it draws anything.
 *
 * Counted over the parse tree. A character class contributes its distinct characters, a
 * sequence multiplies, an alternation adds, and `{m,n}` adds up every length it allows — so
 * `[A-Z]{2}-[0-9]{4}` is 26² · 10⁴ = 6 760 000, and `[0-9]{2,3}` is 10² + 10³ = 1 100.
 *
 * That is EXACT for what identifiers are made of: letters, digits, literals, fixed and bounded
 * repeats. Otherwise it is an UPPER BOUND — never a lower one, because every string needs at
 * least one way to be produced and some have two. `(a|ab)(c|bc)` reaches `abc` along both and is
 * counted twice; a conditional counts both its branches although a row takes one. A
 * back-reference counts once, because what it repeats was already counted where the group
 * stands. An overstatement never lets a request through that cannot be met: the draw notices
 * the space running dry and says so (see `uniq-simple.ts`).
 */
export function regexSpaceSize(attrs: RegexGenAttrs): number {
  const program = parseRegex(attrs.pattern, parseRegexMaxLength(attrs.regexMaxLength));
  return spaceOf(program.root);
}

const saturate = (n: number): number => (n > REGEX_SPACE_CAP ? REGEX_SPACE_CAP : n);
// Exact below the cap: two integers whose true product or sum is at most 2^53 multiply and add
// exactly as doubles, and anything past it clamps to the same ceiling in every language.
const times = (a: number, b: number): number => saturate(a * b);
const plus = (a: number, b: number): number => saturate(a + b);

function spaceOf(node: RegexNode): number {
  switch (node.kind) {
    case 'empty':
    case 'literal':
    case 'backref':
      return 1;
    case 'charSet':
      return new Set(node.chars).size;
    case 'sequence':
      return node.parts.reduce((n, part) => times(n, spaceOf(part)), 1);
    case 'alternation':
      return node.choices.reduce((n, choice) => plus(n, spaceOf(choice)), 0);
    case 'capture':
      return spaceOf(node.node);
    case 'conditional':
      return plus(spaceOf(node.yes), spaceOf(node.no));
    case 'repeat': {
      const inner = spaceOf(node.node);
      let term = 1;
      for (let i = 0; i < node.min; i++) term = times(term, inner);
      let total = 0;
      for (let i = node.min; i <= node.max; i++) {
        total = plus(total, term);
        term = times(term, inner);
      }
      return total;
    }
  }
}

/** Can the pattern make an empty text? Asked of a column's type: such a cell is a blank. */
export function regexCanBeEmpty(pattern: string): boolean {
  return canBeEmpty(parseRegex(pattern, Number.MAX_SAFE_INTEGER).root);
}

function canBeEmpty(node: RegexNode): boolean {
  switch (node.kind) {
    case 'literal':
      return node.value === '';
    case 'charSet':
      return false;
    case 'empty':
    // The group it repeats may sit under a `?` and never have been taken.
    // falls through
    case 'backref':
      return true;
    case 'sequence':
      return node.parts.every(canBeEmpty);
    case 'alternation':
      return node.choices.some(canBeEmpty);
    case 'capture':
      return canBeEmpty(node.node);
    case 'conditional':
      return canBeEmpty(node.yes) || canBeEmpty(node.no);
    case 'repeat':
      return node.min === 0 || canBeEmpty(node.node);
  }
}

// Keyed by the limit, a colon, then the pattern: the limit is digits only, so the first colon
// always ends it, whatever the pattern holds. See lib/memo.ts for why a parse is kept.
const parseRegexOnce = memoByText((key) => {
  const colon = key.indexOf(':');
  return parseRegexText(key.slice(colon + 1), Number(key.slice(0, colon)));
});

function parseRegex(pattern: string, regexMaxLength: number): ParsedRegexProgram {
  return parseRegexOnce(`${String(regexMaxLength)}:${pattern}`);
}

function parseRegexText(pattern: string, regexMaxLength: number): ParsedRegexProgram {
  const parser = new RegexParser(pattern);
  const root = parser.parse();
  const maxLength = computeMaxLength(root, parser.captureMaxLengths);
  if (maxLength > regexMaxLength) {
    throw new RegexGeneratorError(
      `regex can produce ${String(maxLength)} characters, which exceeds regex_max_length=${String(
        regexMaxLength,
      )}`,
    );
  }
  return {
    root,
    maxLength,
    captureCount: parser.captureCount,
    captureMaxLengths: parser.captureMaxLengths,
  };
}

class RegexParser {
  private pos = 0;
  private openGroups = 0;
  private closedCaptureCount = 0;
  private readonly mutableCaptureMaxLengths = new Map<number, number>();
  /** Every name written down, so a repeat is caught even when nested. */
  private readonly declaredNames = new Set<string>();
  /** Names of groups that have CLOSED — the only ones a reference may reach. */
  private readonly closedNames = new Map<string, number>();
  public captureCount = 0;

  /** The pattern by character, not by UTF-16 unit: 😀 is one of them, to a class and a quantifier. */
  private readonly chars: readonly string[];

  public constructor(pattern: string) {
    this.chars = Array.from(pattern);
  }

  public get captureMaxLengths(): ReadonlyMap<number, number> {
    return this.mutableCaptureMaxLengths;
  }

  public parse(): RegexNode {
    const node = this.parseAlternation();
    if (!this.atEnd()) {
      throw this.error(`unexpected "${String(this.peek())}"`);
    }
    return node;
  }

  private parseAlternation(): RegexNode {
    const choices: RegexNode[] = [this.parseSequence()];
    while (this.peek() === '|') {
      this.pos += 1;
      choices.push(this.parseSequence());
    }
    return choices.length === 1 ? (choices[0] ?? emptyNode()) : { kind: 'alternation', choices };
  }

  private parseSequence(): RegexNode {
    const parts: RegexNode[] = [];
    while (!this.atEnd()) {
      const ch = this.peek();
      if (ch === ')' || ch === '|') break;
      parts.push(this.parseRepeatedAtom());
    }
    if (parts.length === 0) return emptyNode();
    return parts.length === 1 ? (parts[0] ?? emptyNode()) : { kind: 'sequence', parts };
  }

  private parseRepeatedAtom(): RegexNode {
    const atom = this.parseAtom();
    const ch = this.peek();
    if (ch === undefined) return atom;

    if (ch === '?') {
      this.pos += 1;
      return this.finishRepeat(atom, 0, 1);
    }
    if (ch === '*') {
      throw this.error('unbounded "*" quantifier is not allowed; use "{0,n}"');
    }
    if (ch === '+') {
      throw this.error('unbounded "+" quantifier is not allowed; use "{1,n}"');
    }
    if (ch === '{') {
      return this.parseBoundedRepeat(atom);
    }
    return atom;
  }

  private finishRepeat(node: RegexNode, min: number, max: number): RegexNode {
    if (max < min) {
      throw this.error(`invalid quantifier bounds {${String(min)},${String(max)}}`);
    }
    const next = this.peek();
    if (next === '?') {
      throw this.error('lazy quantifiers are not supported');
    }
    if (next === '*' || next === '+' || next === '{') {
      throw this.error('stacked quantifiers are not supported');
    }
    return { kind: 'repeat', node, min, max };
  }

  private parseBoundedRepeat(node: RegexNode): RegexNode {
    this.expect('{');
    const minText = this.readDigits();
    if (minText.length === 0) {
      throw this.error('quantifier must start with a number');
    }
    const min = parseSafeInteger(minText, () =>
      this.error(`invalid quantifier number "${minText}"`),
    );

    if (this.peek() === '}') {
      this.pos += 1;
      return this.finishRepeat(node, min, min);
    }

    this.expect(',');
    const maxText = this.readDigits();
    if (maxText.length === 0) {
      throw this.error('unbounded "{n,}" quantifier is not allowed; use "{n,m}"');
    }
    const max = parseSafeInteger(maxText, () =>
      this.error(`invalid quantifier number "${maxText}"`),
    );
    this.expect('}');
    return this.finishRepeat(node, min, max);
  }

  private parseAtom(): RegexNode {
    const ch = this.peek();
    if (ch === undefined) return emptyNode();
    if (ch === '(') {
      if (this.openGroups === MAX_GROUP_NESTING) {
        throw this.error(`groups nest deeper than ${String(MAX_GROUP_NESTING)} levels`);
      }
      this.openGroups += 1;
      const group = this.parseGroup();
      this.openGroups -= 1;
      return group;
    }
    if (ch === '[') return this.parseCharClass();
    if (ch === '\\') return this.parseEscape();
    if (ch === '.') {
      this.pos += 1;
      return charSet(PRINTABLE_ASCII);
    }
    if (ch === '^' || ch === '$') {
      this.pos += 1;
      return emptyNode();
    }
    if (ch === '*' || ch === '+' || ch === '?' || ch === '{') {
      throw this.error(`quantifier "${ch}" has no target`);
    }
    this.pos += 1;
    return { kind: 'literal', value: ch };
  }

  private parseGroup(): RegexNode {
    this.expect('(');
    let capturing = true;
    let name: string | undefined;
    if (this.peek() === '?') {
      if (this.ahead('?:')) {
        this.pos += 2;
        capturing = false;
      } else if (this.ahead('?(')) {
        this.pos += 2;
        return this.parseConditional();
      } else if (this.ahead('?<') && !this.atLookbehind()) {
        this.pos += 2;
        name = this.parseGroupName();
      } else {
        throw this.error(
          'lookaround groups are not supported: they inspect text that already exists, ' +
            'and nothing here is matching anything',
        );
      }
    }

    const index = capturing ? this.captureCount + 1 : undefined;
    if (index !== undefined) this.captureCount = index;

    const node = this.parseAlternation();
    this.expect(')');

    if (index === undefined) return node;

    this.closedCaptureCount = Math.max(this.closedCaptureCount, index);
    const groupMax = computeMaxLength(node, this.mutableCaptureMaxLengths);
    this.mutableCaptureMaxLengths.set(index, groupMax);
    if (name !== undefined) this.closedNames.set(name, index);
    return { kind: 'capture', index, node, maxLength: groupMax };
  }

  /** `(?<=` and `(?<!` are lookbehind, not a group whose name begins with "=". */
  private atLookbehind(): boolean {
    return this.ahead('?<=') || this.ahead('?<!');
  }

  /** The `name` of `(?<name>…)`, up to the closing `>`. */
  private parseGroupName(): string {
    const start = this.pos;
    while (!this.atEnd() && this.peek() !== '>') this.pos += 1;
    const name = this.textFrom(start);
    this.expect('>');
    if (name.length === 0) throw this.error('a named group needs a name: (?<area>...)');
    if (!GROUP_NAME.test(name)) {
      throw this.error(
        `group name "${name}" must start with a letter or "_" and hold only letters, digits and "_"`,
      );
    }
    // Checked where the name is WRITTEN, not where the group closes, so a
    // repeat is caught even when one named group sits inside another.
    if (this.declaredNames.has(name)) throw this.error(`group name "${name}" is already used`);
    this.declaredNames.add(name);
    return name;
  }

  /** `(?(area)yes|no)` — the `(?(` is already consumed. */
  private parseConditional(): RegexNode {
    const start = this.pos;
    while (!this.atEnd() && this.peek() !== ')') this.pos += 1;
    const test = this.textFrom(start);
    this.expect(')');
    const index = this.resolveConditionalTest(test);

    const yes = this.parseSequence();
    let no: RegexNode = emptyNode();
    if (this.peek() === '|') {
      this.pos += 1;
      no = this.parseSequence();
    }
    if (this.peek() === '|') {
      throw this.error(
        'a conditional group takes at most two branches: (?(area)yes|no). ' +
          'Group a choice of its own: (?(area)(?:x|y)|z)',
      );
    }
    this.expect(')');
    return { kind: 'conditional', index, yes, no };
  }

  private resolveConditionalTest(test: string): number {
    if (test.length === 0) {
      throw this.error('a conditional group needs a group to test: (?(area)yes|no)');
    }
    if (isDigit(test[0] ?? '')) {
      const index = parseSafeInteger(test, () =>
        this.error(`invalid conditional group "(?(${test})...)"`),
      );
      if (index <= 0 || index > this.closedCaptureCount) {
        throw this.error(
          `conditional group "(?(${test})...)" tests group ${test}, which is not generated yet`,
        );
      }
      return index;
    }
    const index = this.closedNames.get(test);
    if (index === undefined) {
      throw this.error(
        `conditional group "(?(${test})...)" tests group "${test}", which is not generated yet`,
      );
    }
    return index;
  }

  private parseCharClass(): RegexNode {
    this.expect('[');
    const negated = this.peek() === '^';
    if (negated) this.pos += 1;

    const chars: string[] = [];
    let sawAtom = false;
    while (!this.atEnd() && this.peek() !== ']') {
      sawAtom = true;
      const start = this.readClassAtom();
      if (this.peek() === '-' && this.peekNext() !== ']' && this.peekNext() !== undefined) {
        this.pos += 1;
        const end = this.readClassAtom();
        if (start.single === undefined || end.single === undefined) {
          throw this.error('character class ranges must use single-character endpoints');
        }
        chars.push(...charsBetween(start.single, end.single));
      } else {
        chars.push(...start.chars);
      }
    }

    this.expect(']');
    if (!sawAtom) {
      throw this.error('empty character classes are not supported');
    }

    const uniqueChars = unique(chars);
    const finalChars = negated
      ? PRINTABLE_ASCII.filter((ch) => !uniqueChars.includes(ch))
      : uniqueChars;
    if (finalChars.length === 0) {
      throw this.error('character class has no available characters');
    }
    return charSet(finalChars);
  }

  private readClassAtom(): ClassAtom {
    const ch = this.peek();
    if (ch === undefined) throw this.error('unterminated character class');
    if (ch === '\\') return this.readClassEscape();
    this.pos += 1;
    return { chars: [ch], single: ch };
  }

  private readClassEscape(): ClassAtom {
    this.expect('\\');
    const ch = this.consumeEscapedChar();
    switch (ch) {
      case 'd':
        return { chars: DIGITS };
      case 'D':
        return { chars: inverse(DIGITS) };
      case 'w':
        return { chars: WORD };
      case 'W':
        return { chars: inverse(WORD) };
      case 's':
        return { chars: SPACES };
      case 'S':
        return { chars: inverse(SPACES) };
      case 'a':
        return { chars: this.readNamedAlphabet() };
      case 'n':
      case 'r':
        throw this.error('multiline escapes are not supported');
      case 't':
        return { chars: ['\t'], single: '\t' };
      case 'p':
      case 'P':
        throw this.error('Unicode property classes are not supported');
      case 'x':
      case 'u': {
        const char = hexEscape(
          ch,
          () => this.nextRaw(),
          (m) => this.error(m),
        );
        return { chars: [char], single: char };
      }
      default: {
        const char = escapedLiteral(ch, (m) => this.error(m));
        return { chars: [char], single: char };
      }
    }
  }

  private parseEscape(): RegexNode {
    this.expect('\\');
    const ch = this.consumeEscapedChar();
    if (isDigit(ch)) {
      const indexText = ch + this.readDigits();
      const index = parseSafeInteger(indexText, () =>
        this.error(`invalid backreference "\\${indexText}"`),
      );
      if (index <= 0 || index > this.closedCaptureCount) {
        throw this.error(
          `backreference "\\${indexText}" points to a group that is not generated yet`,
        );
      }
      return { kind: 'backref', index };
    }

    switch (ch) {
      case 'k':
        return this.parseNamedBackref();
      case 'd':
        return charSet(DIGITS);
      case 'D':
        return charSet(inverse(DIGITS));
      case 'w':
        return charSet(WORD);
      case 'W':
        return charSet(inverse(WORD));
      case 's':
        return charSet(SPACES);
      case 'S':
        return charSet(inverse(SPACES));
      case 'a':
        return charSet(this.readNamedAlphabet());
      case 'n':
      case 'r':
        throw this.error('multiline escapes are not supported');
      case 't':
        return { kind: 'literal', value: '\t' };
      case 'p':
      case 'P':
        throw this.error('Unicode property classes are not supported');
      case 'x':
      case 'u':
        return {
          kind: 'literal',
          value: hexEscape(
            ch,
            () => this.nextRaw(),
            (m) => this.error(m),
          ),
        };
      default:
        return { kind: 'literal', value: escapedLiteral(ch, (m) => this.error(m)) };
    }
  }

  /** `\k<area>` — the `\k` is already consumed. */
  private parseNamedBackref(): RegexNode {
    if (this.peek() !== '<') {
      throw this.error('a named backreference is written "\\k<area>"');
    }
    this.pos += 1;
    const start = this.pos;
    while (!this.atEnd() && this.peek() !== '>') this.pos += 1;
    const name = this.textFrom(start);
    this.expect('>');
    const index = this.closedNames.get(name);
    if (index === undefined) {
      throw this.error(
        `named backreference "\\k<${name}>" points to a group that is not generated yet`,
      );
    }
    return { kind: 'backref', index };
  }

  /** `\a{NAME}` — the `\a` is already consumed. */
  private readNamedAlphabet(): readonly string[] {
    // `\a` on its own is a letter with a backslash, and is refused as every other one is.
    if (this.peek() !== '{') escapedLiteral('a', (m) => this.error(m));
    this.expect('{');
    let name = '';
    while (!this.atEnd()) {
      const ch = this.peek();
      if (ch === undefined || ch === '}') break;
      name += ch;
      this.pos += 1;
    }
    this.expect('}');
    if (name.length === 0) {
      throw this.error('alphabet escape "\\a{...}" requires a non-empty name');
    }
    if (!/^[A-Za-z0-9._-]+$/.test(name)) {
      throw this.error(`invalid alphabet name "${name}"`);
    }
    const chars = resolveAlphabetChars(name);
    if (chars === undefined) {
      throw this.error(`unknown alphabet "${name}"`);
    }
    return chars;
  }

  /** One character of the pattern, consumed — undefined at the end. */
  private nextRaw(): string | undefined {
    const ch = this.peek();
    if (ch !== undefined) this.pos += 1;
    return ch;
  }

  private consumeEscapedChar(): string {
    const ch = this.peek();
    if (ch === undefined) throw this.error('dangling escape at end of pattern');
    this.pos += 1;
    return ch;
  }

  private readDigits(): string {
    let out = '';
    while (!this.atEnd()) {
      const ch = this.peek();
      if (ch === undefined || !isDigit(ch)) break;
      out += ch;
      this.pos += 1;
    }
    return out;
  }

  private expect(expected: string): void {
    const actual = this.peek();
    if (actual !== expected) {
      throw this.error(`expected "${expected}" but found "${actual ?? 'end of pattern'}"`);
    }
    this.pos += 1;
  }

  /** Does `text` (plain ASCII) stand at the current position? */
  private ahead(text: string): boolean {
    for (let i = 0; i < text.length; i++) {
      if (this.chars[this.pos + i] !== text[i]) return false;
    }
    return true;
  }

  private textFrom(start: number): string {
    return this.chars.slice(start, this.pos).join('');
  }

  private atEnd(): boolean {
    return this.pos >= this.chars.length;
  }

  private peek(): string | undefined {
    return this.chars[this.pos];
  }

  private peekNext(): string | undefined {
    return this.chars[this.pos + 1];
  }

  private error(message: string): RegexGeneratorError {
    return new RegexGeneratorError(`regex: ${message} at offset ${String(this.pos)}`);
  }
}

function generateNode(node: RegexNode, ctx: GenerateContext, prng: () => number): string {
  switch (node.kind) {
    case 'empty':
      return '';
    case 'literal':
      return node.value;
    case 'charSet':
      return randomPick(prng, node.chars);
    case 'sequence':
      return node.parts.map((part) => generateNode(part, ctx, prng)).join('');
    case 'alternation':
      return generateNode(randomPick(prng, node.choices), ctx, prng);
    case 'repeat': {
      const times = randomInt(prng, node.min, node.max + 1);
      let out = '';
      for (let i = 0; i < times; i++) out += generateNode(node.node, ctx, prng);
      return out;
    }
    case 'capture': {
      const value = generateNode(node.node, ctx, prng);
      ctx.captures[node.index] = value;
      return value;
    }
    case 'backref':
      return ctx.captures[node.index] ?? '';
    case 'conditional':
      // No draw of its own: the branch is already decided by the group.
      return ctx.captures[node.index] === undefined
        ? generateNode(node.no, ctx, prng)
        : generateNode(node.yes, ctx, prng);
  }
}

function computeMaxLength(node: RegexNode, captureMaxLengths: ReadonlyMap<number, number>): number {
  switch (node.kind) {
    case 'empty':
      return 0;
    case 'literal':
    case 'charSet':
      return 1;
    case 'sequence':
      return sumSafe(node.parts.map((part) => computeMaxLength(part, captureMaxLengths)));
    case 'alternation':
      return Math.max(...node.choices.map((choice) => computeMaxLength(choice, captureMaxLengths)));
    case 'repeat':
      return multiplySafe(computeMaxLength(node.node, captureMaxLengths), node.max);
    case 'capture':
      return node.maxLength;
    case 'backref':
      return captureMaxLengths.get(node.index) ?? 0;
    case 'conditional':
      return Math.max(
        computeMaxLength(node.yes, captureMaxLengths),
        computeMaxLength(node.no, captureMaxLengths),
      );
  }
}

function emptyNode(): EmptyNode {
  return { kind: 'empty' };
}

function charSet(chars: readonly string[]): CharSetNode {
  return { kind: 'charSet', chars: unique(chars) };
}

function unique(chars: readonly string[]): string[] {
  const seen = new Set<string>();
  const out: string[] = [];
  for (const ch of chars) {
    if (seen.has(ch)) continue;
    seen.add(ch);
    out.push(ch);
  }
  return out;
}

function inverse(chars: readonly string[]): string[] {
  const exclude = new Set(chars);
  return PRINTABLE_ASCII.filter((ch) => !exclude.has(ch));
}

function charsBetween(start: string, end: string): string[] {
  const a = start.codePointAt(0);
  const b = end.codePointAt(0);
  if (a === undefined || b === undefined || a > b) {
    throw new RegexGeneratorError(`regex: invalid character range "${start}-${end}"`);
  }
  const out: string[] = [];
  for (let code = a; code <= b; code++) out.push(String.fromCodePoint(code));
  return out;
}

function isDigit(ch: string): boolean {
  return ch >= '0' && ch <= '9';
}

function parseSafeInteger(text: string, onError: () => RegexGeneratorError): number {
  const value = Number(text);
  if (!Number.isSafeInteger(value) || value < 0) throw onError();
  return value;
}

function sumSafe(values: readonly number[]): number {
  let out = 0;
  for (const value of values) {
    out += value;
    if (!Number.isSafeInteger(out)) {
      throw new RegexGeneratorError('regex: maximum length is too large');
    }
  }
  return out;
}

function multiplySafe(a: number, b: number): number {
  const out = a * b;
  if (!Number.isSafeInteger(out)) {
    throw new RegexGeneratorError('regex: maximum length is too large');
  }
  return out;
}
