/**
 * How the work is divided — every decision, and none of the doing.
 *
 * `parallel.ts` and `parquet-parallel.ts` spawn worker threads, write temp files and concatenate
 * them, so the only honest way to exercise them is the way an editor exercises a language server:
 * end to end, as a real process. `test/cli/parallel.test.ts` does exactly that — byte-identical
 * output at one, four and seven workers, a uniq group split and still distinct, a valid Parquet
 * file across worker counts — but it runs the built CLI as a CHILD PROCESS, so none of it counts
 * towards coverage. Those two files read 39% and 3% while being covered end to end, the same lie
 * `sequence/composed.ts` told at 26% before the shared fixtures moved under vitest.
 *
 * They are excluded from coverage now, as `lsp/server-impl.ts` is. This module is what that
 * exclusion must not swallow: the arithmetic and the refusals, which are decisions rather than
 * plumbing, and which a unit test can reach without spawning anything.
 *
 * Nothing here touches a thread, a file or the clock. The one function that parses does so to
 * ANSWER a question — how many row groups are there, can this config be split — and answers it
 * in this process.
 */

import { parseStrict } from '../parser/index.js';
import {
  hasHttpCountedGroups,
  hasHttpUniqueness,
  hasInlineRenderGenerators,
  hasUnsplittableUniqueness,
} from '../processor/render.js';
import { parquetRowGroupCount } from '../output/render-parquet.js';

/** What the workers have finished between them. */
export function total(counts: readonly number[]): number {
  let sum = 0;
  for (const n of counts) sum += n;
  return sum;
}

/**
 * Why `source` cannot be range-parallelized, or `undefined` if it can. The
 * caller has already confirmed the streaming engine is active; this checks the
 * seekability precondition (no inline render-time generators).
 */
export function parallelBlockReason(source: string): string | undefined {
  const document = parseStrict(source);
  if (hasInlineRenderGenerators(document)) {
    return 'the config has an inline <gen>/<switch> in a <block>/fixture line (not in a <sequence>), which draws from the sequential render RNG and cannot be split across workers';
  }
  if (hasUnsplittableUniqueness(document)) {
    return 'the config has uniq="true" on a sequence, which rearranges the generators inside one compound column — a worker resolving a row on its own cannot reproduce that';
  }
  if (hasHttpUniqueness(document)) {
    return 'the config has uniq="true" on a type="http" sequence, and only a thread that sees every answer of the service can tell a repeat';
  }
  if (hasHttpCountedGroups(document)) {
    return 'the config asks a web service and picks rows by something other than a plain list, so a worker would ask the service again for every row above its own';
  }
  return undefined;
}

/**
 * Below this row count, splitting across worker threads costs more (thread
 * spawn + temp files + ordered concatenation) than it saves — auto mode stays
 * single-threaded under it. Java, C# and Python draw the same line; the docs
 * state it once for all of them.
 *
 * It was 3_000_000 from August to December 2026, and that number was measured
 * on the wrong machine. A run from a source checkout reads `data/packs` — every
 * pack in the registry, 33,000 files — and every worker read them all in full
 * before its first row: 1.3 s of startup each, eleven times over, contending
 * for the same disk. (Now a pack is read when a column asks for it, and only the
 * main thread looks for the files.) An installed package starts in 0.17 s. Measured on twelve cores, the installed package, best of two:
 *
 *                           --jobs 1           --jobs 11
 *   two short fields
 *     100,000 rows        0.41 s /  123 MB    0.64 s /  727 MB
 *     300,000 rows        0.94 s /  180 MB    0.76 s /  787 MB
 *     1,000,000 rows      2.18 s /  201 MB    1.03 s / 1048 MB
 *     3,000,000 rows      6.71 s /  192 MB    1.77 s / 1576 MB
 *   six fields drawing from packs
 *     100,000 rows        1.33 s /  193 MB    0.91 s / 1027 MB
 *     300,000 rows        3.83 s /  199 MB    1.29 s / 1195 MB
 *     1,000,000 rows     10.26 s /  247 MB    2.42 s / 1737 MB
 *     3,000,000 rows     31.80 s /  240 MB    5.87 s / 1732 MB
 *
 * So the old line cost a million-row run of real fields four times its time.
 * The price of the new one is the lightest config between here and about
 * 200,000 rows, which loses a fifth of a second; memory is held in check by
 * `fitJobsToMemory`, not by this number.
 *
 * One thing still makes the split dearer here than in the ports: every worker
 * is its own isolate with its own heap — hence the memory column.
 *
 * The honest fix is to stop guessing from the row count and measure the config
 * — time a short probe render and extrapolate, since what actually decides this
 * is how long the serial run would take, not how many rows it has. That was
 * prototyped and NOT shipped: the probe has to exclude one-off setup (parsing,
 * scanning the pack folders) or it overestimates several-fold, and once that is
 * excluded the probe still cost 2.8 s on a 4.5 s run.
 */
