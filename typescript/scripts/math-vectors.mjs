/**
 * Refill `value` in `fixtures/cross-language/math-vectors.json` from the reference implementation.
 *
 * Each vector holds two answers. `value` is the double TdcMath returns, and every port has to
 * return the same one. `nearest` is the double nearest the TRUE value, worked out by mpmath with
 * hundreds of bits to spare; nothing in this repository can compute it, so this script leaves it
 * alone and stops if a refilled `value` has moved more than four doubles away from it.
 *
 * To add a point, write `{ "fn": …, "args": […], "nearest": … }` with `nearest` from mpmath —
 *   python3 -c "import mpmath as m; m.mp.prec = 2600; print(float(m.digamma(m.mpf(0.1))))"
 * — and run this after `npm run build`, then `npx prettier --write` on the file.
 */

import { readFileSync, writeFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

import * as TdcMath from '../dist/math/tdc-math.js';

const HERE = dirname(fileURLToPath(import.meta.url));
const FILE = resolve(HERE, '../../fixtures/cross-language/math-vectors.json');
const CEILING = 4n;

const view = new DataView(new ArrayBuffer(8));

/** A double's bits as a sign-magnitude ordering, so subtraction counts steps. */
function ordinal(x) {
  view.setFloat64(0, x);
  const bits = view.getBigUint64(0);
  const sign = 1n << 63n;
  return bits & sign ? sign - bits : bits;
}

const document = JSON.parse(readFileSync(FILE, 'utf8'));
for (const vector of document.vectors) {
  const value = TdcMath[vector.fn](...vector.args);
  const apart = ordinal(value) - ordinal(vector.nearest);
  if (!Number.isFinite(value) || apart > CEILING || apart < -CEILING) {
    throw new Error(
      `${vector.fn}(${vector.args.join(', ')}) is ${String(value)}, true value ${String(vector.nearest)}`,
    );
  }
  vector.value = value;
}

writeFileSync(FILE, `${JSON.stringify(document, null, 2)}\n`);
console.log(`${document.vectors.length} math vectors written`);
