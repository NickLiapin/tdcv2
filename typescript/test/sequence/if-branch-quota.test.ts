/**
 * A share inside an `if=` branch is a quota over THE ROWS THAT BRANCH TAKES (#74).
 *
 * Every branch used to be dealt over the whole run, and the condition only picked
 * which rows kept their value. `percent="70,20,10"` was then exact over all the
 * rows — the ones the condition turned away included — and whatever subset the
 * condition kept came out near the share, never on it: 339/104/57 out of 500
 * where `<switch>` on the same rows gave 350/100/50.
 *
 * An `if=` branch now follows the `<switch>` rule (see switch-branch-quota.test.ts):
 *
 * - A branch keyed on ONE value of a plain list — `if="G == 'Male'"`, and every
 *   branch before it a test of the same column — is the subset
 *   `parent="G.Male"` names. Both engines number it by the rank in G's deck, so
 *   it streams and the two agree row for row.
 * - Any other condition with a share in the branch is numbered in row order,
 *   which only the in-memory engine can do; the router sends the config there.
 *
 * As in the switch test, one seed proves nothing: the old behaviour landed on the
 * right count by luck now and then. Each test sweeps seeds and asks for the same
 * count EVERY time.
 */
import { describe, expect, it } from 'vitest';

import { TDC } from '../../src/index.js';

function rowsOf(config: string): string[] {
  return new TDC({ configString: config }).toString().split('\n').filter(Boolean);
}

function perSeedRows(config: (seed: string) => string, seeds = 20): string[][] {
  const runs: string[][] = [];
  for (let s = 0; s < seeds; s++) runs.push(rowsOf(config(`s${String(s)}`)));
  return runs;
}

/** The distinct tallies of `value` across the seeds — exactness is a set of one. */
function tallies(runs: readonly string[][], value: string): Set<number> {
  return new Set(runs.map((rows) => rows.filter((r) => r === value).length));
}

const engineAttr = (engine?: string): string => (engine === undefined ? '' : ` engine="${engine}"`);

/** 200 rows, a hundred of them Male; the Male branch spends 20% on SPECIAL. */
const SIMPLE = (seed: string, engine?: string): string => `<tdc>
  <env count="200" seed="${seed}" local="en"${engineAttr(engine)}>
    <sequence name="G"><gen type="text" value="Male,Female" percent="50,50"/></sequence>
    <sequence name="D">
      <gen type="text" value="SPECIAL,ordinary" percent="20,80" if="G == 'Male'"/>
      <gen type="text" value="other" if="G == 'Female'"/>
    </sequence>
  </env>
  <block><line><data>\${{G}},\${{D}}</data></line></block>
</tdc>`;

