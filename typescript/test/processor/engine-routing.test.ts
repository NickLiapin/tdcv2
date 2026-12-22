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

  it('uniq="true" on a counter, bare or glued to a literal — streams: it never repeats', () => {
    const counter = '<gen type="increment" value="1"/>';
    expect(engineFor(`<sequence name="K" uniq="true">${counter}</sequence>`)).toBe(2);
    expect(engineFor(`<sequence name="K" uniq="true"><data>ID-</data>${counter}</sequence>`)).toBe(
      2,
    );
  });

  it('uniq="true" on a compound of text lists — exact on-disk', () => {
    const fields =
      '<gen name="A" type="text" value="a,b,c"/><gen name="B" type="text" value="x,y,z"/>';
    expect(engineFor(`<sequence name="K" uniq="true">${fields}</sequence>`)).toBe(3);
    // A constant or a literal beside the fields moves nothing.
    for (const beside of ['<data name="k">v</data>', '<data>v</data>']) {
      expect(engineFor(`<sequence name="K" uniq="true">${fields}${beside}</sequence>`)).toBe(3);
    }
  });

  it('uniq="true" on a compound with any other field, or under a parent= — in-memory', () => {
    const text = '<gen name="A" type="text" value="a,b,c"/>';
    const number = '<gen name="B" type="number" value="1..99"/>';
    expect(engineFor(`<sequence name="K" uniq="true">${text}${number}</sequence>`)).toBe(1);
    expect(
      engineFor(
        `<sequence name="P"><gen type="text" value="1,2"/></sequence><sequence name="K" uniq="true" parent="P.1">${text}${text.replace('"A"', '"B"')}</sequence>`,
      ),
    ).toBe(1);
  });

  it('a <uniq> group over references to a pool — in-memory', () => {
    const pool =
      '<pool name="D" count="9"><sequence name="n"><gen type="increment" value="1"/></sequence></pool>';
    const ref = (name: string): string =>
      `<sequence name="${name}"><gen type="pool" value="D"/></sequence>`;
    expect(engineFor(`${pool}<uniq>${ref('A')}${ref('B')}</uniq>`)).toBe(1);
    // The same two under a <distinct>, and one under a parent=, are settled row by row.
    expect(engineFor(`${pool}<distinct>${ref('A')}${ref('B')}</distinct>`)).toBe(2);
    expect(
      engineFor(
        `${pool}<sequence name="P"><gen type="text" value="1,2"/></sequence><sequence name="A" parent="P.1"><gen type="pool" value="D"/></sequence>`,
      ),
    ).toBe(2);
  });

  it('an env-level <uniq> group — exact on-disk', () => {
    expect(
      engineFor(
        `<uniq><sequence name="A">${DRAWN}</sequence><sequence name="B">${DRAWN}</sequence></uniq>`,
      ),
    ).toBe(3);
  });

  it('no uniq that has anything to check lands on the fast streaming engine', () => {
    // The page states this in bold, and it is the claim a reader acts on when
    // they reach for uniq on a large run.
    const forms = [
      `<sequence name="K" uniq="true">${DRAWN}</sequence>`,
      `<sequence name="K" uniq="true">${DRAWN}<data>-x</data></sequence>`,
      '<sequence name="K" uniq="true"><gen name="A" type="number" value="1..99"/><gen name="B" type="number" value="1..99"/></sequence>',
      `<uniq><sequence name="A">${DRAWN}</sequence><sequence name="B">${DRAWN}</sequence></uniq>`,
    ];
    for (const form of forms) expect(engineFor(form)).not.toBe(2);
  });
});

