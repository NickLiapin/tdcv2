import { describe, expect, it } from 'vitest';

import { parseStrict } from '../../src/parser/index.js';
import {
  explainRenderEngine,
  needsExactEngine,
  render,
  resolveRenderEngine,
} from '../../src/processor/render.js';
import type { CaseSpec, GenSpec, SequenceSpec } from '../../src/sequence/index.js';

const NOW = new Date('2026-04-23T12:00:00Z').getTime();

/**
 * `advanced_regex` weighted choice `(?%{70:RU;20:US;10:DE})` must deliver its
 * documented EXACT percentages under the default (disk) engine, not just under
 * mode="memory". Its generator is batch-only (Hamilton over the whole column),
 * so — like percent-weighted `uniq` — it can't be produced lazily row-by-row:
 * the streaming engine must refuse it, and disk mode must route it to an exact
 * engine instead of silently collapsing every row into the top branch.
 */
const WEIGHTED = `
  <tdc>
    <env count="100" seed="wc" inject="\${{%}}">
      <sequence name="Country"><gen type="advanced_regex" value="(?%{70:RU;20:US;10:DE})-[0-9]{2}"/></sequence>
    </env>
    <block><line><data>\${{Country}}</data></line></block>
  </tdc>`;

/** Tally the two-letter country prefix (RU / US / DE) of each `XX-99` row. */
const prefixTally = (out: string): Record<string, number> => {
  const t: Record<string, number> = {};
  for (const l of out.split('\n').filter(Boolean)) {
    const prefix = l.split('-')[0] ?? '';
    t[prefix] = (t[prefix] ?? 0) + 1;
  }
  return t;
};

describe('advanced_regex weighted choice — exact percentages across engines', () => {
  it('the default (disk) engine gives EXACT 70/20/10, not 100/0/0', () => {
    expect(prefixTally(render(parseStrict(WEIGHTED), { now: NOW }))).toEqual({
      RU: 70,
      US: 20,
      DE: 10,
    });
  });

  it('every non-streaming engine agrees on the exact marginals', () => {
    // Engine 1 (memory) and Engine 3 (exact-on-disk) both materialize exactly.
    for (const engine of [1, 3] as const) {
      expect(prefixTally(render(parseStrict(WEIGHTED), { now: NOW, engine }))).toEqual({
        RU: 70,
        US: 20,
        DE: 10,
      });
    }
    // mode="memory" is Engine 1.
    expect(prefixTally(render(parseStrict(WEIGHTED), { now: NOW, mode: 'memory' }))).toEqual({
      RU: 70,
      US: 20,
      DE: 10,
    });
  });

  it('is deterministic on the default engine', () => {
    expect(render(parseStrict(WEIGHTED), { now: NOW })).toBe(
      render(parseStrict(WEIGHTED), { now: NOW }),
    );
  });

  it('the pure streaming engine refuses it rather than silently degrading', () => {
    // Forcing Engine 2 (engine="2" / --stream) is honored: it throws instead of
    // collapsing to 100/0/0, mirroring how percent-weighted uniq is refused.
    expect(() => render(parseStrict(WEIGHTED), { now: NOW, engine: 2 })).toThrow(
      /weighted choice/i,
    );
    expect(() => render(parseStrict(WEIGHTED), { now: NOW, stream: true })).toThrow(
      /weighted choice/i,
    );
  });

  it('also holds for a weighted choice as a compound field', () => {
    const dsl = `
      <tdc>
        <env count="100" seed="wc" inject="\${{%}}">
          <sequence name="P">
            <gen name="c" type="advanced_regex" value="(?%{70:RU;20:US;10:DE})"/>
            <gen name="n" type="increment" value="1"/>
          </sequence>
        </env>
        <block><line><data>\${{P.c}}-\${{P.n}}</data></line></block>
      </tdc>`;
    expect(prefixTally(render(parseStrict(dsl), { now: NOW }))).toEqual({ RU: 70, US: 20, DE: 10 });
  });
});

