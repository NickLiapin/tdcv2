/**
 * Regenerate `fixtures/cross-language/number-vectors.json`: how a double is written as text.
 *
 * The rule is ECMAScript's `Number.prototype.toString` — the shortest digits that read back as the
 * same double, plain from 1e-6 up to 1e21 and with an exponent outside. Every language has a
 * shortest-digits printer and every one switches to an exponent somewhere else, so the five wrote
 * `pow(2, 64)` four ways. A double is given by its 64 bits: a decimal in a JSON file would be
 * parsed by the very code under test.
 *
 * `reads` is the way back, ECMAScript's `Number(text)`: what a text column counts as in an
 * expression. Every language's own parser reads something more — `infinity`, `1_000`, `1d` — or
 * something less, `0b101`.
 */

import { writeFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const HERE = dirname(fileURLToPath(import.meta.url));
const OUT = resolve(HERE, '../../fixtures/cross-language/number-vectors.json');

const view = new DataView(new ArrayBuffer(8));
const bitsOf = (value) => {
  view.setFloat64(0, value);
  return view.getBigUint64(0).toString(16).padStart(16, '0');
};
const fromBits = (bits) => {
  view.setBigUint64(0, bits);
  return view.getFloat64(0);
};

const EDGES = [
  0,
  -0,
  1,
  -1,
  0.1,
  0.5,
  1 / 3,
  // Half way between two spellings of sixteen digits: …165.2 and …165.3.
  4503599627370495.5 / 3,
  100,
  123456.789,
  0.001,
  0.0001,
  0.00001,
  0.000001,
  0.0000001,
  9.99999e-7,
  1.5e-7,
  1e-10,
  5e-324,
  2.2250738585072014e-308,
  1.7976931348623157e308,
  1e15,
  1e16,
  1e17,
  123456789012345680,
  2 ** 53,
  2 ** 53 + 2,
  2 ** 63,
  2 ** 64,
  1e19,
  1e20,
  1.5e20,
  999999999999999900000,
  1e21,
  1.5e21,
  5.184705528587072e21,
  1e22,
  1e100,
  4.35,
  0.3,
  2.5e-5,
  9007199254740993e3,
].flatMap((v) => [v, -v]);

// A fixed walk over the bit patterns, so every magnitude is met and a rerun changes nothing.
const walked = [];
let state = 0x9e3779b97f4a7c15n;
while (walked.length < 200) {
  state = (state * 6364136223846793005n + 1442695040888963407n) & 0xffffffffffffffffn;
  const value = fromBits(state);
  if (Number.isFinite(value)) walked.push(value);
}
// The same mantissas pulled into the range where data lives: 1e-9 to 1e24.
const near = walked.map((v, i) => {
  const mantissa = v / 2 ** Math.floor(Math.log2(Math.abs(v)));
  return mantissa * 10 ** ((i % 34) - 9);
});

// Keyed by the bits: `0` and `-0` each arrive twice above.
const texts = new Map(
  [...EDGES, ...walked, ...near.filter(Number.isFinite)].map((v) => [bitsOf(v), String(v)]),
);
const vectors = Array.from(texts, ([bits, text]) => ({ bits, text }));

const READS = [
  '',
  '  ',
  '0',
  '-0',
  '+0',
  '007',
  '-007',
  '+007',
  '5',
  '+5',
  '-5',
  '+-5',
  '--5',
  '5.',
  '.5',
  '-.5',
  '+.5',
  '.',
  '+',
  '-',
  '1.5.2',
  '1e3',
  '1E+3',
  '1e-3',
  '1e',
  'e5',
  '1e5.5',
  '1e400',
  '-1e400',
  '1e-400',
  '1e21',
  '0.1',
  '1.50',
  '123456789012345678901234567890',
  '9223372036854775807',
  '9223372036854775808',
  '-9223372036854775809',
  '2.2250738585072011e-308',
  'Infinity',
  '+Infinity',
  '-Infinity',
  'infinity',
  'INFINITY',
  'inf',
  '-inf',
  'INF',
  'NaN',
  'nan',
  '-nan',
  '\u221e',
  '-\u221e',
  '0x10',
  '0X1f',
  '-0x10',
  '+0x10',
  '0x',
  '0xg',
  '0x1.8',
  '0x1p3',
  '0x 1',
  '0x-1',
  '0x1_0',
  '0b101',
  '0B11',
  '0b2',
  '0b',
  '0o17',
  '0O7',
  '0o8',
  '0x7fffffffffffffff',
  '0xffffffffffffffff',
  '0x1ffffffffffffffffff',
  '0x20000000000001',
  '0x20000000000003',
  '0x200000000000010000001',
  '1_000',
  '1,5',
  '1 000',
  '1d',
  '1f',
  '1D',
  '1F',
  '2m',
  '5%',
  '$5',
  '(5)',
  '\uff11\uff12',
  '\u0663',
  ' 5',
  '5 ',
  '\t5\n',
  '\u00a05',
  '\ufeff5',
  '\u20035\u2003',
  '\u30005',
  '\u00855',
  '5\u0085',
  '\u200b5',
  '\u001c5',
  '\u180e5',
  'true',
  'null',
  'abc',
  'x5',
];
const reads = READS.map((text) => {
  const value = Number(text);
  return { text, bits: Number.isNaN(value) ? 'NaN' : bitsOf(value) };
});

const document = {
  schemaVersion: 1,
  $comment:
    'A double, given by its 64 bits in hexadecimal, and the text it is printed as. ' +
    '`reads` is the way back: a text, and the bits of the number it counts as, or NaN. ' +
    'Regenerate with `npm run fixtures:numbers`.',
  vectors,
  reads,
};

writeFileSync(OUT, `${JSON.stringify(document, null, 2)}\n`);
console.error(`wrote ${OUT} (${String(vectors.length)} vectors, ${String(reads.length)} reads)`);
