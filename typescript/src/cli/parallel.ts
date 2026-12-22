/**
 * Parallel generation coordinator (`--jobs N`).
 *
 * Cuts `[0, count)` into small blocks and deals them in turn to N worker
 * threads; each worker renders its blocks and hands them over, and this thread
 * writes them to the destination IN ORDER as they arrive. Because Engine 2's
 * value(i) is seekable, the workers need no coordination and the output is
 * byte-identical to a single-threaded `--jobs 1` run. A pure speed knob — it
 * never changes the output.
 *
 * Nothing goes to disk. The first block is written while the others are still
 * being made, and a worker never runs more than a few blocks ahead of the
 * writer, so a run of any size holds a few megabytes and the output can go
 * straight into a pipe. It used to be N contiguous ranges, each rendered to a
 * temp file and copied out at the end: the whole output on disk, nothing on
 * stdout until the last worker finished, and the files left behind when the
 * run was killed.
 *
 * Only sound when: the streaming engine is active AND there are no inline
 * render-time generators (those draw from the sequential render prng — see
 * `hasInlineRenderGenerators`). The caller checks `parallelBlockReason` first
 * and falls back to single-threaded generation when it returns a reason.
 */

import { mkdtempSync, rmSync } from 'node:fs';
import { writeAllSync } from '../output/write-all.js';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { Worker } from 'node:worker_threads';

import {
  hasUniqueness,
  checkUniqFeasible,
  envUniqGroupsOf,
  renderStream,
} from '../processor/render.js';
import { listPacks, scanPacks } from '../data-pack/load.js';
import { rootsOf } from '../lib/pack-roots.js';
import type { UniqArrangement, UniqPlan } from '../sequence/build.js';
import { parseStrict } from '../parser/index.js';

import type { BlockMessage, RenderWorkerInput } from './render-worker.js';
import type { ScanWorkerInput } from './scan-worker.js';
import type { PileWorkerInput } from './pile-worker.js';
// Dividing the work is a DECISION and lives where a unit test can reach it; this file only
// carries it out, which is why it is excluded from coverage. See `parallel-plan.ts`.
import { partitionRows, planBlocks, total } from './parallel-plan.js';
import { newFailureFlag } from './first-failure.js';

export {
  AUTO_JOBS_MIN_ROWS,
  parallelBlockReason,
  partitionRows,
  resolveJobCount,
} from './parallel-plan.js';
import { bucketCountFor } from '../sequence/fingerprint.js';
import { ExactUniqRepairNeeded } from '../sequence/exact-uniq.js';

const WORKER_PATH = fileURLToPath(new URL('./render-worker.js', import.meta.url));
const SCAN_WORKER_PATH = fileURLToPath(new URL('./scan-worker.js', import.meta.url));
const PILE_WORKER_PATH = fileURLToPath(new URL('./pile-worker.js', import.meta.url));
/**
 * How many blocks per worker may be finished and waiting for their turn. Enough
 * that a worker whose block came out slow does not stall the others; few enough
 * that what waits stays small.
 */
const BLOCKS_AHEAD_PER_JOB = 4;

export interface ParallelParams {
  readonly source: string;
  readonly seed: string;
  readonly count: number;
  /**
   * An OVERRIDE the caller actually asked for, never a default. `undefined`
   * means "whatever the config says", and it has to survive as `undefined` all
   * the way into the worker — filling it in with 'en' here is what made a
   * `local="ru"` config produce English data above the auto-parallel threshold.
   */
  readonly locale: string | undefined;
  /** The project config's locale: a fallback for a config that names none. */
  readonly defaultLocale?: string | undefined;
  readonly now: number;
  readonly dataPaths?: readonly string[] | undefined;
  readonly baseDir?: string | undefined;
  /**
   * The engine the caller FORCED (`--engine N`, `--stream`), or undefined for
   * "whatever the config allows". It has to reach every render this run makes
   * — the plan, the scan, the workers — because naming an engine is a promise
   * about refusals: a uniq too tight for engine 3's bounded repair must refuse
   * under `--engine 3`, exactly as it does single-threaded. Rendering with
   * `mode: "disk"` here instead is what turned that refusal into a silent
   * in-memory fallback per worker — and, at 8,000,000 medical rows, into an
   * out-of-memory crash reported against an engine that never ran.
   */
  readonly engine?: 1 | 2 | 3 | undefined;
  readonly jobs: number;
  /**
   * Rows every seam between workers must fall on — the http batch size, so
   * no batch is fetched by two workers. 1 (or absent) when nothing calls a service.
   */
  readonly align?: number | undefined;
  /** Destination file descriptor (1 for stdout, or an opened output file). */
  readonly destFd: number;
  /**
   * Called as the run advances, with the WHOLE file's numbers.
   *
   * Every worker reports the rows it has finished; this adds them up, so a
   * watcher sees one run rather than N. Without it a parallel run was silent
   * until the moment it ended — and above a hundred thousand rows the CLI
   * chooses parallel by itself, which made silence the ordinary case.
   */
  /** A sentence for the person running the config; see `SequenceBuildOptions.onNote`. */
  readonly onNote?: ((message: string) => void) | undefined;
  readonly onProgress?:
    | ((progress: {
        phase: 'uniq-scan' | 'uniq-sort' | 'uniq-repair' | 'render';
        done: number;
        total: number;
      }) => void)
    | undefined;
}

