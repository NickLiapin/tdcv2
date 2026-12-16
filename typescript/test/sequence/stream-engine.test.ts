import { describe, expect, it } from 'vitest';

import { parseStrict } from '../../src/parser/index.js';
import { render } from '../../src/processor/render.js';

const NOW = new Date('2026-04-23T12:00:00Z').getTime();

/** Engine 2 — the streaming (lazy, disk-friendly) engine via mode="stream". */
describe('Engine 2 — mode="stream"', () => {
  it('renders, is deterministic, and gives exact percentages with no array', () => {
    const dsl = `
      <tdc>
        <env count="200" seed="s" inject="\${{%}}" mode="stream">
          <sequence name="G"><gen type="text" value="M,F" percent="70,30"/></sequence>
          <sequence name="Id"><gen type="increment" value="1"/></sequence>
        </env>
        <block><line><data>\${{Id}}|\${{G}}</data></line></block>
      </tdc>`;
    const out = render(parseStrict(dsl), { now: NOW });
    expect(out).toBe(render(parseStrict(dsl), { now: NOW })); // deterministic

    const lines = out.split('\n').filter(Boolean);
    expect(lines).toHaveLength(200);

    const tally: Record<string, number> = {};
    for (const l of lines) {
      const g = l.split('|')[1]!;
      tally[g] = (tally[g] ?? 0) + 1;
    }
    expect(tally).toEqual({ M: 140, F: 60 }); // EXACT 70/30, no array

    // counter is sequential 1..200
    expect(lines[0]!.split('|')[0]).toBe('1');
    expect(lines[199]!.split('|')[0]).toBe('200');
  });

  it('resolves independent generators (number range) per row', () => {
    const dsl = `
      <tdc>
        <env count="50" seed="s" inject="\${{%}}" mode="stream">
          <sequence name="Age"><gen type="number" value="18..65"/></sequence>
        </env>
        <block><line><data>\${{Age}}</data></line></block>
      </tdc>`;
    const lines = render(parseStrict(dsl), { now: NOW }).split('\n').filter(Boolean);
    expect(lines).toHaveLength(50);
    for (const l of lines) {
      const n = Number(l);
      expect(n).toBeGreaterThanOrEqual(18);
      expect(n).toBeLessThanOrEqual(65);
    }
  });

  it('handles compound sequences', () => {
    const dsl = `
      <tdc>
        <env count="4" seed="s" inject="\${{%}}" mode="stream">
          <sequence name="P">
            <gen name="a" type="text" value="x,y" percent="50,50"/>
            <gen name="b" type="increment" value="0"/>
          </sequence>
        </env>
        <block><line><data>\${{P.a}}\${{P.b}}</data></line></block>
      </tdc>`;
    const lines = render(parseStrict(dsl), { now: NOW }).split('\n').filter(Boolean);
    expect(lines).toHaveLength(4);
    // b is a sequential counter 0..3
    expect(lines.map((l) => l.slice(1))).toEqual(['0', '1', '2', '3']);
  });

  it('errors clearly on features not yet supported in stream mode', () => {
    // A parent that is NOT a finite-value (text) sequence can't be nested under.
    const badParentDsl = `
      <tdc>
        <env count="10" seed="s" inject="\${{%}}" mode="stream">
          <sequence name="N"><gen type="number" value="1..100"/></sequence>
          <sequence name="C" parent="N.50"><gen type="text" value="x,y"/></sequence>
        </env>
        <block><line><data>\${{C}}</data></line></block>
      </tdc>`;
    expect(() => render(parseStrict(badParentDsl), { now: NOW })).toThrow(/stream mode/i);

    // percent on a uniq column. `uniq` of any shape is refused here now (it
    // rearranges finished columns), which subsumes the older percent-specific
    // refusal — so the message to look for is the rearrangement, not percent.
    const pctUniqDsl = `
      <tdc>
        <env count="4" seed="s" inject="\${{%}}" mode="stream">
          <sequence name="P" uniq="true">
            <gen name="a" type="text" value="x,y" percent="70,30"/>
            <gen name="b" type="text" value="m,n"/>
          </sequence>
        </env>
        <block><line><data>\${{P.a}}\${{P.b}}</data></line></block>
      </tdc>`;
    expect(() => render(parseStrict(pctUniqDsl), { now: NOW })).toThrow(/rearrangement/i);

    /*
     * env-level <uniq> is NOT in this list: the streaming engine does it now.
     * This one still refuses, for a different reason — percentages make the
     * column a multiset, so 70/30 over four rows draws x three times and only
     * three tuples can start with an x. The refusal is about that row, and it
     * says what to change rather than naming an unsupported feature.
     */
    const pctEnvUniqDsl = `
      <tdc>
        <env count="4" seed="s" inject="\${{%}}" mode="stream">
          <uniq>
            <sequence name="A"><gen type="text" value="x,y" percent="70,30"/></sequence>
            <sequence name="B"><gen type="text" value="m,n"/></sequence>
          </uniq>
        </env>
        <block><line><data>\${{A}}\${{B}}</data></line></block>
      </tdc>`;
    expect(() => render(parseStrict(pctEnvUniqDsl), { now: NOW })).toThrow(/too tight to repair/i);
  });

  it('the { stream: true } render option (CLI --stream) forces Engine 2', () => {
    // No mode attr — the option overrides.
    const dsl = `
      <tdc>
        <env count="100" seed="s" inject="\${{%}}">
          <sequence name="G"><gen type="text" value="M,F" percent="70,30"/></sequence>
        </env>
        <block><line><data>\${{G}}</data></line></block>
      </tdc>`;
    const tally: Record<string, number> = {};
    for (const l of render(parseStrict(dsl), { now: NOW, stream: true })
      .split('\n')
      .filter(Boolean)) {
      tally[l] = (tally[l] ?? 0) + 1;
    }
    expect(tally).toEqual({ M: 70, F: 30 }); // exact 70/30 → streaming engine ran
  });

  it('the same config without mode="stream" still uses the in-memory engine', () => {
    const dsl = `
      <tdc>
        <env count="6" seed="s" inject="\${{%}}">
          <sequence name="G"><gen type="text" value="M,F" percent="50,50"/></sequence>
        </env>
        <block><line><data>\${{G}}</data></line></block>
      </tdc>`;
    // (in-memory path unchanged) — just confirm it renders 6 rows.
    expect(render(parseStrict(dsl), { now: NOW }).split('\n').filter(Boolean)).toHaveLength(6);
  });
});

