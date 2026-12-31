/**
 * Operators added to jsep's default table, registered in one place.
 *
 * jsep keeps its operator table as MODULE STATE, so registering `in` inside the
 * evaluator worked only when the evaluator had been imported first. The
 * validator imports jsep directly and does not import the evaluator, so
 * `check` — and the LSP with it — saw `Country in [US, CA]` as a syntax error
 * while a run accepted it. A config the validator called broken and the engine
 * ran happily is the worst shape that disagreement can take.
 *
 * Importing this module is the whole contract. Both sides do, before they parse.
 */

import jsep from 'jsep';

/**
 * `in` sits with the relational operators (precedence 7), which is where a
 * reader expects it: `A in [x, y] && B == 1` groups the way it reads.
 */
jsep.addBinaryOp('in', 7);

/** What this module uses of a parser in the middle of its text; jsep's typings leave it out. */
interface Reading {
  readonly expr: string;
  index: number;
  gobbleSpaces(): void;
  gobbleExpression(): jsep.Expression | false | undefined;
  /** An expression up to the `?` of a ternary, which it leaves unread. */
  gobbleBinaryExpression(): jsep.Expression | false | undefined;
  gobbleIdentifier(): jsep.Expression;
  gobbleArguments(close: number): jsep.Expression[];
  throwError(message: string): never;
}

/** The expression just read, which a hook may put another in the place of. */
interface Read {
  node?: jsep.Expression | false | undefined;
}

interface JsepClass {
  readonly hooks: {
    add: (name: string, hook: (this: Reading, env: Read) => void, first: boolean) => void;
  };
  isIdentifierStart: (code: number) => boolean;
  this_str: string;
  readonly prototype: {
    gobbleSpaces: (this: Reading) => void;
    gobbleArguments: (this: Reading, close: number) => jsep.Expression[];
    gobbleNumericLiteral: (this: Reading) => jsep.Expression;
    gobbleTokenProperty: (this: Reading, node: jsep.Expression) => jsep.Expression;
    gobbleGroup: (this: Reading) => jsep.Expression;
  };
}

const { Jsep } = jsep as unknown as { Jsep: JsepClass };

const isSpace = (text: string): boolean => text !== '' && text.trim() === '';

/**
 * Space is what `trim` takes for it. jsep knows the four ASCII ones, and reads a no-break space,
 * which a condition copied from a web page brings along, as a letter of the name beside it.
 */
Jsep.prototype.gobbleSpaces = function () {
  while (isSpace(this.expr.charAt(this.index))) this.index++;
};
const startsName = Jsep.isIdentifierStart.bind(Jsep);
Jsep.isIdentifierStart = (code) => startsName(code) && !isSpace(String.fromCharCode(code));

/**
 * The values of a list in `[…]` or of a call in `(…)`, a comma between every two.
 *
 * jsep takes `['US' 'CA']`, `['US',,'CA']` and `max(1 2)` as well. A comma left out is a slip, and
 * one read as something else is a condition that quietly picks other rows.
 */
Jsep.prototype.gobbleArguments = function (close) {
  const closer = String.fromCharCode(close);
  const values: jsep.Expression[] = [];
  this.gobbleSpaces();
  if (this.expr.charAt(this.index) === closer) {
    this.index++;
    return values;
  }
  for (;;) {
    this.gobbleSpaces();
    const first = this.expr.charAt(this.index);
    if (first === '') this.throwError(`Expected ${closer}`);
    if (first === ',' || first === ']' || first === ')') this.throwError(`Unexpected "${first}"`);
    const value = this.gobbleExpression();
    if (!value) this.throwError(`Unexpected "${first}"`);
    values.push(value);
    this.gobbleSpaces();
    const next = this.expr.charAt(this.index);
    if (next === '') this.throwError(`Expected ${closer}`);
    if (next !== ',' && next !== closer) this.throwError('Expected comma');
    this.index++;
    if (next === closer) return values;
  }
};

function strayPeriod(at: Reading): never {
  at.index++;
  return at.throwError('Unexpected period');
}

/** A number may start with its point, `.5`; a point with no digit after it starts nothing. */
const readNumber = Jsep.prototype.gobbleNumericLiteral;
Jsep.prototype.gobbleNumericLiteral = function () {
  if (/^\.(?![0-9])/.test(this.expr.slice(this.index, this.index + 2))) strayPeriod(this);
  return readNumber.call(this);
};

