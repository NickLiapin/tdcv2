/**
 * Making records unique when a value may not go to every row.
 *
 * `arrangeUnique` deals whole columns afresh, so it needs every value to be as good on one row as
 * on another. A value that answers a column of its row (`bound-columns.ts`) is not: rows may trade
 * it only when they agree on that column. So the rows are cut into blocks that agree on every
 * column asked about, each block is arranged on its own, and what still repeats — between two
 * blocks, or in one too small to arrange — trades a value nothing binds with any other row.
 *
 * Both kinds of `uniq` come here: a config-level `<uniq>` group and `uniq="true"` on a record of
 * several fields. The second used to rearrange its fields over the whole column whatever they read.
 */

import { columnsReadBy } from './bound-columns.js';
import { uniqFields } from './composed.js';
import { type Sequence, type SequenceSpec, sequenceValueAt } from './types.js';
import { arrangeUnique, uniqUpperBound, valueCounts } from './uniq.js';

/** Which rows may trade with which, for the columns of one group or one record. */
export interface UniqBlocks {
  /** Positions of the rows that agree on every column asked about, in order of first appearance. */
  readonly blocks: readonly (readonly number[])[];
  /** Whether each column may also go to a row of another block. */
  readonly free: readonly boolean[];
}

/** Cut `rows` by the values they hold in `subjects`. No subject, one block. */
export function blocksBy(
  rows: readonly number[],
  subjects: readonly string[],
  registry: Readonly<Record<string, Sequence>>,
): number[][] {
  if (subjects.length === 0) return [rows.map((_, k) => k)];
  const blocks = new Map<string, number[]>();
  rows.forEach((row, k) => {
    // JSON rather than a joined text: a drawn value may hold any separator anyone could pick.
    const key = JSON.stringify(
      subjects.map((s) => (registry[s] && sequenceValueAt(registry[s], row)) ?? ''),
    );
    const block = blocks.get(key);
    if (block) block.push(k);
    else blocks.set(key, [k]);
  });
  return [...blocks.values()];
}

/** The blocks of a record with `uniq="true"`: by what its own fields read above it. */
export function blocksOfRecord(
  spec: SequenceSpec,
  rows: readonly number[],
  registry: Readonly<Record<string, Sequence>>,
): UniqBlocks {
  const read = uniqFields(spec).map((f) => columnsReadBy(f.gen, (n) => registry[n] !== undefined));
  return {
    blocks: blocksBy(rows, [...new Set(read.flat())], registry),
    free: read.map((names) => names.length === 0),
  };
}

/** The most values × blocks a column is spread over; past it a value hardly repeats anyway. */
const DEAL_LIMIT = 4_000_000;

export interface BlockArrangement {
  /** The columns with their values moved; every record in them is different when `distinct` says so. */
  readonly columns: readonly (readonly string[])[];
  /** How many different records there are, or — short of all — how many the values allow. */
  readonly distinct: number;
}

