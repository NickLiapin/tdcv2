/**
 * `<gen type="date" of="Admitted" plus="3..10d">` — a date measured from another date.
 *
 * The interval is in almost every real record — admitted and discharged, ordered
 * and shipped, issued and expires, the start and end of a shift — and it could
 * not be said at all. Two independent date columns put the discharge BEFORE the
 * admission on a third of the rows, and the workaround people reach for,
 * non-overlapping windows ("admitted in January, discharged April to June"),
 * throws away exactly what the interval is for: its length, and how that length
 * is distributed. "Most stay a week, a few stay months" had no way to be written.
 *
 * ── Why it is not a generator ─────────────────────────────────────────────────
 *
 * A `Generator` is `(count, prng) => string[]` and sees no other column, by
 * design — that is what makes a column's values a function of the seed and the
 * row index alone. This reads a sibling, so it is built here beside `running`
 * and `stat`, in declaration order, which is also why `of=` must name a column
 * declared ABOVE it.
 *
 * ── What it costs ─────────────────────────────────────────────────────────────
 *
 * Unlike `running` and `stat`, row i's answer needs only row i of the source —
 * nothing accumulates and nothing waits for the last row. It is refused by the
 * streaming builder today all the same, because the streaming path has no way to
 * read a sibling column lazily (the same reason a dynamic template defers), and
 * the router hands the config to the in-memory engine. That is a limit of the
 * plumbing rather than of the idea, and it is the one worth lifting first if
 * these configs turn out to be large.
 */

import { formatDateTime, parseDateTimeStrict } from '../date/index.js';
import { drawnDate, keepDate, partsOf } from '../date/kept.js';
import type { PlainDateTime } from '../date/index.js';
import {
  addStep,
  applyOffset,
  inPrintableYears,
  parseColumnOffset,
  parseOffset,
} from '../date/calendar.js';
import type { ColumnOffset, OffsetSpec } from '../date/calendar.js';
import { parentRowFilter } from './assemble.js';
import { drawIndex } from '../prng/random.js';
import { seekableGen } from '../prng/seekable.js';
import { measuredFrom, NO_DATE } from './instants.js';
import { sequenceInstantAt, sequenceValueAt } from './types.js';
import type { CellInstant, Sequence, SequenceSpec } from './types.js';

/** A source column an offset cannot read. */
export class DateOffsetError extends Error {
  public override readonly name = 'DateOffsetError';
}

/** The column this date is measured from, or `''` when the generator did not say. */
export function offsetOf(spec: SequenceSpec): string {
  return measuredFrom(spec.gen);
}

/** True when this `<gen type="date">` is an offset rather than a draw. */
export function isDateOffset(spec: SequenceSpec): boolean {
  return offsetOf(spec) !== '';
}

/**
 * Publish the offset column.
 *
 * One draw per row, and only when the offset is a RANGE: `plus="7d"` is a fixed
 * distance and consumes no randomness at all, so a config that pins the interval
 * leaves every other column exactly where it was.
 *
 * A row whose source is empty — outside a parent filter, or a source that was
 * itself filtered — stays empty. There is no date to measure from, and inventing
 * one would put a value in a cell the config said should have none.
 */
