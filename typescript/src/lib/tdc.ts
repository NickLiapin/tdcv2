/**
 * Public library API — the `TDC` class.
 *
 * This is the user-facing facade described in docs/vision/17-library-api.md:
 * construct with either `configFile` or `configString` plus optional runtime
 * overrides, then pick a terminal operation:
 *
 *   - `writeFile(path)` — render the configured output and write it to `path`
 *     (Node-only; uses `node:fs`).
 *   - `toString()` — render and return the output as a single string.
 *   - `toIterator()` — yield one text row per iteration for streaming.
 *   - `toStream()` — expose text output as a Node.js Readable stream.
 *   - `toArray()` / `iterate()` / `getAt()` — expose materialised
 *     sequences as plain objects, ignoring text-output wrappers.
 *
 * Evaluation is lazy: the constructor parses and stores the tree, but
 * rendering happens only when a terminal is invoked. The same TDC
 * instance may be terminal-invoked multiple times; results are
 * deterministic per (config, seed, now).
 */

import type { EngineId } from '../processor/render.js';
import { writeAtomicallySync } from './atomic-write.js';
import { dirname, resolve } from 'node:path';
import { Readable } from 'node:stream';

import { loadConfig } from '../config/config.js';
import { type PackRegistry, packFacts, scanPacks } from '../data-pack/index.js';
import { type Diagnostic, TdcDiagnosticError, hasErrors } from '../errors/index.js';

import { estimateMemoryUsage, memoryWarning } from '../errors/memory-estimate.js';
import type { DocumentContext, OpenCloseElementContext } from '../generated/TDCParser.js';
import { HttpSession, httpBatchOf } from '../generators/http-column.js';
import { syncHttpTransport } from '../generators/http-transport.js';
import { renderParquetChunks } from '../output/render-parquet.js';
import { writeAllStringSync, writeAllSync } from '../output/write-all.js';
import { parse } from '../parser/index.js';
import {
  contentElements,
  elementAttrs,
  extractAttrs,
  findChildElement,
  elementKind,
  elementName,
} from '../processor/walk.js';
import {
  render,
  renderAsync,
  renderStream,
  resolveEngineSelection,
  explainRenderEngine,
  type EngineChoice,
  type EngineSelection,
} from '../processor/render.js';
import { extractEnvUniqGroups, extractSequenceSpecs } from '../sequence/index.js';
import { NO_SEED_CODE } from '../validator/env-seed.js';
import { validate } from '../validator/index.js';

import { checkedOptions } from './checked-options.js';
import { engineRefusal } from './engine-refusal.js';
import {
  getObjectRowAt,
  iterateObjectRows,
  materializeColumns,
  materializeObjectRows,
  type TdcColumns,
  type TdcObjectRow,
} from './object.js';
import { rootsOf } from './pack-roots.js';
import { plainText, readUtf8 } from './plain-text.js';

/**
 * Batch size for streaming writes. One write per card is one syscall per row;
 * accumulating ~1 MB before flushing cuts that by ~1000× while keeping peak
 * memory bounded (the buffer, not the whole output).
 */
export const WRITE_BATCH_BYTES = 1 << 20;

export interface TdcOptions {
  /**
   * Called as a run advances — the live wire for a progress bar.
   *
   * Phases: 'uniq-scan' (every row's tuple hashed), 'uniq-sort' (piles
   * sorted; `done` counts piles), 'uniq-repair' (repeats verified and
   * rearranged — usually the longest on a large run), 'render' (rows
   * written). Reports are
   * throttled at the source, about one per half-percent of a phase. This is
   * what TDC Studio and any service driving the engine listen to; the CLI's
   * `--progress` turns the same wire into a status file.
   */
  readonly onProgress?: (progress: {
    readonly phase: 'uniq-scan' | 'uniq-sort' | 'uniq-repair' | 'render';
    readonly done: number;
    readonly total: number;
  }) => void;
  /**
   * Called with a sentence for the person running the config: today, that engine 3
   * handed a uniq group too tight for its repair to the in-memory engine. The CLI
   * prints it on stderr.
   */
  readonly onNote?: (message: string) => void;
  /** Path to a DSL file on disk (preferred for larger configs). */
  readonly configFile?: string;
  /** Inline DSL source string (preferred for small / dynamic configs). */
  readonly configString?: string;
  /** Override the seed declared in `<env seed="...">`. */
  readonly seed?: string;
  /** Override the count declared in `<env count="...">`. */
  readonly count?: number;
  /** Override the default locale — beats what `<env local="…">` declares. */
  readonly locale?: string;
  /**
   * The locale used when the config does not name one — the project's
   * `tdcv2.config.json`, not the command line.
   *
   * `locale` OVERRIDES what `<env local="…">` declares; this only fills in when
   * `<env>` declares nothing. Folding a project default into `locale` made a
   * config that says `local="ru"` produce English, silently, which is the worst
   * shape a bug can take: the run succeeds and the data is wrong.
   */
  readonly defaultLocale?: string;

