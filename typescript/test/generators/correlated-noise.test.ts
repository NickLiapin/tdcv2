/**
 * `noise_correlation` is a contract: rows h apart correlate at ρ^h, and every row
 * has the same spread. Both are checked EXACTLY rather than on a sample.
 *
 * Each value is a weighted sum of the draws it read, so feeding in a 1 for one draw
 * and 0 for the rest reads off that draw's weight, and the sum of products of two
 * rows' weights is their covariance — a number with no sampling error in it. That
 * is what tells 0.999 kept from 0.999 cut off after sixty rows.
 */

import { describe, expect, it } from 'vitest';

import { correlatedNoise, correlatedWalk } from '../../src/generators/correlated-noise.js';

/** The rows whose draws `row` depends on. */
function reads(rho: number, row: number): number[] {
  const seen: number[] = [];
  correlatedNoise(rho, (r) => {
    seen.push(r);
    return 0;
  })(row);
  return seen;
}

function covariance(rho: number, a: number, b: number): number {
  let sum = 0;
  for (const source of new Set([...reads(rho, a), ...reads(rho, b)])) {
    const only = (r: number): number => (r === source ? 1 : 0);
    sum += correlatedNoise(rho, only)(a) * correlatedNoise(rho, only)(b);
  }
  return sum;
}

/** A stand-in for the keyed draw: any fixed number per row will do. */
const draw = (row: number): number => Math.sin(row * 12.9898) * 3;

const LAGS = [0, 1, 2, 7, 8, 32, 63, 64, 65, 500, 5000];
const ROWS = [0, 1, 31, 63, 64, 1000, 65535, 65536, 123457, 999_999_999];

describe('noise that remembers', () => {
  it.each([0.5, 0.9, 0.99, 0.999, 0.999999, 0.999999999999, -0.5, -0.9, -0.999, 1e-20])(
    'rows h apart correlate at ρ^h for ρ = %s',
    (rho) => {
      for (const row of ROWS) {
        for (const lag of LAGS) {
          const gap = Math.abs(covariance(rho, row, row + lag) - Math.pow(rho, lag));
          expect(gap, `rows ${String(row)} and ${String(row + lag)}`).toBeLessThan(1e-10);
        }
      }
    },
  );

  it('a value does not depend on what was read before it', () => {
    for (const rho of [0.5, 0.99, -0.9, 0.999999999999]) {
      const walking = correlatedNoise(rho, draw);
      const jumping = correlatedNoise(rho, draw);
      const walked = Array.from({ length: 700 }, (_, row) => walking(row));
      for (let k = 0; k < 700; k += 1) {
        const row = (k * 263) % 700;
        expect(jumping(row)).toBe(walked[row]);
        expect(correlatedNoise(rho, draw)(row)).toBe(walked[row]);
      }
    }
  });

  it('walking forward costs one draw a row, whatever the correlation', () => {
    for (const rho of [0.5, 0.999, 0.999999999999]) {
      let draws = 0;
      const noise = correlatedNoise(rho, (row) => {
        draws += 1;
        return draw(row);
      });
      for (let row = 0; row < 100_000; row += 1) noise(row);
      // Plus the way down the block at the start, and nothing else.
      expect(draws).toBeLessThan(100_000 + 64);
    }
  });

  it('on a shared stream it is the textbook recurrence, one draw a row', () => {
    const drawn = [0.3, -1.2, 0.8];
    let at = 0;
    const next = correlatedWalk(0.8, () => drawn[at++] ?? 0);
    expect(next()).toBe(0.3);
    expect(next()).toBeCloseTo(0.8 * 0.3 + 0.6 * -1.2, 15);
    expect(next()).toBeCloseTo(0.8 * (0.8 * 0.3 + 0.6 * -1.2) + 0.6 * 0.8, 15);
    expect(at).toBe(3);
  });
});