/** Engine 2 — parent-child (nesting): nested exact distributions. */
describe('Engine 2 — parent-child in stream mode', () => {
  it('a child is active only on matching rows, exact within its subset', () => {
    const dsl = `
      <tdc>
        <env count="1000" seed="s" inject="\${{%}}" mode="stream">
          <sequence name="Gender"><gen type="text" value="M,F" percent="70,30"/></sequence>
          <sequence name="MaleName" parent="Gender.M"><gen type="text" value="Ivan,Pavel" percent="50,50"/></sequence>
          <sequence name="FemaleName" parent="Gender.F"><gen type="text" value="Anna,Olga" percent="50,50"/></sequence>
        </env>
        <block><line><data>\${{Gender}}:\${{MaleName}}\${{FemaleName}}</data></line></block>
      </tdc>`;
    const out = render(parseStrict(dsl), { now: NOW });
    expect(out).toBe(render(parseStrict(dsl), { now: NOW })); // deterministic

    const lines = out.split('\n').filter(Boolean);
    expect(lines).toHaveLength(1000);
    const gender: Record<string, number> = {};
    const name: Record<string, number> = {};
    for (const l of lines) {
      const [g, nm] = l.split(':');
      gender[g!] = (gender[g!] ?? 0) + 1;
      name[nm!] = (name[nm!] ?? 0) + 1;
      if (g === 'M')
        expect(['Ivan', 'Pavel']).toContain(nm); // no female name leaked
      else expect(['Anna', 'Olga']).toContain(nm);
    }
    expect(gender).toEqual({ M: 700, F: 300 }); // parent exact over ten windows
    // children exact WITHIN their subset: a child reads its deck at the row's rank among
    // the parent's rows, so 700 male rows are seven windows → 350/350; 300 → 150/150
    expect(name).toEqual({ Ivan: 350, Pavel: 350, Anna: 150, Olga: 150 });
  });

  it('nests to a grandchild (matryoshka)', () => {
    const dsl = `
      <tdc>
        <env count="400" seed="s" inject="\${{%}}" mode="stream">
          <sequence name="A"><gen type="text" value="p,q" percent="50,50"/></sequence>
          <sequence name="B" parent="A.p"><gen type="text" value="x,y" percent="50,50"/></sequence>
          <sequence name="C" parent="B.x"><gen type="text" value="m,n" percent="50,50"/></sequence>
        </env>
        <block><line><data>\${{A}}\${{B}}\${{C}}</data></line></block>
      </tdc>`;
    const lines = render(parseStrict(dsl), { now: NOW }).split('\n').filter(Boolean);
    // A: 200 p / 200 q. B on p (200): 100 x / 100 y. C on B.x (100, one full window): 50 / 50.
    const cTally: Record<string, number> = {};
    for (const l of lines) {
      const c = l.charAt(2); // third char = C's value (empty when inactive)
      if (c) cTally[c] = (cTally[c] ?? 0) + 1;
    }
    expect(cTally).toEqual({ m: 50, n: 50 }); // grandchild exact over its subset
  });
});

