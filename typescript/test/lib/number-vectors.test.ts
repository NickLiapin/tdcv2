/**
 * The text of a double, from the shared vectors the four ports print against.
 *
 * Here it is `String(x)` and cannot fail on its own; what the test holds is the file: vectors
 * written by hand, or by a script that lost a bit on the way, would pin the ports to a mistake.
 */

import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';

interface Vector {
  readonly bits: string;
  readonly text: string;
}

const path = fileURLToPath(
  new URL('../../../fixtures/cross-language/number-vectors.json', import.meta.url),
);
const { vectors, reads } = JSON.parse(readFileSync(path, 'utf8')) as {
  vectors: Vector[];
  reads: Vector[];
};

describe('number vectors', () => {
  it('print each double the way ECMAScript does', () => {
    expect(vectors.length).toBeGreaterThan(400);
    for (const { bits, text } of vectors) {
      const view = new DataView(new ArrayBuffer(8));
      view.setBigUint64(0, BigInt(`0x${bits}`));
      expect(`${bits} ${String(view.getFloat64(0))}`).toBe(`${bits} ${text}`);
    }
  });

  it('read each text the way an expression counts it', () => {
    expect(reads.length).toBeGreaterThan(80);
    for (const { bits, text } of reads) {
      const view = new DataView(new ArrayBuffer(8));
      view.setFloat64(0, Number(text));
      const actual = Number.isNaN(Number(text))
        ? 'NaN'
        : view.getBigUint64(0).toString(16).padStart(16, '0');
      expect(`${text}: ${actual}`).toBe(`${text}: ${bits}`);
    }
  });
});
