/**
 * Making records unique by drawing cells again.
 *
 * A list holds shares, so a `uniq` may only move its values between rows. A number, a date or a
 * pattern holds none: any other draw is as good (`DRAWN` in `distinct-shares.ts`). Moved like
 * the rest, such a column made whole groups impossible: 60 rows of `1..40` beside three words have
 * 120 records to choose from, but a number that came up four times has only three words to stand
 * beside, and the run was refused.
 *
 * So a row whose record an earlier row holds draws its free cells again, on streams of its own,
 * until the record is new. No other row changes. That leaves two kinds of rows:
 *
 *   - **A row with no free cell** trades its values with other rows (`uniq-blocks.ts`).
 *   - **A row that finds nothing new in a thousand draws.** Then nearly every record there is has
 *     been taken, and luck will not find the few that are left. The free columns are dealt evenly
 *     over all the values they can have, which leaves the arrangement the most room there is.
 */

import { DISTINCT_FUSE } from './distinct-repair.js';
import type { DrawnCell } from './settled-cells.js';
import { arrangeInBlocks, recordKey, type TakenRecords, type UniqBlocks } from './uniq-blocks.js';

/** The cells of a group or of a record, by member and by place among its rows. */
export interface UniqCells {
  readonly at: (member: number, k: number) => string;
  /** May this cell be drawn again? */
  readonly free: (member: number, k: number) => boolean;
  /** What the cell was dealt and keeps when it is drawn again: its case, a length, a word beside it. */
  readonly kept: (member: number, k: number) => string;
  /** The cell drawn again; undefined when the draw left it blank. */
  readonly redraw: (member: number, k: number, attempt: number) => DrawnCell | undefined;
}

/** The draw a cell comes from: the place it was made for, and the attempt, 0 for the first draw. */
export type Origin = readonly [k: number, attempt: number];

/** Draws of any kind for one row; see `DISTINCT_ATTEMPTS`: a blank says nothing about the source. */
const ATTEMPTS = 100_000;

export interface Redraws {
  readonly drawn: Map<number, number>;
  /** The rows that still repeat. */
  readonly left: number[];
  /** Did a row with a free cell find no new record? */
  readonly tight: boolean;
}

/** Draw the free cells of each `repeated` row again until its record is new; none may be `taken`. */
export function redrawRepeats(
  repeated: readonly number[],
  width: number,
  cells: UniqCells,
  /** Asked for once, and only when some cell is free: on a long run it reads every record. */
  taken: () => TakenRecords,
): Redraws {
  const drawn = new Map<number, number>();
  const left: number[] = [];
  const placed = new Set<string>();
  let records: TakenRecords | undefined;
  const known = (key: string): boolean => placed.has(key) || (records ??= taken()).has(key);
  let tight = false;
  for (const k of repeated) {
    const record = Array.from({ length: width }, (_, m) => cells.at(m, k));
    const free = [...record.keys()].filter((m) => cells.free(m, k));
    if (tight || free.length === 0) {
      left.push(k);
      continue;
    }
    const attempt = firstNew(k, record, free, cells, known);
    if (attempt === undefined) {
      tight = true;
      left.push(k);
      continue;
    }
    drawn.set(k, attempt);
    placed.add(recordKey(record));
  }
  return { drawn, left, tight };
}

/** The first attempt that gives the row a new record, which `record` then holds. */
function firstNew(
  k: number,
  record: string[],
  free: readonly number[],
  cells: UniqCells,
  known: (key: string) => boolean,
): number | undefined {
  let tried = 0;
  for (let attempt = 1; attempt <= ATTEMPTS && tried < DISTINCT_FUSE; attempt++) {
    const again = free.map((m) => cells.redraw(m, k, attempt)?.value);
    if (again.includes(undefined)) continue;
    free.forEach((m, f) => (record[m] = again[f] ?? ''));
    if (!known(recordKey(record))) return attempt;
    tried += 1;
  }
  return undefined;
}

/** The cell of row `k` as it was drawn again; undefined for a cell that stayed. */
export function redrawnCellAt(
  cells: UniqCells,
  m: number,
  drawn: ReadonlyMap<number, number>,
  k: number,
): DrawnCell | undefined {
  const attempt = drawn.get(k);
  return attempt !== undefined && cells.free(m, k) ? cells.redraw(m, k, attempt) : undefined;
}

/** What became of the records of a group. */
export interface Settled {
  /** Where the cells of a row drawn again come from, by member; null for a cell that stayed. */
  readonly drawn: ReadonlyMap<number, readonly (Origin | null)[]>;
  /** The columns after that and, when `moved`, after their values changed rows. */
  readonly columns: readonly (readonly string[])[];
  readonly moved: boolean;
  /** How many different records there are, or — short of all — how many the values allow. */
  readonly distinct: number;
}