  /**
   * The moment `now` and `today` stand for, in ms since the epoch. Absent, it is
   * the moment the object is made.
   */
  readonly now?: number;
  /**
   * The folder the config belongs to: a relative `src` is read from it, and the
   * project's `tdcv2.config.json` is looked for from it.
   */
  readonly baseDir?: string;
  /** Extra folders searched by `src="@data/..."` and relative file sources. */
  readonly dataPaths?: readonly string[];
  /** Legacy: force the streaming (Engine 2) engine. Prefer `mode`. */
  readonly stream?: boolean;
  /** User mode: "memory" (Engine 1) or "disk" (Engine 2/3 auto). Overrides `<env mode>`. */
  readonly mode?: 'memory' | 'disk';
  /**
   * Advanced: force a specific engine (1/2/3). Highest precedence.
   *
   * NAMING an engine means it refuses rather than quietly running another —
   * including engine 3 on a `<uniq>` too tight for its bounded repair, which
   * used to fall back to the in-memory engine without a word, so a benchmark of
   * engine 3 was a benchmark of engine 1. `mode` says what the run may COST
   * instead, and a config that says that may still be handed to another engine.
   */
  readonly engine?: 1 | 2 | 3;
  /**
   * Only one output will be read, so the answers of a web service are not kept for the next.
   *
   * @internal What the command line says, which writes one file and ends.
   */
  readonly readOnce?: boolean;
}

export interface TdcPreflightOptions {
  /**
   * `materialized` matches `toString()` and includes the full output string
   * in the estimate. `streaming` matches `toIterator()`, `toStream()`,
   * `writeFile()`, and the CLI; sequence arrays are still materialized.
   */
  readonly output?: 'materialized' | 'streaming';
}

export class TDC {
  private readonly tree: DocumentContext;
  private readonly options: TdcOptions;
  private readonly baseDir: string;
  /**
   * The moment `now` and `today` stand for, read once, when the object is made.
   *
   * Every reader renders afresh, so a clock read by the render gave each of them
   * its own moment: the row `getAt()` returned was not the row `toString()` had
   * printed a millisecond earlier, and a run that straddled midnight held two
   * dates from one "today".
   */
  private readonly now: number;
  /**
   * The answers of the config's web services, asked for once whatever is read out of the object
   * and however often. Every reader renders afresh, and asked again each time: a service that
   * does not answer alike twice then gave `toArray()` other rows than `toString()` had printed.
   */
  private readonly http: HttpSession | undefined;
  /**
   * Original DSL source. Exposed so callers can pass it to
   * `formatDiagnostics` if they catch `TdcDiagnosticError` later on —
   * rare in practice (the constructor already throws on errors) but
   * useful when consuming warnings via `diagnostics`.
   */
  public readonly source: string;
  /**
   * Every diagnostic produced by the parser + validator, including
   * non-fatal warnings (which are not thrown). Callers can surface
   * these to a log / editor / CLI stderr.
   */
  public readonly diagnostics: readonly Diagnostic[];
  /**
   * Effective seed, resolved once and cached so every terminal
   * (`toString`, `toIterator`, `writeFile`, …) uses the SAME seed and
   * produces identical output. Populated lazily by `seedInfo()`.
   */
  private cachedSeed?: { readonly seed: string; readonly generated: boolean };
  /** Loaded data-pack registry (address -> list). Empty when no packs. */
  private readonly packs: PackRegistry;

