/**
 * A `repeat=` column's elements, beside its joined text.
 *
 * A list cell is stored as text joined with its separator, because that is what a line prints.
 * The list functions of an expression — `sum`, `count`, `at` — want the elements, and used to
 * get the text: `sum(Prices)` added up one string, `count(Prices)` was 1 whatever the row held,
 * and `at(Prices, 0)` was refused outright. A column that knows it is a list now says so, and
 * those functions read the elements; everything else still reads the text, as before.
 *
 * A per-row pool's fields carry their exact elements from the table itself (see `row-pool.ts`).
 * A `repeat=` column can only split its own text — an element holding its separator is two
 * elements here, as it always was in a printed list.
 */

import { parseRepeat } from './repeat.js';
import { sequenceValueAt, type Sequence, type SequenceSpec } from './types.js';

/** `seq` with its elements beside it when `spec` repeats; unchanged otherwise. */
export function withListItems(spec: SequenceSpec, seq: Sequence): Sequence {
  const repeat = spec.gen ? parseRepeat(spec.gen.attrs) : undefined;
  if (!repeat || seq.items) return seq;
  const separator = repeat.separator;
  return {
    ...seq,
    items: (row) => {
      const cell = sequenceValueAt(seq, row);
      return cell === undefined || cell === '' ? [] : cell.split(separator);
    },
  };
}
