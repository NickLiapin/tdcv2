/**
 * Worker thread for parallel generation (`--jobs N`).
 *
 * The run is cut into small blocks dealt in turn to the workers: worker k
 * renders blocks k, k + N, k + 2N, … and hands each one to the coordinator,
 * which writes them in order as they arrive. Because Engine 2's value(i) is
 * seekable (independent per row), a worker needs no coordination with the
 * others: it prepares the run ONCE, with the SAME options as the
 * single-threaded run, and then renders each of its blocks from that.
 *
 * Nothing touches the disk. A worker never runs more than `window` blocks
 * ahead of what the coordinator has written, so the blocks waiting for their
 * turn are a few megabytes whatever the size of the run.
 */

import { parentPort, workerData } from 'node:worker_threads';

import { scanListedPacks, type PackListing } from '../data-pack/load.js';
import { parseStrict } from '../parser/index.js';
import { prepareRender, streamFromPrepared, type RenderOptions } from '../processor/render.js';
import type { UniqPlan } from '../sequence/build.js';

import { claimFailure, supersededAt } from './first-failure.js';
import { blockSpan } from './parallel-plan.js';

export interface RenderWorkerInput {
  readonly source: string;
  readonly seed: string;
  readonly count: number;
  /** An override the caller asked for; `undefined` leaves the config's own `local=` alone. */
  readonly locale?: string | undefined;
  /** The project config's locale — a fallback, never an override. */
  readonly defaultLocale?: string | undefined;
  readonly now: number;
  readonly dataPaths?: readonly string[] | undefined;
  /** The pack files the coordinator found, so that this thread does not look for them again. */
  readonly packs: PackListing;
  readonly baseDir?: string | undefined;
  /** The engine the caller FORCED; undefined routes by config (`mode: "disk"`). */
  readonly engine?: 1 | 2 | 3 | undefined;
  /** Rows in one block; the last block may be shorter. */
  readonly blockSize: number;
  /** Blocks in the whole run. */
  readonly blocks: number;
  /** How many workers share the blocks — this one takes every `stride`-th. */
  readonly stride: number;
  /** This worker's first block. */
  readonly offset: number;
  /** Blocks the coordinator has written, shared with it. */
  readonly written: Int32Array;
  /** How far past `written` a worker may run before it waits. */
  readonly window: number;
  /** The earliest block known to have failed, shared by every worker. See `first-failure.ts`. */
  readonly failures: Int32Array;
  /**
   * The uniq arrangement the coordinator worked out for the WHOLE file.
   *
   * Without it a worker would analyse the run itself — every row, twice — and
   * eleven workers each doing that is slower than one thread doing it once.
   * With it a worker does no analysis at all and simply renders its blocks.
   */
  readonly uniqPlan?: UniqPlan | undefined;
}

/** What a worker sends: a finished block, or the rows before the one that failed. */
export interface BlockMessage {
  readonly block: number;
  readonly text: string;
  /** This worker's rows so far, for the progress report. */
  readonly rows: number;
  /** Set when a row of this block failed; `text` is every whole row before it. */
  readonly error?: string | undefined;
}

/** Wait until block `b` is within `window` of what the coordinator has written. */
function waitForTurn(input: RenderWorkerInput, b: number): void {
  for (;;) {
    const written = Atomics.load(input.written, 0);
    if (b < written + input.window || supersededAt(input.failures, b)) return;
    // Woken by the coordinator after every block it writes; the timeout only
    // guards against a wake-up that raced the load above.
    Atomics.wait(input.written, 0, written, 1_000);
  }
}

function run(input: RenderWorkerInput): void {
  const document = parseStrict(input.source);
  // A PackRegistry cannot cross the worker boundary, so the worker builds its own from the
  // files the main thread found. Leaving this out let the render fall back to the bundled
  // packs alone, and every pack the user had installed vanished — silently, and only above
  // the row count at which parallelism turns itself on.
  const options: RenderOptions = {
    seed: input.seed,
    count: input.count,
    ...(input.locale !== undefined ? { locale: input.locale } : {}),
    ...(input.defaultLocale !== undefined ? { defaultLocale: input.defaultLocale } : {}),
    packs: scanListedPacks(input.packs).registry,
    now: input.now,
    /*
     * Route as the whole-file run routes, rather than forcing Engine 2.
     *
     * The engine is a function of the config, so `disk` lands the worker on
     * the same one the coordinator resolved — Engine 2 normally, Engine 3
     * when the config needs exact percentages and uniqueness together.
     *
     * A caller-FORCED engine overrides the routing: a worker that renders
     * `--engine 3` under `mode: "disk"` inherits disk mode's silent
     * in-memory fallback, which is the substitution a named engine exists
     * to refuse.
     */
    ...(input.engine !== undefined ? { engine: input.engine } : { mode: 'disk' as const }),
    ...(input.uniqPlan !== undefined ? { uniqPlan: input.uniqPlan } : {}),
    dataPaths: input.dataPaths,
    baseDir: input.baseDir,
    source: input.source,
  };
  // Prepared once: the registry is the expensive half, and every block reads
  // the same one. The blocks this worker owns go with it, so an http column
  // reads ahead into this worker's blocks and never into another's.
  const prepared = prepareRender(document, {
    ...options,
    range: {
      start: 0,
      end: input.count,
      blocks: { size: input.blockSize, stride: input.stride, offset: input.offset },
    },
  });

  let rows = 0;
  for (let b = input.offset; b < input.blocks; b += input.stride) {
    waitForTurn(input, b);
    // An earlier block has already failed, and the run will report that one:
    // nothing this worker renders from here can reach the output.
    if (supersededAt(input.failures, b)) return;
    const [start, end] = blockSpan({ size: input.blockSize, blocks: input.blocks }, input.count, b);
    let text = '';
    try {
      for (const chunk of streamFromPrepared(prepared, { ...options, range: { start, end } })) {
        text += chunk;
        if (supersededAt(input.failures, b)) return;
      }
    } catch (err) {
      // A row failed — its own assertion, or anything else. Every chunk is one
      // whole row and the failing row was never yielded, so `text` holds the
      // complete rows before it: the coordinator writes them when this block's
      // turn comes, as a single thread would have printed them.
      claimFailure(input.failures, b);
      const message: BlockMessage = {
        block: b,
        text,
        rows,
        error: err instanceof Error ? err.message : String(err),
      };
      parentPort?.postMessage(message);
      return;
    }
    rows += end - start;
    const message: BlockMessage = { block: b, text, rows };
    parentPort?.postMessage(message);
  }
}

// Entry: render this worker's blocks, then say it is done.
const input = workerData as RenderWorkerInput;
try {
  run(input);
  parentPort?.postMessage({ ok: true });
} catch (err) {
  parentPort?.postMessage({ ok: false, error: err instanceof Error ? err.message : String(err) });
}