  public constructor(given: TdcOptions) {
    const options = checkedOptions(given);
    const resolved = resolveSource(options);
    const source = resolved.source;
    const parseResult = parse(source);

    // The project's `tdcv2.config.json`, folded in HERE rather than in the
    // command line, so that a pack installed by `tdcv2 pack add` is found by
    // `new TDC(...)` and by `tdcv2 check` too — not only by `tdcv2 <file>`.
    // Java, Python and C# have always read it from the library, and a pack the
    // other three could see and this one could not is the kind of difference
    // that only shows up as missing data.
    //
    // Searched from `baseDir`, or from the CONFIG FILE's directory: a `.tdc`
    // file belongs to the project it sits in, not to the shell that happened to
    // invoke it. With a config string and no `baseDir` the working directory is
    // the only honest answer left.
    const effective = withProjectConfig(options, resolved.baseDir);

    // Load data packs before validation so pack addresses are accepted as
    // valid `template` values. Roots: the bundled pack folder plus any
    // user `--data-path` / `dataPaths` directories — built by the same call
    // the public `packRoots()` makes, so a tool can see what a run sees.
    const packScan = scanPacks(rootsOf(effective.dataPaths));
    this.packs = packScan.registry;

    const parserDiags: Diagnostic[] = parseResult.diagnostics.map((d, i) => ({
      severity: 'error',
      source: d.source,
      // The same code `format` gives a parse failure. It was missing here, and
      // the shared CLI fixture — which requires a located, CODED diagnostic —
      // was satisfied instead by the TDC002 that the torn tree produced. A
      // contract met by the very fallout it was meant to rule out.
      code: 'TDC001',
      line: d.line,
      column: d.column,
      message: d.message,
      ...(i === 0
        ? {
            hint: 'The document did not parse, so the structural and semantic checks were skipped. Fix this first — anything they reported would be describing the torn tree, not your config.',
          }
        : {}),
    }));

    // A tree that did not parse makes every later finding suspect, so none are
    // shown. An unpaired `</gen>` drops <block> out of the document, and the run
    // then reported "no <block> child" about a <block> plainly present in the
    // very line it printed — the consequence reading as more convincing than the
    // cause, and both a reader and a model going off to fix the wrong thing.
    if (parserDiags.length > 0) {
      throw new TdcDiagnosticError(parserDiags, source);
    }

    const validation = validate(parseResult.tree, {
      dataSources: { baseDir: resolved.baseDir, dataPaths: effective.dataPaths },
      ...packFacts(this.packs),
      // `--count` decides how many rows there will be, so the warnings that are
      // arithmetic over the count have to be about that number and not the one
      // in <env>.
      ...(effective.count !== undefined ? { count: effective.count } : {}),
      locale: effective.locale,
      defaultLocale: effective.defaultLocale,
    });
    // A seed given from outside — `--seed`, or the `seed` option — fixes the
    // file after all, so the config's missing one is no longer news.
    const combined: Diagnostic[] = [...packScan.diagnostics, ...validation.diagnostics].filter(
      (d) => (effective.seed ?? '') === '' || d.code !== NO_SEED_CODE,
    );
    if (hasErrors(combined)) {
      throw new TdcDiagnosticError(combined, source);
    }
    this.tree = parseResult.tree;
    this.options = effective;
    this.now = effective.now ?? Date.now();
    this.baseDir = resolved.baseDir;
    this.source = source;
    this.diagnostics = combined;
    this.http =
      this.usesHttp() && effective.readOnce !== true
        ? new HttpSession(this.seedInfo().seed, this.baseDir, syncHttpTransport, undefined, true)
        : undefined;
  }

  /** Render and return the complete textual output. */
  public toString(): string {
    return render(this.tree, this.renderOptions());
  }

