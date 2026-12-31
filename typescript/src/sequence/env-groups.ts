/**
 * Config-level `<uniq>` groups: making a TUPLE unique across rows.
 *
 * Split out of `build.ts` when that file hit its line ceiling, and because the
 * rule below deserves a place to be explained rather than a comment squeezed
 * between two loops.
 *
 * A row that repeats draws its numbers, dates and patterns again (`uniq-redraw.ts`): they hold no
 * share, so nothing is lost with the old value. A list is never drawn again. Its values MOVE
 * between rows, so the column keeps its multiset and every declared percentage stays
 * exactly what it was. That is what decides who may join a group:
 *
 *   - a plain `<sequence>` may — its value is bound to nothing in its row;
 *   - a `<mix>` may — the multiset is preserved, so the shares survive;
 *   - a `<switch>` may ONLY MOVE BETWEEN ROWS WITH THE SAME SUBJECT — its value
 *     answers the subject of its own row, and a free swap would put a male name
 *     in a female row — and so may anything else that reads a column of its row
 *     to decide what to print (`tiesOf`);
 *   - a `<compute>` may not, and never joins: it is a function of other columns
 *     in the same row (TDC218);
 *   - a compound may not: it owns a field per gen, not one column (TDC129).
 */

import { type Keep, repeatsOnRow, settleRow } from './distinct-repair.js';
import { heldInColumn, ownGenOf, pickDeckOf, picksOf } from './distinct-shares.js';
import { type Drawing, type GroupMember, groupMembers, uniqCells } from './group-members.js';
import {
  dealtTo,
  type DrawnCell,
  keepsInstants,
  movedCells,
  redrawnCells,
} from './settled-cells.js';
import type { Sequence, SequenceSpec } from './types.js';
import { uniqGroupMessage } from './uniq.js';
import { blocksBy, groupKeys, tiesOfGroup } from './uniq-blocks.js';
import { type Settled, settleRecords, type UniqCells } from './uniq-redraw.js';

/** The members of a group on finished columns, each with the shares it was dealt over them. */
function builtMembers(
  group: readonly string[],
  specByName: ReadonlyMap<string, SequenceSpec>,
  registry: Readonly<Record<string, Sequence>>,
  drawing: Drawing,
  /** Is this column dealt over the whole run, as a member of a `<uniq>` is? */
  wholeRun: (name: string) => boolean,
): GroupMember[] {
  return groupMembers(group, specByName, drawing, registry, (spec, column) => {
    // The number of each row among the rows the column has.
    let filled = 0;
    const places = column.values.map((value) => (value === undefined ? -1 : filled++));
    const own = wholeRun(spec.name) ? { ...drawing.ctx, wholeRun: true } : drawing.ctx;
    const pickOf = picksOf(pickDeckOf(spec), filled, own);
    const gen = ownGenOf(spec);
    const rows = places.flatMap((place, row) => (place < 0 ? [] : [row]));
    const heldOf = heldInColumn(gen?.gen, gen?.streamId, filled, { ...own, rows }, drawing);
    return {
      pickAt: (row) => pickOf(places[row] ?? -1),
      heldAt: heldOf && ((row) => heldOf(places[row] ?? -1)),
    };
  });
}

const specsByName = (specs: readonly SequenceSpec[]): Map<string, SequenceSpec> =>
  new Map(specs.map((spec) => [spec.name, spec]));

/**
 * Enforce config-level `<uniq>` groups. Each group names scalar sequences whose
 * combined tuple must be unique across all rows. Over the rows where any
 * member is defined, rearrange the columns jointly so tuples are distinct;
 * refuse before any output if the data cannot supply that many combinations.
 */
export function enforceEnvUniq(
  groups: readonly (readonly string[])[],
  specs: readonly SequenceSpec[],
  registry: Record<string, Sequence>,
  count: number,
  drawing: Drawing,
): void {
  const specByName = specsByName(specs);
  for (const group of groups) {
    const members = builtMembers(group, specByName, registry, drawing, () => true);
    if (members.length < 2) continue;
    const names = members.map((member) => member.name);

    // Only a row where every member is blank holds no record. One blank beside a value is a
    // record like any other, and may not repeat.
    const fills = (name: string, i: number): boolean => registry[name]?.values[i] !== undefined;
    const rows: number[] = [];
    for (let i = 0; i < count; i++) if (names.some((name) => fills(name, i))) rows.push(i);
    if (rows.length === 0) continue;

    // What each member answers to in its row, and so which rows may trade with which. A member
    // that another one reads is held back too: the blocks were cut by its values.
    const has = (name: string): boolean => registry[name] !== undefined;
    const ties = tiesOfGroup(names, specByName, drawing.ctx.inject, has);
    const filled = names.map((name) =>
      rows.every((i) => fills(name, i)) ? undefined : (i: number): boolean => fills(name, i),
    );
    const cells = uniqCells(members, rows);
    const settled = settleRecords(
      names.map((name) => rows.map((i) => registry[name]?.values[i] ?? '')),
      cells,
      () => {
        const keys = groupKeys(ties, registry, filled);
        return blocksBy(rows, keys.all, keys.each);
      },
    );
    if (settled.distinct < rows.length) {
      throw new Error(uniqGroupMessage(names.join(' × '), rows.length, settled.distinct));
    }
    // A member is replaced once all of them are read: a redraw reads the columns as they were.
    const after = members.map(({ column }, m) => settledColumn(column, m, rows, settled, cells));
    after.forEach((column) => (registry[column.name] = column));
  }
}

