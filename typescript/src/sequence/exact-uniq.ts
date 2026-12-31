/**
 * Engine 3 — scalable uniqueness (detection + repair) via external memory.
 *
 * Engine 1 makes tuples unique with an O(N²) in-RAM swap-repair. Engine 3 does
 * the same job past RAM by sorting on disk. Stages:
 *   2. duplicate detection (findDuplicateGroups / countDuplicates)
 *   3. exact-% construction + verification (arrangeExactUniq): generate each
 *      column with EXACT percentages seekably (Feistel quota, O(1) memory),
 *      then verify uniqueness externally. No collisions → done (the common,
 *      ample-slack case) with byte-exact marginals.
 *   4. repair (repairExactUniq): when the tight construction DID collide, the
 *      collisions are FEW (birthday bound). Collect them + donor rows into a
 *      small pool, learn (one pass) which present tuples the pool could clash
 *      with, and rearrange the pool into distinct tuples avoiding those — all
 *      in RAM, preserving each column's multiset so marginals stay exact.
 *      Only a pathologically tight pool that can't be solved throws
 *      `ExactUniqRepairNeeded` (→ caller falls back to the in-memory engine).
 *
 * Assumes tuple keys contain no NUL byte (char code 0); the builder that forms
 * keys controls the join, so this holds.
 */

import { categoryAt, deckForWholeRun } from '../distribution/deck.js';

import { externalSort } from './external-sort.js';
import type { UniqArrangement } from './build.js';
import type { Sequence } from './types.js';
import { uniqUpperBound } from './uniq.js';
import type { RowAnswer, TakenRecords } from './uniq-blocks.js';
import { arrangeAcrossBlocks, arrangeEachBlock, type ArrangePool } from './uniq-pool.js';
import { redrawnCellAt, redrawRepeats, type UniqCells } from './uniq-redraw.js';
import {
  candidateGroups,
  FingerprintLedger,
  FingerprintWriter,
  fingerprintBucket,
  hash64,
  sortFingerprintFiles,
} from './fingerprint.js';
import { rmSync } from 'node:fs';
import { join as joinPath } from 'node:path';

import { makeScratchDir, removeScratchDir } from '../lib/scratch.js';

const SEP = String.fromCharCode(0); // NUL — cannot appear in a generated value
const JOIN = String.fromCharCode(1); // SOH — column separator inside a tuple key
// Row index is zero-padded to a fixed width so `key\0<paddedIndex>` sorts by
// (key, index) under plain BYTE comparison — no per-comparison parsing. NUL is
// the smallest byte, so it terminates the key correctly even for prefixes.
const INDEX_WIDTH = 16; // covers counts up to 10^16 (> JS safe integer range)
/**
 * How many colliding rows the bounded repair takes on, for a run of `count`.
 *
 * The old limit was a flat 20,000, written when the repair was quadratic in the
 * pool. It no longer is — the builder deals distinct values and the repair
 * rearranges what little is left; measured, 18,225 colliding rows out of
 * 97,005,710 were rearranged in ten seconds. What the flat limit actually did
 * at scale was worse than refusing: a 194-million-row run collided ~73,000
 * times, tripped the limit, and fell back to the in-memory engine — which
 * cannot hold 194 million rows and died half an hour later with nothing
 * written.
 *
 * Collisions grow as the SQUARE of the run (birthday), so the limit has to
 * grow with the run or every big run eventually trips it. A thousandth of the
 * rows keeps the repair pool — nine rows per collision, held as tuples — in
 * tens of megabytes at any size this engine reaches; the floor keeps small
 * runs as permissive as they were.
 */
function maxRepairRowsFor(count: number): number {
  return Math.max(20_000, Math.floor(count / 1000));
}

/**
 * How many colliding rows may be drawn again, for a run of `count`.
 *
 * A row drawn again (`uniq-redraw.ts`) costs a few draws and one number to remember, against the
 * nine rows held as tuples that a rearranged one needs.
 */
function maxRedrawnRowsFor(count: number): number {
  return Math.max(200_000, Math.floor(count / 50));
}

/**
 * Rows past which the in-memory engine is NOT a fallback.
 *
 * The catch-and-fall-back exists for small tight configs, where the whole
 * table in RAM genuinely can arrange what the bounded repair cannot. Past this
 * many rows the in-memory engine cannot hold the table at all — the fallback
 * would not fail fast, it would fail after half an hour of materialising, out
 * of memory, having written nothing. Refusing with a sentence is the honest
 * outcome. The number is conservative: engine 1 at this count already needs
 * gigabytes.
 */