  /**
   * What a worker thread needs to reproduce this run's rows.
   *
   * NOT the command line. `locale` is present only when the caller actually
   * asked for one, so a config's own `local=` survives; `dataPaths` is the
   * POST-cascade list, so a folder from `tdcv2.config.json` — and every pack
   * installed into it — reaches the worker; `baseDir` is the config file's own
   * directory, so a relative `src=` resolves where it did single-threaded.
   *
   * Each of those was missing from the parallel path, and the run came out in
   * the wrong language, with the bundled packs, unable to find its own files.
   * Silently, and without a flag: parallelism turns itself on by row count.
   *
   * @internal Used by the CLI's parallel path; not part of the published API.
   */
  public workerOptions(): {
    readonly source: string;
    readonly seed: string;
    readonly count: number;
    readonly now: number;
    readonly locale: string | undefined;
    readonly defaultLocale: string | undefined;
    readonly dataPaths: readonly string[] | undefined;
    readonly baseDir: string;
    readonly engine: 1 | 2 | 3 | undefined;
  } {
    return {
      source: this.source,
      seed: this.seedInfo().seed,
      count: this.effectiveCount(),
      now: this.now,
      locale: this.options.locale,
      defaultLocale: this.options.defaultLocale,
      dataPaths: this.options.dataPaths,
      baseDir: this.baseDir,
      // A FORCED engine, or undefined for "whatever the config allows". The
      // distinction is behavioural, not cosmetic: a run that NAMED an engine
      // must refuse what that engine cannot do, and a coordinator that renders
      // with `mode: "disk"` instead turns the refusal into a silent fallback —
      // in every worker at once.
      engine: this.options.engine ?? (this.options.stream === true ? 2 : undefined),
    };
  }

  /**
   * Whether this config contains a `type="http"` generator, which makes a
   * network call. The CLI checks this so it never splits such a run across
   * workers on its own: that would send the service several requests at once.
   */
  public usesHttp(): boolean {
    return httpBatchSizes(findEnv(this.tree)).length > 0;
  }

  /**
   * The row count a `--jobs` split must fall on so no batch of any http column
   * straddles two workers: the least common multiple of their `batch=` sizes,
   * or 1 when the config calls no service. Straddling would send the batch at
   * the seam twice — once from each side.
   */
  public httpBatchAlignment(): number {
    return httpBatchSizes(findEnv(this.tree)).reduce((a, b) => lcm(a, b), 1);
  }

  /**
   * The same text as {@link toString}, as a promise.
   *
   * A config with a `type="http"` generator once had to render here; it now
   * renders on every path, waiting for the service batch by batch. Kept for
   * callers written against the old rule. With http in the config the result
   * is the service's, so a re-run reproduces only what the service does.
   */
  public toStringAsync(): Promise<string> {
    return renderAsync(this.tree, this.renderOptions());
  }

  /**
   * Check whether the configured run might run out of memory.
   *
   * The estimate is rough: it assumes typical short-string cells and
   * typical per-card output size. For unusual configs (e.g. a single
   * huge templated string per card) the real usage may differ. The
   * function is fast — it does not actually run the render.
   *
   * Returns a diagnostic when the estimate is a large share of, or above,
   * the machine's TOTAL RAM (not the OS's instantaneous free number, which
   * under-reports usable memory — see `memory-estimate.ts`). Returns
   * `undefined` when the run is comfortably safe. Callers (CLI) typically
   * print the diagnostic and, when severity is 'error', abort before
   * rendering.
   */
  public preflight(options: TdcPreflightOptions = {}): Diagnostic | undefined {
    const cardCount = this.resolveCount();
    const sequenceSlots = this.countSequenceSlots();
    // Engines 2 (streaming) and 3 (exact-on-disk) are both bounded-memory —
    // they don't materialise the registry — so a huge count is not a RAM risk
    // for them. Only Engine 1 scales memory with count.
    const estimate = estimateMemoryUsage(cardCount, sequenceSlots, {
      output: options.output ?? 'materialized',
      engine: this.resolveEngine() === 1 ? 'memory' : 'stream',
    });
    return memoryWarning(estimate);
  }

  /**
   * Whether this run uses Engine 2 (streaming). True when `{ stream: true }`
   * was passed (CLI `--stream`) or `<env mode="stream">` is declared. Engine 2
   * is O(#sequence slots) memory, so a huge `count` is not a memory risk.
   */
  private isStreamEngine(): boolean {
    return this.resolveEngine() === 2;
  }

  /**
   * Which engine this run uses (1 in-memory, 2 streaming, 3 exact-on-disk),
   * resolved with the same precedence + disk-mode routing as the renderer.
   */
  private resolveEngine(): EngineId {
    return this.engineChoice().engine;
  }

