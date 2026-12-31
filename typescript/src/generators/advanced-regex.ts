/**
 * Advanced finite regex generator.
 *
 * This intentionally lives beside, not inside, the stable `regex`
 * generator. It starts from the same finite regex subset, then adds
 * TDC-only generation constructs. The first extension is exact
 * weighted choice for sequence materialization:
 *
 *   (?%{70:RU;20:US;10:DE})
 *
 * Branches are full advanced-regex patterns, so weighted choices can
 * be nested. Exact percentages only make semantic sense when the
 * caller materializes a known `count` in sequence context.
 */

import { categoryAt, decimalWeights, deckOf } from '../distribution/deck.js';
import { memoByText } from '../lib/memo.js';
import { randomInt, randomPick } from '../prng/random.js';
import { resolveAlphabetChars } from '../unicode/alphabets.js';

import type { Generator } from './generator.js';
import { escapedLiteral, hexEscape } from './regex-escape.js';
import { MAX_GROUP_NESTING, parseRegexMaxLength } from './regex.js';

const DIGITS = charsBetween('0', '9');
const LOWER = charsBetween('a', 'z');
const UPPER = charsBetween('A', 'Z');
const WORD = [...UPPER, ...LOWER, ...DIGITS, '_'];
const SPACES = [' ', '\t'];
const PRINTABLE_ASCII = charsBetween(' ', '~');
const WEIGHTED_BRANCH_STOP = new Set<string>([';', '}']);

export interface AdvancedRegexGenAttrs {
  readonly pattern: string;
  readonly regexMaxLength?: number | string | undefined;
}

export interface AdvancedRegexProgram {
  readonly maxLength: number;
  readonly captureCount: number;
  readonly weightedChoiceCount: number;
}

/** Exported for `advanced-regex-plan.ts` only — not part of the generator's API. */
export type AdvancedRegexNode =
  | EmptyNode
  | LiteralNode
  | CharSetNode
  | SequenceNode
  | AlternationNode
  | RepeatNode
  | CaptureNode
  | BackrefNode
  | WeightedChoiceNode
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
  readonly parts: readonly AdvancedRegexNode[];
}

interface AlternationNode {
  readonly kind: 'alternation';
  readonly choices: readonly AdvancedRegexNode[];
}

interface RepeatNode {
  readonly kind: 'repeat';
  readonly node: AdvancedRegexNode;
  readonly min: number;
  readonly max: number;
}

interface CaptureNode {
  readonly kind: 'capture';
  readonly index: number;
  readonly node: AdvancedRegexNode;
  readonly maxLength: number;
  /** The `(?<name>…)` spelling, kept only so an error can name the group back. */
  readonly name?: string | undefined;
}

interface BackrefNode {
  readonly kind: 'backref';
  readonly index: number;
}

export interface WeightedChoiceNode {
  readonly kind: 'weightedChoice';
  readonly choices: readonly WeightedBranch[];
}

interface WeightedBranch {
  readonly percent: number;
  readonly node: AdvancedRegexNode;
}

/**
 * `(?if{sex=male:MR;sex=female:MS})` — pick a branch from what an EARLIER named
 * group produced on this row.
 *
 * The one construct in this generator that reads rather than draws. Everything
 * else here decides a row from randomness alone, which is why a pattern could
 * describe an address or an identifier but never a title that agrees with a sex
 * chosen two characters earlier — the classic reason to abandon `advanced_regex`
 * and rebuild the column as a `<switch>`.
 */
interface ConditionalNode {
  readonly kind: 'conditional';
  readonly branches: readonly ConditionalBranch[];
}

interface ConditionalBranch {
  /**
   * Which capture to read and what it must equal; `undefined` is the `*` branch,
   * which always matches.
   *
   * Branches are tried in the order written and the first match wins, so a `*`
   * is an "otherwise" wherever it stands — and a row matching NO branch produces
   * nothing at all, which is what `*` exists to prevent.
   */
  readonly test: { readonly capture: number; readonly value: string } | undefined;
  readonly node: AdvancedRegexNode;
}

interface ParsedAdvancedRegexProgram extends AdvancedRegexProgram {
  readonly root: AdvancedRegexNode;
  readonly captureMaxLengths: ReadonlyMap<number, number>;
}

