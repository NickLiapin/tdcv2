/**
 * Evaluate `if`-attribute expressions against the sequence registry.
 *
 * Supports the operators listed in docs/vision/03-dsl.md:
 *   comparison: == != < > <= >=
 *   logical:    && || !
 *   arithmetic: + - * /
 *
 * Identifiers resolve to the current-iteration value of the named
 * sequence (string) or to the special `_count` (1-based iteration
 * number). Numeric literals and quoted string literals are supported.
 * Unquoted bare identifiers that happen to look like plain English
 * words (e.g. `Male`, `Female`) also work and compare equal to the
 * string of the same name — this mirrors the prototype's "if gender ==
 * Male" style where "Male" is just a word, not a quoted string.
 *
 * Implementation: `jsep` handles parsing; evaluation is a small
 * recursive walk over the AST. Expression compilation is cached per
 * source string since the same `if` attribute is evaluated per
 * iteration of the main loop.
 */

import type jsep from 'jsep';

import { isInt64 } from '../lib/int64.js';
import * as TdcMath from '../math/tdc-math.js';
import { hashUnit, noiseUnit } from '../prng/seekable.js';
import { splitCell } from '../sequence/repeat.js';
import { sequenceValueAt } from '../sequence/types.js';
import { chainOf, isBinary, isTernary, pathOf } from './chain.js';
import { compareMoments, momentOf } from './moment.js';
import { parseExpression } from './parse.js';
import type { SequenceRegistry } from '../sequence/types.js';

type JsepNode = jsep.Expression;

const COMPILE_CACHE = new Map<string, JsepNode>();

function compile(expr: string): JsepNode {
  let cached = COMPILE_CACHE.get(expr);
  if (!cached) {
    cached = parseExpression(expr);
    COMPILE_CACHE.set(expr, cached);
  }
  return cached;
}

/**
 * Evaluate `expr` against the given registry at `iteration` (0-based).
 * Returns a boolean. Coercion to truthy/falsy uses `toBoolean` (below),
 * which differs from raw JS `Boolean(...)` in one place: the literal
 * string `"false"` is treated as falsy. This makes the built-in
 * `_first` / `_last` / boolean-looking user values interoperate with
 * `if` expressions intuitively:
 *
 *   `<data if="_last">...</data>`     — truthy only on the last row
 *   `<data if="!_last">,</data>`      — truthy on every row except last
 *   `${{_last}}`                      — interpolates as "true" / "false"
 */
export function evaluateIf(expr: string, registry: SequenceRegistry, iteration: number): boolean {
  const scope = (name: string): string | undefined => {
    const seq = registry[name];
    return seq ? (sequenceValueAt(seq, iteration) ?? '') : undefined;
  };
  return evaluateInScope(
    expr,
    Object.assign(scope, { list: (name: string) => registry[name]?.items?.(iteration) }),
  );
}

/**
 * How a name in an expression is given a value.
 *
 * `undefined` means "no such name here" — the evaluator then falls back to
 * treating the identifier as a bare word, which is what makes `if="x == Male"`
 * read the way it does.
 *
 * The indirection exists because `filter=` on a `<gen type="pool">` evaluates
 * the same expression language against TWO scopes at once: a candidate member's
 * fields and the current row's columns. Rather than inventing a second
 * evaluator that would drift from this one, the caller decides what a name
 * means and the operators, the precedence and the truthiness stay shared.
 */
export type ExprScope = ((name: string) => string | undefined) & {
  /**
   * A column's elements, when it is a list — a `repeat=` column, a per-row pool's field. The
   * list functions read these instead of the joined text; nothing else does.
   */
  readonly list?: (name: string) => readonly string[] | undefined;
  /**
   * Told when a statistic was asked of a list with nothing in it. `max()` of no members has no
   * answer, which is a blank rather than a mistake: a formula leaves the cell empty, as it does
   * for a blank operand. A condition needs no telling — it compares with NaN and says no.
   */
  readonly emptyList?: () => void;
  /**
   * The same names, read without a note of what was found in them. `is_empty(N)` asks about the
   * cell: a blank there is its answer, and must not blank the formula it stands in.
   */
  readonly peek?: (name: string) => string | undefined;
};

/**
 * The functions that take a list. Handed a list column by name, they get its elements: the
 * joined text would be one string to `sum` and one element to `count`.
 */
export const LIST_TAKING: ReadonlySet<string> = new Set([
  'sum',
  'mean',
  'median',
  'stddev',
  'count',
  'at',
  'join',
  'min',
  'max',
]);

/**
 * The statistics an empty list has no answer to. `sum` and `count` are not here: nothing adds up
 * to zero, and there are zero of them.
 */
export const NEEDS_AN_ELEMENT: ReadonlySet<string> = new Set([
  'max',
  'min',
  'mean',
  'median',
  'stddev',
]);

/** The elements behind `node` when it names a list column; `undefined` for anything else. */
function namedList(node: jsep.Expression, scope: ExprScope): unknown[] | undefined {
  if (!scope.list) return undefined;
  if (node.type === 'Identifier') {
    const items = scope.list((node as jsep.Identifier).name);
    return items ? [...items] : undefined;
  }
  if (node.type === 'MemberExpression') {
    const items = scope.list(memberExpressionToName(node as jsep.MemberExpression));
    return items ? [...items] : undefined;
  }
  return undefined;
}

/**
 * The value of a column on the PREVIOUS row, for `prev()`.
 *
 * Separate from `ExprScope` rather than folded into it, because the two answer
 * different questions about the same name and an expression asks both: `RR`
 * means this row, `prev(RR, …)` means the one before. Absent — which is every
 * caller but a sequential run — `prev()` is refused rather than quietly
 * answering with the current row.
 */
export type PrevScope = (name: string) => string | undefined;

/** The run's sentences about `prev()`, shared with `check` (TDC331) so the two say one thing. */
export const PREV_NEEDS_ORDER =
  'prev() needs rows computed in order — add mode="sequential" to <env>. Without it the engine ' +
  'may compute any row without the one before it.';
