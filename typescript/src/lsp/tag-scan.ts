/**
 * The tags of a document that is still being typed, read off its text.
 *
 * The parser answers for a finished document; at the caret a tag breaks off half-way. So this goes
 * by the lexer's rules and nothing more: a quoted value may hold `<` and `>` and never crosses a
 * line, the body of `<data>` and `<map>` is raw text, and a comment may stand anywhere between
 * tags or inside one.
 */

export interface ScannedTag {
  /** From its `<` to its `>`, or to where it breaks off. */
  readonly text: string;
  /** Empty while no letter of it is typed. */
  readonly name: string;
  readonly closing: boolean;
  /** Its `>` is there. */
  readonly finished: boolean;
  /** Where in `text` the value it breaks off inside opens, if it does. */
  readonly openQuote?: number;
}

export interface TagScan {
  readonly tags: readonly ScannedTag[];
  /** The tag the text ends in, when it ends in one. */
  readonly typing?: ScannedTag;
}

const NAME = /^<\/?([A-Za-z_]\w*)/;
const RAW_BODIES: readonly string[] = ['data', 'map'];

export function scanTags(text: string): TagScan {
  const tags: ScannedTag[] = [];
  // The first raw body whose closing tag is not written yet: the end of the text is inside it. The
  // tags after it are read all the same, as the rest of the document is still the author's.
  let body: { readonly from: number; readonly tagsBefore: number } | undefined;
  let at = text.indexOf('<');
  while (at >= 0) {
    const hidden = hiddenEnd(text, at);
    if (hidden !== undefined) {
      at = text.indexOf('<', hidden);
      continue;
    }
    const { end, finished, openQuote, inComment } = tagEnd(text, at);
    const written = text.slice(at, end);
    const tag: ScannedTag = {
      text: written,
      name: NAME.exec(written)?.[1] ?? '',
      closing: written.startsWith('</'),
      finished,
      ...(openQuote === undefined ? {} : { openQuote: openQuote - at }),
    };
    tags.push(tag);
    if (!finished && end === text.length) {
      if (!body) return inComment ? { tags } : { tags, typing: tag };
      break;
    }
    let next = end;
    if (finished && !tag.closing && !selfClosing(tag) && RAW_BODIES.includes(tag.name)) {
      const close = text.indexOf(`</${tag.name}>`, end);
      if (close < 0) body ??= { from: end, tagsBefore: tags.length };
      else next = close;
    }
    at = text.indexOf('<', next);
  }
  // Of all that looks like a tag in a raw body, only its closing tag can be one being typed.
  const closing = body && /<\/\w*$/.exec(text.slice(body.from))?.[0];
  if (!body || closing === undefined) return { tags };
  const typing = { text: closing, name: closing.slice(2), closing: true, finished: false };
  return { tags: tags.slice(0, body.tagsBefore), typing };
}

export function selfClosing(tag: ScannedTag): boolean {
  return tag.finished && tag.text.endsWith('/>');
}

/** An attribute of a tag, as far as the tag is written. */
export function attributeOf(tag: ScannedTag, name: string): string | undefined {
  for (const m of tag.text.matchAll(/([A-Za-z_]\w*)\s*=\s*(?:"([^"\r\n]*)"|'([^'\r\n]*)')/g)) {
    if (m[1] === name) return m[2] ?? m[3];
  }
  return undefined;
}

/** Where a comment or an `<?xml … ?>` line that opens at `at` ends. */
function hiddenEnd(text: string, at: number): number | undefined {
  for (const [open, close] of [
    ['<!--', '-->'],
    ['<?xml', '?>'],
  ] as const) {
    if (!text.startsWith(open, at)) continue;
    const end = text.indexOf(close, at + open.length);
    return end < 0 ? text.length : end + close.length;
  }
  return undefined;
}

interface TagEnd {
  readonly end: number;
  readonly finished: boolean;
  readonly openQuote?: number;
  readonly inComment?: boolean;
}

/** Where the tag that opens at `from` ends: at its `>`, at the next tag, or with the text. */
function tagEnd(text: string, from: number): TagEnd {
  let i = from + 1;
  while (i < text.length) {
    const ch = text[i];
    if (ch === '>') return { end: i + 1, finished: true };
    if (ch === '<') {
      if (!text.startsWith('<!--', i)) return { end: i, finished: false };
      const close = text.indexOf('-->', i + 4);
      if (close < 0) return { end: text.length, finished: false, inComment: true };
      i = close + 3;
    } else if (ch === '"' || ch === "'") {
      let close = i + 1;
      while (close < text.length && !`${ch}\r\n`.includes(text[close] ?? '')) close++;
      if (close === text.length) return { end: close, finished: false, openQuote: i };
      i = close + 1;
    } else {
      i++;
    }
  }
  return { end: i, finished: false };
}