export const IN_MEMORY_FALLBACK_MAX_ROWS = 20_000_000;

export interface DuplicateScanOptions {
  /** Records held in RAM per sort run (passed to externalSort). */
  readonly chunkSize?: number;
  /**
   * The colliding rows, already found somewhere else.
   *
   * A pile can be sorted and scanned by anything that can read a file — it
   * needs no config, no packs and no registry, only the records. So the piles
   * can be handed to threads that know nothing about the run, and what comes
   * back is this: the rows that have to move. Given it, the scan is skipped
   * altogether.
   *
   * Must be every excess row, sorted ascending — the same list the scan would
   * have produced, or the repair will move the wrong rows.
   */
  readonly knownExcess?: readonly number[];
  /**
   * Hunt duplicates by FINGERPRINT instead of by tuple text — Engine 5.
   *
   * The scan writes 13-byte records (64-bit hash + row index) into piles and
   * sorts numbers instead of strings; groups sharing a hash are candidates,
   * verified by recomputing the true tuples for those few rows. The sorted
   * piles then stay on disk and answer the repair's "is this tuple taken?" by
   * binary search — no in-memory structure over the run at all.
   *
   * The value is the number of piles. Absent or <2 leaves Engine 3's text
   * path in charge.
   */
  readonly fingerprintBuckets?: number;
  /**
   * Sorted fingerprint pile files computed elsewhere (the parallel
   * coordinator), pile order. With `knownExcess` this skips the scan entirely
   * and goes straight to the arrangement, reading nothing but these.
   */
  readonly fingerprintFiles?: readonly string[];
  /** Called as the scan and the pile sort advance — the uniq half of `RenderProgress`. */
  readonly onProgress?: (progress: {
    phase: 'uniq-scan' | 'uniq-sort' | 'uniq-repair' | 'render';
    done: number;
    total: number;
  }) => void;
}

/** A row and the key of its tuple (the concatenation of its uniq'd columns). */
export interface KeyedRow {
  readonly index: number;
  readonly key: string;
}

/**
 * Stream groups of row indices whose tuple key is identical — size ≥ 2, i.e.
 * exactly the collisions to repair. Input `(index, key)` in any order; scales
 * past RAM via external sort. Groups come in sorted-key order, indices within a
 * group ascending (deterministic).
 */
export function* findDuplicateGroups(
  rows: Iterable<KeyedRow>,
  options: DuplicateScanOptions = {},
): Generator<readonly number[], void, void> {
  let currentKey: string | undefined;
  let group: number[] = [];

  // No custom comparator — the padded encoding sorts correctly byte-wise, which
  // is far cheaper than parsing each record on every comparison.
  for (const record of externalSort(encode(rows), {
    chunkSize: options.chunkSize,
  })) {
    const split = record.lastIndexOf(SEP);
    const key = record.slice(0, split);
    const index = Number(record.slice(split + 1)); // leading zeros are ignored
    if (key !== currentKey) {
      if (group.length >= 2) yield group;
      group = [];
      currentKey = key;
    }
    group.push(index);
  }
  if (group.length >= 2) yield group;
}

/** Total DUPLICATE rows (rows beyond the first in each colliding group). */
export function countDuplicates(
  rows: Iterable<KeyedRow>,
  options: DuplicateScanOptions = {},
): number {
  let extra = 0;
  for (const group of findDuplicateGroups(rows, options)) extra += group.length - 1;
  return extra;
}

function* encode(rows: Iterable<KeyedRow>): Generator<string> {
  for (const { index, key } of rows) {
    yield `${key}${SEP}${String(index).padStart(INDEX_WIDTH, '0')}`;
  }
}

// ---------------------------------------------------------------------------
// Stage 3 — exact-% construction + verification
// ---------------------------------------------------------------------------

/** One uniq column: registry id, its value pool, and the weights of its deck. */
export interface ExactUniqField {
  readonly id: string;
  readonly values: readonly string[];
  readonly weights: readonly number[];
}

/**
 * Signals that the exact-% construction collided AND the bounded-memory repair
 * couldn't place every row (a pathologically tight pool).
 *
 * A caller that CHOSE a bounded-memory engine for the user catches this and
 * falls back to the in-memory engine, which has the whole table to work with.
 * A caller the user forced into stream mode lets it through instead: loading
 * the whole table is the one thing that user asked not to happen, so the text
 * says what to change rather than claiming a fallback happened.
 */
