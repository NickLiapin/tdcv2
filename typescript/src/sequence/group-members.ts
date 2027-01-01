/**
 * What a config-level `<distinct>` and a `<uniq>` need to know of a member to draw its cell again.
 *
 * Both engines and both kinds of group ask the same questions — may this cell be drawn again, on
 * which stream, held to which case — so they are answered here, once.
 */

import { seekableGen } from '../prng/seekable.js';
import { caseDataReader } from '../processor/interpolate.js';

import { buildGenValues } from './build.js';
import type { CellNotes } from './cell-notes.js';
import { composesOwnValue } from './composed.js';
import type { SequenceBuildContext } from './context.js';
import {
  type CellParts,
  firmnessOfPart,
  type GenPart,
  keptOf,
  loosest,
  partsOfCell,
  tellsParts,
} from './dealt-parts.js';
import {
  cellGens,
  type Keep,
  KEEP_DEALT,
  KEEP_NOTHING,
  KEEP_PICK,
  type MissingText,
  missingTextOf,
} from './distinct-repair.js';
import {
  atLeastDealt,
  DRAWN,
  type Firmness,
  firmnessOf,
  firmnessOfGen,
  heldInColumn,
  keepingPick,
  pickDeckOfGen,
  picksOf,
  readByFellows,
  type RowChoice,
} from './distinct-shares.js';
import { heldKey } from './held-elements.js';
import { listSeparator, type Separator, soleItem } from './list-items.js';
import { buildCaseValues, buildMixValues } from './mix-values.js';
import { redrawCtx } from './per-row.js';
import type { DrawnCell } from './settled-cells.js';
import type { UniqCells } from './uniq-redraw.js';
import {
  type CaseSpec,
  type CellInstant,
  type GenSpec,
  type HeldElement,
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

/** One member of a group: its column, and how a cell of it is drawn again. */
export interface GroupMember {
  readonly name: string;
  readonly spec: SequenceSpec;
  readonly column: Sequence;
  /** Is this text what `missing=` leaves in its cell? */
  readonly missed: MissingText;
  /** The case, or the length group, this row was dealt. */
  readonly pickAt: (row: number) => number | undefined;
  readonly firmnessAt: (row: number) => Firmness;
  readonly keepsAt: (row: number) => Keep;
  /** What the cell keeps when a `<uniq>` draws it again: cells alike in it have the same choice. */
  readonly keptAt: (row: number) => string;
  /** The cell of this row drawn again, on the stream `tag` names. */
  readonly redraw: (row: number, tag: string, keep: Keep) => DrawnCell;
}

/** How a cell of a column is drawn again. */
export interface Drawing {
  readonly seed: string;
  readonly locale: string;
  readonly now: number;
  readonly ctx: SequenceBuildContext;
}

/** What the rows of a member were dealt; a cell drawn again keeps it. */
export interface DealtRows {
  /** The case of a mix, the length group of a number or the length of a list. */
  readonly pickAt: (row: number) => number | undefined;
  readonly heldAt: ((row: number) => readonly HeldElement[] | undefined) | undefined;
}

/** The members of `group` that have a column, in the order of the config. */
export function groupMembers(
  group: readonly string[],
  specByName: ReadonlyMap<string, SequenceSpec>,
  { seed, locale, now, ctx }: Drawing,
  /** The columns a redraw reads, the members' own among them. */
  registry: Readonly<Record<string, Sequence>>,
  dealtTo: (spec: SequenceSpec, column: Sequence) => DealtRows,
): GroupMember[] {
  const read = readByFellows(
    group.flatMap((name) => specByName.get(name) ?? []),
    ctx.inject,
  );
  return group.flatMap((name): GroupMember[] => {
    const spec = specByName.get(name);
    const column = registry[name];
    if (!spec || !column || !isScalarSpec(spec)) return [];
    const { pickAt, heldAt } = dealtTo(spec, column);
    const firmness = firmnessOf(spec, read.has(name), locale, ctx);
    const reader =
      (row: number) =>
      (other: string): string => {
        const subject = registry[other];
        return (subject && sequenceValueAt(subject, row)) ?? '';
      };
    const choiceAt = (row: number): RowChoice => ({ pick: pickAt(row), subject: reader(row) });
    const firmnessIn = firmnessByGen(locale, ctx);
    const parted = tellsParts(spec, { packs: ctx.packs, locale });
    // The parts of the last cell asked for: a cell is drawn again many times.
    let last: { readonly row: number; readonly cell: CellParts | undefined } | undefined;
    const cellAt = (row: number): CellParts | undefined => {
      if (last?.row !== row) {
        const dealt = parted ? column.dealtAt?.(row) : undefined;
        last = { row, cell: dealt && partsOfCell(spec, dealt, reader(row)) };
      }
      return last.cell;
    };
    const firmnessAt = (row: number): Firmness => {
      const cell = cellAt(row);
      if (!cell || read.has(name)) return firmness(choiceAt(row));
      const loose = loosest(cell, firmnessIn);
      return cell.cases.length > 0 ? atLeastDealt(loose) : loose;
    };
    return [
      {
        name,
        spec,
        column,
        missed: missingTextOf(cellGens(spec)),
        pickAt,
        firmnessAt,
        keepsAt: (row) => {
          const cell = cellAt(row);
          if (cell) return loosest(cell, firmnessIn) > 0 ? KEEP_DEALT : KEEP_NOTHING;
          const literal = spec.mixSpec && !hasGen(spec.mixSpec.cases[pickAt(row) ?? -1]);
          if (literal === true) return KEEP_NOTHING;
          return pickAt(row) === undefined && !heldAt ? KEEP_NOTHING : KEEP_PICK;
        },
        keptAt: (row) => {
          const cell = cellAt(row);
          return cell
            ? keptOf(cell, firmnessIn)
            : `${String(pickAt(row))}${heldKey(heldAt?.(row))}`;
        },
        redraw: (row, tag, keep) => {
          const stream = `${name}#${tag}`;
          const draw = seekableGen(seed, stream, row);
          const oneRow = redrawCtx({ ...ctx, seed }, row, stream);
          const cell = keep === KEEP_DEALT ? cellAt(row) : undefined;
          if (cell) {
            const loose = loosest(cell, firmnessIn);
            const holds = (part: GenPart): boolean => firmnessOfPart(part, firmnessIn) < loose;
            return redrawLoosest(cell, holds, draw, locale, now, oneRow, row);
          }
          const kept = keep === KEEP_NOTHING ? {} : { pick: pickAt(row), held: heldAt?.(row) };
          return produceOneScalar(spec, draw, locale, now, oneRow, registry, row, kept);
        },
      },
    ];
  });
}

const hasGen = (body: CaseSpec | undefined): boolean =>
  body?.parts.some((part) => part.kind === 'gen') === true;

/** `firmnessOfGen`, asked once of each generator. */
function firmnessByGen(locale: string, ctx: SequenceBuildContext): (gen: GenSpec) => Firmness {
  const known = new Map<GenSpec, Firmness>();
  return (gen) => {
    const firmness = known.get(gen) ?? firmnessOfGen(gen, locale, ctx);
    known.set(gen, firmness);
    return firmness;
  };
}

/** One field of a record, on the rows the record has: how a cell of it is drawn again. */
export interface RecordField {
  readonly name: string;
  readonly missed: MissingText;
  readonly firmness: Firmness;
  /** As `GroupMember.redraw`, for the `k`-th row the record has. */
  readonly redraw: (k: number, tag: string, keep: Keep) => DrawnCell;
  readonly keepsAt: (k: number) => Keep;
  /** What the cell keeps when it is drawn again; cells alike in it have the same choice. */
  readonly keptAt: (k: number) => string;
  readonly flagged: boolean;
}

export function recordField(
  record: string,
  { name, gen }: { readonly name: string; readonly gen: GenSpec },
  rows: readonly number[],
  { seed, locale, now, ctx }: Drawing,
): RecordField {
  const id = `${record}.${name}`;
  const pickAt = picksOf(pickDeckOfGen(gen, id), rows.length, ctx);
  const heldAt = heldInColumn(gen, id, rows.length, { ...ctx, seed, rows }, { locale, now });
  return {
    name,
    missed: missingTextOf([gen]),
    firmness: firmnessOfGen(gen, locale, ctx),
    keepsAt: (k) => (pickAt(k) === undefined && !heldAt ? KEEP_NOTHING : KEEP_PICK),
    keptAt: (k) => `${String(pickAt(k))}${heldKey(heldAt?.(k))}`,
    flagged: hasFlag(gen),
    redraw: (k, tag, keep) => {
      const row = rows[k] ?? k;
      const stream = `${id}#${tag}`;
      const draw = seekableGen(seed, stream, row);
      const oneRow = redrawCtx({ ...ctx, seed }, row, stream);
      const kept = keep === KEEP_NOTHING ? gen : keepingPick(gen, pickAt(k), heldAt?.(k));
      const dates: CellInstant[] = [];
      const value = buildGenValues(kept, 1, draw, locale, now, oneRow, undefined, dates)[0];
      return { value: value ?? '', separator: listSeparator(gen), instant: dates[0] };
    },
  };
}

/** A cell with a flag column beside it stays: the flag says whether THIS draw was an anomaly. */
export const hasFlag = (gen: GenSpec | undefined): boolean =>
  (gen?.attrs['anomaly_flag'] ?? '').trim() !== '';

/**
 * The cells of a `<uniq>` group; `rows` names the row of each place, which is the row itself when
 * it is left out.
 */
export function uniqCells(members: readonly GroupMember[], rows?: readonly number[]): UniqCells {
  const rowOf = (k: number): number => rows?.[k] ?? k;
  const flagged = members.map(({ spec }) => cellGens(spec).some(hasFlag));
  const at = (m: number, k: number): string => {
    const member = members[m];
    return (member && sequenceValueAt(member.column, rowOf(k))) ?? '';
  };
  return {
    at,
    free: (m, k) => {
      const member = members[m];
      const value = at(m, k);
      if (!member || value === '' || flagged[m] === true || member.missed(value)) return false;
      return member.firmnessAt(rowOf(k)) === DRAWN;
    },
    kept: (m, k) => members[m]?.keptAt(rowOf(k)) ?? '',
    redraw: (m, k, attempt) => {
      const member = members[m];
      return (
        member && unlessBlank(member.redraw(rowOf(k), uniqTag(attempt), KEEP_DEALT), member.missed)
      );
    },
  };
}

/** The cells of a record under `uniq="true"`; `kept` marks the fields that belong to their rows. */
export function recordCells(
  fields: readonly RecordField[],
  columns: readonly (readonly string[])[],
  kept: readonly boolean[] | undefined,
): UniqCells {
  const at = (m: number, k: number): string => columns[m]?.[k] ?? '';
  return {
    at,
    free: (m, k) => {
      const field = fields[m];
      const value = at(m, k);
      if (field?.firmness !== DRAWN || kept?.[m] === true || field.flagged) return false;
      return value !== '' && !field.missed(value);
    },
    kept: (m, k) => fields[m]?.keptAt(k) ?? '',
    redraw: (m, k, attempt) => {
      const field = fields[m];
      return field && unlessBlank(field.redraw(k, uniqTag(attempt), KEEP_PICK), field.missed);
    },
  };
}

const uniqTag = (attempt: number): string => `uq${String(attempt)}`;

const unlessBlank = (cell: DrawnCell, missed: MissingText): DrawnCell | undefined =>
  cell.value === '' || missed(cell.value) ? undefined : cell;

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
  registry: Readonly<Record<string, Sequence>>,
  row: number,
  /** What the row was dealt, when the redraw is to stay with it: the case or the length, and more. */
  { pick, held }: Kept = {},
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
  if (spec.gen) return alone(keepingPick(spec.gen, pick, held));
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
  if (branch) return alone(keepingPick(branch.gen, pick, held));
  const sole = soleItem(spec.items ?? []);
  if (sole) return alone(keepingPick(sole, pick, held));
  let text = '';
  for (const item of spec.items ?? []) {
    if (item.kind === 'text') text += item.text;
    else if (item.kind === 'gen') text += fromGen(keepingPick(item.gen, pick, held));
  }
  return drawnAs([text]);
}

