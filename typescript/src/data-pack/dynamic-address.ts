/**
 * Which packs an address with a column in it — `person.${{Gender}}.firstName` — CAN name.
 *
 * The pack a row takes is known only when the row is. Some questions come before the first row:
 * does any of them take this parameter, and can any of them not be built a row at a time?
 */

import { referencesIn } from '../lib/references.js';

import { localeSteps } from './locales.js';

/** The text around the columns of the address. */
export function addressPieces(address: string): string[] {
  const pieces: string[] = [];
  let from = 0;
  for (const { start, end } of referencesIn(address)) {
    pieces.push(address.slice(from, start));
    from = end;
  }
  return [...pieces, address.slice(from)];
}

/** Whether `text` is the address with something, or nothing, written where each column stands. */
export function fits(text: string, pieces: readonly string[]): boolean {
  const first = pieces[0] ?? '';
  const last = pieces[pieces.length - 1] ?? '';
  if (!text.startsWith(first)) return false;
  let at = first.length;
  for (const piece of pieces.slice(1, -1)) {
    const hit = text.indexOf(piece, at);
    if (hit < 0) return false;
    at = hit + piece.length;
  }
  return text.length - last.length >= at && text.endsWith(last);
}

/**
 * Every loaded pack the address can name, as the run looks one up: whole, or behind a locale.
 * Sorted, because the order packs were found in is the file system's.
 */
export function packsNamed(
  addresses: Iterable<string>,
  pieces: readonly string[],
  locale: string,
): string[] {
  const prefixes = localeSteps(locale).map((step) => `${step}.`);
  return [...addresses]
    .filter(
      (a) =>
        fits(a, pieces) ||
        prefixes.some((prefix) => a.startsWith(prefix) && fits(a.slice(prefix.length), pieces)),
    )
    .sort();
}
