/**
 * The date behind a cell's text, for every shape that can print one.
 *
 * A date's cell is a RENDERING: `March 2` has lost the year, `2026-01-19` has lost the time. So a
 * column some `<gen type="date" of="…">` measures from keeps the instant it generated beside the
 * text, and the offset reads that. This holds whatever produced the cell — a plain column, a field
 * of a compound, a branch, a case, a member of a pool, a pack — because each builder hands on the
 * instant of the one `<gen>` that made the whole of the value, the way `list-items.ts` hands on a
 * list's elements. A value put together from several parts is a text, not a date.
 *
 * Only a column that is measured from keeps anything (`measuredColumns`). A streaming column keeps
 * nothing at all: it draws the row again when it is asked.
 */

import { fromEpochMillis, toEpochMillis } from '../date/calendar.js';
import { keepParts, printedParts } from '../date/format.js';
import { poolRefName, type PoolSpec } from './pool.js';
import type { CasePart, CellInstant, GenSpec, Sequence, SequenceSpec } from './types.js';

/**
 * The cell came from a date generator and holds no date: `missing=` blanked it. Not the same as no
 * instant at all, which says the text is all there is to read: `missing_as="N/A"` prints a word
 * nobody may mistake for a date that TDC failed to read.
 */
export const NO_DATE = Number.NEGATIVE_INFINITY;

/** `seq` with the instants of its rows beside it; `rows[i]` is the row `instants[i]` is for. */
export function withInstants(
  seq: Sequence,
  rows: readonly number[],
  instants: readonly CellInstant[] | undefined,
): Sequence {
  if (!instants) return seq;
  const out = new Array<CellInstant>(seq.values.length).fill(undefined);
  rows.forEach((row, i) => {
    out[row] = instants[i];
  });
  return { ...seq, instants: out };
}

/**
 * Where the builder of one sequence puts the dates of its cells: those of the sequence's own value
 * and of each named field, and only of the ones measured from (`columns`).
 */
export class DateKeeper {
  /** The dates behind the sequence's own value, one per row built. */
  public value: CellInstant[] | undefined;
  /** The same for each named field that is measured from. */
  public readonly fields = new Map<string, CellInstant[]>();

  public constructor(
    private readonly columns: ReadonlySet<string> | undefined,
    private readonly name: string,
  ) {}

  /** The array to hand the generator that makes the sequence's own value. */
  public ofValue(): CellInstant[] | undefined {
    if (this.columns?.has(this.name) === true) this.value = [];
    return this.value;
  }

  /** The array to hand a named field's generator. */
  public ofField(field: string): CellInstant[] | undefined {
    if (this.columns?.has(`${this.name}.${field}`) === true) this.fields.set(field, []);
    return this.fields.get(field);
  }
}

/** The column a date offset names in `of=`, or `''` when this generator is not one. */
export function measuredFrom(gen: GenSpec | undefined): string {
  return gen?.type === 'date' ? (gen.attrs['of'] ?? '').trim() : '';
}

/**
 * Every column some date offset measures from, wherever the offset stands — a whole column, a
 * `<case>` at any depth, an `if=` branch, a member of a pool built inside the rows.
 */
export function measuredColumns(specs: readonly SequenceSpec[]): Set<string> {
  const sources = new Set<string>();
  const visit = (gen: GenSpec | undefined): void => {
    const of = measuredFrom(gen);
    if (of !== '') sources.add(of);
  };
  const visitParts = (parts: readonly CasePart[]): void => {
    for (const part of parts) {
      if (part.kind === 'gen') visit(part.gen);
      else if (part.kind === 'mix') for (const c of part.mixSpec.cases) visitParts(c.parts);
      else if (part.kind === 'switch') {
        for (const e of part.switchSpec.entries) visitParts(e.value.parts);
        if (part.switchSpec.fallback) visitParts(part.switchSpec.fallback.parts);
      }
    }
  };
  for (const spec of specs) {
    visit(spec.gen);
    for (const branch of spec.conditional ?? []) visit(branch.gen);
    for (const c of spec.mixSpec?.cases ?? []) visitParts(c.parts);
    for (const e of spec.switchSpec?.entries ?? []) visitParts(e.value.parts);
    if (spec.switchSpec?.fallback) visitParts(spec.switchSpec.fallback.parts);
    // A member of a per-row pool may measure from a column of its row — the visit after the
    // patient's own admission — so that column has to keep its instants too.
    if (spec.rowPool) for (const source of measuredColumns(spec.rowPool.specs)) sources.add(source);
  }
  return sources;
}

