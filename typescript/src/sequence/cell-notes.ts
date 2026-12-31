/**
 * What a build says about each of its cells beside the text: what joins the list the cell holds
 * (`list-items.ts`), the date it was printed from (`instants.ts`), and what each part of it was dealt
 * (`dealt-parts.ts`).
 *
 * A `<mix>` and a `<switch>` hand their cells up through as many levels as the config nests them,
 * and the notes travel the same way. The first two belong to a cell only when ONE part made the
 * whole of it; the last collects every part. A note nobody asked for is not collected — the caller
 * leaves its array out.
 */

import { isSolePart, listSeparator, type Separator } from './list-items.js';
import type { CasePart, CaseSpec, CellInstant, DealtPart, GenSpec } from './types.js';

export interface CellNotes {
  readonly separators?: Separator[] | undefined;
  readonly instants?: CellInstant[] | undefined;
  readonly dealt?: DealtPart[][] | undefined;
}

/** Empty notes of the kinds `like` asks for; nothing when it asks for none. */
export function freshNotes(like: CellNotes | undefined): CellNotes | undefined {
  if (!like?.separators && !like?.instants && !like?.dealt) return undefined;
  return {
    separators: like.separators && [],
    instants: like.instants && [],
    dealt: like.dealt && [],
  };
}

/** `notes` for a part that is the whole of its case's value; any other says only what it was dealt. */
export function partNotes(
  notes: CellNotes | undefined,
  spec: CaseSpec,
  part: CasePart,
): CellNotes | undefined {
  if (isSolePart(spec, part)) return notes;
  return notes?.dealt && { dealt: notes.dealt };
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
  const dealt = from?.dealt?.[i];
  if (to?.dealt && dealt) (to.dealt[at] ??= []).push(...dealt);
}

/** Say what one more part of cell `i` was dealt. */
export function noteDealt(notes: CellNotes | undefined, i: number, part: DealtPart): void {
  if (notes?.dealt) (notes.dealt[i] ??= []).push(part);
}