/**
 * What may stand straight after a value: a field of a name, `Person.City`; the values of a call,
 * and only a bare name can be called; and a subscript, which the validator refuses by name.
 *
 * A point belongs to the name it touches. `'a'.len` and `max(1, 2).x` have no field to read, and
 * in `V .5` the point starts a number.
 */
Jsep.prototype.gobbleTokenProperty = function (token) {
  // `true.x` is a field of a column called "true": the word alone is what stands for the value.
  const word = token.type === 'Literal' && /^[a-z]/.test((token as jsep.Literal).raw);
  const start =
    word && this.expr.charAt(this.index) === '.'
      ? { type: 'Identifier', name: (token as jsep.Literal).raw }
      : token;
  const named = !grouped.has(start) && start.type === 'Identifier';
  let node = start;
  while (this.expr.charAt(this.index) === '.') {
    if (!named) strayPeriod(this);
    this.index++;
    const property = this.gobbleIdentifier();
    node = { type: 'MemberExpression', computed: false, object: node, property };
  }
  this.gobbleSpaces();
  if (named && node === start && this.expr.charAt(this.index) === '(') {
    this.index++;
    node = { type: 'CallExpression', arguments: this.gobbleArguments(CLOSE_PAREN), callee: node };
    if (this.expr.charAt(this.index) === '.') strayPeriod(this);
  }
  while (named && node.type !== 'CallExpression' && this.expr.charAt(this.index) === '[') {
    this.index++;
    const property = this.gobbleExpression();
    const found = this.expr.charAt(this.index);
    if (!property) this.throwError(found === '' ? 'Expected expression' : `Unexpected "${found}"`);
    this.gobbleSpaces();
    if (this.expr.charAt(this.index) !== ']') this.throwError('Unclosed [');
    this.index++;
    node = { type: 'MemberExpression', computed: true, object: node, property };
    if (this.expr.charAt(this.index) === '.') strayPeriod(this);
    this.gobbleSpaces();
  }
  return node;
};
const CLOSE_PAREN = 41;

/**
 * `x ? 1 : y ? 2 : 3`. jsep's own reader calls itself for what stands after each colon, so a
 * ladder of a few thousand ends the process; this one takes the arms one after another. It comes
 * first, and leaves jsep's no `?` to find.
 */
Jsep.hooks.add(
  'after-expression',
  function (env) {
    const arms: { readonly test: jsep.Expression; readonly consequent: jsep.Expression }[] = [];
    let last = env.node;
    while (last && this.expr.charAt(this.index) === '?') {
      this.index++;
      const consequent = this.gobbleExpression();
      if (!consequent) return this.throwError('Expected expression');
      this.gobbleSpaces();
      if (this.expr.charAt(this.index) !== ':') return this.throwError('Expected :');
      this.index++;
      arms.push({ test: last, consequent });
      last = this.gobbleBinaryExpression();
      if (!last) return this.throwError('Expected expression');
      this.gobbleSpaces();
    }
    for (const arm of arms.reverse()) {
      last = { type: 'ConditionalExpression', ...arm, alternate: last };
    }
    env.node = last;
  },
  true,
);

/** One value in parentheses. `(V).b` reads no field: they are around a value, not a name. */
Jsep.prototype.gobbleGroup = function () {
  this.index++;
  this.gobbleSpaces();
  const first = this.expr.charAt(this.index);
  const node = this.gobbleExpression();
  if (!node && first !== '') this.throwError(`Unexpected "${first}"`);
  this.gobbleSpaces();
  if (!node || this.expr.charAt(this.index) === '') return this.throwError('Unclosed (');
  if (this.expr.charAt(this.index) !== ')') this.throwError('Expected )');
  this.index++;
  if (this.expr.charAt(this.index) === '.') strayPeriod(this);
  grouped.add(node);
  return node;
};
const grouped = new WeakSet<jsep.Expression>();

/** A column may be called `this`; there is no object here for the word to mean. */
Jsep.this_str = '';

/** Imported for the side effect above; the value exists so the import is not elided. */
export const EXPR_OPERATORS_REGISTERED = true;
