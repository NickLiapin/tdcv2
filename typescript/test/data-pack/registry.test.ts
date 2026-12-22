/**
 * Which pack files a scan reads, and what happens to the ones it leaves for later.
 *
 * Installed packs are read when an address is asked for; a folder a person fills by hand is
 * read during the scan, because a header there may give a file any address.
 */
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';

import { afterEach, describe, expect, it } from 'vitest';

import { TDC } from '../../src/index.js';
import {
  bundledPacksDir,
  clearPackCache,
  pathToAddress,
  scanPacks,
  packFault,
  packNeedsWholeColumn,
} from '../../src/data-pack/index.js';

const made: string[] = [];

afterEach(() => {
  clearPackCache();
  for (const dir of made.splice(0)) rmSync(dir, { recursive: true, force: true });
});

/** A folder holding `files`, and — when `installed` is given — the books of a pack store. */
function folder(files: Record<string, string>, installed?: readonly string[]): string {
  const root = mkdtempSync(join(tmpdir(), 'tdcv2-registry-'));
  made.push(root);
  for (const [rel, body] of Object.entries(files)) {
    mkdirSync(dirname(join(root, rel)), { recursive: true });
    writeFileSync(join(root, rel), body);
  }
  if (installed !== undefined) {
    const owned = Object.keys(files).filter((f) => installed.some((p) => f.startsWith(`${p}/`)));
    writeFileSync(
      join(root, '.tdcv2-installed.json'),
      JSON.stringify({
        schemaVersion: 1,
        bundles: [{ id: 'b', paths: installed, files: owned.length }],
      }),
    );
  }
  return root;
}

/** A generator that prints one value drawn from `address`. */
const draws = (address: string): string =>
  `---\ngenerator: tdc\n---\n<sequence name="p">` +
  `<gen name="v" type="template" value="${address}"/></sequence>\n<data>\${{p.v}}</data>\n`;

describe('a bundle in a pack store', () => {
  it('is not read until an address in it is asked for', () => {
    const root = folder({ 'xx-none/a.txt': 'x', 'en/shop/colour.txt': 'red\nblue' }, ['en']);
    const { registry, diagnostics } = scanPacks([root]);
    expect(diagnostics).toEqual([]);
    // Emptied after the scan: a file already read would still answer with what it held.
    writeFileSync(join(root, 'en/shop/colour.txt'), 'green');
    expect(registry.has('en.shop.colour')).toBe(true);
    expect(registry.get('en.shop.colour')?.values).toEqual(['green']);
  });

  it('keeps a broken file to itself, and says what is wrong when it is asked for', () => {
    const root = folder(
      {
        'en/shop/good.txt': 'red',
        'en/shop/empty.txt': '---\ndescription: nothing here\n---\n',
        'en/shop/weights.txt': '---\nweighted: true\n---\nred,lots\n',
      },
      ['en'],
    );
    const { registry, diagnostics } = scanPacks([root]);
    expect(diagnostics).toEqual([]);
    expect(registry.get('en.shop.good')?.values).toEqual(['red']);
    expect(registry.get('en.shop.empty')?.unusable).toContain('has no values');
    expect(registry.get('en.shop.weights')?.unusable).toContain('is not a non-negative integer');
  });

  it('refuses a file whose header gives it another address', () => {
    const root = folder({ 'en/shop/a.txt': '---\naddress: en.shop.b\n---\nred\n' }, ['en']);
    const { registry } = scanPacks([root]);
    expect(registry.get('en.shop.a')?.unusable).toContain('its header says "address: en.shop.b"');
  });

  it('reports an unknown address and a circle at the generator that has them', () => {
    const root = folder(
      {
        'en/shop/lost.txt': draws('en.shop.nowhere'),
        'en/shop/one.txt': draws('en.shop.two'),
        'en/shop/two.txt': draws('en.shop.one'),
        'en/shop/outside.txt': draws('en.shop.one'),
      },
      ['en'],
    );
    const { registry } = scanPacks([root]);
    expect(packFault(registry, 'en.shop.lost', 'en')).toContain(
      'references unknown address "en.shop.nowhere"',
    );
    const circle = 'generator reference cycle: ';
    expect(packFault(registry, 'en.shop.one', 'en')).toBe(
      `${circle}en.shop.one → en.shop.two → en.shop.one`,
    );
    expect(packFault(registry, 'en.shop.outside', 'en')).toBe(
      `${circle}en.shop.one → en.shop.two → en.shop.one`,
    );
  });

  it('knows a generator needs a whole column when a list two steps away is weighted', () => {
    const root = folder(
      {
        'en/shop/weighted.txt': '---\nweighted: true\n---\nred,9\nblue,1\n',
        'en/shop/middle.txt': draws('en.shop.weighted'),
        'en/shop/top.txt': draws('en.shop.middle'),
        'en/shop/plain.txt': 'red\nblue',
        'en/shop/even.txt': draws('en.shop.plain'),
      },
      ['en'],
    );
    const { registry } = scanPacks([root]);
    expect(packNeedsWholeColumn(registry, 'en.shop.top', 'en')).toBe(true);
    expect(packNeedsWholeColumn(registry, 'en.shop.even', 'en')).toBe(false);
  });

  it('is read during the scan once files have been added to it by hand', () => {
    const root = folder({ 'en/shop/a.txt': 'red' }, ['en']);
    writeFileSync(join(root, 'en/shop/mine.txt'), '---\naddress: en.mine.list\n---\nblue\n');
    const { registry } = scanPacks([root]);
    expect([...registry.keys()].sort()).toEqual(['en.mine.list', 'en.shop.a']);
  });

  it('leaves the files beside it to be read as a hand-filled folder is', () => {
    const root = folder(
      { 'en/shop/a.txt': 'red', 'lists/mine.txt': '---\naddress: en.mine.list\n---\nblue\n' },
      ['en'],
    );
    const { registry } = scanPacks([root]);
    expect(registry.get('en.mine.list')?.values).toEqual(['blue']);
  });
});