  private engineSelection(): EngineSelection {
    return resolveEngineSelection(extractAttrs(findEnv(this.tree)?.attr() ?? []), {
      engine: this.options.engine,
      stream: this.options.stream,
      mode: this.options.mode,
    });
  }

  /**
   * What stops the run when the config names an engine that cannot build it — see
   * `engine-refusal.ts`.
   *
   * @internal What `tdcv2 check` asks before it calls a config valid.
   */
  public engineRefusal(): Diagnostic | undefined {
    return engineRefusal(
      this.tree,
      findEnv(this.tree),
      this.engineSelection(),
      this.renderOptions(),
    );
  }

  /**
   * The engine this run uses and why, in words — what `check` prints, and what
   * a run says when engine 3 was asked for and engine 1 runs the config.
   *
   * @internal Engine choice is a cost, not a contract — see `usesStreamEngine`.
   */
  public engineChoice(): EngineChoice {
    const envEl = findEnv(this.tree);
    const attrs = envEl ? extractAttrs(envEl.attr()) : {};
    const selection = this.engineSelection();
    // Ask the RENDERER's router rather than deciding again here.
    //
    // This used to be a second implementation that only chose between 3 and 2,
    // while claiming in its own comment to match the renderer. It did not: the
    // renderer sends five shapes to Engine 1 — a template address that
    // interpolates a field, weight= with row=, a percent-declaring pack
    // generator, uniq on a simple sequence, and http — and none of them were
    // asked about here.
    //
    // The cost of that was not cosmetic. `usesStreamEngine()` answered "yes"
    // for a config the renderer runs in memory, so the CLI believed the run was
    // parallelisable, and auto-parallelism (100,000 rows and up) hands each
    // worker `stream: true` — a FORCED engine, which has no fallback. Measured
    // before this fix: the same weight=+row= config produced 50,000 rows and
    // then, at 100,000, exited 1 with zero rows and a message telling the reader
    // to "run without a forced streaming engine" they had never asked for.
    return explainRenderEngine(
      selection,
      extractSequenceSpecs(envEl),
      extractEnvUniqGroups(envEl),
      {
        packs: this.packs,
        locale: this.options.locale ?? attrs['local'] ?? this.options.defaultLocale ?? 'en',
      },
    );
  }

  /** Resolved card count (CLI/API override beats env). Public for the parallel CLI. */
  public effectiveCount(): number {
    return this.resolveCount();
  }

  /**
   * How many records this run produces — the name the other four use.
   *
   * The same number `effectiveCount()` gives. Four implementations call it `count`
   * and the reference called it something else, which is the wrong way round for a
   * library read beside examples written in other languages. `effectiveCount()`
   * keeps working and is not deprecated.
   */
  public count(): number {
    return this.resolveCount();
  }

  /**
   * Whether this run uses Engine 2 (streaming) — required for parallel generation.
   *
   * @internal Engine choice is a cost, not a contract: it changes as the router learns,
   * and a caller branching on it would break on a release that only got faster. The CLI
   * asks `usesSeekableEngine` for the same reason and nothing else asks this one.
   */
  public usesStreamEngine(): boolean {
    return this.isStreamEngine();
  }

  /**
   * Whether this run resolves each row on its own — Engine 2 or Engine 3.
   *
   * What parallel generation actually needs. Both engines compute row `i` from
   * `i`, so a thread can be given a range and produce exactly the bytes the
   * whole-file run produces there. Engine 3 was left out of that for a while
   * and it cost every percent-plus-uniq config the ability to split at all,
   * which is exactly the kind of config large enough to want it.
   *
   * @internal Used by the CLI to decide whether `--jobs` can split the run; not part of
   * the published API, for the reason `usesStreamEngine` gives.
   */
  public usesSeekableEngine(): boolean {
    return this.resolveEngine() !== 1;
  }

  /** Resolved card count — CLI/API override beats env, env beats default. */
  private resolveCount(): number {
    if (this.options.count !== undefined) return this.options.count;
    const envEl = findEnv(this.tree);
    if (envEl) {
      const attrs = extractAttrs(envEl.attr());
      const raw = attrs['count'];
      if (raw !== undefined) {
        const n = Number(raw);
        if (Number.isFinite(n) && n >= 0) return n;
      }
    }
    return 10; // same default render.ts uses
  }

