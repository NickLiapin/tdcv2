/**
 * The compute-sequence variant of engine 1, on its own because it needs none of
 * the engine's machinery — no PRNG, no locale, no clock. That is the whole point
 * of `<compute>`: it is a pure function of columns that already exist, so it can
 * be read, tested and reasoned about without any of the draw apparatus around it.
 */

import { ComputeError, evaluateCompute } from '../compute/index.js';
import type { OpenCloseElementContext } from '../generated/TDCParser.js';

import { parentRowFilter } from './assemble.js';
import {
  type ComputeSpec,
  type Sequence,
  type SequenceRegistry,
  type SequenceSpec,
  sequenceValueAt,
} from './types.js';

/**
 * Materialize a compute sequence: evaluate the pure `<compute>` tree once per
 * row, resolving `<field name="X"/>` to `${{X}}`'s value at that row (any
 * sequence already in the registry). Consumes no PRNG state, so it never
 * perturbs the deterministic stream of sibling generators.
 */
export function materializeCompute(
  spec: SequenceSpec,
  compute: ComputeSpec,
  registry: SequenceRegistry,
  count: number,
): Sequence {
  const cell = computeCell(spec, compute, registry);
  return { name: spec.name, values: Array.from({ length: count }, (_, i) => cell(i)) };
}

/**
 * A `<compute>` column as a question about one row, asked of `registry` when the row is.
 * Undefined on a row its `parent=` leaves out, where nothing is computed.
 */
export function computeCell(
  spec: SequenceSpec,
  compute: ComputeSpec,
  registry: SequenceRegistry,
): (i: number) => string | undefined {
  const keep = parentRowFilter(spec, registry);
  return (i) =>
    keep && !keep(i) ? undefined : computeRow(spec.name, compute.node, i, fieldsOfRow(registry, i));
}

/**
 * What `<field name="…"/>` reads on row `i`. A cell left empty by `parent=`, an `if=` or a
 * `<switch>` is empty text, as one blanked by `missing=` is. Undefined means no such column.
 */
export function fieldsOfRow(
  registry: SequenceRegistry,
  i: number,
): (fieldName: string) => string | undefined {
  return (fieldName) => {
    const seq = registry[fieldName];
    return seq ? (sequenceValueAt(seq, i) ?? '') : undefined;
  };
}

/**
 * One row of a `<compute>` column, with a failure that says where it happened.
 *
 * `check` cannot see a run-time failure coming — `<at>` past the end of a list depends on
 * what the row drew — so the message is all the reader gets, and `<at>: index 1 is out of
 * range` alone left a config with ten `<compute>` columns to be searched by hand. Every engine
 * evaluates a row through here, so all of them name the column and the row the same way.
 */
function computeRow(
  column: string,
  node: OpenCloseElementContext,
  row: number,
  read: (fieldName: string) => string | undefined,
): string {
  try {
    return evaluateCompute(node, read);
  } catch (error) {
    if (!(error instanceof ComputeError)) throw error;
    throw new ComputeError(`compute ("${column}") on row ${String(row + 1)}: ${error.message}`);
  }
}