describe('a share inside an if= branch keyed on one value', () => {
  it('is a quota over the branch, not over the run', () => {
    expect(
      tallies(
        perSeedRows((s) => SIMPLE(s)),
        'Male,SPECIAL',
      ),
    ).toEqual(new Set([20]));
  });

  it('gives the same rows on the in-memory and the streaming engine', () => {
    const memory = perSeedRows((s) => SIMPLE(s, '1'));
    expect(memory).toEqual(perSeedRows((s) => SIMPLE(s, '2')));
    expect(tallies(memory, 'Male,SPECIAL')).toEqual(new Set([20]));
  });

  it('reads G.Male and a bare word the same way as a quoted value', () => {
    // The docs write a branch as `if="Gender.Male"`; `G == Male` compares with
    // the word. Both name one value's rows, so both are dealt over them.
    for (const cond of ['G.Male', 'G == Male']) {
      const config = (seed: string, engine?: string): string =>
        SIMPLE(seed, engine).replace(`if="G == 'Male'"`, `if="${cond}"`);
      const memory = perSeedRows((s) => config(s, '1'), 5);
      expect(memory, cond).toEqual(perSeedRows((s) => config(s, '2'), 5));
      expect(memory, cond).toEqual(perSeedRows((s) => SIMPLE(s, '1'), 5));
      expect(tallies(memory, 'Male,SPECIAL'), cond).toEqual(new Set([20]));
    }
  });

  it('deals a later branch over its own value too', () => {
    // The second branch's rows are G == 'Female' minus whatever the first took,
    // which is nothing — still one value's rows, still rankable.
    const config = (seed: string, engine?: string): string => `<tdc>
  <env count="200" seed="${seed}" local="en"${engineAttr(engine)}>
    <sequence name="G"><gen type="text" value="Male,Female" percent="50,50"/></sequence>
    <sequence name="D">
      <gen type="text" value="m" if="G == 'Male'"/>
      <gen type="text" value="RARE,usual" percent="10,90" if="G === 'Female'"/>
    </sequence>
  </env>
  <block><line><data>\${{G}},\${{D}}</data></line></block>
</tdc>`;
    const memory = perSeedRows((s) => config(s, '1'));
    expect(memory).toEqual(perSeedRows((s) => config(s, '2')));
    expect(tallies(memory, 'Female,RARE')).toEqual(new Set([10]));
  });

  it('spends an unweighted list evenly over the branch, on both engines', () => {
    // As a single-key <case> does: the whole branch is the subset, not only a
    // branch that declares a percentage.
    const config = (seed: string, engine: string): string => `<tdc>
  <env count="200" seed="${seed}" local="en" engine="${engine}">
    <sequence name="G"><gen type="text" value="M,F" percent="50,50"/></sequence>
    <sequence name="N"><gen type="text" value="a,b,c,d" if="G == 'M'"/></sequence>
  </env>
  <block><line><data>\${{G}}-\${{N}}</data></line></block>
</tdc>`;
    const memory = perSeedRows((s) => config(s, '1'));
    expect(memory).toEqual(perSeedRows((s) => config(s, '2')));
    for (const rows of memory) {
      for (const v of ['a', 'b', 'c', 'd'])
        expect(rows.filter((r) => r === `M-${v}`)).toHaveLength(25);
    }
  });
});

describe("a branch keyed on a compound's field", () => {
  // A compound's field is dealt from its own deck, and both engines number a branch
  // by it — the in-memory engine from the field's layout, the streaming engines
  // from the field advertised as a parent. 200 rows: P.g is M on exactly 100, and
  // the branch deals a,b,c,d over those hundred ranks, 25 each.
  const P =
    '<sequence name="P"><gen name="g" type="text" value="M,F"/><gen name="h" type="number" value="1..9"/></sequence>';
  const config =
    (body: string) =>
    (seed: string, engine?: string): string => `<tdc>
  <env count="200" seed="${seed}" local="en"${engineAttr(engine)}>${P}${body}</env>
  <block><line><data>\${{P.g}} \${{D}}</data></line></block>
</tdc>`;

  it.each([
    [
      'an if= branch',
      `<sequence name="D"><gen type="text" value="a,b,c,d" if="P.g == 'M'"/></sequence>`,
    ],
    [
      'a single-key <case>',
      '<switch name="D" on="P.g"><case is="M"><gen type="text" value="a,b,c,d"/></case></switch>',
    ],
  ])('%s is exact and the same on both engines', (_label, body) => {
    const memory = perSeedRows((s) => config(body)(s, '1'), 5);
    expect(perSeedRows((s) => config(body)(s, '2'), 5)).toEqual(memory);
    for (const v of ['a', 'b', 'c', 'd']) expect(tallies(memory, `M ${v}`)).toEqual(new Set([25]));
  });

  it('is not numbered by a field <distinct> rearranged, on either engine', () => {
    // After <distinct> the field's deck no longer says which row holds which value.
    const body =
      '<sequence name="Q"><distinct><gen name="g" type="text" value="X,Y"/><gen name="h" type="text" value="X,Y"/></distinct></sequence>' +
      '<switch name="D" on="Q.g"><case is="X"><gen type="text" value="a,b,c,d"/></case></switch>';
    const distinct = (seed: string, engine: string): string =>
      config(body)(seed, engine).replace('${{P.g}}', '${{Q.g}}');
    expect(perSeedRows((s) => distinct(s, '1'), 5)).toEqual(
      perSeedRows((s) => distinct(s, '2'), 5),
    );
  });
});