/** Engine 2 — uniq (mixed-radix over a Feistel-permuted combination index). */
/**
 * `uniq` and the streaming engine — where the line now falls.
 *
 * A group REARRANGES whole columns so each keeps its multiset, which is a
 * promise about the FINISHED column, and Engine 2 resolves one row at a time.
 *
 * For an env-level `<uniq>` the promise is kept anyway, because the columns
 * stay seekable: each is already a function of the row number, the repeated
 * tuples are found by streaming them through an external sort, and only those
 * few rows are rearranged. Bounded memory, and the same bytes the in-memory
 * engine produces — pinned below.
 *
 * `uniq="true"` on ONE sequence is still refused: there the rearrangement is
 * of the gens inside a single compound column, which is not seekable the same
 * way. The router sends it to Engine 3.
 */
describe('uniq — one shape kept by the streaming engine, one still refused', () => {
  const seq = `
    <sequence name="P" uniq="true">
      <gen name="a" type="text" value="x,y,z"/>
      <gen name="b" type="text" value="m,n"/>
    </sequence>`;
  const product = new Set(['xm', 'xn', 'ym', 'yn', 'zm', 'zn']);

  const compound = (count: number, mode = ''): string => `
    <tdc>
      <env count="${String(count)}" seed="s" inject="\${{%}}" ${mode}>${seq}</env>
      <block><line><data>\${{P.a}}\${{P.b}}</data></line></block>
    </tdc>`;

  const envGroup = (count: number, mode = ''): string => `
    <tdc>
      <env count="${String(count)}" seed="s" inject="\${{%}}" ${mode}>
        <uniq>
          <sequence name="A"><gen type="text" value="x,y,z"/></sequence>
          <sequence name="B"><gen type="text" value="m,n"/></sequence>
        </uniq>
      </env>
      <block><line><data>\${{A}}\${{B}}</data></line></block>
    </tdc>`;

  it('uniq="true" on one sequence still refuses under mode="stream", and says what to do', () => {
    expect(() => render(parseStrict(compound(6, 'mode="stream"')), { now: NOW })).toThrow(
      /rearrangement/i,
    );
  });

  it('an env-level <uniq> holds under mode="stream" — same bytes as the default routing', () => {
    /*
     * The tightest case there is: six rows out of a 3x2 pool, so the answer has
     * to be the whole product and every single tuple has to land. Byte equality
     * with the default routing is the part worth pinning — it says the two
     * engines are interchangeable here, not merely that both produce SOMETHING
     * unique.
     */
    for (const count of [3, 4, 5, 6]) {
      const streamed = render(parseStrict(envGroup(count, 'mode="stream"')), { now: NOW });
      const lines = streamed.split('\n').filter(Boolean);
      expect(lines).toHaveLength(count);
      expect(new Set(lines).size).toBe(count); // no repeated tuple
      for (const l of lines) expect(product).toContain(l);
      expect(streamed).toBe(render(parseStrict(envGroup(count)), { now: NOW }));
    }
  });

  it('the default routing gives all-distinct tuples — the full product when count = capacity', () => {
    const out = render(parseStrict(compound(6)), { now: NOW });
    expect(out).toBe(render(parseStrict(compound(6)), { now: NOW })); // deterministic

    const lines = out.split('\n').filter(Boolean);
    expect(lines).toHaveLength(6);
    expect(new Set(lines).size).toBe(6); // no repeated tuple
    expect(new Set(lines)).toEqual(product); // exactly the 3×2 product
  });

  it('count < capacity still yields all-distinct tuples', () => {
    const lines = render(parseStrict(compound(4)), { now: NOW })
      .split('\n')
      .filter(Boolean);
    expect(lines).toHaveLength(4);
    expect(new Set(lines).size).toBe(4);
    for (const l of lines) expect(product).toContain(l);
  });

  it('errors before rendering when count exceeds capacity (infeasible)', () => {
    // Only 6 distinct combinations exist; 7 unique rows is impossible.
    expect(() => render(parseStrict(compound(7)), { now: NOW })).toThrow(/infeasible|combination/i);
  });

  it('env-level <uniq> (Form B) makes the tuple of separate sequences distinct', () => {
    const out = render(parseStrict(envGroup(6)), { now: NOW });
    expect(out).toBe(render(parseStrict(envGroup(6)), { now: NOW })); // deterministic
    const lines = out.split('\n').filter(Boolean);
    expect(lines).toHaveLength(6);
    expect(new Set(lines)).toEqual(product); // exactly the 3×2 product, no repeats
  });

  it('env-level <uniq> also errors before rendering when infeasible', () => {
    expect(() => render(parseStrict(envGroup(7)), { now: NOW })).toThrow(/infeasible|combination/i);
  });
});

