/**
 * `missing=` and `anomaly=` are shares, and a share is exact: 300 of 1000 for `missing="0.3"`, on
 * every engine, whatever draws the value. With `missing_when=` it is a share of the rows picked.
 */

import { describe, expect, it } from 'vitest';

import { TDC } from '../../src/index.js';

const ENGINES = [1, 2, 3] as const;

/** The rows of a thousand, the same on every engine. */
function rows(body: string, data: string, engines: readonly (1 | 2 | 3)[] = ENGINES): string[][] {
  const config = `<tdc><env count="1000" seed="42" local="en">${body}</env><block><line><data>${data}</data></line></block></tdc>`;
  const outputs = engines.map((engine) => new TDC({ configString: config, engine }).toString());
  for (const output of outputs) expect(output).toBe(outputs[0]);
  return (outputs[0] ?? '')
    .replace(/\n$/, '')
    .split('\n')
    .map((line) => line.split('|'));
}

/** The rows picked need not come to a round number: the last ten of them may be dealt in part. */
const LAST_TEN = 3;

const blanks = (cells: readonly string[]): number => cells.filter((cell) => cell === 'NA').length;
const M = 'missing="0.3" missing_as="NA"';

describe('missing= is an exact share', () => {
  const GENS = {
    number: `<gen type="number" value="1000..9999" ${M}/>`,
    text: `<gen type="text" value="a,b,c" ${M}/>`,
    'text with shares': `<gen type="text" value="a,b,c" percent="70,20,10" ${M}/>`,
    date: `<gen type="date" from="2026-01-01" to="2026-12-31" ${M}/>`,
    regex: `<gen type="regex" value="[a-z]{6}" ${M}/>`,
    branches: `<gen type="advanced_regex" value="(?%{70:x;30:y})[0-9]" ${M}/>`,
    counter: `<gen type="increment" value="1" ${M}/>`,
    'a walked list': `<gen type="text" value="a,b,c" order="sequential" ${M}/>`,
    lengths: `<gen type="number" length="2,5" percent="85,15" ${M}/>`,
    pack: `<gen type="template" value="person.lastName" ${M}/>`,
  };
  for (const [name, gen] of Object.entries(GENS)) {
    it(name, () => {
      // A pattern with weighted branches is built in memory only.
      const engines = name === 'branches' ? ([1] as const) : ENGINES;
      const column = `<sequence name="V">${gen}</sequence>`;
      const cells = rows(column, '${{V}}', engines).map(([v = '']) => v);
      expect(blanks(cells)).toBe(300);
      // And on every hundred rows, not only over the run.
      for (let from = 0; from < 1000; from += 100) {
        expect(blanks(cells.slice(from, from + 100))).toBe(30);
      }
    });
  }

  it('the elements of a list', () => {
    const gen = `<gen type="number" value="1000..9999" repeat="1..4" separator="," ${M}/>`;
    const cells = rows(`<sequence name="V">${gen}</sequence>`, '${{V}}').flatMap(([v = '']) =>
      v.split(','),
    );
    expect(Math.abs(blanks(cells) - cells.length * 0.3)).toBeLessThan(LAST_TEN);
  });

  it('a case, a branch and a template that reads a column', () => {
    const out = rows(
      `<sequence name="G"><gen type="text" value="male,female" percent="60,40"/></sequence>
       <sequence name="P"><gen type="template" value="person.\${{G}}.firstName" ${M}/></sequence>
       <sequence name="B"><gen if="G.male" type="number" value="10..99" ${M}/><gen type="text" value="x"/></sequence>
       <mix name="K" percent="50,50"><case><gen type="number" value="10..99" ${M}/></case><case><data>other</data></case></mix>`,
      '${{P}}|${{B}}|${{K}}',
    );
    expect(blanks(out.map(([p = '']) => p))).toBe(300);
    expect(blanks(out.map(([, b = '']) => b))).toBe(180);
    expect(blanks(out.map(([, , k = '']) => k))).toBe(150);
  });
});

