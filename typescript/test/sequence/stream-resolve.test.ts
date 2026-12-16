import { describe, expect, it } from 'vitest';

import { counterValueAt, uniformValueAt } from '../../src/sequence/stream-resolve.js';

describe('streaming resolvers — uniform pick + counters', () => {
  it('uniformValueAt picks from the list, deterministically, spread out', () => {
    const values = ['a', 'b', 'c', 'd'];
    const tally: Record<string, number> = {};
    for (let i = 0; i < 4000; i++) {
      const v = uniformValueAt(values, 's', 'f', i);
      expect(values).toContain(v);
      tally[v] = (tally[v] ?? 0) + 1;
    }
    for (const v of values) expect(tally[v] ?? 0).toBeGreaterThan(800); // ~1000 each
    expect(uniformValueAt(values, 's', 'f', 7)).toBe(uniformValueAt(values, 's', 'f', 7));
  });

  it('counterValueAt is a pure function of i', () => {
    expect(counterValueAt('increment', 100, 5, 0)).toBe(100);
    expect(counterValueAt('increment', 100, 5, 3)).toBe(115);
    expect(counterValueAt('decrement', 100, 2, 4)).toBe(92);
  });
});
