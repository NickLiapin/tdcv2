/**
 * Arranging the repair pool of `repairExactUniq`: the few rows taken out of a run so that no two
 * records of it are the same.
 *
 * The rows of one block may trade every value and are arranged by themselves. That is not enough
 * when the blocks are small. A line of a file linked by `row=` stands on a handful of rows, and a
 * handful of rows has no value to spare — while the column beside it, which nothing binds, may take
 * one from any row of the run. So a pool that cannot be settled block by block is settled a second
 * time, wider, by the rule of the in-memory engine: each column trades within its own class
 * (`uniq-blocks.ts`).
 */

import type { RepairReport } from './exact-uniq.js';
import { arrangeUnique } from './uniq.js';
import { arrangeInBlocks, blocksBy, type RowAnswer } from './uniq-blocks.js';

const JOIN = String.fromCharCode(1); // SOH — column separator inside a tuple key

/** The records of the run that stand outside the pool, asked by key. */
export interface TakenRecords {
  has(key: string): boolean;
}

/** The rows of the pool, and the block of each when there are blocks. */
export interface PoolRows {
  readonly rows: readonly number[];
  readonly blockOf: ((row: number) => string) | undefined;
}

/** The pool's columns with their values moved, or null when they do not come out distinct. */
export type ArrangePool = (
  columns: readonly (readonly string[])[],
  pool: PoolRows,
  taken: TakenRecords,
  report: RepairReport,
) => string[][] | null;

/** One block at a time: values only ever move among rows that were allowed to hold them. */
export const arrangeEachBlock: ArrangePool = (columns, { rows, blockOf }, taken, report) => {
  const { blocks } = blocksBy(rows, blockOf, []);
  const out = columns.map((column) => [...column]);
  // What the blocks before it were given is taken too: two blocks can hold the same values, and
  // arranged without a word of each other they handed out one record twice.
  const placed = new Set<string>();
  const used = { has: (key: string): boolean => taken.has(key) || placed.has(key) };
  for (const positions of blocks) {
    const cells = columns.map((col) => positions.map((m) => col[m] ?? ''));
    const arranged = arrangeAvoiding(cells, used, positions.length, report);
    if (arranged === null) return null;
    positions.forEach((m, at) => {
      arranged.forEach((col, c) => {
        const column = out[c];
        if (column) column[m] = col[at] ?? '';
      });
      if (blocks.length > 1) placed.add(arranged.map((col) => col[at] ?? '').join(JOIN));
    });
  }
  return out;
};

/** All blocks together, each column trading between the rows that agree on what it answers to. */
export function arrangeAcrossBlocks(each: readonly (RowAnswer | undefined)[]): ArrangePool {
  return (columns, { rows, blockOf }, taken, report) => {
    const cut = blocksBy(rows, blockOf, each);
    const start = arrangeInBlocks(columns, cut).columns;
    if (start.length === 0) return null;
    const blockAt: number[] = [];
    cut.blocks.forEach((positions, b) => {
      for (const m of positions) blockAt[m] = b;
    });
    const classAt = (col: number, m: number): number | undefined =>
      cut.classes[col]?.[blockAt[m] ?? 0];
    return arrangeAvoiding(columns, taken, rows.length, report, {
      start,
      mayTrade: (col, i, j) => classAt(col, i) === classAt(col, j),
    });
  };
}

/**
 * Rearrange each column (a permutation of its freed multiset) so the E tuples
 * are distinct AND none is in `forbidden`. Small E → an O(E²) swap repair on
 * top of `arrangeUnique`. Returns the arranged columns, or null if it can't.
 *
 * `within` is for rows of several blocks: what to start from, and which cells two rows may trade.
 */
