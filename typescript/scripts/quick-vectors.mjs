#!/usr/bin/env node
/**
 * Regenerate `fixtures/cross-language/quick-vectors.json` from the reference.
 *
 * The quick API is five implementations of one contract — the same synthesised
 * config, the same 512-row batch, the same `#`-derived seed for the batch after
 * it — and nothing but a shared fixture keeps them honest about it. The values
 * here are captured from THIS implementation because TypeScript is the
 * reference; the other four read the file and must reproduce it.
 *
 * The 600-value case is the important one. Everything below 512 comes out of a
 * single underlying run, so two implementations can agree on all of it while
 * disagreeing completely about what happens when that run is exhausted — which
 * is the bug a user would hit first and report last.
 *
 *   npm run fixtures:quick            # rewrite the fixture
 *   npm run fixtures:quick -- --check # fail if it would change
 */

import { spawnSync } from 'node:child_process';
import { readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

import { BATCH_ROWS, QuickDraw, uninstalledPack } from '../dist/quick/draw.js';
import { tdc } from '../dist/quick/index.js';

const ROOT = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const TARGET = join(ROOT, 'fixtures', 'cross-language', 'quick-vectors.json');

const ADDRESSES = [
  { seed: 'demo', locale: 'en', address: 'person.lastName', count: 5 },
  { seed: 'demo', locale: 'en', address: 'person.male.firstName', count: 3 },
  { seed: 'demo', locale: 'en', address: 'company.industry', count: 2 },
  { seed: 'demo', locale: 'en', address: 'common.id.uuid', count: 2 },
  { seed: 'demo', locale: 'en', address: 'common.finance.iban', count: 2 },
  { seed: 'demo', locale: 'en', address: 'usa.docs.ssn', count: 3 },
  { seed: 'other', locale: 'en', address: 'person.lastName', count: 3 },
  { seed: 'l', locale: 'en', address: 'person.lastName', count: 1 },
  // Crosses the batch boundary: the one place implementations drift.
  { seed: 'batch', locale: 'en', address: 'person.lastName', count: 600 },

  // The locale, which every implementation exposes and nothing here used to pin: nine vectors
  // all said `en`, so a port that ignored the locale entirely passed the whole file.
  //
  // One address under three scripts, so a port that reaches the wrong list cannot come back with
  // something that merely looks plausible.
  { seed: 'demo', locale: 'ru', address: 'person.lastName', count: 3 },
  { seed: 'demo', locale: 'fr', address: 'person.lastName', count: 3 },
  { seed: 'demo', locale: 'ar', address: 'person.lastName', count: 3 },
  // A COMPOSED pack — `es/person/male/fullName.tdc` is a config, not a list of names — reached
  // through the quick API, where the whole config is synthesised around it.
  { seed: 'demo', locale: 'es', address: 'person.male.fullName', count: 2 },
  // An address that names its own pack outranks the locale: this must equal the `ru` vector
  // above, not the `en` list.
  { seed: 'demo', locale: 'en', address: 'ru.person.lastName', count: 2 },
  // And the other side of that rule: a country address is not a locale's to reinterpret, so this
  // must equal the first two of `demo`/`en`/`usa.docs.ssn`.
  { seed: 'demo', locale: 'ru', address: 'usa.docs.ssn', count: 2 },
];

/**
 * The same draws spelled as a PATH from the root of the API.
 *
 * `lang` and `country` say what kind of pack the next name is and are not part of the address.
 * Three implementations walk the path one member at a time and two take it as a string, so the
 * two halves can disagree about where an address starts — which the draws above, all of them
 * already addresses, cannot show.
 */
const PATHS = [
  { seed: 'demo', locale: 'en', path: 'person.lastName', count: 2 },
  { seed: 'demo', locale: 'en', path: 'country.usa.geo.city', count: 2 },
  { seed: 'demo', locale: 'en', path: 'country.usa.docs.ssn', count: 2 },
  { seed: 'demo', locale: 'en', path: 'lang.ru.person.lastName', count: 2 },
];

/** The message for a path whose pack is not installed names the pack, not the signpost. */
const PATH_DIAGNOSTICS = [
  {
    name: 'the-pack-is-the-name-after-lang',
    seed: 'm',
    locale: 'en',
    path: 'lang.x-pseudo.person.lastName',
    contains: [
      'the "x-pseudo" pack is not installed',
      '"x-pseudo.person.lastName" cannot be drawn',
      'tdcv2 pack add x-pseudo',
    ],
    absent: ['"lang"', 'Did you mean'],
  },
];

/** Draw a path the way a caller writes it: one member after another from the root. */
function walk({ seed, locale, path }, count) {
  const root = tdc.seed(seed).locale(locale);
  return path
    .split('.')
    .reduce((node, segment) => node[segment], root)
    .many(count);
}

const GENERATORS = [
  { seed: 'demo', type: 'number', attrs: { value: '18..80' }, count: 1 },
  { seed: 'x', type: 'number', attrs: { value: '1..1000' }, count: 4 },
  { seed: 'r', type: 'regex', attrs: { value: '[A-Z]{3}-[0-9]{4}' }, count: 3 },
  // The forms `number` gained when it stopped being a generator of ranges. The
  // quick API reaches the same generators the DSL does, so a widened grammar
  // that the five agree on in a config must also be one they agree on here.
  { seed: 'demo', type: 'number', attrs: { value: '50' }, count: 3 },
  { seed: 'demo', type: 'number', attrs: { value: '10,20,35' }, count: 5 },
  { seed: 'demo', type: 'number', attrs: { value: '0,10..20,99' }, count: 5 },
  { seed: 'demo', type: 'number', attrs: { value: '007' }, count: 2 },
  {
    seed: 'demo',
    type: 'number',
    attrs: { value: '50', anomaly: '0.5', anomaly_factor: '10' },
    count: 8,
  },
  // A value that follows from the row's number goes on past the 512th and the 1,024th.
  { seed: 'demo', type: 'increment', attrs: { value: '1' }, count: 1030 },
  {
    seed: 'demo',
    type: 'decrement',
    attrs: { value: '9.50', step: '0.25', missing: '0.2' },
    count: 520,
  },
  { seed: 'demo', type: 'text', attrs: { value: 'a,b,c', order: 'sequential' }, count: 520 },
  {
    seed: 'demo',
    type: 'date',
    attrs: { range: '2024-01-01..2027-01-01', format: 'YYYY-MM-DD', order: 'sequential' },
    count: 520,
  },
  {
    seed: 'demo',
    type: 'timeseries',
    attrs: { base: '10', amplitude: '5', period: '100', noise: '1' },
    count: 520,
  },
];

/**
 * What the quick API says when it cannot draw at all.
 *
 * These are the sentences the five wrote separately and then had to be converged by hand, which
 * is the definition of something that belongs in a shared fixture. `message` is generated below,
 * never written here.
 *
 * `verbatim: false` marks the one message an implementation is allowed to word differently, and
 * says which fragments it still owes: Maven puts no `tdcv2` on the PATH, so Java's install advice
 * also names `java -jar tdcv2-cli.jar` and cannot match the reference character for character.
 * Everything else is one sentence in all five.
 */
const DIAGNOSTICS = [
  {
    name: 'a-typo-names-the-nearest-address',
    seed: 'e',
    locale: 'en',
    address: 'usa.docs.sn',
    verbatim: true,
  },
  {
    // `ipv4` and `ipv6` are equally near. The first in the alphabet is the answer, in every run.
    name: 'of-two-equally-near-the-first-in-the-alphabet',
    seed: 'e',
    locale: 'en',
    address: 'common.internet.ipv5',
    verbatim: true,
  },
  {
    // The near miss is found against the LOCALE-QUALIFIED form too: what was typed has no locale
    // and what is proposed does.
    name: 'the-nearest-address-may-be-the-qualified-one',
    seed: 'e',
    locale: 'en',
    address: 'company.industri',
    verbatim: true,
  },
  {
    // The same shape of typo under another locale: the message names that locale, and proposes a
    // Russian address rather than an English one.
    name: 'the-locale-decides-which-near-miss-is-meant',
    seed: 'e',
    locale: 'ru',
    address: 'person.lastNam',
    verbatim: true,
  },
  {
    // Far enough away that a suggestion would be an invention. No hint at all is the contract.
    name: 'a-name-nothing-is-near-gets-no-suggestion',
    seed: 'e',
    locale: 'en',
    address: 'person.qqqqqqqqqqqqqq',
    verbatim: true,
  },
  {
    // The fork the five diverged on. A pack that is real but not downloaded must not be answered
    // with another language's address — that offers English to someone who asked for something else.
    //
    // The locale here must be a canonical code that will NEVER hold data, because a repo checkout
    // carries every written pack. This said `af` until Afrikaans was written, at which point the
    // draw succeeded and the vector proved nothing. `x-pseudo` is moment.js's pseudo-locale for
    // testing, not a human language. data/scripts/check-quick-uninstalled-locale.mjs fails the
    // moment whatever is named here gains a data file, so the next person is told why.
    name: 'an-uninstalled-pack-is-not-a-typo',
    seed: 'm',
    locale: 'en',
    address: 'x-pseudo.person.lastName',
    verbatim: false,
    contains: [
      'the "x-pseudo" pack is not installed',
      '"x-pseudo.person.lastName" cannot be drawn',
      'tdcv2 pack add x-pseudo',
    ],
    absent: ['Did you mean'],
  },
  {
    // The same missing pack asked for by the locale. The address is right, and its first segment
    // is no pack: the advice used to be `pack add person`.
    name: 'an-uninstalled-locale-names-its-own-pack',
    seed: 'm',
    locale: 'x-pseudo',
    address: 'person.lastName',
    verbatim: false,
    contains: [
      'the "x-pseudo" pack is not installed',
      '"person.lastName" cannot be drawn',
      'tdcv2 pack add x-pseudo',
    ],
    absent: ['"person" pack', 'Did you mean'],
  },
  {
    // A typo in the FIRST segment, which used to be read as the name of a missing pack.
    name: 'a-typo-in-the-first-segment-is-a-typo',
    seed: 'e',
    locale: 'en',
    address: 'persn.lastName',
    verbatim: true,
  },
  {
    // The address resolves, so what the validator said about the attribute is what comes back.
    name: 'an-unknown-parameter-is-about-the-parameter',
    seed: 'e',
    locale: 'en',
    address: 'person.lastName',
    attrs: { gendr: 'female' },
    verbatim: false,
    contains: ['"gendr" is not a parameter of "person.lastName"'],
    absent: ['not installed', 'unknown address'],
  },
];

/**
 * Values written as a caller writes them, not as text: a number, `true`, and a number for the seed.
 *
 * TypeScript, Python and C# take them through the public API and turn them into the text a config
 * has. In Java and Rust the types ask for text to begin with, so there each is given as text, and
 * the draw has to be the same. `value` alone is the bare argument: `tdc.gen.number(50)`.
 */
const WRITTEN = [
  { seed: 42, type: 'number', attrs: { value: '1..9', length: 5, first_zero: true }, count: 3 },
  { seed: 42, type: 'number', attrs: { value: '0..99', length: 2, first_zero: false }, count: 4 },
  { seed: 0, type: 'number', value: 50, count: 2 },
  { seed: 0.5, type: 'increment', attrs: { value: 1, step: 0.25 }, count: 3 },
  { seed: true, type: 'text', attrs: { value: 'a,b,c', missing: 0.5 }, count: 12 },
];

/** Draw it through the public API, as a caller does. */
function drawWritten({ seed, type, attrs, value, count }) {
  return tdc.seed(seed).gen[type].many(count, attrs ?? value);
}

/**
 * Which pack the advice names, given the addresses there are.
 *
 * Here and not among the diagnostics, because a checkout has every pack: no locale but the pseudo
 * one is missing in it. A regional name is the pack of its language where it has none of its own,
 * and `null` is an address whose fault is something else.
 */
const HERE = ['common.id.uuid', 'en.person.lastName', 'usa.geo.city'];
const MISSING_PACKS = [
  { address: 'person.lastName', locale: 'ru' },
  { address: 'person.lastName', locale: 'ru-RU' },
  { address: 'person.lastName', locale: 'pt-BR' },
  { address: 'person.lastName', locale: 'zh-TW' },
  { address: 'person.lastName', locale: 'zh-Hant-TW' },
  { address: 'person.lastName', locale: 'zz' },
  { address: 'person.lastName', locale: 'en-GB' },
  { address: 'ru-RU.person.lastName', locale: 'en' },
  { address: 'japan.geo.city', locale: 'en' },
  { address: 'persn.lastName', locale: 'en' },
];

/** The message the reference raises for a draw that cannot happen. */
function refusal({ seed, locale, address, attrs = {} }) {
  try {
    new QuickDraw(seed, locale).draw({ type: 'template', attrs: { value: address, ...attrs } }, 1);
  } catch (error) {
    return error.message;
  }
  throw new Error(`${address} under locale "${locale}" was expected to fail, and did not`);
}

function pathRefusal(testCase) {
  try {
    walk(testCase, 1);
  } catch (error) {
    return error.message;
  }
  throw new Error(`${testCase.path} was expected to fail, and did not`);
}

const document = {
  schemaVersion: 1,
  $comment:
    'The quick API — one value, one call, no config — as the TypeScript reference computes ' +
    'it. Every implementation opens a run of 512 rows under the given seed, reads values from ' +
    'it in order, and reopens under the seed plus "#<batch>" when that run is exhausted — except for a value that ' +
    'follows from the number of the row (a counter, a timeseries, order="sequential"), which ' +
    'reopens the same seed twice as long and goes on where it stopped; the ' +
    '600-value case is there because that boundary is the one place two implementations drift ' +
    'without anything else noticing. `addresses` carries the locale each draw runs under, and ' +
    'an address that names its own pack outranks it. `diagnostics` carries what the API says ' +
    'when it cannot draw at all: `message` is the reference wording, and where `verbatim` is ' +
    'false an implementation may word it differently but still owes every fragment in ' +
    '`contains` and none of those in `absent`. `paths` are the same draws spelled from the root ' +
    'of the API, where `lang` and `country` announce a pack and are not part of the address; ' +
    '`pathDiagnostics` is what a path says when its pack is missing. `written` are draws whose ' +
    'arguments are numbers and booleans rather than text, the seed too, and `value` alone is the ' +
    'bare argument. `missingPacks` says which pack the advice names (`pack`, or null for none) ' +
    'when only the addresses in `known` exist. Regenerate with ' +
    '`npm run fixtures:quick`.',
  batchRows: BATCH_ROWS,
  addresses: ADDRESSES.map((c) => ({
    ...c,
    expected: new QuickDraw(c.seed, c.locale).draw(
      { type: 'template', attrs: { value: c.address } },
      c.count,
    ),
  })),
  paths: PATHS.map((p) => ({ ...p, expected: walk(p, p.count) })),
  pathDiagnostics: PATH_DIAGNOSTICS.map((d) => ({ ...d, message: pathRefusal(d) })),
  generators: GENERATORS.map((g) => ({
    ...g,
    expected: new QuickDraw(g.seed, undefined).draw({ type: g.type, attrs: g.attrs }, g.count),
  })),
  written: WRITTEN.map((w) => ({ ...w, expected: drawWritten(w) })),
  diagnostics: DIAGNOSTICS.map((d) => ({ ...d, message: refusal(d) })),
  missingPacks: {
    known: HERE,
    cases: MISSING_PACKS.map((m) => ({
      ...m,
      pack: uninstalledPack(m.address, m.locale, HERE) ?? null,
    })),
  },
};

/**
 * Written the way a commit will leave it.
 *
 * lint-staged runs prettier over the fixture, and prettier keeps a short array on
 * one line where `JSON.stringify` gives each element its own. Formatting only one
 * side means the check fails on whitespace immediately after every commit — which
 * is exactly how `quick:check` spent its life red before it was made to format
 * both sides too.
 */
function formatted(value) {
  const json = `${JSON.stringify(value, null, 2)}\n`;
  const result = spawnSync('npx', ['prettier', '--stdin-filepath', TARGET], {
    cwd: join(ROOT, 'typescript'),
    input: json,
    encoding: 'utf8',
  });
  return result.status === 0 ? result.stdout : json;
}

const rendered = formatted(document);

if (process.argv.includes('--check')) {
  const current = readFileSync(TARGET, 'utf8');
  // Compared as DATA as well as text: a fixture that differs only in whitespace is
  // the same contract, and saying otherwise would train everyone to ignore this.
  const sameData = JSON.stringify(JSON.parse(current)) === JSON.stringify(JSON.parse(rendered));
  if (!sameData) {
    console.error(
      'quick-vectors.json is out of date with this implementation.\n' +
        'Run `npm run fixtures:quick` and commit the result — or, if the change was ' +
        'not intended, the reference just moved and the other four will now disagree.',
    );
    process.exit(1);
  }
  console.log(
    `quick vectors match (${String(document.addresses.length)} addresses, ` +
      `${String(document.paths.length)} paths, ` +
      `${String(document.generators.length)} generators, ` +
      `${String(document.diagnostics.length)} diagnostics)`,
  );
} else {
  writeFileSync(TARGET, rendered);
  console.log(`wrote ${TARGET}`);
}