/** Make every record of `columns` different: draw again where that is free, move values elsewhere. */
export function settleRecords(
  columns: readonly (readonly string[])[],
  cells: UniqCells,
  cut: () => UniqBlocks,
): Settled {
  const size = columns[0]?.length ?? 0;
  const held = new Set<string>();
  const repeated: number[] = [];
  for (let k = 0; k < size; k++) {
    const key = recordKey(columns.map((column) => column[k] ?? ''));
    if (held.has(key)) repeated.push(k);
    else held.add(key);
  }
  const { drawn, left, tight } = redrawRepeats(repeated, columns.length, cells, () => held);
  const settled = columns.map((column) => [...column]);
  const origins = new Map<number, (Origin | null)[]>();
  for (const [k, attempt] of drawn) {
    const row = settled.map((column, m): Origin | null => {
      if (!cells.free(m, k)) return null;
      column[k] = cells.redraw(m, k, attempt)?.value ?? '';
      return [k, attempt];
    });
    origins.set(k, row);
  }
  if (left.length === 0) return { drawn: origins, columns: settled, moved: false, distinct: size };
  let reached = 0;
  if (!tight) {
    const arranged = arrangeInBlocks(settled, cut());
    if (arranged.distinct === size) return { drawn: origins, ...arranged, moved: true };
    reached = arranged.distinct;
  }
  const blocks = cut();
  const even = dealEvenly(columns, cells, blocks);
  if (!tight && even.drawn.size === 0 && drawn.size === 0) {
    // Not one cell is free, so this is what was arranged above.
    return { drawn: origins, columns: settled, moved: true, distinct: reached };
  }
  const arranged = arrangeInBlocks(even.columns, blocks);
  const distinct = Math.max(reached, arranged.distinct);
  return { drawn: even.drawn, columns: arranged.columns, moved: true, distinct };
}

/**
 * Every free column dealt evenly over the values it can have, among the cells that keep the same: a
 * cell keeps what was drawn while its value is owed to a row, and takes a value still owed after.
 */
function dealEvenly(
  columns: readonly (readonly string[])[],
  cells: UniqCells,
  { blocks, classes }: UniqBlocks,
): { drawn: Map<number, (Origin | null)[]>; columns: string[][] } {
  const drawn = new Map<number, (Origin | null)[]>();
  const out = columns.map((column) => [...column]);
  const blockAt: number[] = [];
  blocks.forEach((block, b) => {
    for (const k of block) blockAt[k] = b;
  });
  out.forEach((column, m) => {
    const groups = new Map<string, number[]>();
    for (let k = 0; k < column.length; k++) {
      if (!cells.free(m, k)) continue;
      const name = `${String(classes[m]?.[blockAt[k] ?? 0])}/${cells.kept(m, k)}`;
      const group = groups.get(name);
      if (group) group.push(k);
      else groups.set(name, [k]);
    }
    for (const rows of groups.values()) {
      const values = valuesOf(m, rows, cells);
      const each = Math.floor(rows.length / values.size);
      let spare = rows.length % values.size;
      const owed = new Map<string, number>();
      for (const value of values.keys()) owed.set(value, each + (spare-- > 0 ? 1 : 0));
      const waiting = rows.filter((k) => {
        const value = column[k] ?? '';
        const due = owed.get(value) ?? 0;
        if (due > 0) owed.set(value, due - 1);
        return due <= 0;
      });
      const given = [...owed].flatMap(([value, due]) => new Array<string>(due).fill(value));
      waiting.forEach((k, at) => {
        const value = given[at] ?? '';
        const row = drawn.get(k) ?? columns.map(() => null);
        row[m] = values.get(value) ?? null;
        drawn.set(k, row);
        column[k] = value;
      });
    }
  });
  return { drawn, columns: out };
}

/**
 * The values these cells can have, each with the draw it was first seen in, up to one for a row.
 * They are drawn until nothing new has come up for eight times as many draws as there are values.
 */
function valuesOf(m: number, rows: readonly number[], cells: UniqCells): Map<string, Origin> {
  const seen = new Map<string, Origin>();
  for (const k of rows) if (!seen.has(cells.at(m, k))) seen.set(cells.at(m, k), [k, 0]);
  let since = 0;
  for (let n = 0; seen.size < rows.length && since < 64 + 8 * seen.size; n++) {
    const k = rows[n % rows.length] ?? 0;
    const attempt = 1 + Math.floor(n / rows.length);
    const value = cells.redraw(m, k, attempt)?.value;
    since += 1;
    if (value === undefined || seen.has(value)) continue;
    seen.set(value, [k, attempt]);
    since = 0;
  }
  return seen;
}
