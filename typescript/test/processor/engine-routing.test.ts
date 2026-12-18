/**
 * Which engine the router picks — one case per row of the table in
 * `docs/guides/large-outputs.mdx`.
 *
 * The table is a promise about memory: a reader sizing a billion-row run decides
 * from it whether the machine needs 1 GB or 64. Two of its rows named the wrong
 * engine — a `uniq` counter and an env-level `<uniq>` group were listed as
 * in-memory and growing with `count`, while the router has always sent both to
 * the exact on-disk engine, bounded. Nothing could have caught that: the page
 * states the routing in prose, and prose is not run.
 *
 * These assertions are the table. A row that changes here has to change there.
 */

import { describe, expect, it } from 'vitest';

import type { OpenCloseElementContext } from '../../src/generated/TDCParser.js';
import { parse } from '../../src/parser/index.js';
import { resolveEngineSelection, resolveRenderEngine } from '../../src/processor/render.js';
import {
  elementKind,
  elementName,
  extractAttrs,
  findChildElement,
} from '../../src/processor/walk.js';
import { extractEnvUniqGroups, extractSequenceSpecs } from '../../src/sequence/index.js';

/** The engine `mode="disk"` (the default) resolves to for this `<env>` body. */
function engineFor(envBody: string): number {
  const source = `<tdc><env count="5" seed="s" local="en">${envBody}</env><block><line><data>x</data></line></block></tdc>`;
  const { tree, diagnostics } = parse(source);
  // A probe that did not parse would route nothing and pass by accident.
  expect(
    diagnostics,
    `the probe config itself must parse: ${diagnostics[0]?.message ?? ''}`,
  ).toHaveLength(0);

  let tdc: OpenCloseElementContext | undefined;
  for (const el of tree.element()) {
    const kind = elementKind(el);
    if (kind?.kind === 'open' && elementName(kind.node) === 'tdc') tdc = kind.node;
  }
  if (!tdc) throw new Error('the probe must find its own <tdc>');
  const env = findChildElement(tdc.content(), 'env');
  if (!env) throw new Error('the probe must find its own <env>');
  return resolveRenderEngine(
    resolveEngineSelection(extractAttrs(env.attr()), {}),
    extractSequenceSpecs(env),
    extractEnvUniqGroups(env),
  );
}

const DRAWN = '<gen type="number" value="1..1000"/>';

describe('the uniq routing table', () => {
  it('uniq="true" on one drawn column — in-memory', () => {
    expect(engineFor(`<sequence name="K" uniq="true">${DRAWN}</sequence>`)).toBe(1);
  });

  it('uniq="true" on a column composed of a drawn part and literals — in-memory', () => {
    expect(engineFor(`<sequence name="K" uniq="true">${DRAWN}<data>-x</data></sequence>`)).toBe(1);
  });

  it('uniq="true" on a counter — exact on-disk', () => {
    expect(
      engineFor('<sequence name="K" uniq="true"><gen type="increment" value="1"/></sequence>'),
    ).toBe(3);
  });

  it('uniq="true" on a compound sequence — exact on-disk', () => {
    expect(
      engineFor(
        '<sequence name="K" uniq="true"><gen name="A" type="number" value="1..99"/><gen name="B" type="number" value="1..99"/></sequence>',
      ),
    ).toBe(3);
  });

  it('an env-level <uniq> group — exact on-disk', () => {
    expect(
      engineFor(
        `<uniq><sequence name="A">${DRAWN}</sequence><sequence name="B">${DRAWN}</sequence></uniq>`,
      ),
    ).toBe(3);
  });

  it('no form of uniq lands on the fast streaming engine', () => {
    // The page states this in bold, and it is the claim a reader acts on when
    // they reach for uniq on a large run.
    const forms = [
      `<sequence name="K" uniq="true">${DRAWN}</sequence>`,
      `<sequence name="K" uniq="true">${DRAWN}<data>-x</data></sequence>`,
      '<sequence name="K" uniq="true"><gen type="increment" value="1"/></sequence>',
      '<sequence name="K" uniq="true"><gen name="A" type="number" value="1..99"/><gen name="B" type="number" value="1..99"/></sequence>',
      `<uniq><sequence name="A">${DRAWN}</sequence><sequence name="B">${DRAWN}</sequence></uniq>`,
    ];
    for (const form of forms) expect(engineFor(form)).not.toBe(2);
  });
});

