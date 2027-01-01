/**
 * A cell of several parts, drawn again without moving a share.
 *
 * A `<case>` may put a list beside a number: `a7`. When a `<distinct>` or a `<uniq>` finds that text
 * taken, any other number is as good, and any other word is not: the word was dealt, and so were the
 * case of a nested `<mix>`, the length of a number and the place of a counter. So the loosest parts
 * of the cell are drawn again (`Firmness` says how loose), and the others print what they printed.
 *
 * For that a column remembers, row by row, what its parts were dealt (`Sequence.dealtAt`): a flat
 * list in the order the config writes them, one entry for each `<mix>` and each `<gen>` the row
 * came through. The streaming engines work it out when asked; the in-memory one notes it down while
 * it builds, and only for the members of a `<distinct>` or a `<uniq>` that have such a cell.
 */

import { readsOwnValue } from './bound-columns.js';
import { missingTextOf } from './distinct-repair.js';
import { type Firmness, FIXED, pickDeckOfGen } from './distinct-shares.js';
import { dealsToElements, heldKey } from './held-elements.js';
import { isSolePart } from './list-items.js';
import type { KnownPacks } from './stream-refusals.js';
import { branchOf } from './switch-branches.js';
import type { CasePart, CaseSpec, DealtPart, GenSpec, SequenceSpec, SwitchSpec } from './types.js';

/** One part of a cell on the way its row took through the cases. */
export type CellPart = { readonly kind: 'data'; readonly text: string } | GenPart;

export interface GenPart {
  readonly kind: 'gen';
  readonly gen: GenSpec;
  readonly dealt: DealtPart | undefined;
  /** Is it the whole of the value? */
  readonly sole: boolean;
}

/** The parts of one cell. */
export interface CellParts {
  readonly parts: readonly CellPart[];
  /** The case each `<mix>` on the way dealt the row. Which one it is, is a share. */
  readonly cases: readonly (number | undefined)[];
}

/** Does a cell of this member have parts to tell apart? */
export function tellsParts(spec: SequenceSpec, known: KnownPacks): boolean {
  const bodies = spec.mixSpec?.cases ?? (spec.switchSpec ? bodiesOf(spec.switchSpec) : []);
  return bodies.some(({ parts }) => {
    const [first, ...more] = parts.filter((part) => part.kind !== 'data');
    if (!first) return false;
    if (more.length > 0 || first.kind !== 'gen') return true;
    return pickDeckOfGen(first.gen, '') !== undefined || dealsToElements(first.gen, known);
  });
}

const bodiesOf = ({ entries, fallback }: SwitchSpec): CaseSpec[] => [
  ...entries.map((entry) => entry.value),
  ...(fallback ? [fallback] : []),
];

/** The parts of the cell a row was `dealt`; `subject` reads a column of that row. */
export function partsOfCell(
  { mixSpec, switchSpec }: SequenceSpec,
  dealt: readonly DealtPart[],
  subject: (name: string) => string,
): CellParts {
  const parts: CellPart[] = [];
  const cases: (number | undefined)[] = [];
  let next = 0;
  const follow = (part: CasePart, sole: boolean): void => {
    if (part.kind === 'data') {
      parts.push(part);
      return;
    }
    if (part.kind === 'gen') {
      parts.push({ kind: 'gen', gen: part.gen, dealt: dealt[next++], sole });
      return;
    }
    let body: CaseSpec | undefined;
    if (part.kind === 'mix') {
      const pick = dealt[next++]?.pick;
      cases.push(pick);
      body = part.mixSpec.cases[pick ?? -1];
    } else {
      const { switchSpec: inner } = part;
      body = bodiesOf(inner)[branchOf(inner)(subject(inner.on))];
    }
    if (!body) return;
    for (const one of body.parts) follow(one, sole && isSolePart(body, one));
  };
  if (mixSpec) follow({ kind: 'mix', mixSpec }, true);
  else if (switchSpec) follow({ kind: 'switch', switchSpec }, true);
  return { parts, cases };
}

/**
 * How loose a part of a cell is. Beside other parts, one that `missing=` left blank stays blank, and
 * one that decides by its own value whether it goes missing stays as it was: no text of the whole
 * cell would say that the share has moved.
 */
export function firmnessOfPart(
  { gen, dealt, sole }: GenPart,
  firmnessOfGen: (gen: GenSpec) => Firmness,
): Firmness {
  const blank = dealt !== undefined && missingTextOf([gen])(dealt.text);
  const stands = !sole && (blank || readsOwnValue(gen.attrs['missing_when']));
  return stands ? FIXED : firmnessOfGen(gen);
}

/** How loose the loosest generator of a cell is; `FIXED` when there is none. */
export function loosest({ parts }: CellParts, firmnessOfGen: (gen: GenSpec) => Firmness): Firmness {
  let most: Firmness = FIXED;
  for (const part of parts) {
    if (part.kind !== 'gen') continue;
    const firmness = firmnessOfPart(part, firmnessOfGen);
    if (firmness > most) most = firmness;
  }
  return most;
}

/** What a cell keeps when its loosest parts are drawn again, as a key: cells alike in it may print alike. */
export function keptOf(cell: CellParts, firmnessOfGen: (gen: GenSpec) => Firmness): string {
  const loose = loosest(cell, firmnessOfGen);
  const parts = cell.parts.map((part) => {
    if (part.kind === 'data') return part.text;
    if (firmnessOfPart(part, firmnessOfGen) < loose) return part.dealt?.text;
    return [part.dealt?.pick, heldKey(part.dealt?.held?.())];
  });
  return JSON.stringify([cell.cases, parts]);
}
