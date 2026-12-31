import { existsSync, readdirSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

import { describe, expect, it } from 'vitest';

import { TDC } from '../../src/lib/tdc.js';

/**
 * Every `<country>.finance.iban` against the structure the IBAN registry (ISO 13616, kept by SWIFT)
 * publishes for that country. The two check digits say nothing about it: they are right for any
 * letters and digits, so a pack that drew digits where the bank code is letters passed every test
 * that looked at the check alone.
 *
 * Written as the registry writes it: a length and `n` for digits, `a` for capital letters, `c` for
 * either.
 */
const BBAN: Readonly<Record<string, readonly [code: string, structure: string]>> = {
  albania: ['AL', '8n16c'],
  angola: ['AO', '21n'],
  austria: ['AT', '16n'],
  azerbaijan: ['AZ', '4a20c'],
  bahrain: ['BH', '4a14c'],
  belarus: ['BY', '4c4n16c'],
  belgium: ['BE', '12n'],
  bosnia_and_herzegovina: ['BA', '16n'],
  brazil: ['BR', '23n1a1c'],
  bulgaria: ['BG', '4a6n8c'],
  cape_verde: ['CV', '21n'],
  comoros: ['KM', '23n'],
  costa_rica: ['CR', '18n'],
  croatia: ['HR', '17n'],
  cyprus: ['CY', '8n16c'],
  czechia: ['CZ', '20n'],
  denmark: ['DK', '14n'],
  east_timor: ['TL', '19n'],
  egypt: ['EG', '25n'],
  estonia: ['EE', '16n'],
  finland: ['FI', '14n'],
  france: ['FR', '10n11c2n'],
  georgia: ['GE', '2a16n'],
  germany: ['DE', '18n'],
  greece: ['GR', '7n16c'],
  guinea_bissau: ['GW', '2c19n'],
  hungary: ['HU', '24n'],
  iceland: ['IS', '22n'],
  iran: ['IR', '22n'],
  iraq: ['IQ', '4a15n'],
  ireland: ['IE', '4a14n'],
  israel: ['IL', '19n'],
  italy: ['IT', '1a10n12c'],
  jordan: ['JO', '4a4n18c'],
  kazakhstan: ['KZ', '3n13c'],
  kuwait: ['KW', '4a22c'],
  latvia: ['LV', '4a13c'],
  lebanon: ['LB', '4n20c'],
  libya: ['LY', '21n'],
  liechtenstein: ['LI', '5n12c'],
  lithuania: ['LT', '16n'],
  luxembourg: ['LU', '3n13c'],
  malta: ['MT', '4a5n18c'],
  mauritania: ['MR', '23n'],
  moldova: ['MD', '20c'],
  monaco: ['MC', '10n11c2n'],
  mongolia: ['MN', '16n'],
  mozambique: ['MZ', '21n'],
  netherlands: ['NL', '4a10n'],
  nicaragua: ['NI', '4a20n'],
  north_macedonia: ['MK', '3n10c2n'],
  norway: ['NO', '11n'],
  pakistan: ['PK', '4a16c'],
  palestine: ['PS', '4a21c'],
  poland: ['PL', '24n'],
  portugal: ['PT', '21n'],
  qatar: ['QA', '4a21c'],
  romania: ['RO', '4a16c'],
  san_marino: ['SM', '1a10n12c'],
  sao_tome_and_principe: ['ST', '21n'],
  saudi_arabia: ['SA', '2n18c'],
  serbia: ['RS', '18n'],
  slovakia: ['SK', '20n'],
  slovenia: ['SI', '15n'],
  somalia: ['SO', '19n'],
  spain: ['ES', '20n'],
  sudan: ['SD', '14n'],
  sweden: ['SE', '20n'],
  switzerland: ['CH', '5n12c'],
  tunisia: ['TN', '20n'],
  turkey: ['TR', '6n16c'],
  uae: ['AE', '19n'],
  ukraine: ['UA', '6n19c'],
  united_kingdom: ['GB', '4a14n'],
  vatican_city: ['VA', '18n'],
};

const COUNTRIES = resolve(dirname(fileURLToPath(import.meta.url)), '../../../data/packs/countries');
const CLASS = { n: '[0-9]', a: '[A-Z]', c: '[A-Z0-9]' } as const;

function shape(code: string, structure: string): RegExp {
  const parts = [...structure.matchAll(/(\d+)([nac])/g)].map(
    ([, length, kind]) => `${CLASS[kind as keyof typeof CLASS]}{${String(length)}}`,
  );
  return new RegExp(`^${code}[0-9]{2}${parts.join('')}$`);
}

function mod97(iban: string): number {
  let r = 0;
  for (const ch of iban.slice(4) + iban.slice(0, 4)) {
    for (const d of String(parseInt(ch, 36))) r = (r * 10 + Number(d)) % 97;
  }
  return r;
}

const withIban = readdirSync(COUNTRIES).filter((c) =>
  existsSync(resolve(COUNTRIES, c, 'finance/iban.txt')),
);

describe('the IBAN of every country', () => {
  it('has its structure in the table', () => {
    expect(withIban).toEqual(Object.keys(BBAN).sort());
  });

  it.each(withIban)('%s', (country) => {
    const [code, structure] = BBAN[country] ?? ['', ''];
    const values = new TDC({
      configString:
        `<tdc><env count="200" seed="a"><sequence name="V"><gen type="template"` +
        ` value="${country}.finance.iban"/></sequence></env><block><line>` +
        '<data>${{V}}</data></line></block></tdc>',
    })
      .toString()
      .trim()
      .split('\n');
    const form = shape(code, structure);
    expect(values.filter((v) => !form.test(v))).toEqual([]);
    expect(values.filter((v) => mod97(v) !== 1)).toEqual([]);
  });
});
