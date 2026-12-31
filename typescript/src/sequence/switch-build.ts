/**
 * Building a `<switch>` in RAM (Engine 1).
 *
 * Split out of build.ts, which had grown past the file-size limit, and this is
 * the piece that earned its own file: a switch is the construct whose branches
 * each own a DIFFERENT SUBSET of the rows.
 */

import { computeParentMask, rowsIn } from './assemble.js';
import { type CellNotes, freshNotes, moveNote } from './cell-notes.js';
import type { SequenceBuildContext } from './context.js';
import { type Separator, switchHoldsList, withItems } from './list-items.js';
import { buildCaseValues, withDealt } from './mix-values.js';
import { absoluteRow, withRows } from './per-row.js';
import { branchCount, branchOf } from './switch-branches.js';
import type {
  CellInstant,
  DealtPart,
  Sequence,
  SequenceRegistry,
  SequenceSpec,
  SwitchSpec,
} from './types.js';
import { sequenceValueAt } from './types.js';

/**
 * Switch sequence (in-memory / Engine 1): per row, the FIRST entry whose keys
 * contain the subject's value wins; no match → the `<default>` (if any), else
 * the row is empty.
 *
 * Each branch is built over THE ROWS THAT CHOSE IT, not over the whole run. It
 * used to be the whole run, and a `<mix percent="20,80">` inside
 * `<case is="Male">` handed out its 20% over ALL the rows, losing the ones that
 * landed on female rows. Measured on 10 rows split 5/5: the branch produced
 * exactly 2 specials every time — over the wrong denominator — and 0, 1 or 2 of
 * them survived. Every fourth run had none at all, while the config plainly
 * asked for one man in five.
 */
export function materializeSwitch(
  spec: SequenceSpec,
  switchSpec: SwitchSpec,
  registry: SequenceRegistry,
  count: number,
  prng: () => number,
  locale: string,
  now: number,
  ctx: SequenceBuildContext,
): Sequence {
  const subject = registry[switchSpec.on];
  const values = new Array<string | undefined>(count).fill(undefined);
  const separators = switchHoldsList(switchSpec) ? new Map<number, Separator>() : undefined;
  const instants = ctx.instantColumns?.has(spec.name)
    ? new Array<CellInstant>(count).fill(undefined)
    : undefined;
  const dealt = ctx.dealtColumns?.has(spec.name)
    ? new Map<number, readonly DealtPart[]>()
    : undefined;
  fillBranches(
    switchSpec,
    spec.name,
    rowsIn(computeParentMask(spec, registry, count)),
    (row) => (subject ? sequenceValueAt(subject, row) : undefined),
    prng,
    locale,
    now,
    ctx,
    { separators: separators && [], instants: instants && [], dealt: dealt && [] },
    (row, value, notes, i) => {
      values[row] = value;
      separators?.set(row, notes?.separators?.[i]);
      if (instants) instants[row] = notes?.instants?.[i];
      dealt?.set(row, notes?.dealt?.[i] ?? []);
    },
  );
  const column = withDealt({ name: spec.name, values, ...(instants ? { instants } : {}) }, dealt);
  return separators ? withItems(column, (row) => separators.get(row)) : column;
}

/**
 * A `<switch>` written inside a `<case>` — the nested form, which contributes a
 * value rather than a column.
 *
 * It splits THE ROWS OF THE BRANCH IT SITS IN. `ctx` already carries those rows
 * and this part's stream name, so position `i` here is the cell the streaming
 * engine resolves at `absoluteRow(ctx, i)`.
 */
export function buildNestedSwitchValues(
  switchSpec: SwitchSpec,
  count: number,
  prng: () => number,
  locale: string,
  now: number,
  ctx: SequenceBuildContext,
  notesOut?: CellNotes,
): string[] {
  const rows = Array.from({ length: count }, (_, i) => absoluteRow(ctx, i));
  const at = new Map(rows.map((row, i) => [row, i]));
  const out = new Array<string>(count).fill('');
  fillBranches(
    switchSpec,
    ctx.streamId ?? '',
    rows,
    (row) => ctx.valueAt?.(switchSpec.on, row),
    prng,
    locale,
    now,
    ctx,
    notesOut,
    (row, value, notes, i) => {
      const position = at.get(row) ?? -1;
      out[position] = value;
      moveNote(notes, i, notesOut, position);
    },
  );
  return out;
}

/**
 * Split `rows` by branch, build each branch over its own, and hand every row its value and the
 * notes its branch made — the kinds `asked` asks for — with the row's place in them.
 */
function fillBranches(
  switchSpec: SwitchSpec,
  streamId: string,
  rows: readonly number[],
  subjectAt: (row: number) => string | undefined,
  prng: () => number,
  locale: string,
  now: number,
  ctx: SequenceBuildContext,
  asked: CellNotes | undefined,
  place: (row: number, value: string, notes: CellNotes | undefined, i: number) => void,
): void {
  const branch = branchOf(switchSpec);
  const taken = Array.from({ length: branchCount(switchSpec) }, (): number[] => []);
  for (const row of rows) taken[branch(subjectAt(row) ?? '')]?.push(row);

  taken.forEach((own, k) => {
    const entry = switchSpec.entries[k];
    const body = entry ? entry.value : switchSpec.fallback;
    // A branch no row chose draws nothing at all.
    if (!body || own.length === 0) return;
    const id = `${streamId}#${entry ? `sw${String(k)}` : 'swdef'}`;
    const notes = freshNotes(asked);
    const over = withRows(ctx, id, own);
    const built = buildCaseValues(body, own.length, prng, locale, now, over, notes);
    own.forEach((row, i) => {
      place(row, built[i] ?? '', notes, i);
    });
  });
}
