/**
 * Regenerate `fixtures/cross-language/filter-vectors.json` from the reference implementation.
 *
 * The formatting layer is small and full of decisions a port can get subtly wrong: which end a
 * mask index counts from, whether a range may run backwards, whether an unknown filter throws or
 * passes the value through. Pinning the answers as data lets every implementation be asked the
 * same questions instead of each being argued with separately.
 */

import { writeFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

import { applyFilter } from '../dist/format/transforms.js';

const HERE = dirname(fileURLToPath(import.meta.url));
const OUT = resolve(HERE, '../../fixtures/cross-language/filter-vectors.json');

/** [filter, argument, input] — the argument is empty where the filter takes none. */
const CASES = [
  ['mask', 'xxx-xxx', '1234567'],
  ['mask', 'w[1] w[0]', 'John Smith'],
  ['mask', 'w[0] *', 'John Ronald Reuel Tolkien'],
  ['mask', 'x[0]. *', 'John Smith'],
  ['mask', '[tel.] xxx', '123'],
  ['mask', 'x[-1]', 'abcdef'],
  ['mask', 'x[1..3]', 'abcdef'],
  ['mask', 'x[3..1]', 'abcdef'],
  ['mask', 'x[9]', 'abc'],
  ['mask', '\\x xx', 'abc'],
  ['mask', 'w[-1], w[0]', 'Ann Bee Cee'],
  // An end counted from the back that lands before the start leaves nothing; a range written
  // descending still descends.
  ['mask', '[<]w[1..-1][>]', 'Cher'],
  ['mask', '[<]w[1..-1][>]', 'Ann Bee Cee'],
  ['mask', '[<]x[2..-2][>]', 'ab'],
  ['mask', '[<]x[2..-2][>]', 'abcde'],
  ['mask', 'x[3..0]', 'abcdef'],
  ['mask', 'x[3..0]', 'ab'],
  ['mask', 'x[-1..0]', 'abc'],
  ['mask', 'x[-1..-3]', 'abcdef'],
  ['upper', '', 'straße'],
  ['lower', '', 'ÄÖÜ'],
  ['capitalize', '', 'мир труд'],
  ['title', '', 'mcDonald and sons'],
  ['upper', '', 'ıi'],
  ['capitalize', '', 'ıi'],
  // Whitespace is what ECMAScript's trim() takes it to be: the no-break and the wide spaces and
  // the byte-order mark are, U+0085, U+200B and the information separators are not.
  ['title', '', 'new\u00a0york'],
  ['title', '', 'a\u3000b\u2028c\u0085d\u001ce'],
  ['mask', 'w[1]', 'new\u00a0york'],
  ['trim', '', '\u00a0Austin\u00a0'],
  ['trim', '', '\ufeff\t\n\u000b\u000c\r\u1680\u2000\u200a\u2028\u2029\u202f\u205f\u3000x\ufeff'],
  ['trim', '', '\u0085x\u0085'],
  ['trim', '', '\u001cx\u001f'],
  ['trim', '', '\u200bx\u180e'],
  ['slice', '1,4', 'abcdefg'],
  ['slice', '2', 'abcdefg'],
  ['slice', '-3', 'abcdefg'],
  ['replace', 'a,X', 'banana'],
  ['trim', '', '  padded  '],
  ['group', '3,-', '1234567'],
  ['group', '4, ', '1234567890'],
  ['group', '3,_', '-123'],
  ['group', '3,_', '-1234567'],
  ['group', '3,_', '+1234'],
  ['group', '3,_', '-1234.5678'],
  ['group', '3,_', '-12-34'],
  ['compact', '', '1000000'],
  ['compact', '16', '255'],
  ['compact', '', 'not a number'],
  ['compact', '', '9007199254740993'],
  ['compact', '', '-9007199254740993'],
  ['compact', '', '9223372036854775807'],
  ['compact', '16', '-9223372036854775808'],
  ['compact', '', '9223372036854775808'],
  ['compact', '2', '-5'],
  ['csv', '', 'Knife set, 3 "pcs"'],
  ['sql', '', "O'Brien"],
  ['nosuchfilter', '', 'left alone'],
];

const vectors = CASES.map(([kind, arg, input]) => ({
  kind,
  arg,
  input,
  expected: applyFilter(kind, arg === '' ? undefined : arg, input),
}));

const document = {
  schemaVersion: 1,
  $comment:
    'Interpolation filters and positional masks, as the TypeScript reference computes them. ' +
    'Regenerate with `npm run fixtures:filters`. The formatting layer is shared by three ' +
    'places that mean the same thing — the case= attribute, the compute tags and the ' +
    '${{Name|filter}} syntax — so one of these drifting shows up in all of them.',
  vectors,
};

writeFileSync(OUT, `${JSON.stringify(document, null, 2)}\n`);
console.error(`wrote ${OUT} (${String(vectors.length)} vectors)`);