/** Render in parallel to `destFd`. Resolves when the full output has been written. */
/**
 * Work out the uniq arrangement once, here, so no worker has to.
 *
 * Deciding which rows a uniq group moves where is a pass over every row to find
 * the collisions and a second to learn which tuples are taken — the expensive
 * half of a uniq run, and the same answer every time for a given config and
 * seed. Eleven workers each repeating it would make splitting the file slower
 * than not splitting it.
 *
 * The render is asked for an EMPTY range: the registry is built, which is where
 * the arrangement is decided, and not one row is produced. Returns undefined
 * for a config with no uniq group, which is most of them.
 */
function planUniq(
  params: ParallelParams,
  fingerprints: Readonly<Record<string, readonly string[]>>,
  excess: Readonly<Record<string, readonly number[]>>,
): UniqPlan | undefined | 'in-memory' {
  const document = parseStrict(params.source);
  if (!hasUniqueness(document)) return undefined;

  const plan: Record<string, UniqArrangement> = {};
  const render = (): Generator<string, void, void> =>
    renderStream(document, {
      seed: params.seed,
      count: params.count,
      ...(params.locale !== undefined ? { locale: params.locale } : {}),
      ...(params.defaultLocale !== undefined ? { defaultLocale: params.defaultLocale } : {}),
      packs: scanPacks(rootsOf(params.dataPaths)).registry,
      now: params.now,
      // The caller's forced engine, when there is one — this render is where a
      // named engine's refusal has to fire, before any worker is spawned.
      ...(params.engine !== undefined ? { engine: params.engine } : { mode: 'disk' as const }),
      dataPaths: params.dataPaths,
      baseDir: params.baseDir,
      source: params.source,
      range: { start: 0, end: 0 },
      ...(Object.keys(fingerprints).length > 0 ? { uniqFingerprintFiles: fingerprints } : {}),
      ...(Object.keys(excess).length > 0 ? { uniqExcess: excess } : {}),
      // On an auto run the too-tight refusal comes back TYPED instead of being
      // swallowed by the in-memory fallback — which, taken here and then again
      // in every worker, builds the whole table once per thread. A forced
      // engine keeps its own refusal wording and throws below.
      ...(params.engine === undefined ? { refuseUniqFallback: true as const } : {}),
      onUniqPlan: (group, arrangement) => {
        plan[group] = arrangement;
      },
    });
  try {
    for (const _chunk of render()) {
      // Nothing is asked for; the registry is what this call is here to build.
    }
  } catch (err) {
    // The bounded repair cannot arrange this run and nothing named an engine:
    // the answer is the in-memory engine, ONCE, single-threaded — the same
    // table a `--jobs 1` run of this config builds.
    if (err instanceof ExactUniqRepairNeeded) return 'in-memory';
    throw err;
  }
  return plan;
}

/**
 * The whole run, on this thread, through the same door `--jobs 1` uses.
 *
 * Reached when the uniq analysis found the run too tight for the bounded
 * repair: the in-memory engine has to build the table, and it must build it
 * ONCE. Handing the ranges to workers here would build it once per worker —
 * measured, a 2,000,000-row run held twelve whole tables at 7 GB where one
 * costs two.
 */
