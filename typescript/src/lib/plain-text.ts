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
