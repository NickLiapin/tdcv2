/**
 * Making records unique when a value may not go to every row.
 *
 * `arrangeUnique` deals whole columns afresh, so it needs every value to be as good on one row as
 * on another. A value that answers to something on its row (`bound-columns.ts`) is not: rows may
 * trade it only when they give the same answer. So the rows are cut into blocks that agree on
 * everything asked about, and each block is arranged on its own.
 *
 * What still repeats — between two blocks, or in one too small to arrange — trades one column at a
 * time. A column asks less than the block does: only what it answers to itself. Beside a list that
 * is walked down the file every block is one value of the list, while a number drawn around `M`
 * may stand on any row of the same `M`, and a column nothing binds on any row at all. The blocks a
 * column may cross are its CLASS.
 *
 * Both kinds of `uniq` come here: a config-level `<uniq>` group and `uniq="true"` on a record of
 * several fields. The second used to rearrange its fields over the whole column whatever they read.
 */

import { missingEligibility } from '../generators/missing.js';
import { mergedTies, type RowTies, tiesOf, tiesOfGen } from './bound-columns.js';
import { uniqFields } from './composed.js';
import { type Sequence, type SequenceSpec, sequenceValueAt } from './types.js';
import { arrangeUnique, uniqUpperBound, valueCounts } from './uniq.js';

/** Which rows may trade with which, for the columns of one group or one record. */
export interface UniqBlocks {
  /** Positions of the rows that agree on everything asked about, in order of first appearance. */
  readonly blocks: readonly (readonly number[])[];
  /** For each column, the class of each block: a value may go to any block of the same class. */
  readonly classes: readonly (readonly number[])[];
  /** Whether each column of a record belongs to its row, and is not drawn again either. */
  readonly kept?: readonly boolean[];
}

/** What a row answers to one tie with; `k` is its place among the rows of the `uniq`. */
export type RowAnswer = (row: number, k: number) => string;

/** How the rows of `registry` answer `ties`, the columns first. */
function answersOf(ties: RowTies, registry: Readonly<Record<string, Sequence>>): RowAnswer[] {
  const has = (name: string): boolean => registry[name] !== undefined;
  const valueAt = (name: string, row: number): string => {
    const column = registry[name];
    return (column && sequenceValueAt(column, row)) ?? '';
  };
  const itemsOf = (name: string, row: number): readonly string[] | undefined =>
    registry[name]?.items?.(row);
  return [
    ...ties.columns.map(
      (name): RowAnswer =>
        (row) =>
          valueAt(name, row),
    ),
    ...ties.conditions.map((when): RowAnswer => {
      const holds = missingEligibility(when, has, valueAt, itemsOf);
      return (row) => String(holds?.(row, '') === true);
    }),
  ];
}

/** Which rows may trade: those of one key. Undefined when there is nothing to agree on. */
export function blockKey(
  ties: RowTies,
  registry: Readonly<Record<string, Sequence>>,
  own: readonly RowAnswer[] = [],
): RowAnswer | undefined {
  const answers = [...answersOf(ties, registry), ...own];
  if (answers.length === 0) return undefined;
  // JSON rather than a joined text: a drawn value may hold any separator anyone could pick.
  return (row, k) => JSON.stringify(answers.map((answer) => answer(row, k)));
}

/**
 * Whether each member of a group has a value on a row; undefined for a member that has one on
 * every row.
 *
 * A blank is a value of the record, so a row where one member is blank repeats like any other. It
 * is not a value to give away: `parent=`, `if=` or a `<switch>` left the cell empty on that row
 * and no other, so a member trades only among the rows it fills.
 */
export type FilledCells = readonly (((row: number) => boolean) | undefined)[];

/** The keys of a `<uniq>` group: the one its blocks are cut by, and one for each member. */
export function groupKeys(
  ties: Pick<GroupTies, 'all' | 'each'>,
  registry: Readonly<Record<string, Sequence>>,
  filled: FilledCells,
): { readonly all: RowAnswer | undefined; readonly each: readonly (RowAnswer | undefined)[] } {
  const own = filled.map((has): RowAnswer[] => (has ? [(row) => String(has(row))] : []));
  const all = blockKey(ties.all, registry, own.flat());
  // A member another one reads answers to all of it, the blanks of its fellows too.
  return {
    all,
    each: ties.each.map((tie, m) => (tie === ties.all ? all : blockKey(tie, registry, own[m]))),
  };
}

/**
 * Cut `rows` by the key they all have to agree on, and say how far each column may go. `each` is
 * one key for a column, a part of the whole one; a column without a key goes anywhere.
 */
export function blocksBy(
  rows: readonly number[],
  key: RowAnswer | undefined,
  each: readonly (RowAnswer | undefined)[],
): UniqBlocks {
  const byKey = new Map<string, number[]>();
  rows.forEach((row, k) => {
    const name = key?.(row, k) ?? '';
    const block = byKey.get(name);
    if (block) block.push(k);
    else byKey.set(name, [k]);
  });
  const blocks = [...byKey.values()];
  const classes = each.map((ofColumn) => {
    const ids = new Map<string, number>();
    return blocks.map((block) => {
      const k = block[0] ?? 0;
      const name = ofColumn?.(rows[k] ?? 0, k) ?? '';
      const id = ids.get(name) ?? ids.size;
      ids.set(name, id);
      return id;
    });
  });
  return { blocks, classes };
}