describe('a folder filled by hand', () => {
  it('replaces an installed list, and a generator installed below draws from the new one', () => {
    const store = folder(
      { 'en/shop/colour.txt': 'red', 'en/shop/label.txt': draws('en.shop.colour') },
      ['en'],
    );
    const mine = folder({ 'en/shop/colour.txt': '---\nweighted: true\n---\nblue,1\n' });
    const { registry } = scanPacks([store, mine]);
    expect(registry.get('en.shop.colour')?.values).toEqual(['blue']);
    expect(packNeedsWholeColumn(registry, 'en.shop.label', 'en')).toBe(true);
  });

  it('keeps a mistake to the file that has it, as an installed one does', () => {
    // A run that draws nothing from the broken file has nothing to be stopped by.
    const root = folder({ 'en/shop/lost.txt': draws('en.shop.nowhere'), 'en/shop/a.txt': 'red' });
    const { registry, diagnostics } = scanPacks([root]);
    expect(diagnostics).toEqual([]);
    expect(packFault(registry, 'en.shop.lost', 'en')).toContain('en.shop.nowhere');
    expect(packFault(registry, 'en.shop.a', 'en')).toBeUndefined();
  });
});

it('a run says why an installed file cannot be used, where the config asks for it', () => {
  const root = folder({ 'en/shop/a.txt': '---\naddress: en.shop.b\n---\nred\n' }, ['en']);
  const configString =
    '<tdc><env count="1" seed="s" local="en"><sequence name="A">' +
    '<gen type="template" value="shop.a"/></sequence></env>' +
    '<block><line><data>${{A}}</data></line></block></tdc>';
  expect(() => new TDC({ configString, dataPaths: [root] })).toThrow(/its header says/);
});

/** What lets a run trust a shipped file's path: this reads every one of them. */
it('every shipped pack file can be used, at the address its path gives', () => {
  const root = bundledPacksDir() ?? '';
  const wrong: string[] = [];
  let read = 0;
  const { registry } = scanPacks([root]);
  for (const [address, entry] of registry) {
    read++;
    const fault = packFault(registry, address, 'en');
    if (fault !== undefined) wrong.push(`${address}: ${fault}`);
    if (pathToAddress(root, entry.sourceFile) !== address) wrong.push(`${address} moved`);
  }
  expect(wrong).toEqual([]);
  expect(read).toBeGreaterThan(3000);
}, 120_000);