/** A member once its group is settled, with what its cells keep beside their text. */
function settledColumn(
  before: Sequence,
  m: number,
  rows: readonly number[],
  { drawn, columns, moved }: Settled,
  cells: UniqCells,
): Sequence {
  const { name } = before;
  const values = [...before.values];
  rows.forEach((row, k) => {
    if (values[row] !== undefined) values[row] = columns[m]?.[k] ?? '';
  });
  if (!keepsMore(before)) return { name, values };
  const placeOf = new Map(rows.map((row, k) => [row, k]));
  const redrawnAt = (row: number): DrawnCell | number | undefined => {
    const origin = drawn.get(placeOf.get(row) ?? -1)?.[m];
    if (!origin) return undefined;
    const [k, attempt] = origin;
    return attempt === 0 ? rows[k] : cells.redraw(m, k, attempt);
  };
  if (!moved) return redrawnCells(before, { name, values }, redrawnAt);
  // The cells moved after they were drawn again, so what they were is told by the texts of then.
  const between = before.values.map((_, row) => {
    const again = redrawnAt(row) ?? row;
    return typeof again === 'number' ? before.values[again] : again.value;
  });
  const redrawn = redrawnCells(before, { name, values: between }, redrawnAt);
  return movedCells(redrawn, { name, values }, () => rows);
}

/**
 * Enforce config-level `<distinct>` groups: the values of the named scalar sequences differ from
 * each other within one row. Members dealt over the same rows were dealt together, so that they do
 * not collide at all (`distinct-shares.ts`); a row that still repeats a value is settled by
 * `settleRow`, which draws a cell again on a stream named for the sequence and the attempt — the
 * same one the streaming engine uses — until it differs. A row where a sequence is `undefined`
 * (filtered out by a parent) has nothing of that sequence to settle.
 *
 * Only scalar sequences participate (see `isScalarSpec`); compound sequences have no single value
 * and are excluded (the validator rejects them in a group). Deterministic and fuse-bounded like the
 * field-level repair (see enforceDistinct).
 */
export function enforceEnvDistinct(
  groups: readonly (readonly string[])[],
  specs: readonly SequenceSpec[],
  registry: Record<string, Sequence>,
  count: number,
  drawing: Drawing,
  wholeRun: (name: string) => boolean,
): void {
  const specByName = specsByName(specs);
  for (const group of groups) {
    const members = builtMembers(group, specByName, registry, drawing, wholeRun);
    if (members.length < 2) continue;
    const columns = members.map(({ column }) => [...column.values]);
    const redrawn = members.map(() => new Map<number, DrawnCell>());

    for (let i = 0; i < count; i++) {
      // Undefined on a row the member's parent filtered out: nothing to settle there.
      const values = columns.map((column) => column[i]);
      if (!repeatsOnRow(values)) continue;
      const drawn = settleRow(
        members.map((member, m) => ({
          value: values[m] ?? '',
          firmness: member.firmnessAt(i),
          missed: member.missed,
          keeps: member.keepsAt(i),
          redraw: (attempt: number, keep: Keep) => member.redraw(i, `ed${String(attempt)}`, keep),
          refuse: (attempts: number) =>
            new Error(
              `<distinct> across sequences: could not find a value for sequence ` +
                `"${member.name}" different from the others after ${String(attempts)} attempts — ` +
                'its source likely has too few distinct values.',
            ),
        })),
      );
      drawn.forEach((again, m) => {
        const column = columns[m];
        if (!again || !column) return;
        column[i] = again.value;
        redrawn[m]?.set(i, again);
      });
    }

    members.forEach(({ name, column }, m) => {
      const after = { ...dealtTo(column), name, values: columns[m] ?? [] };
      registry[name] = keepsMore(column)
        ? redrawnCells(column, after, (row) => redrawn[m]?.get(row))
        : after;
    });
  }
}

/** Does this column keep a list or dates beside its text? */
const keepsMore = (column: Sequence): boolean =>
  column.items !== undefined || keepsInstants(column);