function renderWholeRunHere(params: ParallelParams): void {
  const document = parseStrict(params.source);
  let done = 0;
  const reportEvery = Math.max(1, Math.floor(params.count / 200));
  for (const chunk of renderStream(document, {
    seed: params.seed,
    count: params.count,
    ...(params.locale !== undefined ? { locale: params.locale } : {}),
    ...(params.defaultLocale !== undefined ? { defaultLocale: params.defaultLocale } : {}),
    packs: scanPacks(rootsOf(params.dataPaths)).registry,
    now: params.now,
    mode: 'disk',
    dataPaths: params.dataPaths,
    baseDir: params.baseDir,
    source: params.source,
    // The planning render above learned the run is too tight and kept quiet; this
    // render takes the fallback, so this is where the run says so — once.
    ...(params.onNote !== undefined ? { onNote: params.onNote } : {}),
    onProgress: (progress) => {
      if (progress.phase !== 'render') return;
      done = progress.done;
      if (done % reportEvery < 1) {
        params.onProgress?.({ phase: 'render', done, total: params.count });
      }
    },
  })) {
    writeAllSync(params.destFd, Buffer.from(chunk, 'utf8'));
  }
  params.onProgress?.({ phase: 'render', done: params.count, total: params.count });
}

export async function runParallel(params: ParallelParams): Promise<void> {
  // No priming report here any more. Making the file exist early was right —
  // a watcher that finds no file cannot tell "not started yet" from "died" —
  // but naming that moment `render` announced a phase two stages away. The
  // status writer now opens the file itself on `starting`, for every path.
  //
  // The scan below is the only thing that still needs the disk, and only for a
  // config with an env-level <uniq>: its fingerprint piles. Nothing else asks
  // for a directory, so a run without one leaves nothing in the temp folder,
  // not even an empty directory.
  const needsScratch = envUniqGroupsOf(parseStrict(params.source)).length > 0;
  const dir = needsScratch ? mkdtempSync(join(tmpdir(), 'tdc-parallel-')) : undefined;
  const scanDir = dir === undefined ? '' : join(dir, 'scan');
  const removeScratch = (): void => {
    // retries: workers have exited, but the OS may briefly hold a handle.
    if (dir !== undefined)
      rmSync(dir, { recursive: true, force: true, maxRetries: 5, retryDelay: 50 });
  };
  // Ctrl-C or a kill used to leave the piles behind. The handler removes them
  // and then lets the signal do what it would have done.
  const onSignal = (signal: NodeJS.Signals): void => {
    removeScratch();
    process.removeListener('SIGINT', onSignal);
    process.removeListener('SIGTERM', onSignal);
    process.kill(process.pid, signal);
  };
  if (dir !== undefined) {
    process.once('SIGINT', onSignal);
    process.once('SIGTERM', onSignal);
  }

  try {
    /*
     * Phase one: the scan, split into contiguous ranges.
     *
     * Computing every row's tuple and sorting them is the largest single stage
     * of a uniq run — 23 minutes of 61 at 97,000,000 rows — and it was the last
     * part still running on one core. Each worker produces exactly the records
     * the whole-file scan would produce for its range; the arrangement is then
     * worked out once, here, from everyone's files merged.
     */
    const ranges = partitionRows(params.count, params.jobs, params.align);
    const piles = await scanInParallel(params, ranges, scanDir);
    // Phase two of the hunt: each pile is sorted and scanned by its own
    // thread, and matching fingerprints come back as CANDIDATE row groups.
    // Verification recomputes the true tuples for those few rows, so a hash
    // collision costs a lookup and never a false duplicate.
    const found = await excessFromPiles(params, piles, scanDir);

    // The repair, under its own name.
    //
    // The stretch between the last pile and the first worker report IS the
    // repair: real work, and long. It used to be marked `render 0 of count`
    // for want of anything better, which said the rows had started when they
    // had not. `uniq-repair` is the phase this actually is.
    //
    // No counters: the arrangement is worked out in one call rather than in
    // steps that could be counted, and a total invented here would be a bar
    // that stalls rather than one that fills.
    // And only where there is a group to repair: a watcher was told of one on
    // every parallel run, with or without a `<uniq>`.
    if (needsScratch) params.onProgress?.({ phase: 'uniq-repair', done: 0, total: 0 });
    const planned = planUniq(params, found.fingerprints, found.excess);
    params.onProgress?.({ phase: 'render', done: 0, total: params.count });
    if (planned === 'in-memory') {
      renderWholeRunHere(params);
      return;
    }
    await renderBlocks(params, planned);
  } finally {
    if (dir !== undefined) {
      process.removeListener('SIGINT', onSignal);
      process.removeListener('SIGTERM', onSignal);
    }
    removeScratch();
  }
}