/**
 * A refusal's message with its "— and therefore…" tail cut off.
 *
 * The messages here are written in two halves: WHAT could not be done, an em
 * dash, then what the caller may do about it. A caller that has a better second
 * half — it knows the row count, or that the engine was named — keeps the first
 * and writes its own.
 *
 * Read by hand rather than with `/ — .*$/`. That regex has to try `.*$` again
 * at every place ` — ` could start, which is quadratic in the length of a
 * message whose middle is a value out of someone's config. CodeQL called it
 * three times over, and it was the same expression copied three times, so it
 * lives here once.
 */
export function withoutTail(message: string): string {
  const dash = message.indexOf(' \u2014 ');
  return dash < 0 ? message : message.slice(0, dash);
}

export class ExactUniqRepairNeeded extends Error {
  constructor(
    readonly collisions: number,
    label: string,
    /**
     * The count is a floor, not a total — say so rather than round it down.
     *
     * The scan that finds repeats stops as soon as it is past the cap, because
     * nothing it could find afterwards changes the answer. What it gives up is
     * the exact figure, and a number that is quietly 20,001 where the truth is
     * 1,618,803 is worse than no number: it invites someone to widen a column
     * by a little.
     */
    atLeast = false,
  ) {
    const rows = atLeast ? `more than ${String(collisions)} rows` : `${String(collisions)} row(s)`;
    super(
      `uniq ${label} is too tight to repair without holding the whole table ` +
        `(${rows} couldn't be placed) — run without mode="stream" ` +
        `so the in-memory engine can arrange it.`,
    );
    this.name = 'ExactUniqRepairNeeded';
  }
}

/**
 * Build seekable resolvers for the uniq columns — each dealt from a whole-run
 * deck, as the in-memory engine deals the same column — and VERIFY the tuples are
 * unique (externally, bounded memory). On success returns the resolvers — O(1)
 * memory, each column's shares exact over the run, verified distinct. Throws a
 * feasibility error if `count` exceeds the provable capacity, or
 * `ExactUniqRepairNeeded` if construction collides (tight config).
 */
export function arrangeExactUniq(
  fields: readonly ExactUniqField[],
  count: number,
  seed: string,
  label: string,
  options: DuplicateScanOptions = {},
): Record<string, Sequence> {
  // Whole-run, as every column of a uniq is dealt (see `deckForWholeRun`): each
  // share exact over the run, the same columns the in-memory engine builds.
  const decks = fields.map((f) => deckForWholeRun(count, f.weights, seed, f.id));
  const columnCounts = decks.map((deck) => deck.q);
  const upper = uniqUpperBound(columnCounts);
  if (count > upper) {
    throw new Error(
      `uniq ${label} is infeasible — its data supports at most ${String(upper)} distinct ` +
        `rows, but ${String(count)} were requested. Widen a column's values or lower count.`,
    );
  }

  const resolvers = fields.map((f, j) => {
    const deck = decks[j];
    return {
      id: f.id,
      resolve: (i: number): string => (deck ? (f.values[categoryAt(deck, i)] ?? '') : ''),
    };
  });

  const registryOf = (rs: readonly UniqResolver[]): Record<string, Sequence> => {
    const out: Record<string, Sequence> = {};
    for (const r of rs) out[r.id] = { name: r.id, values: [], resolve: r.resolve };
    return out;
  };

  // Fast path: if any column is INJECTIVE (each value used at most once), the
  // tuple is unique by that column alone — no need to verify O(N log N).
  if (columnCounts.some((counts) => counts.every((c) => c <= 1))) {
    return registryOf(resolvers);
  }

  // Otherwise verify uniqueness; a tight construction that collided is repaired
  // (stage 4). Both bounded-memory.
  return repairExactUniq(resolvers, count, label, options);
}

/** A uniq column resolver: its registry id and its exact-% value(i). */
export interface UniqResolver {
  readonly id: string;
  readonly resolve: (i: number) => string;
}

/**
 * Compute rows `[from, to)` and route each tuple's fingerprint straight into
 * its pile file.
 *
 * The unit a scan thread runs: each thread takes a contiguous range and writes
 * `buckets` files, and pile `b`'s records end up spread over the threads' b-th
 * files — regrouping them is a rearrangement of paths, no bytes move. Returns
 * one path per pile, in pile order.
 */
