/**
 * A run is the head of every longer run.
 *
 * Every exact share is dealt from a deck — a fixed window of cards, shuffled per window
 * by a key, never by the run's length — so a row's value cannot depend on `count`. These
 * tests render each construct that lays a share out at a short count and at a longer one,
 * on every engine the router lets run it, and hold three things:
 *
 *   - the first rows of the long run ARE the short run, byte for byte;
 *   - every engine that renders the construct renders the same bytes;
 *   - over whole windows, each value appears exactly as often as its share says.
 *
 * The counts are chosen to end inside a window, which is where a layout over the run
 * would show: the old quotas and permutations both read the count.
 */

import { readFileSync } from 'node:fs';
import { join } from 'node:path';

import { describe, expect, it } from 'vitest';

import { TDC } from '../../src/index.js';
import { CASES_DIR } from '../../scripts/shared-fixtures.js';

const DATA = join(CASES_DIR, 'data');

const SHORT = 150;
const LONG = 620;

function render(config: string, count: number, engine: 1 | 2 | 3): string[] {
  const text = new TDC({
    configString: config,
    count,
    engine,
    now: Date.parse('2026-04-23T12:00:00Z'),
    dataPaths: [DATA],
  }).toString();
  return text.split('\n').filter((line, i, all) => i < all.length - 1 || line !== '');
}

/** A config with one `<line>` printing the named columns, `|`-separated. */
function tdc(locale: string, body: string, columns: readonly string[]): string {
  const line = columns.map((c) => `\${{${c}}}`).join('|');
  return (
    `<tdc><env seed="deck" local="${locale}">${body}</env>` +
    `<block><line><data>${line}</data></line></block></tdc>`
  );
}

const seq = (name: string, inner: string, extra = ''): string =>
  `<sequence name="${name}"${extra}>${inner}</sequence>`;

interface Construct {
  readonly name: string;
  readonly config: string;
  /**
   * Only the in-memory layout can build it, so the streaming engine must refuse it. Engine 3
   * builds such a column in memory itself, and is held to the same bytes.
   */
  readonly memoryOnly?: boolean;
}

const GENDER = seq('G', '<gen type="text" value="a,b,c" percent="50,30,20"/>');