export const AUTO_JOBS_MIN_ROWS = 100_000;

/**
 * Decide how many worker threads to use. An explicit `--jobs` is honored
 * verbatim (the caller still gates on feasibility and reports if it can't run).
 * Otherwise AUTO: use `cores - 1` (leave one core for the OS/user) when the
 * config can be split and the file is big enough to pay back the overhead —
 * else a single thread. Safe to choose by hardware because the job count NEVER
 * changes the output (unlike the engine, which must be chosen by config).
 */
export function resolveJobCount(params: {
  readonly explicit: number | undefined;
  readonly canParallelize: boolean;
  readonly count: number;
  readonly cores: number;
  readonly minRows?: number;
}): number {
  if (params.explicit !== undefined) return params.explicit;
  const minRows = params.minRows ?? AUTO_JOBS_MIN_ROWS;
  if (!params.canParallelize || params.count < minRows) return 1;
  return Math.max(1, params.cores - 1);
}

/**
 * Contiguous, balanced ranges covering `[0, count)` — the first `count % jobs` get one extra row.
 *
 * With `align` above 1 every seam falls on a multiple of it (the last range
 * ends at `count`), and the balancing is done in whole units of `align` rows.
 * An http column cut into batches of that size then has no batch shared by two
 * workers, so the service is asked for each batch once, as in a single run.
 */
export function partitionRows(
  count: number,
  jobs: number,
  align = 1,
): readonly (readonly [number, number])[] {
  const unit = Math.max(1, align);
  const units = Math.ceil(count / unit);
  const j = Math.max(1, Math.min(jobs, Math.max(1, units)));
  const base = Math.floor(units / j);
  const remainder = units % j;
  const ranges: [number, number][] = [];
  let start = 0;
  for (let k = 0; k < j; k++) {
    const end = Math.min(count, (start / unit + base + (k < remainder ? 1 : 0)) * unit);
    ranges.push([start, end]);
    start = end;
  }
  return ranges;
}

/**
 * The most rows one block of a streamed `--jobs` run holds.
 *
 * A worker renders a block, hands it over, and the coordinator writes blocks in
 * order as they come. Small enough that a few blocks per worker in flight stay a
 * few megabytes even for long records (an HL7 message is ~3 KB a row), large
 * enough that handing one over costs nothing next to rendering it.
 */
export const STREAM_BLOCK_ROWS = 1_000;

/**
 * How many blocks each worker gets, at least, when the run is small enough that
 * full-size blocks would leave some workers with one or none.
 */
const BLOCKS_PER_JOB = 8;

/** How a streamed run is cut: blocks of `size` rows, `blocks` of them. */
export interface BlockPlan {
  readonly size: number;
  readonly blocks: number;
}

/**
 * Cut `[0, count)` into blocks for `jobs` workers.
 *
 * The block size is never above {@link STREAM_BLOCK_ROWS}, and smaller on a short
 * run so that every worker still gets several blocks — which is also what lets a
 * test of a few hundred rows reach the seams a run of millions has. With `align`
 * above 1 the size is a whole number of `align` rows, so every seam falls on a
 * batch boundary and no http batch is fetched by two workers.
 */
export function planBlocks(count: number, jobs: number, align = 1): BlockPlan {
  const unit = Math.max(1, align);
  const wanted = Math.min(
    STREAM_BLOCK_ROWS,
    Math.max(1, Math.ceil(count / (Math.max(1, jobs) * BLOCKS_PER_JOB))),
  );
  const size = Math.ceil(wanted / unit) * unit;
  return { size, blocks: Math.max(1, Math.ceil(count / size)) };
}

/** Rows `[start, end)` of block `b`. */
export function blockSpan(plan: BlockPlan, count: number, b: number): readonly [number, number] {
  return [Math.min(count, b * plan.size), Math.min(count, (b + 1) * plan.size)];
}

/** Contiguous, balanced group ranges covering `[0, groups)`. */
export function partitionGroups(
  groups: number,
  jobs: number,
): readonly (readonly [number, number])[] {
  const j = Math.max(1, Math.min(jobs, Math.max(1, groups)));
  const base = Math.floor(groups / j);
  const remainder = groups % j;
  const ranges: [number, number][] = [];
  let start = 0;
  for (let k = 0; k < j; k++) {
    const end = start + base + (k < remainder ? 1 : 0);
    ranges.push([start, end]);
    start = end;
  }
  return ranges;
}

/**
 * How many workers a Parquet run can actually use. Never more than there are
 * row groups — a worker with no groups would only cost a thread.
 */
export function parquetJobLimit(source: string, jobs: number, now: number, seed: string): number {
  const groups = parquetRowGroupCount(parseStrict(source), { now, seed });
  return Math.max(1, Math.min(jobs, groups));
}
