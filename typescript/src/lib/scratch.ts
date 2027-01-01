/**
 * The files a run makes for itself, and their removal however the run ends.
 *
 * A hunt for repeated records over a large run keeps its piles on disk, and `-o` is written beside
 * its destination first. Both are gone when the run finishes or fails: the code that made them
 * removes them. A run stopped from outside, by Ctrl-C or a `kill`, runs no code of its own, and
 * left them behind: a listener does not help, because Node calls one between two turns of the event
 * loop, and a run on one thread is a single turn.
 *
 * So the command line (`cleanUpWhenStopped`) asks a small process to wait for the end of this one
 * and to remove what is still there. It is told of the end by its input closing, which happens
 * however the run is stopped, and it is dismissed when the run removes the files itself.
 *
 * That is asked before the file or the folder is made: starting a process takes milliseconds, and a
 * run stopped meanwhile left what it had just made.
 *
 * The folders go where the system keeps temporary files and never beside the config: a config may
 * sit in a folder that cannot be written to, and the rows must not depend on that.
 */

import { spawn, type ChildProcess } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { mkdirSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { getEnvironmentData, setEnvironmentData } from 'node:worker_threads';

const WHEN_STOPPED = 'tdcv2:clean-up-when-stopped';

/** The process waiting to remove each file or folder that is still there. */
const waiting = new Map<string, ChildProcess>();

/** From here on a stopped run leaves nothing behind. For the command line: a library starts no process. */
export function cleanUpWhenStopped(): void {
  // Seen by the workers this thread starts, as a module variable would not be.
  setEnvironmentData(WHEN_STOPPED, true);
}

/** `path`, about to be made, goes with the run if it is stopped before `release`. */
export function hold(path: string): void {
  if (getEnvironmentData(WHEN_STOPPED) !== true) return;
  const [command, args] =
    process.platform === 'win32'
      ? [
          process.execPath,
          [
            '-e',
            "process.stdin.on('end',()=>require('node:fs').rmSync(process.env.TDCV2_HELD,{recursive:true,force:true,maxRetries:20,retryDelay:50})).resume()",
          ],
        ]
      : ['/bin/sh', ['-c', 'read -r _; rm -rf -- "$TDCV2_HELD"', 'tdcv2-clean-up']];
  // Detached: Ctrl-C goes to every process of the terminal's group, and this one has to outlive it.
  const child = spawn(command, args, {
    detached: true,
    windowsHide: true,
    stdio: ['pipe', 'ignore', 'ignore'],
    // The path goes beside the command and not in it, so that no name can be read as part of one.
    env: { ...process.env, TDCV2_HELD: path },
  });
  // A system that cannot start it leaves the files of a stopped run, and the run itself goes on.
  child.on('error', () => undefined);
  child.stdin.on('error', () => undefined);
  child.unref();
  (child.stdin as unknown as { unref(): void }).unref();
  waiting.set(path, child);
}

/** `path` is gone, or is the run's output now, or was never made: nothing is to be removed. */
export function release(path: string): void {
  waiting.get(path)?.kill('SIGKILL');
  waiting.delete(path);
}

/** A folder of the run's own among the system's temporary files. */
export function makeScratchDir(prefix: string): string {
  const root = tmpdir();
  const dir = join(root, prefix + randomUUID());
  hold(dir);
  try {
    // The folder it is made in is everybody's, and the values are the owner's.
    mkdirSync(dir, { mode: 0o700 });
  } catch {
    release(dir);
    const setting = process.platform === 'win32' ? 'TEMP' : 'TMPDIR';
    throw new Error(
      `cannot write temporary files to "${root}" — set ${setting} to a folder that can be written to`,
    );
  }
  return dir;
}

export function removeScratchDir(dir: string): void {
  // retries: a worker has exited, but the OS may briefly hold a handle.
  rmSync(dir, { recursive: true, force: true, maxRetries: 5, retryDelay: 50 });
  release(dir);
}