describe('a parent filter', () => {
  // `parent="Name.Value"` asks about the row: it either drew that value or it did
  // not. `parent="Name"` asks about the finished column — the rows where the parent
  // produced anything — which the streaming builder refuses. Deciding it HERE is the
  // whole point: on the single-threaded path the refusal was caught and the run fell
  // back to memory, but `--jobs` hands each worker a forced streaming engine with
  // nowhere to fall back to. So the documentation page's own valueless-`parent`
  // example wrote 99,999 rows and exited 0, then wrote a ZERO-BYTE file and exited 1
  // at 100,000 — the row count where a run parallelises itself.
  const PARENT = `<sequence name="P"><gen type="text" value="US,UK"/></sequence>`;

  it('parent="Name.Value" — the row decides, so it streams', () => {
    expect(engineFor(`${PARENT}<sequence name="C" parent="P.US">${DRAWN}</sequence>`)).toBe(2);
  });

  it('a bare parent="Name" — in-memory, whatever the job count', () => {
    expect(engineFor(`${PARENT}<sequence name="C" parent="P">${DRAWN}</sequence>`)).toBe(1);
  });

  it('a trailing dot is a bare parent too', () => {
    expect(engineFor(`${PARENT}<sequence name="C" parent="P.">${DRAWN}</sequence>`)).toBe(1);
  });
});

describe('what still streams', () => {
  it('a plain drawn column', () => {
    expect(engineFor(`<sequence name="K">${DRAWN}</sequence>`)).toBe(2);
  });

  it('an env-level <distinct> group — distinct is not uniq', () => {
    // distinct asks about the row, not the finished column, so it stays on the
    // fast engine. The uniq claim above must not be read as covering it.
    expect(
      engineFor(
        `<distinct><sequence name="A">${DRAWN}</sequence><sequence name="B">${DRAWN}</sequence></distinct>`,
      ),
    ).toBe(2);
  });
});

describe('a share inside an if= branch (#74)', () => {
  const G = '<sequence name="G"><gen type="text" value="M,F" percent="50,50"/></sequence>';
  const SHARE = 'type="text" value="x,y" percent="20,80"';

  it('keyed on one value of a plain list — streams, as a single-key <case> does', () => {
    expect(engineFor(`${G}<sequence name="D"><gen ${SHARE} if="G == 'M'"/></sequence>`)).toBe(2);
  });

  it('the spellings the docs use — G.M, a bare word, != over two values — stream', () => {
    for (const cond of ['G.M', 'G == M', "G != 'F'", "'M' === G"]) {
      expect(
        engineFor(`${G}<sequence name="D"><gen ${SHARE} if="${cond}"/></sequence>`),
        cond,
      ).toBe(2);
    }
  });

  it('a second column or a function in the condition — in-memory', () => {
    for (const cond of ["G == 'M' && H == 'M'", 'abs(G) == 1', 'G == H']) {
      expect(
        engineFor(
          `${G}<sequence name="H"><gen type="text" value="M,F"/></sequence><sequence name="D"><gen ${SHARE} if="${cond}"/></sequence>`,
        ),
        cond,
      ).toBe(1);
    }
  });

  it('a later branch keyed on one value of the same list — streams', () => {
    expect(
      engineFor(
        `${G}<sequence name="D"><gen type="text" value="m" if="G == 'M'"/><gen ${SHARE} if="G === 'F'"/></sequence>`,
      ),
    ).toBe(2);
  });

  it('any other condition — in-memory', () => {
    expect(
      engineFor(`${G}<sequence name="D"><gen ${SHARE} if="G == 'M' || G == 'F'"/></sequence>`),
    ).toBe(1);
    expect(
      engineFor(
        `<sequence name="A">${DRAWN}</sequence><sequence name="D"><gen ${SHARE} if="A > 5"/></sequence>`,
      ),
    ).toBe(1);
  });

  it('a condition that fails on a value — in-memory, not a crash', () => {
    // `X % 0` throws when asked about a value; the rows report it, the router must not.
    expect(
      engineFor(
        `<sequence name="X"><gen type="text" value="1,2"/></sequence><sequence name="D"><gen ${SHARE} if="X % 0 == 1"/></sequence>`,
      ),
    ).toBe(1);
  });

  it('the fallback branch — in-memory', () => {
    expect(
      engineFor(
        `${G}<sequence name="D"><gen type="text" value="m" if="G == 'M'"/><gen ${SHARE}/></sequence>`,
      ),
    ).toBe(1);
  });

  it('a branch with no share, whatever its condition — streams', () => {
    expect(
      engineFor(
        `<sequence name="A">${DRAWN}</sequence><sequence name="D"><gen type="text" value="x,y" if="A > 5"/></sequence>`,
      ),
    ).toBe(2);
  });
});
