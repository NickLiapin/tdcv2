/**
 * Numbers as SVG writes them inside an attribute: in a path, a list of points, a
 * transform, a `viewBox`, a length.
 *
 * Read one character at a time, because the grammar leans on it: `10-5` is two
 * numbers, `.5.5` is two, and the flags of an arc are one character each and need
 * nothing after them, so `01100` is `0`, `1`, `100` there. What does not fit is
 * refused with the place it was met at.
 */

const isDigit = (c: string | undefined): boolean => c !== undefined && c >= '0' && c <= '9';
export const isSpace = (c: string | undefined): boolean =>
  c === ' ' || c === '\t' || c === '\n' || c === '\r' || c === '\f';

/**
 * The text without the spaces around it. The spaces are the ones SVG knows: what
 * else a language's own `trim` removes differs from one to the next.
 */
export function trimmed(text: string): string {
  let from = 0;
  let to = text.length;
  while (from < to && isSpace(text[from])) from++;
  while (to > from && isSpace(text[to - 1])) to--;
  return text.slice(from, to);
}

/** How much of the text an error quotes. */
const QUOTED = 20;

export class SvgNumbers {
  /** Where the reading stands. */
  at = 0;

  constructor(
    private readonly text: string,
    /** What the text is, for an error. */
    private readonly what: string,
  ) {}

  done(): boolean {
    return this.at >= this.text.length;
  }

  space(): void {
    while (isSpace(this.text[this.at])) this.at++;
  }

  /** Spaces with at most one comma among them; whether the comma was there. */
  comma(): boolean {
    this.space();
    if (!this.take(',')) return false;
    this.space();
    return true;
  }

  take(char: string): boolean {
    if (this.text[this.at] !== char) return false;
    this.at++;
    return true;
  }

  oneOf(chars: string): string | undefined {
    const c = this.text[this.at];
    if (c === undefined || !chars.includes(c)) return undefined;
    this.at++;
    return c;
  }

  /** Latin letters, as many as follow. */
  word(): string {
    const from = this.at;
    while (/^[A-Za-z]$/.test(this.text[this.at] ?? '')) this.at++;
    return this.text.slice(from, this.at);
  }

  atNumber(): boolean {
    return this.end() !== undefined;
  }

  /** The number that begins here, or nothing when none does or it is too large to hold. */
  tryNumber(): number | undefined {
    const end = this.end();
    const n = end === undefined ? NaN : Number(this.text.slice(this.at, end));
    if (end === undefined || !Number.isFinite(n)) return undefined;
    this.at = end;
    return n;
  }

  number(): number {
    const n = this.tryNumber();
    if (n === undefined) throw this.broken();
    return n;
  }

  /** A flag of an arc: one character, `0` or `1`. */
  flag(): boolean {
    const c = this.oneOf('01');
    if (c === undefined) throw this.broken();
    return c === '1';
  }

  /** The error for text that cannot be read from `from` on. */
  broken(from = this.at): Error {
    const rest = Array.from(this.text.slice(from).replace(/[ \t\n\r\f]+/g, ' '));
    if (rest.length === 0) return new Error(`pattern: the ${this.what} of the SVG ends too early`);
    const quoted = rest.slice(0, QUOTED).join('') + (rest.length > QUOTED ? '…' : '');
    return new Error(`pattern: the ${this.what} of the SVG cannot be read from "${quoted}" on`);
  }

  /** Where the number that begins here ends, or nothing when none does. */
  private end(): number | undefined {
    const t = this.text;
    let i = this.at;
    if (t[i] === '+' || t[i] === '-') i++;
    const whole = i;
    while (isDigit(t[i])) i++;
    let digits = i - whole;
    if (t[i] === '.') {
      const fraction = ++i;
      while (isDigit(t[i])) i++;
      digits += i - fraction;
    }
    if (digits === 0) return undefined;
    if (t[i] === 'e' || t[i] === 'E') {
      const k = t[i + 1] === '+' || t[i + 1] === '-' ? i + 2 : i + 1;
      if (isDigit(t[k])) {
        i = k;
        while (isDigit(t[i])) i++;
      }
    }
    return i;
  }
}
