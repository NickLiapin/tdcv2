/**
 * The engine the router names is the engine that builds the config.
 *
 * A streaming engine that meets a shape it cannot build hands the run to the in-memory one, so on
 * one thread nobody sees that the router was wrong — `check` prints an engine that never ran, and
 * the memory grows with the row count. A run split into parts has no such way out: the parts are
 * given the engine by name, and in three of the five implementations the run stopped at 100,000
 * rows with a refusal nobody had asked for.
 *
 * So the way out is watched here, and it must never be taken: not by any shared case, and not by a
 * generator the streaming engines cannot build, wherever in a sequence it is written.
 */

import { mkdtempSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

import { beforeEach, describe, expect, it, vi } from 'vitest';

import { CASES_DIR, type FixtureCase, readFixtureFiles } from '../../scripts/shared-fixtures.js';
import { TDC } from '../../src/lib/tdc.js';
import type * as StreamBuild from '../../src/sequence/stream-build.js';

const refusals: string[] = vi.hoisted(() => []);

// Every refusal of the streaming builder, whoever catches it. A uniq too tight for the disk repair
// is not one: only the values can tell, so no router could have known.
vi.mock('../../src/sequence/stream-build.js', async (importOriginal) => {
  const real = await importOriginal<typeof StreamBuild>();
  return {
    ...real,
    buildLazyRegistry: (...args: Parameters<typeof real.buildLazyRegistry>) => {
      try {
        return real.buildLazyRegistry(...args);
      } catch (error) {
        if (error instanceof real.StreamUnsupportedError) refusals.push(error.message);
        throw error;
      }
    },
  };
});

beforeEach(() => {
  refusals.length = 0;
});

function open(testCase: FixtureCase): TDC {
  // `mode="memory"` names an engine for the case's own answer; without it the router is asked.
  return new TDC({
    configString: testCase.config.replace(' mode="memory"', ''),
    ...(testCase.seed === undefined ? {} : { seed: testCase.seed }),
    ...(testCase.count === undefined ? {} : { count: testCase.count }),
    ...(testCase.locale === undefined ? {} : { locale: testCase.locale }),
    ...(testCase.now === undefined ? {} : { now: Date.parse(testCase.now) }),
    ...(testCase.dataPath === undefined ? {} : { dataPaths: [join(CASES_DIR, testCase.dataPath)] }),
  });
}

describe('no shared case is handed to another engine than the one named', () => {
  for (const { file, doc } of readFixtureFiles(CASES_DIR)) {
    it(file, () => {
      for (const testCase of doc.cases) {
        refusals.length = 0;
        open(testCase).toString();
        expect(refusals, `${file} / ${testCase.name}`).toEqual([]);
      }
    });
  }
});

/** A folder with one pack whose body keeps a share and rejects values, and a weighted file. */
function dataRoot(): string {
  const root = mkdtempSync(join(tmpdir(), 'tdc-route-'));
  writeFileSync(
    join(root, 'g.txt'),
    [
      '---',
      'address: common.demo.share_and_valid',
      'generator: tdc',
      '---',
      '<sequence name="Kind"><gen type="text" value="A,B" percent="80,20"/></sequence>',
      '<sequence name="Base"><gen type="number" value="0..9"/></sequence>',
      '<sequence name="Mod"><compute><result>',
      '  <mod><field name="Base"/><int v="3"/></mod>',
      '</result></compute></sequence>',
      '<valid><greater_than><field name="Mod"/><int v="0"/></greater_than></valid>',
      '<data>${{Kind}}${{Base}}</data>',
    ].join('\n'),
    'utf8',
  );
  writeFileSync(join(root, 'c.csv'), 'city,w\nRome,5\nOslo,3\nLima,2\n', 'utf8');
  return root;
}

describe('a generator the streaming engines cannot build, wherever it is written', () => {
  const root = dataRoot();
  const GENERATORS: Record<string, string> = {
    'a weighted row of a file': `<gen @ type="file" src="${join(root, 'c.csv')}" column="city" weight="w" row="r"/>`,
    'a weighted choice': '<gen @ type="advanced_regex" value="(?%{70:RU;30:US})"/>',
    'a pack that keeps a share and rejects values':
      '<gen @ type="template" value="common.demo.share_and_valid"/>',
  };
  const PLACES: Record<string, (gen: (attrs: string) => string) => string> = {
    'a column of its own': (gen) => `<sequence name="A">${gen('')}</sequence>`,
    'beside a literal': (gen) => `<sequence name="A"><data>x</data>${gen('')}</sequence>`,
    'a field': (gen) =>
      `<sequence name="A">${gen('name="f"')}<gen name="h" type="text" value="1,2"/></sequence>`,
    'a field beside a literal': (gen) =>
      `<sequence name="A">${gen('name="f"')}<data>x</data></sequence>`,
    'an if= branch': (gen) =>
      `<sequence name="A">${gen('if="K == a"')}<gen type="text" value="z"/></sequence>`,
    'a case of a <mix>': (gen) =>
      `<mix name="A" percent="50,50"><case>${gen('')}</case><case><data>z</data></case></mix>`,
    'a case of a <switch>': (gen) =>
      `<switch name="A" on="K"><case is="a">${gen('')}</case><default><data>z</data></default></switch>`,
  };
  for (const [what, template] of Object.entries(GENERATORS)) {
    for (const [where, place] of Object.entries(PLACES)) {
      it(`${what}, ${where} — in memory`, () => {
        const body = place((attrs) => template.replace('@', attrs));
        const config =
          '<tdc><env count="6" seed="s" local="en"><sequence name="K"><gen type="text" value="a,b"/></sequence>' +
          `${body}</env><block><line><data>\${{${where.startsWith('a field') ? 'A.f' : 'A'}}}</data></line></block></tdc>`;
        const run = (mode: 'memory' | 'disk'): TDC =>
          new TDC({ configString: config, mode, dataPaths: [root] });
        expect(run('disk').engineChoice().engine).toBe(1);
        expect(run('disk').toString()).toBe(run('memory').toString());
        expect(refusals).toEqual([]);
      });
    }
  }
});
