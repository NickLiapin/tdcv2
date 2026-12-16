import { mkdtempSync, mkdirSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

import { describe, expect, it } from 'vitest';

import { scanPacks } from '../../src/data-pack/load.js';
import { parseStrict } from '../../src/parser/index.js';
import { render } from '../../src/processor/render.js';

/**
 * A share declared INSIDE a pack generator — `<mix percent="60,40">` in the pack
 * file — is apportioned over the whole column, exactly like a share declared in
 * a config. The streaming engines resolve one row at a time, so they would
 * compute that quota over a single row and hand every row to the largest share:
 * 1000 rows of the 60% branch, no 40% branch at all, and nothing to show for it
 * in the output but plausible-looking data.
 *
 * So the engine chooser routes such a config to the in-memory engine, and the
 * streaming path refuses outright if one is forced on it. Wrong data is the one
 * outcome neither may produce.
 */
describe('a share declared inside a pack generator', () => {
  const NOW = new Date('2026-07-23T00:00:00Z').getTime();

  const packs = (() => {
    const root = mkdtempSync(join(tmpdir(), 'tdc-pct-pack-'));
    mkdirSync(join(root, 'es', 'person'), { recursive: true });
    writeFileSync(join(root, 'es', '_locale.json'), '{ "code": "es", "direction": "ltr" }');
    writeFileSync(
      join(root, 'es', 'person', 'share.txt'),
      [
        '---',
        'address: es.person.share',
        'generator: tdc',
        'locale: es',
        '---',
        '<mix name="M" percent="60,40">',
        '  <case><gen type="text" value="AAA"/></case>',
        '  <case><gen type="text" value="BBB"/></case>',
        '</mix>',
        '<data>${{M}}</data>',
        '',
      ].join('\n'),
    );
    return scanPacks([root]).registry;
  })();

  const config = (envExtra: string) =>
    `<tdc><env count="1000" seed="s" local="es"${envExtra}>` +
    `<sequence name="V"><gen type="template" value="es.person.share"/></sequence>` +
    `</env><block><line><data>\${{V}}</data></line></block></tdc>`;

  const tally = (out: string) => {
    const counts = { AAA: 0, BBB: 0 };
    for (const line of out.split('\n')) {
      if (line === 'AAA') counts.AAA += 1;
      else if (line === 'BBB') counts.BBB += 1;
    }
    return counts;
  };

  it('is apportioned exactly, by default', () => {
    const out = render(parseStrict(config('')), { now: NOW, packs });
    expect(tally(out)).toEqual({ AAA: 600, BBB: 400 });
  });

  it('is apportioned exactly under disk mode, which must route to the in-memory engine', () => {
    const out = render(parseStrict(config(' mode="disk"')), { now: NOW, packs });
    expect(tally(out)).toEqual({ AAA: 600, BBB: 400 });
  });

  it('is apportioned exactly by the streaming engines too, which no longer refuse it', () => {
    /*
     * This used to be a refusal: a share declared inside a pack body could only
     * be honoured over the whole column, and the streaming builder resolved one
     * row at a time, so it would have handed every row the largest share.
     *
     * It is not a refusal any more, because the body is built by the streaming
     * builder itself at the COLUMN's count — the share is planned over the
     * column and each row mapped into it, exactly as a top-level `percent=` has
     * always been. What the refusal protected against is checked here directly:
     * the tally, on every engine, not merely that an error was raised.
     */
    for (const engine of [1, 2, 3] as const) {
      const out = render(parseStrict(config('')), { now: NOW, packs, engine });
      expect(tally(out), `engine ${String(engine)}`).toEqual({ AAA: 600, BBB: 400 });
    }
  });

  it('gives all three engines the same rows, not merely the same tally', () => {
    // A tally can be right while the rows are in a different order, and a
    // config's bytes are the product. One seed, one file, whichever engine.
    const texts = [1, 2, 3].map((engine) =>
      render(parseStrict(config('')), { now: NOW, packs, engine: engine as 1 | 2 | 3 }),
    );
    expect(texts[1]).toBe(texts[0]);
    expect(texts[2]).toBe(texts[0]);
  });
});

/**
 * A pack whose whole body is ONE `<gen>` that declares a share. The body has no
 * sequence name of its own, so the column is built from an unnamed item; that
 * item was given a kind no other code knows, and every engine printed the
 * literal `${{value}}` marker on every row instead of the values.
 */
describe('a pack body that is a single share-declaring <gen>', () => {
  const NOW = new Date('2026-07-23T00:00:00Z').getTime();

  const packs = (() => {
    const root = mkdtempSync(join(tmpdir(), 'tdc-single-pack-'));
    mkdirSync(join(root, 'es', 'person'), { recursive: true });
    writeFileSync(join(root, 'es', '_locale.json'), '{ "code": "es", "direction": "ltr" }');
    writeFileSync(
      join(root, 'es', 'person', 'single.txt'),
      [
        '---',
        'address: es.person.single',
        'generator: tdc',
        'locale: es',
        '---',
        '<gen type="text" value="AAA,BBB" percent="70,30"/>',
        '',
      ].join('\n'),
    );
    return scanPacks([root]).registry;
  })();

  const config =
    `<tdc><env count="100" seed="s" local="es">` +
    `<sequence name="V"><gen type="template" value="es.person.single"/></sequence>` +
    `</env><block><line><data>\${{V}}</data></line></block></tdc>`;

  it('prints its values on every engine, the same rows on each, shares exact per window', () => {
    const texts = [1, 2, 3].map((engine) =>
      render(parseStrict(config), { now: NOW, packs, engine: engine as 1 | 2 | 3 }),
    );
    const rows = (texts[0] ?? '').split('\n').filter((line) => line !== '');
    expect(rows).toHaveLength(100);
    expect(rows.filter((r) => r === 'AAA')).toHaveLength(70);
    expect(rows.filter((r) => r === 'BBB')).toHaveLength(30);
    expect(texts[1]).toBe(texts[0]);
    expect(texts[2]).toBe(texts[0]);
  });
});

/**
 * `repeat=` on a pack whose body declares a share. It repeats, as it does on every other
 * generator pack: each element of a row is drawn off the row's own `#e{k}` stream, so the
 * row still resolves alone. The streaming engines used to skip the attribute outright and
 * print one value a row, while the in-memory engine printed the list.
 */
describe('repeat= on a pack body that declares a share', () => {
  const NOW = new Date('2026-07-23T00:00:00Z').getTime();

  const packs = (() => {
    const root = mkdtempSync(join(tmpdir(), 'tdc-repeat-pack-'));
    mkdirSync(join(root, 'es', 'person'), { recursive: true });
    writeFileSync(join(root, 'es', '_locale.json'), '{ "code": "es", "direction": "ltr" }');
    writeFileSync(
      join(root, 'es', 'person', 'share.txt'),
      [
        '---',
        'address: es.person.share',
        'generator: tdc',
        'locale: es',
        '---',
        '<mix name="M" percent="60,40">',
        '  <case><gen type="text" value="AAA,CCC"/></case>',
        '  <case><gen type="text" value="BBB"/></case>',
        '</mix>',
        '<data>${{M}}</data>',
        '',
      ].join('\n'),
    );
    return scanPacks([root]).registry;
  })();

  const render3 = (config: string): string[] =>
    [1, 2, 3].map((engine) =>
      render(parseStrict(config), { now: NOW, packs, engine: engine as 1 | 2 | 3 }),
    );

  it('repeats on every engine, the same rows on each', () => {
    const config =
      `<tdc><env count="40" seed="s" local="es">` +
      `<sequence name="V"><gen type="template" value="es.person.share" repeat="2" separator=";"/></sequence>` +
      `</env><block><line><data>\${{V}}</data></line></block></tdc>`;
    const texts = render3(config);
    const rows = (texts[0] ?? '').split('\n').filter((line) => line !== '');
    expect(rows).toHaveLength(40);
    for (const row of rows) expect(row).toMatch(/^(AAA|BBB|CCC);(AAA|BBB|CCC)$/);
    expect(texts[1]).toBe(texts[0]);
    expect(texts[2]).toBe(texts[0]);
  });

  it('repeats a range of lengths under parent= identically on every engine', () => {
    // Under `parent=` the in-memory engine handed each element's one-row build the whole
    // subset's positions, and the body answered for the subset's first row every time.
    const config =
      `<tdc><env count="60" seed="s" local="es">` +
      `<sequence name="K"><gen type="text" value="x,y"/></sequence>` +
      `<sequence name="V" parent="K.x"><gen type="template" value="es.person.share" repeat="1..3" separator=";"/></sequence>` +
      `</env><block><line><data>\${{K}}|\${{V}}</data></line></block></tdc>`;
    const texts = render3(config);
    const rows = (texts[0] ?? '').split('\n').filter((line) => line !== '');
    const lengths = new Set(
      rows.filter((r) => r.startsWith('x|')).map((r) => r.slice(2).split(';').length),
    );
    expect(lengths.size).toBeGreaterThan(1);
    expect(texts[1]).toBe(texts[0]);
    expect(texts[2]).toBe(texts[0]);
  });
});
