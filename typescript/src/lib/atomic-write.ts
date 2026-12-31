/**
 * Writing a run's output so a failed run leaves the destination as it found it.
 *
 * The output is written to `<path>.partial` beside the destination and renamed
 * over it only once the run has finished; a run that fails, or is stopped,
 * removes the partial file and never touches the destination. Two runs that
 * write one destination at once have a partial file each — the second takes
 * `<path>.2.partial` — so neither can put its rows into the other's. The rename is within one directory,
 * so within one filesystem, and therefore atomic: a reader sees the old file or
 * the new one, never half of either.
 *
 * Measured before this module, on all five implementations: a run that failed
 * with `-o out.csv` truncated an existing `out.csv` to nothing — the output of
 * the previous, successful run gone — and one of the five deleted it outright.
 * Parquet was already written this way ("TDC never writes a corrupt file"); text
 * now is too.
 *
 * A symbolic link is resolved first and its TARGET written, so the link stays a
 * link. A destination that exists and is not a regular file (`-o /dev/stdout`, a
 * named pipe) cannot be replaced by a rename, so it is written directly — and so
 * is one whose directory refuses a file beside it (`/dev/stdout` redirected to a
 * file resolves to `/dev/fd/1`, a regular file in a directory nothing can be
 * created in). Both are written exactly as they were before this module.
 */

import {
  closeSync,
  existsSync,
  fchmodSync,
  openSync,
  realpathSync,
  renameSync,
  rmSync,
  statSync,
} from 'node:fs';

import { hold, release } from './scratch.js';

/** The partial file beside a destination: the `n`th, when earlier ones belong to other runs. */
export function partialPath(path: string, n = 1): string {
  return n === 1 ? `${path}.partial` : `${path}.${String(n)}.partial`;
}

/**
 * Where the bytes really go: the file behind a link, and whether it can be
 * replaced by a rename.
 *
 * What a link leads to is asked before its name is: on Linux `/dev/stdout` leads
 * to a pipe, and the name behind it, `/proc/self/fd/pipe:[22826]`, is no file.
 */
function destinationOf(path: string): { readonly target: string; readonly replaceable: boolean } {
  if (!existsSync(path)) return { target: path, replaceable: true };
  if (!statSync(path).isFile()) return { target: path, replaceable: false };
  return { target: realpathSync(path), replaceable: true };
}

interface Partial {
  readonly path: string;
  readonly fd: number;
}

/** A partial file of this run's own, or `undefined` when none can be made beside `target`. */
function openPartial(target: string): Partial | undefined {
  for (let n = 1; ; n++) {
    const path = partialPath(target, n);
    // Another run's: not to be removed with this one.
    if (existsSync(path)) continue;
    hold(path);
    let fd: number;
    try {
      // Made here or not at all: the other run may have made its own since.
      fd = openSync(path, 'wx');
    } catch (err) {
      release(path);
      if ((err as NodeJS.ErrnoException).code === 'EEXIST') continue;
      return undefined;
    }
    keepPermissions(target, fd);
    return { path, fd };
  }
}

/** The run failed: its partial file goes. */
function discard({ path, fd }: Partial): void {
  try {
    closeSync(fd);
  } catch {
    // Closing it was what failed.
  }
  rmSync(path, { force: true });
  release(path);
}

/** The finished output takes the destination's place. */
function commit({ path }: Partial, target: string): void {
  // First, or the name would be free for another run while this one still meant to remove it.
  release(path);
  try {
    renameSync(path, target);
  } catch (err) {
    rmSync(path, { force: true });
    throw err;
  }
}

/** A file written again stays as closed, or as open, as it was. Windows keeps none here. */
function keepPermissions(target: string, fd: number): void {
  if (process.platform === 'win32' || !existsSync(target)) return;
  try {
    fchmodSync(fd, statSync(target).mode & 0o777);
  } catch {
    // A filesystem without permissions has none to keep.
  }
}

/** `produce` writes to the descriptor it is given; the destination changes only if it returns. */
export function writeAtomicallySync(path: string, produce: (fd: number) => void): void {
  const { target, replaceable } = destinationOf(path);
  const partial = replaceable ? openPartial(target) : undefined;
  if (partial === undefined) {
    // In place, by the name it was given — exactly as before this module.
    const fd = openSync(path, 'w');
    try {
      produce(fd);
    } finally {
      closeSync(fd);
    }
    return;
  }
  try {
    produce(partial.fd);
    closeSync(partial.fd);
  } catch (err) {
    discard(partial);
    throw err;
  }
  commit(partial, target);
}

/** The same, for a producer that awaits. */
export async function writeAtomically(
  path: string,
  produce: (fd: number) => Promise<void>,
): Promise<void> {
  const { target, replaceable } = destinationOf(path);
  const partial = replaceable ? openPartial(target) : undefined;
  if (partial === undefined) {
    // In place, by the name it was given — exactly as before this module.
    const fd = openSync(path, 'w');
    try {
      await produce(fd);
    } finally {
      closeSync(fd);
    }
    return;
  }
  try {
    await produce(partial.fd);
    closeSync(partial.fd);
  } catch (err) {
    discard(partial);
    throw err;
  }
  commit(partial, target);
}
