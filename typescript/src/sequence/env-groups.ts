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
import { cellGens, type MissingText, missingTextOf, settleDistinct } from './distinct-repair.js';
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
 * Enforce config-level `<distinct>` groups. Each group names scalar
 * sequences whose values must differ from each other within one row. For
 * each group and applicable row, walk the group's sequences in declaration
 * order; a value that collides with an already-accepted one is redrawn
 * (one fresh scalar from that sequence's own gen/switch, on a stream named
 * for the sequence and the attempt — the same one the streaming engine uses)
 * until it differs. Rows where a sequence produced `undefined` (filtered
 * out by a parent) are skipped for that sequence.
 *
 * Only scalar sequences participate (see `isScalarSpec`);
 * compound sequences have no single value and are excluded (the validator
 * rejects them in a group). Deterministic and fuse-bounded like the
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
): void {
  const specByName = new Map<string, SequenceSpec>();
  for (const spec of specs) specByName.set(spec.name, spec);
  const keyed = ctx.seed === undefined ? undefined : { seed: ctx.seed };

  for (const group of groups) {
    const members = group.filter((name) => {
      const spec = specByName.get(name);
      return spec !== undefined && isScalarSpec(spec) && registry[name] !== undefined;
    });
    if (members.length < 2) continue;

    // Mutable working copies of each member's values.
    const arrays = new Map<string, (string | undefined)[]>();
    const missed = new Map<string, MissingText>();
    // For a member that keeps something beside its text: each row drawn again.
    const redrawn = new Map<string, Map<number, DrawnCell>>();
    for (const name of members) {
      const column = registry[name];
      arrays.set(name, [...(column?.values ?? [])]);
      if (column?.items !== undefined || keepsInstants(column)) redrawn.set(name, new Map());
      const spec = specByName.get(name);
      if (spec) missed.set(name, missingTextOf(cellGens(spec)));
    }

    for (let i = 0; i < count; i++) {
      const seen = new Set<string>();
      for (const name of members) {
        const values = arrays.get(name);
        if (!values) continue;
        const value = values[i];
        const memberSpec = specByName.get(name);
        if (value === undefined || !memberSpec) continue; // filtered-out row for this sequence
        values[i] = settleDistinct(
          seen,
          value,
          missed.get(name) ?? (() => false),
          (attempt) => {
            const stream = `${name}#ed${String(attempt)}`;
            const draw = keyed ? seekableGen(keyed.seed, stream, i) : prng;
            const oneRow = keyed ? redrawCtx(ctx, i, stream) : ctx;
            const drawn = produceOneScalar(memberSpec, draw, locale, now, oneRow, registry, i);
            redrawn.get(name)?.set(i, drawn);
            return drawn.value;
          },
          (attempts) =>
            new Error(
              `<distinct> across sequences: could not find a value for sequence ` +
                `"${name}" different from the others after ${String(attempts)} attempts — ` +
                'its source likely has too few distinct values.',
            ),
        );
      }
    }

    for (const name of members) {
      const before = registry[name];
      const after = { name, values: arrays.get(name) ?? [] };
      const again = redrawn.get(name);
      if (before) registry[name] = redrawnCells(before, after, (row) => again?.get(row));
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
  if (spec.gen) return alone(spec.gen);
  if (spec.mixSpec) {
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
  if (branch) return alone(branch.gen);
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
