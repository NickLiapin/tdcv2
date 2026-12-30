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

import type { Firmness } from './distinct-shares.js';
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

/** One member's cell on one row of a `<distinct>`. */
export interface RowCell<T extends { readonly value: string }> {
  readonly value: string;
  /** How firmly it stands where another cell holds its text: the highest is drawn again first. */
  readonly firmness: Firmness;
  readonly missed: MissingText;
  /**
   * Draws the cell again, on the stream the attempt names. `keep` holds it to the case its mix
   * dealt the row, or to the length group, so that the redraw moves no share.
   */
  readonly redraw: (attempt: number, keep: boolean) => T;
  readonly refuse: (attempts: number) => Error;
}

/** Redraws a drawn cell is given before the others are asked to make room for it. */
const FIRST_TRIES = 100;

/** Do two of these texts repeat? A blank repeats nothing. */
export function repeatsOnRow(values: readonly (string | undefined)[]): boolean {
  for (let m = 1; m < values.length; m++) {
    const value = values[m];
    if (value !== undefined && value !== '' && values.indexOf(value) < m) return true;
  }
  return false;
}

/**
 * Settle a row: what each cell was drawn as again, undefined for one that keeps its value.
 *
 * The firmest cell is settled first and the others make way, in the order they are declared. A cell
 * that finds nothing else to be — one value in its source, a case of plain text — is then settled
 * before all the others that can move, and they make way for it. Only when that has been tried too
 * may a redraw leave its case, and only then is the row refused.
 */
export function settleRow<T extends { readonly value: string }>(
  cells: readonly RowCell<T>[],
): (T | undefined)[] {
  let order = cells.map((_, m) => m);
  order.sort((x, y) => (cells[x]?.firmness ?? 0) - (cells[y]?.firmness ?? 0) || x - y);
  const fixed = order.filter((m) => cells[m]?.firmness === 0);
  const first = new Set<number>();
  const free = new Set<number>();
  for (;;) {
    const { stuck, tries, drawn } = settleInOrder(cells, order, first, free);
    if (!stuck) return drawn;
    const m = cells.indexOf(stuck);
    if (!first.has(m)) {
      first.add(m);
      const before = stuck.firmness === 0 ? [] : fixed;
      order = [...before, m, ...order.filter((other) => other !== m && !before.includes(other))];
    } else if (stuck.firmness === 2 && !free.has(m)) {
      free.add(m);
    } else {
      throw stuck.refuse(tries);
    }
  }
}

/** One pass over the row, up to the cell that found nothing in `tries` redraws when there is one. */
function settleInOrder<T extends { readonly value: string }>(
  cells: readonly RowCell<T>[],
  order: readonly number[],
  first: ReadonlySet<number>,
  free: ReadonlySet<number>,
): { drawn: (T | undefined)[]; stuck?: RowCell<T>; tries: number } {
  const drawn = cells.map((): T | undefined => undefined);
  const seen = new Set<string>();
  for (const m of order) {
    const cell = cells[m];
    if (!cell || cell.value === '' || cell.missed(cell.value)) continue;
    let { value } = cell;
    if (seen.has(value)) {
      const keep = cell.firmness === 2 && !free.has(m);
      const again = redrawFresh(
        (text) => seen.has(text),
        cell.missed,
        // A share can sit on a value one draw in a hundred gives, and a drawn cell has no such.
        cell.firmness === 1 || first.has(m) ? DISTINCT_FUSE : FIRST_TRIES,
        (attempt) => cell.redraw(attempt, keep),
      );
      if (again.drawn === undefined) return { drawn, stuck: cell, tries: again.attempt };
      drawn[m] = again.drawn;
      ({ value } = again.drawn);
    }
    if (value !== '') seen.add(value);
  }
  return { drawn, tries: 0 };
}

/**
 * The first redraw that `missing=` left alone and `taken` does not know, with its attempt; none,
 * and how many were tried, when `fuse` redraws that gave a value were all taken.
 */
export function redrawFresh<T extends { readonly value: string }>(
  taken: (text: string) => boolean,
  missed: MissingText,
  fuse: number,
  redraw: (attempt: number) => T,
): { readonly drawn: T | undefined; readonly attempt: number } {
  let tried = 0;
  for (let attempt = 1; attempt <= DISTINCT_ATTEMPTS; attempt++) {
    const drawn = redraw(attempt);
    if (missed(drawn.value)) continue;
    if (!taken(drawn.value)) return { drawn, attempt };
    tried += 1;
    if (tried === fuse) return { drawn: undefined, attempt: fuse };
  }
  return { drawn: undefined, attempt: DISTINCT_ATTEMPTS };
}