export const PREV_NOT_IN_CONDITION =
  'prev() cannot be read from a condition — an if=, filter= or assert is answered per row and the ' +
  'engine may take the rows in any order. Compute the lookback in a <gen type="formula"> and test ' +
  'that column instead.';
export const PREV_NOT_IN_PARAMETER =
  'prev() cannot be read from a distribution parameter — a draw is made per row and the engine may ' +
  'take the rows in any order. Compute the lookback in a <gen type="formula"> and name that column ' +
  'here.';

/**
 * `prev()` reached from a condition — `if=`, `filter=`, `assert that=`.
 *
 * A `PrevScope` rather than a missing one, because "absent" already means
 * something else here: the run is not sequential, so add `mode="sequential"`.
 * A condition refuses `prev()` even WITH that mode, and telling a reader to add
 * an attribute their config already carries is worse than not answering.
 */
const PREV_IN_CONDITION: PrevScope = () => {
  throw new Error(PREV_NOT_IN_CONDITION);
};

/** Evaluate `expr` with names resolved by `scope`, as a boolean. */
export function evaluateInScope(expr: string, scope: ExprScope): boolean {
  return toBoolean(walk(compile(expr), scope, PREV_IN_CONDITION));
}

/**
 * Evaluate `expr` with names resolved by `scope`, and hand back the VALUE.
 *
 * The same walk `evaluateInScope` runs — this one simply does not throw the
 * answer away. Everything the expression language already decided stays
 * decided: a whole number arrives as a `bigint` and is still exact past 2⁵³,
 * anything inexact arrives as a `number`, and a name that is no column arrives
 * as its own text.
 *
 * `<gen type="formula">` is the only caller today. It exists as a separate
 * entry point rather than a flag on the boolean one so that neither reading
 * can quietly acquire the other's coercion.
 */
export function evaluateValueInScope(expr: string, scope: ExprScope, prev?: PrevScope): unknown {
  return walk(compile(expr), scope, prev);
}

/**
 * What counts as TRUE — for a bare `if="X"`, and for `!`, `&&` and `||`.
 *
 * Two texts are false and every other text is true:
 *
 *     ""       false    the column produced nothing
 *     "false"  false    a flag column saying no
 *     "0"      TRUE     zero is a value, not an absence
 *
 * That is Lua's and Ruby's rule — only "nothing" and "no" are false — carried
 * into a language whose single carrier is text. TDC's two falsy texts ARE those
 * two things: an empty column is the absent value (`missing=`, an `if=` that
 * did not fire, a branch of `parent=` that is not this row's), and `"false"` is
 * the boolean written the only way a column can write it. `_last`, `_first` and
 * every `anomaly_flag` column hold literally `"true"` or `"false"`, so without
 * this `if="!_last"` would be true on every row including the last.
 *
 * `"0"` being true is the half people trip on, and it is deliberate: a column
 * of counts holding zero has a value, and `if="Count"` asks whether the column
 * produced one. Ask about the number with the operator that means the number:
 * `if="Count != 0"`.
 */
function toBoolean(v: unknown): boolean {
  if (v === null || v === undefined) return false;
  if (typeof v === 'string') return v !== '' && v !== 'false';
  return Boolean(v);
}

/* ── Whole numbers that stay whole ────────────────────────────────────────────
 *
 * A double holds every integer up to 2⁵³ and then starts skipping. Past that
 * point two DIFFERENT whole numbers become the same double, and an expression
 * built on doubles alone answers accordingly:
 *
 *     9007199254740993 == 9007199254740992   →  true
 *     9007199254740993 -  9007199254740992   →  0
 *
 * Both are wrong, and wrong silently — which is the worst way for a data
 * generator to be wrong, since the run finishes and the file looks fine. So an
 * operand that IS a whole number is carried as one, and only becomes a double
 * when something asks it to.
 *
 * The domain is signed 64-bit, matching the compute layer exactly. It is not
 * unbounded on purpose: five implementations have to agree, and i64 is the
 * widest integer all five hold natively. Past it the answer is a refusal with
 * the same words compute uses, not a quiet slide into floating point.
 */

/** Digits, optionally signed, and nothing else — no point, no exponent. */
const WHOLE_NUMBER = /^[+-]?\d+$/;

/** A literal's own text as an exact whole number, or null if it is not one. */
function exactIntegerLiteral(raw: string | undefined): bigint | null {
  if (raw === undefined || !WHOLE_NUMBER.test(raw)) return null;
  const v = BigInt(raw);
  return isInt64(v) ? v : null;
}

/**
 * A value seen as an exact whole number, or null if it is not one.
 *
 * A double is admitted only while it is still exact — `Number.isSafeInteger`
 * is precisely the test for "this double still knows which integer it is".
 * Beyond that it has already lost the answer, and calling it exact would be
 * the same lie in a different place.
 */
function asExactInteger(v: unknown): bigint | null {
  if (typeof v === 'bigint') return v;
  if (typeof v === 'number') return Number.isSafeInteger(v) ? BigInt(v) : null;
  if (typeof v === 'string' && WHOLE_NUMBER.test(v)) {
    const parsed = BigInt(v);
    return isInt64(parsed) ? parsed : null;
  }
  return null;
}

/** The result of whole-number arithmetic, refused rather than rounded if it leaves the domain. */
function checkedInteger(v: bigint): bigint {
  if (!isInt64(v)) {
    throw new Error(`integer overflow: ${v.toString()} is outside the signed 64-bit range`);
  }
  return v;
}

