/**
 * Object-output helpers for the public TDC class.
 *
 * Text rendering honours <block>/<line>/<data> wrappers. Object output ignores
 * those wrappers and reports the sequence registry as plain JavaScript records,
 * which is the API shape test code normally wants.
 *
 * Both go through `prepareRender`, and that is the whole point of this file being
 * as short as it is. It used to extract the config itself and always build the
 * in-memory engine, which meant two things: a second reading of `<env>` that a new
 * attribute would silently not reach, and `getAt(9_999_999)` materialising ten
 * million rows to hand back one. Now the router picks the engine, exactly as it
 * does for text, and a streaming registry answers one row for the cost of one row.
 */

import { prepareRender } from '../processor/render.js';
import type { RenderOptions } from '../processor/render.js';
import type { DocumentContext } from '../generated/TDCParser.js';
import { checkRowAssertions } from '../sequence/assert.js';
import type { AssertSpec } from '../sequence/assert.js';
import { sequenceValueAt } from '../sequence/types.js';
import { isDrawnName } from '../sequence/drawn-values.js';
import type { Sequence, SequenceRegistry } from '../sequence/index.js';

export type TdcObjectScalar = string | undefined;
export type TdcObjectValue = TdcObjectScalar | Record<string, TdcObjectScalar>;
export type TdcObjectRow = Record<string, TdcObjectValue>;

/**
 * One column of a run.
 *
 * A `Float64Array` when EVERY cell of that column is a finite number, and the
 * plain array otherwise. The rule is deliberately all-or-nothing: a typed array
 * cannot hold "no value", and filling the gaps with NaN would turn a cell that
 * `parent=` switched off into a number nobody generated — the same quiet
 * wrongness `<gen type="formula">` already refuses to produce. So a column with
 * one empty cell, or one label in it, comes back as text and says so by its
 * type.
 */
export type TdcColumn = Float64Array | readonly (string | undefined)[];

/** Every column of a run, keyed by name. A compound, a pool and a pool reference
 *  contribute one key per field, spelled `Name.field`. */
export type TdcColumns = Record<string, TdcColumn>;

interface ObjectRuntime {
  readonly count: number;
  readonly registry: SequenceRegistry;
  readonly columns: readonly ReadableColumn[];
  readonly perRowAsserts: readonly AssertSpec[];
}

interface ReadableColumn {
  /** The full name: `Name`, or `Name.field`. */
  readonly key: string;
  readonly column: Sequence;
  /** The record the value is nested under, for a field of one. */
  readonly owner?: string;
  readonly field: string;
}

/**
 * An `<assert each=>` holds for every row a reader is handed, or the reader
 * refuses — the same promise the text output keeps.
 *
 * These readers used to skip it. `that=` is checked while the run is prepared,
 * so it stopped every reader; `each=` was checked only in the loop that writes
 * TEXT, so `toArray()`, `toColumns()`, `iterate()` and `getAt()` handed back the
 * rows that failed it without a word — a config that looked verified, read the
 * way test code reads it, verified nothing.
 *
 * What each reader checks is what it hands back: `toArray()` and `toColumns()`
 * every row, `iterate()` each row just before yielding it (stopping where the
 * text would), `getAt(i)` row `i` alone — checking the others would cost what
 * `getAt` exists not to cost, and the row it returns is the one the claim is
 * about.
 */
function checkRow(runtime: ObjectRuntime, index: number): void {
  if (runtime.perRowAsserts.length > 0) {
    checkRowAssertions(runtime.perRowAsserts, runtime.registry, index);
  }
}

function checkEveryRow(runtime: ObjectRuntime): void {
  if (runtime.perRowAsserts.length === 0) return;
  for (let index = 0; index < runtime.count; index++) checkRow(runtime, index);
}

export function materializeObjectRows(
  document: DocumentContext,
  options: RenderOptions = {},
): TdcObjectRow[] {
  const runtime = materializeObjectRuntime(document, options);
  checkEveryRow(runtime);
  return Array.from({ length: runtime.count }, (_, index) => objectRowAt(runtime, index));
}

export function* iterateObjectRows(
  document: DocumentContext,
  options: RenderOptions = {},
): Generator<TdcObjectRow, void, void> {
  const runtime = materializeObjectRuntime(document, options);
  for (let index = 0; index < runtime.count; index++) {
    checkRow(runtime, index);
    yield objectRowAt(runtime, index);
  }
}

