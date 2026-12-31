/**
 * The shares a repeating column deals over its ELEMENTS.
 *
 * A declared share is exact on every hundred of whatever is numbered. Without `repeat=` that is the
 * rows of the column; with it, the elements, counted down the file: a row's first element stands at
 * the number of elements the rows above it keep (`repeatDeal`). A `text` list and a weighted pack
 * have always been dealt so (`listedColumn`). Three shares are not lists and used to be decided for
 * one element at a time, off the element's own draws, so 70/30 over 2,000 elements came out 1429/571:
 *
 *   - the length groups of a number, `length="2,3" percent="70,30"`;
 *   - a weighted choice in an advanced_regex, `(?%{70:RU;30:US})`;
 *   - a share kept inside a pack's own body.
 *
 * What an element DRAWS — the digits, the characters of a class — still comes off its own `#e{k}`
 * stream; only the share moves to the slot. Under `distinct="true"` a pack's body stays with the
 * element: a cell that may not repeat a value has to choose, as it does over a list.
 */

import { categoryAt, deckOf, percentWeights, type Deck } from '../distribution/deck.js';
import {
  type AdvancedRegexNode,
  advancedRegexHasWeightedChoice,
  type Dealer,
  type Dealt,
  generateInto,
  type GenerateRow,
  parseAdvancedRegex,
  weightedChoiceWeights,
  type WeightedChoiceNode,
} from '../generators/advanced-regex.js';
import { numberWeighted, walkAlong } from '../generators/advanced-regex-plan.js';
import { parseRegexMaxLength } from '../generators/regex.js';
import { permuteKey } from '../prng/permute.js';

import { numberLengthChoicesOf, withLength } from './stream-weighted.js';
import type { ElementWalk, GenSpec } from './types.js';

/**
 * The generator that draws the element at a slot: the number, held to the length group the slot was
 * dealt. Undefined when the lengths are no share. The deck is the one a column without `repeat=`
 * reads at its rows.
 */
export function lengthGroupAt(
  gen: GenSpec,
  seed: string,
  streamId: string,
): ((slot: number) => GenSpec) | undefined {
  const lengths = numberLengthChoicesOf(gen);
  if (!lengths || lengths.length < 2) return undefined;
  const deck = deckOf(
    percentWeights(gen.attrs['percent'], lengths.length),
    permuteKey(seed, `${streamId}#lenpct`),
  );
  const held = lengths.map((group) => withLength(gen, group));
  return (slot) => held[categoryAt(deck, slot)] ?? gen;
}

/**
 * Deals every weighted choice of a pattern from a deck of its own, keyed `${streamId}#arx<k>` with
 * `k` the choice's place in the pattern: its next card goes to whoever reaches it next.
 */
export function choiceDealer(root: AdvancedRegexNode, seed: string, streamId: string): Dealer {
  const ids = new Map<WeightedChoiceNode, number>();
  numberWeighted(root, ids);
  const decks = new Map<WeightedChoiceNode, { deck: Deck; reached: number }>();
  return (node) => {
    let at = decks.get(node);
    if (!at) {
      const key = permuteKey(seed, `${streamId}#arx${String(ids.get(node) ?? 0)}`);
      at = { deck: deckOf(weightedChoiceWeights(node), key), reached: 0 };
      decks.set(node, at);
    }
    return categoryAt(at.deck, at.reached++);
  };
}

/** Walks tried for one redraw before it answers with the value it was asked to replace. */
const WALKS_PER_REDRAW = 64;

/**
 * One walk per element of a pattern that holds a weighted choice, handed out in the order of the
 * file so that the decks deal in it. Undefined for any other generator.
 *
 * Asked a second time — `distinct="true"` turned the value down — a walk keeps the branches the
 * element was dealt and draws the rest afresh, as a `uniq="true"` column does, so no share moves. A
 * draw that leads past another choice than the element met is thrown away; when none stays on the
 * branches, the first value comes back and is turned down again.
 */
export function elementWalks(
  gen: GenSpec,
  regexMaxLength: number | string | undefined,
  seed: string,
  streamId: string,
): (() => ElementWalk) | undefined {
  const pattern = gen.attrs['value'] ?? '';
  if (gen.type !== 'advanced_regex' || !advancedRegexHasWeightedChoice(pattern)) return undefined;
  const limit = parseRegexMaxLength(gen.attrs['regex_max_length'] ?? regexMaxLength);
  const { root } = parseAdvancedRegex(pattern, limit);
  const deal = choiceDealer(root, seed, streamId);
  const ids = new Map<WeightedChoiceNode, number>();
  numberWeighted(root, ids);
  return () => {
    let first: { readonly out: string; readonly dealt: readonly Dealt[] } | undefined;
    return {
      draw(prng) {
        if (first) {
          for (let walk = 0; walk < WALKS_PER_REDRAW; walk++) {
            const again = walkAlong(root, first.dealt, prng);
            if (again !== undefined) return again;
          }
          return first.out;
        }
        const row: GenerateRow = { out: '', captures: [], dealt: [] };
        generateInto(root, [row], prng, deal);
        first = { out: row.out, dealt: row.dealt ?? [] };
        return row.out;
      },
      path: () =>
        (first?.dealt ?? [])
          .map(({ node, branch }) => `${String(ids.get(node))}.${String(branch)}`)
          .join('/'),
    };
  };
}