function walk(node: JsepNode, scope: ExprScope, prev?: PrevScope): unknown {
  switch (node.type) {
    case 'Literal': {
      const literal = node as jsep.Literal;
      // The RAW text, not the parsed value. A double has already lost the
      // argument by the time jsep hands it over: `9007199254740993` arrives as
      // 9007199254740992, and no later care can put the digit back.
      return exactIntegerLiteral(literal.raw) ?? literal.value;
    }
    case 'Identifier': {
      const name = (node as jsep.Identifier).name;
      // An unknown identifier is a bare string literal; the prototype supports
      // `if="x == Male"` where `Male` is a word, not a quoted string.
      return scope(name) ?? name;
    }
    case 'MemberExpression': {
      // Compound-sequence access: `Person.FirstName` → look up the
      // dotted key in the registry. jsep parses the whole chain into
      // nested MemberExpressions; flatten it back to the dotted string
      // the registry uses.
      const name = memberExpressionToName(node as jsep.MemberExpression);
      const direct = scope(name);
      if (direct !== undefined) return direct;
      // Sugar: `X.Value` where X IS a sequence but `X.Value` is not a compound
      // field → the value-check `X == "Value"` (a boolean), matching how
      // `parent="X.Value"` reads. So `if="Gender.Male"` means "current Gender
      // is Male". `X.A.B` compares X against the literal "A.B".
      const dot = name.indexOf('.');
      const base = dot > 0 ? scope(name.slice(0, dot)) : undefined;
      if (base !== undefined) return base === name.slice(dot + 1);
      // Unknown reference — return the dotted name as a bare string literal so
      // typos surface verbatim (mirrors the Identifier fallback).
      return name;
    }
    case 'BinaryExpression':
    case 'LogicalExpression': {
      const bin = node as jsep.BinaryExpression;
      if (!isBinary(bin.left)) return binary(bin, walk(bin.left, scope, prev), scope, prev);
      const { first, operators } = chainOf(bin);
      let value = walk(first, scope, prev);
      for (const next of operators) value = binary(next, value, scope, prev);
      return value;
    }
    case 'UnaryExpression': {
      const un = node as jsep.UnaryExpression;
      const arg = walk(un.argument, scope, prev);
      return applyUnary(un.operator, arg);
    }
    case 'CallExpression': {
      const call = node as jsep.CallExpression;
      // Only a bare name reads as a call: `obj.method(x)` is two expressions side by side.
      const name = (call.callee as jsep.Identifier).name;
      /*
       * `prev` is not an ordinary function and cannot be one.
       *
       * Every other function here receives its arguments already evaluated, so
       * `prev(RR, 700)` would be handed the value of RR on THIS row — the one
       * thing it must not see. It needs the NAME, which only the unevaluated
       * tree still has. So it is read here, before the arguments are walked.
       *
       * Without a previous-row lookup the call is refused rather than answered
       * from the current row: a silent off-by-one-row is exactly the kind of
       * plausible wrong file this engine exists not to produce.
       */
      if (name === 'prev') {
        const [target, fallback] = call.arguments;
        if (call.arguments.length !== 2 || fallback === undefined) {
          throw new Error('prev(Column, initial) takes a column name and a first-row value');
        }
        if (target?.type !== 'Identifier') {
          throw new Error(
            'the first argument of prev() must be a column name written plainly, as in ' +
              'prev(RR, 700)',
          );
        }
        if (prev === undefined) {
          throw new Error(PREV_NEEDS_ORDER);
        }
        const earlier = prev((target as jsep.Identifier).name);
        // No earlier row (the first one), or a cell that row did not have: the
        // caller's `initial` stands in, which is what it is for.
        if (earlier === undefined || earlier === '') return walk(fallback, scope, prev);
        // The raw text, exactly as a bare column reference gives it. `prev(X)` has
        // to BE X one row back, and a number here where the plain name gives a
        // string would make the two disagree about `==` and about a label.
        return earlier;
      }
      const fn = FUNCTIONS[name];
      if (!fn) throw new Error(`unknown function "${name}"`);
      const lists = LIST_TAKING.has(name);
      const read = asksAboutCell(name, call.arguments) ? (scope.peek ?? scope) : scope;
      const args = call.arguments.map((a) =>
        lists ? (namedList(a, scope) ?? cellOrEmptyList(a, scope, prev)) : walk(a, read, prev),
      );
      if (NEEDS_AN_ELEMENT.has(name) && spread(args).length === 0) scope.emptyList?.();
      return fn(args);
    }
    case 'ArrayExpression': {
      // Only ever the right side of `in`, where it is a set of values to test
      // against. Bare words inside stay bare — `[US, CA, MX]` reads the way the
      // rest of the language reads an unquoted word.
      const array = node as jsep.ArrayExpression;
      return array.elements.map((e) => (e ? walk(e, scope, prev) : undefined));
    }
    case 'ConditionalExpression': {
      let rest = node;
      for (; isTernary(rest); rest = rest.alternate) {
        if (toBoolean(walk(rest.test, scope, prev))) return walk(rest.consequent, scope, prev);
      }
      return walk(rest, scope, prev);
    }
    default:
      throw new Error(`unsupported expression node: ${node.type}`);
  }
}

/** One operator, its left side worked out already. */
function binary(
  { operator, right }: jsep.BinaryExpression,
  left: unknown,
  scope: ExprScope,
  prev?: PrevScope,
): unknown {
  // The right side is computed only when the left has not settled the answer, so
  // `V != 0 && 12 % V == 2` never divides by the zero it has just ruled out.
  if (operator === '&&') return toBoolean(left) && toBoolean(walk(right, scope, prev));
  if (operator === '||') return toBoolean(left) || toBoolean(walk(right, scope, prev));
  return applyBinary(operator, left, walk(right, scope, prev));
}

/** `is_empty(N)` or `is_empty(Doctor.age)`: a question about a cell, not a use of its value. */
export function asksAboutCell(callee: string, args: readonly jsep.Expression[]): boolean {
  return callee === 'is_empty' && args[0] !== undefined && namesCell(args[0]);
}

function namesCell(node: jsep.Expression): boolean {
  return node.type === 'Identifier' || node.type === 'MemberExpression';
}

/** What a list function gets for anything but a list column: an empty cell is an empty list. */
function cellOrEmptyList(node: jsep.Expression, scope: ExprScope, prev?: PrevScope): unknown {
  const value = walk(node, scope, prev);
  return value === '' && namesCell(node) ? [] : value;
}

/**
 * Collapse a MemberExpression chain back to a dotted name.
 * `Person.Address.City` → "Person.Address.City". Only plain-identifier
 * chains are supported; computed access like `x[0]` throws.
 */