export function writeFingerprintPiles(
  resolvers: readonly UniqResolver[],
  from: number,
  to: number,
  dir: string,
  prefix: string,
  buckets: number,
  onProgress?: (progress: {
    phase: 'uniq-scan' | 'uniq-sort' | 'uniq-repair' | 'render';
    done: number;
    total: number;
  }) => void,
): string[] {
  const paths: string[] = [];
  const writers: FingerprintWriter[] = [];
  for (let b = 0; b < buckets; b++) {
    const path = joinPath(dir, `${prefix}-${String(b)}`);
    paths.push(path);
    writers.push(new FingerprintWriter(path));
  }
  try {
    // About one report per half-percent of the range.
    const reportEvery = Math.max(1, Math.floor((to - from) / 200));
    for (let i = from; i < to; i++) {
      if (onProgress && (i - from) % reportEvery === 0) {
        onProgress({ phase: 'uniq-scan', done: i - from, total: to - from });
      }
      const { hi, lo } = hash64(tupleKeyAt(resolvers, i));
      writers[fingerprintBucket(hi, buckets)]?.write(hi, lo, i);
    }
  } finally {
    for (const w of writers) w.close();
  }
  return paths;
}

/** What the fingerprint path knows: the sorted piles and the verified excess. */
interface FingerprintScan {
  readonly sorted: readonly string[];
  readonly excess: readonly number[];
  /** True when the verify stopped at the cap, so `excess` is a floor. */
  readonly partial?: boolean;
}

/**
 * Run — or accept — the fingerprint scan. Undefined means the text machinery
 * stays in charge.
 *
 * Handed files and a known excess (the parallel coordinator's case), nothing
 * is computed here at all. Otherwise every row's tuple is hashed into 13-byte
 * records routed straight to pile files, each pile is sorted as packed
 * integers, and the groups that share a hash become candidates.
 *
 * Candidates are then VERIFIED: the true tuples for those few rows are
 * recomputed and only genuine repeats survive. That is what makes the excess
 * exact — the same rows the text sort would have named — while a 64-bit
 * collision between different tuples costs one wasted recomputation and
 * nothing else.
 */
function resolveFingerprints(
  resolvers: readonly UniqResolver[],
  count: number,
  options: DuplicateScanOptions,
  // Past the cap the caller refuses whatever the exact figure is, so the verify
  // is told where the answer stops mattering.
  stopAfter: number,
  /** Makes the folder for the piles this call writes; the caller removes it. */
  ownDir: () => string,
  report?: RepairReport,
): FingerprintScan | undefined {
  if (
    options.fingerprintFiles !== undefined &&
    options.fingerprintFiles.length > 0 &&
    options.knownExcess !== undefined
  ) {
    return { sorted: options.fingerprintFiles, excess: options.knownExcess };
  }

  const buckets = options.fingerprintBuckets ?? 1;
  if (buckets < 2) return undefined;

  const dir = ownDir();
  const rawPaths = writeFingerprintPiles(
    resolvers,
    0,
    count,
    dir,
    'raw',
    buckets,
    options.onProgress,
  );

  // Sort each pile and collect the candidate groups.
  const sorted: string[] = [];
  const candidates: (readonly number[])[] = [];
  for (let b = 0; b < buckets; b++) {
    options.onProgress?.({ phase: 'uniq-sort', done: b, total: buckets });
    const out = joinPath(dir, `sorted-${String(b)}`);
    sortFingerprintFiles([rawPaths[b] ?? ''], out, dir);
    rmSync(rawPaths[b] ?? '', { force: true });
    sorted.push(out);
    for (const group of candidateGroups(out)) candidates.push(group);
  }

  const excess = verifyCandidates(resolvers, candidates, report, stopAfter);
  return { sorted, excess, partial: excess.length > stopAfter };
}

/**
 * Keep only the rows whose tuples GENUINELY repeat, lowest row of each group
 * spared — exactly the rule the text scan applies.
 */
/**
 * One rising scale for the whole `uniq-repair` phase.
 *
 * The repair is several steps with different units: candidate groups to check
 * here, pool rows to prepare there, then a deal repeated per sweep. Reported
 * straight, each step would restart the counter at zero, and a bar drawn from
 * the phase would jump backwards every time one ended — which reads as a bug,
 * not as progress.
 *
 * So the steps are added up. Each declares its size, the phase's total grows
 * to hold it, and `done` only ever rises. The total is not known in advance
 * and is not meant to be: it is what has been taken on so far.
 */
