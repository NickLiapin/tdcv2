/**
 * What goes with a cell when a `<distinct>` draws it again or a `<uniq>` moves it to another row:
 * the elements of its list (`list-items.ts`) and the date it was printed from (`instants.ts`).
 *
 * Both groups are settled on the finished TEXTS, so both would leave what stands beside the text
 * behind. These hand it on, and only for a column that has any.
 */

import { itemsOfCell, type Separator } from './list-items.js';
import { sequenceInstantAt, sequenceValueAt, type CellInstant, type Sequence } from './types.js';

/** One value drawn again for one row, and what is known of it beside the text. */
export interface DrawnCell {
  readonly value: string;
  readonly separator: Separator;
  readonly instant: CellInstant;
}

/** What the rows of a column were dealt, for a group around this one that draws them again too. */
export function dealtTo({
  pickAt,
  heldAt,
  dealtAt,
}: Sequence): Pick<Sequence, 'pickAt' | 'heldAt' | 'dealtAt'> {
  return { ...(pickAt ? { pickAt } : {}), heldAt, ...(dealtAt ? { dealtAt } : {}) };
}

/** Does this column keep dates beside its text? */
export function keepsInstants(seq: Sequence | undefined): boolean {
  return seq?.instantAt !== undefined || seq?.instants !== undefined;
}

/**
 * A member of a group once some of its cells were drawn again: a row the group left alone keeps
 * what it had, and a row it drew again has what the new draw gave. `redrawnAt` answers with that
 * draw, or with the row whose cell was put there.
 */
export function redrawnCells(
  before: Sequence,
  after: Sequence,
  redrawnAt: (row: number) => DrawnCell | number | undefined,
): Sequence {
  const { items } = before;
  return {
    ...after,
    ...dealtTo(before),
    ...(items
      ? {
          items: (row: number) => {
            const again = redrawnAt(row) ?? row;
            return typeof again === 'number'
              ? items(again)
              : itemsOfCell(sequenceValueAt(after, row), again.separator);
          },
        }
      : {}),
    ...(keepsInstants(before)
      ? {
          instantAt: (row: number) => {
            const again = redrawnAt(row) ?? row;
            return typeof again === 'number' ? sequenceInstantAt(before, again) : again.instant;
          },
        }
      : {}),
  };
}

/**
 * A `<uniq>` member once its group moved its cells: what stands beside a cell moves with it.
 *
 * `moved` names the rows whose cells may have changed.
 */
export function movedCells(
  before: Sequence,
  after: Sequence,
  moved: () => readonly number[],
): Sequence {
  const { items } = before;
  if (!items && !keepsInstants(before)) return after;
  let from: ReadonlyMap<number, number> | undefined;
  const sourceOf = (row: number): number => {
    from ??= sourceRows(
      (r) => sequenceValueAt(before, r),
      (r) => sequenceValueAt(after, r),
      moved(),
    );
    return from.get(row) ?? row;
  };
  return {
    ...after,
    ...(items ? { items: (row: number) => items(sourceOf(row)) } : {}),
    ...(keepsInstants(before)
      ? { instantAt: (row: number) => sequenceInstantAt(before, sourceOf(row)) }
      : {}),
  };
}

/**
 * Which row each moved cell came from, told by the texts alone.
 *
 * The group rearranges texts, so between `rows` the column holds the same ones as before. A row
 * whose text did not change kept its cell. Each other row, in the order of the file, takes the
 * first row, not taken yet, that lost its text. Two cells can print alike and differ in what stands
 * beside them — two times of one day — and either answer is a cell that was drawn and is printed
 * once, on a row that shows its text.
 */
export function sourceRows(
  before: (row: number) => string | undefined,
  after: (row: number) => string | undefined,
  rows: readonly number[],
): ReadonlyMap<number, number> {
  const changed = rows.filter((row) => (before(row) ?? '') !== (after(row) ?? ''));
  const holders = new Map<string, { rows: number[]; next: number }>();
  for (const row of changed) {
    const text = before(row) ?? '';
    const held = holders.get(text);
    if (held) held.rows.push(row);
    else holders.set(text, { rows: [row], next: 0 });
  }
  const from = new Map<number, number>();
  for (const row of changed) {
    const held = holders.get(after(row) ?? '');
    const source = held?.rows[held.next];
    if (!held || source === undefined) continue;
    held.next += 1;
    from.set(row, source);
  }
  return from;
}
