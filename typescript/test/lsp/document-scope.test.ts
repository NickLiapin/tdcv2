/**
 * An editor and a run have to find the same files for the same document, whatever folder the
 * language server happens to have been started in.
 */

import { mkdirSync, mkdtempSync, rmSync, utimesSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';

import { afterAll, describe, expect, it } from 'vitest';

import { TDC } from '../../src/lib/tdc.js';
import { computeDiagnostics } from '../../src/lsp/diagnostics.js';
import { PackScans, scopeOf } from '../../src/lsp/document-scope.js';

const made: string[] = [];

/** A project: `configs/` with a list in it, a store of packs, and the config that names it. */
function project(): { dir: string; file: string; uri: string } {
  const dir = mkdtempSync(join(tmpdir(), 'tdc-lsp-scope-'));
  made.push(dir);
  mkdirSync(join(dir, 'configs'));
  mkdirSync(join(dir, 'store'));
  writeFileSync(join(dir, 'tdcv2.config.json'), '{ "dataPaths": ["store"] }');
  writeFileSync(join(dir, 'configs', 'cities.txt'), 'Oslo\nBergen\n');
  writeFileSync(join(dir, 'store', 'ids.txt'), 'a\nb\n');
  pack(dir, 'nick');
  const file = join(dir, 'configs', 'people.tdc');
  return { dir, file, uri: pathToFileURL(file).href };
}

function pack(dir: string, name: string): void {
  const folder = join(dir, 'store', 'zz');
  mkdirSync(folder, { recursive: true });
  writeFileSync(join(folder, `${name}.txt`), '---\ndescription: x\nlocale: zz\n---\nAa\nBb\n');
}

const config = (gens: string): string =>
  `<tdc><env count="2" seed="s"><sequence name="A">${gens}</sequence></env>` +
  '<block><line><data>${{A}}</data></line></block></tdc>';

/** What the editor underlines and what a run of the same file refuses, as codes. */
function bothSides(at: { file: string; uri: string }, text: string): (string | undefined)[][] {
  writeFileSync(at.file, text);
  const { dataSources, packRoots } = scopeOf(at.uri, undefined);
  const editor = computeDiagnostics(text, {
    dataSources,
    packs: new PackScans().registryFor(packRoots),
  }).map((d) => d.code);
  try {
    return [editor, new TDC({ configFile: at.file }).diagnostics.map((d) => d.code)];
  } catch (err) {
    return [editor, (err as { diagnostics: { code?: string }[] }).diagnostics.map((d) => d.code)];
  }
}

afterAll(() => {
  for (const dir of made) rmSync(dir, { recursive: true, force: true });
});

describe('where a document looks for its files', () => {
  it.each([
    ['a list beside it', '<gen type="file" src="cities.txt"/>', []],
    ['a list in a folder the project names', '<gen type="file" src="@data/ids.txt"/>', []],
    ['a pack in a folder the project names', '<gen type="template" value="zz.nick"/>', []],
    ['a list that is not there', '<gen type="file" src="towns.txt"/>', ['TDC061']],
    ['a pack that is not there', '<gen type="template" value="zz.none"/>', ['TDC071']],
    [
      'a parameter a pack does not take',
      '<gen type="template" value="zz.nick" shade="red"/>',
      ['TDC072'],
    ],
  ])('%s', (_what, gen, codes) => {
    const [editor, run] = bothSides(project(), config(gen));
    expect(editor).toEqual(run);
    expect(editor).toEqual(codes);
  });

  it('reads an unsaved document from the open workspace', () => {
    const { dir } = project();
    const scope = scopeOf('untitled:Untitled-1', [{ uri: pathToFileURL(dir).href }]);
    expect(scope.dataSources).toEqual({ baseDir: dir, dataPaths: [join(dir, 'store')] });
  });

  it('falls back to the working directory when there is nothing else to go by', () => {
    expect(scopeOf('untitled:Untitled-1', undefined).dataSources.baseDir).toBe(process.cwd());
  });

  it('lets the project of the document win over the rest of the workspace', () => {
    const mine = project();
    const other = project();
    const folders = [mine, other].map((p) => ({ uri: pathToFileURL(p.dir).href }));
    const { packRoots } = scopeOf(mine.uri, folders);
    expect(packRoots.slice(-2)).toEqual([join(other.dir, 'store'), join(mine.dir, 'store')]);
  });

  it('keeps working when the project config is not valid JSON', () => {
    const { dir, uri } = project();
    writeFileSync(join(dir, 'tdcv2.config.json'), '{ not json');
    expect(scopeOf(uri, undefined).dataSources).toEqual({
      baseDir: join(dir, 'configs'),
      dataPaths: [],
    });
  });
});

describe('the packs of a set of roots', () => {
  it('sees a pack installed while the editor is open', () => {
    const { dir } = project();
    const packs = new PackScans();
    const packRoots = [join(dir, 'store')];
    const addresses = (): string[] => packs.infosFor(packRoots).map((p) => p.address);
    expect(addresses()).toContain('zz.nick');
    expect(packs.infosFor(packRoots)).toBe(packs.infosFor(packRoots));

    pack(dir, 'surname');
    const later = new Date(Date.now() + 10_000);
    utimesSync(join(dir, 'store'), later, later);
    expect(addresses()).toContain('zz.surname');
  });
});
