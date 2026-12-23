/** Which number of a range too wide for one draw a set of draws names, from the shared vectors. */

import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';

import { drawOffset, drawsNeeded, offsetOf } from '../../src/prng/random.js';

interface Vector {
  readonly size: string;
  readonly draws: readonly number[];
  readonly offset: string;
}

const path = fileURLToPath(
  new URL('../../../fixtures/cross-language/range-vectors.json', import.meta.url),
);
const { vectors } = JSON.parse(readFileSync(path, 'utf8')) as { vectors: Vector[] };

describe('a range wider than one draw', () => {
  it('reads its draws as one integer, the way the shared vectors do', () => {
    expect(vectors.length).toBeGreaterThan(100);
    for (const { size, draws, offset } of vectors) {
      expect(`${size}: ${String(drawsNeeded(BigInt(size)))}`).toBe(
        `${size}: ${String(draws.length)}`,
      );
      expect(`${size}: ${String(offsetOf(BigInt(size), draws))}`).toBe(`${size}: ${offset}`);
    }
  });

  it('takes one draw for up to 2^32 numbers, and two from there', () => {
    for (const [size, taken] of [
      [1n, 1],
      [2n ** 32n, 1],
      [2n ** 32n + 1n, 2],
    ] as const) {
      let draws = 0;
      drawOffset(size, () => {
        draws++;
        return 0;
      });
      expect(draws).toBe(taken);
    }
  });
});
