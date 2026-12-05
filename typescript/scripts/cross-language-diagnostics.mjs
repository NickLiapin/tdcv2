#!/usr/bin/env node
/**
 * The shared diagnostic cases: fill the codes a config produces, or verify them.
 *
 * A sibling of `cross-language-cases.mjs`, and it exists for the same reason. "The same config
 * behaves the same way in every implementation" is only half true if one of them accepts a
 * config the other refuses — a config that runs in Java and fails in TypeScript is a portability
 * bug even though no value was ever wrong.
 *
 * A case records the severity, the stable code and where the diagnostic points. Its WORDS —
 * message, hint and did-you-mean — live beside the cases in `diagnostic-text.json`, keyed
 * `file/case`. They used to be left out, so that wording could improve without touching five
 * implementations; in practice the five drifted apart sentence by sentence (a hint listing other
 * names, a suggestion missing, two lists sorted differently) and nothing noticed. A wording change
 * is now a `--update` here and the same sentence in every port. A parser diagnostic has no words
 * in the file: the parser runtime each language links words it in its own way.
 *
 *   --update   rewrite every `expected`, and `diagnostic-text.json`, from current behaviour
 *   (default)  verify both
 */

import { readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';

// How a case is DIAGNOSED lives in one module now, shared with the suite, which runs these same
// fixtures under coverage. See `shared-fixtures.mjs`.
import { DIAGNOSTICS_DIR as DIR, diagnoseCase, diagnoseCaseText } from './shared-fixtures.ts';

const update = process.argv.includes('--update');

let checked = 0;
let changed = 0;
const failures = [];

for (const file of readdirSync(DIR)
  .filter((f) => f.endsWith('.json'))
  .sort()) {
  const path = join(DIR, file);
  const doc = JSON.parse(readFileSync(path, 'utf8'));
  let fileChanged = false;

  for (const testCase of doc.cases) {
    checked += 1;
    let actual;
    try {
      actual = diagnoseCase(testCase.config, testCase.dataPath);
    } catch (error) {
      failures.push(`${file} / ${testCase.name}: ${error.message}`);
      continue;
    }

    // `demonstrates` is the guard against a mis-transcribed config: a case named after TDC062
    // that quietly produces TDC050 instead would otherwise be recorded as correct and then
    // held over every implementation forever.
    if (testCase.demonstrates && !actual.some((d) => d.split(' ')[1] === testCase.demonstrates)) {
      failures.push(
        `${file} / ${testCase.name}: claims to demonstrate ${testCase.demonstrates}, ` +
          `but the reference reports ${JSON.stringify(actual)}`,
      );
      continue;
    }

    const before = JSON.stringify(testCase.expected ?? null);
    if (update) {
      if (before !== JSON.stringify(actual)) {
        testCase.expected = actual;
        fileChanged = true;
        changed += 1;
      }
      continue;
    }
    if (before !== JSON.stringify(actual)) {
      failures.push(
        `${file} / ${testCase.name}\n` +
          `  expected: ${before}\n` +
          `  actual:   ${JSON.stringify(actual)}`,
      );
    }
  }

  if (fileChanged) {
    writeFileSync(path, `${JSON.stringify(doc, null, 2)}\n`);
    console.log(`updated ${file}`);
  }
}

// The words. Keyed `file/case` in the order the cases are read, so the file diffs cleanly.
const TEXT_PATH = join(dirname(DIR), 'diagnostic-text.json');
const words = {};
for (const file of readdirSync(DIR)
  .filter((f) => f.endsWith('.json'))
  .sort()) {
  const doc = JSON.parse(readFileSync(join(DIR, file), 'utf8'));
  for (const testCase of doc.cases) {
    words[`${file}/${testCase.name}`] = diagnoseCaseText(testCase.config, testCase.dataPath);
  }
}
const textDoc = {
  comment:
    'What each shared diagnostic case SAYS, in order: code, message, hint, did-you-mean. Keyed ' +
    '"file/case" after diagnostics/. Every implementation must word its diagnostics exactly so. ' +
    'Parser diagnostics are not listed. A case data folder is written {data}, the working ' +
    'directory {cwd}. Regenerate with: ' +
    'npm run diagnostics:update',
  cases: words,
};
const textJson = `${JSON.stringify(textDoc, null, 2)}\n`;
let before = '';
try {
  before = readFileSync(TEXT_PATH, 'utf8');
} catch {
  // first run: nothing to compare against
}
if (update) {
  if (JSON.stringify(JSON.parse(before || '{}')) !== JSON.stringify(textDoc)) {
    writeFileSync(TEXT_PATH, textJson);
    console.log('updated diagnostic-text.json');
  }
} else {
  const recorded = before ? JSON.parse(before).cases : {};
  for (const [key, actual] of Object.entries(words)) {
    if (JSON.stringify(recorded[key] ?? null) !== JSON.stringify(actual)) {
      failures.push(
        `diagnostic-text.json / ${key}\n` +
          `  expected: ${JSON.stringify(recorded[key] ?? null)}\n` +
          `  actual:   ${JSON.stringify(actual)}`,
      );
    }
  }
}

if (failures.length > 0) {
  console.error(`\n${failures.length} of ${checked} diagnostic cases do not match:\n`);
  for (const failure of failures) console.error(`  ${failure}\n`);
  console.error(
    'If the change is intended, run `npm run diagnostics:update` and review the diff.\n' +
      'A code that changes here changes what every implementation must report.',
  );
  process.exit(1);
}

console.log(
  update
    ? `${checked} diagnostic cases, ${changed} updated`
    : `${checked} diagnostic cases match the reference`,
);