describe('advanced_regex weighted choice routing', () => {
  const advRegexGen = (pattern: string): GenSpec => ({
    type: 'advanced_regex',
    attrs: { value: pattern },
  });
  const advRegexSpec = (pattern: string): SequenceSpec => ({
    name: 'Country',
    gen: advRegexGen(pattern),
  });
  const WEIGHTED_GEN = advRegexGen('(?%{60:A;40:B})');
  const plain: CaseSpec = { parts: [{ kind: 'data', text: '-' }] };
  const holding: CaseSpec = { parts: [{ kind: 'gen', gen: WEIGHTED_GEN }] };
  const disk = (spec: SequenceSpec) => explainRenderEngine({ mode: 'disk' }, [spec], []);
  const inMemory = { engine: 1, why: '"P" has a weighted choice in advanced_regex' };

  // Engine 3 cannot build a weighted choice a row at a time either: its lazy build refused it
  // and the in-memory engine took over, every time. Routing it to engine 3 made `check` name an
  // engine that never ran, and under --jobs three implementations handed each worker that
  // refusal with nowhere to fall back to (#67).
  it('routes disk mode to the in-memory engine for a weighted choice', () => {
    expect(resolveRenderEngine({ mode: 'disk' }, [advRegexSpec('(?%{60:A;40:B})')], [])).toBe(1);
    expect(resolveRenderEngine({ mode: 'disk' }, [advRegexSpec('[A-Z]')], [])).toBe(2);
    expect(needsExactEngine([advRegexSpec('(?%{70:RU;20:US;10:DE})-[0-9]{2}')], [])).toBe(false);
  });

  it('engine 3 asked for by name runs it on engine 1 and says so', () => {
    expect(explainRenderEngine({ forced: 3 }, [advRegexSpec('(?%{60:A;40:B})')], [])).toEqual({
      engine: 1,
      why: '"Country" has a weighted choice in advanced_regex',
      downgraded: true,
    });
  });

  it('finds a weighted choice in a compound field', () => {
    const spec: SequenceSpec = {
      name: 'P',
      gens: [
        { name: 'c', gen: WEIGHTED_GEN },
        { name: 'n', gen: { type: 'increment', attrs: { value: '1' } } },
      ],
    };
    expect(disk(spec)).toEqual(inMemory);
  });

  it('finds a weighted choice in a part of a composed column', () => {
    const spec: SequenceSpec = {
      name: 'P',
      items: [
        { kind: 'gen', gen: WEIGHTED_GEN },
        { kind: 'text', text: '/' },
      ],
    };
    expect(disk(spec)).toEqual(inMemory);
  });

  it('finds a weighted choice in an if= branch', () => {
    expect(disk({ name: 'P', conditional: [{ cond: "X == 'a'", gen: WEIGHTED_GEN }] })).toEqual(
      inMemory,
    );
  });

  it('finds a weighted choice in a case of a <mix>', () => {
    const spec: SequenceSpec = {
      name: 'P',
      mixSpec: { attrs: { percent: '40,60' }, cases: [plain, holding] },
    };
    expect(disk(spec)).toEqual(inMemory);
  });

  it('finds a weighted choice in a <switch> branch, and in its <default>', () => {
    const entry = (value: CaseSpec) => ({ keys: ['a'], value });
    expect(disk({ name: 'P', switchSpec: { on: 'X', entries: [entry(holding)] } })).toEqual(
      inMemory,
    );
    expect(
      disk({ name: 'P', switchSpec: { on: 'X', entries: [entry(plain)], fallback: holding } }),
    ).toEqual(inMemory);
  });

  it('finds a weighted choice in a <switch> nested inside a <mix>', () => {
    const nested: CaseSpec = {
      parts: [
        { kind: 'switch', switchSpec: { on: 'X', entries: [{ keys: ['a'], value: holding }] } },
      ],
    };
    const spec: SequenceSpec = {
      name: 'P',
      mixSpec: { attrs: { percent: '40,60' }, cases: [plain, nested] },
    };
    expect(disk(spec)).toEqual(inMemory);
  });

  it('leaves a <mix> without one on the streaming engine', () => {
    const spec: SequenceSpec = {
      name: 'P',
      mixSpec: { attrs: { percent: '40,60' }, cases: [plain, plain] },
    };
    expect(disk(spec).engine).toBe(2);
  });
});