/** What one row of a member was dealt. */
interface Kept {
  readonly pick?: number | undefined;
  readonly held?: readonly HeldElement[] | undefined;
}

/** A cell with the parts that `holds` names as they were, and the others drawn again. */
function redrawLoosest(
  { parts }: CellParts,
  holds: (part: GenPart) => boolean,
  prng: () => number,
  locale: string,
  now: number,
  ctx: SequenceBuildContext,
  row: number,
): DrawnCell {
  let value = '';
  let separator: Separator;
  const instants: CellInstant[] = [];
  for (const part of parts) {
    if (part.kind === 'data') {
      const read = caseDataReader(part.text, ctx.inject, ctx.hasColumn, ctx.valueAt);
      value += read ? read(row) : part.text;
    } else if (holds(part)) {
      value += part.dealt?.text ?? '';
    } else {
      const gen = keepingPick(part.gen, part.dealt?.pick, part.dealt?.held?.());
      const dates = part.sole ? instants : undefined;
      value += buildGenValues(gen, 1, prng, locale, now, ctx, undefined, dates)[0] ?? '';
      if (part.sole) separator = listSeparator(gen);
    }
  }
  return { value, separator, instant: instants[0] };
}

/**
 * The branch this row's subject selects — the FIRST entry whose keys hold the
 * subject's value, else `<default>`, else none, exactly the precedence
 * materializeSwitch uses when it builds the column.
 */
function switchCase(
  switchSpec: SwitchSpec,
  registry: Readonly<Record<string, Sequence>>,
  row: number,
): CaseSpec | undefined {
  const subject = registry[switchSpec.on];
  const key = subject ? (sequenceValueAt(subject, row) ?? '') : '';
  const entry = switchSpec.entries.find((e) => e.keys.includes(key));
  return entry?.value ?? switchSpec.fallback;
}
