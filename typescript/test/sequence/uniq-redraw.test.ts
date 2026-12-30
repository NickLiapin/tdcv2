import { describe, expect, it } from 'vitest';

import { parseStrict } from '../../src/parser/index.js';
import { render } from '../../src/processor/render.js';

/**
 * A row that repeats draws its numbers, dates and patterns again.
 *
 * A list holds shares, so its values may only move between rows. A number holds none, and moved
 * like the rest it made whole groups impossible: 60 rows of `1..40` beside three words have 120
 * records to choose from, but a number drawn four times has only three words to stand beside.
 */
const rowsOf = (env: string, body: string, engine: 1 | 2 | 3): string[] =>
  render(parseStrict(`<tdc>${env}<block><line><data>${body}</data></line></block></tdc>`), {
    now: 0,
    engine,
  })
    .trim()
    .split('\n');

describe('a repeated row draws its free cells again', () => {
  const member = (name: string, gen: string): string =>
    `<sequence name="${name}">${gen}</sequence>`;
  const letters = member('B', '<gen type="text" value="a,b,c"/>');
  const group = (count: number, seed: number, gen: string): string =>
    `<env count="${String(count)}" seed="s${String(seed)}"><uniq>${member('A', gen)}${letters}</uniq></env>`;

  for (const [what, gen] of [
    ['a number', '<gen type="number" value="1..40"/>'],
    ['a date', '<gen type="date" from="2024-01-01" to="2024-02-09" format="YYYY-MM-DD"/>'],
    ['a pattern', '<gen type="regex" value="[a-t][01]"/>'],
  ] as const) {
    it(`${what} beside three letters fills 60 and all 120 of 120 rows on any seed`, () => {
      for (let seed = 0; seed < 12; seed++) {
        for (const count of [60, 120]) {
          const rows = rowsOf(group(count, seed, gen), '${{A}} ${{B}}', 1);
          expect(new Set(rows).size, `seed s${String(seed)}, ${String(count)} rows`).toBe(count);
          const share = rows.filter((row) => row.endsWith(' a')).length;
          expect(share, 'the list keeps its share').toBe(count / 3);
        }
      }
    });
  }

  it('is the same table on every engine', () => {
    const env = group(60, 1, '<gen type="number" value="1..40"/>');
    const rows = rowsOf(env, '${{A}} ${{B}}', 1);
    expect(rowsOf(env, '${{A}} ${{B}}', 2)).toEqual(rows);
    expect(rowsOf(env, '${{A}} ${{B}}', 3)).toEqual(rows);
  });

  /** How often each kind of cell came up. */
  const tally = (cells: readonly string[]): Map<string, number> => {
    const counts = new Map<string, number>();
    for (const cell of [...cells].sort()) counts.set(cell, (counts.get(cell) ?? 0) + 1);
    return counts;
  };
  const words = Array.from({ length: 150 }, (_, i) => `w${String(i)}`).join(',');
  const cases = (first: string): string =>
    `<mix name="A" percent="50,50"><case>${first}</case>` +
    '<case><data>c</data><gen type="number" value="1..60"/></case></mix>';
  for (const [what, first, kindOf] of [
    ['a long list', member('A', `<gen type="text" value="${words}"/>`), (cell) => cell],
    [
      'a list glued to a number',
      cases('<gen type="text" value="a,b" percent="70,30"/><gen type="number" value="1..400"/>'),
      (cell) => cell.charAt(0),
    ],
    [
      'the digits of a number in a case',
      cases('<gen type="number" length="2,3" percent="20,80"/>'),
      (cell) => (cell.startsWith('c') ? 'c' : `${String(cell.length)} digits`),
    ],
  ] as readonly (readonly [string, string, (cell: string) => string])[]) {
    it(`${what} keeps its shares`, () => {
      const kinds = (seed: number, open: string, close: string): Map<string, number> => {
        const env = `<env count="300" seed="s${String(seed)}">${open}${first}${letters}${close}</env>`;
        const rows = rowsOf(env, '${{A}} ${{B}}', 1);
        if (open !== '') expect(new Set(rows).size).toBe(300);
        else expect(new Set(rows).size).toBeLessThan(300);
        return tally(rows.map((row) => kindOf(row.split(' ')[0] ?? '')));
      };
      for (let seed = 0; seed < 6; seed++) {
        expect(kinds(seed, '<uniq>', '</uniq>')).toEqual(kinds(seed, '', ''));
      }
    });
  }

  it('refuses when the records run out, and says how many there are', () => {
    const short = '<gen type="text" value="a,b,c" percent="50,30,20"/>';
    const number = '<gen type="number" value="1..40"/>';
    const env = `<env count="100" seed="s"><uniq>${member('A', number)}${member('B', short)}</uniq></env>`;
    expect(() => rowsOf(env, '${{A}}', 1)).toThrow(/allow at most 90 distinct rows/);
    const record =
      '<env count="100" seed="s"><sequence name="P" uniq="true">' +
      `${number.replace('<gen', '<gen name="A"')}${short.replace('<gen', '<gen name="B"')}</sequence></env>`;
    expect(() => rowsOf(record, '${{P.A}}', 1)).toThrow(/its fields allow about 90\./);
  });
});