/** The `<gen>`s one of which makes the whole value of `column`, a sequence or a field of one. */
function valueGens(specs: readonly SequenceSpec[], column: string): GenSpec[] {
  const gens: GenSpec[] = [];
  const addParts = (parts: readonly CasePart[]): void => {
    for (const part of parts) {
      if (part.kind === 'gen') gens.push(part.gen);
      else if (part.kind === 'mix') for (const c of part.mixSpec.cases) addParts(c.parts);
      else if (part.kind === 'switch') {
        for (const e of part.switchSpec.entries) addParts(e.value.parts);
        if (part.switchSpec.fallback) addParts(part.switchSpec.fallback.parts);
      }
    }
  };
  for (const spec of specs) {
    if (spec.name === column) {
      if (spec.gen) gens.push(spec.gen);
      for (const branch of spec.conditional ?? []) gens.push(branch.gen);
      for (const c of spec.mixSpec?.cases ?? []) addParts(c.parts);
      for (const e of spec.switchSpec?.entries ?? []) addParts(e.value.parts);
      if (spec.switchSpec?.fallback) addParts(spec.switchSpec.fallback.parts);
    }
    for (const field of [...(spec.gens ?? []), ...(spec.items ?? [])]) {
      if ('name' in field && 'gen' in field && `${spec.name}.${field.name}` === column) {
        gens.push(field.gen);
      }
    }
  }
  return gens;
}

/**
 * The date a `per="Day"` pool's members measure from: the one `column` prints, and nothing it
 * does not. Its rows share a table because they print the same Day, and each drew a time of its
 * own that the cell does not show; measured from that, the table would be the first row's to ask.
 *
 * With `format="YYYY-MM-DD"` that is midnight, with `format="YYYY-MM"` the first of the month. A
 * cell whose format is not known here, a pack's, or names no one day, is read as text.
 */
export function printedInstant(
  specs: readonly SequenceSpec[],
  column: string,
): (drawn: CellInstant) => CellInstant {
  // A word or a line of a file has no instant to cut; a pack's or another pool's date has one,
  // and a format this column does not say.
  const parts = new Set<number>();
  for (const gen of valueGens(specs, column)) {
    if (gen.type === 'date') parts.add(printedParts((gen.attrs['format'] ?? '').trim() || 'L'));
    else if (gen.type === 'template' || gen.type === 'pool') parts.add(0);
  }
  const only = parts.size === 1 ? Math.max(...parts) : 0;
  return (drawn) => {
    if (drawn === undefined || drawn === NO_DATE) return drawn;
    return only === 0 ? undefined : toEpochMillis(keepParts(fromEpochMillis(drawn), only));
  };
}

/**
 * The fields of `pool` that `measured` reads through the references among `specs`: with
 * `<gen type="pool" value="Doctors"/>` named `Doc`, the column `Doc.hired` is the field `hired`.
 */
export function measuredFields(
  pool: string,
  specs: readonly SequenceSpec[],
  measured: ReadonlySet<string>,
): Set<string> {
  const fields = new Set<string>();
  for (const spec of specs) {
    if (poolRefName(spec) !== pool) continue;
    const prefix = `${spec.name}.`;
    for (const name of measured) if (name.startsWith(prefix)) fields.add(name.slice(prefix.length));
  }
  return fields;
}

/**
 * For each run-wide pool, the fields measured from by the rows (`specs`), by the pools built inside
 * the rows, and by the pools declared below it. Worked from the last pool up, because a pool sees
 * only the ones above it.
 */
export function measuredPoolFields(
  pools: readonly PoolSpec[],
  specs: readonly SequenceSpec[],
): ReadonlyMap<string, ReadonlySet<string>> {
  const inRows = measuredColumns(specs);
  const readers: { specs: readonly SequenceSpec[]; measured: ReadonlySet<string> }[] = [
    { specs, measured: inRows },
  ];
  for (const { rowPool } of specs) {
    if (!rowPool) continue;
    const own = measuredFields(rowPool.name, specs, inRows);
    readers.push({
      specs: rowPool.specs,
      measured: new Set([...measuredColumns(rowPool.specs), ...own]),
    });
  }
  const wanted = new Map<string, ReadonlySet<string>>();
  for (const pool of [...pools].reverse()) {
    const fields = new Set<string>();
    for (const reader of readers) {
      for (const field of measuredFields(pool.name, reader.specs, reader.measured)) {
        fields.add(field);
      }
    }
    wanted.set(pool.name, fields);
    readers.push({
      specs: pool.specs,
      measured: new Set([...measuredColumns(pool.specs), ...fields]),
    });
  }
  return wanted;
}
