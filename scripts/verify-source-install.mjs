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
 * fresh clone does not. Hence the one rule here: start from a clone, and run the commands
 * the READMEs and the installation page give, nothing else. A step this file needs and
 * they do not mention is a bug in them.
 *
 * What is cloned is the last commit: a change has to be committed to be checked.
 *
 *   node scripts/verify-source-install.mjs
 *   node scripts/verify-source-install.mjs --only python,csharp
 */

import { execFileSync } from 'node:child_process';
import { existsSync, mkdtempSync, readdirSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { delimiter, dirname, join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

import { attempt, CONFIG, EXPECTED, firstSteps, run, venv, WINDOWS } from './install-probe.mjs';

const ROOT = join(dirname(fileURLToPath(import.meta.url)), '..');

/** What the refusal has to name: the missing tool, and the command that needs it. */
const REFUSAL = ['Node.js', 'node scripts/generate-parsers.mjs --only'];

// The real path: on macOS the temporary folder is behind a link, and `dotnet` handed one path
// while it finds the other loses the packages it restored.
const work = realpathSync(mkdtempSync(join(tmpdir(), 'tdc-source-')));
const config = join(work, 'probe.tdc');
writeFileSync(config, CONFIG);

/** A clone of its own for every scenario: an install leaves the parser behind it. */
function cloneInto(name) {
  const dir = join(work, name);
  // The URL form, because a plain path makes git ignore `--depth`.
  const from = pathToFileURL(ROOT).href;
  execFileSync('git', ['clone', '--quiet', '--depth', '1', from, dir], { stdio: 'pipe' });
  return dir;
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

/** The environment with one folder on the PATH beside the system shell, and no Node.js. */
function onlyOnPath(dir) {
  const env = {};
  for (const [key, value] of Object.entries(process.env)) {
    if (key.toUpperCase() !== 'PATH') env[key] = value;
  }
  const system = WINDOWS ? join(process.env.SystemRoot ?? 'C:\\Windows', 'System32') : '/bin';
  env.PATH = [dir, system].join(delimiter);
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
  const { bin, python: exe } = await venv(join(work, `${name}-venv`));
  // An npm cache of its own as well: the install downloads the parser generator through it, and
  // two of them run at once.
  const env = { ...process.env, npm_config_cache: join(work, `${name}-npm`) };
  await run(exe, ['-m', 'pip', 'install', '--quiet', ...args], join(clone, 'python'), env);
  await firstSteps(join(bin, 'tdcv2'), [], join(work, `${name}-steps`));
}

const SCENARIOS = [
  [
    'typescript',
    'npm ci, build, run',
    async () => {
      const cwd = cloneInto('ts');
      await run('npm', ['ci'], cwd);
      await run('npm', ['--workspace', 'typescript', 'run', 'build'], cwd);
      const cli = join(cwd, 'typescript', 'dist', 'cli', 'main.js');
      await run('node', [cli, 'data/examples/01-starter.tdc'], cwd);
      await firstSteps('node', [cli], join(work, 'ts-steps'));
      if (!WINDOWS) {
        const shown = await run('./run', [config], cwd);
        if (!shown.endsWith(EXPECTED)) throw new Error(`./run printed ${JSON.stringify(shown)}`);
      }
    },
  ],
  [
    'vscode',
    'npm install, build, package',
    async () => {
      const cwd = join(cloneInto('vscode'), 'editor', 'vscode');
      await run('npm', ['install'], cwd);
      await run('npm', ['run', 'build'], cwd);
      await run('npm', ['run', 'package'], cwd);
      if (!readdirSync(cwd).some((f) => f.endsWith('.vsix'))) throw new Error('no .vsix was made');
    },
  ],
  [
    'java',
    'gradlew cliJar, java -jar',
    async () => {
      const cwd = join(cloneInto('java'), 'java');
      await run(WINDOWS ? '.\\gradlew' : './gradlew', ['cliJar', '--console=plain'], cwd);
      const libs = join(cwd, 'build', 'libs');
      const jar = readdirSync(libs).find((f) => f.endsWith('-cli.jar'));
      await firstSteps('java', ['-jar', join(libs, jar)], join(work, 'java-steps'));
    },
  ],
  [
    'rust',
    'cargo build --release',
    async () => {
      const cwd = join(cloneInto('rust'), 'rust');
      await run('cargo', ['build', '--release'], cwd);
      await firstSteps(join(cwd, 'target', 'release', 'tdcv2'), [], join(work, 'rust-steps'));
    },
  ],
  ['python', 'pip install -e .', () => python('py-editable', ['-e', '.'])],
  ['python', 'pip install .', () => python('py-plain', ['.'])],
  [
    'python',
    'pip install -e . without Node.js',
    async () => {
      const clone = cloneInto('py-no-node');
      const { bin, python: exe } = await venv(join(work, 'py-no-node-venv'));
      const args = ['-m', 'pip', 'install', '-e', '.'];
      expectRefusal(await attempt(exe, args, { cwd: join(clone, 'python'), env: onlyOnPath(bin) }));
    },
  ],
  [
    'csharp',
    'dotnet run',
    async () => {
      const cwd = join(cloneInto('cs-run'), 'csharp');
      const args = ['run', '--project', join(cwd, 'Tdcv2.Cli.Tool'), '--'];
      // Not built beforehand: a compiler warning would land above the data, where the first
      // user of a checkout gets it too.
      await firstSteps('dotnet', args, join(work, 'cs-steps'));
    },
  ],
  [
    'csharp',
    'dotnet build without Node.js',
    async () => {
      const cwd = join(cloneInto('cs-no-node'), 'csharp');
      const env = onlyOnPath(folderOf('dotnet'));
      expectRefusal(await attempt('dotnet', ['build', 'Tdcv2', '--nologo'], { cwd, env }));
    },
  ],
];

const onlyArg = process.argv.indexOf('--only');
const only = onlyArg >= 0 ? process.argv[onlyArg + 1].split(',') : null;

let failed = 0;
try {
  // Side by side: each has a clone and an environment of its own.
  await Promise.all(
    SCENARIOS.filter(([id]) => !only || only.includes(id)).map(async ([id, label, check]) => {
      try {
        await check();
        console.log(`  ok    ${id.padEnd(10)} ${label}`);
      } catch (e) {
        failed++;
        console.error(`  FAIL  ${id.padEnd(10)} ${label}\n${e.message.replace(/^/gm, '        ')}`);
      }
    }),
  );
} finally {
  rmSync(work, { recursive: true, force: true, maxRetries: 3 });
}
process.exit(failed > 0 ? 1 : 0);
