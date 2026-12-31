import { describe, expect, it } from 'vitest';

import {
  type Keep,
  KEEP_DEALT,
  KEEP_NOTHING,
  KEEP_PICK,
  repeatsOnRow,
  type RowCell,
  settleRow,
} from '../../src/sequence/distinct-repair.js';
import type { Firmness } from '../../src/sequence/distinct-shares.js';

/** A cell that prints `next[attempt - 1]` when it is drawn again, and the last of them from then on. */
function cell(
  value: string,
  firmness: Firmness,
  next: readonly string[],
  free: readonly string[] = next,
): RowCell<{ readonly value: string }> {
  return {
    value,
    firmness,
    missed: (text) => text === 'missing',
    keeps: free === next ? KEEP_NOTHING : KEEP_PICK,
    redraw: (attempt, keep) => {
      const from = keep === KEEP_NOTHING ? free : next;
      return { value: from[Math.min(attempt, from.length) - 1] ?? value };
    },
    refuse: (attempts) => new Error(`${value} after ${String(attempts)}`),
  };
}

const settled = (cells: readonly RowCell<{ readonly value: string }>[]): string[] =>
  settleRow(cells).map((again, m) => again?.value ?? cells[m]?.value ?? '');

describe('a row of a <distinct> that repeats a value', () => {
  it('sees a repeat, and none between blanks', () => {
    expect(repeatsOnRow(['a', 'b', 'a'])).toBe(true);
    expect(repeatsOnRow(['', 'b', '', undefined, undefined])).toBe(false);
  });

  it('draws the least firm cell again, wherever it is written', () => {
    expect(settled([cell('a', 2, ['b']), cell('a', 1, ['c'])])).toEqual(['b', 'a']);
    expect(settled([cell('a', 1, ['b']), cell('a', 0, ['c'])])).toEqual(['b', 'a']);
  });

  it('draws the later one again when both stand alike', () => {
    expect(settled([cell('a', 1, ['b']), cell('a', 1, ['c'])])).toEqual(['a', 'c']);
  });

  it('asks the others to make way for a cell that has one value', () => {
    expect(settled([cell('a', 1, ['b']), cell('a', 2, ['a'])])).toEqual(['b', 'a']);
  });

  it('leaves the case of a cell only when nothing else is left', () => {
    const one = cell('a', 0, ['a']);
    expect(settled([one, cell('a', 2, ['a'], ['d'])])).toEqual(['a', 'd']);
  });

  it('keeps less a step at a time, and does not wait long for a text that never comes', () => {
    const asked: Keep[] = [];
    const stuck: RowCell<{ readonly value: string }> = {
      ...cell('a', 3, ['a']),
      keeps: KEEP_DEALT,
      redraw: (_attempt, keep) => {
        asked.push(keep);
        return { value: keep === KEEP_NOTHING ? 'd' : 'a' };
      },
    };
    expect(settled([cell('a', 0, ['a']), stuck])).toEqual(['a', 'd']);
    expect([...new Set(asked)]).toEqual([KEEP_DEALT, KEEP_PICK, KEEP_NOTHING]);
    expect(asked.length).toBeLessThan(200);
  });

  it('does not move a fixed cell for one that can be moved', () => {
    expect(() => settled([cell('a', 0, ['b']), cell('a', 2, ['a'])])).toThrow('a after 1000');
  });

  it('passes over a redraw that missing= left blank', () => {
    expect(settled([cell('a', 1, []), cell('a', 1, ['missing', 'a', 'c'])])).toEqual(['a', 'c']);
  });
});