export function memberExpressionToName(node: jsep.MemberExpression): string {
  if (node.computed) {
    throw new Error('computed member access is not supported in if expressions');
  }
  const path = pathOf(node);
  if (!path) throw new Error('unsupported member access in an expression');
  return path.map((part) => part.name).join('.');
}

/**
 * The functions `if=` may call.
 *
 * Every one of these is EXACT: it is built from comparisons and from the
 * arithmetic IEEE-754 pins down, so the five implementations cannot disagree
 * about a result. That is the whole admission criterion, and it is why `sin`,
 * `cos`, `exp` and friends are not here yet — see EXPR_FUNCTIONS in
 * validator/known.ts.
 *
 * `round` needs saying out loud, because the host languages do not agree on it:
 * JavaScript rounds a half toward +∞ (`Math.round(-0.5)` is −0), Python rounds
 * a half to even (`round(0.5)` is 0), Java rounds a half up. TDC rounds a half
 * AWAY FROM ZERO — `round(0.5)` is 1, `round(-0.5)` is −1 — which is the rule
 * people mean when they say "round", and is symmetric, so a column of positives
 * and a column of negatives behave the same way.
 */
const FUNCTIONS: Readonly<Record<string, (args: readonly unknown[]) => unknown>> = {
  // Numbers. Each coerces its own arguments rather than the registry doing it
  // for everyone, because the string functions below must NOT be coerced:
  // `len("10")` is 2, and a registry that pre-numbered every argument could not
  // tell the two families apart.
  // These six have an EXACT answer for a whole number, and taking it through a
  // double throws that answer away past 2^53: `abs(-9007199254740993)` came back
  // 9007199254740992, larger than its own input's magnitude by nothing anyone
  // asked for. Arithmetic already stayed exact — `x - y` and `x * 1` were right —
  // so the value arrived intact and was destroyed on the way out.
  //
  // Rounding a whole number is the number: floor, ceil, round and trunc are the
  // identity on an integer, whatever its size. abs negates a negative one. min
  // and max compare, and comparison over bigint is exact.
  abs: (a) => {
    const whole = asExactInteger(at(a, 0));
    if (whole !== null) return checkedInteger(whole < 0n ? -whole : whole);
    return Math.abs(num(a, 0));
  },
  ceil: (a) => asExactInteger(at(a, 0)) ?? Math.ceil(num(a, 0)),
  floor: (a) => asExactInteger(at(a, 0)) ?? Math.floor(num(a, 0)),
  // They range over every value given, a list by its elements. A caller writing
  // max(Prices) means the list, and having to write max(at(l,0), at(l,1), …)
  // instead would be absurd.
  max: (a) => extremum(a, 'max'),
  min: (a) => extremum(a, 'min'),
  radians: (a) => TdcMath.radians(num(a, 0)),
  round: (a) => {
    const whole = asExactInteger(at(a, 0));
    if (whole !== null) return whole;
    // The fraction is taken off exactly. Adding a half first rounds by itself, and carried
    // 0.49999999999999994 up to 1.
    const x = num(a, 0);
    const size = Math.abs(x);
    const below = Math.floor(size);
    const nearest = size - below >= 0.5 ? below + 1 : below;
    return x < 0 ? -nearest : nearest;
  },
  trunc: (a) => asExactInteger(at(a, 0)) ?? Math.trunc(num(a, 0)),

  // Strings. The predicates people actually reach for — a prefix, a substring,
  // a length — and none of them touches floating point, so all five agree for
  // free.
  contains: (a) => text(a, 0).includes(text(a, 1)),

  /* ── Lists inside one row ──────────────────────────────────────────────────
   *
   * A `repeat` list reaches an expression as the JOINED TEXT it was rendered
   * to — "48,91,14", not three values. That is the shape the engine already
   * produces, and the honest way to reach the parts is to say so: `split` turns
   * the text into a list, and everything else works on lists.
   *
   * No grammar changed for this. The list value already existed, produced by an
   * array literal and consumed by `in`; these functions simply give it more to
   * do. `Items[0]` would have needed computed member access, a bounds rule and
   * five parsers to agree — `at(Items, 0)` needs none of that and reads the
   * same.
   */

  /** Text to a list. An empty subject gives an empty list, not a list of one blank. */
  split: (a) => splitCell(text(a, 0), text(a, 1)),
  /** A list back to text. */
  join: (a) =>
    listOf(a, 0)
      .map((v) => String(v))
      .join(text(a, 1)),
  /** How many. `len` is the STRING length and would answer about the separators. */
  count: (a) => listOf(a, 0).length,
  /**
   * The i-th element, counting from zero.
   *
   * PAST THE END gives empty text rather than a refusal, because a `repeat`
   * range produces rows of DIFFERENT lengths on purpose: refusing would make
   * `at(Items, 2)` unusable on exactly the data `repeat="1..4"` exists to make.
   * `count()` is there to ask first, and `is_empty()` to check after. That is
   * the only silence here, and it is a fact about the data.
   *
   * Everything else refuses. A negative index, a fractional one, an index that
   * is not a number, or a subject that is not a list are mistakes in the config,
   * not shapes the data can take, and each of them used to answer with the same
   * empty string as a legitimate short row — so the config looked like it worked
   * and produced nothing.
   */
  at: (a) => {
    const items = listValue(a, 0);
    const index = indexValue(a, 1);
    return index < items.length ? (items[index] ?? '') : '';
  },
  /** The total. Whole while every element is whole, so a column of ids stays exact. */
  sum: (a) => {
    const items = listOf(a, 0);
    const whole = items.map((v) => asExactInteger(v));
    if (items.length > 0 && whole.every((v) => v !== null)) {
      // every() above proved none is null, and the compiler narrowed with it.
      return checkedInteger(whole.reduce((x, y) => x + y, 0n));
    }
    return items.reduce((x: number, v) => x + asNumber(v), 0);
  },
  /** The average. Always a double: a mean is a ratio, and ratios are not whole. */
  mean: (a) => {
    const items = listOf(a, 0);
    if (items.length === 0) return Number.NaN;
    return items.reduce((x: number, v) => x + asNumber(v), 0) / items.length;
  },
  /** The middle value; with an even count, the average of the two middle ones. */
  median: (a) => {
    const items = listOf(a, 0)
      .map((v) => asNumber(v))
      .sort((x, y) => x - y);
    if (items.length === 0) return Number.NaN;
    const half = Math.trunc(items.length / 2);
    if (items.length % 2 === 1) return items[half] ?? Number.NaN;
    return ((items[half - 1] ?? Number.NaN) + (items[half] ?? Number.NaN)) / 2;
  },
  /**
   * The POPULATION standard deviation — divided by n, not by n−1.
   *
   * A generated list is the whole of what it describes, not a sample drawn from
   * something larger, so n is the honest divisor. Stated because the two differ
   * and neither is the obvious default.
   */
  stddev: (a) => {
    const items = listOf(a, 0).map((v) => asNumber(v));
    if (items.length === 0) return Number.NaN;
    const average = items.reduce((x, v) => x + v, 0) / items.length;
    const variance = items.reduce((x, v) => x + (v - average) * (v - average), 0) / items.length;
    return TdcMath.sqrt(variance);
  },
  ends_with: (a) => text(a, 0).endsWith(text(a, 1)),
  is_empty: (a) => text(a, 0).length === 0,
  len: (a) => codePointLength(text(a, 0)),
  lower: (a) => text(a, 0).toLowerCase(),
  starts_with: (a) => text(a, 0).startsWith(text(a, 1)),
  upper: (a) => text(a, 0).toUpperCase(),
  zeta: (a) => TdcMath.zeta(num(a, 0)),

  // Transcendentals, computed by TDC rather than by the host — see
  // math/tdc-math.ts for why that is not paranoia. Adding one here means adding
  // it to TdcMath in all five implementations, not calling Math.something.
  acos: (a) => TdcMath.acos(num(a, 0)),
  acosh: (a) => TdcMath.acosh(num(a, 0)),
  asin: (a) => TdcMath.asin(num(a, 0)),
  asinh: (a) => TdcMath.asinh(num(a, 0)),
  atan: (a) => TdcMath.atan(num(a, 0)),
  atanh: (a) => TdcMath.atanh(num(a, 0)),
  beta: (a) => TdcMath.beta(num(a, 0), num(a, 1)),
  atan2: (a) => TdcMath.atan2(num(a, 0), num(a, 1)),
  cbrt: (a) => TdcMath.cbrt(num(a, 0)),
  /*
   * clamp(x, lo, hi) — x held inside [lo, hi].
   *
   * Written as min(max(x, lo), hi), which is the usual definition and the one
   * the reference row promises: with the bounds handed over backwards the
   * CEILING wins. A branch that tests `x < lo` first reads the same and is not
   * — it lets the floor win — and the shared fixture pins the difference,
   * because a port that reaches for its host's clamp often throws there
   * instead of answering.
   */
  clamp: (a) => {
    const x = num(a, 0);
    const lo = num(a, 1);
    const hi = num(a, 2);
    const floored = x > lo ? x : lo;
    return floored < hi ? floored : hi;
  },
  cos: (a) => TdcMath.cos(num(a, 0)),
  degrees: (a) => TdcMath.degrees(num(a, 0)),
  digamma: (a) => TdcMath.digamma(num(a, 0)),
  cosh: (a) => TdcMath.cosh(num(a, 0)),
  erf: (a) => TdcMath.erf(num(a, 0)),
  erfc: (a) => TdcMath.erfc(num(a, 0)),
  exp: (a) => TdcMath.exp(num(a, 0)),
  expm1: (a) => TdcMath.expm1(num(a, 0)),
  gamma: (a) => TdcMath.gamma(num(a, 0)),
  /*
   * gauss(x, centre, width) = exp(-((x - centre) / width)^2)
   *
   * The bell every wave in a synthesised signal is built from, written out nine
   * times per config before this existed.
   */
  gauss: (a) => TdcMath.gauss(num(a, 0), num(a, 1), num(a, 2)),
  /*
   * hash(n, salt) — a deterministic value in [0, 1) from a pair of numbers.
   *
   * The replacement for the shader trick a config writes when it wants "a
   * different coefficient for every beat N": sin(N * 12.9898) * 43758.5453,
   * minus its floor. That trick is safe here — TDC computes its own sin, so
   * five implementations agree on it — but it spends two transcendental calls
   * a row and its distribution is an accident. This is cyrb128 + sfc32, the
   * PRNG the rest of TDC already runs on, keyed by the two arguments.
   */
  hash: (a) => hashUnit(num(a, 0), num(a, 1)),
  /*
   * noise(t, scale, salt) — smooth value noise, one dimension.
   *
   * What a drifting baseline actually needs. Three sines stay three pure tones
   * in a spectrum however they are modulated; this draws an independent value
   * every `scale` rows and eases between them, so the spectrum is broad.
   */
  noise: (a) => noiseUnit(num(a, 0), num(a, 1), num(a, 2)),
  hypot: (a) => TdcMath.hypot(num(a, 0), num(a, 1)),
  /*
   * lerp(a, b, t) — the point t of the way from a to b.
   *
   * Written `a * (1 - t) + b * t`, not `a + (b - a) * t`. The two differ in
   * floating point, and only this one lands exactly on the endpoints. Measured
   * over 200,000 random pairs: the naive form misses `b` at t=1 in 82,532 of
   * them — 41 per cent — while this one hits it every time. Both are exact at
   * t=0. A generator whose endpoints drift by an ulp is a generator whose `if=`
   * comparisons stop meaning what they say. t outside [0, 1] extrapolates.
   */
  lerp: (a) => num(a, 0) * (1 - num(a, 2)) + num(a, 1) * num(a, 2),
  lgamma: (a) => TdcMath.lgamma(num(a, 0)),
  log: (a) => TdcMath.log(num(a, 0)),
  log10: (a) => TdcMath.log10(num(a, 0)),
  log1p: (a) => TdcMath.log1p(num(a, 0)),
  log2: (a) => TdcMath.log2(num(a, 0)),
  pow: (a) => TdcMath.pow(num(a, 0), num(a, 1)),
  sin: (a) => TdcMath.sin(num(a, 0)),
  sign: (a) => TdcMath.sign(num(a, 0)),
  sinh: (a) => TdcMath.sinh(num(a, 0)),
  sqrt: (a) => TdcMath.sqrt(num(a, 0)),
  tanh: (a) => TdcMath.tanh(num(a, 0)),
  tan: (a) => TdcMath.tan(num(a, 0)),
};

