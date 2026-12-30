/**
 * TDC345: a `<distinct>` whose members cannot all keep the shares they write.
 *
 * Members are dealt together, and every `percent=` stays exact as long as an arrangement exists. Two
 * things take it away, and both are in the config before the run. A text asked for on more rows than
 * there are, on all of them or on those a `parent=`, an `if=` or a `<case>` picks: on some row two
 * members have to hold it, or one is left with nothing to print. And a member on rows that no plain
 * list tells: it is dealt on its own, and where it meets another one is drawn again. The run still
 * keeps the members different, so this is a warning.
 *
 * Only the lists and cases the config writes are read. A file or a pack is left to the run.
 */

import { deckShape } from '../distribution/deck.js';
import { type Diagnostic, nodeRange } from '../errors/index.js';
import type { OpenCloseElementContext } from '../generated/TDCParser.js';
import { contentElements, elementKind, elementName, extractAttrs } from '../processor/walk.js';
import { fieldGens } from '../sequence/composed.js';
import {
  type Columns,
  isColumnOf,
  plainGenOf,
  type PlainList,
  plainListsOf,
  type Source,
  sourcesOf,
  sourcesOfField,
} from '../sequence/distinct-shares.js';
import {
  extractEnvDistinctGroups,
  extractEnvUniqGroups,
  extractSequenceSpecs,
  wrapperMembers,
} from '../sequence/extract.js';
import type { SequenceSpec } from '../sequence/types.js';

/** One member of a group: the name it is written under, and its decks. */
interface Member {
  readonly name: string;
  readonly sources: readonly Source[];
}

/** The rows a source stands on: the list that says so, and the values of it that do. */
interface Place {
  readonly list: PlainList;
  readonly values: ReadonlySet<string>;
}

/** Where a source stands; 'unread' when a pack or a file says so, undefined when no list does. */
type PlaceOf = (source: Source) => Place | 'unread' | undefined;

function placesOf(container: OpenCloseElementContext, build: Build): PlaceOf {
  const specs = extractSequenceSpecs(container);
  const groups = [...extractEnvDistinctGroups(container), ...extractEnvUniqGroups(container)];
  const grouped = new Set(groups.flat());
  const moved = (name: string): boolean => grouped.has(name);
  const lists = plainListsOf(specs, moved, '', build);
  return (source) => {
    const unread = new Set<string>();
    const columns: Columns = {
      valuesOf: (column) => {
        const list = lists(column);
        const type = list ? undefined : plainGenOf(specs, moved, column)?.type;
        if (type === 'template' || type === 'file') unread.add(column);
        return list?.values;
      },
      isColumn: isColumnOf(specs),
    };
    const on = source.standsOn?.(columns);
    const list = on && lists(on.on);
    return on && list ? { list, values: on.values } : unread.size > 0 ? 'unread' : undefined;
  };
}

interface Build {
  readonly dataSources: Record<string, string>;
  readonly writtenOnly: true;
  readonly inject: string | undefined;
}

