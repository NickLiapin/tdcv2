/**
 * Which worker's failure a split run reports — the one a single thread would have reached.
 *
 * A worker owns a contiguous range and renders it in order, so the first row that fails in the
 * whole file is the first failure of the EARLIEST range that has one. That is the whole rule, and
 * it is why a run with `<assert each="…">` may be split at all: the row it names is a statement
 * about the whole run, and "whichever worker reported first" made it a different number on every
 * run of the same config and seed (row 50001 on one, 150004 on the next, measured with four
 * workers). Ranking by range rather than by arrival gives back the row `--jobs 1` names.
 *
 * The ranking needs every earlier range to have finished — a range before the failing one may
 * still fail itself, earlier in the file. A range AFTER it can never change the answer, so its
 * worker is told to stop: a run whose third row breaks the claim should not keep eleven threads
 * busy rendering the rest of the file for nobody.
 *
 * The flag is one shared integer, the index of the earliest range known to have failed. A worker
 * lowers it the moment it fails, so the others see it without a message having to travel; a
 * worker checks it between rows and stops when an earlier range holds it. Nothing here touches a
 * thread, so a unit test reaches all of it.
 */

/** Thrown inside a worker that stopped because an earlier range already failed. */
export class SupersededByEarlierRange extends Error {
  constructor() {
    super('stopped: an earlier range already failed');
    this.name = 'SupersededByEarlierRange';
  }
}

/** The shared flag for `ranges` workers: no range has failed yet. */
export function newFailureFlag(ranges: number): Int32Array {
  const flag = new Int32Array(new SharedArrayBuffer(Int32Array.BYTES_PER_ELEMENT));
  Atomics.store(flag, 0, ranges);
  return flag;
}

/** Record that range `index` failed, unless an earlier one already has. */
export function claimFailure(flag: Int32Array, index: number): void {
  let current = Atomics.load(flag, 0);
  while (index < current) {
    const seen = Atomics.compareExchange(flag, 0, current, index);
    if (seen === current) return;
    current = seen;
  }
}

/** Whether a range before `index` has failed, so range `index` can no longer matter. */
export function supersededAt(flag: Int32Array, index: number): boolean {
  return Atomics.load(flag, 0) < index;
}

/**
 * The failure to report, from every worker's settled outcome in range order: the earliest range
 * that failed, or `undefined` when every range succeeded.
 *
 * A worker that stopped because it was superseded is rejected too, but always behind the range
 * that superseded it, so the earliest rejection is never one of those.
 */
export function earliestFailure<T>(
  outcomes: readonly PromiseSettledResult<T>[],
): { readonly index: number; readonly reason: unknown } | undefined {
  for (const [index, outcome] of outcomes.entries()) {
    if (outcome.status === 'rejected') return { index, reason: outcome.reason };
  }
  return undefined;
}
