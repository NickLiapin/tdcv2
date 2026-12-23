/**
 * Regenerate `fixtures/cross-language/range-vectors.json`: which number of a wide range a set of
 * draws names.
 *
 * One draw has 2^32 values. A range of more numbers takes a draw for every 32 bits of its size and
 * reads them as one integer `k`, the first draw highest: the offset is `floor(k * size / 2^(32n))`.
 * The product needs up to 128 bits for the whole 64-bit range and more for a range with decimals,
 * so each port multiplies in its own way, and each has its own way to lose the top or the bottom.
 * The arithmetic here is BigInt and knows no width.
 */

import { writeFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const HERE = dirname(fileURLToPath(import.meta.url));
const OUT = resolve(HERE, '../../fixtures/cross-language/range-vectors.json');

const SIZES = [
  2n ** 32n + 1n,
  2n ** 33n,
  9000000000n,
  99n * 10n ** 9n + 1n,
  2n ** 53n,
  2n ** 53n + 1n,
  2n ** 63n - 1n,
  2n ** 63n,
  2n ** 64n - 1n,
  2n ** 64n,
  2n ** 64n + 1n,
  10n ** 20n + 1n,
  2n ** 96n,
  2n ** 96n + 1n,
  (2n ** 64n - 1n) * 10n ** 10n + 1n,
];

const MAX = 2 ** 32 - 1;
let state = 0x9e3779b9;
const next = () => {
  state = (Math.imul(state, 1664525) + 1013904223) >>> 0;
  return state;
};

const vectors = SIZES.flatMap((size) => {
  let draws = 1;
  while ((size - 1n) >> BigInt(32 * draws) > 0n) draws++;
  const sets = [
    new Array(draws).fill(0),
    new Array(draws).fill(MAX),
    Array.from({ length: draws }, (_, i) => (i === 0 ? 0 : MAX)),
    Array.from({ length: draws }, (_, i) => (i === 0 ? MAX : 0)),
    ...Array.from({ length: 4 }, () => Array.from({ length: draws }, next)),
  ];
  return sets.map((set) => {
    const k = set.reduce((sum, draw) => (sum << 32n) | BigInt(draw), 0n);
    return {
      size: String(size),
      draws: set,
      offset: String((k * size) >> BigInt(32 * draws)),
    };
  });
});

const document = {
  schemaVersion: 1,
  $comment:
    'How many numbers a range holds, the draws made for one value (each `k` of `u = k / 2^32`), and ' +
    'the offset from the lower bound they name together. As many draws as listed are needed, no ' +
    'more. Regenerate with `npm run fixtures:ranges`.',
  vectors,
};

writeFileSync(OUT, `${JSON.stringify(document, null, 2)}\n`);
console.error(`wrote ${OUT} (${String(vectors.length)} vectors)`);
