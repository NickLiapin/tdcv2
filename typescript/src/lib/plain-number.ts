/**
 * A number as a data file writes it: digits, one point, an exponent. Anything else is not one.
 *
 * `Number` also reads `0x10`, and the empty text as zero; the other languages have spellings of
 * their own (`1_000`, `1d`). A column of someone else's export has to be accepted or refused the
 * same way in all five.
 */
const PLAIN = /^[+-]?(\d+(?:\.\d*)?|\.\d+)([eE][+-]?\d+)?$/;

const WHOLE = /^[+-]?[0-9]+$/;

/** NaN when `text`, spaces around it aside, is not a plain number. */
export function plainNumber(text: string): number {
  const body = text.trim();
  return PLAIN.test(body) ? Number(body) : Number.NaN;
}

/** The same for an attribute that counts: `5` and `+5`, and not `5.0` or `1e2`. */
export function plainWhole(text: string): number {
  const body = text.trim();
  return WHOLE.test(body) ? Number(body) : Number.NaN;
}