interface ClassAtom {
  readonly chars: readonly string[];
  readonly single?: string | undefined;
}

export interface GenerateRow {
  out: string;
  captures: string[];
  /**
   * Every weighted branch this row was dealt, in the order it met them — kept only when a unique
   * column asks, so it can redraw the row along the SAME branches and leave every exact share as
   * it was dealt. Absent otherwise, and then nothing is recorded.
   */
  dealt?: Dealt[];
}

/** One weighted decision a row was dealt: which choice, and which of its branches. */
export interface Dealt {
  readonly node: WeightedChoiceNode;
  readonly branch: number;
}

/**
 * Deals the branch of a weighted choice to the next row that reaches it. A column built row by
 * row hands one in, keeping a deck per choice; without one, each bucket of rows is dealt from a
 * deck of its own (see `generateWeightedChoice`).
 */
export type Dealer = (node: WeightedChoiceNode) => number;

export class AdvancedRegexGeneratorError extends Error {
  public override readonly name = 'AdvancedRegexGeneratorError';
}

export function parseAdvancedRegexProgram(
  pattern: string,
  attrs: Pick<AdvancedRegexGenAttrs, 'regexMaxLength'> = {},
): AdvancedRegexProgram {
  return parseAdvancedRegex(pattern, parseRegexMaxLength(attrs.regexMaxLength));
}

/**
 * Does this pattern contain a weighted choice `(?%{…})`? Used by the engine
 * router and the streaming builder to decide routing: a weighted choice is
 * dealt to the rows that REACH it, in row order, and which rows those are is
 * only known by walking every row before — so it can't be produced lazily one
 * row at a time and runs on the in-memory engine. Parses only the tree — no `regex_max_length` gate —
 * and reports a malformed pattern as `false`, letting the real parse error
 * surface when the generator actually runs.
 */
export function advancedRegexHasWeightedChoice(pattern: string): boolean {
  try {
    const parser = new AdvancedRegexParser(pattern);
    parser.parse();
    return parser.weightedChoiceCount > 0;
  } catch {
    return false;
  }
}

/** Does the pattern draw anything beside its weighted choices? */
export function advancedRegexDrawsFreely(pattern: string): boolean {
  try {
    return drawsFreely(parseAdvancedRegex(pattern, Number.MAX_SAFE_INTEGER).root);
  } catch {
    return false;
  }
}

function drawsFreely(node: AdvancedRegexNode): boolean {
  switch (node.kind) {
    case 'charSet':
      return new Set(node.chars).size > 1;
    case 'alternation':
      return node.choices.length > 1 || node.choices.some(drawsFreely);
    case 'repeat':
      return node.max > node.min || (node.max > 0 && drawsFreely(node.node));
    case 'sequence':
      return node.parts.some(drawsFreely);
    case 'capture':
      return drawsFreely(node.node);
    case 'weightedChoice':
      return node.choices.some((choice) => drawsFreely(choice.node));
    case 'conditional':
      return node.branches.some((branch) => drawsFreely(branch.node));
    default:
      return false;
  }
}

/** Can the pattern make an empty text? See `regexCanBeEmpty`. */
export function advancedRegexCanBeEmpty(pattern: string): boolean {
  return canBeEmpty(parseAdvancedRegex(pattern, Number.MAX_SAFE_INTEGER).root);
}

function canBeEmpty(node: AdvancedRegexNode): boolean {
  switch (node.kind) {
    case 'literal':
      return node.value === '';
    case 'charSet':
      return false;
    case 'empty':
    case 'backref':
      return true;
    case 'sequence':
      return node.parts.every(canBeEmpty);
    case 'alternation':
      return node.choices.some(canBeEmpty);
    case 'capture':
      return canBeEmpty(node.node);
    case 'weightedChoice':
      return node.choices.some((choice) => choice.percent > 0 && canBeEmpty(choice.node));
    case 'conditional':
      // A row no branch answers for gets nothing, which is what a `*` branch prevents.
      return (
        node.branches.every((branch) => branch.test !== undefined) ||
        node.branches.some((branch) => canBeEmpty(branch.node))
      );
    case 'repeat':
      return node.min === 0 || canBeEmpty(node.node);
  }
}