export function registerDateOffset(
  spec: SequenceSpec,
  registry: Record<string, Sequence>,
  count: number,
  seed: string,
  locale: string,
  instantColumns?: ReadonlySet<string>,
): void {
  const source = registry[offsetOf(spec)];
  if (!source) return; // unknown column — the validator reports it

  const attrs = spec.gen?.attrs ?? {};
  const parsed = parseOffset(attrs['plus']);
  const byColumn = parsed.ok ? undefined : parseColumnOffset(attrs['plus']);
  // A bad plus=, or a column nobody declared, is a diagnostic, not a crash.
  if (!parsed.ok && !byColumn) return;
  const distance = byColumn ? registry[byColumn.column] : undefined;
  if (byColumn && !distance) return;

  const format = (attrs['format'] ?? '').trim() || 'L';
  // Its own `local=` first, as on any other date: the offset is a date this column prints, and
  // the language it prints in is the column's to choose, not the environment's.
  const printIn = attrs['local'] ?? locale;
  const values = new Array<string | undefined>(count);
  // An offset is itself a date this engine produced, so it keeps its own value
  // when a THIRD column measures from it — signed, expires a year later, remind
  // a month before that. Without this the chain would break at the second link,
  // and break by reading the text of a cell whose format the config chose for a
  // human to read.
  const instants = instantColumns?.has(spec.name)
    ? new Array<CellInstant>(count).fill(undefined)
    : undefined;
  const parts = instants ? partsOf(format) : 0;

  const keep = parentRowFilter(spec, registry);
  for (let i = 0; i < count; i++) {
    const from = sequenceValueAt(source, i);
    if (from === undefined || from.trim() === '') {
      values[i] = undefined;
      continue;
    }
    const start = startOfRow(spec.name, offsetOf(spec), instantReader(source), i, from);
    if (!start) {
      values[i] = undefined;
      continue;
    }
    let landed: PlainDateTime;
    if (byColumn && distance) {
      const steps = stepsFromColumn(spec.name, byColumn, sequenceValueAt(distance, i), i);
      if (steps === undefined) {
        values[i] = undefined;
        continue;
      }
      landed = addStep(start, byColumn.unit, steps);
    } else if (parsed.ok) {
      landed = applyOffset(start, parsed.offset, offsetSteps(parsed.offset, seed, spec.name, i));
    } else continue;
    if (!inPrintableYears(landed)) {
      // A row the parent filter blanks below has no date to refuse.
      if (keep && !keep(i)) continue;
      throw outsideTheCalendar(spec.name, i);
    }
    if (instants) instants[i] = keepDate(landed, parts);
    values[i] = formatDateTime(landed, format, printIn);
  }
  // `parent=` blanks the rows its parent did not pick. Applied AFTER the loop rather
  // than by skipping those rows: a ranged offset draws once per row, and drawing on
  // every row keeps the picked rows' dates — and every column after this one —
  // exactly where they were before the filter was honoured.
  if (keep) {
    for (let i = 0; i < count; i++) {
      if (keep(i)) continue;
      values[i] = undefined;
      if (instants) instants[i] = undefined;
    }
  }
  registry[spec.name] = instants
    ? { name: spec.name, values, instants }
    : { name: spec.name, values };
}

/**
 * The date row `i` is measured FROM, or `undefined` when the row has none.
 *
 * Three readings, in this order:
 *
 *   1. **The instant the cell was printed from.** A date this engine generated
 *      is remembered, so the offset works from the value and `format=` is free
 *      to be anything at all — the cell may read `March 2` or `02.03.2026` and
 *      the arithmetic is the same either way. This is the whole point of keeping
 *      the value beside its rendering.
 *   2. **A date generator's cell with no date in it.** `missing="0.1"` blanked
 *      it, perhaps with a word (`missing_as="N/A"`). The offset has nothing to
 *      measure and the cell stays empty — the same answer a parent filter gets,
 *      and the reason this is worth distinguishing from a text it cannot read.
 *   3. **The text, read as ISO.** A cell no date generator made — a line of a
 *      file, a word of a list — has only its spelling. The ISO form has one
 *      reading in every locale, so it is accepted; anything else is refused
 *      rather than guessed at, because `02/03/2026` is the 2nd of March in one
 *      locale and the 3rd of February in another, and picking one silently
 *      would put a wrong date in a column that looks right.
 *
 * Asked cell by cell, because one column can hold both kinds: one `<case>` draws a date and the
 * other prints a fixed one.
 */
export function startOfRow(
  column: string,
  of: string,
  instantAt: ((row: number) => CellInstant) | undefined,
  i: number,
  from: string,
): PlainDateTime | undefined {
  const instant = instantAt?.(i);
  if (instant === NO_DATE) return undefined;
  if (instant !== undefined) return drawnDate(instant);
  try {
    return parseDateTimeStrict(from.trim()).value;
  } catch {
    throw new DateOffsetError(
      `date offset ("${column}"): "${from}" in column "${of}" is not a date ` +
        'this can measure from. A date TDC generated carries its own value and any format= ' +
        'works; one read from a file or a pack has only its text, and only the ISO form ' +
        '(YYYY-MM-DD) means the same thing in every locale.',
    );
  }
}

/** Row `i`'s instant, when `source` kept them — the first reading `startOfRow` tries. */
export function instantReader(source: Sequence): ((row: number) => CellInstant) | undefined {
  return source.instants || source.instantAt ? (row) => sequenceInstantAt(source, row) : undefined;
}

/**
 * The refusal for an offset that carries row `i` past year 1 or year 9999.
 *
 * Refused rather than printed: a four-digit year has no spelling for year 0 or year 10000,
 * and the calendar has no agreed day before year 1, so the answers that came out there —
 * `0000`, `00-1`, `10002`, a day apart between two implementations — were not dates anyone
 * could use.
 */
export function outsideTheCalendar(column: string, i: number): DateOffsetError {
  return new DateOffsetError(
    `date offset ("${column}"): on row ${String(i + 1)} the date lands outside the years 1 to ` +
      '9999, and a date prints with a four-digit year. Shorten plus=, or keep the column it is ' +
      'measured from further from the edge of the calendar.',
  );
}