/**
 * The names this evaluator can actually call. Exported so a test can pin that
 * it matches EXPR_FUNCTIONS in the validator: a name that validates and does
 * not evaluate is worse than one that does neither, because `check` calls the
 * config good and the run falls over.
 */
export const IMPLEMENTED_FUNCTION_NAMES: readonly string[] = [
  ...Object.keys(FUNCTIONS),
  // `prev` is handled before the table, because it must NOT have its arguments
  // evaluated: `prev(Walk, 700)` needs the NAME `Walk`, and evaluating it first
  // would hand it this row's value — the very thing it exists to look past. So
  // it is named here by hand, and this list stays what it claims to be.
  'prev',
].sort();

function at(args: readonly unknown[], index: number): unknown {
  if (index >= args.length) throw new Error('a function was given too few arguments');
  return args[index];
}

/**
 * An argument as a list.
 *
 * A bare value counts as a list of one, so `sum(Price)` on a single number is
 * an answer rather than an error — the alternative is a rule that a caller has
 * to remember before every call.
 */
function listOf(args: readonly unknown[], index: number): unknown[] {
  const v = at(args, index);
  if (Array.isArray(v)) return v as unknown[];
  return v === undefined || v === null ? [] : [v];
}

/**
 * `at`'s subject, which has to be a real list.
 *
 * `listOf` above reads a bare value as a list of one, which is right for
 * `sum(Price)` and wrong here: a `repeat` list arrives as the JOINED text, so
 * `at(Items, 1)` — the shape everybody writes first — used to ask for the second
 * element of a one-element list and get the same empty string a legitimately
 * short row gives. Naming the mistake is the whole point of this function.
 */
