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