export function arrangeAvoiding(
  columns: readonly (readonly string[])[],
  // Only ever asked, never added to — so anything that can answer will do, and
  // a plain Set still satisfies it.
  forbidden: { has(key: string): boolean },
  size: number,
  report?: RepairReport,
  within?: {
    readonly start: readonly (readonly string[])[];
    readonly mayTrade: (col: number, i: number, j: number) => boolean;
  },
): string[][] | null {
  const k = columns.length;
  if (size === 0 || k === 0) return columns.map((c) => [...c]);

  // Said BEFORE the first deal, not after it. `arrangeUnique` below is itself
  // seconds of work on a large pool, and a watcher that only heard from the
  // sweep loop would sit on a stale `uniq-sort` throughout it — the phase name
  // is the part that answers "what is it doing", and it costs one report.
  report?.step(size);
  const arr = within?.start ?? arrangeUnique(columns).columns; // distinct among themselves
  const rows: string[][] = Array.from({ length: size }, (_, i) => arr.map((c) => c[i] ?? ''));
  const keyOf = (row: readonly string[]): string => row.join(JOIN);

  /*
   * The pass that costs the most, and used to say nothing at all.
   *
   * It USED to be most of the run: measured on 6,000,000 rows over 900,000,000
   * possible pairs it took 50 to 62 s of 88 to 99, more than the other three
   * phases together, and said nothing at all while it did. Anyone watching had
   * a minute of a file that did not move and no way to tell a long repair from
   * a hung process. Since the deal draws from a heap instead of re-sorting the
   * value pool per group it is 7 s of 40 — the reporting is what is left, and
   * it is worth keeping: the pool grows with the collisions, not with `count`,
   * so a tight enough config can still spend real time in here.
   *
   * Measure this on a run that STAYS INSIDE the repair cap. A denser config
   * throws `ExactUniqRepairNeeded` and falls back to the in-memory engine, and
   * the seconds it spent here are then seconds of work thrown away — timing
   * that run measures the fallback, not this.
   *
   * Reported per row of the pool rather than per sweep: a sweep is quadratic in
   * the pool, so on a large one there may only ever be a single sweep and a
   * per-sweep report would fire once.
   */
  const reportEvery = Math.max(1, Math.floor(size / 200));
  for (let sweep = 0; sweep < 32; sweep++) {
    // Each sweep is another `size` units taken on, so the scale grows with the
    // work instead of the counter restarting inside the phase.
    if (sweep > 0) report?.step(size);
    const counts = new Map<string, number>();
    for (const row of rows) counts.set(keyOf(row), (counts.get(keyOf(row)) ?? 0) + 1);
    const bad = (key: string): boolean => (counts.get(key) ?? 0) > 1 || forbidden.has(key);

    let improved = false;
    for (let i = 0; i < size; i++) {
      if (i % reportEvery === 0) report?.at(i);
      const ri = rows[i];
      if (!ri) continue;
      // `ri` is fixed for the whole partner scan below, so its key and its
      // verdict are computed once. They used to be rebuilt — a `join` over
      // every column — on every candidate partner.
      const kri = keyOf(ri);
      if (!bad(kri)) continue;
      let done = false;
      for (let col = 0; col < k && !done; col++) {
        for (let j = 0; j < size && !done; j++) {
          const rj = rows[j];
          if (j === i || !rj || ri[col] === rj[col]) continue;
          if (within?.mayTrade(col, i, j) === false) continue;
          const ni = ri.slice();
          const nj = rj.slice();
          ni[col] = rj[col] ?? '';
          nj[col] = ri[col] ?? '';
          const krj = keyOf(rj);
          const kni = keyOf(ni);
          const knj = keyOf(nj);
          // `ri` is bad — that is why we are scanning for a partner at all —
          // so its contribution is a fixed 1.
          const beforeBad = 1 + (bad(krj) ? 1 : 0);
          // The swap moves exactly two rows, so only four tallies can change.
          // This used to copy the whole `counts` map to find that out — an
          // O(rows) allocation inside the innermost loop, which made a sweep
          // cubic in the row count and turned 19,000 rows into a hang.
          const after = (key: string): number =>
            (counts.get(key) ?? 0) +
            (key === kni ? 1 : 0) +
            (key === knj ? 1 : 0) -
            (key === kri ? 1 : 0) -
            (key === krj ? 1 : 0);
          const badTrial = (key: string): boolean => after(key) > 1 || forbidden.has(key);
          const afterBad = (badTrial(kni) ? 1 : 0) + (badTrial(knj) ? 1 : 0);
          if (afterBad < beforeBad) {
            rows[i] = ni;
            rows[j] = nj;
            counts.set(kri, (counts.get(kri) ?? 0) - 1);
            counts.set(krj, (counts.get(krj) ?? 0) - 1);
            counts.set(kni, (counts.get(kni) ?? 0) + 1);
            counts.set(knj, (counts.get(knj) ?? 0) + 1);
            improved = true;
            done = true;
          }
        }
      }
    }
    if (!improved) break;
  }

  const finalCounts = new Map<string, number>();
  for (const row of rows) finalCounts.set(keyOf(row), (finalCounts.get(keyOf(row)) ?? 0) + 1);
  for (const row of rows) {
    const key = keyOf(row);
    if ((finalCounts.get(key) ?? 0) > 1 || forbidden.has(key)) return null;
  }
  return columns.map((_, j) => rows.map((row) => row[j] ?? ''));
}