function listValue(args: readonly unknown[], index: number): readonly unknown[] {
  const v = at(args, index);
  if (Array.isArray(v)) return v as unknown[];
  throw new Error(
    `at() needs a list, and ${show(v)} is a single value — split it first, ` +
      'as in at(split(Items, ","), 1)',
  );
}

/** An index: a whole number, zero or more. Anything else is a mistake, not a shape. */
function indexValue(args: readonly unknown[], index: number): number {
  const raw = at(args, index);
  const n = asNumber(raw);
  if (!Number.isInteger(n) || n < 0) {
    throw new Error(`at() index must be a whole number of zero or more, not ${show(raw)}`);
  }
  return n;
}

/** A value as it should read inside a message: text quoted, everything else plain. */
function show(v: unknown): string {
  if (typeof v === 'string') return `"${v}"`;
  if (typeof v === 'number' || typeof v === 'bigint' || typeof v === 'boolean') {
    return v.toString();
  }
  if (Array.isArray(v)) return 'a list';
  return 'nothing';
}

/** The values among the arguments, a list by its elements: `max(Prices, 3)` compares them all. */
function spread(args: readonly unknown[]): readonly unknown[] {
  return args.flatMap((arg): unknown[] => (Array.isArray(arg) ? (arg as unknown[]) : [arg]));
}

function num(args: readonly unknown[], index: number): number {
  return asNumber(at(args, index));
}

/** An argument as text, a whole number by its own digits. The validator keeps a list away. */
function text(args: readonly unknown[], index: number): string {
  const value = at(args, index);
  if (value === null || value === undefined) return '';
  if (typeof value === 'string') return value;
  if (Array.isArray(value)) throw new Error('a string function was given a list');
  return strictText(value);
}

/**
 * `len` counts CODE POINTS.
 *
 * Three answers were available and only one is portable. UTF-16 units are what
 * JavaScript's `.length` gives — 2 for a single emoji — and neither Python nor
 * Rust would agree. Grapheme clusters are what a human means by "a character"
 * and would make a family emoji 1, but they need a Unicode segmentation table:
 * `Intl.Segmenter` here, ICU there, and a crate in Rust, which ships with none.
 *
 * Code points sit between, and they are what `len()` in Python and
 * `.chars().count()` in Rust already do, with `codePointCount` reaching them in
 * Java and C#. So `len("😀")` is 1 and `len("👨‍👩‍👧")` is 5 — the second is
 * surprising, and it is the same surprise in all five implementations rather
 * than a different one in each.
 */
function codePointLength(value: string): number {
  // eslint-disable-next-line @typescript-eslint/no-misused-spread -- deliberate: see above
  return [...value].length;
}

/**
 * `Country in [US, CA, MX]` — is the left value one of the right ones?
 *
 * The alternative is `Country == US || Country == CA || Country == MX`, which
 * says the column name three times and grows a term per country. Comparison
 * uses the same loose rule `==` does, so a numeric column and a list of numeric
 * words still match.
 *
 * A right side that is not a list is a mistake the validator catches; here it
 * is one more equality, so the expression still means something definite.
 */
function membership(left: unknown, right: unknown): boolean {
  if (!Array.isArray(right)) return coerce(left, right, (a, b) => a == b);
  return right.some((candidate) => coerce(left, candidate, (a, b) => a == b));
}

/**
 * `%` — the EUCLIDEAN remainder, always in `[0, |b|)`.
 *
 * Not the host language's `%`. JavaScript, Java, C# and Rust all answer −1 to
 * `-3 % 2`; Python answers 1. The compute layer already settled this question
 * for `<mod>` and answers 1 (`compute/value.ts`, euclideanMod), so a `%` that
 * borrowed the host convention would make one engine give two different
 * answers to the same question depending on which layer the author reached
 * for. Same algorithm as `<mod>`, written for doubles.
 */
