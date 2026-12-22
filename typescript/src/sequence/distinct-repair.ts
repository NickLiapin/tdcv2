/**
 * The one loop behind every `<distinct>`: settle a cell against what its row already holds.
 *
 * Four places repair a row — the fields of a compound and the members of an env-level group, each
 * on the in-memory and on the streaming engines — and a list under `distinct="true"` repairs its
 * elements the same way. They read different streams and refuse in different words; the rule is
 * here, once.
 *
 * The rule about blanks is the part worth stating. **A blank is not a value**, so two of them on a
 * row do not collide, wherever they came from: `parent=`, a `<switch>` with no match, `missing=`.
 * And `missing=` keeps its share only if a redraw cannot move it: the cell that collided held a
 * value, so a redraw that `missing=` blanked is no answer and the next attempt is asked. Counted as
 * a collision instead, two members blank on 60% of rows came out blank on 60% and 28%, and a pair
 * blank on the same condition stopped the run.
 */

import { genFormatter } from '../format/transforms.js';
import { parseMissing } from '../generators/missing.js';

import { isSolePart, soleItem } from './list-items.js';
import type { CaseSpec, GenSpec, SequenceSpec } from './types.js';

/** Redraws that gave a value, all of them taken, before a `<distinct>` cell is given up. */
export const DISTINCT_FUSE = 1000;

/**
 * Redraws of any kind. Only `missing=` close to 1 comes near it: an attempt it blanked says nothing
 * about whether the source has another value, so those are not counted against the fuse.
 */
const DISTINCT_ATTEMPTS = 100_000;

/** Is this text what `missing=` leaves in the cell? */
export type MissingText = (text: string) => boolean;

const NEVER: MissingText = () => false;

/**
 * What `missing=` prints in a cell these generators fill on their own — its token, after `mask=`
 * and `case=` had their turn at it.
 */
export function missingTextOf(gens: readonly (GenSpec | undefined)[]): MissingText {
  if (gens.every((gen) => gen?.attrs['missing'] === undefined)) return NEVER;
  const texts = new Set<string>();
  for (const gen of gens) {
    const missing = gen && parseMissing(gen.attrs);
    if (!missing || missing.p <= 0) continue;
    const fmt = genFormatter(gen.attrs['mask'], gen.attrs['case']);
    texts.add(fmt ? fmt(missing.token) : missing.token);
  }
  return (text) => texts.has(text);
}

/** The generators that can fill a whole cell of this member of a group, whatever its shape. */
export function cellGens(spec: SequenceSpec): (GenSpec | undefined)[] {
  return [
    spec.gen,
    ...(spec.conditional ?? []).map((branch) => branch.gen),
    soleItem(spec.items ?? []),
    ...(spec.mixSpec?.cases ?? []).flatMap(caseGens),
    ...(spec.switchSpec?.entries ?? []).flatMap((entry) => caseGens(entry.value)),
    ...(spec.switchSpec?.fallback ? caseGens(spec.switchSpec.fallback) : []),
  ];
}

function caseGens(spec: CaseSpec): (GenSpec | undefined)[] {
  const part = spec.parts.find((p) => isSolePart(spec, p));
  if (part?.kind === 'gen') return [part.gen];
  if (part?.kind === 'mix') return part.mixSpec.cases.flatMap(caseGens);
  if (part?.kind !== 'switch') return [];
  const { entries, fallback } = part.switchSpec;
  return [...entries.map((entry) => entry.value), ...(fallback ? [fallback] : [])].flatMap(
    caseGens,
  );
}

/**
 * The cell as its row keeps it: `value`, or the first redraw nothing in `seen` holds. `redraw` is
 * told the attempt, 1 and up, which names the stream it draws on. `seen` takes what was settled.
 */
export function settleDistinct(
  seen: Set<string>,
  value: string,
  missed: MissingText,
  redraw: (attempt: number) => string,
  refuse: (attempts: number) => Error,
): string {
  if (value === '' || missed(value)) return value;
  const settled = seen.has(value)
    ? redrawFresh((text) => seen.has(text), missed, DISTINCT_FUSE, redraw, refuse).value
    : value;
  if (settled !== '') seen.add(settled);
  return settled;
}

/** The first redraw that `missing=` left alone and `taken` does not know, with its attempt. */
export function redrawFresh(
  taken: (text: string) => boolean,
  missed: MissingText,
  fuse: number,
  redraw: (attempt: number) => string,
  refuse: (attempts: number) => Error,
): { readonly value: string; readonly attempt: number } {
  let tried = 0;
  for (let attempt = 1; attempt <= DISTINCT_ATTEMPTS; attempt++) {
    const value = redraw(attempt);
    if (missed(value)) continue;
    if (!taken(value)) return { value, attempt };
    tried += 1;
    if (tried === fuse) throw refuse(fuse);
  }
  throw refuse(DISTINCT_ATTEMPTS);
}
