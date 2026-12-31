import { readFileSync, readdirSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

import { describe, expect, it } from 'vitest';

/** Slips that a reader of a list does not see and a user of its values does. */

const packs = resolve(dirname(fileURLToPath(import.meta.url)), '../../../data/packs');

interface Pack {
  readonly file: string;
  readonly header: string;
  /** The values of a plain list; empty for a generator. */
  readonly values: readonly string[];
}

const all: readonly Pack[] = readdirSync(packs, { recursive: true, encoding: 'utf8' })
  .filter((f) => f.endsWith('.txt'))
  .map((f) => {
    const file = f.replaceAll('\\', '/');
    const [header = '', ...rest] = readFileSync(join(packs, f), 'utf8').split('\n---\n');
    const body = rest.join('\n---\n');
    const values = /<(gen|data|sequence)\b/.test(body) ? [] : body.split('\n').filter(Boolean);
    return { file, header, values };
  });

const isLocale = (file: string): boolean => !/^(common|countries)\//.test(file);

describe('the lists of the data packs', () => {
  it('no word mixes Latin letters with Cyrillic or Greek ones', () => {
    const mixed =
      /\p{Script=Latin}[\p{Script=Cyrillic}\p{Script=Greek}]|[\p{Script=Cyrillic}\p{Script=Greek}]\p{Script=Latin}/u;
    const found = all.flatMap(({ file, values }) =>
      values.filter((v) => mixed.test(v)).map((v) => `${file}: ${v}`),
    );
    expect(found).toEqual([]);
  });

  // A list of a country may repeat a value on purpose: two districts share a name, or a list lines
  // up with another one row for row. A list of a language has no such reason.
  it('no list of a language holds a value twice', () => {
    const found = all
      .filter(({ file, values }) => isLocale(file) && new Set(values).size < values.length)
      .map(({ file }) => file);
    expect(found).toEqual([]);
  });

  it('a header names the locale whose folder the file is in', () => {
    const found = all
      .filter(({ file }) => isLocale(file))
      .filter(({ file, header }) => {
        const locale = /^locale: *(\S+)/m.exec(header)?.[1];
        return locale !== undefined && locale !== file.split('/')[0];
      })
      .map(({ file }) => file);
    expect(found).toEqual([]);
  });
});