function euclideanRemainder(a: number, b: number): number {
  if (b === 0) throw new Error('the right side of % must not be zero');
  const abs = Math.abs(b);
  const r = a % abs;
  return r < 0 ? r + abs : r;
}

function applyBinary(op: string, left: unknown, right: unknown): unknown {
  switch (op) {
    case '==':
      return coerce(left, right, (a, b) => a == b);
    case '!=':
      return coerce(left, right, (a, b) => a != b);
    case '===':
      return sameText(left, right);
    case '!==':
      return !sameText(left, right);
    case '<':
      return compareOrder(
        left,
        right,
        (a, b) => a < b,
        (a, b) => a < b,
      );
    case '>':
      return compareOrder(
        left,
        right,
        (a, b) => a > b,
        (a, b) => a > b,
      );
    case '<=':
      return compareOrder(
        left,
        right,
        (a, b) => a <= b,
        (a, b) => a <= b,
      );
    case '>=':
      return compareOrder(
        left,
        right,
        (a, b) => a >= b,
        (a, b) => a >= b,
      );
    case '+': {
      const whole = bothWhole(left, right);
      if (whole) return checkedInteger(whole[0] + whole[1]);
      // Both sides read as numbers → ADD them. The old rule asked whether an
      // operand was a JS `number`, which a column value never is: every column
      // is text, so `A + B` on two decimal columns took the JS-semantics escape
      // hatch and CONCATENATED. Measured: 10.00 + 5.00 gave "10.005.00", and
      // `if="A + 1 == 11"` with A=10.00 fired on no row at all.
      //
      // Silent, and plausible: "10.005.00" looks like a number in a CSV until
      // someone tries to add it. Addition of two fractional columns is also the
      // most common thing anyone does with numbers — two signals summed, price
      // plus delivery, a base plus a correction — and it was the ONE operator
      // with this hole: `-`, `*`, `/` and `%` all go through `asNumber` and were
      // always right, which is why nothing else showed it.
      //
      // Concatenation stays for genuine text (`"a" + "b"`), which is the only
      // case the escape hatch was ever meant to serve.
      const ln = numericOperand(left);
      const rn = numericOperand(right);
      if (ln !== undefined && rn !== undefined) return ln + rn;
      // One side is text, so the two are joined — whatever the other side is. A whole number
      // used to join (`Name + 5`) and a decimal to be refused (`Name + 5.5`). A calculation
      // with no answer stays one: `Name + 0/0` must not print the word "NaN".
      if (hasNoAnswer(left) || hasNoAnswer(right)) return Number.NaN;
      return strictText(left) + strictText(right);
    }
    case '-': {
      const whole = bothWhole(left, right);
      return whole ? checkedInteger(whole[0] - whole[1]) : asNumber(left) - asNumber(right);
    }
    case '*': {
      const whole = bothWhole(left, right);
      return whole ? checkedInteger(whole[0] * whole[1]) : asNumber(left) * asNumber(right);
    }
    case '/':
      // Division alone stays in floating point, always. It is not closed over
      // the whole numbers — 7/2 is not one — and a rule that returns an exact
      // answer only when the division happens to come out even would be a rule
      // nobody could hold in their head.
      return asNumber(left) / asNumber(right);
    case '%': {
      const whole = bothWhole(left, right);
      if (whole && whole[1] !== 0n) {
        // Euclidean, like the double path and like <mod> in compute.
        const r = whole[0] % whole[1];
        return r < 0n ? r + (whole[1] < 0n ? -whole[1] : whole[1]) : r;
      }
      return euclideanRemainder(asNumber(left), asNumber(right));
    }
    case 'in':
      return membership(left, right);
    default:
      throw new Error(`unsupported binary operator: ${op}`);
  }
}

function applyUnary(op: string, arg: unknown): unknown {
  switch (op) {
    case '!':
      return !toBoolean(arg);
    case '-': {
      const whole = asExactInteger(arg);
      return whole === null ? -asNumber(arg) : checkedInteger(-whole);
    }
    case '+':
      return asExactInteger(arg) ?? asNumber(arg);
    default:
      throw new Error(`unsupported unary operator: ${op}`);
  }
}

/** Both operands as exact whole numbers, or null if either is not one. */
function bothWhole(left: unknown, right: unknown): readonly [bigint, bigint] | null {
  const a = asExactInteger(left);
  if (a === null) return null;
  const b = asExactInteger(right);
  return b === null ? null : [a, b];
}

/**
 * An ordering comparison, exact when both sides are whole numbers. Two dates written year first
 * are compared as dates; neither of them reads as a number, so nothing is taken from the numbers.
 *
 * The two callbacks are the same test written twice, once over bigint and once
 * over double, because TypeScript will not let one function take both.
 */
function compareOrder(
  left: unknown,
  right: unknown,
  whole: (a: bigint, b: bigint) => boolean,
  loose: (a: number, b: number) => boolean,
): boolean {
  const pair = bothWhole(left, right);
  if (pair) return whole(pair[0], pair[1]);
  const from = typeof left === 'string' && typeof right === 'string' ? momentOf(left) : undefined;
  const to = from && momentOf(right as string);
  if (from && to) return loose(compareMoments(from, to), 0);
  return loose(asNumber(left), asNumber(right));
}

/* ── The two equalities ───────────────────────────────────────────────────────
 *
 * A TDC column is TEXT. Every generator produces text, every built-in is text,
 * and the only things that are not text are the literals someone writes inside
 * an expression. So "are these equal?" has two honest readings, and TDC gives
 * each one its own operator — the shape Perl settled on for the same reason,
 * where a scalar is likewise text that might be a number:
 *
 *     ==   the same NUMBER   "01" == 1     true    (coerce, see `coerce` below)
 *     ===  the same TEXT     "01" === 1    false   (print both, compare)
 *
 * `===` used to be the host language's identity test — "same type AND same
 * value". That is a fine question in a language with types and a meaningless
 * one here, because there is only ever one type. Measured on the old engine,
 * with N a column holding "1":
 *
 *     N === 1     false        and false for EVERY number, on every row
 *     N !== 1     true         so the negation was true on every row too
 *
 * A config could not say "exactly one, not zero-one" at all, and the way it
 * failed was silence: `check` passed, the run finished, the tagged rows were
 * simply absent. Between two COLUMNS it already did the right thing — both
 * sides were text — which is why the defect could sit unnoticed.
 */

