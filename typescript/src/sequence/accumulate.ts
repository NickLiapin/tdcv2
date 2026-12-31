/**
 * `accumulate=` — a running total inside one record's `repeat` list.
 *
 * A cell holding `100,150,150` becomes `100,250,400`. That is the shape most
 * "I need a running total" questions actually have: a receipt's subtotal, the
 * elapsed time of a session, the odometer over the legs of a trip. The
 * accumulation lives inside ONE record, which is why it costs nothing — a
 * record is computed whole anyway, so rows stay independent and streaming,
 * `--jobs` and `getAt` are untouched.
 *
 * The one decision worth defending is the arithmetic. Five implementations have
 * to produce the same bytes, and floating point does not: `0.1 + 0.2` prints
 * differently in JavaScript, Python, Java, C# and Rust. So the sum is done on
 * SCALED INTEGERS. Every element is read as a fixed-point number, the widest
 * fraction in the list sets the scale, and the total is formatted back at that
 * scale by hand. No float ever touches the value, and `19.99 + 0.01` is `20.00`
 * everywhere rather than `20.000000000000004` in one of them.
 *
 * `min` and `max` are different in a useful way: their result IS one of the
 * inputs, so the winning element's own text is returned unchanged. A value that
 * arrived as `007` stays `007`.
 */

/** What a running accumulation can do. Each keeps a value that only ever moves one way. */
export type AccumulateOp = 'sum' | 'min' | 'max';

export const ACCUMULATE_OPS: readonly AccumulateOp[] = ['sum', 'min', 'max'];

export class AccumulateError extends Error {
  public override readonly name = 'AccumulateError';
}

/**
 * Read `accumulate=` where an unknown op simply means "none".
 *
 * The engine path uses this one. By the time a value is drawn the validator has
 * already refused a misspelled op (TDC238), so throwing here would only turn a
 * reported problem into a crash — the same "the validator already said so"
 * contract the rest of the engine runs on.
 */
export function readAccumulate(
  attrs: Record<string, string | undefined>,
): AccumulateOp | undefined {
  const raw = (attrs['accumulate'] ?? '').trim();
  return ACCUMULATE_OPS.includes(raw as AccumulateOp) ? (raw as AccumulateOp) : undefined;
}

/** The same, but strict — the validator's copy, which turns a bad op into a diagnostic. */
export function parseAccumulate(
  attrs: Record<string, string | undefined>,
): AccumulateOp | undefined {
  const raw = (attrs['accumulate'] ?? '').trim();
  if (raw === '') return undefined;
  if (!ACCUMULATE_OPS.includes(raw as AccumulateOp)) {
    throw new AccumulateError(`accumulate="${raw}" is not one of ${ACCUMULATE_OPS.join(', ')}`);
  }
  return raw as AccumulateOp;
}

/** A fixed-point number: `value` scaled by 10^`scale`. */
interface Fixed {
  readonly value: bigint;
  readonly scale: number;
}

/**
 * A number as a generator or a file writes one: digits, a fraction, `.5` and `5.` too, and the
 * exponent the shortest text of a very large or very small number has, `5.551115123125783e-17`.
 * Three digits of exponent hold every number there is.
 */
const NUMBER = /^([+-]?)(?=\.?\d)(\d*)(?:\.(\d*))?(?:[eE]([+-]?\d{1,3}))?$/;

/** Is this text a number that can be accumulated? `stat` asks the same, so the two agree. */
export function isNumberText(text: string): boolean {
  return NUMBER.test(text.trim());
}

/**
 * Parse one element as a fixed-point number.
 *
 * Deliberately strict. A generator that produces words has no running total,
 * and quietly treating `abc` as zero would hand back a column that adds up to
 * something and means nothing.
 */
function parseFixed(text: string): Fixed {
  const read = NUMBER.exec(text.trim());
  if (!read) {
    throw new AccumulateError(
      `accumulate=: "${text}" is not a number, so there is nothing to accumulate. ` +
        'A running total needs numeric elements — accumulate= belongs on a numeric generator.',
    );
  }
  const [, sign, whole = '', fraction = '', exponent = '0'] = read;
  const digits = BigInt(whole + fraction);
  const n = { value: sign === '-' ? -digits : digits, scale: fraction.length - Number(exponent) };
  // `1e21` has no fraction to carry: it is the whole number, written out.
  return n.scale < 0 ? { value: rescale(n, 0), scale: 0 } : n;
}

/** The same number at a wider scale — how two fractions of different width are compared. */
function rescale(n: Fixed, scale: number): bigint {
  return scale === n.scale ? n.value : n.value * 10n ** BigInt(scale - n.scale);
}

/** Back to text at `scale` decimal places, with no float in the path. */
function formatFixed(value: bigint, scale: number): string {
  if (scale === 0) return value.toString();
  const negative = value < 0n;
  const digits = (negative ? -value : value).toString().padStart(scale + 1, '0');
  const whole = digits.slice(0, digits.length - scale);
  const fraction = digits.slice(digits.length - scale);
  return `${negative ? '-' : ''}${whole}.${fraction}`;
}

/** `value` at `scale`, written with `places` decimals: a half goes away from zero. */
function formatAt(value: bigint, scale: number, places: number): string {
  if (scale <= places) return formatFixed(rescale({ value, scale }, places), places);
  const unit = 10n ** BigInt(scale - places);
  const kept = ((value < 0n ? -value : value) + unit / 2n) / unit;
  return formatFixed(value < 0n ? -kept : kept, places);
}

