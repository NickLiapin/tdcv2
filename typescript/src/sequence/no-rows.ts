import type { Sequence, SequenceRegistry } from './types.js';

/** What the built-ins say of a run that has no row: nothing was counted, and no row is the first. */
const BUILT_INS: Readonly<Record<string, string>> = {
  _count: '0',
  _first: 'false',
  _last: 'false',
  _total: '0',
};

/**
 * The registry of a run of 0 rows, as `<before>`, `<after>` and `<assert that=>` read it.
 *
 * Those are the only readers such a run has, and there is no row for them to read: every column is
 * blank. Without this a streaming column answered for row 1, which the run does not have, and a
 * materialized one had no cell to give at all.
 */
export function withoutRows(registry: SequenceRegistry): SequenceRegistry {
  const out: Record<string, Sequence> = {};
  for (const [name, column] of Object.entries(registry)) {
    // The own name of a `<pool per=…>` holds the row's table and never a value.
    if (column.rowPool === undefined) out[name] = { name, values: [BUILT_INS[name]] };
  }
  return out;
}
