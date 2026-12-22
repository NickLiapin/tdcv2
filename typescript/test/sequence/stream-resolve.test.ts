import { describe, expect, it } from 'vitest';

import { uniformValueAt } from '../../src/sequence/stream-resolve.js';

describe('streaming resolvers — uniform pick', () => {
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
});