export function advancedRegexGenerator(attrs: AdvancedRegexGenAttrs): Generator {
  const program = parseAdvancedRegex(attrs.pattern, parseRegexMaxLength(attrs.regexMaxLength));
  return (count, prng) => generateRows(program.root, count, prng);
}

// Keyed the way regex.ts keys its own parse: limit, colon, pattern.
const parseAdvancedRegexOnce = memoByText((key) => {
  const colon = key.indexOf(':');
  return parseAdvancedRegexText(key.slice(colon + 1), Number(key.slice(0, colon)));
});

export function parseAdvancedRegex(
  pattern: string,
  regexMaxLength: number,
): ParsedAdvancedRegexProgram {
  return parseAdvancedRegexOnce(`${String(regexMaxLength)}:${pattern}`);
}

function parseAdvancedRegexText(
  pattern: string,
  regexMaxLength: number,
): ParsedAdvancedRegexProgram {
  const parser = new AdvancedRegexParser(pattern);
  const root = parser.parse();
  const maxLength = computeMaxLength(root, parser.captureMaxLengths);
  if (maxLength > regexMaxLength) {
    throw new AdvancedRegexGeneratorError(
      `advanced_regex can produce ${String(
        maxLength,
      )} characters, which exceeds regex_max_length=${String(regexMaxLength)}`,
    );
  }
  return {
    root,
    maxLength,
    captureCount: parser.captureCount,
    weightedChoiceCount: parser.weightedChoiceCount,
    captureMaxLengths: parser.captureMaxLengths,
  };
}

class AdvancedRegexParser {
  private pos = 0;
  private openGroups = 0;
  private closedCaptureCount = 0;
  private readonly mutableCaptureMaxLengths = new Map<number, number>();
  /**
   * `(?<name>…)` → its capture index, filled as each named group CLOSES.
   *
   * Closing rather than opening, so `(?<a>(?if{a=x:y}))` cannot read the group it
   * is inside: at that point the group has produced nothing, and the condition
   * would compare against the empty string on every row.
   */
  private readonly groupNames = new Map<string, number>();
  /**
   * Every name written down, closed or not. The map above only learns a name when
   * its group closes, so checking THAT for a repeat misses the nested spelling —
   * `(?<a>(?<a>x))` — where the inner group closes first and the outer then
   * overwrites it. Which of the two `(?if{a=…})` reads would be decided by parse
   * order, so both spellings are refused here instead.
   */
  private readonly declaredNames = new Set<string>();
  public captureCount = 0;
  public weightedChoiceCount = 0;

  /** The pattern by character, not by UTF-16 unit: 😀 is one of them, to a class and a quantifier. */
  private readonly chars: readonly string[];

  public constructor(pattern: string) {
    this.chars = Array.from(pattern);
  }

  public get captureMaxLengths(): ReadonlyMap<number, number> {
    return this.mutableCaptureMaxLengths;
  }

  public parse(): AdvancedRegexNode {
    const node = this.parseAlternation(new Set<string>());
    if (!this.atEnd()) {
      throw this.error(`unexpected "${String(this.peek())}"`);
    }
    return node;
  }

  private parseAlternation(stopChars: ReadonlySet<string>): AdvancedRegexNode {
    const choices: AdvancedRegexNode[] = [this.parseSequence(stopChars)];
    while (this.peek() === '|') {
      this.pos += 1;
      choices.push(this.parseSequence(stopChars));
    }
    return choices.length === 1 ? (choices[0] ?? emptyNode()) : { kind: 'alternation', choices };
  }

  private parseSequence(stopChars: ReadonlySet<string>): AdvancedRegexNode {
    const parts: AdvancedRegexNode[] = [];
    while (!this.atEnd()) {
      const ch = this.peek();
      if (ch === undefined || ch === ')' || ch === '|' || stopChars.has(ch)) break;
      parts.push(this.parseRepeatedAtom());
    }
    if (parts.length === 0) return emptyNode();
    return parts.length === 1 ? (parts[0] ?? emptyNode()) : { kind: 'sequence', parts };
  }

