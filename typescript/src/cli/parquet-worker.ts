/**
 * Worker thread for parallel Parquet generation.
 *
 * A row group's BYTES do not depend on where it sits in the file: page headers
 * carry sizes, and the only offsets in the format live in the footer. So a
 * worker can build whole groups on its own and hand back both the bytes and
 * the metadata, leaving the coordinator to concatenate and fix the offsets.
 *
 * The split is by GROUP, never by an arbitrary row count. Cutting mid-group
 * would produce groups a single-threaded run never makes, and the two outputs
 * would stop matching — which is the property `--jobs` is supposed to preserve.
 */

import { closeSync, openSync } from 'node:fs';
import { parentPort, workerData } from 'node:worker_threads';

import { renderParquetBlocks, ROW_GROUP_ROWS } from '../output/render-parquet.js';
import { writeAllSync } from '../output/write-all.js';
import type { ChunkMeta } from '../output/parquet/writer.js';
import { scanListedPacks, type PackListing } from '../data-pack/load.js';
import { parseStrict } from '../parser/index.js';

import { SupersededByEarlierRange, claimFailure, supersededAt } from './first-failure.js';

export interface ParquetWorkerInput {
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
  /** Row-group indices `[startGroup, endGroup)` this worker owns. */
  readonly startGroup: number;
  readonly endGroup: number;
  readonly tmpPath: string;
  /** This worker's place among the ranges, which decides whose failure the run reports. */
  readonly index: number;
  /** The earliest range known to have failed, shared by every worker. See `first-failure.ts`. */
  readonly failures: Int32Array;
}

/** What the coordinator needs to place this worker's output and describe it. */
export interface ParquetWorkerGroup {
  readonly chunks: ChunkMeta[];
  readonly numRows: number;
  readonly byteLength: number;
}

export interface ParquetWorkerResult {
  readonly ok: true;
  readonly groups: ParquetWorkerGroup[];
  /** Total bytes written to the temp file. */
  readonly byteLength: number;
}

function run(input: ParquetWorkerInput): ParquetWorkerResult {
  const document = parseStrict(input.source);
  const fd = openSync(input.tmpPath, 'w');
  const groups: ParquetWorkerGroup[] = [];
  let byteLength = 0;
  try {
    for (const block of renderParquetBlocks(
      document,
      {
        seed: input.seed,
        count: input.count,
        ...(input.locale !== undefined ? { locale: input.locale } : {}),
        ...(input.defaultLocale !== undefined ? { defaultLocale: input.defaultLocale } : {}),
        // Rebuilt here for the same reason as in the text worker: a
        // PackRegistry cannot cross the boundary, and without this the
        // fallback is the bundled set alone.
        packs: scanListedPacks(input.packs).registry,
        now: input.now,
        stream: true,
        dataPaths: input.dataPaths,
        baseDir: input.baseDir,
        source: input.source,
        // The rows of ITS OWN range, for the coordinator to add up. A message
        // carrying `rows` is progress; the one carrying `ok` is the result.
        onProgress: (report) => {
          parentPort?.postMessage({ rows: report.done });
          // An earlier range has already failed and is the one the run reports.
          if (supersededAt(input.failures, input.index)) throw new SupersededByEarlierRange();
        },
      },
      { from: input.startGroup * ROW_GROUP_ROWS, to: input.endGroup * ROW_GROUP_ROWS },
    )) {
      for (const page of block.pages) writeAllSync(fd, page);
      groups.push({
        chunks: block.chunks,
        numRows: block.numRows,
        byteLength: block.byteLength,
      });
      byteLength += block.byteLength;
    }
  } catch (err) {
    // A Parquet file is written beside its destination and dropped on failure, so no rows are
    // kept here — only the claim that this range failed, for the others to stop on.
    if (!(err instanceof SupersededByEarlierRange)) claimFailure(input.failures, input.index);
    throw err;
  } finally {
    closeSync(fd);
  }
  return { ok: true, groups, byteLength };
}

try {
  parentPort?.postMessage(run(workerData as ParquetWorkerInput));
} catch (err) {
  parentPort?.postMessage({
    ok: false,
    error: err instanceof Error ? err.message : String(err),
  });
}
