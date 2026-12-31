import { isUtf8 } from 'node:buffer';
import { readFileSync } from 'node:fs';

/**
 * The text of a file in the one encoding TDC reads.
 *
 * Decoded anyway, a file in another encoding loses every letter outside ASCII to `\uFFFD` and
 * nothing says so, so it is refused by name.
 */
export function readUtf8(path: string): string {
  return decodeUtf8(readFileSync(path), path);
}

/** The same for a file that has been read already. */
export function decodeUtf8(bytes: Buffer, path: string): string {
  if (!isUtf8(bytes)) throw new Error(notUtf8(path));
  return bytes.toString('utf8');
}

/** The same words in all five implementations. */
export function notUtf8(path: string): string {
  return `"${path}" is not UTF-8 text — save it as UTF-8 and run again`;
}

/**
 * A text the way it reads, whichever editor saved it: no byte order mark, lines ending in `\n`.
 *
 * One config and one seed are one output. An editor on Windows ends lines with `\r\n` and may put
 * a byte order mark in front, neither of which anybody typed or can see. The `\r` went into the
 * output wherever a `<data>` or a quoted CSV field spanned lines, and the mark made a config that
 * looks perfect fail at its first character.
 */
export function plainText(raw: string): string {
  const text = raw.startsWith('\uFEFF') ? raw.slice(1) : raw;
  return text.includes('\r\n') ? text.replaceAll('\r\n', '\n') : text;
}