/** What the members of a `<uniq>` group answer to. */
export interface GroupTies {
  /** Everything the rows of one block agree on. */
  readonly all: RowTies;
  /** For each member, what two rows have to agree on to trade its value. */
  readonly each: readonly RowTies[];
  /** The members another member reads: the blocks are cut by their values, so they keep to them. */
  readonly read: ReadonlySet<string>;
}

export function tiesOfGroup(
  members: readonly string[],
  specByName: ReadonlyMap<string, SequenceSpec>,
  inject: string | undefined,
  has: (name: string) => boolean,
): GroupTies {
  const drawn = members.map((name) =>
    tiesOf(specByName.get(name), inject, has, (other) => members.includes(other)),
  );
  const asked = mergedTies(drawn);
  const read = new Set(
    [...asked.columns, ...asked.tested].filter((name) => members.includes(name)),
  );
  // A member that belongs to its row answers to itself.
  const ties = drawn.map((tie, m) =>
    tie.own ? { ...tie, columns: [...new Set([...tie.columns, members[m] ?? ''])] } : tie,
  );
  const all = mergedTies(ties);
  return { all, each: ties.map((tie, m) => (read.has(members[m] ?? '') ? all : tie)), read };
}

/** The blocks of a record with `uniq="true"`: by what its own fields answer to above it. */
export function blocksOfRecord(
  spec: SequenceSpec,
  rows: readonly number[],
  registry: Readonly<Record<string, Sequence>>,
  produced: ReadonlyMap<string, readonly string[]>,
): UniqBlocks {
  const has = (name: string): boolean => registry[name] !== undefined;
  const fields = uniqFields(spec);
  const ties = fields.map((field) => tiesOfGen(field.gen, has, () => false));
  // The record is not in the registry yet, so a field that belongs to its row is asked here.
  const own = fields.map((field, c): RowAnswer[] =>
    ties[c]?.own === true ? [(_row, k) => produced.get(field.name)?.[k] ?? ''] : [],
  );
  const cut = blocksBy(
    rows,
    blockKey(mergedTies(ties), registry, own.flat()),
    ties.map((tie, c) => blockKey(tie, registry, own[c])),
  );
  return { ...cut, kept: ties.map((tie) => tie.own) };
}

/** The most values × blocks a column is spread over; past it a value hardly repeats anyway. */
const DEAL_LIMIT = 4_000_000;

/** Records that stand outside the rows being arranged, asked by `recordKey`: none may repeat. */
export interface TakenRecords {
  has(key: string): boolean;
}

export interface BlockArrangement {
  /** The columns with their values moved; every record in them is different when `distinct` says so. */
  readonly columns: readonly (readonly string[])[];
  /** How many different records there are, or — short of all — how many the values allow. */
  readonly distinct: number;
}

/**
 * Rearrange `columns` so that no record repeats, and none is `taken`, each value staying where its
 * class lets it.
 *
 * From a fair deal first. A fair share can be more than a block has a use for — beside one value of
 * a walked list it is one of a kind — so a deal that does not come out is followed by the values
 * where they were drawn.
 */
export function arrangeInBlocks(
  columns: readonly (readonly string[])[],
  cut: UniqBlocks,
  taken?: TakenRecords,
): BlockArrangement {
  const size = columns[0]?.length ?? 0;
  const dealt = columns.map((column, c) => dealByClass(column, cut.blocks, cut.classes[c] ?? []));
  const fair = arrangeFrom(columns, cut, dealt, taken);
  const moved = dealt.some((parts) => parts.some((part) => part !== undefined));
  if (fair.distinct === size || !moved) return fair;
  const drawn = arrangeFrom(columns, cut, [], taken);
  return drawn.distinct > fair.distinct ? drawn : fair;
}

