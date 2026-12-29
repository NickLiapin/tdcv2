/**
 * What the install checks share: the config they run, the names it has to print, and how to
 * start a command on any system.
 *
 * The answer is written down rather than computed, because an install check must not need a
 * second implementation beside it. It used to be written down in each check, where nothing
 * read it between releases: a change that moved the values left it stale until the day of the
 * release. `typescript/test/cli/install-probe.test.ts` compares it with the reference on every run.
 */

import { spawn } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

/**
 * A pack address needs both things a package can forget: the parser, and the starter packs.
 * The letters outside ASCII are for Windows, where a program that leaves the encoding to the
 * system reads or prints them wrong and passes any check made of English names.
 */
export const CONFIG =
  '<tdc><env count="3" seed="s" local="en"><sequence name="V">' +
  '<gen type="template" value="person.lastName"/></sequence></env>' +
  '<block><line><data>${{V}} é Ж 中</data></line></block></tdc>';

/** The whole output, line ends included: they are part of "the same bytes". */
export const EXPECTED = 'Wade é Ж 中\nColeman é Ж 中\nDonovan é Ж 中\n';

export const WINDOWS = process.platform === 'win32';

/** Run to completion, whatever the outcome. */
export function attempt(command, args, { cwd, env = process.env } = {}) {
  return new Promise((resolve) => {
    // npm, npx and gradlew are batch files on Windows, and Node starts those through a shell only.
    const shell = WINDOWS && /^(npm|npx|\.\\gradlew)$/.test(command);
    const child = spawn(command, args, { cwd, env, shell, stdio: ['ignore', 'pipe', 'pipe'] });
    child.stdout.setEncoding('utf8');
    child.stderr.setEncoding('utf8');
    let stdout = '';
    let output = '';
    child.stdout.on('data', (chunk) => {
      stdout += chunk;
      output += chunk;
    });
    child.stderr.on('data', (chunk) => (output += chunk));
    child.on('error', (e) => resolve({ ok: false, stdout, output: output + e.message }));
    child.on('close', (code) => resolve({ ok: code === 0, stdout, output }));
  });
}

/** Run, and throw with the end of the output when it fails. */
export async function run(command, args, cwd, env) {
  const r = await attempt(command, args, { cwd, env });
  if (!r.ok) {
    // Long enough for pip, which repeats itself after the error it is about.
    const tail = r.output.trim().split('\n').slice(-60).join('\n');
    throw new Error(`${[command, ...args].join(' ')}\n${tail}`);
  }
  return r.stdout;
}

/** A surname out of the Russian pack, which no install carries: it has to be downloaded. */
const RUSSIAN =
  '<tdc><env count="1" seed="s" local="ru"><sequence name="V">' +
  '<gen type="template" value="person.lastName"/></sequence></env>' +
  '<block><line><data>${{V}}</data></line></block></tdc>';

function expect(what, got, wanted) {
  const same = typeof wanted === 'string' ? got === wanted : wanted.test(got);
  if (!same) throw new Error(`${what}: got ${JSON.stringify(got)}, expected ${String(wanted)}`);
}

/**
 * What the installation page has a newcomer do with the command it just gave them, in a new
 * folder: a config to the screen and into a file, `init`, its first example, a language pack.
 *
 * Answers with everything the data commands printed. `expected` is for a released version,
 * whose values can differ from this checkout's: there the text is compared between languages.
 */
export async function firstSteps(command, args, dir, expected = EXPECTED) {
  mkdirSync(dir, { recursive: true });
  const tdcv2 = (...rest) => run(command, [...args, ...rest], dir);

  writeFileSync(join(dir, 'probe.tdc'), CONFIG);
  const shown = await tdcv2('probe.tdc');
  expect('to the screen', shown, expected);
  await tdcv2('probe.tdc', '-o', 'out.txt');
  expect('into a file', readFileSync(join(dir, 'out.txt'), 'utf8'), shown);

  expect('format', await tdcv2('format', 'probe.tdc'), /^[^\r]*\$\{\{V\}\} é Ж 中[^\r]*$/);

  expect('init', await tdcv2('init', '--yes'), /data packs → /);
  const example = 'tdcv2-examples/01-starter.tdc';
  if (!existsSync(join(dir, example))) throw new Error(`init did not write ${example}`);
  const table = await tdcv2(example);
  expect('the first example', table, /^id,surname,/);

  await tdcv2('pack', 'add', 'ru');
  writeFileSync(join(dir, 'russian.tdc'), RUSSIAN);
  const russian = await tdcv2('russian.tdc');
  expect('the Russian pack', russian, /^[А-ЯЁ][а-яё-]+\n$/);
  return shown + table + russian;
}

/** A fresh virtualenv, and where it keeps its commands. */
export async function venv(dir) {
  await run(WINDOWS ? 'python' : 'python3', ['-m', 'venv', dir]);
  const bin = join(dir, WINDOWS ? 'Scripts' : 'bin');
  return { bin, python: join(bin, 'python') };
}