export function getObjectRowAt(
  document: DocumentContext,
  index: number,
  options: RenderOptions = {},
): TdcObjectRow {
  if (!Number.isSafeInteger(index) || index < 0) {
    throw new RangeError(`TDC.getAt: index must be a non-negative integer, got ${String(index)}`);
  }
  const runtime = materializeObjectRuntime(document, options);
  if (index >= runtime.count) {
    throw new RangeError(
      `TDC.getAt: index ${String(index)} is out of range for count ${String(runtime.count)}`,
    );
  }
  checkRow(runtime, index);
  return objectRowAt(runtime, index);
}

function materializeObjectRuntime(
  document: DocumentContext,
  options: RenderOptions,
): ObjectRuntime {
  const prepared = prepareRender(document, options);
  return {
    count: prepared.env.count,
    registry: prepared.registry,
    columns: readableColumns(prepared.registry),
    perRowAsserts: prepared.perRowAsserts,
  };
}

function objectRowAt(runtime: ObjectRuntime, index: number): TdcObjectRow {
  const row: TdcObjectRow = {};
  for (const { key, owner, field, column } of runtime.columns) {
    const value = sequenceValueAt(column, index);
    if (owner === undefined) {
      row[key] = value;
      continue;
    }
    const nested = row[owner] as Record<string, TdcObjectScalar> | undefined;
    if (nested === undefined) row[owner] = { [field]: value };
    else nested[field] = value;
  }
  return row;
}

/**
 * Every column of the run, under the name a config reads it by.
 *
 * Out of the registry and not out of the declared sequences, because a run makes columns no
 * `<sequence>` declares: the one an `anomaly_flag=` or a mix's `flag=` names, the fields and the
 * `_length` of a `<pool per=…>`, a named part of a composed value. Left out are the built-in rows
 * (`_count`), what a column drew before its cell was changed, and a pool's own name, which holds
 * a table and no value.
 */
function readableColumns(registry: SequenceRegistry): ReadableColumn[] {
  const named = Object.entries(registry).filter(
    ([key, column]) => !key.startsWith('_') && !isDrawnName(key) && column.rowPool === undefined,
  );
  const names = new Set(named.map(([key]) => key));
  return named.map(([key, column]) => {
    const dot = key.indexOf('.');
    const owner = dot < 0 ? undefined : key.slice(0, dot);
    // `T` and `T.f` both hold a value when `T` is composed of parts, and one key cannot be the
    // text and the record of its parts. The text keeps the name; a part stays under its full one.
    return owner === undefined || names.has(owner)
      ? { key, column, field: key }
      : { key, column, owner, field: key.slice(dot + 1) };
  });
}

/**
 * Materialise the run as columns rather than rows.
 *
 * The rows API hands back strings, so a caller wanting numbers parses them back
 * — and a caller generating thousands of windows writes the same `split(',')`
 * and `Number()` every time. This gives them the column directly.
 *
 * Worth knowing what it is NOT: a way to skip the number-to-string conversion.
 * Sequences hold their values as text, so this parses them, and the conversion
 * still happens. Measured on a 3,600-row window of six formula columns, the
 * round trip is 0.54 ms against 22 ms of generation — 2.4 per cent. This is for
 * the ergonomics and for not building a 140 KB string per window, not for
 * speed.
 */
export function materializeColumns(
  document: DocumentContext,
  options: RenderOptions = {},
): TdcColumns {
  const runtime = materializeObjectRuntime(document, options);
  checkEveryRow(runtime);
  const out: TdcColumns = {};
  for (const { key, column } of runtime.columns) {
    const text = new Array<string | undefined>(runtime.count);
    let numeric = true;
    for (let i = 0; i < runtime.count; i++) {
      const value = sequenceValueAt(column, i);
      text[i] = value;
      if (numeric) {
        // `Number('')` is 0 and `Number(undefined)` is NaN — neither is a value
        // this column produced, so both disqualify it from being numeric.
        if (value === undefined || value === '') numeric = false;
        else if (!Number.isFinite(Number(value))) numeric = false;
      }
    }
    if (!numeric) {
      out[key] = text;
      continue;
    }
    const nums = new Float64Array(runtime.count);
    for (let i = 0; i < runtime.count; i++) nums[i] = Number(text[i]);
    out[key] = nums;
  }
  return out;
}