/**
 * Phase three: the rows, in blocks, written in order as they come.
 *
 * A failing row ends the run at its block. Blocks before it still arrive and
 * are written first, then the rows of the failing block before the failing row
 * — exactly what a single thread has printed when it stops — and the error.
 * Blocks after it are never written: their workers see the failure and stop.
 * Settled by block, not by arrival, so the row the run names is the one
 * `--jobs 1` names. See `first-failure.ts`.
 */
function renderBlocks(params: ParallelParams, uniqPlan: UniqPlan | undefined): Promise<void> {
  const plan = planBlocks(params.count, params.jobs, params.align);
  const jobs = Math.max(1, Math.min(params.jobs, plan.blocks));
  const written = new Int32Array(new SharedArrayBuffer(Int32Array.BYTES_PER_ELEMENT));
  const failures = newFailureFlag(plan.blocks);
  const pending = new Map<number, BlockMessage>();
  const rendered = new Array<number>(jobs).fill(0);
  let next = 0;

  return new Promise<void>((resolve, reject) => {
    const workers: Worker[] = [];
    let running = jobs;
    let settled = false;
    const finish = (err?: unknown): void => {
      if (settled) return;
      settled = true;
      for (const worker of workers) void worker.terminate();
      if (err === undefined) resolve();
      else
        reject(
          err instanceof Error ? err : new Error(typeof err === 'string' ? err : 'run failed'),
        );
    };
    // Write every block that is next in line, and wake the workers waiting for room.
    const flush = (): void => {
      for (let block = pending.get(next); block !== undefined; block = pending.get(next)) {
        pending.delete(next);
        // `destFd` is 1 when there is no `-o`, so this is a pipe as often as
        // not — it must write the whole block, not whatever the pipe had room
        // for. See output/write-all.ts.
        if (block.text.length > 0) writeAllSync(params.destFd, Buffer.from(block.text, 'utf8'));
        if (block.error !== undefined) {
          finish(new Error(block.error));
          return;
        }
        next += 1;
        Atomics.store(written, 0, next);
        Atomics.notify(written, 0);
      }
    };

    for (let k = 0; k < jobs; k++) {
      const input: RenderWorkerInput = {
        source: params.source,
        seed: params.seed,
        count: params.count,
        locale: params.locale,
        defaultLocale: params.defaultLocale,
        now: params.now,
        dataPaths: params.dataPaths,
        packs: listPacks(rootsOf(params.dataPaths)),
        baseDir: params.baseDir,
        engine: params.engine,
        blockSize: plan.size,
        blocks: plan.blocks,
        stride: jobs,
        offset: k,
        written,
        window: jobs * BLOCKS_AHEAD_PER_JOB,
        failures,
        ...(uniqPlan !== undefined ? { uniqPlan } : {}),
      };
      const worker = new Worker(WORKER_PATH, { workerData: input });
      workers.push(worker);
      worker.on('message', (msg: BlockMessage | { ok: boolean; error?: string }) => {
        if (settled) return;
        try {
          if ('block' in msg) {
            rendered[k] = msg.rows;
            params.onProgress?.({ phase: 'render', done: total(rendered), total: params.count });
            pending.set(msg.block, msg);
            flush();
          } else if (!msg.ok) {
            finish(new Error(msg.error ?? 'worker failed'));
          }
        } catch (err) {
          // The destination refused a write — a reader that closed the pipe,
          // a full disk. The run is over; the workers have nobody to write for.
          finish(err);
        }
      });
      worker.on('error', (err: Error) => {
        finish(err);
      });
      worker.on('exit', (code) => {
        running -= 1;
        if (settled) return;
        if (code !== 0) finish(new Error(`worker stopped with exit code ${String(code)}`));
        else if (running === 0) {
          finish(
            next === plan.blocks
              ? undefined
              : new Error(
                  `workers finished with block ${String(next)} of ${String(plan.blocks)} unwritten`,
                ),
          );
        }
      });
    }
  }).then(() => {
    params.onProgress?.({ phase: 'render', done: params.count, total: params.count });
  });
}

