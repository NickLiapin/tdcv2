/**
 * Config-level `<uniq>` groups: making a TUPLE unique across rows.
 *
 * Split out of `build.ts` when that file hit its line ceiling, and because the
 * rule below deserves a place to be explained rather than a comment squeezed
 * between two loops.
 *
 * A group does not redraw anything. It REARRANGES whole columns between rows,
 * so every column keeps its multiset and every declared percentage stays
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

import { seekableGen } from '../prng/seekable.js';

import { buildGenValues } from './build.js';
import { composesOwnValue } from './composed.js';
import type { SequenceBuildContext } from './context.js';
import { cellGens, missingTextOf, repeatsOnRow, settleRow } from './distinct-repair.js';
import { firmnessOf, keepingPick, pickDeckOf, picksOf, readByFellows } from './distinct-shares.js';
import { buildCaseValues, buildMixValues } from './mix-values.js';
import { redrawCtx } from './per-row.js';
import type { CellNotes } from './cell-notes.js';
import { listSeparator, type Separator, soleItem } from './list-items.js';
import { type DrawnCell, keepsInstants, movedCells, redrawnCells } from './settled-cells.js';
import { uniqGroupMessage } from './uniq.js';
import { arrangeInBlocks, blocksBy, groupKeys, tiesOfGroup } from './uniq-blocks.js';
import {
  type CaseSpec,
  type CellInstant,
  type GenSpec,
  type Sequence,
  type SequenceSpec,
  type SwitchSpec,
  sequenceValueAt,
} from './types.js';

/**
 * A sequence yields a single value per row (not a compound of fields): one generator, with or
 * without `if=` or a literal glued to it, a `<mix>` or a `<switch>`.
 *
 * The glued and the `if=` forms used to be missing here while the validator let them into a group:
 * a `<distinct>` printed the same value twice in a row, and said nothing.
 */
export function isScalarSpec(spec: SequenceSpec): boolean {
  return (
    spec.gen !== undefined ||
    spec.mixSpec !== undefined ||
    spec.switchSpec !== undefined ||
    spec.conditional !== undefined ||
    (spec.items !== undefined && composesOwnValue(spec.items))
  );
}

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
  inject?: string,
): void {
  const specByName = new Map<string, SequenceSpec>();
  for (const spec of specs) specByName.set(spec.name, spec);

  for (const group of groups) {
    const members = group.filter((name) => {
      const spec = specByName.get(name);
      return spec !== undefined && isScalarSpec(spec) && registry[name] !== undefined;
    });
    if (members.length < 2) continue;

    // Only a row where every member is blank holds no record. One blank beside a value is a
    // record like any other, and may not repeat.
    const fills = (name: string, i: number): boolean => registry[name]?.values[i] !== undefined;
    const rows: number[] = [];
    for (let i = 0; i < count; i++) if (members.some((name) => fills(name, i))) rows.push(i);
    if (rows.length === 0) continue;

    const label = members.join(' × ');
    // What each member answers to in its row, and so which rows may trade with which. A member
    // that another one reads is held back too: the blocks were cut by its values.
    const has = (name: string): boolean => registry[name] !== undefined;
    const ties = tiesOfGroup(members, specByName, inject, has);
    const filled = members.map((name) =>
      rows.every((i) => fills(name, i)) ? undefined : (i: number): boolean => fills(name, i),
    );
    const keys = groupKeys(ties, registry, filled);
    const { columns, distinct } = arrangeInBlocks(
      members.map((name) => rows.map((i) => registry[name]?.values[i] ?? '')),
      blocksBy(rows, keys.all, keys.each),
    );
    if (distinct < rows.length) throw new Error(uniqGroupMessage(label, rows.length, distinct));

    members.forEach((name, m) => {
      const values = [...(registry[name]?.values ?? [])];
      rows.forEach((row, k) => {
        if (values[row] !== undefined) values[row] = columns[m]?.[k] ?? '';
      });
      const before = registry[name];
      if (before) registry[name] = movedCells(before, { name, values }, () => rows);
    });
  }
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
  prng: () => number,
  locale: string,
  now: number,
  ctx: SequenceBuildContext,
  /** Is this column dealt over the whole run, as a member of a `<uniq>` is? */
  wholeRun: (name: string) => boolean,
): void {
  const specByName = new Map<string, SequenceSpec>();
  for (const spec of specs) specByName.set(spec.name, spec);
  const keyed = ctx.seed === undefined ? undefined : { seed: ctx.seed };

  for (const group of groups) {
    const read = readByFellows(
      group.flatMap((name) => specByName.get(name) ?? []),
      ctx.inject,
    );
    const members = group.flatMap((name) => {
      const spec = specByName.get(name);
      const column = registry[name];
      if (!spec || !column || !isScalarSpec(spec)) return [];
      // A working copy of its values, and the number of each row among the rows it has.
      const values = [...column.values];
      let filled = 0;
      const places = values.map((value) => (value === undefined ? -1 : filled++));
      const own = wholeRun(name) ? { ...ctx, wholeRun: true } : ctx;
      const pickOf = picksOf(pickDeckOf(spec), filled, own);
      return [
        {
          name,
          spec,
          column,
          values,
          missed: missingTextOf(cellGens(spec)),
          firmness: firmnessOf(spec, read.has(name), locale, ctx),
          pickAt: (row: number) => pickOf(places[row] ?? -1),
          redrawn: new Map<number, DrawnCell>(),
        },
      ];
    });
    if (members.length < 2) continue;

    for (let i = 0; i < count; i++) {
      if (!repeatsOnRow(members.map((member) => member.values[i]))) continue;
      const subject = (name: string): string => {
        const column = registry[name];
        return (column && sequenceValueAt(column, i)) ?? '';
      };
      const drawn = settleRow(
        members.map(({ name, spec, values, missed, firmness, pickAt }) => {
          const pick = pickAt(i);
          return {
            // Undefined on a row the member's parent filtered out: nothing to settle there.
            value: values[i] ?? '',
            firmness: firmness({ pick, subject }),
            missed,
            redraw: (attempt: number, keep: boolean): DrawnCell => {
              const stream = `${name}#ed${String(attempt)}`;
              const draw = keyed ? seekableGen(keyed.seed, stream, i) : prng;
              const oneRow = keyed ? redrawCtx(ctx, i, stream) : ctx;
              const kept = keep ? pick : undefined;
              return produceOneScalar(spec, draw, locale, now, oneRow, registry, i, kept);
            },
            refuse: (attempts: number) =>
              new Error(
                `<distinct> across sequences: could not find a value for sequence ` +
                  `"${name}" different from the others after ${String(attempts)} attempts — ` +
                  'its source likely has too few distinct values.',
              ),
          };
        }),
      );
      drawn.forEach((again, m) => {
        const member = members[m];
        if (!again || !member) return;
        member.values[i] = again.value;
        member.redrawn.set(i, again);
      });
    }

    for (const { name, column, values, redrawn } of members) {
      registry[name] =
        column.items !== undefined || keepsInstants(column)
          ? redrawnCells(column, { name, values }, (row) => redrawn.get(row))
          : { name, values };
    }
  }
}

