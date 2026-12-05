#!/usr/bin/env node
/**
 * Build `fixtures/cross-language/diagnostics/mutations.json`: every shared diagnostic case's
 * config, broken once more in one small way.
 *
 * The hand-written cases pin what someone thought to check. The drifts between the five
 * implementations kept turning up just beside them — a typo one attribute further on, two
 * errors in one element, a sequence moved below its reader — and were found by hand, one at a
 * time, by agents running both validators over mutated configs. This makes that sweep a fixed,
 * shared corpus instead: the same mutations, seeded by the case name, so the file is identical
 * on every run, and every implementation must report what the reference reports for each.
 *
 * The configs are written here; their `expected` codes and their words come from the usual
 * `npm run diagnostics:update`, like any other case.
 *
 *   node scripts/diagnostics-mutations.mjs [--out <file>]
 */

import { readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const HERE = dirname(fileURLToPath(import.meta.url));
const DIR = resolve(HERE, '../../fixtures/cross-language/diagnostics');
const OUT_NAME = 'mutations.json';
const outArg = process.argv.indexOf('--out');
const OUT = outArg >= 0 ? resolve(process.argv[outArg + 1]) : join(DIR, OUT_NAME);

/** A small seeded generator (mulberry32) keyed by a string, so each case mutates the same way. */
function rng(key) {
  let h = 1779033703 ^ key.length;
  for (let i = 0; i < key.length; i++) {
    h = Math.imul(h ^ key.charCodeAt(i), 3432918353);
    h = (h << 13) | (h >>> 19);
  }
  let a = h >>> 0;
  return () => {
    a = (a + 0x6d2b79f5) | 0;
    let t = Math.imul(a ^ (a >>> 15), 1 | a);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

const pick = (r, list) => list[Math.floor(r() * list.length)];

/** Every match of `re` in `s`, with its index. */
function matches(s, re) {
  const out = [];
  for (const m of s.matchAll(re)) out.push({ text: m[0], index: m.index ?? 0, groups: m });
  return out;
}

const splice = (s, at, len, text) => s.slice(0, at) + text + s.slice(at + len);

/**
 * The mutations. Each returns the broken config, or undefined when the config offers nothing
 * for it to break. Kept to the mistakes people make: a typo, a missing or a stray attribute, a
 * nonsense value, a tag misspelled, an element doubled, dropped or moved.
 */
const MUTATIONS = {
  'drop-attribute': (s, r) => {
    const ms = matches(s, / [a-z_]+="[^"]*"/g);
    if (ms.length === 0) return undefined;
    const m = pick(r, ms);
    return splice(s, m.index, m.text.length, '');
  },
  'misspell-attribute': (s, r) => {
    const ms = matches(s, / ([a-z_]{3,})="/g);
    if (ms.length === 0) return undefined;
    const m = pick(r, ms);
    const name = m.groups[1];
    const i = 1 + Math.floor(r() * (name.length - 2));
    const typo = name.slice(0, i) + name[i + 1] + name[i] + name.slice(i + 2);
    return typo === name ? undefined : splice(s, m.index + 1, name.length, typo);
  },
  'garble-value': (s, r) => {
    const ms = matches(s, / (value|count|percent|if|of|expr|parent|repeat|format|on|is)="[^"]*"/g);
    if (ms.length === 0) return undefined;
    const m = pick(r, ms);
    const name = m.groups[1];
    return splice(s, m.index, m.text.length, ` ${name}="?? 1..x"`);
  },
  'misspell-tag': (s, r) => {
    const ms = matches(s, /<(gen|sequence|case|mix|switch|pool|line|data)\b/g);
    if (ms.length === 0) return undefined;
    const m = pick(r, ms);
    const tag = m.groups[1];
    const typo = tag.length > 2 ? tag[0] + tag[2] + tag[1] + tag.slice(3) : tag + 'x';
    // A paired tag is misspelled at both ends, or the parser sees an unclosed element.
    const opened = splice(s, m.index + 1, tag.length, typo);
    const close = opened.indexOf(`</${tag}>`, m.index);
    return close < 0 ? opened : splice(opened, close + 2, tag.length, typo);
  },
  'double-sequence': (s, r) => {
    const ms = matches(
      s,
      /<sequence\b[^>]*\/>|<sequence\b[^>]*>(?:(?!<sequence\b)[\s\S])*?<\/sequence>/g,
    );
    if (ms.length === 0) return undefined;
    const m = pick(r, ms);
    return splice(s, m.index, m.text.length, m.text + m.text);
  },
  'drop-gen': (s, r) => {
    const ms = matches(s, /<gen\b[^>]*\/>/g);
    if (ms.length === 0) return undefined;
    const m = pick(r, ms);
    return splice(s, m.index, m.text.length, '');
  },
  'move-sequence-last': (s, r) => {
    const ms = matches(s, /<sequence\b[^>]*>(?:(?!<sequence\b)[\s\S])*?<\/sequence>/g);
    if (ms.length < 2) return undefined;
    const m = pick(r, ms.slice(0, -1));
    const without = splice(s, m.index, m.text.length, '');
    const end = without.indexOf('</env>');
    return end < 0 ? undefined : splice(without, end, 0, m.text);
  },
  'stray-attribute': (s, r) => {
    const ms = matches(s, /<(gen|sequence|line|data|case|mix|pool)\b/g);
    if (ms.length === 0) return undefined;
    const m = pick(r, ms);
    const at = m.index + 1 + m.groups[1].length;
    return splice(s, at, 0, pick(r, [' colour="red"', ' percnt="50"', ' uniq="maybe"', ' if=""']));
  },
};
const KINDS = Object.keys(MUTATIONS);

/** The passes over every case: a salt for the seed, and a suffix that keeps the names apart. */
const PASSES = [
  { salt: '', suffix: '' },
  { salt: '#2', suffix: '--2' },
];

const cases = [];
const seen = new Set();
const sources = readdirSync(DIR)
  .filter((f) => f.endsWith('.json') && f !== OUT_NAME)
  .sort()
  .map((file) => ({ file, doc: JSON.parse(readFileSync(join(DIR, file), 'utf8')) }));
// Two passes, each with a seed of its own: the second breaks every config another way. The
// passes run one after the other, and the first one's seed is the case name alone, so adding
// the second moved none of the first: a duplicate it finds can only be one of its own.
for (const pass of PASSES) {
  for (const { file, doc } of sources) {
    for (const testCase of doc.cases) {
      // A case that reads a data folder would need it to mean the same broken; leave those alone.
      if (testCase.dataPath) continue;
      const r = rng(`${file}/${testCase.name}${pass.salt}`);
      // Two tries at a kind that applies; a config with nothing to break is skipped.
      for (let attempt = 0; attempt < 2; attempt++) {
        const kind = pick(r, KINDS);
        const broken = MUTATIONS[kind](testCase.config, r);
        if (broken === undefined || broken === testCase.config || seen.has(broken)) continue;
        seen.add(broken);
        cases.push({
          name: `${file.replace(/\.json$/, '')}--${testCase.name}--${kind}${pass.suffix}`,
          demonstrates: '',
          description: `${kind} applied to ${file} / ${testCase.name}`,
          config: broken,
          expected: [],
        });
        break;
      }
    }
  }
}

const out = {
  schemaVersion: 1,
  $comment:
    'Generated by typescript/scripts/diagnostics-mutations.mjs — every other case here, broken ' +
    'in one small way (a typo, a dropped or stray attribute, a nonsense value, a misspelled ' +
    'tag, a doubled, dropped or moved element), twice with different seeds (names ending --2 ' +
    'are the second pass), seeded by the case name. Each ' +
    'implementation must report what the reference reports. Do not edit by hand; regenerate, ' +
    'then npm run diagnostics:update.',
  cases,
};
writeFileSync(OUT, `${JSON.stringify(out, null, 2)}\n`);
console.log(`${String(cases.length)} mutated configs written to ${OUT}`);