  private parseRepeatedAtom(): AdvancedRegexNode {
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

  private finishRepeat(node: AdvancedRegexNode, min: number, max: number): AdvancedRegexNode {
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

  private parseBoundedRepeat(node: AdvancedRegexNode): AdvancedRegexNode {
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

  private parseAtom(): AdvancedRegexNode {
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

  private parseGroup(): AdvancedRegexNode {
    this.expect('(');
    if (this.peek() === '?' && this.ahead('?%{')) {
      this.pos += 3;
      const node = this.parseWeightedChoice();
      this.expect(')');
      return node;
    }
    if (this.peek() === '?' && this.ahead('?if{')) {
      this.pos += 4;
      const node = this.parseConditional();
      this.expect(')');
      return node;
    }

    let capturing = true;
    let name: string | undefined;
    if (this.peek() === '?') {
      if (this.ahead('?:')) {
        this.pos += 2;
        capturing = false;
      } else if (
        this.ahead('?<') &&
        // `(?<=…)` and `(?<!…)` are LOOKBEHIND, not a group called "=" or "!".
        this.peekAt(2) !== '=' &&
        this.peekAt(2) !== '!'
      ) {
        this.pos += 2;
        name = this.parseGroupName();
      } else {
        throw this.error(
          'this group is not supported — advanced_regex has (?:…), (?<name>…), (?%{…}) ' +
            'and (?if{…}). Lookaround and numbered conditionals decide what a pattern ' +
            'MATCHES, and nothing here is matching anything',
        );
      }
    }

    const index = capturing ? this.captureCount + 1 : undefined;
    if (index !== undefined) this.captureCount = index;

    const node = this.parseAlternation(new Set<string>());
    this.expect(')');

    if (index === undefined) return node;

    this.closedCaptureCount = Math.max(this.closedCaptureCount, index);
    const groupMax = computeMaxLength(node, this.mutableCaptureMaxLengths);
    this.mutableCaptureMaxLengths.set(index, groupMax);
    if (name !== undefined) this.groupNames.set(name, index);
    return { kind: 'capture', index, node, maxLength: groupMax, name };
  }

  /** The `name` of `(?<name>…)`, up to the closing `>`. */
  private parseGroupName(): string {
    const start = this.pos;
    while (!this.atEnd() && this.peek() !== '>') this.pos += 1;
    const name = this.textFrom(start);
    this.expect('>');
    if (name.length === 0) throw this.error('a named group needs a name: (?<sex>…)');
    if (!/^[A-Za-z_][A-Za-z0-9_]*$/.test(name)) {
      throw this.error(
        `group name "${name}" must start with a letter or "_" and hold only letters, digits and "_"`,
      );
    }
    // Two groups under one name would make `(?if{name=…})` a coin toss between
    // them, decided by whichever the parser happened to record last.
    if (this.declaredNames.has(name)) throw this.error(`group name "${name}" is already used`);
    this.declaredNames.add(name);
    return name;
  }

  /**
   * `?if{sex=male:MR;sex=female:MS}` — the `(?if{` is already consumed.
   *
   * Each branch is a full pattern, so weighted choices and further conditionals
   * nest inside them exactly as they do inside a weighted branch.
   */
  private parseConditional(): AdvancedRegexNode {
    const branches: ConditionalBranch[] = [];
    while (!this.atEnd()) {
      this.skipControlWhitespace();
      if (this.peek() === '}') throw this.error('conditional must contain at least one branch');
      const test = this.parseConditionalTest();
      const node = this.parseAlternation(WEIGHTED_BRANCH_STOP);
      branches.push({ test, node });

      const ch = this.peek();
      if (ch === ';') {
        this.pos += 1;
        continue;
      }
      if (ch === '}') {
        this.pos += 1;
        return { kind: 'conditional', branches };
      }
      throw this.error('expected ";" or "}" in conditional');
    }
    throw this.error('unterminated conditional');
  }

  /** `name=value` before a branch's `:`, or `*` for the branch that always matches. */
  private parseConditionalTest(): ConditionalBranch['test'] {
    const start = this.pos;
    while (!this.atEnd() && this.peek() !== ':' && this.peek() !== '}') this.pos += 1;
    const raw = this.textFrom(start);
    this.expect(':');
    if (raw === '*') return undefined;

    const split = raw.indexOf('=');
    if (split < 0) {
      throw this.error(
        `conditional branch "${raw}" must read a group: name=value, or "*" for every other row`,
      );
    }
    const name = raw.slice(0, split).trim();
    const capture = this.groupNames.get(name);
    if (capture === undefined) {
      // Declared LATER is the same as not declared at all here: the pattern is
      // generated left to right, so a group further along has produced nothing
      // to compare against and the branch could never be taken.
      throw this.error(
        `conditional reads "${name}", which no (?<${name}>…) group before it declares`,
      );
    }
    return { capture, value: raw.slice(split + 1) };
  }

  private parseWeightedChoice(): AdvancedRegexNode {
    const choices: WeightedBranch[] = [];
    while (!this.atEnd()) {
      this.skipControlWhitespace();
      if (this.peek() === '}') {
        throw this.error('weighted choice must contain at least one branch');
      }
      const percent = this.parseWeight();
      this.skipControlWhitespace();
      this.expect(':');
      const node = this.parseAlternation(WEIGHTED_BRANCH_STOP);
      choices.push({ percent, node });

      const ch = this.peek();
      if (ch === ';') {
        this.pos += 1;
        continue;
      }
      if (ch === '}') {
        this.pos += 1;
        this.validateWeightedPercents(choices);
        this.weightedChoiceCount += 1;
        return { kind: 'weightedChoice', choices };
      }
      throw this.error('expected ";" or "}" in weighted choice');
    }
    throw this.error('unterminated weighted choice');
  }

  private parseWeight(): number {
    const start = this.pos;
    while (!this.atEnd()) {
      const ch = this.peek();
      if (ch === undefined || (!isDigit(ch) && ch !== '.')) break;
      this.pos += 1;
    }
    const raw = this.textFrom(start);
    const value = Number(raw);
    if (raw.length === 0 || !Number.isFinite(value) || value < 0) {
      throw this.error(`invalid weighted choice percent "${raw}"`);
    }
    return value;
  }

  private validateWeightedPercents(choices: readonly WeightedBranch[]): void {
    const sum = choices.reduce((acc, choice) => acc + choice.percent, 0);
    if (Math.abs(sum - 100) > 0.0001) {
      throw this.error(`weighted choice percentages sum to ${String(sum)}, expected 100`);
    }
  }

  private parseCharClass(): AdvancedRegexNode {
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
      ? PRINTABLE_ASCII.filter((char) => !uniqueChars.includes(char))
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

  private parseEscape(): AdvancedRegexNode {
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

  /**
   * `\k<area>` — the `\k` is already consumed.
   *
   * Missing until now, and missing SILENTLY: `\k` fell to the `default` arm below, which
   * returns the letter as a literal, so `(?<a>[A-Z]{2})-\k<a>` produced `RI-k<a>` while the
   * plain `regex` generator produced `RI-RI` from the same pattern and seed. A value that
   * looks plausible, passes every format check and reaches the file is the worst way for a
   * generator to be wrong, and this was the only construct here that failed that way — a
   * numbered `\1` already worked, and every other unsupported construct is refused by name.
   *
   * The `default` arm is not at fault and is left alone: "an unknown escape is the character
   * itself" is a deliberate rule shared with `regex` (`\q` is `q` in both). `\k` simply
   * inherited it instead of reaching a branch of its own.
   *
   * `groupNames` is keyed on the group CLOSING, so it already carries the rule this needs:
   * a name further along the pattern has produced nothing to repeat.
   */
  private parseNamedBackref(): AdvancedRegexNode {
    if (this.peek() !== '<') {
      throw this.error('a named backreference is written "\\k<area>"');
    }
    this.pos += 1;
    const start = this.pos;
    while (!this.atEnd() && this.peek() !== '>') this.pos += 1;
    const name = this.textFrom(start);
    this.expect('>');
    const index = this.groupNames.get(name);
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

  private skipControlWhitespace(): void {
    while (this.peek() === ' ' || this.peek() === '\t') this.pos += 1;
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

  private peekAt(offset: number): string | undefined {
    return this.chars[this.pos + offset];
  }

  private error(message: string): AdvancedRegexGeneratorError {
    return new AdvancedRegexGeneratorError(
      `advanced_regex: ${message} at offset ${String(this.pos)}`,
    );
  }
}

function generateRows(root: AdvancedRegexNode, count: number, prng: () => number): string[] {
  const rows: GenerateRow[] = Array.from({ length: count }, () => ({ out: '', captures: [] }));
  generateInto(root, rows, prng);
  return rows.map((row) => row.out);
}

export function generateInto(
  node: AdvancedRegexNode,
  rows: readonly GenerateRow[],
  prng: () => number,
  deal?: Dealer,
): void {
  if (rows.length === 0) return;

  switch (node.kind) {
    case 'empty':
      return;
    case 'literal':
      for (const row of rows) row.out += node.value;
      return;
    case 'charSet':
      for (const row of rows) row.out += randomPick(prng, node.chars);
      return;
    case 'sequence':
      for (const part of node.parts) generateInto(part, rows, prng, deal);
      return;
    case 'alternation':
      generateAlternation(node, rows, prng, deal);
      return;
    case 'repeat':
      generateRepeat(node, rows, prng, deal);
      return;
    case 'capture':
      generateCapture(node, rows, prng, deal);
      return;
    case 'backref':
      for (const row of rows) row.out += row.captures[node.index] ?? '';
      return;
    case 'weightedChoice':
      generateWeightedChoice(node, rows, prng, deal);
      return;
    case 'conditional':
      generateConditional(node, rows, prng, deal);
  }
}

function generateAlternation(
  node: AlternationNode,
  rows: readonly GenerateRow[],
  prng: () => number,
  deal: Dealer | undefined,
): void {
  const buckets = node.choices.map((): GenerateRow[] => []);
  for (const row of rows) {
    const index = randomInt(prng, 0, node.choices.length);
    const bucket = buckets[index];
    if (bucket) bucket.push(row);
  }
  for (let i = 0; i < node.choices.length; i++) {
    const choice = node.choices[i];
    const bucket = buckets[i];
    if (choice && bucket && bucket.length > 0) generateInto(choice, bucket, prng, deal);
  }
}

function generateRepeat(
  node: RepeatNode,
  rows: readonly GenerateRow[],
  prng: () => number,
  deal: Dealer | undefined,
): void {
  const counts = rows.map(() => randomInt(prng, node.min, node.max + 1));
  for (let step = 0; step < node.max; step++) {
    const active: GenerateRow[] = [];
    for (let i = 0; i < rows.length; i++) {
      const row = rows[i];
      const count = counts[i];
      if (row && count !== undefined && count > step) active.push(row);
    }
    generateInto(node.node, active, prng, deal);
  }
}

function generateCapture(
  node: CaptureNode,
  rows: readonly GenerateRow[],
  prng: () => number,
  deal: Dealer | undefined,
): void {
  const starts = rows.map((row) => row.out.length);
  generateInto(node.node, rows, prng, deal);
  for (let i = 0; i < rows.length; i++) {
    const row = rows[i];
    const start = starts[i];
    if (row !== undefined && start !== undefined) {
      row.captures[node.index] = row.out.slice(start);
    }
  }
}

/**
 * Deal each row a branch, then build the branches in the order they were written.
 *
 * Shares are a deck's (see `deck.ts`): exact in every full window of rows that reach the choice,
 * and the same for a row whatever comes after it. Handed a dealer, the column is being built row
 * by row and the dealer keeps the deck; without one, this bucket is dealt from a deck keyed by a
 * draw, card `i` to the `i`-th row in it.
 */
function generateWeightedChoice(
  node: WeightedChoiceNode,
  rows: readonly GenerateRow[],
  prng: () => number,
  deal: Dealer | undefined,
): void {
  const deck = deal ? undefined : deckOf(weightedChoiceWeights(node), Math.floor(prng() * 2 ** 32));
  const buckets = node.choices.map((): GenerateRow[] => []);
  for (let i = 0; i < rows.length; i++) {
    const row = rows[i];
    if (row === undefined) continue;
    const index = deck ? categoryAt(deck, i) : (deal?.(node) ?? 0);
    buckets[index]?.push(row);
    row.dealt?.push({ node, branch: index });
  }
  for (let i = 0; i < node.choices.length; i++) {
    const choice = node.choices[i];
    const bucket = buckets[i];
    if (choice && bucket && bucket.length > 0) generateInto(choice.node, bucket, prng, deal);
  }
}

const choiceWeights = new WeakMap<WeightedChoiceNode, readonly number[]>();

/**
 * A weighted choice's shares as a deck's integer weights — one array per node, so the deck's
 * shape is worked out once however many buckets or rows deal from it.
 */
export function weightedChoiceWeights(node: WeightedChoiceNode): readonly number[] {
  let weights = choiceWeights.get(node);
  if (!weights) {
    weights = decimalWeights(node.choices.map((choice) => choice.percent));
    choiceWeights.set(node, weights);
  }
  return weights;
}

/**
 * Send each row to the FIRST branch whose test it passes, then build the branches
 * in the order they were written.
 *
 * Rows that pass no branch are left untouched — nothing is appended — which is
 * the only honest answer when the pattern says nothing about the value the row
 * actually holds. Writing a `*` branch is how a config says what to do instead.
 *
 * The order matters and is the alternation's: branch by branch, not row by row,
 * so the draws a branch makes depend on how many rows CHOSE it rather than on
 * where those rows sit in the column.
 */
function generateConditional(
  node: ConditionalNode,
  rows: readonly GenerateRow[],
  prng: () => number,
  deal: Dealer | undefined,
): void {
  const buckets = node.branches.map((): GenerateRow[] => []);
  for (const row of rows) {
    for (let i = 0; i < node.branches.length; i++) {
      const test = node.branches[i]?.test;
      if (test === undefined || (row.captures[test.capture] ?? '') === test.value) {
        buckets[i]?.push(row);
        break;
      }
    }
  }
  for (let i = 0; i < node.branches.length; i++) {
    const branch = node.branches[i];
    const bucket = buckets[i];
    if (branch && bucket && bucket.length > 0) generateInto(branch.node, bucket, prng, deal);
  }
}

function computeMaxLength(
  node: AdvancedRegexNode,
  captureMaxLengths: ReadonlyMap<number, number>,
): number {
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
    case 'weightedChoice':
      return Math.max(
        ...node.choices.map((choice) => computeMaxLength(choice.node, captureMaxLengths)),
      );
    case 'conditional':
      // The longest branch: a row takes exactly one of them, so the widest the
      // conditional can be is the widest branch — never their sum.
      return Math.max(
        ...node.branches.map((branch) => computeMaxLength(branch.node, captureMaxLengths)),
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
  for (const char of chars) {
    if (seen.has(char)) continue;
    seen.add(char);
    out.push(char);
  }
  return out;
}

function inverse(chars: readonly string[]): string[] {
  const exclude = new Set(chars);
  return PRINTABLE_ASCII.filter((char) => !exclude.has(char));
}

function charsBetween(start: string, end: string): string[] {
  const a = start.codePointAt(0);
  const b = end.codePointAt(0);
  if (a === undefined || b === undefined || a > b) {
    throw new AdvancedRegexGeneratorError(
      `advanced_regex: invalid character range "${start}-${end}"`,
    );
  }
  const out: string[] = [];
  for (let code = a; code <= b; code++) out.push(String.fromCodePoint(code));
  return out;
}

function isDigit(ch: string): boolean {
  return ch >= '0' && ch <= '9';
}

function parseSafeInteger(text: string, onError: () => AdvancedRegexGeneratorError): number {
  const value = Number(text);
  if (!Number.isSafeInteger(value) || value < 0) throw onError();
  return value;
}

function sumSafe(values: readonly number[]): number {
  let out = 0;
  for (const value of values) {
    out += value;
    if (!Number.isSafeInteger(out)) {
      throw new AdvancedRegexGeneratorError('advanced_regex: maximum length is too large');
    }
  }
  return out;
}

function multiplySafe(a: number, b: number): number {
  const out = a * b;
  if (!Number.isSafeInteger(out)) {
    throw new AdvancedRegexGeneratorError('advanced_regex: maximum length is too large');
  }
  return out;
}