  /**
   * Count how many entries the sequence registry will have: every
   * simple sequence contributes 1, every compound sequence contributes
   * one entry per field, plus the 4 built-ins.
   */
  private countSequenceSlots(): number {
    const envEl = findEnv(this.tree);
    const specs = extractSequenceSpecs(envEl);
    let slots = 4; // _count, _first, _last, _total
    for (const spec of specs) {
      if (spec.gens) slots += spec.gens.length;
      else slots += 1;
    }
    return slots;
  }

  /**
   * {@link writeFile}, as a promise.
   *
   * A config with a `type="http"` generator once had to be written here; the
   * synchronous writer now handles it, streaming the rows as the service
   * answers. Kept for callers written against the old rule.
   */
  public writeFileAsync(path: string): Promise<void> {
    return new Promise((resolve, reject) => {
      try {
        this.writeFile(path);
        resolve();
      } catch (err) {
        reject(err instanceof Error ? err : new Error(String(err)));
      }
    });
  }

  /**
   * Render and write the textual output to disk.
   *
   * This is the streaming variant — chunks are written as they're
   * produced, so peak memory stays bounded regardless of `count`. The
   * file extension is for the caller's convenience only; the output
   * format is determined by the DSL (see docs/vision/04-output-formats.md).
   */
  public writeFile(path: string): void {
    // A binary, typed container is chosen by the file extension: the columns
    // come from the named <data> in the block, so the same config yields text
    // or Parquet depending only on where you point the output.
    if (path.toLowerCase().endsWith('.parquet')) {
      // Chunk-by-chunk, like the text path: one row group is held at a time.
      writeParquetAtomicallySync(path, (write) => {
        for (const chunk of renderParquetChunks(this.tree, this.renderOptions())) {
          write(chunk);
        }
      });
      return;
    }
    // Synchronous file descriptor lets us stream chunks without
    // buffering the full output, while keeping the call itself
    // synchronous (the classic behaviour callers expect). We use the
    // synchronous `writeAllStringSync` rather than `createWriteStream` because
    // the latter flushes asynchronously — callers reading the file
    // right after `writeFile()` would race against the flush.
    //
    // Beside the destination and renamed over it at the end (see
    // `atomic-write.ts`): a run that stops partway leaves the previous file
    // exactly as it was, rather than truncated to what came before the error.
    writeAtomicallySync(path, (fd) => {
      // Batch cards into ~1 MB buffers before writing: one write per
      // card is one syscall per row (millions of them). Peak memory stays
      // bounded by the batch size, not the output length.
      let buf = '';
      for (const chunk of this.toIterator()) {
        buf += chunk;
        if (buf.length >= WRITE_BATCH_BYTES) {
          writeAllStringSync(fd, buf);
          buf = '';
        }
      }
      if (buf.length > 0) writeAllStringSync(fd, buf);
    });
  }

  /**
   * Stream the output in chunks. Each yielded string is either a
   * fixture block (before / after the main loop) or one full rendered
   * card. Memory stays bounded by the largest single card plus the
   * pre-materialised sequence registry — the whole output string is
   * never held at once.
   *
   * Concatenation of all yielded chunks equals `toString()` byte for
   * byte.
   */
  public *toIterator(): Generator<string, void, void> {
    yield* renderStream(this.tree, this.renderOptions());
  }

  /**
   * Return text output as a Node.js Readable stream.
   *
   * The stream is backed by a fresh `toIterator()` call, so every terminal
   * invocation remains deterministic and independent. This is the ergonomic
   * API for `tdc.toStream().pipe(fs.createWriteStream(...))`.
   */
  public toStream(): Readable {
    return Readable.from(this.toIterator(), { objectMode: false });
  }

  /**
   * Return generated rows as plain objects keyed by sequence name.
   *
   * This mode ignores <block>/<line>/<data> output wrappers. Simple
   * sequences become scalar properties, compound sequences become nested
   * objects, and parent-filtered rows use `undefined` for values that do
   * not apply to the current card.
   */
  public toArray(): TdcObjectRow[] {
    return materializeObjectRows(this.tree, this.renderOptions());
  }

