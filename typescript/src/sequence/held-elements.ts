/**
 * What the elements of a cell were dealt, for a cell that is drawn again.
 *
 * Three generators deal a share to each value they draw: a weighted choice in an `advanced_regex`,
 * `(?%{70:RU;30:US})-[0-9]`, the length groups of a number in a list (`repeat-shares.ts`), and a pack
 * whose body keeps a share (`pack-redraw.ts`). When a `<distinct>` or a `<uniq>` finds the text of a
 * cell taken, the digits may be drawn again and the share may not. So the generator that draws the
 * cell again is told what each of its elements was dealt (`GenSpec.held`): the branches, the length
 * group, or the place in the body.
 *
 * It is worked out when a cell is drawn again and not before: most columns never need it. A length
 * group follows from the element's number alone; the branches of a pattern do not, since which rows
 * reach a choice under a repeat is decided by the rows above, and the column is walked once more.
 */

import { advancedRegexHasWeightedChoice } from '../generators/advanced-regex.js';
import { seekableGen } from '../prng/seekable.js';

import { type BodyColumn, laysOutBody, redrawsOfBody } from './pack-redraw.js';
import { elementWalks, lengthGroupAt } from './repeat-shares.js';
import { parseRepeat, repeatDeal, type RepeatDeal, withoutRepeat } from './repeat.js';
import type { KnownPacks } from './stream-refusals.js';
import { numberLengthChoicesOf } from './stream-weighted.js';
import type { GenSpec, HeldElement } from './types.js';

/** The column whose cells are drawn again. */
export interface HeldColumn extends BodyColumn {
  /** The row at a place of the column: its places are numbered as its decks number them. */
  readonly rowAt: (place: number) => number;
  readonly lengths?: RepeatDeal | undefined;
}

/** Does this generator deal a share to its elements? */
export function dealsToElements(gen: GenSpec, { packs, locale }: KnownPacks): boolean {
  if (gen.type === 'template') return laysOutBody(gen, packs, locale);
  if (gen.type === 'advanced_regex') {
    return advancedRegexHasWeightedChoice(gen.attrs['value'] ?? '');
  }
  return parseRepeat(gen.attrs) !== undefined && (numberLengthChoicesOf(gen)?.length ?? 0) > 1;
}

/** What the elements of the cell at a place were dealt; undefined for any other generator. */
export function heldElements(
  gen: GenSpec,
  column: HeldColumn,
): ((place: number) => readonly HeldElement[]) | undefined {
  if (!dealsToElements(gen, column)) return undefined;
  const { seed, streamId, regexMaxLength, rowAt, lengths } = column;
  const repeat = parseRepeat(gen.attrs);
  const single = repeat ? withoutRepeat(gen) : gen;
  const deal = repeat && (lengths ?? repeatDeal(repeat, seed, streamId));
  if (gen.type === 'template') {
    const redraw = redrawsOfBody(single, column);
    return (
      redraw &&
      ((place) => {
        const { keep, start } = deal?.at(place) ?? { keep: 1, start: place };
        return Array.from({ length: keep }, (_, k) => {
          const slot = start + k;
          return { body: (stream: string) => redraw(slot, stream), key: String(slot) };
        });
      })
    );
  }
  const groupAt = lengthGroupAt(single, seed, streamId);
  if (groupAt) {
    return (place) => {
      const { keep, start } = deal?.at(place) ?? { keep: 1, start: 0 };
      return Array.from({ length: keep }, (_, k) => {
        const held = groupAt(start + k);
        return { gen: held, key: held.attrs['length'] ?? '' };
      });
    };
  }
  const walks = elementWalks(single, regexMaxLength, seed, streamId);
  if (!walks) return undefined;
  const known: HeldElement[][] = [];
  return (place) => {
    while (known.length <= place) {
      const row = rowAt(known.length);
      const keep = deal?.keepAt(known.length) ?? 1;
      known.push(
        Array.from({ length: keep }, (_, k) => {
          const walk = walks();
          walk.draw(seekableGen(seed, repeat ? `${streamId}#e${String(k)}` : streamId, row));
          return { walk, key: walk.path() };
        }),
      );
    }
    return known[place] ?? [];
  };
}

/** The same for cells alike in what their elements were dealt. */
export const heldKey = (held: readonly HeldElement[] | undefined): string =>
  JSON.stringify(held?.map(({ key }) => key) ?? []);