/**
 * Hash every range's tuples into fingerprint piles, in parallel.
 *
 * Returns, per uniq group, one entry per pile holding the files every thread
 * wrote into it. Empty for a config with no env-level `<uniq>` — then the
 * analysis has nothing to do and this costs one parse. Empty too below a
 * million rows, where the coordinator's own render analyses the run faster
 * than piles pay for themselves.
 */
async function scanInParallel(
  params: ParallelParams,
  ranges: readonly (readonly [number, number])[],
  scanDir: string,
): Promise<Record<string, readonly (readonly string[])[]>> {
  const document = parseStrict(params.source);
  const groups = envUniqGroupsOf(document);
  if (groups.length === 0) return {};

  /*
   * Is the config even possible, before threads are told to scan it?
   *
   * The check is cheap — it counts what each column can produce, no rows
   * generated — and a group asking for more distinct rows than its values
   * allow is refused by it. Left until after the scan, an impossible config
   * spent every core computing tuples for an answer that could never exist.
   */
  checkUniqFeasible(document, params.count);

  const buckets = bucketCountFor(params.count, params.jobs);
  if (buckets < 2) return {};

  const piles: Record<string, readonly (readonly string[])[]> = {};
  for (const members of groups) {
    // One slot per worker, so a later report from a worker REPLACES its earlier
    // one instead of being added to it. Adding deltas would need the workers to
    // send deltas, and a dropped message would then be lost for good.
    const scanned = new Array<number>(ranges.length).fill(0);
    const perRange = await Promise.all(
      ranges.map(([start, end], k) =>
        runScanWorker(
          {
            source: params.source,
            seed: params.seed,
            count: params.count,
            locale: params.locale,
            defaultLocale: params.defaultLocale,
            now: params.now,
            dataPaths: params.dataPaths,
            packs: listPacks(rootsOf(params.dataPaths)),
            baseDir: params.baseDir,
            engine: params.engine,
            members,
            start,
            end,
            dir: scanDir,
            prefix: `g${String(groups.indexOf(members))}-r${String(k)}`,
            buckets,
          },
          (rows) => {
            scanned[k] = rows;
            params.onProgress?.({
              phase: 'uniq-scan',
              done: total(scanned),
              total: params.count,
            });
          },
        ).then((r) => r.paths ?? []),
      ),
    );
    /*
     * Each thread wrote one file per pile, so a pile's records are spread
     * across as many files as there were threads. Regroup them: pile b is
     * every thread's b-th file. Nothing is read or copied — only the paths
     * are rearranged. The engine names a group by its members joined with
     * ' × '; the key has to match or the files would be computed and then
     * quietly ignored.
     */
    piles[members.join(' × ')] = Array.from({ length: buckets }, (_, b) =>
      perRange.map((paths) => paths[b]).filter((path): path is string => path !== undefined),
    );
  }
  return piles;
}

/**
 * Sort and scan every pile in parallel, verify the candidates, and return the
 * verified excess plus the sorted pile files per group.
 *
 * The sorted files are not a by-product: the repair binary-searches them to
 * answer "is this tuple taken?", so they ARE the ledger and must reach the
 * plan render via `uniqFingerprintFiles`.
 */