/** Rearrange `columns` so that no record repeats, each value staying where its block lets it. */
export function arrangeInBlocks(
  columns: readonly (readonly string[])[],
  { blocks, free }: UniqBlocks,
): BlockArrangement {
  const size = columns[0]?.length ?? 0;
  const counts = columns.map(valueCounts);
  /*
   * One block means nothing was cut, so there is nothing to spread — and spreading anyway is NOT
   * a no-op: it rebuilds the column grouped by value, which is a different order for
   * `arrangeUnique` to work from. Many small blocks are left as drawn too: a block of three rows
   * has no share of two hundred values to be fair about.
   */
  const spread = blocks.length > 1 && blocks.length * 8 <= Math.max(size, 64);
  const sizes = blocks.map((block) => block.length);
  const dealt = columns.map((column, c) =>
    spread && free[c] === true && (counts[c]?.length ?? 0) * blocks.length <= DEAL_LIMIT
      ? dealAcrossBlocks(column, sizes)
      : undefined,
  );
  const inBlock = blocks.map((block, b) =>
    columns.map((column, c) => dealt[c]?.[b] ?? block.map((k) => column[k] ?? '')),
  );

  /*
   * Every block is measured before any of them is refused, because the number the refusal carries
   * has to describe the run the user asked for: a shape that renders 23 rows was refused at 24
   * saying "at most 11", which is what one of its two blocks holds.
   */
  const allowed = inBlock.map((cells) => uniqUpperBound(cells.map(valueCounts)));
  const reach = allowed.reduce((a, b) => a + b, 0);
  const canTrade = blocks.length > 1 && free.includes(true);
  if (reach < size && (!canTrade || uniqUpperBound(counts) < size)) {
    return { columns: [], distinct: reach };
  }

  const records: string[][] = Array.from({ length: size }, () => []);
  blocks.forEach((block, b) => {
    const cells = inBlock[b] ?? [];
    const arranged = block.length === 1 ? cells : arrangeUnique(cells).columns;
    block.forEach((k, at) => {
      records[k] = arranged.map((column) => column[at] ?? '');
    });
  });
  const distinct = tradeFree(records, free);
  return {
    columns: columns.map((_, c) => records.map((record) => record[c] ?? '')),
    distinct: distinct < size ? Math.max(distinct, reach < size ? reach : 0) : distinct,
  };
}

const keyOf = (record: readonly string[]): string => record.join(String.fromCharCode(1));

/**
 * Give each repeated record a value from another row, wherever that row stands, and that row its
 * own — only values nothing binds, and only when both records come out new. Says how many different
 * records there are in the end. The number of rows looked at is bounded: past it the values are
 * spent, and the search would only confirm it.
 */
function tradeFree(records: string[][], free: readonly boolean[]): number {
  const held = new Map<string, number>();
  const count = (key: string, by: number): void => {
    const now = (held.get(key) ?? 0) + by;
    if (now === 0) held.delete(key);
    else held.set(key, now);
  };
  for (const record of records) count(keyOf(record), 1);
  const size = records.length;
  if (held.size === size) return size;

  let tries = 64 * size + 100_000;
  let next = 0;
  const trade = (i: number, c: number): boolean => {
    const mine = records[i] ?? [];
    for (let step = 0; step < size && tries > 0; step++) {
      const j = (next + step) % size;
      const theirs = records[j] ?? [];
      tries--;
      if (theirs[c] === mine[c]) continue;
      const one = mine.map((cell, at) => (at === c ? (theirs[c] ?? '') : cell));
      const other = theirs.map((cell, at) => (at === c ? (mine[c] ?? '') : cell));
      const oneKey = keyOf(one);
      const otherKey = keyOf(other);
      if (oneKey === otherKey || held.has(oneKey) || held.has(otherKey)) continue;
      count(keyOf(mine), -1);
      count(keyOf(theirs), -1);
      count(oneKey, 1);
      count(otherKey, 1);
      records[i] = one;
      records[j] = other;
      next = (j + 1) % size;
      return true;
    }
    return false;
  };
  for (let i = 0; i < size; i++) {
    if ((held.get(keyOf(records[i] ?? [])) ?? 0) < 2) continue;
    free.some((isFree, c) => isFree && trade(i, c));
  }
  return held.size;
}

/**
 * Spread one column's values across the blocks before anything is arranged
 * inside them.
 *
 * A `text` list is laid out in exact shares over the WHOLE column, and then the
 * subject of a `<switch>` cuts the rows into blocks — so a block gets whichever values
 * happened to fall there, not a fair share of them. Measured on a group of four
 * over 29 rows: the male block came out `[7,3,4]` and `[6,5,3]` where an even
 * deal is `[5,5,4]` and `[5,5,4]`, and that difference is the difference
 * between 13 achievable tuples and 14. The run was refused for want of data it
 * had.
 *
 * Each value is split over the blocks in proportion to their sizes, largest
 * remainder first, clamped to the room a block has left. The MULTISET is
 * untouched — the same values in the same numbers, only distributed — so every
 * declared percentage survives exactly, which is the rule the whole group obeys.
 *
 * What this can and cannot recover is worth stating. It undoes the imbalance
 * the CUT introduced. It does nothing for imbalance that was in the draw to
 * begin with: a `template` column draws each row independently, so its counts
 * are uneven before any block exists, and dealing an already-random column
 * across two blocks leaves it just as random.
 *
 * Exported for its own tests: the arrangement IS the output, so the rule deserves to be pinned
 * directly rather than only through the shapes that happen to exercise it.
 */