export interface RepairReport {
  /** Take on a step of `size` units. Ends the previous one. */
  step(size: number): void;
  /** `done` units into the current step. */
  at(done: number): void;
  /** Close the phase full, so a watcher sees it end rather than stall. */
  finish(): void;
}

export function repairReport(
  onProgress?: (progress: {
    phase: 'uniq-scan' | 'uniq-sort' | 'uniq-repair' | 'render';
    done: number;
    total: number;
  }) => void,
): RepairReport {
  let base = 0;
  let size = 0;
  const emit = (done: number): void => {
    onProgress?.({ phase: 'uniq-repair', done, total: base + size });
  };
  return {
    step(next: number): void {
      base += size;
      size = next;
      emit(base);
    },
    at(done: number): void {
      emit(base + done);
    },
    finish(): void {
      emit(base + size);
    },
  };
}

export function verifyCandidates(
  resolvers: readonly UniqResolver[],
  candidates: readonly (readonly number[])[],
  report?: RepairReport,
  /**
   * Stop once the excess is past this, because the answer cannot change.
   *
   * Above the repair cap the run falls back to the in-memory engine whatever
   * the exact figure is, and finding it out costs a tuple recomputed per row
   * for every remaining candidate group: measured on a config that misses the
   * cap by two orders of magnitude — 1,618,803 rows against 20,000 — that was
   * 1,298,015 groups and 37 seconds, spent to learn something already known
   * after the first twenty thousand.
   */
  stopAfter?: number,
): number[] {
  const excess: number[] = [];
  /*
   * Reported, because this is where a large run goes quiet.
   *
   * Every candidate group is a set of rows sharing a 64-bit hash, and each one
   * costs a tuple recomputed per row to tell a real duplicate from a hash
   * collision. Measured at 6,000,000 rows it is tens of seconds — between the
   * last `uniq-sort` and the first `render`, saying nothing.
   */
  report?.step(candidates.length);
  const reportEvery = Math.max(1, Math.floor(candidates.length / 200));
  let done = 0;
  for (const group of candidates) {
    if (done % reportEvery === 0) report?.at(done);
    done += 1;
    const byKey = new Map<string, number[]>();
    for (const row of group) {
      const key = tupleKeyAt(resolvers, row);
      const held = byKey.get(key);
      if (held) held.push(row);
      else byKey.set(key, [row]);
    }
    for (const rows of byKey.values()) {
      if (rows.length < 2) continue; // a hash collision, not a duplicate
      rows.sort((a, b) => a - b);
      for (let m = 1; m < rows.length; m++) {
        const row = rows[m];
        if (row !== undefined) excess.push(row);
      }
    }
    if (stopAfter !== undefined && excess.length > stopAfter) break;
  }
  excess.sort((a, b) => a - b);
  return excess;
}

export function tupleKeyAt(resolvers: readonly UniqResolver[], i: number): string {
  let key = '';
  for (let r = 0; r < resolvers.length; r++) {
    if (r > 0) key += JOIN;
    key += resolvers[r]?.resolve(i) ?? '';
  }
  return key;
}

/**
 * Verify uniqueness and, if the exact-% construction left collisions, repair
 * them while preserving each column's multiset (so marginals stay exact).
 *
 * The collisions are FEW (birthday bound: capacity ≫ count² → none; between
 * count and count² → ~count²/2·capacity). So:
 *   1. dedup (external) → the "excess" rows that must move (small).
 *   2. one pass over all rows → the present tuples that lie inside the excess
 *      rows' value space (the only tuples a repaired row could clash with; small).
 *   3. re-arrange the excess rows' freed values into DISTINCT tuples that avoid
 *      those present ones — all in RAM. An override map (small) layers over the
 *      seekable resolvers.
 * If the tiny sub-problem can't be solved (pathologically tight), throw
 * `ExactUniqRepairNeeded` so the caller falls back to the in-memory engine.
 */