/** Every `<distinct>` of an `<env>` or a `<pool>`: around sequences, and inside each of them. */
export function checkDistinctShares(
  container: OpenCloseElementContext,
  inject: string | undefined,
  diagnostics: Diagnostic[],
): void {
  const build: Build = { dataSources: {}, writtenOnly: true, inject };
  const placeOf = placesOf(container, build);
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
      if (tag === 'distinct') report(el, wrapperMembers(el).map(member), placeOf, diagnostics);
      if (tag === 'distinct' || tag === 'uniq') inside(el);
      if (tag !== 'sequence') continue;
      const spec = specs.get(extractAttrs(el.attr())['name'] ?? '');
      for (const group of openChildren(el)) {
        if (elementName(group) !== 'distinct') continue;
        const members = fieldNames(group).map((name) => field(spec, name));
        report(group, members, placeOf, diagnostics);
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
  placeOf: PlaceOf,
  diagnostics: Diagnostic[],
): void {
  const said =
    overfull(members, placeOf) ?? crowdedOut(members, placeOf) ?? dealtApart(members, placeOf);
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

/** A source among the ones over the same rows, and the part of those rows it stands on. */
interface Held {
  readonly source: Source;
  readonly part: number;
}

/** The text the members ask for on more rows than there are, the most crowded of them. */
function overfull(members: readonly Member[], placeOf: PlaceOf): Said | undefined {
  const byRows = new Map<string, Held[]>();
  const hold = (rows: string, held: Held): void => {
    const others = byRows.get(rows);
    if (others) others.push(held);
    else byRows.set(rows, [held]);
  };
  for (const source of members.flatMap((member) => member.sources)) {
    hold(source.rows, { source, part: 1 });
    // Beside the members on every row it takes the part of the run it stands on.
    const place = source.rows === '' ? undefined : placeOf(source);
    if (typeof place === 'object') hold('', { source, part: partOfRun(place) });
  }
  let worst: { text: string; share: number } | undefined;
  for (const held of byRows.values()) {
    if (held.length < 2 || !held.some(({ source }) => source.asked)) continue;
    const shares = new Map<string, number>();
    for (const { source, part } of held) {
      for (const [text, share] of textShares(source)) {
        shares.set(text, (shares.get(text) ?? 0) + share * part);
      }
    }
    for (const [text, share] of shares) {
      // A sum of fractions: a hair over one is one.
      if (share > (worst?.share ?? 1) + 1e-9) worst = { text, share };
    }
  }
  return worst && noRoomFor(worst.text, worst.share, '');
}

/** Said of a text the members ask for on more than all of the rows; `where` names those rows. */
const noRoomFor = (text: string, share: number, where: string): Said => ({
  message:
    `${where}the members of this <distinct> ask for "${text}" on ${percentOf(share)}% of the ` +
    'rows between them, so their shares cannot all be kept',
  hint:
    'Only one member of a row can hold a text, so its shares may add up to 100% at most. ' +
    'Lower one of them, or take the text out of one member.',
});

/**
 * The same on the rows some members stand on: a text asked for on more of them than there are, or
 * a member on every row whose texts the others hold so often there that it runs out of them.
 */
function crowdedOut(members: readonly Member[], placeOf: PlaceOf): Said | undefined {
  const placed = members.flatMap(({ name, sources }) =>
    sources.flatMap((source) => {
      const place = source.rows === '' ? undefined : placeOf(source);
      return typeof place === 'object' ? [{ name, source, place, part: partOfRun(place) }] : [];
    }),
  );
  for (const { place, part } of placed) {
    if (part === 0) continue;
    // The least part of these rows on which the others hold each text.
    const held = new Map<string, number>();
    for (const other of placed) {
      if (!isWithin(place, other.place)) continue;
      for (const [text, share] of textShares(other.source)) {
        const least = Math.max(0, 1 - ((1 - share) * other.part) / part);
        held.set(text, (held.get(text) ?? 0) + least);
      }
    }
    const values = [...place.values].map((value) => `"${value}"`).join(' or ');
    const where = `where "${place.list.streamId}" is ${values}, `;
    for (const [text, share] of held) {
      if (share > 1 + 1e-9) return noRoomFor(text, share, where);
    }
    for (const { name, sources } of members) {
      const [whole] = sources;
      if (whole?.rows !== '') continue;
      let room = 0;
      for (const [text, share] of textShares(whole)) {
        room += Math.min(Math.max(0, 1 - (held.get(text) ?? 0)), share / part);
      }
      if (room > 1 - 1e-9) continue;
      return {
        message:
          `${where}the other members of this <distinct> leave "${name}" enough texts for ` +
          `${percentOf(room)}% of the rows only, so a share moves`,
        hint:
          'Every row needs a text for each member that no other member holds there. ' +
          `Give "${name}" more texts, or lower the shares of the others on those rows.`,
      };
    }
  }
  return undefined;
}

/** Is every row of one place a row of the other? */
const isWithin = (one: Place, other: Place): boolean =>
  one.list.streamId === other.list.streamId &&
  [...one.values].every((value) => other.values.has(value));

const percentOf = (share: number): string => String(Math.round(share * 10_000) / 100);

/** The part of the run's rows a place takes. */
function partOfRun({ list, values }: Place): number {
  const { a, S } = deckShape(list.weights);
  let taken = 0;
  a.forEach((weight, card) => {
    if (values.has(list.values[card] ?? '')) taken += weight;
  });
  return taken / S;
}

/** Two members that can print the same text, one of them on rows that no list tells. */
function dealtApart(members: readonly Member[], placeOf: PlaceOf): Said | undefined {
  for (const whole of members) {
    for (const part of members) {
      if (part === whole) continue;
      const text = commonText(whole, part, placeOf);
      if (text === undefined) continue;
      return {
        message:
          `"${whole.name}" and "${part.name}" can both print "${text}", and "${part.name}" ` +
          'stands on rows that only the run can tell: where they meet one is drawn again, ' +
          'so a share moves',
        hint:
          'Members are dealt together when they stand on the same rows, or when a plain list ' +
          'of values says which rows those are. Give the two the same parent= or if=, or lists ' +
          'with no text in common.',
      };
    }
  }
  return undefined;
}

/** A text both members print, `part` on some of the rows, when either wrote shares. */
function commonText(whole: Member, part: Member, placeOf: PlaceOf): string | undefined {
  for (const wide of whole.sources) {
    const texts = textShares(wide);
    for (const narrow of part.sources) {
      if (narrow.rows === '' || !(wide.asked || narrow.asked)) continue;
      if (wide.rows === narrow.rows || placeOf(narrow) !== undefined) continue;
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