/** Engine 2 — in-sequence <distinct> (row-local: fields differ within a row). */
describe('Engine 2 — <distinct> in stream mode', () => {
  it('two fields from the same 2-value list never coincide in a row', () => {
    const dsl = `
      <tdc>
        <env count="40" seed="s" inject="\${{%}}" mode="stream">
          <sequence name="P">
            <distinct>
              <gen name="A" type="text" value="X,Y"/>
              <gen name="B" type="text" value="X,Y"/>
            </distinct>
          </sequence>
        </env>
        <block><line><data>\${{P.A}}|\${{P.B}}</data></line></block>
      </tdc>`;
    const out = render(parseStrict(dsl), { now: NOW });
    expect(out).toBe(render(parseStrict(dsl), { now: NOW })); // deterministic
    const lines = out.split('\n').filter(Boolean);
    expect(lines).toHaveLength(40);
    for (const l of lines) {
      const [a, b] = l.split('|');
      expect(a).not.toBe(b); // never X|X or Y|Y
      expect(['X', 'Y']).toContain(a);
      expect(['X', 'Y']).toContain(b);
    }
  });

  it('errors when a group cannot be satisfied (3 distinct from a 2-value list)', () => {
    const dsl = `
      <tdc>
        <env count="5" seed="s" inject="\${{%}}" mode="stream">
          <sequence name="P">
            <distinct>
              <gen name="A" type="text" value="X,Y"/>
              <gen name="B" type="text" value="X,Y"/>
              <gen name="C" type="text" value="X,Y"/>
            </distinct>
          </sequence>
        </env>
        <block><line><data>\${{P.A}}\${{P.B}}\${{P.C}}</data></line></block>
      </tdc>`;
    expect(() => render(parseStrict(dsl), { now: NOW })).toThrow(/distinct/i);
  });

  it('env-level <distinct> around separate sequences differ within a row', () => {
    const dsl = `
      <tdc>
        <env count="40" seed="s" inject="\${{%}}" mode="stream">
          <distinct>
            <sequence name="Birth"><gen type="text" value="A,B"/></sequence>
            <sequence name="Live"><gen type="text" value="A,B"/></sequence>
          </distinct>
        </env>
        <block><line><data>\${{Birth}}|\${{Live}}</data></line></block>
      </tdc>`;
    const out = render(parseStrict(dsl), { now: NOW });
    expect(out).toBe(render(parseStrict(dsl), { now: NOW })); // deterministic
    const lines = out.split('\n').filter(Boolean);
    expect(lines).toHaveLength(40);
    for (const l of lines) {
      const [birth, live] = l.split('|');
      expect(birth).not.toBe(live); // city of birth != city of residence
      expect(['A', 'B']).toContain(birth);
      expect(['A', 'B']).toContain(live);
    }
  });
});

