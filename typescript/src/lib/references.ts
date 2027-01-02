/** One `${{…}}` in a text: what stands between the braces, and where the whole of it does. */
export interface WrittenReference {
  readonly body: string;
  readonly start: number;
  readonly end: number;
}

const OPEN = '${{';

/**
 * Every `${{…}}` written in a text, left to right.
 *
 * The first `}` after the opening ends the body, and it is a reference when a second one follows.
 * Read by hand: `/\$\{\{([^}]*)\}\}/g` gives the same answer, but from every `${{` that nothing
 * closes it reads on to the end of the text, so a long run of them took the square of its length.
 */
export function referencesIn(text: string): WrittenReference[] {
  const found: WrittenReference[] = [];
  let start = text.indexOf(OPEN);
  while (start >= 0) {
    const close = text.indexOf('}', start + OPEN.length);
    if (close < 0) break;
    let next = close + 1;
    if (text[next] === '}') {
      next++;
      found.push({ body: text.slice(start + OPEN.length, close), start, end: next });
    }
    start = text.indexOf(OPEN, next);
  }
  return found;
}