/**
 * Records of nothing but lists. Their values only move, and every list is dealt in the shares it
 * declares, or in equal ones, so what is arranged is the best there is.
 */
describe('uniq arranges a record of lists', () => {
  const out = (src: string): string[] =>
    render(parseStrict(src), { now: 0, mode: 'memory' }).trim().split('\n').filter(Boolean);

  const wrap = (env: string, body = '${{K.a}}-${{K.b}}'): string =>
    `<tdc>${env}<block><line><data>${body}</data></line></block></tdc>`;

  it('makes 20 unique rows out of a 4 × 8 pool that a single draw could not arrange', () => {
    const rows = out(
      wrap(
        '<env count="20" seed="u"><sequence name="K" uniq="true">' +
          '<gen name="a" type="text" value="a1,a2,a3,a4"/>' +
          '<gen name="b" type="text" value="b1,b2,b3,b4,b5,b6,b7,b8"/>' +
          '</sequence></env>',
      ),
    );
    expect(rows).toHaveLength(20);
    expect(new Set(rows).size).toBe(20);
  });

  it('is deterministic — the same seed arranges the same data', () => {
    const src = wrap(
      '<env count="20" seed="u"><sequence name="K" uniq="true">' +
        '<gen name="a" type="text" value="a1,a2,a3,a4"/>' +
        '<gen name="b" type="text" value="b1,b2,b3,b4,b5,b6,b7,b8"/>' +
        '</sequence></env>',
    );
    expect(out(src)).toEqual(out(src));
  });

  it('still refuses a pool that genuinely cannot hold the count', () => {
    expect(() =>
      out(
        wrap(
          '<env count="10" seed="x"><sequence name="K" uniq="true">' +
            '<gen name="a" type="text" value="a,b"/>' +
            '<gen name="b" type="text" value="c,d"/>' +
            '</sequence></env>',
        ),
      ),
    ).toThrow(/cannot produce 10 unique combinations/);
  });

  /** With `percent=` the proportions ARE the requirement, and the refusal says so. */
  it('says the shares are what limits it, when a share is declared', () => {
    let message = '';
    try {
      out(
        wrap(
          '<env count="30" seed="p"><sequence name="K" uniq="true">' +
            '<gen name="a" type="text" value="a,b" percent="90,10"/>' +
            '<gen name="b" type="text" value="c,d,e" percent="80,10,10"/>' +
            '</sequence></env>',
        ),
      );
    } catch (err) {
      message = err instanceof Error ? err.message : String(err);
    }
    expect(message).toContain('exact share');
    expect(message).toContain('relax the share');
    // The old wording blamed "its data", which reads as the value lists —
    // and the lists were not the problem.
    expect(message).not.toContain('its data supports at most');
  });

  it('keeps the exact shares it was given when the config IS satisfiable', () => {
    const rows = out(
      wrap(
        '<env count="20" seed="q"><sequence name="K" uniq="true">' +
          '<gen name="a" type="text" value="a1,a2,a3,a4" percent="25,25,25,25"/>' +
          '<gen name="b" type="text" value="b1,b2,b3,b4,b5,b6,b7,b8"/>' +
          '</sequence></env>',
      ),
    );
    expect(new Set(rows).size).toBe(20);
    const firsts = rows.map((r) => r.split('-')[0]);
    for (const v of ['a1', 'a2', 'a3', 'a4']) {
      expect(firsts.filter((f) => f === v)).toHaveLength(5);
    }
  });

  /**
   * The object API runs the in-memory engine and the text API does not, so
   * this config used to succeed one way and throw the other — on the same
   * instance, with the same seed.
   */
  it('agrees between the text and object paths', () => {
    const src = wrap(
      '<env count="20" seed="u"><sequence name="K" uniq="true">' +
        '<gen name="a" type="text" value="a1,a2,a3,a4"/>' +
        '<gen name="b" type="text" value="b1,b2,b3,b4,b5,b6,b7,b8"/>' +
        '</sequence></env>',
    );
    const text = render(parseStrict(src), { now: 0 }).trim().split('\n').filter(Boolean);
    expect(text).toHaveLength(20);
    expect(new Set(text).size).toBe(20);
    expect(out(src)).toHaveLength(20);
  });
});