/**
 * Draw one fresh scalar value for a member of a `<distinct>` group, whatever its shape, with what
 * is known of it beside the text. One function for both engines: the streaming one calls it with
 * the same stream and the same row.
 *
 * A switch needs the ROW, which the other two do not: its branch is chosen by
 * the subject column's value on that row, so a redraw has to land in the same
 * branch the original did — a `<case is="Male">` row must stay a male name.
 * Without the row this function had nothing to select with and returned the
 * empty string, which the caller then accepted as a value different from every
 * other: the colliding row came out BLANK, on every engine, with no diagnostic.
 * The construct said it could redraw and produced nothing, which is the failure
 * this codebase keeps meeting; the doc comment even claimed the switch case was
 * handled.
 */
export function produceOneScalar(
  spec: SequenceSpec,
  prng: () => number,
  locale: string,
  now: number,
  ctx: SequenceBuildContext,
  registry: Record<string, Sequence>,
  row: number,
  /** The case, or the length group, the row was dealt, when the redraw is to stay with it. */
  pick?: number,
): DrawnCell {
  // One row, so the build must not reach for a whole-column plan — `perRow`
  // is the same mark the streaming engines put on their one-row contexts.
  const oneRow = { ...ctx, perRow: true };
  const separators: Separator[] = [];
  const instants: CellInstant[] = [];
  const notes: CellNotes = { separators, instants };
  const fromGen = (gen: GenSpec, dates?: CellInstant[]): string =>
    buildGenValues(gen, 1, prng, locale, now, oneRow, undefined, dates)[0] ?? '';
  const alone = (gen: GenSpec): DrawnCell => {
    const value = fromGen(gen, instants);
    return { value, separator: listSeparator(gen), instant: instants[0] };
  };
  const drawnAs = (values: readonly string[]): DrawnCell => ({
    value: values[0] ?? '',
    separator: separators[0],
    instant: instants[0],
  });
  if (spec.gen) return alone(keepingPick(spec.gen, pick));
  if (spec.mixSpec) {
    const dealt = pick === undefined ? undefined : spec.mixSpec.cases[pick];
    if (dealt) return drawnAs(buildCaseValues(dealt, 1, prng, locale, now, oneRow, notes));
    return drawnAs(buildMixValues(spec.mixSpec, 1, prng, locale, now, oneRow, undefined, notes));
  }
  if (spec.switchSpec) {
    const drawn = switchCase(spec.switchSpec, registry, row);
    if (!drawn) return drawnAs([]);
    return drawnAs(buildCaseValues(drawn, 1, prng, locale, now, ctx, notes));
  }
  // A group takes one generator per member (TDC129), so there is one branch, and a row that holds
  // a value to redraw is a row it took.
  const branch = spec.conditional?.[0];
  if (branch) return alone(keepingPick(branch.gen, pick));
  const sole = soleItem(spec.items ?? []);
  if (sole) return alone(sole);
  let text = '';
  for (const item of spec.items ?? []) {
    if (item.kind === 'text') text += item.text;
    else if (item.kind === 'gen') text += fromGen(item.gen);
  }
  return drawnAs([text]);
}

/**
 * The branch this row's subject selects — the FIRST entry whose keys hold the
 * subject's value, else `<default>`, else none, exactly the precedence
 * materializeSwitch uses when it builds the column.
 */
function switchCase(
  switchSpec: SwitchSpec,
  registry: Record<string, Sequence>,
  row: number,
): CaseSpec | undefined {
  const subject = registry[switchSpec.on];
  const key = subject ? (sequenceValueAt(subject, row) ?? '') : '';
  const entry = switchSpec.entries.find((e) => e.keys.includes(key));
  return entry?.value ?? switchSpec.fallback;
}