describe('missing_when= shares out the rows it picks', () => {
  it('by another column', () => {
    const out = rows(
      `<sequence name="Age"><gen type="number" value="18..65"/></sequence>
       <sequence name="Pay"><gen type="number" value="100..999" ${M} missing_when="Age < 30"/></sequence>`,
      '${{Age}}|${{Pay}}',
    );
    const young = out.filter(([age]) => Number(age) < 30);
    expect(Math.abs(blanks(young.map(([, pay = '']) => pay)) - young.length * 0.3)).toBeLessThan(
      LAST_TEN,
    );
    expect(blanks(out.filter(([age]) => Number(age) >= 30).map(([, pay = '']) => pay))).toBe(0);
  });

  it('by a dealt list', () => {
    const out = rows(
      `<sequence name="G"><gen type="text" value="male,female" percent="60,40"/></sequence>
       <sequence name="Pay"><gen type="number" value="100..999" ${M} missing_when="G.male"/></sequence>`,
      '${{G}}|${{Pay}}',
    );
    expect(blanks(out.filter(([g]) => g === 'male').map(([, pay = '']) => pay))).toBe(180);
    expect(blanks(out.filter(([g]) => g !== 'male').map(([, pay = '']) => pay))).toBe(0);
  });

  it('by the value itself', () => {
    const was = `<gen type="number" value="100..999"/>`;
    const pays = (gen: string): string[] =>
      rows(`<sequence name="Pay">${gen}</sequence>`, '${{Pay}}').map(([pay = '']) => pay);
    const high = pays(was).map((pay) => Number(pay) > 500);
    const now = pays(was.replace('/>', ` ${M} missing_when="_value > 500"/>`));
    const picked = high.filter(Boolean).length;
    expect(Math.abs(blanks(now) - picked * 0.3)).toBeLessThan(LAST_TEN);
    expect(now.every((pay, i) => pay !== 'NA' || high[i] === true)).toBe(true);
  });
});

describe('anomaly= is an exact share', () => {
  const A = 'anomaly="0.05" anomaly_factor="10" anomaly_flag="F"';

  it('of the values, and the flag names them', () => {
    const out = rows(
      `<sequence name="V"><gen type="number" value="100..999" ${A}/></sequence>`,
      '${{V}}|${{F}}',
    );
    expect(out.filter(([, flag]) => flag === 'true')).toHaveLength(50);
    expect(out.every(([v, flag]) => Number(v) > 999 === (flag === 'true'))).toBe(true);
  });

  it('of the elements of a list', () => {
    const gen = `<gen type="number" value="100..999" repeat="2" separator="," ${A}/>`;
    const out = rows(`<sequence name="V">${gen}</sequence>`, '${{V}}|${{F}}');
    const flags = out.flatMap(([, flag = '']) => flag.split(','));
    expect(flags.filter((flag) => flag === 'true')).toHaveLength(100);
    expect(
      out
        .flatMap(([v = '']) => v.split(','))
        .every((v, k) => Number(v) > 999 === (flags[k] === 'true')),
    ).toBe(true);
  });
});

describe('a cell drawn again keeps what it was dealt', () => {
  const pair = (of: string, tag: string): string =>
    `<${tag}><sequence name="A"><gen type="number" value="${of}" anomaly="0.1" anomaly_factor="1000"/></sequence>
     <sequence name="B"><gen type="number" value="${of}" ${M}/></sequence></${tag}>`;

  for (const [tag, of] of [
    ['uniq', '1..400'],
    ['distinct', '1..3'],
  ] as const) {
    it(`under <${tag}>`, () => {
      const out = rows(pair(of, tag), '${{A}}|${{B}}');
      expect(out.filter(([a]) => Number(a) >= 1000)).toHaveLength(100);
      expect(blanks(out.map(([, b = '']) => b))).toBe(300);
      if (tag === 'uniq') expect(new Set(out.map((row) => row.join('|'))).size).toBe(1000);
      else expect(out.every(([a, b]) => a !== b)).toBe(true);
    });
  }
});
