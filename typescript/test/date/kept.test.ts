/** The date behind a cell and how much of it the cell prints, in one number. */

import { describe, expect, it } from 'vitest';

import { parseDateTimeStrict } from '../../src/date/index.js';
import { asPrinted, drawnDate, keepDate, partsOf } from '../../src/date/kept.js';

const at = (iso: string) => parseDateTimeStrict(iso).value;

describe('a kept date', () => {
  it.each(['0001-01-01', '1969-12-31T23:59:59.999', '1970-01-01', '9999-12-31T23:59:59.999'])(
    'gives back %s whole, whatever the cell prints',
    (iso) => {
      for (let parts = 0; parts < 8; parts += 1) {
        expect(drawnDate(keepDate(at(iso), parts))).toEqual(at(iso));
      }
    },
  );

  it('as printed, starts every part the cell leaves out', () => {
    const printed = (format: string): unknown => {
      const kept = asPrinted(keepDate(at('1969-12-31T23:59:59.999'), partsOf(format)));
      return kept === undefined ? undefined : drawnDate(kept);
    };
    expect(printed('YYYY')).toEqual(at('1969-01-01'));
    expect(printed('MM/YYYY')).toEqual(at('1969-12-01'));
    expect(printed('DD.MM.YYYY')).toEqual(at('1969-12-31'));
    expect(printed('DD.MM.YYYY HH:mm')).toEqual(at('1969-12-31T23:59'));
    expect(printed('DD.MM')).toBeUndefined();
  });

  it('without a format is the default one, a whole day', () => {
    expect(partsOf(undefined)).toBe(3);
    expect(partsOf('  ')).toBe(3);
  });
});
