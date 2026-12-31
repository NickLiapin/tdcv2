/**
 * What is wrong with a pack before its body is read: the encoding of the file, a line of the header
 * nothing reads, or a key this pack has no use for.
 *
 * Such a line used to pass without a word, and the pack ran as if it had not been written: a
 * misspelt `wieght:` drew a uniform list, and `weighted: yes` drew the counts with the values.
 */

import { closestMatch } from '../errors/suggestions.js';
import { notUtf8 } from '../lib/plain-text.js';

import { PACK_HEADER_KEYS, type ParsedPackFile } from './parse.js';

/** What a key works on. Without one of these it does nothing. */
const WORKS_ON: Readonly<Record<string, readonly string[]>> = {
  column: ['file'],
  weight: ['file'],
  header: ['file'],
  delimiter: ['file', 'weighted'],
  inject: ['generator'],
};

const SHOWN: Readonly<Record<string, string>> = {
  file: '"file:"',
  weighted: '"weighted: true"',
  generator: '"generator:"',
};

/** `weighted:` as a flag, read the way `header:` is, or nothing when it is no flag at all. */
export function weightedFlag(value: string | undefined): boolean | undefined {
  const written = value?.toLowerCase();
  if (written === undefined || written === 'false' || written === '0') return false;
  return written === 'true' || written === '1' ? true : undefined;
}

/** The sentence for the entry, or nothing when the file is text and its whole header is read. */
export function headerFault(file: string, parsed: ParsedPackFile): string | undefined {
  const { header, strayLine } = parsed;
  if (parsed.notUtf8) return `data-pack file ${notUtf8(file)}`;
  const said = (what: string): string => `data-pack file "${file}" has ${what}`;
  if (strayLine !== undefined) return said(strayFault(strayLine));

  const weighted = weightedFlag(header['weighted']);
  if (weighted === undefined) {
    return said(`"weighted: ${header['weighted'] ?? ''}" in its header — write true or false`);
  }
  const nothing = (key: string, why: string): string =>
    said(`the header key "${key}", which does nothing ${why}`);
  const has = (key: string): boolean => (key === 'weighted' ? weighted : header[key] !== undefined);
  // A generator reads its body and nothing else; a table is read from its file.
  if (has('generator')) {
    const idle = ['file', 'weighted', 'column', 'weight', 'header', 'delimiter'].find(has);
    if (idle !== undefined) return nothing(idle, `beside ${SHOWN['generator'] ?? ''}`);
  }
  if (has('file') && weighted) return nothing('weighted', `beside ${SHOWN['file'] ?? ''}`);
  for (const [key, on] of Object.entries(WORKS_ON)) {
    if (has(key) && !on.some(has)) {
      return nothing(key, `without ${on.map((name) => SHOWN[name] ?? name).join(' or ')}`);
    }
  }
  return undefined;
}

function strayFault(line: string): string {
  const colon = line.indexOf(':');
  if (colon < 0) return `a header line that is not "key: value": "${line}"`;
  const key = line.slice(0, colon).trim();
  const near = closestMatch(key.toLowerCase(), PACK_HEADER_KEYS);
  return (
    `an unknown header key "${key}" — ` +
    (near === undefined
      ? `a pack reads ${PACK_HEADER_KEYS.join(', ')}; ` +
        'start a note with # and indent the rest of a long value'
      : `did you mean "${near}"?`)
  );
}