async function excessFromPiles(
  params: ParallelParams,
  piles: Record<string, readonly (readonly string[])[]>,
  tmpDir: string,
): Promise<{
  readonly fingerprints: Record<string, readonly string[]>;
  readonly excess: Record<string, readonly number[]>;
}> {
  const fingerprints: Record<string, readonly string[]> = {};
  const excess: Record<string, readonly number[]> = {};

  for (const [label, files] of Object.entries(piles)) {
    const sortedPaths = files.map((_, b) =>
      join(tmpDir, `${label.replace(/[^\w]+/g, '_')}-sorted-${String(b)}`),
    );
    let sorted = 0;
    const perPile = await Promise.all(
      files.map((paths, b) =>
        runPileWorker({ paths, outPath: sortedPaths[b] ?? '', tmpDir }).then((candidates) => {
          // Counted as piles FINISH, not as they start: a pile that is still
          // being sorted is not progress, and Promise.all would report them in
          // the order they were created rather than the order they completed.
          sorted += 1;
          params.onProgress?.({ phase: 'uniq-sort', done: sorted, total: files.length });
          return candidates;
        }),
      ),
    );
    fingerprints[label] = sortedPaths;

    const candidates = perPile.flat();
    if (candidates.length === 0) {
      excess[label] = [];
      continue;
    }
    /*
     * Verify: matching fingerprints are candidates, not verdicts. One worker
     * recomputes the true tuples for the handful of candidate rows; rows whose
     * tuples genuinely repeat — beyond the first of each, lowest spared — are
     * the excess, ascending, exactly as the text scan would have named them.
     */
    const rows = candidates.flat();
    const verified = await runScanWorker({
      source: params.source,
      seed: params.seed,
      count: params.count,
      locale: params.locale,
      defaultLocale: params.defaultLocale,
      now: params.now,
      dataPaths: params.dataPaths,
      packs: listPacks(rootsOf(params.dataPaths)),
      baseDir: params.baseDir,
      engine: params.engine,
      members: label.split(' × '),
      verifyIndices: rows,
    });
    const keyOf = new Map(verified.pairs ?? []);
    const out: number[] = [];
    for (const group of candidates) {
      const byKey = new Map<string, number[]>();
      for (const row of group) {
        const key = keyOf.get(row) ?? '';
        const held = byKey.get(key);
        if (held) held.push(row);
        else byKey.set(key, [row]);
      }
      for (const same of byKey.values()) {
        if (same.length < 2) continue;
        same.sort((a, b) => a - b);
        for (let m = 1; m < same.length; m++) {
          const row = same[m];
          if (row !== undefined) out.push(row);
        }
      }
    }
    out.sort((a, b) => a - b);
    excess[label] = out;
  }
  return { fingerprints, excess };
}

/** Run one pile worker: sort the pile, return the candidate row groups. */
function runPileWorker(input: PileWorkerInput): Promise<readonly (readonly number[])[]> {
  return new Promise((resolve, reject) => {
    const worker = new Worker(PILE_WORKER_PATH, { workerData: input });
    let result: { ok: boolean; error?: string; candidates?: (readonly number[])[] } | undefined;
    let earlyError: Error | undefined;
    worker.on('message', (msg: typeof result) => {
      result = msg;
    });
    worker.on('error', (err: Error) => {
      earlyError = err;
    });
    worker.on('exit', (code) => {
      if (earlyError) reject(earlyError);
      else if (result && !result.ok) reject(new Error(result.error ?? 'pile worker failed'));
      else if (code !== 0) reject(new Error(`pile worker stopped with exit code ${String(code)}`));
      else resolve(result?.candidates ?? []);
    });
  });
}

/** Run one scan worker; the result carries pile paths (scan job) or tuple pairs (verify job). */
function runScanWorker(
  input: ScanWorkerInput,
  onRows?: (rows: number) => void,
): Promise<{ paths?: readonly string[]; pairs?: [number, string][] }> {
  return new Promise((resolve, reject) => {
    const worker = new Worker(SCAN_WORKER_PATH, { workerData: input });
    let result:
      | { ok: boolean; error?: string; paths?: readonly string[]; pairs?: [number, string][] }
      | undefined;
    let earlyError: Error | undefined;
    worker.on('message', (msg: (typeof result & { rows?: number }) | undefined) => {
      if (msg?.rows !== undefined) {
        onRows?.(msg.rows);
        return;
      }
      result = msg;
    });
    worker.on('error', (err: Error) => {
      earlyError = err;
    });
    // Settle on exit, so the files are closed before anyone reads or removes them.
    worker.on('exit', (code) => {
      if (earlyError) reject(earlyError);
      else if (result && !result.ok) reject(new Error(result.error ?? 'scan worker failed'));
      else if (code !== 0) reject(new Error(`scan worker stopped with exit code ${String(code)}`));
      else
        resolve({
          ...(result?.paths ? { paths: result.paths } : {}),
          ...(result?.pairs ? { pairs: result.pairs } : {}),
        });
    });
  });
}