describe('a parent filter', () => {
  // Whatever the parent is, a child's rows are the ones a question about the row picks, and the
  // streaming engine counts them in file order. A bare `parent="Name"` and a parent that is a
  // number used to go to memory, whatever the row count.
  const PARENT = `<sequence name="P"><gen type="text" value="US,UK"/></sequence>`;

  it('parent="Name.Value", a bare parent="Name" and a trailing dot — all stream', () => {
    for (const parent of ['P.US', 'P', 'P.']) {
      expect(
        engineFor(`${PARENT}<sequence name="C" parent="${parent}">${DRAWN}</sequence>`),
        parent,
      ).toBe(2);
    }
  });

  it('a parent that is not a list of values — streams', () => {
    expect(
      engineFor(
        `<sequence name="N">${DRAWN}</sequence><sequence name="C" parent="N.3"><gen type="text" value="x,y" percent="20,80"/></sequence>`,
      ),
    ).toBe(2);
  });
});

describe('what still streams', () => {
  it('a plain drawn column', () => {
    expect(engineFor(`<sequence name="K">${DRAWN}</sequence>`)).toBe(2);
  });

  it('an env-level <distinct> group over a <mix>, a <switch>, an if= and a glued literal', () => {
    const subject = '<sequence name="S"><gen type="text" value="a,b"/></sequence>';
    const members = [
      '<mix name="M" percent="50,50"><case><data>a</data></case><case><data>b</data></case></mix>',
      '<switch name="M" on="S"><case is="a"><data>1</data></case></switch>',
      `<sequence name="M"><gen if="S == 'a'" type="text" value="1,2"/></sequence>`,
      '<sequence name="M"><data>x</data><gen type="text" value="1,2"/></sequence>',
    ];
    for (const member of members) {
      const group = `<distinct>${member}<sequence name="B">${DRAWN}</sequence></distinct>`;
      expect(engineFor(`${subject}${group}`), member).toBe(2);
    }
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

describe('a share inside a branch', () => {
  // A branch is dealt over the rows it takes, counted in file order, whatever picks them.
  const G = '<sequence name="G"><gen type="text" value="M,F,X" percent="50,30,20"/></sequence>';
  const H = '<sequence name="H"><gen type="text" value="M,F"/></sequence>';
  const N = `<sequence name="N">${DRAWN}</sequence>`;
  const SHARE = '<gen type="text" value="x,y" percent="20,80"/>';
  const branch = (cond: string): string =>
    `<sequence name="D">${SHARE.replace('/>', ` if="${cond}"/>`)}</sequence>`;

  it('an if= branch — streams, whatever its condition', () => {
    for (const cond of [
      "G == 'M'",
      'G.M',
      "G != 'F'",
      "G == 'M' || G == 'F'",
      "G == 'M' && H == 'M'",
      'G == H',
      'N > 5',
    ]) {
      expect(engineFor(`${G}${H}${N}${branch(cond)}`), cond).toBe(2);
    }
  });

  it('the branch with no if= — streams', () => {
    expect(
      engineFor(
        `${G}<sequence name="D"><gen type="text" value="m" if="G == 'M'"/>${SHARE}</sequence>`,
      ),
    ).toBe(2);
  });

  it('a <case> with several keys, <default>, a nested <switch> — all stream', () => {
    for (const body of [
      `<switch name="D" on="G"><case is="M|F">${SHARE}</case></switch>`,
      `<switch name="D" on="G"><case is="M"><data>m</data></case><default>${SHARE}</default></switch>`,
      `<switch name="D" on="N"><case is="3">${SHARE}</case></switch>`,
      `<switch name="D" on="G"><case is="M"><switch on="H"><case is="M">${SHARE}</case></switch></case></switch>`,
    ]) {
      expect(engineFor(`${G}${H}${N}${body}`), body).toBe(2);
    }
  });

  it('a condition that fails on a value — the router does not crash on it', () => {
    // `X % 0` throws when asked about a value; the rows report it, the router must not.
    expect(
      engineFor(
        `<sequence name="X"><gen type="text" value="1,2"/></sequence>${branch('X % 0 == 1')}`,
      ),
    ).toBe(2);
  });
});
