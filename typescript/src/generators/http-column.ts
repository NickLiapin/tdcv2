/**
 * One `<gen type="http">` as a column of the run, fetched batch by batch.
 *
 * The rule `http` runs on: the column is cut into batches of `batch=` rows,
 * numbered by the ABSOLUTE row of the run — batch k is rows [k·N, (k+1)·N).
 * Wherever the generator sits — a sequence of its own, a `parent=` child, a
 * `<mix>` case, a field — row i reads answer i, and the service is asked only
 * for the batches somebody reads.
 *
 * Both engines use the same object. The in-memory engine asks for a whole
 * column of rows at once; the streaming engine asks for one row at a time, in
 * order, and finds the batch already fetched or on the wire. Memory holds a few
 * batches, never the column.
 *
 * `parallel=` is how many batches may be on the wire together. The default, 1,
 * still overlaps the network with the engine's own work: the next batch is
 * requested the moment the current one arrives, while its rows are written.
 */

import { closeSync, mkdtempSync, openSync, readSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

import { resolveHttpSecret } from './http-secret.js';
import type { SyncHttpTransport } from './http-transport.js';
import {
  HttpServiceError,
  buildHttpRequest,
  httpSeedFor,
  interpretHttpResult,
  type OnError,
} from './http.js';
import { plainNumber } from '../lib/plain-number.js';
import { hold } from '../lib/scratch.js';
import { writeAllSync } from '../output/write-all.js';

/** Everything one http generator needs, resolved once per run. */
export interface HttpColumnSpec {
  /** The column as the reader wrote it — `Hash`, or `Pay.ref` for a field. For messages. */
  readonly sequence: string;
  readonly src: string;
  /** The `in=` column, when the service transforms one. */
  readonly inName?: string | undefined;
  /** The derived `X-TDC-Seed`. */
  readonly seed: string;
  readonly secret?: string | undefined;
  readonly onError: OnError;
  readonly timeoutMs: number;
  /** Rows per request. */
  readonly batch: number;
  /** Batches allowed on the wire at once. */
  readonly parallel: number;
}

/** Bytes of a column's answers held in memory before the rest go to a file. */
const KEPT_IN_MEMORY = 4 * 1024 * 1024;

/** Closes the files of columns nobody holds any more: a file number is not collected with them. */
const abandoned = new FinalizationRegistry<() => void>((close) => {
  close();
});

/**
 * Every answer of a column, for a column read more than once.
 *
 * `uniq="true"` on an http column reads every answer to check them, then reads
 * them again to write the rows; and a `TDC` object may be read any number of
 * times. A column holds only its last few batches, and the service must be asked
 * once — a second request costs its time and, from a service that does not
 * answer alike twice, gives rows other than the ones already checked or handed
 * out. So each batch is kept here as it arrives: the first few megabytes in
 * memory, so that a small run needs no file, and the rest on disk.
 *
 * Answers are lines of the reply, so none holds a newline, and one joins them.
 */
export class KeptAnswers {
  private fd: number | undefined;
  private end = 0;
  private held = 0;
  private readonly where = new Map<
    number,
    Buffer | { readonly at: number; readonly length: number }
  >();

  public has(k: number): boolean {
    return this.where.has(k);
  }

  /** How many batches are here. */
  public get size(): number {
    return this.where.size;
  }

  public write(k: number, values: readonly string[]): void {
    if (this.where.has(k)) return;
    const bytes = Buffer.from(values.join('\n'), 'utf8');
    if (this.held + bytes.length <= KEPT_IN_MEMORY) {
      this.where.set(k, bytes);
      this.held += bytes.length;
      return;
    }
    writeAllSync(this.open(), bytes, this.end);
    this.where.set(k, { at: this.end, length: bytes.length });
    this.end += bytes.length;
  }

  public read(k: number): string[] | undefined {
    const place = this.where.get(k);
    if (place === undefined) return undefined;
    if (Buffer.isBuffer(place)) return place.toString('utf8').split('\n');
    if (this.fd === undefined) return undefined;
    const bytes = Buffer.alloc(place.length);
    readSync(this.fd, bytes, 0, place.length, place.at);
    return bytes.toString('utf8').split('\n');
  }

  private open(): number {
    if (this.fd !== undefined) return this.fd;
    const dir = mkdtempSync(join(tmpdir(), 'tdc-http-'));
    const fd = openSync(join(dir, 'answers'), 'w+');
    this.fd = fd;
    // Gone from the directory at once where the system allows an open file to
    // be removed; where it does not, when it is closed.
    try {
      rmSync(dir, { recursive: true, force: true });
      abandoned.register(this, () => {
        closeSync(fd);
      });
    } catch {
      hold(dir);
      const close = (): void => {
        process.off('exit', close);
        closeSync(fd);
        rmSync(dir, { recursive: true, force: true });
      };
      process.once('exit', close);
      abandoned.register(this, close);
    }
    return fd;
  }
}

/** Rows `[start, end)` of the run. */
export interface RowSpan {
  readonly start: number;
  readonly end: number;
  /**
   * Under a streamed `--jobs` run a worker owns blocks, not one range: the run is
   * cut into blocks of `size` rows dealt in turn to `stride` workers, and this one
   * writes the blocks whose index leaves `offset` when divided by `stride`.
   * `size` is a whole number of batches, so every batch lies in one block.
   */
  readonly blocks?:
    { readonly size: number; readonly stride: number; readonly offset: number } | undefined;
}

/** A batch on the wire: its ticket and the request it answers. */
interface InFlight {
  readonly ticket: number;
  readonly offset: number;
  readonly count: number;
  readonly inputs: readonly string[] | undefined;
}

/** The input of a column that has every answer already, and asks for nothing more. */
const noInput = (): string => '';

export class HttpColumn {
  private readonly batches: number;
  private readonly inFlight = new Map<number, InFlight>();
  /** Answered batches, oldest first; trimmed to {@link keep}. */
  private readonly answered = new Map<number, readonly string[]>();
  private readonly keep: number;

  public constructor(
    private readonly spec: HttpColumnSpec,
    /** Rows in the whole run — `X-TDC-Total`. */
    private readonly total: number,
    /** The `in=` column's value at an absolute row. */
    private inputAt: (row: number) => string,
    private readonly transport: SyncHttpTransport,
    /** The rows this process writes, under `--jobs`; the whole run otherwise. */
    private readonly range?: RowSpan | undefined,
    /** Where answers go when the column will be read more than once; absent otherwise. */
    private readonly kept?: KeptAnswers | undefined,
  ) {
    this.spec = fitted(spec, total);
    this.batches = Math.ceil(total / this.spec.batch);
    // The batch being read, the one before it (a reader may look one row back
    // across the seam) and everything already on the wire.
    this.keep = this.spec.parallel + 2;
  }

  /**
   * From here on `in=` is read out of this render. The values are the same; the render that
   * asked first need not outlive its reader, and none is held once every batch is answered.
   */
  public reads(inputAt: (row: number) => string): void {
    this.inputAt = this.kept?.size === this.batches ? noInput : inputAt;
  }

  /** The answer for one absolute row. */
  public valueAt(row: number): string {
    const k = Math.floor(row / this.spec.batch);
    return this.batch(k, k + 1)[row - k * this.spec.batch] ?? '';
  }

  /**
   * The answers for these absolute rows, in the order given.
   *
   * Only the batches holding them are requested, in ascending order, each
   * exactly once; the next one needed goes on the wire before this one is
   * waited for.
   */
  public valuesAt(rows: readonly number[]): string[] {
    const needed = [...new Set(rows.map((row) => Math.floor(row / this.spec.batch)))].sort(
      (a, b) => a - b,
    );
    const byBatch = new Map<number, readonly string[]>();
    needed.forEach((k, i) => {
      byBatch.set(k, this.batch(k, needed[i + 1], needed.slice(i + 1, i + this.spec.parallel)));
    });
    return rows.map((row) => {
      const k = Math.floor(row / this.spec.batch);
      return byBatch.get(k)?.[row - k * this.spec.batch] ?? '';
    });
  }

  /**
   * Batch `k`, waiting for it if it is not in yet.
   *
   * `next` is the batch that will be wanted after it, put on the wire as soon as
   * `k` arrives so the service works while the engine does. `ahead` is what may
   * go out together with `k` when `parallel` allows more than one.
   */
  private batch(
    k: number,
    next: number | undefined,
    ahead: readonly number[] = this.sequentialAhead(k),
  ): readonly string[] {
    const done = this.answered.get(k);
    if (done !== undefined) return done;
    // Answered once already and kept on disk: read back, never asked again.
    const back = this.kept?.read(k);
    if (back !== undefined) {
      this.remember(k, back);
      return back;
    }
    // The batch being read always goes out — the limit governs what is sent
    // AHEAD, not what the reader is waiting for.
    this.send(k, true);
    for (const j of ahead) this.send(j);
    const flight = this.inFlight.get(k);
    if (flight === undefined) return [];
    this.inFlight.delete(k);
    const values = this.answer(flight);
    this.kept?.write(k, values);
    if (this.kept?.size === this.batches) this.inputAt = noInput;
    this.remember(k, values);
    if (next !== undefined && next < this.batches) this.send(next);
    return values;
  }

  /** For a reader walking forward: the batches after `k` that `parallel` lets out now. */
  private sequentialAhead(k: number): number[] {
    const ahead: number[] = [];
    for (let j = k + 1; j < k + this.spec.parallel && j < this.batches; j++) ahead.push(j);
    return ahead;
  }

  /** Put batch `k` on the wire, unless it is already there or answered. */
  private send(k: number, needed = false): void {
    if (k < 0 || k >= this.batches) return;
    if (this.inFlight.has(k) || this.answered.has(k) || this.kept?.has(k) === true) return;
    // Read-ahead stops at this worker's last row: the batch past it belongs to
    // the next worker, and asking for it here would send it twice.
    if (!needed && !this.inRange(k)) return;
    // Never more than `parallel` out at once: a service that is not safe to call
    // concurrently gets exactly one request at a time under the default.
    if (!needed && this.inFlight.size >= this.spec.parallel) return;
    const offset = k * this.spec.batch;
    const count = Math.min(this.spec.batch, this.total - offset);
    const inputs =
      this.spec.inName === undefined
        ? undefined
        : Array.from({ length: count }, (_, i) => this.inputAt(offset + i));
    const ticket = this.transport.start(buildHttpRequest(this.options(offset, count, inputs)));
    this.inFlight.set(k, { ticket, offset, count, inputs });
  }

  private inRange(k: number): boolean {
    if (this.range === undefined) return true;
    const first = k * this.spec.batch;
    if (first >= this.range.end || first + this.spec.batch <= this.range.start) return false;
    const blocks = this.range.blocks;
    return (
      blocks === undefined || Math.floor(first / blocks.size) % blocks.stride === blocks.offset
    );
  }

  /** Wait for a batch and apply the contract, naming the rows when there are several batches. */
  private answer(flight: InFlight): string[] {
    const options = this.options(flight.offset, flight.count, flight.inputs);
    try {
      return interpretHttpResult(options, this.transport.wait(flight.ticket));
    } catch (err) {
      if (err instanceof HttpServiceError) {
        const where =
          this.batches > 1
            ? ` (rows ${String(flight.offset)}–${String(flight.offset + flight.count - 1)})`
            : '';
        throw new Error(
          `http service for sequence "${this.spec.sequence}" at ${err.url}${where} ${err.message}`,
        );
      }
      throw err;
    }
  }

  private options(offset: number, count: number, inputs: readonly string[] | undefined) {
    return {
      src: this.spec.src,
      count,
      offset,
      total: this.total,
      inputs,
      seed: this.spec.seed,
      secret: this.spec.secret,
      onError: this.spec.onError,
      timeoutMs: this.spec.timeoutMs,
    };
  }

  private remember(k: number, values: readonly string[]): void {
    this.answered.set(k, values);
    while (this.answered.size > this.keep) {
      const oldest = this.answered.keys().next().value;
      if (oldest === undefined) break;
      this.answered.delete(oldest);
    }
  }
}

/**
 * Rows per request when `batch=` is absent.
 *
 * Small enough that a reply of long values stays far inside the 64 MB a batch
 * may answer with, and that a streaming run holds little; large enough that the
 * round trip is noise next to the rows it carries. Measured against a local
 * HMAC service, see `temp_docs/PLAN-http-batches.md`.
 */
export const HTTP_DEFAULT_BATCH = 10_000;

/** Seconds a batch may take, when `timeout=` is absent. */
export const HTTP_DEFAULT_TIMEOUT_MS = 30_000;

/** `timeout="30"` → 30_000 ms. The validator refuses anything else; this only defaults. */
export function parseHttpTimeout(raw: string | undefined): number {
  if (raw === undefined) return HTTP_DEFAULT_TIMEOUT_MS;
  const seconds = plainNumber(raw);
  return Number.isFinite(seconds) && seconds > 0 ? seconds * 1000 : HTTP_DEFAULT_TIMEOUT_MS;
}

/** Rows per request for one `<gen type="http">`'s attributes. */
export function httpBatchOf(attrs: Readonly<Record<string, string | undefined>>): number {
  return parseCount(attrs['batch'], HTTP_DEFAULT_BATCH);
}

/**
 * How many rows of its `in=` column one `<gen type="http">` reads ahead of the line.
 *
 * A batch reads `batch=` rows of the input before the line that prints them gets there, and the
 * input column used to draw each of those rows again when it did: the password a service hashed
 * was generated twice. Keeping the batch being written, the ones on the wire and one more is
 * enough for every row to be drawn once. See `rememberRows` in `sequence/stream-lazy.ts`.
 */
export function httpInputWindowOf(
  attrs: Readonly<Record<string, string | undefined>>,
  rows: number,
): number {
  return Math.min(rows, httpBatchOf(attrs) * (parseCount(attrs['parallel'], 1) + 2));
}

/** The column's own numbers with nothing past the run in them: a batch ends where the rows do. */
function fitted(spec: HttpColumnSpec, total: number): HttpColumnSpec {
  const most = Math.max(1, total);
  return {
    ...spec,
    batch: Math.min(spec.batch, most),
    parallel: Math.min(spec.parallel, most),
  };
}

/** A positive whole number from `batch=`/`parallel=`, or the default. */
function parseCount(raw: string | undefined, fallback: number): number {
  if (raw === undefined) return fallback;
  const n = Number(raw.trim());
  return Number.isInteger(n) && n > 0 ? n : fallback;
}

/** The attributes of one `<gen type="http">`. */
interface HttpGenLike {
  readonly attrs: Readonly<Record<string, string | undefined>>;
}

/**
 * The http columns of one run.
 *
 * One {@link HttpColumn} per generator and column, made on first use and kept,
 * so the streaming engine — which builds a row at a time — reads the same
 * batches the previous row fetched instead of asking again.
 *
 * A `TDC` object keeps one session for all it renders, so every output of the
 * object holds the answers of one round of requests.
 */
export class HttpSession {
  private readonly columns = new Map<HttpGenLike, Map<string, HttpColumn>>();

  public constructor(
    private readonly envSeed: string,
    private readonly baseDir: string,
    private readonly transport: () => SyncHttpTransport,
    /** The rows this process writes, when a `--jobs` worker writes only some. */
    private readonly range?: RowSpan | undefined,
    /** Keep every answer, because the columns of the run are read more than once. */
    private readonly keepAnswers = false,
  ) {}

  /** The column for this generator, as `sequence` reads it. */
  public column(
    gen: HttpGenLike,
    sequence: string,
    total: number,
    inputAt: (row: number) => string,
  ): HttpColumn {
    let bySequence = this.columns.get(gen);
    if (bySequence === undefined) {
      bySequence = new Map();
      this.columns.set(gen, bySequence);
    }
    const known = bySequence.get(sequence);
    if (known !== undefined) {
      known.reads(inputAt);
      return known;
    }
    const made = new HttpColumn(
      this.spec(gen, sequence),
      total,
      inputAt,
      this.transport(),
      this.range,
      this.keepAnswers ? new KeptAnswers() : undefined,
    );
    bySequence.set(sequence, made);
    return made;
  }

  private spec(gen: HttpGenLike, sequence: string): HttpColumnSpec {
    const attrs = gen.attrs;
    // Resolved per column and never cached: two sequences may sign with two
    // different secrets, and a config that names an unset variable should say so
    // in terms of the sequence the reader wrote.
    const secretSpec = attrs['secret'];
    let secret: string | undefined;
    if (secretSpec !== undefined && secretSpec.trim() !== '') {
      try {
        secret = resolveHttpSecret(secretSpec, this.baseDir);
      } catch (err) {
        throw new Error(
          `http service for sequence "${sequence}": ${err instanceof Error ? err.message : String(err)}`,
        );
      }
    }
    return {
      sequence,
      src: attrs['src'] ?? '',
      inName: attrs['in'],
      seed: httpSeedFor(this.envSeed, sequence),
      secret,
      onError: attrs['on_error'] === 'empty' ? 'empty' : 'fail',
      timeoutMs: parseHttpTimeout(attrs['timeout']),
      batch: httpBatchOf(attrs),
      parallel: parseCount(attrs['parallel'], 1),
    };
  }
}
