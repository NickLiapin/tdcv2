/**
 * `missing=` and `anomaly=` on a column that is LAID OUT rather than drawn a row at a time.
 *
 * The streaming engines take both draws off the column's dedicated `#miss` and `#anom`
 * streams, keyed by the row, for every column they build whole: a pack, a file, a share
 * declared inside a pack body, a number's length groups, a walk in order. The in-memory
 * engine keyed them for the inline types only (text, counters, timeseries, pattern) and
 * drew the rest off the column's running PRNG, so one seed blanked and spiked DIFFERENT
 * rows depending on the engine — measured on a pack body at 300 rows: 112 rows apart.
 *
 * `anomaly_flag` is checked beside them because it is decided separately from the value on
 * the streaming engines, and a flag that reads another draw than the spike it describes is
 * exactly the disagreement these columns exist to prevent.
 */

import { mkdtempSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

import { describe, expect, it } from 'vitest';

import { TDC } from '../../src/lib/tdc.js';

const NOW = Date.parse('2026-07-23T00:00:00Z');

const DIR = mkdtempSync(join(tmpdir(), 'tdc-keyed-modifiers-'));
writeFileSync(join(DIR, 'codes.txt'), '101\n202\n303\n404\n505\n');
writeFileSync(join(DIR, 'cities.csv'), 'city,pop,code\nAvon,10,11\nBrent,30,22\nCora,60,33\n');
writeFileSync(join(DIR, 'ages.txt'), '34\n41\n29\n55\n62\n18\n47\n');

/** Every engine's text for one config, in engine order. */
function onEveryEngine(config: string): string[] {
  return ([1, 2, 3] as const).map((engine) =>
    new TDC({ configString: config, engine, dataPaths: [DIR], now: NOW }).toString(),
  );
}

function rowsOf(text: string): string[][] {
  return text
    .split('\n')
    .filter((line) => line !== '')
    .map((line) => line.split('|'));
}

/**
 * One column of each shape the streaming engines lay out whole. Every one of these values is
 * a number, so `anomaly=` really spikes it and the flag has something to describe.
 */
const LAID_OUT: Readonly<Record<string, string>> = {
  'a pack whose body declares a share': 'type="template" value="iceland.finance.bankCode"',
  'a weighted pack': 'type="template" value="usa.phoneAreaCode"',
  'number length groups': 'type="number" length="2,4" percent="50,50"',
  'a date walked in order':
    'type="date" from="2020-01-01" to="2021-01-01" format="YYYYMMDD" order="sequential"',
  'a plain file': 'type="file" src="codes.txt"',
  'a weighted file': 'type="file" src="cities.csv" column="code" weight="pop"',
  'a quantile read swept exactly': 'type="file" src="ages.txt" read="quantile" sample="exact"',
  'a file row link': 'type="file" src="cities.csv" column="code" row="K"',
};

const MODIFIERS = 'missing="0.3" anomaly="0.3" anomaly_factor="10" anomaly_flag="F"';

describe('missing= and anomaly= on a column laid out whole', () => {
  for (const [shape, gen] of Object.entries(LAID_OUT)) {
    it(`blank and spike the same rows on every engine: ${shape}`, () => {
      const config =
        `<tdc><env count="400" seed="keyed-${shape}" local="en">` +
        `<sequence name="V"><gen ${gen} ${MODIFIERS}/></sequence>` +
        `</env><block><line><data>\${{V}}|\${{F}}</data></line></block></tdc>`;
      const [one, two, three] = onEveryEngine(config);
      expect(two, 'engine 2').toBe(one);
      expect(three, 'engine 3').toBe(one);
      // Both modifiers really fired, so the agreement above is about something — and
      // `missing=` fired ONCE: blanking twice, off two streams, leaves about half the rows
      // empty instead of the 30% asked for.
      const rows = rowsOf(one ?? '');
      const blank = rows.filter(([v]) => v === '').length / rows.length;
      expect(blank).toBeGreaterThan(0.2);
      expect(blank).toBeLessThan(0.4);
      expect(rows.some(([, f]) => f === 'true')).toBe(true);
      // A blanked cell has no spike left to label.
      for (const [value, flag] of rows) if (value === '') expect(flag).toBe('false');
    });
  }

  it('blank the same rows of a pack body of words on every engine', () => {
    // The shape the defect was first seen on: a full-name pack, whose body draws from
    // weighted lists. Words cannot spike, so this one is about `missing=` alone.
    const config =
      `<tdc><env count="200" seed="keyed-names" local="bg">` +
      `<sequence name="V"><gen type="template" value="person.male.fullName" missing="0.3"/></sequence>` +
      `</env><block><line><data>[\${{V}}]</data></line></block></tdc>`;
    const [one, two, three] = onEveryEngine(config);
    expect(two, 'engine 2').toBe(one);
    expect(three, 'engine 3').toBe(one);
    expect(one).toContain('[]');
  });
});

describe('anomaly_flag beside missing_when=', () => {
  // The streaming engines decide the flag of a drawn generator in a one-row build of its
  // own. That build was not told which row it was, so a `missing_when=` reading another
  // column read row 0 for every row: the flag said `true` beside cells the value build had
  // blanked, and `false` beside spikes the condition never reached.
  const config =
    `<tdc><env count="400" seed="flag-when" local="en">` +
    `<sequence name="C"><gen type="text" value="a,b"/></sequence>` +
    `<sequence name="V"><gen type="regex" value="[1-9][0-9]{2}" anomaly="0.3" anomaly_factor="10" anomaly_flag="F" missing="0.5" missing_when="C == a"/></sequence>` +
    `</env><block><line><data>\${{C}}|\${{V}}|\${{F}}</data></line></block></tdc>`;

  it('gives every engine the same flags', () => {
    const [one, two, three] = onEveryEngine(config);
    expect(two, 'engine 2').toBe(one);
    expect(three, 'engine 3').toBe(one);
  });

  it('never flags a blanked cell, and flags spikes on both sides of the condition', () => {
    for (const text of onEveryEngine(config)) {
      const rows = rowsOf(text);
      for (const [, value, flag] of rows) if (value === '') expect(flag).toBe('false');
      expect(rows.some(([c, , f]) => c === 'a' && f === 'true')).toBe(true);
      expect(rows.some(([c, , f]) => c === 'b' && f === 'true')).toBe(true);
    }
  });
});

describe('repeat= on number length groups', () => {
  // The streaming engines took the length-group road before they looked at `repeat=`, so the
  // attribute rode into the one-row build of the digits and every element of a row came out
  // of the one length group the row was dealt. Each element is now drawn on its own `#e{k}`
  // stream, as for any other number, which is what the in-memory engine always did.
  it('repeats on every engine, the same rows on each', () => {
    const config =
      `<tdc><env count="60" seed="length-repeat" local="en">` +
      `<sequence name="V"><gen type="number" length="2,4" percent="50,50" repeat="1..3" separator=";"/></sequence>` +
      `</env><block><line><data>\${{V}}</data></line></block></tdc>`;
    const [one, two, three] = onEveryEngine(config);
    expect(two, 'engine 2').toBe(one);
    expect(three, 'engine 3').toBe(one);
    const lengths = new Set(rowsOf(one ?? '').map(([v]) => (v ?? '').split(';').length));
    expect([...lengths].sort()).toEqual([1, 2, 3]);
  });
});

describe('anomaly_flag on a repeating listed column', () => {
  // A drawn repeat has always labelled each element: the flag is a list parallel to the
  // values, so it says WHICH element was spiked. A listed one — a text list, a pack, a
  // file — had no such list: the in-memory engine printed nothing and the streaming
  // engines printed one `false`, even beside a spiked element.
  const LISTED: Readonly<Record<string, { gen: string; spikes: (value: string) => boolean }>> = {
    'a text list': {
      gen: 'type="text" value="10,20,30"',
      spikes: (v) => ['100', '200', '300'].includes(v),
    },
    'a plain file': {
      gen: 'type="file" src="codes.txt"',
      spikes: (v) => v.length === 4,
    },
    'a plain pack': {
      gen: 'type="template" value="usa.phoneAreaCode"',
      spikes: (v) => v.length === 4,
    },
  };

  for (const [shape, { gen, spikes }] of Object.entries(LISTED)) {
    it(`labels each element the same way on every engine: ${shape}`, () => {
      const config =
        `<tdc><env count="60" seed="listed-flag" local="en">` +
        `<sequence name="V"><gen ${gen} repeat="1..3" separator=";" anomaly="0.3" anomaly_factor="10" anomaly_flag="F" missing="0.2"/></sequence>` +
        `</env><block><line><data>\${{V}}|\${{F}}</data></line></block></tdc>`;
      const [one, two, three] = onEveryEngine(config);
      expect(two, 'engine 2').toBe(one);
      expect(three, 'engine 3').toBe(one);
      let flagged = 0;
      for (const [values, flags] of rowsOf(one ?? '')) {
        const vs = (values ?? '').split(';');
        const fs = (flags ?? '').split(';');
        expect(fs).toHaveLength(vs.length);
        vs.forEach((v, k) => {
          expect(fs[k], `element ${String(k)} of "${values ?? ''}"`).toBe(
            spikes(v) ? 'true' : 'false',
          );
          if (fs[k] === 'true') flagged += 1;
        });
      }
      expect(flagged).toBeGreaterThan(0);
    });
  }
});