/**
 * A number's text rounded to `places` decimals, exactly.
 *
 * `Number(text).toFixed(places)` rounds the double nearest to the text instead: `1.005` lost its
 * half and came out `1.00`, and 9007199254740993 came out as its even neighbour.
 */
export function roundText(text: string, places: number): string {
  const n = parseFixed(text);
  return formatAt(n.value, n.scale, places);
}

/**
 * `value` over `by`, to `places` decimals. The digits past the first one dropped are only cut off:
 * that one alone says whether the number goes up.
 */
function divideAt(value: bigint, scale: number, by: number, places: number): string {
  const wide = Math.max(scale, places + 1);
  return formatAt(rescale({ value, scale }, wide) / BigInt(by), wide, places);
}

/** Numbers' texts as whole numbers of one unit, the smallest any of them has. */
function atOneScale(texts: readonly string[]): { values: bigint[]; scale: number } {
  const numbers = texts.map(parseFixed);
  const scale = numbers.reduce((widest, n) => Math.max(widest, n.scale), 0);
  return { values: numbers.map((n) => rescale(n, scale)), scale };
}

/** The mean of numbers' texts, rounded once, to `places` decimals. */
export function meanText(texts: readonly string[], places: number): string {
  const { values, scale } = atOneScale(texts);
  const total = values.reduce((sum, v) => sum + v, 0n);
  return divideAt(total, scale, values.length, places);
}

/** Their median: the middle one, or half the sum of the two in the middle. */
export function medianText(texts: readonly string[], places: number): string {
  const { values, scale } = atOneScale(texts);
  values.sort((a, b) => (a < b ? -1 : a > b ? 1 : 0));
  const middle = values.slice((values.length - 1) >> 1, (values.length >> 1) + 1);
  const total = middle.reduce((sum, v) => sum + v, 0n);
  return divideAt(total, scale, middle.length, places);
}

/** The product of two numbers' texts, rounded once, to `places` decimals. */
export function multiplyText(text: string, by: string, places: number): string {
  const [a, b] = [parseFixed(text), parseFixed(by)];
  return formatAt(a.value * b.value, a.scale + b.scale, places);
}

/**
 * Turn a list into its running accumulation.
 *
 * An EMPTY element stays empty and leaves the accumulator alone. That is what
 * `missing=` produces, and "no reading that day" should not reset a meter or
 * count as a zero-value transaction.
 */
export function accumulateParts(parts: readonly string[], op: AccumulateOp): string[] {
  // One pass to learn the widest fraction, so every element is compared and
  // summed at the same scale. Done first because the scale of the total must
  // not depend on which elements happened to come earlier.
  let scale = 0;
  const numbers: (Fixed | undefined)[] = parts.map((p) => {
    if (p.trim() === '') return undefined;
    const n = parseFixed(p);
    if (n.scale > scale) scale = n.scale;
    return n;
  });

  const out: string[] = [];
  let acc: bigint | undefined;
  let accText: string | undefined;
  for (let i = 0; i < parts.length; i++) {
    const n = numbers[i];
    if (n === undefined) {
      out.push(parts[i] ?? '');
      continue;
    }
    const scaled = rescale(n, scale);
    if (acc === undefined) {
      acc = scaled;
      accText = parts[i] ?? '';
    } else if (op === 'sum') {
      acc += scaled;
    } else if (scaled < acc === (op === 'min')) {
      acc = scaled;
      accText = parts[i] ?? '';
    }
    // `min`/`max` return an element that already exists, so its own spelling is
    // kept; `sum` produces a new number and is formatted at the shared scale.
    out.push(op === 'sum' ? formatFixed(acc, scale) : (accText ?? ''));
  }
  return out;
}

/**
 * The same fold, but down a COLUMN instead of across a list.
 *
 * `<gen type="running">` is this: row i's value is the accumulation of every row
 * up to it. Reusing {@link accumulateParts} rather than writing a second fold is
 * deliberate — the arithmetic, the scale rule and the treatment of an empty cell
 * then cannot drift apart between the two features.
 *
 * `base` is prepended and its result dropped, which is exactly "start from an
 * opening balance": it joins the scale pool, so an opening `1000.00` widens the
 * whole column to two decimals the way a reader would expect.
 *
 * `resetAt` splits the column into segments. When it is given, each segment is
 * accumulated on its own — one running balance per account rather than one for
 * the file.
 */
export function accumulateColumn(
  values: readonly (string | undefined)[],
  op: AccumulateOp,
  base: string | undefined,
  resetAt: readonly (string | undefined)[] | undefined,
): (string | undefined)[] {
  const out = new Array<string | undefined>(values.length);
  let start = 0;
  while (start < values.length) {
    let end = start + 1;
    if (resetAt) {
      while (end < values.length && resetAt[end] === resetAt[start]) end++;
    } else {
      end = values.length;
    }
    const segment = values.slice(start, end).map((v) => v ?? '');
    const parts = base === undefined ? segment : [base, ...segment];
    const running = accumulateParts(parts, op);
    const offset = base === undefined ? 0 : 1;
    for (let i = start; i < end; i++) {
      // A row outside a parent filter has no value, and gains none: the
      // accumulator passed over it without counting it.
      out[i] = values[i] === undefined ? undefined : running[i - start + offset];
    }
    start = end;
  }
  return out;
}
