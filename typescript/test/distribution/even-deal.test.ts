import { describe, expect, it } from 'vitest';

import { evenDeal, evenSlot } from '../../src/distribution/even-deal.js';

describe('evenSlot — a window dealt evenly from its first row on', () => {
  it('deals every card once, whatever the window', () => {
    for (const W of [100, 101, 109, 110, 125, 150, 200, 333, 700, 999, 1000, 1001, 9900, 48213]) {
      for (const key of [0, 1, 0xdeadbeef]) {
        const slots = new Set<number>();
        for (let o = 0; o < W; o++) slots.add(evenSlot(o, evenDeal(W), key));
        expect(slots.size).toBe(W);
        expect(Math.min(...slots)).toBe(0);
        expect(Math.max(...slots)).toBe(W - 1);
      }
    }
  });

  it('takes one card of every tenth in ten rows, and one of every hundredth in a hundred', () => {
    for (const W of [100, 700, 5000]) {
      for (let start = 0; start < W; start += 100) {
        const slots = Array.from({ length: 100 }, (_, i) => evenSlot(start + i, evenDeal(W), 77));
        expect(new Set(slots.map((s) => Math.floor((s * 100) / W))).size).toBe(100);
        for (let t = 0; t < 100; t += 10) {
          const ten = slots.slice(t, t + 10).map((s) => Math.floor((s * 10) / W));
          expect(new Set(ten).size).toBe(10);
        }
      }
    }
  });

  it('takes one card of each half of every tenth in twenty rows', () => {
    for (let t = 0; t < 100; t += 20) {
      const slots = Array.from({ length: 20 }, (_, i) => evenSlot(t + i, evenDeal(100), 12345));
      expect(new Set(slots.map((s) => Math.floor(s / 5))).size).toBe(20);
    }
  });

  it('reaches the far end of the heaviest window without leaving it', () => {
    const W = 2 ** 30;
    for (const o of [0, 1, 99, 100, W - 25, W - 1]) {
      const slot = evenSlot(o, evenDeal(W), 0xffffffff);
      expect(Number.isInteger(slot)).toBe(true);
      expect(slot).toBeGreaterThanOrEqual(0);
      expect(slot).toBeLessThan(W);
    }
  });
});
