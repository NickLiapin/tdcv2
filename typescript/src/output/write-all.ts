/**
 * A `writeSync` that actually writes everything.
 *
 * `fs.writeSync` is NOT all-or-nothing. libuv opens a pipe non-blocking, so a
 * write to one stops at whatever fits in the kernel's pipe buffer and returns
 * that count — or throws `EAGAIN` when the buffer is already full. Discarding
 * the return value drops the tail of every batch that did not fit, which is
 * how `tdcv2 big.tdc | gzip > out.gz` produced 360,448 of 1,000,000 rows and
 * still exited 0. Silently handing back a truncated data file is the worst
 * failure a data generator can have, so every write to a descriptor the
 * caller supplied goes through here.
 *
 * The destination is not always knowable at the call site: `-o /dev/stdout`, a
 * FIFO, a process substitution. A regular file takes part of a write too, when
 * the disk fills up, and only the next call says so. So every write in `src/`
 * goes through here, and eslint refuses a bare `writeSync` anywhere else.
 */

import { writeSync } from 'node:fs';

/** How long the writer sleeps before retrying a destination that had no room. */
const FULL_PIPE_WAIT_MS = 1;

/** A lock nobody ever notifies, so `Atomics.wait` on it is purely a sleep. */
const SLEEP_LOCK = new Int32Array(new SharedArrayBuffer(4));

/**
 * Write every byte of `buf` to `fd`, however many calls that takes: at `position` in the file, or
 * where the last write ended.
 *
 * Sleeping between attempts rather than spinning: a slow reader (gzip, psql,
 * split) can keep a pipe full for a long time, and a busy retry would burn a
 * core for the duration. `Atomics.wait` is the only synchronous sleep Node
 * offers, and staying synchronous is the whole point of this path — an async
 * `process.stdout.write` races `process.exit` and buffers without bound,
 * which would break the streaming engine's flat memory.
 */
export function writeAllSync(fd: number, buf: Uint8Array, position: number | null = null): void {
  const bytes = Buffer.isBuffer(buf) ? buf : Buffer.from(buf);
  let written = 0;
  while (written < bytes.length) {
    try {
      const at = position === null ? null : position + written;
      written += writeSync(fd, bytes, written, bytes.length - written, at);
    } catch (err) {
      const code = (err as NodeJS.ErrnoException).code;
      // EAGAIN: the pipe is full, wait for the reader. EINTR: a signal
      // interrupted the call before any byte moved. Both mean "try again".
      if (code !== 'EAGAIN' && code !== 'EINTR') throw err;
      Atomics.wait(SLEEP_LOCK, 0, 0, FULL_PIPE_WAIT_MS);
    }
  }
}

/** The same guarantee for a string, encoded once as UTF-8. */
export function writeAllStringSync(fd: number, text: string): void {
  writeAllSync(fd, Buffer.from(text, 'utf8'));
}