/**
 * `===` — do both sides print the same characters?
 *
 * A list never matches, itself included: `in` is the operator for lists, and a
 * list in a comparison is refused before the run by TDC259. Saying false here
 * keeps the answer definite in all five implementations rather than leaving
 * each host's idea of list equality to decide it.
 */
function sameText(left: unknown, right: unknown): boolean {
  if (Array.isArray(left) || Array.isArray(right)) return false;
  return strictText(left) === strictText(right);
}

/**
 * The characters a value prints as.
 *
 * Nothing — an absent column, the `null` literal — is the EMPTY text, the same
 * thing a column that produced no value holds. That keeps one rule instead of
 * two: absent is empty, here and in `toBoolean` and in the output.
 */
function strictText(v: unknown): string {
  if (v === null || v === undefined) return '';
  if (typeof v === 'string') return v;
  if (typeof v === 'boolean') return v ? 'true' : 'false';
  // A whole number prints its own digits; past 2^53 going through a double
  // would put back a digit the exact domain exists to keep.
  if (typeof v === 'bigint') return v.toString();
  if (typeof v === 'number') return String(v);
  // Unreachable: a list is turned away by `sameText` above, and the evaluator
  // produces nothing else. Empty rather than "[object Object]" if it ever is.
  return '';
}

function coerce(left: unknown, right: unknown, op: (a: unknown, b: unknown) => boolean): boolean {
  // `==` compares loosely: if one side is a number and the other a
  // numeric string, compare as numbers; otherwise compare as strings.
  // This matches user intent when writing `if="_count == 5"` (where
  // _count is "5" as a string) and `if="Gender == Male"` (string==string).
  // Two whole numbers are compared as whole numbers, whichever shape they
  // arrived in — a generated id is a string, the literal beside it is not.
  const pair = bothWhole(left, right);
  if (pair) return op(pair[0], pair[1]);
  // A number the config WROTE, beside text that reads as one. Both shapes of
  // number count, and the bigint half is the repair of a bug that had every
  // money column silently failing its own equality test: `Total == 100` was
  // false while `Total > 99` was true, because 100 is a whole number and
  // "100.00" is not, so the two never met. The ordering operators had always
  // read the column as 100; only equality disagreed, and said nothing.
  if (isWritten(left) && typeof right === 'string') {
    const n = Number(right);
    if (!Number.isNaN(n)) return op(asNumber(left), n);
  }
  if (isWritten(right) && typeof left === 'string') {
    const n = Number(left);
    if (!Number.isNaN(n)) return op(n, asNumber(right));
  }
  // Two texts stay text, whatever they look like: `Empty == Space` is false
  // even though both read as zero. Only a literal drags a column into numbers.
  return op(left, right);
}

/** A number as the config wrote it, rather than as a column produced it. */
function isWritten(v: unknown): boolean {
  return typeof v === 'number' || typeof v === 'bigint';
}

/**
 * `min` / `max` over arguments that may be exact integers.
 *
 * Every value is compared in the widest domain that holds them all: while each
 * one is a whole number the comparison runs over bigint and the ANSWER is the
 * original value rather than a re-derived one, so `max(9007199254740993, 1)`
 * gives back the number that was written. One float among them and the whole
 * comparison falls to floating point, which is the honest answer — there is no
 * exact ordering between a bigint and a double that is not one.
 */
function extremum(args: readonly unknown[], wanted: 'max' | 'min'): unknown {
  const values = spread(args);
  if (values.length === 0) return Number.NaN;

  const whole = values.map((v) => asExactInteger(v));
  if (whole.every((v): v is bigint => v !== null)) {
    // Compared as bigint, and the winner is handed back as the bigint it was —
    // going through Number to compare would reintroduce the very rounding this
    // exists to avoid.
    return whole.reduce((x, y) => ((wanted === 'max' ? y > x : y < x) ? y : x));
  }
  const numbers = values.map((v) => asNumber(v));
  // Text among them has no place in the order, wherever it stands. A comparison with NaN is
  // false, so `max(10, Score)` used to answer 10 over the text `max(Score, 10)` refused.
  if (numbers.some((n) => Number.isNaN(n))) return Number.NaN;
  return numbers.reduce((x, y) => ((wanted === 'max' ? y > x : y < x) ? y : x));
}

/**
 * The value as a number when it genuinely reads as one, else undefined.
 *
 * Deliberately stricter than `asNumber`, which answers for anything: this one
 * decides whether `+` is arithmetic or concatenation, so it must say no to text
 * rather than turn it into NaN. Empty text is not a number either — an emptied
 * cell has no value to add.
 */
function numericOperand(v: unknown): number | undefined {
  if (typeof v === 'number') return v;
  if (typeof v === 'bigint') return Number(v);
  if (typeof v === 'string') {
    const t = v.trim();
    if (t === '') return undefined;
    const n = Number(t);
    return Number.isNaN(n) ? undefined : n;
  }
  return undefined;
}

/** A calculation that came to nothing printable: NaN or an infinity. */
function hasNoAnswer(v: unknown): boolean {
  return typeof v === 'number' && !Number.isFinite(v);
}

function asNumber(v: unknown): number {
  if (typeof v === 'number') return v;
  // A whole number handed to a function that works in floating point — `sqrt`,
  // `log`, `sin`. Past 2^53 this loses digits, which is the honest answer:
  // those functions have no exact one to give.
  if (typeof v === 'bigint') return Number(v);
  if (typeof v === 'string') return Number(v);
  if (typeof v === 'boolean') return v ? 1 : 0;
  return Number.NaN;
}
