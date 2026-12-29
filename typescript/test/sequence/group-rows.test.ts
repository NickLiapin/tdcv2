/**
 * A share inside a group is exact on every hundred of the group's rows.
 *
 * A child of `parent=`, a case of a `<mix>`, a branch of a `<switch>`, an `if=` branch: each is
 * dealt from a deck of its own, exact on every full window of the rows it is dealt over. Those
 * rows used to be numbered by their place in the parent's deck — a shuffle — so a hundred of them
 * taken from the file held cards of several windows, and 33/33/34 came out as 29/39/32. A few
 * kinds of branch had no such place at all and could only be built in memory.
 *
 * They are numbered in the order of the file now, whatever picks them. The claim is about EVERY
 * hundred, so every hundred is looked at: an average, or the first one, would let the shuffle back.
 */
import { describe, expect, it } from 'vitest';

import { TDC } from '../../src/index.js';

const COUNT = 6000;
const SHARE = 'type="text" value="k,l,m" percent="33,33,34"';
const T = `<gen ${SHARE}/>`;
const G = '<sequence name="G"><gen type="text" value="a,b,c" percent="37,41,22"/></sequence>';
const N = '<sequence name="N"><gen type="number" value="1..4"/></sequence>';
const seq = (name: string, body: string, parent = ''): string =>
  `<sequence name="${name}"${parent === '' ? '' : ` parent="${parent}"`}>${body}</sequence>`;

/** Column C holds k, l and m on the rows of one group, and something else — or nothing — beside. */
const GROUPS: Readonly<Record<string, string>> = {
  'a parent= child': G + seq('C', T, 'G.a'),
  'a child of a child': G + seq('P', '<gen type="text" value="x,y"/>', 'G.a') + seq('C', T, 'P.x'),
  'a bare parent': G + seq('P', '<gen type="text" value="x,y"/>', 'G.a') + seq('C', T, 'P'),
  'a parent that is a number': N + seq('C', T, 'N.3'),
  'a parent with missing cells':
    seq('G', '<gen type="text" value="a,b" missing="0.2" case="upper"/>') + seq('C', T, 'G.a'),
  'a value the parent lists twice':
    seq('G', '<gen type="text" value="a,a,b"/>') + seq('C', T, 'G.a'),
  'a child of a <distinct> member':
    `<distinct>${seq('A', '<gen type="text" value="x,y,z"/>')}${seq('B', '<gen type="text" value="x,y,z"/>')}</distinct>` +
    seq('C', T, 'A.x'),
  'a <mix> case': `<mix name="C" percent="60,40"><case>${T}</case><case><data>-</data></case></mix>`,
  'a <mix> inside a <mix>': `<mix name="C" percent="60,40"><case><mix percent="70,30"><case>${T}</case><case><data>-</data></case></mix></case><case><data>-</data></case></mix>`,
  'a <case> with one key': `${G}<switch name="C" on="G"><case is="a">${T}</case></switch>`,
  'a <case> with two keys': `${G}<switch name="C" on="G"><case is="a|c">${T}</case></switch>`,
  'a <default>': `${G}<switch name="C" on="G"><case is="a"><data>-</data></case><default>${T}</default></switch>`,
  'a <switch> on a number': `${N}<switch name="C" on="N"><case is="2">${T}</case></switch>`,
  'a <switch> inside a <case>': `${G}${N}<switch name="C" on="G"><case is="a|b"><switch on="N"><case is="1|2">${T}</case></switch></case></switch>`,
  'an if= branch': G + seq('C', `<gen if="G == 'a'" ${SHARE}/>`),
  'an if= branch reading two columns': G + N + seq('C', `<gen if="G == 'a' || N > 2" ${SHARE}/>`),
  'the branch with no if=': G + seq('C', `<gen if="G == 'a'" type="text" value="-"/>${T}`),
};

function column(body: string, engine: number, count = COUNT): string[] {
  const config = `<tdc><env count="${String(count)}" seed="rows" local="en" engine="${String(engine)}">${body}</env><block><line><data>\${{C}}</data></line></block></tdc>`;
  return new TDC({ configString: config }).toString().split('\n').slice(0, count);
}

/** How many k, l and m each full hundred holds. */
function perHundred(values: readonly string[]): string[] {
  const out: string[] = [];
  for (let i = 0; i + 100 <= values.length; i += 100) {
    const hundred = values.slice(i, i + 100);
    out.push(['k', 'l', 'm'].map((v) => String(hundred.filter((x) => x === v).length)).join('/'));
  }
  return out;
}

