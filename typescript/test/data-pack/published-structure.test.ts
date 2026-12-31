import { describe, expect, it } from 'vitest';

import { TDC } from '../../src/lib/tdc.js';

/** Numbers whose published structure says more than a check digit can. */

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

describe('a number has the structure its authority published', () => {
  it('italy.tax.vat: digits 8 to 10 are an office that issues numbers', () => {
    const office = /^IT(?!0000000)\d{7}(00[1-9]|0[1-9]\d|100|120|121|888|999)\d$/;
    expect(drawn('italy.tax.vat').filter((v) => !office.test(v))).toEqual([]);
  });

  it.each(['new_zealand.docs.ird', 'new_zealand.docs.irdFormatted', 'new_zealand.tax.gst'])(
    '%s: the whole number is inside the limits of Inland Revenue',
    (address) => {
      const outside = drawn(address).filter((v) => {
        const n = Number(v.replaceAll('-', ''));
        return !(n >= 10_000_000 && n <= 150_000_000);
      });
      expect(outside).toEqual([]);
    },
  );

  it('common.book.isbn13: after 979 comes a group given to books, never 0', () => {
    const book = /^(978\d{10}|979(8|1[0-3])\d+)$/;
    expect(drawn('common.book.isbn13').filter((v) => !book.test(v) || v.length !== 13)).toEqual([]);
  });

  it('finland.vehicle.plate: the number is 1 to 999', () => {
    const plate = /^[A-Z]{3}-[1-9]\d{0,2}$/;
    expect(drawn('finland.vehicle.plate').filter((v) => !plate.test(v))).toEqual([]);
  });

  it('vietnam.geo.postalCode: five digits that begin with the code of a province', () => {
    const province =
      /^(0[1-8]|1[0-8]|2[0-6]|3[0-6]|4\d|5[0-79]|6[0-7]|7[0-8]|8[0-7]|9[0-24-8])\d{3}$/;
    expect(drawn('vietnam.geo.postalCode').filter((v) => !province.test(v))).toEqual([]);
  });
});
