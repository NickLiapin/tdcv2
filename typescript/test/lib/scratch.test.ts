/**
 * A run's temporary files: where they go, and that they go away again.
 *
 * A hunt for repeated records writes its piles on disk. They used to go beside the config in four
 * of the five implementations, so a config in a folder that cannot be written to stopped the run,
 * and a run that failed or was stopped left them there.
 */

import { spawn } from 'node:child_process';
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readdirSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

import { afterEach, beforeEach, describe, expect, it } from 'vitest';

import { externalSort } from '../../src/sequence/external-sort.js';
import { repairExactUniq, type UniqResolver } from '../../src/sequence/exact-uniq.js';

const CLI = fileURLToPath(new URL('../../dist/cli/main.js', import.meta.url));

let root: string;
let temp: string;
let before: string | undefined;

beforeEach(() => {
  root = mkdtempSync(join(tmpdir(), 'tdc-scratch-test-'));
  temp = join(root, 'temp');
  mkdirSync(temp);
  before = process.env['TMPDIR'];
  process.env['TMPDIR'] = temp;
});

afterEach(() => {
  if (before === undefined) delete process.env['TMPDIR'];
  else process.env['TMPDIR'] = before;
});

describe.skipIf(process.platform === 'win32')('temporary files', () => {
  it('a hunt that fails on a row removes its piles', () => {
    const column = (id: string, at: (row: number) => string): UniqResolver => ({ id, resolve: at });
    const broken = [
      column('A', (row) => {
        if (row === 700) {
          expect(readdirSync(temp).length).toBe(1);
          throw new Error('row 700 has no value');
        }
        return String(row);
      }),
    ];
    expect(() => repairExactUniq(broken, 1000, '"g"', { fingerprintBuckets: 4 })).toThrow(
      'row 700 has no value',
    );
    expect(readdirSync(temp)).toEqual([]);
  });

  it('a sort whose records stop with an error removes its runs', () => {
    const records = function* (): Generator<string> {
      for (let i = 0; i < 10; i++) yield String(i);
      expect(readdirSync(temp).length).toBe(1);
      throw new Error('no more');
    };
    expect(() => [...externalSort(records(), { chunkSize: 3 })]).toThrow('no more');
    expect(readdirSync(temp)).toEqual([]);
  });

  it('a temporary folder that cannot be written to is named', () => {
    process.env['TMPDIR'] = join(root, 'absent');
    const rows = [{ id: 'A', resolve: String }];
    expect(() => repairExactUniq(rows, 1000, '"g"', { fingerprintBuckets: 4 })).toThrow(
      `cannot write temporary files to "${join(root, 'absent')}" — set TMPDIR to a folder that can be written to`,
    );
  });

  it.each(['1', '2'])('a stopped run leaves nothing, with --jobs %s', async (jobs) => {
    const configs = join(root, 'configs');
    mkdirSync(configs);
    const config = join(configs, 'pairs.tdc');
    writeFileSync(
      config,
      `<tdc><env count="1000000" seed="b" local="en" mode="disk"><uniq>
         <sequence name="A"><gen type="number" value="1..60000"/></sequence>
         <sequence name="B"><gen type="number" value="1..60000"/></sequence>
       </uniq></env><block><line><data>\${{A}},\${{B}}</data></line></block></tdc>`,
    );
    chmodSync(configs, 0o555);
    const out = join(root, 'out.csv');
    const run = spawn(process.execPath, [CLI, config, '-o', out, '--jobs', jobs], {
      stdio: 'ignore',
    });
    const ended = new Promise((resolve) =>
      run.once('exit', (_, signal) => {
        resolve(signal);
      }),
    );
    await until(() => readdirSync(temp).some((name) => name.startsWith('tdc-')));
    expect(readdirSync(root)).toContain('out.csv.partial');
    run.kill('SIGTERM');
    expect(await ended).toBe('SIGTERM');
    await until(() => readdirSync(temp).length === 0 && !existsSync(`${out}.partial`));
    expect(readdirSync(root).sort()).toEqual(['configs', 'temp']);
    expect(readdirSync(configs)).toEqual(['pairs.tdc']);
    chmodSync(configs, 0o755); // so that it can be removed
  });

  // Between a file being made and something knowing that it is to be removed there was a gap of a few
  // milliseconds, and in most of the runs stopped this soon the file stayed.
  it.each([
    ['its output is opened', 'out.csv.partial', ''],
    ['its first folder is made', 'temp/', 'uniq'],
  ])('a run stopped the moment %s leaves nothing', async (_, sign, wrapper) => {
    const pair = `<sequence name="A"><gen type="number" value="1..60000"/></sequence>
      <sequence name="B"><gen type="number" value="1..60000"/></sequence>`;
    const config = join(root, 'pairs.tdc');
    writeFileSync(
      config,
      `<tdc><env count="1000000" seed="b" local="en" mode="disk">${
        wrapper === '' ? pair : `<${wrapper}>${pair}</${wrapper}>`
      }</env><block><line><data>\${{A}},\${{B}}</data></line></block></tdc>`,
    );
    const there = (): boolean =>
      sign === 'temp/' ? readdirSync(temp).length > 0 : existsSync(join(root, sign));
    for (let i = 0; i < 4; i++) {
      const run = spawn(
        process.execPath,
        [CLI, config, '-o', join(root, 'out.csv'), '--jobs', '2'],
        { stdio: 'ignore' },
      );
      const ended = new Promise((resolve) => run.once('exit', resolve));
      const end = Date.now() + 60_000;
      // Without a pause: a look every few milliseconds comes too late.
      while (!there()) if (Date.now() > end) throw new Error('waited a minute for it');
      run.kill('SIGTERM');
      await ended;
      // Each has a process of its own to remove it, and they do not finish together.
      await until(() => !there() && !existsSync(join(root, 'out.csv.partial')));
      expect(readdirSync(root).sort()).toEqual(['pairs.tdc', 'temp']);
    }
  });
});

/** Waits for `holds`; the test's own time limit is what ends a wait for something that never comes. */
async function until(holds: () => boolean): Promise<void> {
  while (!holds()) await new Promise((resolve) => setTimeout(resolve, 10));
}