describe('every hundred rows of a group hold the share', () => {
  it.each(Object.entries(GROUPS))('%s', (_name, body) => {
    const memory = column(body, 1);
    const hundreds = perHundred(memory.filter((v) => /^[klm]$/.test(v)));
    expect(hundreds.length).toBeGreaterThan(4);
    expect(new Set(hundreds)).toEqual(new Set(['33/33/34']));
    // And the streaming engines print the same file.
    expect(column(body, 2)).toEqual(memory);
    expect(column(body, 3)).toEqual(memory);
  });

  it('the values of a repeat of varying length', () => {
    const body = seq('C', `<gen ${SHARE} repeat="1..3" separator=","/>`);
    const memory = column(body, 1);
    const hundreds = perHundred(memory.flatMap((row) => row.split(',')));
    expect(hundreds.length).toBeGreaterThan(100);
    expect(new Set(hundreds)).toEqual(new Set(['33/33/34']));
    expect(column(body, 2)).toEqual(memory);
  });

  it('a counter in a group counts its rows down the file', () => {
    const counter = '<gen type="increment" value="1"/>';
    for (const body of [
      G + seq('C', counter, 'G.a'),
      `${G}<switch name="C" on="G"><case is="a|c">${counter}</case></switch>`,
      G + N + seq('C', counter.replace('/>', ` if="N > 2"/>`)),
      `<mix name="C" percent="60,40"><case>${counter}</case><case><data></data></case></mix>`,
    ]) {
      for (const engine of [1, 2]) {
        const numbers = column(body, engine, 600).filter((v) => v !== '');
        expect(numbers, body).toEqual(numbers.map((_, i) => String(i + 1)));
      }
    }
  });
});

/**
 * Two members of one `<distinct>` may read each other, and then they read what was DRAWN. A
 * repaired cell is worked out from every member of its row, so on the streaming engines a member
 * that asked for a repaired one waited for itself until the stack ran out.
 */
describe('a <distinct> repairs the same row the same way on every engine', () => {
  const NUM = '<gen type="number" value="1..3"/>';
  const HOLE = (when: string): string =>
    `<gen type="number" value="1..3" missing="0.5" missing_when="${when}"/>`;
  const group = (...members: string[]): string => `<distinct>${members.join('')}</distinct>`;
  const fields = (a: string, b: string, rest = ''): string =>
    `<sequence name="C"><distinct>${a.replace('<gen', '<gen name="a"')}${b.replace('<gen', '<gen name="b"')}</distinct>${rest}</sequence>`;

  it.each(
    Object.entries({
      'a member under a value of another': group(seq('A', NUM), seq('C', NUM, 'A.2')),
      'a member under a bare parent': group(seq('A', T), seq('C', T, 'A')),
      'a member whose missing_when= asks about another': group(
        seq('A', NUM),
        seq('C', HOLE('A > 1')),
      ),
      'a member whose missing_when= asks about a column above':
        N + group(seq('A', NUM), seq('C', HOLE('N > 2'))),
      'a child below the group': `${group(seq('A', NUM), seq('B', NUM))}${seq('C', NUM, 'A.2')}`,
      'a formula below the group':
        group(seq('A', NUM), seq('B', NUM)) +
        seq('C', '<gen type="formula" expr="_count * 2"/>', 'B.2'),
      'branches below the group':
        group(seq('A', NUM), seq('B', NUM)) +
        seq('C', '<gen if="_count > 9" type="increment" value="1"/>', 'B.2'),
      'a date offset below the group':
        group(seq('A', NUM), seq('B', NUM)) +
        seq('X', '<gen type="date" range="2024-01-01..2024-01-09"/>') +
        seq('C', '<gen type="date" of="X" plus="1d"/>', 'B.2'),
    }),
  )('%s', (_name, body) => {
    const memory = column(body, 1, 300);
    expect(new Set(memory).size).toBeGreaterThan(1);
    expect(column(body, 2, 300)).toEqual(memory);
    expect(column(body, 3, 300)).toEqual(memory);
  });

  it('repairs a rare value, which takes hundreds of redraws', () => {
    const rare = '<gen type="text" value="x,y" percent="99,1"/>';
    const body = group(seq('A', rare), seq('C', rare));
    const memory = column(body, 1, 300);
    expect(new Set(memory)).toEqual(new Set(['x', 'y']));
    expect(column(body, 2, 300)).toEqual(memory);
  });

  it('redraws a drawn curve at its own row', () => {
    const band =
      '<gen type="pattern" upper="0,20 50,40 100,20" lower="0,5 50,10 100,5" y_range="0..10"/>';
    const body = group(seq('A', band), seq('C', band));
    const memory = column(body, 1, 300);
    expect(column(body, 2, 300)).toEqual(memory);
    expect(column(body, 3, 300)).toEqual(memory);
  });

  it.each(
    Object.entries({
      'plain fields': fields(NUM, NUM),
      'fields beside the parts of a value': fields(
        NUM,
        NUM,
        '<data>x</data><gen type="text" value="k,l"/>',
      ),
      'a field with holes': N + fields(NUM, HOLE('N > 2')),
    }),
  )('inside a sequence: %s', (_name, body) => {
    const pairs = (engine: number): string[] => {
      const config = `<tdc><env count="300" seed="rows" local="en" engine="${String(engine)}">${body}</env><block><line><data>\${{C.a}}/\${{C.b}}</data></line></block></tdc>`;
      return new TDC({ configString: config }).toString().split('\n').slice(0, 300);
    };
    const memory = pairs(1);
    expect(memory.filter((pair) => pair.split('/')[0] === pair.split('/')[1])).toEqual([]);
    expect(pairs(2)).toEqual(memory);
    expect(pairs(3)).toEqual(memory);
  });
});

