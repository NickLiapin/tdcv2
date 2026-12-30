import { describe, expect, it } from 'vitest';

import { differentPicks, type Picks } from '../../src/sequence/pool-uniq.js';

/**
 * No two rows of a `<uniq>` over references take the same members, and a run is refused only when
 * there are too few combinations for its rows. Each row here may have the combinations of its list,
 * and draws them in the order `draws` gives.
 */
const settle = (
  allowed: readonly (readonly number[])[],
  draws: (k: number, attempt: number) => number,
): { taken: readonly (number | undefined)[]; placed: number } => {
  const { picks, placed } = differentPicks({
    count: allowed.length,
    draw: (k, attempt): Picks | undefined => {
      const list = allowed[k] ?? [];
      const one = list[draws(k, attempt) % list.length];
      return one === undefined ? undefined : [one];
    },
    all: (k) => (allowed[k] ?? []).map((one) => [one]),
    kind: (k) => (allowed[k] ?? []).join(),
  });
  return { taken: picks.map((pick) => pick[0]), placed };
};

/** The most rows that can each have a number of their own, found by trying every way. */
const mostOf = (allowed: readonly (readonly number[])[], used: ReadonlySet<number>): number => {
  const [first, ...rest] = allowed;
  if (first === undefined) return 0;
  const without = mostOf(rest, used);
  return first
    .filter((one) => !used.has(one))
    .reduce((best, one) => Math.max(best, 1 + mostOf(rest, new Set([...used, one]))), without);
};

describe('the picks of a <uniq> over references', () => {
  it('keeps the plain draw of every row that repeats nothing', () => {
    const all = [0, 1, 2, 3];
    const { taken, placed } = settle([all, all, all], (k, attempt) => (attempt === 0 ? k : 3));
    expect(taken).toEqual([0, 1, 2]);
    expect(placed).toBe(3);
  });

  it('gives the row that repeats what it draws next', () => {
    const all = [0, 1, 2, 3];
    const { taken } = settle([all, all], (_, attempt) => attempt);
    expect(taken).toEqual([0, 1]);
  });

  it('moves a chain of rows on for one that has no other choice', () => {
    const { taken, placed } = settle([[0, 1], [1, 2], [2, 3], [0]], () => 0);
    expect(taken).toEqual([1, 2, 3, 0]);
    expect(placed).toBe(4);
  });

  it('places as many rows as there can be, whatever they may have', () => {
    let state = 7;
    const next = (below: number): number => {
      state = (state * 48_271) % 2_147_483_647;
      return state % below;
    };
    let short = 0;
    for (let run = 0; run < 400; run++) {
      const wide = 2 + next(6);
      const allowed = Array.from({ length: 1 + next(7) }, () => {
        const some = Array.from({ length: wide }, (_, one) => one).filter(() => next(3) === 0);
        return some.length > 0 ? some : [next(wide)];
      });
      const { taken, placed } = settle(allowed, (k, attempt) => (attempt < 2 ? k + attempt : 0));
      expect(placed, JSON.stringify(allowed)).toBe(mostOf(allowed, new Set()));
      if (placed < allowed.length) short += 1;
      else expect(new Set(taken).size, JSON.stringify(allowed)).toBe(allowed.length);
      taken.forEach((one, k) => {
        expect(allowed[k]).toContain(one);
      });
    }
    expect(short, 'some of the runs cannot be placed').toBeGreaterThan(50);
    expect(short).toBeLessThan(350);
  });
});