export function dealAcrossBlocks(
  column: readonly string[],
  blockSizes: readonly number[],
): string[][] {
  const order: string[] = [];
  const counts = new Map<string, number>();
  for (const value of column) {
    if (!counts.has(value)) order.push(value);
    counts.set(value, (counts.get(value) ?? 0) + 1);
  }

  const total = column.length;
  if (total === 0) return blockSizes.map(() => []);

  /*
   * Two phases, both global. FLOORS first: value v owes block b
   * floor(want_v · size_b / total), and the floors of one block can never
   * exceed its size, because the exact shares of one block sum to the size
   * itself. Then the LEFTOVER UNITS: every claim a value holds on a block —
   * its fractional remainder there — goes into one list, sorted by remainder,
   * ties by value order then block order, and the walk assigns a unit wherever
   * the value still has copies to place and the block still has room.
   *
   * Assigning per VALUE was tried twice and starved a block both times. With
   * equal blocks every remainder is a tie, and "ties to block 0" filled it
   * before the last value arrived — [1,4] where a fair split is [2,3]. A room
   * tie-break cured the ties and left the non-ties: an ODD count cuts blocks
   * 13/12, every value's remainder favours the 13 (.6 against .4), block 0
   * filled after four values again, and the fifth landed [1,4] — measured, the
   * whole difference between "count 25 collects" and "at most 24". The global
   * walk cannot starve anyone: it hands out exactly each block's deficit, and
   * a filled block simply stops winning claims.
   */
  const valueCount = order.length;
  const floors: number[][] = [];
  const leftover: number[] = [];
  const room = [...blockSizes];
  for (let v = 0; v < valueCount; v++) {
    const want = counts.get(order[v] ?? '') ?? 0;
    const row: number[] = [];
    let placed = 0;
    for (let b = 0; b < blockSizes.length; b++) {
      const f = Math.floor((want * (blockSizes[b] ?? 0)) / total);
      row.push(f);
      placed += f;
      room[b] = (room[b] ?? 0) - f;
    }
    floors.push(row);
    leftover.push(want - placed);
  }

  const claims: { rem: number; v: number; b: number }[] = [];
  for (let v = 0; v < valueCount; v++) {
    const want = counts.get(order[v] ?? '') ?? 0;
    for (let b = 0; b < blockSizes.length; b++) {
      claims.push({
        rem: (want * (blockSizes[b] ?? 0)) / total - (floors[v]?.[b] ?? 0),
        v,
        b,
      });
    }
  }
  claims.sort((a, c) => c.rem - a.rem || a.v - c.v || a.b - c.b);
  for (const { v, b } of claims) {
    if ((leftover[v] ?? 0) > 0 && (room[b] ?? 0) > 0) {
      const row = floors[v];
      if (row) row[b] = (row[b] ?? 0) + 1;
      leftover[v] = (leftover[v] ?? 0) - 1;
      room[b] = (room[b] ?? 0) - 1;
    }
  }

  const out: string[][] = blockSizes.map(() => []);
  for (let b = 0; b < blockSizes.length; b++) {
    for (let v = 0; v < valueCount; v++) {
      const n = floors[v]?.[b] ?? 0;
      for (let k = 0; k < n; k++) out[b]?.push(order[v] ?? '');
    }
  }
  return out;
}
