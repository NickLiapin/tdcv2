/**
 * What a build says about each of its cells beside the text: what joins the list the cell holds
 * (`list-items.ts`) and the date it was printed from (`instants.ts`).
 *
 * A `<mix>` and a `<switch>` hand their cells up through as many levels as the config nests them,
 * and both notes travel the same way: a note belongs to a cell only when ONE part made the whole
 * of it. A note nobody asked for is not collected — the caller leaves its array out.
 */

import { isSolePart, listSeparator, type Separator } from './list-items.js';
import type { CasePart, CaseSpec, CellInstant, GenSpec } from './types.js';

export interface CellNotes {
  readonly separators?: Separator[] | undefined;
  readonly instants?: CellInstant[] | undefined;
}

/** Empty notes of the kinds `like` asks for; nothing when it asks for none. */
export function freshNotes(like: CellNotes | undefined): CellNotes | undefined {
  if (!like?.separators && !like?.instants) return undefined;
  return {
    separators: like.separators && [],
    instants: like.instants && [],
  };
}

/** `notes` for a part that is the whole of its case's value; nothing for any other part. */
export function partNotes(
  notes: CellNotes | undefined,
  spec: CaseSpec,
  part: CasePart,
): CellNotes | undefined {
  return isSolePart(spec, part) ? notes : undefined;
}

/** Say of `count` cells that `gen` made each of them, alone. */
export function noteSeparators(notes: CellNotes | undefined, gen: GenSpec, count: number): void {
  const separators = notes?.separators;
  if (!separators) return;
  const separator = listSeparator(gen);
  for (let i = 0; i < count; i++) separators[i] = separator;
}

/** What `from` says of cell `i` is what `to` says of cell `at`. */
export function moveNote(
  from: CellNotes | undefined,
  i: number,
  to: CellNotes | undefined,
  at: number,
): void {
  if (to?.separators) to.separators[at] = from?.separators?.[i];
  if (to?.instants) to.instants[at] = from?.instants?.[i];
}