export function repairExactUniq(
  resolvers: readonly UniqResolver[],
  count: number,
  label: string,
  options: DuplicateScanOptions = {},
  /**
   * Rows that may trade values with each other, named by a key per row.
   *
   * A `<switch>` member draws from a different list depending on another
   * column, so a male row's first name is not a value a female row may hold.
   * The repair rearranges values among pool rows, and without this it would
   * happily put `Megan` on a `Male` row: the tuple stays unique and the record
   * stops making sense. With it, the pool is arranged one block at a time and
   * donors come from the row's own block.
   *
   * Absent means one block holding everything, which is the ordinary case.
   */
  blockOf?: BlockOfRow,
  /**
   * How the answer travels between threads.
   *
   * The analysis is the expensive half of a uniq run and it is a function of
   * the config and the seed alone, so it is worth doing ONCE. `onComputed`
   * hands the result out; `preset` hands it back in, and a caller holding one
   * skips the analysis entirely. That is what lets several threads render
   * different row ranges of the same uniq config: one thread works out which
   * rows move where, the rest are told.
   *
   * The result is small — only the rows that actually moved, a few thousand on
   * a run of a hundred million — so it crosses a thread boundary cheaply.
   */
  plan?: {
    readonly preset?: UniqArrangement | undefined;
    readonly onComputed?: ((arrangement: UniqArrangement) => void) | undefined;
  },
  /** With `blockOf`: for each column, what two rows of different blocks must agree on to trade it. */
  each?: readonly (RowAnswer | undefined)[],
  /** The cells of the columns, by row, when some may be drawn again; then only the others move. */
  cells?: UniqCells,
): Record<string, Sequence> {
  if (plan?.preset !== undefined) {
    const { drawn, moved } = plan.preset;
    return applyOverride(redrawnResolvers(resolvers, cells, byRow(drawn)), byRow(moved));
  }

  const tuples = function* (): Generator<KeyedRow> {
    for (let i = 0; i < count; i++) yield { index: i, key: tupleKeyAt(resolvers, i) };
  };

  /*
   * 1. Excess rows: keep the lowest index of each duplicate group, move the
   *    rest — and keep every tuple the scan computed, written down as it goes.
   *
   * Step 2 below needs a second look at all of them. Deriving them again is a
   * second full pass over the run, which is not a detail: measured on
   * 97,000,000 rows it was 18 minutes on top of the 23 the scan took. Writing
   * them down costs one sequential file and reads back in seconds.
   *
   * The file is only worth its own existence on a run big enough to have gone
   * to disk anyway. Small runs skip it and step 2 derives the values as before,
   * which is also what keeps their arrangement exactly what it was.
   */
  // One scale for every step of the repair, so the phase only ever rises.
  const report = repairReport(options.onProgress);

  /*
   * Engine 5's carrier: fingerprints instead of tuple text.
   *
   * `fingerprint` collects everything the fingerprint path knows — the sorted
   * pile files, their temp home if this call created them, and the verified
   * excess. When it is set, the small-run text machinery below is BYPASSED
   * wholesale: excess is already exact, and the sorted
   * piles answer the repair's membership question by binary search.
   */
  const cap = maxRepairRowsFor(count);
  const drawnCap = cells === undefined ? cap : maxRedrawnRowsFor(count);
  /*
   * The fingerprint files are the LEDGER the arrangement queries, so they stay
   * until it is worked out, and go on every way out of here, an error included.
   * Only the piles this call wrote: the ones handed in from outside are the
   * coordinator's to remove.
   */
  let own: string | undefined;
  const ownDir = (): string => (own = makeScratchDir('tdc-fp-'));
  try {
    const fingerprint = resolveFingerprints(resolvers, count, options, drawnCap, ownDir, report);

    /*
     * Copied with a loop, not with a spread.
     *
     * `push(...excess)` passes every element as an ARGUMENT, and a config that
     * collides heavily produces hundreds of thousands of them — enough to
     * overflow the call stack before the cap below ever gets to refuse it. Found
     * by a 1,200,000-row config with 200,000 expected collisions: "Maximum call
     * stack size exceeded" instead of the refusal it had earned.
     */
    const repeated: number[] = [];
    const found = fingerprint?.excess ?? options.knownExcess;
    if (found !== undefined) {
      for (const row of found) repeated.push(row);
    } else {
      for (const group of findDuplicateGroups(tuples(), options)) {
        for (let m = 1; m < group.length; m++) {
          const idx = group[m];
          if (idx !== undefined) repeated.push(idx);
        }
      }
    }

    const k = resolvers.length;

    if (repeated.length === 0) {
      plan?.onComputed?.({ drawn: {}, moved: {} }); // nothing moved, and the other threads need to know that
      const clean: Record<string, Sequence> = {};
      for (const r of resolvers) clean[r.id] = { name: r.id, values: [], resolve: r.resolve };
      return clean;
    }
    // Collisions grow as the square of the run; the cap grows with the run too.
    // Tripping it on a run small enough for the in-memory engine falls back
    // there; past that the caller refuses honestly (see exact-disk.ts).
    if (repeated.length > drawnCap) {
      // The fingerprint path stops counting once it is past the cap, so the figure
      // it hands over is a floor. Said as a floor; everywhere else it is exact.
      const partial = fingerprint?.partial === true;
      throw new ExactUniqRepairNeeded(partial ? drawnCap : repeated.length, label, partial);
    }
    repeated.sort((a, b) => a - b);

    /*
     * 2. A row with a cell that may be drawn again needs no other row: its record is asked for until
     *    it is new, which is told by the records as they were drawn — the fingerprints on a large run.
     */
    let original: FingerprintLedger | undefined;
    const records = (): TakenRecords => {
      if (fingerprint !== undefined) {
        return (original = new FingerprintLedger(fingerprint.sorted, new Set()));
      }
      const all = new Set<string>();
      for (const { key } of tuples()) all.add(key);
      return all;
    };
    const { drawn, left, tight } =
      cells === undefined
        ? { drawn: new Map<number, number>(), left: repeated, tight: false }
        : redrawRepeats(repeated, resolvers.length, cells, records);
    original?.close();
    const settled = redrawnResolvers(resolvers, cells, drawn);
    const excess = left;
    if (tight || excess.length > cap) {
      throw new ExactUniqRepairNeeded(excess.length, label);
    }
    const done = (override: ReadonlyMap<number, readonly string[]>): Record<string, Sequence> => {
      report.finish();
      plan?.onComputed?.({
        drawn: Object.fromEntries(drawn),
        moved: Object.fromEntries(override),
      });
      return applyOverride(settled, override);
    };
    if (excess.length === 0) return done(new Map());

    // 3. The excess rows alone often lack the value diversity to move (e.g. a
    // single duplicate can only re-form its own tuple). So build a REPAIR POOL =
    // excess rows + donor rows sampled evenly across the dataset. Rearranging the
    // whole pool (preserving its multiset) gives room to place everything, and
    // the global marginals stay exact because only pool rows move among pool
    // values. Pool stays small (collisions are few).
    const donorTarget = Math.min(count - excess.length, 8 * excess.length + 24);
    const poolSet = new Set(excess);
    if (donorTarget > 0) {
      if (blockOf === undefined) {
        const stride = Math.max(1, Math.floor(count / donorTarget));
        for (let i = 0; i < count && poolSet.size - excess.length < donorTarget; i += stride) {
          poolSet.add(i);
        }
      } else {
        // Donors have to come from the row's OWN block, or they bring values it
        // is not allowed to hold. Wanted per block, in proportion to how many
        // rows of that block need moving.
        const wanted = new Map<string, number>();
        for (const row of excess) {
          const block = blockOf(row);
          wanted.set(block, (wanted.get(block) ?? 0) + 8);
        }
        for (const block of wanted.keys()) wanted.set(block, (wanted.get(block) ?? 0) + 24);
        const stride = Math.max(1, Math.floor(count / Math.max(1, donorTarget)));
        for (let i = 0; i < count; i += stride) {
          if (poolSet.has(i)) continue;
          const block = blockOf(i);
          const left = wanted.get(block);
          if (left === undefined || left <= 0) continue;
          wanted.set(block, left - 1);
          poolSet.add(i);
        }
      }
    }

    // Settle one pool: the new values of its rows, or null when no arrangement was found.
    const settle = (rows: Set<number>, arrange: ArrangePool): Map<number, string[]> | null => {
      const pool = [...rows].sort((a, b) => a - b);
      const poolSet = rows;

      /*
       * Pool value space + the present NON-pool tuples that lie entirely within it
       * (the only tuples a rearranged pool row could clash with).
       *
       * This walks the whole run, so it is the one part of the repair whose size
       * follows the DATASET rather than the collisions — and on a large run it was
       * the part that died. Below the fingerprint threshold the set stays exact
       * and small; above it the fingerprint ledger answers from disk instead.
       */
      /*
       * From here to the first `render` is the repair, and on a large run it is most
       * of the wall clock: measured at 6,000,000 rows, the scan took 13 s, sorting
       * the piles 2 s, and everything below 56 s. It used to report nothing at all.
       */
      report.step(pool.length);
      const poolColumns = settled.map((r) => pool.map((i) => r.resolve(i)));
      const poolSpace = poolColumns.map((col) => new Set(col));
      const inPoolSpace = (values: readonly string[]): boolean => {
        for (let j = 0; j < k; j++) {
          if (!poolSpace[j]?.has(values[j] ?? '')) return false;
        }
        return true;
      };

      /*
       * The membership question, answered one of two ways.
       *
       * Small run (no fingerprint piles): derive every row's tuple once more and
       * hold the in-space ones in a plain exact set — affordable below a million
       * rows, and what keeps every existing small-config byte where it was.
       *
       * Large run: no structure at all. The sorted fingerprint piles on disk ARE
       * the ledger, a query is a binary search of ~25 record-sized reads, and the
       * answers are exact — with one one-sided caveat: a 64-bit collision can call
       * a free tuple taken (the repair picks another), never a taken one free.
       */
      let forbidden: TakenRecords;
      let ledger: FingerprintLedger | undefined;
      if (fingerprint !== undefined) {
        // A row drawn again left the record its fingerprint was taken of, and holds another.
        const sorted = new FingerprintLedger(
          fingerprint.sorted,
          new Set([...poolSet, ...drawn.keys()]),
        );
        const again = new Set<string>();
        for (const i of drawn.keys()) if (!poolSet.has(i)) again.add(tupleKeyAt(settled, i));
        ledger = sorted;
        forbidden = { has: (key) => again.has(key) || sorted.has(key) };
      } else {
        const seen = new Set<string>();
        for (let i = 0; i < count; i++) {
          if (poolSet.has(i)) continue; // pool rows are being reassigned
          const values: string[] = [];
          for (let j = 0; j < k; j++) values.push(settled[j]?.resolve(i) ?? '');
          if (inPoolSpace(values)) seen.add(values.join(JOIN));
        }
        forbidden = seen;
      }

      // 4. Arrange the pool's values into distinct tuples avoiding the present ones.
      const arranged = arrange(poolColumns, { rows: pool, blockOf }, forbidden, report);
      ledger?.close();
      return arranged && new Map(pool.map((row, m) => [row, arranged.map((col) => col[m] ?? '')]));
    };

    let override = settle(poolSet, arrangeEachBlock);
    if (override === null && blockOf !== undefined && each !== undefined) {
      // The rows of a block have nothing left to trade, and a column may ask less than the block does:
      // its value may come from any row of its class. Every row is looked at when the even walk does not meet enough of them: the children
      // of one parent value can be a few rows of thousands.
      const stride = Math.max(1, Math.floor(count / Math.max(1, donorTarget)));
      let left = donorTarget;
      for (let first = 0; first < stride && left > 0; first++) {
        for (let i = first; i < count && left > 0; i += stride) {
          if (poolSet.has(i) || blockOf(i) === OUTSIDE_BLOCK) continue;
          poolSet.add(i);
          left--;
        }
      }
      override = settle(poolSet, arrangeAcrossBlocks(each));
    }
    if (override === null) {
      throw new ExactUniqRepairNeeded(excess.length, label);
    }

    return done(override);
  } finally {
    if (own !== undefined) removeScratchDir(own);
  }
}