/** Engine 2 — <mix>: exact case percentages + nested cases assembled per row. */
describe('Engine 2 — <mix> in stream mode', () => {
  it('splits rows across cases with exact percentages', () => {
    const dsl = `
      <tdc>
        <env count="100" seed="s" inject="\${{%}}" mode="stream">
          <mix name="Code" percent="30,70">
            <case><data>A</data></case>
            <case><data>B</data></case>
          </mix>
        </env>
        <block><line><data>\${{Code}}</data></line></block>
      </tdc>`;
    const out = render(parseStrict(dsl), { now: NOW });
    expect(out).toBe(render(parseStrict(dsl), { now: NOW })); // deterministic
    const tally: Record<string, number> = {};
    for (const l of out.split('\n').filter(Boolean)) tally[l] = (tally[l] ?? 0) + 1;
    expect(tally).toEqual({ A: 30, B: 70 }); // exact
  });

  it('runs a case generator only within its case (counter counts within the case)', () => {
    const dsl = `
      <tdc>
        <env count="100" seed="s" inject="\${{%}}" mode="stream">
          <mix name="Code" percent="50,50">
            <case><data>A</data><gen type="increment" value="1"/></case>
            <case><data>B</data></case>
          </mix>
        </env>
        <block><line><data>\${{Code}}</data></line></block>
      </tdc>`;
    const lines = render(parseStrict(dsl), { now: NOW }).split('\n').filter(Boolean);
    expect(lines.filter((l) => l === 'B')).toHaveLength(50);
    // The counter runs over the 50 A-rows only → A1 … A50.
    expect(
      lines
        .filter((l) => l.startsWith('A'))
        .map((l) => Number(l.slice(1)))
        .sort((a, b) => a - b),
    ).toEqual(Array.from({ length: 50 }, (_, i) => i + 1));
  });

  it('nests a mix inside a case with exact sub-percentages', () => {
    const dsl = `
      <tdc>
        <env count="200" seed="s" inject="\${{%}}" mode="stream">
          <mix name="Code" percent="50,50">
            <case>
              <data>A</data>
              <mix percent="25,75">
                <case><data>X</data></case>
                <case><data>Y</data></case>
              </mix>
            </case>
            <case><data>B</data></case>
          </mix>
        </env>
        <block><line><data>\${{Code}}</data></line></block>
      </tdc>`;
    const tally: Record<string, number> = {};
    for (const l of render(parseStrict(dsl), { now: NOW }).split('\n').filter(Boolean)) {
      tally[l] = (tally[l] ?? 0) + 1;
    }
    // 100 A / 100 B; within the 100 A — one full window of the nested deck — 25 AX, 75 AY.
    expect(tally).toEqual({ AX: 25, AY: 75, B: 100 });
  });

  // `length="2,10-12" percent="85,15"` picks a length GROUP by exact quota over
  // the whole column. The streaming path resolves one row at a time, and a
  // Hamilton quota over a single cell always awards it to the largest share —
  // so this used to come out winner-take-all (1000/0, not 850/150), correct
  // only under mode="memory". Pinned across every engine, because the bug was
  // invisible unless you compared them.
  it('honours percent across length groups identically on every engine', () => {
    const dsl = (mode: string) => `
      <tdc>
        <env count="1000" seed="audit" inject="\${{%}}"${mode}>
          <sequence name="Num"><gen type="number" length="2,10-12" percent="85,15"/></sequence>
        </env>
        <block><line><data>\${{Num}}</data></line></block>
      </tdc>`;

    for (const mode of ['', ' mode="stream"', ' mode="memory"', ' mode="disk"']) {
      const lines = render(parseStrict(dsl(mode)), { now: NOW })
        .split('\n')
        .filter(Boolean);
      const short = lines.filter((l) => l.length === 2).length;
      const long = lines.filter((l) => l.length >= 10 && l.length <= 12).length;
      expect({ mode, short, long }).toEqual({ mode, short: 850, long: 150 });
    }
  });

  it('splits three length groups by exact quota, not by argmax', () => {
    const dsl = `
      <tdc>
        <env count="4000" seed="demo" inject="\${{%}}">
          <sequence name="N"><gen type="number" length="2,6,12" percent="70,20,10"/></sequence>
        </env>
        <block><line><data>\${{N}}</data></line></block>
      </tdc>`;
    const lines = render(parseStrict(dsl), { now: NOW }).split('\n').filter(Boolean);
    const by = (n: number) => lines.filter((l) => l.length === n).length;
    expect([by(2), by(6), by(12)]).toEqual([2800, 800, 400]);
  });
});