const CONSTRUCTS: readonly Construct[] = [
  {
    name: 'text percent',
    config: tdc('en', seq('T', '<gen type="text" value="x,y,z" percent="50,30,20"/>'), ['T']),
  },
  {
    name: 'text percent with an inferred share',
    config: tdc('en', seq('T', '<gen type="text" value="x,y,z" percent="12.5,"/>'), ['T']),
  },
  {
    name: 'plain text list',
    config: tdc('en', seq('T', '<gen type="text" value="p,q,r,s,t,u,v"/>'), ['T']),
  },
  {
    name: 'weighted pack',
    config: tdc('en', seq('N', '<gen type="template" value="person.lastName"/>'), ['N']),
  },
  {
    name: 'plain pack list',
    config: tdc('en', seq('A', '<gen type="template" value="medical.allergy"/>'), ['A']),
  },
  {
    name: 'plain file list',
    config: tdc('en', seq('F', '<gen type="file" src="five-fruits.txt"/>'), ['F']),
  },
  {
    name: 'file weight=',
    config: tdc(
      'en',
      seq('C', '<gen type="file" src="weighted-cities.csv" column="city" weight="pop"/>'),
      ['C'],
    ),
  },
  {
    name: 'file weight= with row=',
    config: tdc(
      'en',
      seq('C', '<gen type="file" src="weighted-cities.csv" column="city" weight="pop" row="r"/>') +
        seq('S', '<gen type="file" src="weighted-cities.csv" column="state" row="r"/>'),
      ['C', 'S'],
    ),
    memoryOnly: true,
  },
  {
    name: 'pack generator body with shares',
    config: tdc('hu', seq('N', '<gen type="template" value="hu.person.male.fullName"/>'), ['N']),
  },
  {
    name: 'number length percent',
    config: tdc('en', seq('V', '<gen type="number" length="2,10-12" percent="85,15"/>'), ['V']),
  },
  {
    name: 'advanced_regex weighted choice',
    config: tdc(
      'en',
      seq('P', '<gen type="advanced_regex" value="(?%{70:RU;20:US;10:DE})-[0-9]{3}"/>') +
        seq('Q', '<gen type="advanced_regex" value="(?%{60:(?%{50:aa;50:ab});40:b}){2}"/>'),
      ['P', 'Q'],
    ),
    memoryOnly: true,
  },
  {
    name: 'repeat lengths over listed values',
    config: tdc(
      'en',
      seq(
        'R',
        '<gen type="text" value="x,y,z" percent="50,30,20" repeat="1..3" lengths="50,30,20" separator=";"/>',
      ),
      ['R'],
    ),
  },
  {
    name: 'repeat lengths over drawn values',
    config: tdc('en', seq('R', '<gen type="number" value="1..9" repeat="0..3" separator=";"/>'), [
      'R',
    ]),
  },
  {
    name: 'repeat over a weighted choice',
    memoryOnly: true,
    config: tdc(
      'en',
      seq(
        'R',
        '<gen type="advanced_regex" value="(?%{70:A;30:B(?%{50:x;50:y})})[0-9]" repeat="1..3" separator=";"/>',
      ),
      ['R'],
    ),
  },
  {
    name: 'repeat over length groups',
    config: tdc(
      'en',
      seq('R', '<gen type="number" length="1,3" percent="70,30" repeat="1..3" separator=";"/>'),
      ['R'],
    ),
  },
  {
    name: 'repeat over a pack that keeps a share',
    config: tdc(
      'en',
      seq(
        'R',
        '<gen type="template" value="common.demo.share_in_a_pack" repeat="1..3" separator=";"/>',
      ),
      ['R'],
    ),
  },
  {
    name: 'fixed repeat over a plain pack',
    config: tdc(
      'en',
      seq('R', '<gen type="template" value="medical.allergy" repeat="2" separator=";"/>'),
      ['R'],
    ),
  },
  {
    name: 'mix percent and nested mix',
    config: tdc(
      'en',
      '<mix name="M" percent="30,70"><case><data>A</data></case><case><data>B</data>' +
        '<mix percent="25,75"><case><data>X</data></case><case>' +
        '<gen type="text" value="p,q" percent="40,60"/></case></mix></case></mix>',
      ['M'],
    ),
  },
  {
    name: 'switch on a single key',
    config: tdc(
      'en',
      GENDER +
        '<switch name="S" on="G"><case is="a"><gen type="text" value="u,v" percent="40,60"/>' +
        '</case><case is="b"><mix percent="20,80"><case><data>m</data></case>' +
        '<case><data>n</data></case></mix></case></switch>',
      ['G', 'S'],
    ),
  },
  {
    name: 'switch multi-key and default without a share',
    config: tdc(
      'en',
      GENDER +
        '<switch name="S" on="G"><case is="a|b"><gen type="text" value="u,v,w"/></case>' +
        '<default><gen type="text" value="k,l"/></default></switch>',
      ['G', 'S'],
    ),
  },
  {
    name: 'switch multi-key and default with a share',
    config: tdc(
      'en',
      GENDER +
        '<switch name="S" on="G"><case is="a|b"><gen type="text" value="u,v" percent="30,70"/>' +
        '</case><default><mix percent="10,90"><case><data>m</data></case>' +
        '<case><data>n</data></case></mix></default></switch>',
      ['G', 'S'],
    ),
  },
  {
    name: 'if= branches',
    config: tdc(
      'en',
      GENDER +
        seq(
          'I',
          '<gen type="text" value="m,n" percent="20,80" if="G == a"/>' +
            '<gen type="text" value="o,p,q"/>',
        ),
      ['G', 'I'],
    ),
  },
  {
    name: 'parent= children',
    config: tdc(
      'en',
      GENDER +
        seq('C', '<gen type="text" value="k,l" percent="25,75"/>', ' parent="G.a"') +
        seq('K', '<gen type="increment" value="1"/>', ' parent="G.b"') +
        seq('D', '<gen type="text" value="d,e"/>', ' parent="C.l"'),
      ['G', 'C', 'K', 'D'],
    ),
  },
  {
    name: 'quantile sample="exact"',
    config: tdc(
      'en',
      seq('Q', '<gen type="file" src="sample-repeats.txt" read="quantile" sample="exact"/>'),
      ['Q'],
    ),
  },
];

