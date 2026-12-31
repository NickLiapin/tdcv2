/**
 * Run the examples in the user docs and compare against the output they claim.
 *
 * Documentation rots quietly: an example keeps looking plausible long after the
 * behaviour under it moved, and nothing fails. Auditing by hand found a stale
 * error message and two wrong measurements in one afternoon, which is exactly
 * the kind of thing that should not need an afternoon.
 *
 * This runs the REFERENCE only, which is what keeps it fast enough to sit in
 * `npm run check`. `scripts/audit-doc-examples-five-ways.mjs` runs the same
 * examples through all five implementations — the slower, deeper pass.
 *
 * Which examples count as checkable, and how one opts out, live in
 * `scripts/doc-examples.mjs`, shared so the two passes cannot disagree about
 * what the documentation even claims.
 *
 *   node scripts/check-doc-examples.mjs           # report
 *   node scripts/check-doc-examples.mjs --quiet   # only failures
 *   node scripts/check-doc-examples.mjs --update  # rewrite claims from reality
 */

import { execFile } from 'node:child_process';
import { mkdirSync, mkdtempSync, readFileSync, writeFileSync } from 'node:fs';
import { availableParallelism, tmpdir } from 'node:os';
import { join, dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';

import {
  DOC_NOW,
  DOC_ROOTS,
  docFiles,
  escapeTerminal,
  extractExamples,
  extractNotes,
  localeOf,
  matches,
  noteFault,
  refusalMatches,
  terminalParses,
} from '../../scripts/doc-examples.mjs';

const HERE = dirname(fileURLToPath(import.meta.url));
const REPO = resolve(HERE, '../..');
const CLI = join(REPO, 'typescript/dist/cli/main.js');

const execute = promisify(execFile);

async function run({ config, dir, i, refusal, rows }) {
  mkdirSync(dir, { recursive: true });
  const file = join(dir, `example-${String(i)}.tdc`);
  writeFileSync(file, config);
  const count = rows === undefined ? [] : ['--count', rows];
  const running = execute(process.execPath, [CLI, file, '--now', DOC_NOW, ...count], {
    encoding: 'utf8',
    // A doc may legitimately show a config with a large count; we only compare
    // the opening lines, but the child still prints all of it.
    maxBuffer: 512 * 1024 * 1024,
  });
  if (refusal === true) {
    // A run that stopped rejects, and one that only left a note does not; both said it on stderr.
    const { stderr } = await running.catch((error) => error);
    return (stderr ?? '').replace(/\s+$/, '');
  }
  return (await running).stdout.replace(/\s+$/, '');
}

/** The example a note speaks of: the last one above it. */
function exampleOf(note, examples) {
  const at = examples.findLastIndex((ex) => ex.expectedSpan[1] <= note.at);
  return { at, example: examples[at] };
}

/**
 * What every runnable example prints, keyed `<file> <index>`, before anything is judged.
 *
 * Each example is a process of its own and depends on no other, so half the cores run them at
 * once — half, because a run may split itself across cores too. The judging below stays in page
 * order, so the report reads the same however the runs were scheduled.
 */
async function runAll(files, dir) {
  const jobs = files.flatMap((file, f) => {
    const source = readFileSync(file, 'utf8');
    const examples = extractExamples(source, localeOf(file));
    const into = join(dir, String(f));
    const pages = examples.flatMap(({ skip, config, refusal }, i) =>
      skip === undefined ? [{ key: `${file} ${String(i)}`, config, refusal, dir: into, i }] : [],
    );
    const notes = extractNotes(source).flatMap((note, n) => {
      const { example } = exampleOf(note, examples);
      if (note.kind !== 'count' || example === undefined) return [];
      const i = `note-${String(n)}`;
      return [{ key: `${file} ${i}`, config: example.config, rows: note.rows, dir: into, i }];
    });
    return [...pages, ...notes];
  });
  const results = new Map();
  const worker = async () => {
    for (let job = jobs.shift(); job !== undefined; job = jobs.shift()) {
      try {
        results.set(job.key, { actual: await run(job) });
      } catch (error) {
        results.set(job.key, { error });
      }
    }
  };
  const workers = Math.max(1, Math.floor(availableParallelism() / 2));
  await Promise.all(Array.from({ length: workers }, worker));
  return results;
}

const quiet = process.argv.includes('--quiet');
const dir = mkdtempSync(join(tmpdir(), 'tdc-doc-check-'));
const update = process.argv.includes('--update');
const failures = [];
let updated = 0;
let checked = 0;
let skipped = 0;
let abridged = 0;
let notSelfContained = 0;
let noted = 0;

/** Every <Terminal> body in the three trees, whether or not it follows a config. */
const TERMINAL = /<Terminal[^>]*>\s*\{`([\s\S]*?)`\}\s*<\/Terminal>/g;

const files = DOC_ROOTS.flatMap(docFiles);
const results = await runAll(files, dir);

for (const file of files) {
  const name = file.slice(REPO.length + 1);
  let source = readFileSync(file, 'utf8');

  // Before anything is compared: does the page still compile? A body that is no
  // longer a valid template literal makes MDX refuse the whole file, and the
  // site build is half an hour away in a workflow nobody watches. Every
  // Terminal is read, not only the ones an example points at, because a broken
  // one anywhere costs the same page.
  for (const m of source.matchAll(TERMINAL)) {
    if (terminalParses(m[1])) continue;
    const line = source.slice(0, m.index).split('\n').length;
    failures.push({
      name,
      line,
      expected: '<Terminal> body that MDX can parse',
      actual: `RUN FAILED: the template literal does not close — a lone \\ or \` in ${JSON.stringify(
        m[1].slice(0, 60),
      )}`,
    });
  }

  const examples = extractExamples(source, localeOf(file));
  // Splices go tail-first so earlier spans stay valid.
  const splices = [];
  for (const [i, ex] of examples.entries()) {
    if (ex.skip !== undefined) {
      skipped++;
      if (!quiet) console.log(`  skip  ${name}:${String(ex.line)} — ${ex.skip}`);
      continue;
    }
    checked++;
    const { actual, error } = results.get(`${file} ${String(i)}`);
    if (error !== undefined) {
      if (ex.wrapped) {
        // The fragment needed something the page keeps in its prose — a sibling
        // column, a file, a parent. Completing it was a guess, and the guess did
        // not run, so this is not an example after all.
        notSelfContained++;
        checked--;
        continue;
      }
      failures.push({
        name,
        line: ex.line,
        expected: ex.expected,
        actual: `RUN FAILED: ${String(error)}`,
      });
      continue;
    }
    const verdict = ex.refusal ? refusalMatches(ex.expected, actual) : matches(ex.expected, actual);
    if (!verdict.ok) {
      if (update && !ex.refusal) {
        // Keep the page's shape: a claim that showed N lines keeps N lines,
        // now the first N the engine actually prints.
        const shown = ex.expected.split('\n').length;
        const trailer = ex.expected.endsWith('\n') ? '\n' : '';
        // Trailing spaces are written out trimmed: prettier strips them from markdown
        // on the way into a commit, so leaving them in would make the very next run
        // of this check disagree with the file it had just corrected. `matches` reads
        // both forms as the same, so nothing is lost.
        const shownText =
          actual
            .split('\n')
            .slice(0, shown)
            .map((line) => line.replace(/[ \t]+$/, ''))
            .join('\n') + trailer;
        // A <Terminal> body is JavaScript. Writing a backslash, a backtick or a
        // `${` into one raw is not a wrong VALUE, it is a file the site cannot
        // parse — which is exactly what a refreshed regex transcript did.
        const replacement = ex.terminal ? escapeTerminal(shownText) : shownText;
        splices.push([ex.expectedSpan, replacement]);
        updated++;
        continue;
      }
      failures.push({ name, line: ex.line, expected: ex.expected, actual });
    } else {
      if (verdict.abridged) abridged++;
      if (!quiet)
        console.log(`  ok    ${name}:${String(ex.line)}${verdict.abridged ? ' (abridged)' : ''}`);
    }
  }
  for (const [n, note] of extractNotes(source).entries()) {
    noted++;
    const { example } = exampleOf(note, examples);
    const { actual = '', error } = results.get(`${file} note-${String(n)}`) ?? {};
    const fault =
      example === undefined
        ? 'no example stands above it'
        : (error ?? noteFault(note, example.expected, actual));
    if (fault === undefined) continue;
    failures.push({ name, line: note.line, expected: note.says, actual: String(fault) });
  }

  if (splices.length > 0) {
    splices.sort((a, b) => b[0][0] - a[0][0]);
    for (const [[from, to], replacement] of splices) {
      source = source.slice(0, from) + replacement + source.slice(to);
    }
    writeFileSync(file, source);
    console.log(`  update ${name} — ${String(splices.length)} example(s) refreshed`);
  }
}

console.log(
  `\n${String(checked)} examples checked (${String(abridged)} abridged), ` +
    `${String(skipped)} skipped, ` +
    `${String(notSelfContained)} fragments that need their page, ` +
    `${String(noted)} notes on the text, ` +
    (update ? `${String(updated)} refreshed` : `${String(failures.length)} failing`),
);

for (const f of failures) {
  console.log(`\n--- ${f.name}:${String(f.line)}`);
  console.log('  claimed:');
  for (const l of f.expected.split('\n')) console.log(`    ${l}`);
  console.log('  actual:');
  for (const l of f.actual.split('\n')) console.log(`    ${l}`);
}

process.exit(failures.length > 0 ? 1 : 0);