/**
 * How many steps row `i` moves when `plus=` names a column, or `undefined` when its cell is
 * empty — `missing=` blanked it, or a parent filter left the row without one — and the date
 * stays empty with it, as it does when the date it is measured from is missing.
 *
 * Only a whole number is a distance. A decimal is refused rather than rounded: `1.5` hours is
 * ninety minutes, and silently landing on one or two hours would put a wrong time in a column
 * that looks right. No draw is taken, so adding such a column moves no other value.
 */
export function stepsFromColumn(
  column: string,
  offset: ColumnOffset,
  cell: string | undefined,
  i: number,
): number | undefined {
  const text = (cell ?? '').trim();
  if (text === '') return undefined;
  const n = /^-?[0-9]+$/.test(text) ? Number(text) : Number.NaN;
  if (!Number.isSafeInteger(n)) {
    throw new DateOffsetError(
      `date offset ("${column}"): "${text}" in column "${offset.column}" on row ${String(i + 1)} is ` +
        'not a whole number. plus= reads the distance from that column, so it has to hold ' +
        'one — 15, -3, 120; for a fraction of an hour, count in minutes.',
    );
  }
  return offset.sign * n;
}

/**
 * How many steps row `i` of the offset column `column` moves under a ranged `plus=`.
 *
 * The draw comes from the column's own stream keyed by the row — the scheme every other drawn
 * column uses. It used to come from the one stream the in-memory engine threads through the
 * whole config, in declaration order, which had two costs: another ranged offset added ABOVE
 * moved every value here, and row 5,000,000 could not be computed without the 4,999,999 before
 * it, so a config holding a date offset could not stream at all.
 */
export function offsetSteps(offset: OffsetSpec, seed: string, column: string, i: number): number {
  return drawSteps(offset, seekableGen(seed, column, i));
}

/**
 * How many steps this row moves.
 *
 * A fixed offset takes no draw, which is what lets `plus="7d"` be added to a
 * config without shifting any other column. A range takes one, or two when it holds
 * more steps than one draw can name (see `drawIndex`).
 */
export function drawSteps(offset: OffsetSpec, prng: () => number): number {
  if (offset.lo === offset.hi) return offset.lo;
  return offset.lo + drawIndex(offset.hi - offset.lo + 1, prng);
}

/**
 * The offset column for the streaming engines: row `i` is measured from row `i` of its source
 * and nothing else, with the same keyed draw the in-memory engine makes — so the bytes are the
 * in-memory engine's, row by row. The landed date is kept for the last row asked, so the text
 * and the instant a later offset reads cost one measurement between them.
 */
export function lazyDateOffset(
  spec: SequenceSpec,
  registry: Record<string, Sequence>,
  seed: string,
  locale: string,
): Sequence {
  const attrs = spec.gen?.attrs ?? {};
  const of = offsetOf(spec);
  const parsed = parseOffset(attrs['plus']);
  const byColumn = parsed.ok ? undefined : parseColumnOffset(attrs['plus']);
  const format = (attrs['format'] ?? '').trim() || 'L';
  const printIn = attrs['local'] ?? locale;
  const keep = parentRowFilter(spec, registry);
  let lastRow = -1;
  let last: PlainDateTime | undefined;
  const landedAt = (i: number): PlainDateTime | undefined => {
    if (i === lastRow) return last;
    lastRow = i;
    last = undefined;
    const source = registry[of];
    if (!source || (keep && !keep(i))) return undefined;
    const from = sequenceValueAt(source, i);
    if (from === undefined || from.trim() === '') return undefined;
    const start = startOfRow(spec.name, of, instantReader(source), i, from);
    if (!start) return undefined;
    let landed: PlainDateTime;
    if (byColumn) {
      const distance = registry[byColumn.column];
      const steps = distance
        ? stepsFromColumn(spec.name, byColumn, sequenceValueAt(distance, i), i)
        : undefined;
      if (steps === undefined) return undefined;
      landed = addStep(start, byColumn.unit, steps);
    } else if (parsed.ok) {
      landed = applyOffset(start, parsed.offset, offsetSteps(parsed.offset, seed, spec.name, i));
    } else return undefined;
    if (!inPrintableYears(landed)) throw outsideTheCalendar(spec.name, i);
    last = landed;
    return landed;
  };
  return {
    name: spec.name,
    values: [],
    resolve: (i) => {
      const landed = landedAt(i);
      return landed ? formatDateTime(landed, format, printIn) : undefined;
    },
    instantAt: (i) => {
      const landed = landedAt(i);
      return landed ? keepDate(landed, partsOf(format)) : undefined;
    },
  };
}