  /**
   * Return the run as COLUMNS rather than rows.
   *
   * A column of numbers comes back as a `Float64Array`, everything else as a
   * plain array — the type says which, so a caller reading a numeric column
   * never has to check for a label hiding in it. Compound and pool sequences
   * contribute one key per field, spelled `Name.field`.
   *
   * Like `toArray()`, this ignores the <block>/<line>/<data> wrappers: it is the
   * generated data, not the file the data would have been written into.
   */
  public toColumns(): TdcColumns {
    return materializeColumns(this.tree, this.renderOptions());
  }

  /** Stream object rows one by one. */
  public *iterate(): Generator<TdcObjectRow, void, void> {
    yield* iterateObjectRows(this.tree, this.renderOptions());
  }

  /** Return one object row by zero-based index. */
  public getAt(index: number): TdcObjectRow {
    return getObjectRowAt(this.tree, index, this.renderOptions());
  }

  /**
   * Resolve the effective seed and report whether it was auto-generated.
   *
   * Priority: explicit `seed` option (CLI/API) → `<env seed="…">` in the
   * DSL → a freshly generated random seed. The result is cached so every
   * render terminal reuses it — this is what makes a seedless config
   * reproducible: the CLI prints the generated seed, and passing it back
   * as `--seed` reproduces the exact output.
   *
   * `generated` is true only in the third case (nothing was specified),
   * which is the signal the CLI uses to tell the user which seed to
   * record.
   */
  public seedInfo(): { readonly seed: string; readonly generated: boolean } {
    if (this.cachedSeed) return this.cachedSeed;
    const envEl = findEnv(this.tree);
    const given = this.options.seed ?? (envEl ? extractAttrs(envEl.attr())['seed'] : undefined);
    // An empty text names no seed, from either place.
    this.cachedSeed =
      given !== undefined && given !== ''
        ? { seed: given, generated: false }
        : { seed: String(Math.random()), generated: true };
    return this.cachedSeed;
  }

  private renderOptions(): {
    seed?: string;
    count?: number;
    locale?: string;
    defaultLocale?: string;
    now?: number;
    stream?: boolean;
    mode?: 'memory' | 'disk';
    engine?: 1 | 2 | 3;
    baseDir?: string;
    dataPaths?: readonly string[];
    source?: string;
    packs?: PackRegistry;
    onProgress?: (progress: {
      phase: 'uniq-scan' | 'uniq-sort' | 'uniq-repair' | 'render';
      done: number;
      total: number;
    }) => void;
    http?: HttpSession;
  } {
    const r: {
      seed?: string;
      count?: number;
      locale?: string;
      defaultLocale?: string;
      now?: number;
      stream?: boolean;
      mode?: 'memory' | 'disk';
      engine?: 1 | 2 | 3;
      baseDir?: string;
      dataPaths?: readonly string[];
      source?: string;
      packs?: PackRegistry;
      onProgress?: (progress: {
        phase: 'uniq-scan' | 'uniq-sort' | 'uniq-repair' | 'render';
        done: number;
        total: number;
      }) => void;
      onNote?: (message: string) => void;
      http?: HttpSession;
    } = {
      baseDir: this.baseDir,
      source: this.source,
      seed: this.seedInfo().seed,
      now: this.now,
      packs: this.packs,
    };
    if (this.options.count !== undefined) r.count = this.options.count;
    if (this.options.locale !== undefined) r.locale = this.options.locale;
    if (this.options.defaultLocale !== undefined) r.defaultLocale = this.options.defaultLocale;
    if (this.options.stream !== undefined) r.stream = this.options.stream;
    if (this.options.mode !== undefined) r.mode = this.options.mode;
    if (this.options.engine !== undefined) r.engine = this.options.engine;
    if (this.options.dataPaths !== undefined) r.dataPaths = this.options.dataPaths;
    if (this.options.onProgress !== undefined) r.onProgress = this.options.onProgress;
    if (this.options.onNote !== undefined) r.onNote = this.options.onNote;
    if (this.http !== undefined) r.http = this.http;
    return r;
  }
}