describe('a share inside an if= branch the streaming engines cannot number', () => {
  /** Four values a quarter each; the branch takes two of them — a hundred rows of 200. */
  const UNION = (seed: string, engine?: string): string => `<tdc>
  <env count="200" seed="${seed}" local="en"${engineAttr(engine)}>
    <sequence name="X"><gen type="text" value="a,b,c,d"/></sequence>
    <sequence name="D">
      <gen type="text" value="SPECIAL,ordinary" percent="20,80" if="X == 'a' || X == 'b'"/>
    </sequence>
  </env>
  <block><line><data>\${{D}}</data></line></block>
</tdc>`;

  it('is still a quota over the branch', () => {
    expect(
      tallies(
        perSeedRows((s) => UNION(s)),
        'SPECIAL',
      ),
    ).toEqual(new Set([20]));
  });

  it('is refused by the streaming engine rather than approximated', () => {
    expect(() => rowsOf(UNION('s0', '2'))).toThrow(/a percentage inside the if= branch/);
  });

  it('counts the fallback branch over the rows it takes', () => {
    const config = (seed: string): string => `<tdc>
  <env count="200" seed="${seed}" local="en">
    <sequence name="G"><gen type="text" value="M,F" percent="50,50"/></sequence>
    <sequence name="D">
      <gen type="text" value="m" if="G == 'M'"/>
      <gen type="text" value="RARE,usual" percent="10,90"/>
    </sequence>
  </env>
  <block><line><data>\${{G}},\${{D}}</data></line></block>
</tdc>`;
    expect(tallies(perSeedRows(config), 'F,RARE')).toEqual(new Set([10]));
  });
});

describe('a weighted choice in advanced_regex inside a branch (#74)', () => {
  const tally = (rows: readonly string[]): Record<string, number> => {
    const out: Record<string, number> = {};
    for (const r of rows) {
      const k = r.slice(0, 2);
      out[k] = (out[k] ?? 0) + 1;
    }
    return out;
  };

  it('is exact over an if= branch', () => {
    const rows = rowsOf(`<tdc><env count="1000" seed="h6" local="en">
<sequence name="X"><gen type="text" value="a,b"/></sequence>
<sequence name="P"><gen type="advanced_regex" value="(?%{70:RU;20:US;10:DE})-[0-9]{2}" if="X == 'a'"/></sequence>
</env><block><line><data>\${{P}}</data></line></block></tdc>`);
    expect(tally(rows)).toEqual({ RU: 350, US: 100, DE: 50 });
  });

  it('is exact over a multi-key <case>', () => {
    const rows = rowsOf(`<tdc><env count="1000" seed="h6" local="en">
<sequence name="X"><gen type="text" value="a,b,c,d"/></sequence>
<switch name="P" on="X"><case is="a|b"><gen type="advanced_regex" value="(?%{70:RU;20:US;10:DE})-[0-9]{2}"/></case></switch>
</env><block><line><data>\${{P}}</data></line></block></tdc>`);
    expect(tally(rows)).toEqual({ RU: 350, US: 100, DE: 50 });
  });

  it('is exact over <default>', () => {
    const rows = rowsOf(`<tdc><env count="1000" seed="h6" local="en">
<sequence name="X"><gen type="text" value="a,b"/></sequence>
<switch name="P" on="X"><case is="b"><data>-</data></case><default><gen type="advanced_regex" value="(?%{70:RU;20:US;10:DE})-[0-9]{2}"/></default></switch>
</env><block><line><data>\${{P}}</data></line></block></tdc>`);
    expect(tally(rows)).toEqual({ '-': 500, RU: 350, US: 100, DE: 50 });
  });
});
