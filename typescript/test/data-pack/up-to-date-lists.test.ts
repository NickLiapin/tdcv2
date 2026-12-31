import { readFileSync, readdirSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

import { describe, expect, it } from 'vitest';

/** Lists that a law or a standard changed, so that an edit cannot bring the old state back. */

const packs = resolve(dirname(fileURLToPath(import.meta.url)), '../../../data/packs');

const values = (file: string): string[] =>
  (readFileSync(join(packs, file), 'utf8').split('\n---\n')[1] ?? '').trim().split('\n');

describe('lists that changed', () => {
  it.each([
    ['angola/geo/province', 21, 'Icolo e Bengo', 'Cuando Cubango'],
    ['burkina_faso/geo/region', 17, 'Kadiogo', 'Hauts-Bassins'],
    ['burundi/geo/province', 5, 'Butanyerera', 'Ngozi'],
    ['congo/geo/region', 15, 'Nkéni-Alima', undefined],
    ['iraq/geo/region', 19, 'حلبجة', undefined],
    ['mali/geo/region', 20, 'Bougouni', undefined],
    ['estonia/geo/countyCode', 15, 'EE-45', 'EE-44'],
    ['denmark/holiday', 14, 'Grundlovsdag', 'Store bededag'],
  ])('%s has %i entries', (file, count, present, gone) => {
    const list = values(`countries/${file}.txt`);
    expect(new Set(list).size).toBe(count);
    expect(list).toHaveLength(count);
    expect(list).toContain(present);
    if (gone !== undefined) expect(list).not.toContain(gone);
  });

  it('the Estonian codes line up with the counties', () => {
    const counties = values('countries/estonia/geo/county.txt');
    const codes = values('countries/estonia/geo/countyCode.txt');
    expect(codes).toHaveLength(counties.length);
    expect(codes[counties.indexOf('Lääne maakond')]).toBe('EE-56');
    expect(codes[counties.indexOf('Võru maakond')]).toBe('EE-87');
  });

  it('no country is given a currency code that ISO 4217 has withdrawn', () => {
    const withdrawn = /^(ANG|BGN|BYR|CUC|EEK|HRK|LTL|LVL|MRO|SKK|SLL|STD|VEB|VEF|ZMK|ZWD|ZWL|ZWR)$/;
    const found = readdirSync(packs, { recursive: true, encoding: 'utf8' })
      .filter((f) => f.includes('currencyCodeByCountry') && f.endsWith('.txt'))
      .filter((f) => values(f).some((v) => withdrawn.test(v)));
    expect(found).toEqual([]);
  });
});