/** Names the block of a row — see `repairExactUniq`. */
export type BlockOfRow = (row: number) => string;

/** The block of the rows that are not in the group at all: they give nothing and take nothing. */
export const OUTSIDE_BLOCK = '\u0000';

/** What an arrangement says of its rows, by row number again. */
function byRow<T>(said: Readonly<Record<string, T>>): Map<number, T> {
  return new Map(Object.entries(said).map(([row, value]) => [Number(row), value]));
}

/** The columns with the free cells of some rows drawn again, each row on its attempt. */
function redrawnResolvers(
  resolvers: readonly UniqResolver[],
  cells: UniqCells | undefined,
  drawn: ReadonlyMap<number, number>,
): readonly UniqResolver[] {
  if (cells === undefined || drawn.size === 0) return resolvers;
  return resolvers.map(({ id, resolve }, m) => ({
    id,
    resolve: (i) => redrawnCellAt(cells, m, drawn, i)?.value ?? resolve(i),
  }));
}

/**
 * Sequences that answer from the override where there is one and from the
 * original resolver everywhere else — which is all a repaired uniq column IS.
 */
function applyOverride(
  resolvers: readonly UniqResolver[],
  override: ReadonlyMap<number, readonly string[]>,
): Record<string, Sequence> {
  const out: Record<string, Sequence> = {};
  resolvers.forEach((r, j) => {
    out[r.id] = {
      name: r.id,
      values: [],
      resolve: (i: number): string => {
        const ov = override.get(i);
        return ov ? (ov[j] ?? '') : r.resolve(i);
      },
    };
  });
  return out;
}