/** `arrangeInBlocks` from one start: `dealt` holds the values of a column for a block, if any. */
function arrangeFrom(
  columns: readonly (readonly string[])[],
  { blocks, classes }: UniqBlocks,
  dealt: readonly (readonly (readonly string[] | undefined)[])[],
  taken: TakenRecords | undefined,
): BlockArrangement {
  const size = columns[0]?.length ?? 0;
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
  const crosses = classes.map((ofBlock) => new Set(ofBlock).size < blocks.length);
  if (
    reach < size &&
    (!crosses.includes(true) || uniqUpperBound(columns.map(valueCounts)) < size)
  ) {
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
  // The columns that may leave their block first: they have the most rows to choose from.
  const order = [...crosses.keys()].sort(
    (a, b) => Number(crosses[b]) - Number(crosses[a]) || a - b,
  );
  const distinct = tradeRepeats(records, { blocks, classes }, order, taken);
  return {
    columns: columns.map((_, c) => records.map((record) => record[c] ?? '')),
    distinct: distinct < size ? Math.max(distinct, reach < size ? reach : 0) : distinct,
  };
}

/**
 * The values of one column for each block, spread fairly over the blocks of each class; undefined
 * where a block keeps what was drawn on it.
 *
 * One block means nothing was cut, so there is nothing to spread — and spreading anyway is NOT a
 * no-op: it rebuilds the column grouped by value, which is a different order for `arrangeUnique` to
 * work from. Many small blocks are left as drawn too: a block of three rows has no share of two
 * hundred values to be fair about.
 */
function dealByClass(
  column: readonly string[],
  blocks: readonly (readonly number[])[],
  classOf: readonly number[],
): (string[] | undefined)[] {
  const out: (string[] | undefined)[] = blocks.map(() => undefined);
  const held: number[][] = [];
  classOf.forEach((id, b) => (held[id] ??= []).push(b));
  for (const members of held) {
    const rows = members.flatMap((b) => [...(blocks[b] ?? [])]).sort((a, b) => a - b);
    if (members.length < 2 || members.length * 8 > Math.max(rows.length, 64)) continue;
    const values = rows.map((k) => column[k] ?? '');
    if (valueCounts(values).length * members.length > DEAL_LIMIT) continue;
    const parts = dealAcrossBlocks(
      values,
      members.map((b) => blocks[b]?.length ?? 0),
    );
    members.forEach((b, at) => {
      out[b] = parts[at];
    });
  }
  return out;
}

/** A record as one text, SOH between its columns. */
export const recordKey = (record: readonly string[]): string => record.join(String.fromCharCode(1));

/**
 * Give each repeated or taken record a value from another row of the column's class, and that row
 * its own — only when both records come out new. `order` is the columns, the first to be tried
 * first. Says how many different records that are not taken there are in the end. The number of rows
 * looked at is bounded: past it the values are spent, and the search would only confirm it.
 */
function tradeRepeats(
  records: string[][],
  { blocks, classes }: UniqBlocks,
  order: readonly number[],
  taken: TakenRecords | undefined,
): number {
  const held = new Map<string, number>();
  const count = (key: string, by: number): void => {
    const now = (held.get(key) ?? 0) + by;
    if (now === 0) held.delete(key);
    else held.set(key, now);
  };
  for (const record of records) count(recordKey(record), 1);
  const isTaken = (key: string): boolean => taken?.has(key) === true;
  const free = (): number => {
    if (taken === undefined) return held.size;
    let n = 0;
    for (const key of held.keys()) if (!isTaken(key)) n++;
    return n;
  };
  const size = records.length;
  if (free() === size) return size;

  const blockAt: number[] = [];
  blocks.forEach((block, b) => {
    for (const k of block) blockAt[k] = b;
  });
  const classAt = (k: number, c: number): number => classes[c]?.[blockAt[k] ?? 0] ?? 0;
  // The rows of every class of every column, and where the last search among them stopped.
  const mates = classes.map((_, c) => {
    const byClass: { readonly rows: number[]; next: number }[] = [];
    for (let k = 0; k < size; k++) (byClass[classAt(k, c)] ??= { rows: [], next: 0 }).rows.push(k);
    return byClass;
  });

  let tries = 64 * size + 100_000;
  const trade = (i: number, c: number): boolean => {
    const among = mates[c]?.[classAt(i, c)];
    if (among === undefined) return false;
    const mine = records[i] ?? [];
    for (let step = 0; step < among.rows.length && tries > 0; step++) {
      const at = (among.next + step) % among.rows.length;
      const j = among.rows[at] ?? 0;
      const theirs = records[j] ?? [];
      tries--;
      if (theirs[c] === mine[c]) continue;
      const one = mine.map((cell, m) => (m === c ? (theirs[c] ?? '') : cell));
      const other = theirs.map((cell, m) => (m === c ? (mine[c] ?? '') : cell));
      const oneKey = recordKey(one);
      const otherKey = recordKey(other);
      if (oneKey === otherKey || held.has(oneKey) || held.has(otherKey)) continue;
      if (isTaken(oneKey) || isTaken(otherKey)) continue;
      count(recordKey(mine), -1);
      count(recordKey(theirs), -1);
      count(oneKey, 1);
      count(otherKey, 1);
      records[i] = one;
      records[j] = other;
      among.next = (at + 1) % among.rows.length;
      return true;
    }
    return false;
  };
  for (let i = 0; i < size; i++) {
    const key = recordKey(records[i] ?? []);
    if ((held.get(key) ?? 0) < 2 && !isTaken(key)) continue;
    order.some((c) => trade(i, c));
  }
  return free();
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
  // Walked again while anything is left: a claim takes one unit at a time, and with many blocks a
  // value can be owed several and find every block but one full. What was left over used to be
  // dropped, and the rows it belonged to came out empty.
  while (leftover.some((units) => units > 0)) {
    for (const { v, b } of claims) {
      if ((leftover[v] ?? 0) > 0 && (room[b] ?? 0) > 0) {
        const row = floors[v];
        if (row) row[b] = (row[b] ?? 0) + 1;
        leftover[v] = (leftover[v] ?? 0) - 1;
        room[b] = (room[b] ?? 0) - 1;
      }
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