function resolveSource(options: TdcOptions): { readonly source: string; readonly baseDir: string } {
  if (options.configString !== undefined && options.configFile !== undefined) {
    throw new Error('TDC: pass either configString or configFile, not both');
  }
  if (options.configString !== undefined) {
    return {
      source: plainText(options.configString),
      baseDir: resolve(options.baseDir ?? process.cwd()),
    };
  }
  if (options.configFile !== undefined) {
    const file = resolve(options.configFile);
    return {
      source: plainText(readUtf8(file)),
      baseDir: resolve(options.baseDir ?? dirname(file)),
    };
  }
  throw new Error('TDC: either configString or configFile must be provided');
}

/**
 * The options, plus whatever the project's `tdcv2.config.json` cascade adds.
 *
 * `dataPaths` accumulate config-then-caller, so a folder named at the call site
 * shadows one written down for every run. `locale` from the cascade becomes the
 * DEFAULT, never an override: folding it into `locale` made a config that says
 * `local="ru"` produce English whenever a config file existed — which `init`
 * always writes — and a run that succeeds with the wrong data is worse than one
 * that fails.
 */
function withProjectConfig(options: TdcOptions, baseDir: string): TdcOptions {
  const cfg = loadConfig({ cwd: process.cwd(), searchFrom: baseDir });
  // `configuredDataPaths` in pack-roots.ts reads the same call; the public
  // `packRoots()` relies on the two agreeing.
  const paths = [...cfg.dataPaths, ...(options.dataPaths ?? [])];
  const merged: { -readonly [K in keyof TdcOptions]: TdcOptions[K] } = { ...options };
  if (paths.length > 0) merged.dataPaths = paths;
  if (merged.defaultLocale === undefined && cfg.locale !== undefined) {
    merged.defaultLocale = cfg.locale;
  }
  return merged;
}

/** Find the <env> element inside the document's <tdc> root, if any. */
/**
 * `batch=` of every `<gen type="http">` under `el`, wherever it sits — a
 * sequence, a field, a `<mix>` or `<switch>` case, an `if=` branch.
 */
function httpBatchSizes(el: OpenCloseElementContext | undefined): number[] {
  const out: number[] = [];
  const visit = (node: OpenCloseElementContext): void => {
    for (const child of contentElements(node.content())) {
      const k = elementKind(child);
      if (k === null || k.kind === 'data') continue;
      if (elementName(k.node) === 'gen') {
        const attrs = elementAttrs(k.node);
        if (attrs['type'] === 'http') out.push(httpBatchOf(attrs));
      }
      if (k.kind === 'open') visit(k.node);
    }
  };
  if (el !== undefined) visit(el);
  return out;
}

function lcm(a: number, b: number): number {
  let x = a;
  let y = b;
  while (y !== 0) [x, y] = [y, x % y];
  return (a / x) * b;
}

function findEnv(tree: DocumentContext): OpenCloseElementContext | undefined {
  for (const el of tree.element()) {
    const k = elementKind(el);
    if (k?.kind !== 'open') continue;
    if (elementName(k.node) !== 'tdc') continue;
    return findChildElement(k.node.content(), 'env');
  }
  return undefined;
}

/**
 * A Parquet file appears at `path` only when it is COMPLETE.
 *
 * The writer streams row groups and puts the footer last, so a run that stops
 * partway leaves a file with no footer — 200 KB that no reader can open:
 *
 *     tdcv2: column "n", row 65536: "65536" is out of range for uint16
 *     -rw-r--r--  200013  partial.parquet
 *     ArrowInvalid: Parquet magic bytes not found in footer
 *
 * and the typed-output page promises "TDC never writes a corrupt file — it stops
 * and says exactly where". The parallel writer was already safe, because it
 * assembles only after every worker has succeeded; this is the single-threaded
 * path catching up with it.
 *
 * The temporary sits BESIDE the destination so the rename is within one
 * filesystem, and therefore atomic. The same shape as `format -w`.
 */
function writeParquetAtomicallySync(
  path: string,
  produce: (write: (c: Uint8Array) => void) => void,
): void {
  writeAtomicallySync(path, (fd) => {
    produce((chunk) => {
      writeAllSync(fd, chunk);
    });
  });
}