describe('a run is the head of every longer run', () => {
  for (const construct of CONSTRUCTS) {
    it(construct.name, () => {
      const rendered = new Map<number, { short: string[]; long: string[] }>();
      const refused: number[] = [];
      for (const engine of [1, 2, 3] as const) {
        try {
          rendered.set(engine, {
            short: render(construct.config, SHORT, engine),
            long: render(construct.config, LONG, engine),
          });
        } catch {
          refused.push(engine);
        }
      }
      // The in-memory engine builds everything; a streaming one may refuse only what the
      // construct says it must.
      expect(rendered.has(1), `${construct.name}: the in-memory engine refused it`).toBe(true);
      expect(refused, `${construct.name}: refused by`).toEqual(
        construct.memoryOnly === true ? [2] : [],
      );

      const first = rendered.get(1);
      for (const [engine, { short, long }] of rendered) {
        expect(short, `engine ${String(engine)}: the short run`).toHaveLength(SHORT);
        expect(long.slice(0, SHORT), `engine ${String(engine)}: the long run's head`).toEqual(
          short,
        );
        expect(long, `engine ${String(engine)} against engine 1`).toEqual(first?.long);
      }
    });
  }
});

/*
 * EXCLUDED from the prefix property: every column that takes part in a uniq.
 *
 *   - a field of a compound `uniq="true"` (a sequence with several generators);
 *   - a member of an env-level `<uniq>` group, and of a `<uniq>` inside a `<pool>`;
 *   - and therefore anything built over the rows such a column picks — a `parent=`
 *     child of a member, a `<switch>` on one.
 *
 * uniq rearranges rows by looking at the whole run for tuples that repeat, so it can
 * never be the head of a longer run, and its columns keep the layout that makes a small
 * group feasible: one deck dealt over the whole population (`deckForWholeRun`), each
 * share exact over the run. Dealt in windows, a run shorter than a window would hold a
 * sample of each share, and a 2×2×3 group could not fill its twelve rows on every seed.
 * What still holds for them is pinned below: exact over any count, one answer on every
 * engine that can arrange it.
 */
describe('a uniq member is dealt over its whole population instead', () => {
  const group = (count: number, mode: string, free = 'a,b,c'): string[] =>
    new TDC({
      configString:
        `<tdc><env count="${String(count)}" seed="whole" local="en" ${mode}><uniq>` +
        seq('G', '<gen type="text" value="M,F" percent="50,50"/>') +
        '<switch name="F" on="G"><case is="M"><gen type="text" value="m1,m2"/></case>' +
        '<case is="F"><gen type="text" value="f1,f2"/></case></switch>' +
        seq('L', `<gen type="text" value="${free}"/>`) +
        '</uniq></env><block><line><data>${{G}}|${{F}}|${{L}}</data></line></block></tdc>',
    })
      .toString()
      .split('\n')
      .filter(Boolean);

  it('fills a 2×2×3 group to its twelve rows, with every share exact, on every seed', () => {
    const rows = group(12, '');
    expect(new Set(rows).size).toBe(12);
    expect(rows.filter((r) => r.startsWith('M|'))).toHaveLength(6);
    for (const v of ['a', 'b', 'c'])
      expect(rows.filter((r) => r.endsWith(`|${v}`))).toHaveLength(4);
  });

  it('deals the same columns on the in-memory and the streaming engine', () => {
    // The ARRANGEMENT may differ — the in-memory engine settles the group over the whole
    // table, the streaming one repairs only the rows that collide, which `engines.json`
    // pins case by case — but what each column was dealt may not.
    const memory = group(20, 'mode="memory"', 'a,b,c,d,e,f,g,h,i,j');
    const tally = (rows: readonly string[], c: number): string[] =>
      rows.map((r) => r.split('|')[c] ?? '').sort();
    const streamed = group(20, 'mode="stream"', 'a,b,c,d,e,f,g,h,i,j');
    for (const c of [0, 2]) expect(tally(streamed, c)).toEqual(tally(memory, c));
    // The switched member per subject: it may only move inside its own block.
    const switched = (rows: readonly string[]): string[] =>
      rows.map((r) => r.split('|').slice(0, 2).join('|')).sort();
    expect(switched(streamed)).toEqual(switched(memory));
    expect(new Set(streamed).size).toBe(20);
  });

  it('is not the head of a longer run — the exception', () => {
    // Twelve rows over two shares are 6/6; the first twelve of twenty are whatever the
    // 10/10 layout put there. Asserting the difference keeps this test honest about
    // what is excluded, rather than passing by accident if the two ever agree.
    expect(group(20, '', 'a,b,c,d,e,f,g,h,i,j').slice(0, 12)).not.toEqual(
      group(12, '', 'a,b,c,d,e,f,g,h,i,j'),
    );
  });
});

