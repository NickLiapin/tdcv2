#!/usr/bin/env node
/**
 * Install from SOURCE the way a stranger does, and run one config.
 *
 * `verify-artefacts.mjs` proves what the registries hand out. Nothing proved the other
 * door: clone, `pip install -e .`, run. That installed without a word and then died on
 * the first command (#81):
 *
 *   ModuleNotFoundError: No module named 'tdcv2.parser.generated'
 *
 * The parser is generated and ignored by git, so every developer has it on disk and a
 * fresh clone does not. Hence the same rule as `verify-wheel.mjs`: start from
 * `git archive HEAD`, tracked files only, and do nothing a README does not say.
 *
 *   node scripts/verify-source-install.mjs
 *   node scripts/verify-source-install.mjs --only python
 */

import { execFileSync, spawn } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { delimiter, dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = join(dirname(fileURLToPath(import.meta.url)), '..');
const WINDOWS = process.platform === 'win32';

/** The three names every implementation gives for this config and seed. */
const EXPECTED = 'Park Howe Frazier';
const CONFIG =
  '<tdc><env count="3" seed="s" local="en"><sequence name="V">' +
  '<gen type="template" value="person.lastName"/></sequence></env>' +
  '<block><line><data>${{V}}</data></line></block></tdc>';

/** What the refusal has to name: the missing tool, and the command that needs it. */
const REFUSAL = ['Node.js', 'node scripts/generate-parsers.mjs --only'];

const work = mkdtempSync(join(tmpdir(), 'tdc-source-'));
const config = join(work, 'probe.tdc');
writeFileSync(config, CONFIG);

/** Run to completion, whatever the outcome. */
function attempt(command, args, cwd, env = process.env) {
  return new Promise((resolve) => {
    const child = spawn(command, args, { cwd, env, stdio: ['ignore', 'pipe', 'pipe'] });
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

async function run(command, args, cwd) {
  const r = await attempt(command, args, cwd);
  if (!r.ok) {
    const tail = r.output.trim().split('\n').slice(-15).join('\n');
    throw new Error(`${[command, ...args].join(' ')}\n${tail}`);
  }
  return r.stdout;
}

/** A clone of its own for every scenario: an install leaves the parser behind it. */
function cloneInto(name) {
  const dir = join(work, name);
  mkdirSync(dir);
  const tar = join(work, `${name}.tar`);
  execFileSync('git', ['archive', '-o', tar, 'HEAD'], { cwd: ROOT });
  // Run inside the folder with a relative path: GNU tar reads `C:\…` as a remote host.
  execFileSync('tar', ['-xf', `../${name}.tar`], { cwd: dir });
  return dir;
}

function expectNames(printed) {
  const names = printed.trim().split(/\s+/).join(' ');
  if (names !== EXPECTED) {
    throw new Error(`printed ${JSON.stringify(names)}, expected ${JSON.stringify(EXPECTED)}`);
  }
}

function expectRefusal(result) {
  if (result.ok) {
    throw new Error('it succeeded without Node.js, so the parser is missing and nobody was told');
  }
  for (const phrase of REFUSAL) {
    if (!result.output.includes(phrase)) {
      const tail = result.output.trim().split('\n').slice(-15).join('\n');
      throw new Error(`the refusal does not say ${JSON.stringify(phrase)}:\n${tail}`);
    }
  }
}

async function venv(name) {
  const dir = join(work, `${name}-venv`);
  await run(WINDOWS ? 'python' : 'python3', ['-m', 'venv', dir], work);
  const bin = join(dir, WINDOWS ? 'Scripts' : 'bin');
  return { bin, python: join(bin, 'python') };
}

/** The environment with nothing but one folder on the PATH, so no Node.js anywhere. */
function onlyOnPath(dir) {
  const env = {};
  for (const [key, value] of Object.entries(process.env)) {
    if (key.toUpperCase() !== 'PATH') env[key] = value;
  }
  env.PATH = dir;
  return env;
}

/** The folder a command really lives in, past any link to it. */
function folderOf(command) {
  const file = WINDOWS ? `${command}.exe` : command;
  for (const dir of (process.env.PATH ?? '').split(delimiter)) {
    if (dir && existsSync(join(dir, file))) return dirname(realpathSync(join(dir, file)));
  }
  throw new Error(`${command} is not on the PATH`);
}

async function python(name, args) {
  const clone = cloneInto(name);
  const { bin, python: exe } = await venv(name);
  await run(exe, ['-m', 'pip', 'install', '--quiet', ...args], join(clone, 'python'));
  expectNames(await run(join(bin, 'tdcv2'), [config], work));
}

const SCENARIOS = [
  ['python', 'pip install -e .', () => python('py-editable', ['-e', '.'])],
  ['python', 'pip install .', () => python('py-plain', ['.'])],
  [
    'python',
    'pip install -e . without Node.js',
    async () => {
      const clone = cloneInto('py-no-node');
      const { bin, python: exe } = await venv('py-no-node');
      const args = ['-m', 'pip', 'install', '-e', '.'];
      expectRefusal(await attempt(exe, args, join(clone, 'python'), onlyOnPath(bin)));
    },
  ],
  [
    'csharp',
    'dotnet run',
    async () => {
      const cwd = join(cloneInto('cs-run'), 'csharp');
      const args = ['run', '--project', 'Tdcv2.Cli.Tool', '--', config];
      expectNames(await run('dotnet', args, cwd));
    },
  ],
  [
    'csharp',
    'dotnet build without Node.js',
    async () => {
      const cwd = join(cloneInto('cs-no-node'), 'csharp');
      const env = onlyOnPath(folderOf('dotnet'));
      expectRefusal(await attempt('dotnet', ['build', 'Tdcv2', '--nologo'], cwd, env));
    },
  ],
];

const onlyArg = process.argv.indexOf('--only');
const only = onlyArg >= 0 ? process.argv[onlyArg + 1] : null;

let failed = 0;
try {
  // Side by side: each has a clone and an environment of its own.
  await Promise.all(
    SCENARIOS.filter(([id]) => !only || only === id).map(async ([id, label, check]) => {
      try {
        await check();
        console.log(`  ok    ${id.padEnd(7)} ${label}`);
      } catch (e) {
        failed++;
        console.error(`  FAIL  ${id.padEnd(7)} ${label}\n${e.message.replace(/^/gm, '        ')}`);
      }
    }),
  );
} finally {
  rmSync(work, { recursive: true, force: true, maxRetries: 3 });
}
process.exit(failed > 0 ? 1 : 0);
