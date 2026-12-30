/**
 * TDC345: a `<distinct>` whose members cannot all keep the shares they write.
 *
 * Members that stand on the same rows are dealt together, and every `percent=` stays exact as long
 * as an arrangement exists. Two things take it away, and both are in the config before the run. One
 * text asked for on more than 100% of the rows between the members: on some row two of them have to
 * hold it. And members that share a text while one stands on every row and the other on some of
 * them, by `parent=`, `if=` or a `<switch>`: they are dealt apart, and where they meet one is drawn
 * again. The run still keeps the members different, so this is a warning.
 *
 * Only the lists and cases the config writes are read. A file or a pack is left to the run.
 */

import { deckShape } from '../distribution/deck.js';
import { type Diagnostic, nodeRange } from '../errors/index.js';
import type { OpenCloseElementContext } from '../generated/TDCParser.js';
import { contentElements, elementKind, elementName, extractAttrs } from '../processor/walk.js';
import { fieldGens } from '../sequence/composed.js';
import { type Source, sourcesOf, sourcesOfField } from '../sequence/distinct-shares.js';
import { extractSequenceSpecs, wrapperMembers } from '../sequence/extract.js';
import type { SequenceSpec } from '../sequence/types.js';

/** One member of a group: the name it is written under, and its decks. */
interface Member {
  readonly name: string;
  readonly sources: readonly Source[];
}

/** Every `<distinct>` of an `<env>` or a `<pool>`: around sequences, and inside each of them. */
export function checkDistinctShares(
  container: OpenCloseElementContext,
  inject: string | undefined,
  diagnostics: Diagnostic[],
): void {
  const build = { dataSources: {}, writtenOnly: true, inject };
  const specs = new Map(extractSequenceSpecs(container).map((spec) => [spec.name, spec]));
  const member = (name: string): Member => {
    const spec = specs.get(name);
    return { name, sources: spec ? sourcesOf(spec, '', build) : [] };
  };
  const field = (spec: SequenceSpec | undefined, name: string): Member => {
    const gen = spec && fieldGens(spec).get(name);
    return { name, sources: spec ? sourcesOfField(spec.name, name, gen, '', build) : [] };
  };
  const inside = (wrapper: OpenCloseElementContext): void => {
    for (const el of openChildren(wrapper)) {
      const tag = elementName(el);
      if (tag === 'pool') checkDistinctShares(el, inject, diagnostics);
      if (tag === 'distinct') report(el, wrapperMembers(el).map(member), diagnostics);
      if (tag === 'distinct' || tag === 'uniq') inside(el);
      if (tag !== 'sequence') continue;
      const spec = specs.get(extractAttrs(el.attr())['name'] ?? '');
      for (const group of openChildren(el)) {
        if (elementName(group) !== 'distinct') continue;
        const members = fieldNames(group).map((name) => field(spec, name));
        report(group, members, diagnostics);
      }
    }
  };
  inside(container);
}

function openChildren(el: OpenCloseElementContext): OpenCloseElementContext[] {
  return contentElements(el.content()).flatMap((child) => {
    const k = elementKind(child);
    return k?.kind === 'open' ? [k.node] : [];
  });
}

/** The names of the generators written in this `<distinct>`. */
function fieldNames(group: OpenCloseElementContext): string[] {
  return contentElements(group.content()).flatMap((el) => {
    const k = elementKind(el);
    if (!k || k.kind === 'data' || elementName(k.node) !== 'gen') return [];
    const name = extractAttrs(k.node.attr())['name'];
    return name === undefined ? [] : [name];
  });
}

/** One warning a group: a text with no room, or else two members dealt apart. */
function report(
  el: OpenCloseElementContext,
  members: readonly Member[],
  diagnostics: Diagnostic[],
): void {
  const said = overfull(members) ?? dealtApart(members);
  if (!said) return;
  diagnostics.push({
    severity: 'warning',
    source: 'validator',
    ...nodeRange(el),
    ...said,
    code: 'TDC345',
  });
}

type Said = Pick<Diagnostic, 'message' | 'hint'>;

/** The text the members ask for on more rows than there are, the most crowded of them. */
function overfull(members: readonly Member[]): Said | undefined {
  const byRows = new Map<string, Source[]>();
  for (const source of members.flatMap((member) => member.sources)) {
    const held = byRows.get(source.rows);
    if (held) held.push(source);
    else byRows.set(source.rows, [source]);
  }
  let worst: { text: string; share: number } | undefined;
  for (const sources of byRows.values()) {
    if (sources.length < 2 || !sources.some((source) => source.asked)) continue;
    const shares = new Map<string, number>();
    for (const source of sources) {
      for (const [text, share] of textShares(source)) {
        shares.set(text, (shares.get(text) ?? 0) + share);
      }
    }
    for (const [text, share] of shares) {
      // A sum of fractions: a hair over one is one.
      if (share > (worst?.share ?? 1) + 1e-9) worst = { text, share };
    }
  }
  return (
    worst && {
      message:
        `the members of this <distinct> ask for "${worst.text}" on ` +
        `${String(Math.round(worst.share * 10_000) / 100)}% of the rows between them, ` +
        'so their shares cannot all be kept',
      hint:
        'Only one member of a row can hold a text, so its shares may add up to 100% at most. ' +
        'Lower one of them, or take the text out of one member.',
    }
  );
}

/** A member on every row and one on some of them that can print the same text. */
function dealtApart(members: readonly Member[]): Said | undefined {
  for (const whole of members) {
    for (const part of members) {
      if (part === whole) continue;
      const text = commonText(whole, part);
      if (text === undefined) continue;
      return {
        message:
          `"${whole.name}" and "${part.name}" can both print "${text}", and "${part.name}" ` +
          'stands on some of the rows only: where they meet one is drawn again, so a share moves',
        hint:
          'Members that stand on the same rows are dealt together and keep their shares. Give ' +
          'the two the same parent= or if=, or lists with no text in common.',
      };
    }
  }
  return undefined;
}

/** A text of `whole`, dealt over every row, that `part` prints on some, when either wrote shares. */
function commonText(whole: Member, part: Member): string | undefined {
  for (const wide of whole.sources) {
    if (wide.rows !== '') continue;
    const texts = textShares(wide);
    for (const narrow of part.sources) {
      if (narrow.rows === '' || !(wide.asked || narrow.asked)) continue;
      const text = [...textShares(narrow).keys()].find((one) => texts.has(one));
      if (text !== undefined) return text;
    }
  }
  return undefined;
}

/** The part of its rows on which a deck prints each text, in the order of the list. */
function textShares(source: Source): Map<string, number> {
  const { a, S } = deckShape(source.weights);
  const shares = new Map<string, number>();
  a.forEach((weight, card) => {
    const text = source.textOf(card);
    if (weight > 0 && text !== undefined) {
      shares.set(text, (shares.get(text) ?? 0) + weight / S);
    }
  });
  return shares;
}