describe('a member of a <uniq> reads the others as they were drawn', () => {
  const WIDE = '<gen type="number" value="1..999999999"/>';
  const FEW = '<gen type="number" value="1..4"/>';
  // A blank is a value of the record, so something else has to tell those rows apart.
  const Z = seq('Z', WIDE);

  it.each(
    Object.entries({
      'under a value of another': `<uniq>${seq('A', FEW)}${seq('C', WIDE, 'A.2')}${Z}</uniq>`,
      'under a bare parent': `<uniq>${seq('A', FEW)}${seq('B', WIDE, 'A.2')}${seq('C', WIDE, 'B')}${Z}</uniq>`,
      'under a member with holes': `<uniq>${seq('A', '<gen type="number" value="1..4" missing="0.5"/>')}${seq('C', WIDE, 'A.2')}${Z}</uniq>`,
      'a counter below, on a member that is empty where its own parent is':
        `<uniq>${seq('A', FEW)}${seq('B', WIDE, 'A.1')}${seq('D', WIDE, 'A.2')}${Z}</uniq>` +
        seq('C', '<gen type="increment" value="1"/>', 'D'),
    }),
  )('%s', (_name, body) => {
    const memory = column(body, 1, 300);
    expect(new Set(memory).size).toBeGreaterThan(2);
    expect(memory).toContain('');
    expect(column(body, 3, 300)).toEqual(memory);
  });
});

describe('a pool member under parent= of a row column asks what that column drew', () => {
  const K = seq('K', '<gen type="text" value="u,v" case="upper"/>');
  const pool = (lifetime: string): string =>
    `<pool name="Q" count="1" ${lifetime}>${seq('c', '<gen type="text" value="hit"/>', 'K.u')}</pool>`;
  const rows = (body: string, engine: number): string[] => {
    const config = `<tdc><env count="200" seed="rows" local="en" engine="${String(engine)}">${body}</env><block><line><data>\${{K}}\${{Q.c}}</data></line></block></tdc>`;
    return new TDC({ configString: config }).toString().split('\n').slice(0, 200);
  };

  it.each([
    ['a table for every row', 'per="row"'],
    ['a table for a run of rows', "renew=\"K == 'U' || K == 'V'\""],
  ])('%s', (_name, lifetime) => {
    for (const engine of [1, 2, 3]) {
      expect(new Set(rows(K + pool(lifetime), engine))).toEqual(new Set(['Uhit', 'V']));
    }
  });

  it('whether or not a column of the row names the same parent', () => {
    const beside = seq('Z', '<gen type="text" value="z"/>', 'K.u');
    expect(rows(K + pool('per="row"') + beside, 2)).toEqual(rows(K + pool('per="row"'), 2));
  });

  it('a table shared by the rows of one K knows the K they share, as it is printed', () => {
    const shared = pool('per="K"');
    expect(new Set(rows(K + shared, 2))).toEqual(new Set(['U', 'V']));
    expect(new Set(rows(K + shared.replace('K.u', 'K.U'), 2))).toEqual(new Set(['Uhit', 'V']));
  });
});
