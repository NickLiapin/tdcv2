/**
 * One `TDC` object is one run: whatever is read out of it, and however often,
 * it is the same data.
 *
 * The object renders afresh for every reader, so anything that is not a
 * function of the config and the seed has to be settled once and kept.
 */

import { mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

import { TDC } from '../../src/index.js';
import { startService, type ServiceHandle } from '../fixtures/http-service.js';

let dir: string;
beforeEach(() => {
  dir = mkdtempSync(join(tmpdir(), 'tdc-one-run-'));
});
afterEach(() => {
  vi.useRealTimers();
  rmSync(dir, { recursive: true, force: true });
});

describe('the clock of one TDC object', () => {
  const CONFIG =
    '<tdc><env count="3" seed="s"><sequence name="At">' +
    '<gen type="date" value="now" format="YYYY-MM-DD HH:mm:ss.SSS"/></sequence></env>' +
    '<block><line><data>${{At}}</data></line></block></tdc>';

  it.each([1, 2, 3] as const)('is read once, for every reader (engine %i)', (engine) => {
    vi.useFakeTimers({ now: Date.UTC(2026, 0, 1, 23, 59, 59, 900), toFake: ['Date'] });
    const tdc = new TDC({ configString: CONFIG, engine });
    const later = (): void => {
      vi.setSystemTime(Date.now() + 86_400_000);
    };

    const text = tdc.toString();
    const rows = text.trimEnd().split('\n');
    expect(rows).toEqual(Array<string>(3).fill('2026-01-01 23:59:59.900'));

    later();
    expect(tdc.toString()).toBe(text);
    later();
    expect(tdc.toArray().map((row) => row['At'])).toEqual(rows);
    later();
    expect(tdc.getAt(1)['At']).toBe(rows[1]);
    later();
    expect([...tdc.iterate()].map((row) => row['At'])).toEqual(rows);
    later();
    expect(tdc.toColumns()['At']).toEqual(rows);
    later();
    const file = join(dir, 'out.txt');
    tdc.writeFile(file);
    expect(readFileSync(file, 'utf8')).toBe(text);
  });

  it('is the clock the workers of a split run are given', () => {
    vi.useFakeTimers({ now: Date.UTC(2026, 0, 1), toFake: ['Date'] });
    const tdc = new TDC({ configString: CONFIG });
    vi.setSystemTime(Date.UTC(2026, 0, 2));
    expect(tdc.workerOptions().now).toBe(Date.UTC(2026, 0, 1));
    expect(new TDC({ configString: CONFIG, now: 5 }).workerOptions().now).toBe(5);
  });
});

describe('the answers of a web service', () => {
  let svc: ServiceHandle | undefined;
  afterEach(async () => {
    await svc?.close();
    svc = undefined;
  });

  /** Ten batches a column: more than a column keeps in memory. */
  const config = (url: string): string => {
    const http = (more: string): string => `<gen type="http" src="${url}" batch="3"${more}/>`;
    return (
      '<tdc><env count="30" seed="s">' +
      '<sequence name="N"><gen type="increment"/></sequence>' +
      `<sequence name="Id">${http('')}</sequence>` +
      `<sequence name="Hash">${http(' in="N" parallel="2"')}</sequence>` +
      `<sequence name="Loud">${http(' case="upper" missing="0.4"')}</sequence>` +
      `<sequence name="Pair"><gen name="a" type="text" value="x"/>` +
      `<gen name="b" type="http" src="${url}" batch="3"/></sequence>` +
      '</env><block><line><data>${{Id}},${{Hash}},${{Loud}},${{Pair.b}}</data></line></block></tdc>'
    );
  };

  it.each([1, 2, 3] as const)('are asked for once and kept (engine %i)', async (engine) => {
    svc = await startService({ transform: () => Math.random().toString(36).slice(2) });
    const tdc = new TDC({ configString: config(svc.url), engine });

    const text = tdc.toString();
    const lines = text.trimEnd().split('\n');
    expect(lines).toHaveLength(30);
    const line = (row: Record<string, unknown>): string =>
      [row['Id'], row['Hash'], row['Loud'], (row['Pair'] as { b: string }).b].join(',');

    expect(tdc.toString()).toBe(text);
    expect(tdc.toArray().map(line)).toEqual(lines);
    expect([...tdc.iterate()].map(line)).toEqual(lines);
    expect(line(tdc.getAt(17))).toBe(lines[17]);
    expect(line(tdc.getAt(2))).toBe(lines[2]);
    const columns = tdc.toColumns();
    expect(columns['Hash']).toEqual(lines.map((l) => l.split(',')[1]));
    const file = join(dir, 'out.txt');
    tdc.writeFile(file);
    expect(readFileSync(file, 'utf8')).toBe(text);

    // Four columns of ten batches, each asked for once whatever was read.
    expect(svc.requests()).toBe(40);
  });

  it('are kept in a file when they are too many for memory', async () => {
    // Six batches of 1.2 MB and more: the first ones stay in memory, the others go to disk.
    svc = await startService({
      transform: () => Math.random().toString(36).slice(2) + 'ю'.repeat(300_000),
    });
    const tdc = new TDC({
      configString:
        `<tdc><env count="12" seed="s"><sequence name="Id"><gen type="http" src="${svc.url}" ` +
        'batch="2"/></sequence></env><block><line><data>${{Id}}</data></line></block></tdc>',
      mode: 'disk',
    });
    const text = tdc.toString();
    expect(tdc.toString() === text).toBe(true);
    expect(
      tdc
        .toArray()
        .map((row) => row['Id'] as string)
        .join('\n') +
        '\n' ===
        text,
    ).toBe(true);
    expect(svc.requests()).toBe(6);
  });

  it('are asked for again by another object', async () => {
    svc = await startService({ transform: () => Math.random().toString(36).slice(2) });
    const configString = config(svc.url);
    expect(new TDC({ configString }).toString()).not.toBe(new TDC({ configString }).toString());
    expect(svc.requests()).toBe(80);
  });
});
