/**
 * One build, before any worker starts.
 *
 * Three test files spawn the compiled CLI (`dist/cli/main.js`) and its worker,
 * so each of them used to run `npm run build` in its own `beforeAll`. Vitest
 * runs test FILES in parallel workers, so those builds overlapped: `tsc`
 * rewrites `dist/cli/main.js` in place, and a sibling that spawned `node
 * dist/cli/main.js` during that window died instantly with a module error.
 *
 * The symptom was a test that failed in 199 ms — a tenth of the time the real
 * work takes — and passed on its own every time it was re-run, which is the
 * signature of a race rather than a regression.
 *
 * `globalSetup` runs once per vitest invocation, in the main process, before
 * any worker exists. Nothing else may build.
 */

import { execFileSync } from 'node:child_process';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const pkgRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..');

const TEMP_VARIABLES = ['TMPDIR', 'TEMP', 'TMP'] as const;

/**
 * One temp folder for the whole run, removed at the end.
 *
 * Dozens of tests make a folder with `mkdtempSync(join(tmpdir(), …))` and leave it behind; by
 * December 2026 the system temp folder held 8,600 such entries, 1.1 GB. Pointing `os.tmpdir()` at a folder of our own catches every one of
 * them, including those of the CLI processes the tests spawn, which inherit the variable.
 * Workers are started after this runs, so they see it too.
 */
export function setup(): () => void {
  const saved = new Map(TEMP_VARIABLES.map((name) => [name, process.env[name]]));
  const runDir = mkdtempSync(join(tmpdir(), 'tdcv2-test-run-'));
  for (const name of TEMP_VARIABLES) process.env[name] = runDir;
  execFileSync('npm', ['run', 'build'], {
    cwd: pkgRoot,
    stdio: 'ignore',
    // npm is a batch file on Windows, and Node starts those through a shell only.
    shell: process.platform === 'win32',
  });
  return () => {
    for (const [name, value] of saved) {
      if (value === undefined) Reflect.deleteProperty(process.env, name);
      else process.env[name] = value;
    }
    rmSync(runDir, { recursive: true, force: true, maxRetries: 5, retryDelay: 50 });
  };
}
