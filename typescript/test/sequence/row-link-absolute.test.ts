/**
 * `row="K"` keyed by the ABSOLUTE row, on every engine.
 *
 * Every field that names one link reads one line of the file, and the line belongs to the
 * OUTPUT row. A field under `parent=` or inside a `<mix>` case is still on that output row, so
 * it has to read the same line its unfiltered siblings read there — otherwise the city of one
 * record sits beside the code of another. The streaming engines always keyed the line by the
 * absolute row. The in-memory engine keyed it by the field's position in its own subset, which
 * gave a filtered field different lines from the streaming engines, and refused outright to
 * share a link between a filtered field and an unfiltered one ("a different row count").
 */

import { mkdtempSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

import { describe, expect, it } from 'vitest';

import { TDC } from '../../src/lib/tdc.js';

const DIR = mkdtempSync(join(tmpdir(), 'tdc-row-link-absolute-'));
writeFileSync(
  join(DIR, 'cities.csv'),
  'city,code,pop\nAvon,AV,10\nBrent,BR,30\nCora,CO,60\nDale,DA,20\nElm,EL,40\n',
);
const CODE: Record<string, string> = { Avon: 'AV', Brent: 'BR', Cora: 'CO', Dale: 'DA', Elm: 'EL' };

function onEngine(config: string, engine: 1 | 2 | 3): string {
  return new TDC({ configString: config, engine, dataPaths: [DIR] }).toString();
}

function rowsOf(text: string): string[][] {
  return text
    .split('\n')
    .filter((line) => line !== '')
    .map((line) => line.split('|'));
}

describe('a row link inside a subset', () => {
  it('reads the same lines on every engine under parent=', () => {
    const config =
      `<tdc><env count="40" seed="link-parent" local="en">` +
      `<sequence name="C"><gen type="text" value="a,b"/></sequence>` +
      `<sequence name="V" parent="C.a"><gen type="file" src="cities.csv" column="city" row="K"/></sequence>` +
      `</env><block><line><data>\${{C}}|\${{V}}</data></line></block></tdc>`;
    const one = onEngine(config, 1);
    expect(onEngine(config, 2), 'engine 2').toBe(one);
    expect(onEngine(config, 3), 'engine 3').toBe(one);
  });

  it('reads the same lines on every engine inside a <mix> case', () => {
    const config =
      `<tdc><env count="40" seed="link-mix" local="en">` +
      `<mix name="V" percent="60,40">` +
      `<case><gen type="file" src="cities.csv" column="city" row="K"/></case>` +
      `<case><gen type="text" value="none"/></case>` +
      `</mix>` +
      `</env><block><line><data>\${{V}}</data></line></block></tdc>`;
    const one = onEngine(config, 1);
    expect(onEngine(config, 2), 'engine 2').toBe(one);
    expect(onEngine(config, 3), 'engine 3').toBe(one);
  });
});

describe('a link shared by a filtered field and an unfiltered one', () => {
  const config =
    `<tdc><env count="40" seed="link-pair" local="en">` +
    `<sequence name="C"><gen type="text" value="a,b"/></sequence>` +
    `<sequence name="Code"><gen type="file" src="cities.csv" column="code" row="K"/></sequence>` +
    `<sequence name="City" parent="C.a"><gen type="file" src="cities.csv" column="city" row="K"/></sequence>` +
    `</env><block><line><data>\${{C}}|\${{Code}}|\${{City}}</data></line></block></tdc>`;

  for (const engine of [1, 2, 3] as const) {
    it(`keeps the two on one line of the file, engine ${String(engine)}`, () => {
      const rows = rowsOf(onEngine(config, engine));
      const filled = rows.filter(([c]) => c === 'a');
      expect(filled.length).toBeGreaterThan(5);
      for (const [, code, city] of filled) expect(CODE[city ?? '']).toBe(code);
      for (const [c, , city] of rows) if (c === 'b') expect(city).toBe('');
    });
  }

  it('keeps a WEIGHTED link on one line too, on the in-memory engine that runs it', () => {
    // weight= with row= runs on engine 1 only; the pairing rule is the same.
    const weighted = config.replace('column="code" row="K"', 'column="code" row="K" weight="pop"');
    const rows = rowsOf(onEngine(weighted, 1));
    const filled = rows.filter(([c]) => c === 'a');
    expect(filled.length).toBeGreaterThan(5);
    for (const [, code, city] of filled) expect(CODE[city ?? '']).toBe(code);
  });
});
