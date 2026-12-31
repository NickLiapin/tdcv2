import { describe, expect, it } from 'vitest';

import { TDC } from '../../src/lib/tdc.js';

/**
 * Many countries keep the check digits of their old account number inside the IBAN. A bank at home
 * checks those too, so an IBAN that only passes mod 97 is refused there.
 *
 * Each rule is written from its published description and never from the pack, and has to accept
 * the sample the SWIFT registry prints for the country.
 */

const weighted = (digits: string, weights: readonly number[]): number =>
  weights.reduce((acc, w, i) => acc + w * Number(digits[i]), 0);

function mod97(digits: string): number {
  let r = 0;
  for (const d of digits) r = (r * 10 + Number(d)) % 97;
  return r;
}

/** ISO 7064 MOD 97-10 over the whole national part. */
const iso97 = (bban: string): boolean => mod97(bban) === 1;

/** ISO 7064 MOD 11,10. */
function iso11and10(digits: string): boolean {
  let p = 10;
  for (const d of digits.slice(0, -1)) p = (((p + Number(d)) % 10 || 10) * 2) % 11;
  return (p + Number(digits.slice(-1))) % 10 === 1;
}

function luhn(digits: string): boolean {
  const total = digits
    .split('')
    .reverse()
    .reduce((acc, c, i) => {
      const d = Number(c) * (i % 2 === 1 ? 2 : 1);
      return acc + (d > 9 ? d - 9 : d);
    }, 0);
  return total % 10 === 0;
}

/** The French key: letters become digits, A = 1 to I = 9, J = 1 to R = 9, S = 2 to Z = 9. */
const rib = (bban: string): boolean =>
  mod97(
    bban.replace(/[A-Z]/g, (c) => String(((parseInt(c, 36) - 10 + (c >= 'S' ? 1 : 0)) % 9) + 1)),
  ) === 0;

/** The Italian CIN: one table for odd places, another for even ones, and a letter as the sum. */
function cin(bban: string): boolean {
  const odd = [
    1, 0, 5, 7, 9, 13, 15, 17, 19, 21, 2, 4, 18, 20, 11, 3, 6, 8, 12, 14, 16, 10, 22, 25, 24, 23,
  ];
  let total = 0;
  for (let i = 1; i < bban.length; i++) {
    const c = bban.charAt(i);
    const value = /\d/.test(c) ? Number(c) : parseInt(c, 36) - 10;
    total += i % 2 === 1 ? (odd[value] ?? NaN) : value;
  }
  return String.fromCharCode(65 + (total % 26)) === bban[0];
}

function spanish(bban: string): boolean {
  const digit = (ten: string): number => {
    const r = 11 - (weighted(ten, [1, 2, 4, 8, 5, 10, 9, 7, 3, 6]) % 11);
    return r === 11 ? 0 : r === 10 ? 1 : r;
  };
  return (
    digit(`00${bban.slice(0, 8)}`) === Number(bban[8]) && digit(bban.slice(10)) === Number(bban[9])
  );
}

const czech = (bban: string): boolean =>
  weighted(bban.slice(4, 10), [10, 5, 8, 4, 2, 1]) % 11 === 0 &&
  weighted(bban.slice(10), [6, 3, 7, 9, 10, 5, 8, 4, 2, 1]) % 11 === 0;

const HUNGARIAN = [9, 7, 3, 1, 9, 7, 3, 1, 9, 7, 3, 1, 9, 7, 3, 1];

interface Rule {
  readonly holds: (bban: string) => boolean;
  readonly sample: string;
}

const RULES: Readonly<Record<string, Rule>> = {
  albania: {
    holds: (b) => weighted(b, [9, 7, 3, 1, 9, 7, 3, 1]) % 10 === 0,
    sample: 'AL47212110090000000235698741',
  },
  angola: { holds: iso97, sample: 'AO06004400006729503010102' },
  belgium: {
    holds: (b) => (mod97(b.slice(0, 10)) || 97) === Number(b.slice(10)),
    sample: 'BE68539007547034',
  },
  bosnia_and_herzegovina: { holds: iso97, sample: 'BA391290079401028494' },
  cape_verde: { holds: iso97, sample: 'CV64000300004547069110176' },
  comoros: { holds: rib, sample: 'KM4600005000010010904400137' },
  croatia: {
    holds: (b) => iso11and10(b.slice(0, 7)) && iso11and10(b.slice(7)),
    sample: 'HR1210010051863000160',
  },
  czechia: { holds: czech, sample: 'CZ6508000000192000145399' },
  east_timor: { holds: iso97, sample: 'TL380080012345678910157' },
  estonia: {
    holds: (b) => weighted(b.slice(2), [7, 1, 3, 7, 1, 3, 7, 1, 3, 7, 1, 3, 7, 1]) % 10 === 0,
    sample: 'EE382200221020145685',
  },
  finland: { holds: luhn, sample: 'FI2112345600000785' },
  france: { holds: rib, sample: 'FR1420041010050500013M02606' },
  hungary: {
    holds: (b) =>
      weighted(b, HUNGARIAN.slice(0, 8)) % 10 === 0 && weighted(b.slice(8), HUNGARIAN) % 10 === 0,
    sample: 'HU42117730161111101800000000',
  },
  iceland: {
    holds: (b) => weighted(b.slice(12), [3, 2, 7, 6, 5, 4, 3, 2, 1]) % 11 === 0,
    sample: 'IS140159260076545510730339',
  },
  italy: { holds: cin, sample: 'IT60X0542811101000000123456' },
  mauritania: { holds: rib, sample: 'MR1300020001010000123456753' },
  monaco: { holds: rib, sample: 'MC5811222000010123456789030' },
  mozambique: { holds: iso97, sample: 'MZ59000100000011834194157' },
  north_macedonia: { holds: iso97, sample: 'MK07250120000058984' },
  norway: {
    holds: (b) => weighted(b, [5, 4, 3, 2, 7, 6, 5, 4, 3, 2, 1]) % 11 === 0,
    sample: 'NO9386011117947',
  },
  poland: {
    holds: (b) => weighted(b, [3, 9, 7, 1, 3, 9, 7, 1]) % 10 === 0,
    sample: 'PL61109010140000071219812874',
  },
  portugal: { holds: iso97, sample: 'PT50000201231234567890154' },
  san_marino: { holds: cin, sample: 'SM86U0322509800000000270100' },
  sao_tome_and_principe: { holds: iso97, sample: 'ST23000100010051845310146' },
  serbia: { holds: iso97, sample: 'RS35260005601001611379' },
  slovakia: { holds: czech, sample: 'SK3112000000198742637541' },
  slovenia: { holds: iso97, sample: 'SI56263300012039086' },
  spain: { holds: spanish, sample: 'ES9121000418450200051332' },
  tunisia: { holds: rib, sample: 'TN5910006035183598478831' },
};

function drawn(country: string): string[] {
  return new TDC({
    configString:
      `<tdc><env count="500" seed="a"><sequence name="V">` +
      `<gen type="template" value="${country}.finance.iban"/></sequence></env>` +
      `<block><line><data>\${{V}}</data></line></block></tdc>`,
  })
    .toString()
    .trimEnd()
    .split('\n');
}

describe('the national check digits inside an IBAN', () => {
  for (const [country, { holds, sample }] of Object.entries(RULES)) {
    it(country, () => {
      expect(holds(sample.slice(4))).toBe(true);
      expect(drawn(country).filter((iban) => !holds(iban.slice(4)))).toEqual([]);
    });
  }
});
