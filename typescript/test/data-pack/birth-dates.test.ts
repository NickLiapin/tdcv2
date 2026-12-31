import { readdirSync, readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

import { describe, expect, it } from 'vitest';

import { TDC } from '../../src/lib/tdc.js';

/**
 * A number with a birth date inside is read back into the date by every system that takes it, so
 * the date has to be in the calendar and in the past. Each reader below is written from the
 * published structure of the number, not from the pack.
 */

/** The packs were last looked at in 2026, and a value must not depend on the day it is drawn. */
const LATEST = Date.UTC(2026, 0, 1);

interface Read {
  readonly year: number;
  readonly month: number;
  readonly day: number;
}

const n = (value: string, from: number, to: number): number => Number(value.slice(from, to));

/** The date of a number that leaves the century out: any past one will do. */
function shortYear(yy: number, month: number, day: number): Read {
  const year = [2000 + yy, 1900 + yy].find((y) => isPast({ year: y, month, day }));
  return { year: year ?? 1900 + yy, month, day };
}

function isPast({ year, month, day }: Read): boolean {
  const at = new Date(Date.UTC(year, month - 1, day));
  return (
    year >= 1900 &&
    at.getUTCMonth() === month - 1 &&
    at.getUTCDate() === day &&
    at.getTime() < LATEST
  );
}

const norwegian = (day: number, month: number) => (v: string) => ({
  year: (n(v, 6, 9) < 500 ? 1900 : 2000) + n(v, 4, 6),
  month: n(v, 2, 4) - month,
  day: n(v, 0, 2) - day,
});

const mexican = (v: string): Read => {
  const date = v.slice(-9, -3);
  return shortYear(n(date, 0, 2), n(date, 2, 4), n(date, 4, 6));
};

/** 3 and 4 stand for the 1900s, 5 and 6 for the 2000s; anything else is another century. */
const soviet = (digit: string | undefined): number =>
  new Map([
    ['3', 1900],
    ['4', 1900],
    ['5', 2000],
    ['6', 2000],
  ]).get(digit ?? '') ?? NaN;

const READERS: Readonly<Record<string, (value: string) => Read>> = {
  // The century is added to the month: 20 for the 2000s, 40 for the 2100s.
  'poland.docs.pesel': (v) => ({
    year: 1900 + Math.floor(n(v, 2, 4) / 20) * 100 + n(v, 0, 2),
    month: n(v, 2, 4) % 20,
    day: n(v, 4, 6),
  }),
  'norway.docs.fodselsnummer': norwegian(0, 0),
  'norway.docs.dnummer': norwegian(40, 0),
  'norway.docs.testFodselsnummer': norwegian(0, 80),
  'kazakhstan.docs.iin': (v) => ({
    year: soviet(v[6]) + n(v, 0, 2),
    month: n(v, 2, 4),
    day: n(v, 4, 6),
  }),
  'kyrgyzstan.docs.inn': (v) => ({ year: n(v, 5, 9), month: n(v, 3, 5), day: n(v, 1, 3) }),
  'belarus.docs.personalNumber': (v) => ({
    year: soviet(v[0]) + n(v, 5, 7),
    month: n(v, 3, 5),
    day: n(v, 1, 3),
  }),
  // 10 is added to the day of a man and 50 to that of a woman; June is 14, or 34 since 2000.
  'armenia.docs.psn': (v) => {
    const code = n(v, 2, 4);
    const month = code > 20 ? code - 20 : code;
    const day = n(v, 0, 2);
    return {
      year: (code > 20 ? 2000 : 1900) + n(v, 4, 6),
      month: month === 14 ? 6 : month === 6 ? NaN : month,
      day: day > 50 ? day - 50 : day - 10,
    };
  },
  // The nine digits as they stand are the form for people born before 2000.
  'belgium.docs.nationalRegister': (v) => ({
    year: 1900 + n(v, 0, 2),
    month: n(v, 2, 4),
    day: n(v, 4, 6),
  }),
  'denmark.docs.cpr': (v) => {
    const yy = n(v, 4, 6);
    const seventh = n(v, 7, 8);
    const modern = seventh > 3 && yy <= (seventh === 4 || seventh === 9 ? 36 : 57);
    const old = seventh < 5 || seventh === 9 ? 1900 : 1800;
    return { year: (modern ? 2000 : old) + yy, month: n(v, 2, 4), day: n(v, 0, 2) };
  },
  // These three hold less than a full date; the rest is filled in.
  'rwanda.docs.idCard': (v) => ({ year: n(v, 1, 5), month: 1, day: 1 }),
  'qatar.docs.qid': (v) => ({
    year: (v.startsWith('2') ? 1900 : 2000) + n(v, 1, 3),
    month: 1,
    day: 1,
  }),
  'bahrain.docs.cpr': (v) => shortYear(n(v, 0, 2), n(v, 2, 4), 1),
  'mexico.tax.rfc': mexican,
  'mexico.tax.rfc_person': mexican,
  'mexico.tax.rfc_org': mexican,
};

/** What the rest of the number must look like, where no other test says it. */
const SHAPES: Readonly<Record<string, RegExp>> = {
  'kyrgyzstan.docs.inn': /^[12]\d{8}[015]\d{4}$/,
  'belarus.docs.personalNumber': /^[3-6]\d{6}[ABCEHKM]\d{3}(PB|BA|BI)\d$/,
  'rwanda.docs.idCard': /^1\d{4}[78]\d{10}$/,
  'qatar.docs.qid': /^[23]\d{10}$/,
  'bahrain.docs.cpr': /^\d{9}$/,
  'belgium.docs.nationalRegister': /^\d{6}(?!000|999)\d{5}$/,
  'denmark.docs.cpr': /^\d{6}-(?!0000)\d{4}$/,
};

function drawn(address: string): string[] {
  return new TDC({
    configString:
      `<tdc><env count="1500" seed="a"><sequence name="V">` +
      `<gen type="template" value="${address}"/></sequence></env>` +
      `<block><line><data>\${{V}}</data></line></block></tdc>`,
  })
    .toString()
    .trimEnd()
    .split('\n');
}

describe('the birth date inside a number', () => {
  it.each(Object.keys(READERS))('%s is a day that has been', (address) => {
    const read = READERS[address];
    const shape = SHAPES[address] ?? /./;
    const wrong = drawn(address).filter((v) => !shape.test(v) || !read || !isPast(read(v)));
    expect(wrong.slice(0, 10)).toEqual([]);
  });
});

describe('the date a pack draws', () => {
  const countries = resolve(
    dirname(fileURLToPath(import.meta.url)),
    '../../../data/packs/countries',
  );
  const dated = readdirSync(countries, { recursive: true, encoding: 'utf8' })
    .filter((file) => file.endsWith('.txt'))
    .flatMap((file) => {
      const text = readFileSync(resolve(countries, file), 'utf8');
      return [
        ...text.matchAll(/<sequence name="(\w+)"><gen type="date" from="[\d-]+" to="([\d-]+)"/g),
      ].map(([, name, to]) => ({ file, name, to: to ?? '' }));
    });

  it('ends in the past, unless it is the day a document expires', () => {
    expect(dated.length).toBeGreaterThan(50);
    const future = dated.filter(
      ({ file, name, to }) =>
        name !== 'expiry' && !file.includes('calendar') && Date.parse(to) >= Date.UTC(2026, 11, 1),
    );
    expect(future).toEqual([]);
  });
});
