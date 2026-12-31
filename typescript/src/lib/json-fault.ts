/**
 * What `JSON.parse` says is wrong, on one line.
 *
 * It quotes the text around the place, line breaks included, and a message printed to a terminal
 * or a log is one line.
 */
export function jsonFault(err: unknown): string {
  return (err as Error).message.replace(/\s+/g, ' ');
}