describe('shares are exact in every full window', () => {
  const tally = (lines: readonly string[]): Map<string, number> => {
    const out = new Map<string, number>();
    for (const line of lines) out.set(line, (out.get(line) ?? 0) + 1);
    return out;
  };

  it('a whole-number percent holds at every hundred rows', () => {
    const config = tdc('en', seq('T', '<gen type="text" value="x,y,z" percent="50,30,20"/>'), [
      'T',
    ]);
    for (const k of [1, 3, 7]) {
      const lines = render(config, 100 * k, 2);
      expect(tally(lines)).toEqual(
        new Map([
          ['x', 50 * k],
          ['y', 30 * k],
          ['z', 20 * k],
        ]),
      );
    }
  });

  it('a plain list of three holds at every 300 rows', () => {
    const config = tdc('en', seq('T', '<gen type="text" value="p,q,r"/>'), ['T']);
    const lines = render(config, 600, 1);
    expect(tally(lines)).toEqual(
      new Map([
        ['p', 200],
        ['q', 200],
        ['r', 200],
      ]),
    );
  });

  it('a mix and a child under a parent hold their shares over whole windows', () => {
    const config = tdc(
      'en',
      '<mix name="M" percent="30,70"><case><data>A</data></case><case><data>B</data></case></mix>' +
        GENDER +
        seq('C', '<gen type="text" value="k,l" percent="25,75"/>', ' parent="G.a"'),
      ['M', 'C'],
    );
    // G is a 50/30/20 deck, so 400 rows hold 200 of `a` — four whole windows of C's deck.
    const lines = render(config, 400, 1);
    const mixes = tally(lines.map((l) => l.split('|')[0] ?? ''));
    expect(mixes).toEqual(
      new Map([
        ['A', 120],
        ['B', 280],
      ]),
    );
    const children = tally(lines.map((l) => l.split('|')[1] ?? '').filter((v) => v !== ''));
    expect(children).toEqual(
      new Map([
        ['k', 50],
        ['l', 150],
      ]),
    );
  });
});

describe('the shared prefix cases pin the same property for every port', () => {
  interface SharedCase {
    readonly name: string;
    readonly expected: readonly string[];
  }
  const file = JSON.parse(readFileSync(join(CASES_DIR, 'deck-prefix.json'), 'utf8')) as {
    cases: readonly SharedCase[];
  };
  const byName = new Map(file.cases.map((c) => [c.name, c.expected]));
  const pairs = file.cases
    .filter((c) => c.name.endsWith('-at-8'))
    .map((c) => c.name.slice(0, -'-at-8'.length));

  it('holds a short and a long run of every construct', () => {
    expect(pairs.length).toBeGreaterThanOrEqual(10);
    for (const name of pairs) expect(byName.has(`${name}-at-30`), name).toBe(true);
  });

  it.each(pairs)('%s: the 8-row case is the head of the 30-row case', (name) => {
    const short = byName.get(`${name}-at-8`) ?? [];
    const long = byName.get(`${name}-at-30`) ?? [];
    expect(short).toHaveLength(8);
    expect(long).toHaveLength(30);
    expect(long.slice(0, 8)).toEqual(short);
  });
});
