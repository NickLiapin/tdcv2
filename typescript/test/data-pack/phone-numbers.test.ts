import { existsSync, readdirSync, readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

import { type CountryCode, parsePhoneNumberFromString } from 'libphonenumber-js/max';
import { describe, expect, it } from 'vitest';

import { TDC } from '../../src/lib/tdc.js';

/**
 * Every phone generator of the country packs against libphonenumber, the numbering plans most
 * software checks a phone number with. A number of the right shape is not enough: the opening
 * digits have to be ones the country has given out, or a contact form refuses the value.
 *
 * The library is a development dependency and only this test uses it. When an update of it closes
 * a range, the test names the pack and shows the numbers.
 */
const COUNTRIES = resolve(dirname(fileURLToPath(import.meta.url)), '../../../data/packs/countries');

/** Ranges kept for films and other fiction. They reach nobody and are not valid on purpose. */
const FICTION: Readonly<Record<string, RegExp>> = {
  'france.phone': /^\+3363998\d{4}$/,
  'united_kingdom.phone': /^\+447700900\d{3}$/,
};

/** US area codes in service that the library does not know yet. */
const NEW_US_AREAS = /^\+1(357|436|457|465|471|483|621|624|679|729|837|861|924)55501\d{2}$/;

/** The generators that write a number the way it is written at home. */
const NATIONAL: Readonly<Record<string, CountryCode>> = {
  'azerbaijan.phoneNational': 'AZ',
  'bhutan.phoneNational': 'BT',
  'estonia.phoneNational': 'EE',
  'ghana.phoneNational': 'GH',
  'japan.phoneLandline': 'JP',
  'latvia.phoneNational': 'LV',
  'luxembourg.phoneLandline': 'LU',
  'luxembourg.phoneNational': 'LU',
  'maldives.phoneNational': 'MV',
  'nigeria.phoneNational': 'NG',
  'norway.phoneNational': 'NO',
  'turkmenistan.phoneNational': 'TM',
  'uzbekistan.phoneNational': 'UZ',
};

const COUNT = 1500;

const generators = readdirSync(COUNTRIES)
  .flatMap((country) =>
    ['phone', 'phoneLandline', 'phoneNational', 'telecom/landline'].map((name) => ({
      country,
      name,
    })),
  )
  .filter(({ country, name }) => {
    const file = resolve(COUNTRIES, country, `${name}.txt`);
    return existsSync(file) && /^generator: tdc$/m.test(readFileSync(file, 'utf8'));
  })
  .map(({ country, name }) => `${country}.${name.replace('/', '.')}`);

/** The kind of number a pack promises, where it promises one: "… mobile number in E.164 form". */
const ONE_KIND = new Map(
  generators.flatMap((path): [string, readonly string[]][] => {
    if (/landline$/i.test(path)) return [[path, ['FIXED_LINE', 'FIXED_LINE_OR_MOBILE']]];
    const text = readFileSync(resolve(COUNTRIES, `${path.replaceAll('.', '/')}.txt`), 'utf8');
    return /^description: [^.]*?mobile (phone|number)\b[^.]*? in [a-z ]*E\.164/im.test(text)
      ? [[path, ['MOBILE', 'FIXED_LINE_OR_MOBILE']]]
      : [];
  }),
);

/** All of them in one config: one run instead of two hundred. */
function drawn(): Map<string, string[]> {
  const sequences = generators.map(
    (path, i) => `<sequence name="V${String(i)}"><gen type="template" value="${path}"/></sequence>`,
  );
  const fields = generators.map((_, i) => `\${{V${String(i)}}}`).join('\t');
  const lines = new TDC({
    configString:
      `<tdc><env count="${String(COUNT)}" seed="a">${sequences.join('')}</env>` +
      `<block><line><data>${fields}</data></line></block></tdc>`,
  })
    .toString()
    .trimEnd()
    .split('\n')
    .map((line) => line.split('\t'));
  return new Map(generators.map((path, i) => [path, lines.map((cells) => cells[i] ?? '')]));
}

function accepted(path: string, value: string): boolean {
  const fiction = FICTION[path];
  if (fiction) return fiction.test(value);
  if (path === 'usa.phone' && NEW_US_AREAS.test(value)) return true;
  const number = parsePhoneNumberFromString(value, NATIONAL[path]);
  if (number?.isValid() !== true) return false;
  return ONE_KIND.get(path)?.includes(number.getType() ?? '') ?? true;
}

describe('the phone numbers of every country', () => {
  it('knows the kind most packs promise', () => {
    expect(ONE_KIND.size).toBeGreaterThan(120);
  });

  const values = drawn();

  it('covers every country pack', () => {
    expect(generators.filter((path) => path.endsWith('.phone')).length).toBeGreaterThan(190);
  });

  it.each(generators)('%s', (path) => {
    const refused = (values.get(path) ?? ['']).filter((value) => !accepted(path, value));
    expect(refused.slice(0, 10)).toEqual([]);
  });
});
