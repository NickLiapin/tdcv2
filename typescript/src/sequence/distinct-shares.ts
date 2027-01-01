/**
 * The shares of a `<distinct>`: which of its members are dealt from decks over the same rows, so
 * that the decks can be dealt together, and which cell of a row gives way when two hold one text.
 *
 * A `<distinct>` compares the finished texts of a row. Left to a redraw alone it broke the shares it
 * met: the cell drawn again was a card no deck held. So the decks of a group are dealt together
 * first (`joint-deal.ts`), and what still collides afterwards — a number beside a list, a list on
 * rows only the run can tell — is settled a row at a time (`distinct-repair.ts`), the cell that holds
 * no share giving way to the one that does.
 *
 * A member that stands on some of the rows — `parent="G.M"`, a `<case>`, `if="G == 'M'"` — is dealt
 * over those. Where `G` is a plain list, its deck tells which rows they are before anything is built,
 * and the members on every row are dealt around the ones that are not.
 */

import {
  categoryAt,
  deckOf,
  deckShape,
  equalWeights,
  percentWeights,
  type Deck,
} from '../distribution/deck.js';
import { crowdOf, dealTogether, type CardText, type Standing } from '../distribution/joint-deal.js';
import { deckTally } from '../distribution/tally.js';
import {
  advancedRegexDrawsFreely,
  advancedRegexHasWeightedChoice,
} from '../generators/advanced-regex.js';
import { genFormatter } from '../format/transforms.js';
import { permuteKey } from '../prng/permute.js';
import { DEFAULT_INJECT, hasInterpolation } from '../processor/interpolate.js';

import { belongsToItsRow, tiesOf } from './bound-columns.js';
import { fieldGens } from './composed.js';
import type { SequenceBuildContext } from './context.js';
import { heldElements } from './held-elements.js';
import { ifBranchValues, type BranchValues } from './if-branch-key.js';
import { isSolePart } from './list-items.js';
import { firmnessOfPack } from './pack-redraw.js';
import { absoluteRow, layoutDeck, listedValues } from './per-row.js';
import { lengthWeights, parseRepeat, type RepeatSpec } from './repeat.js';
import { numberLengthChoicesOf, packKeepsShare, withLength } from './stream-weighted.js';
import { branchOf } from './switch-branches.js';
import type { CaseSpec, GenSpec, HeldElement, MixSpec, SequenceSpec } from './types.js';

/** The decks dealt together, by the stream each belongs to. */
export type JointDecks = ReadonlyMap<string, Deck>;

/** What this file asks of a build. */
interface Build extends Pick<SequenceBuildContext, 'packs' | 'dataSources' | 'inject'> {
  /** Only the lists the config itself writes: `check` opens neither a pack nor a file. */
  readonly writtenOnly?: boolean;
  /** The most rows the build can ever have; absent when a longer run may follow. */
  readonly mostRows?: number | undefined;
}

/** A deck of one member: over which rows it is dealt, and what its cards print. */
export interface Source {
  readonly streamId: string;
  /** Two sources that say the same here are dealt over the same rows, numbered alike; '' is all. */
  readonly rows: string;
  readonly weights: readonly number[];
  readonly textOf: CardText;
  /** `crowdOf` the deck and its texts. */
  readonly crowd: () => number;
  /** The config writes the shares: `percent=`. */
  readonly asked: boolean;
  /** Which values of one other column its rows hold; absent when it is not a column's to say. */
  readonly standsOn?: StandsOn | undefined;
}

/** What is known of the columns that decide where a member stands. */
export interface Columns {
  /** The values of a plain list; undefined for any other column. */
  readonly valuesOf: (column: string) => readonly string[] | undefined;
  readonly isColumn: (name: string) => boolean;
}

/** The column, and the values of it on whose rows a member stands; undefined when no list says. */
type StandsOn = (columns: Columns) => BranchValues | undefined;

/** A plain list: every row of the run prints exactly the value it was dealt. */
export interface PlainList {
  readonly streamId: string;
  readonly values: readonly string[];
  readonly weights: readonly number[];
}

/**
 * The decks of every `<distinct>` of this build, those of each group dealt together. `alone` names
 * the columns that keep a deck of their own: a member of a `<uniq>` is dealt over the whole run.
 */
export function jointDecksOf(
  specs: readonly SequenceSpec[],
  envGroups: readonly (readonly string[])[],
  alone: (name: string) => boolean,
  seed: string | undefined,
  locale: string,
  build: Build,
): JointDecks | undefined {
  if (seed === undefined) return undefined;
  const joint = new Map<string, Deck>();
  const keyOf = (streamId: string): number => permuteKey(seed, streamId);
  const grouped = new Set(envGroups.flat());
  const lists = plainListsOf(specs, (name) => grouped.has(name) || alone(name), locale, build);
  const columns: Columns = {
    valuesOf: (column) => lists(column)?.values,
    isColumn: isColumnOf(specs),
  };

  /** `read` names the members another one of the group reads: it counts their rows by their decks. */
  const deal = (members: readonly (readonly Source[])[], read: ReadonlySet<number>): void => {
    const placed = members.map((sources, m) =>
      sources.map((source) => ({ m, source, place: placeOf(source, lists, columns) })),
    );
    const known = placed.flat().filter(({ source, place }) => source.rows === '' || place);
    const across = known.some((one) => known.some((other) => meetsApart(one, other)));
    const groups = new Map<string, { m: number; source: Source; place?: Place | undefined }[]>();
    for (const cell of placed.flat()) {
      const { source, place } = cell;
      // Members on different rows are dealt over the rows of the run, the rest over their own.
      const over = across && (source.rows === '' || place) ? '' : source.rows;
      const held = groups.get(over);
      if (held) held.push(cell);
      else groups.set(over, [cell]);
    }
    for (const [over, cells] of groups) {
      const sides = members
        .map((_, m) => cells.filter((cell) => cell.m === m))
        .filter((side) => side.length > 0);
      if (sides.length < 2) continue;
      const decks = dealTogether(
        sides.map((side) =>
          side.map(({ m, source, place }) => ({
            deck: joint.get(source.streamId) ?? deckOf(source.weights, keyOf(source.streamId)),
            textOf: source.textOf,
            crowd: source.crowd(),
            stands: over === '' && place ? standingOf(place, keyOf) : undefined,
            // Dealt with another group already, or counted by its deck's windows.
            still: joint.has(source.streamId) || (place !== undefined && read.has(m)),
          })),
        ),
        build.mostRows,
      );
      sides.forEach((side, k) => {
        side.forEach(({ source }, d) => {
          const deck = decks[k]?.[d];
          if (deck && !joint.has(source.streamId)) joint.set(source.streamId, deck);
        });
      });
    }
  };

  const specByName = new Map(specs.map((spec) => [spec.name, spec]));
  for (const group of envGroups) {
    const members = group.map((name) => {
      const spec = specByName.get(name);
      return spec && !alone(name) ? sourcesOf(spec, locale, build) : [];
    });
    const read = readByFellows(
      group.flatMap((name) => specByName.get(name) ?? []),
      build.inject,
    );
    deal(members, new Set(group.flatMap((name, m) => (read.has(name) ? [m] : []))));
  }
  for (const spec of specs) {
    if (!spec.distinctGroups || alone(spec.name)) continue;
    const gens = fieldGens(spec);
    for (const group of spec.distinctGroups) {
      deal(
        group.map((field) => sourcesOfField(spec.name, field, gens.get(field), locale, build)),
        new Set(),
      );
    }
  }
  return joint.size > 0 ? joint : undefined;
}

/** What may stand on a plain list: what names it, where its values are, and their shares. */
const PLAIN_ATTRS: ReadonlySet<string> = new Set([
  'type',
  'name',
  'value',
  'percent',
  'local',
  'src',
  'column',
  'header',
  'delimiter',
  'weight',
]);

/**
 * The plain lists of a build by the name a `parent=`, an `on=` or a condition gives them. `moved`
 * names the columns whose finished cells are not the ones their decks dealt.
 */
export function plainListsOf(
  specs: readonly SequenceSpec[],
  moved: (name: string) => boolean,
  locale: string,
  build: Build,
): (column: string) => PlainList | undefined {
  const known = new Map<string, PlainList | undefined>();
  const find = (column: string): PlainList | undefined => {
    const gen = plainGenOf(specs, moved, column);
    if (build.writtenOnly === true && gen?.type !== 'text') return undefined;
    const listed = gen && listedValues(gen, { ...build, fileRowLinks: new Map() }, locale);
    return listed && { streamId: column, ...listed };
  };
  return (column) => {
    if (!known.has(column)) known.set(column, find(column));
    return known.get(column);
  };
}

/** The generator of a column that prints on every row what it was dealt; undefined for any other. */
export function plainGenOf(
  specs: readonly SequenceSpec[],
  moved: (name: string) => boolean,
  column: string,
): GenSpec | undefined {
  const dot = column.indexOf('.');
  const name = dot < 0 ? column : column.slice(0, dot);
  const spec = specs.find((one) => one.name === name);
  if (!spec || spec.parent !== undefined || spec.uniq === true || moved(name)) return undefined;
  if (dot >= 0 && spec.distinctGroups) return undefined;
  const gen = dot < 0 ? spec.gen : fieldGens(spec).get(column.slice(dot + 1));
  return gen && Object.keys(gen.attrs).every((attr) => PLAIN_ATTRS.has(attr)) ? gen : undefined;
}

/** Is this the name of a column of the build, or of a field in one? */
export function isColumnOf(specs: readonly SequenceSpec[]): (name: string) => boolean {
  const names = new Set(specs.map((spec) => spec.name));
  return (name) => {
    const dot = name.indexOf('.');
    return names.has(dot < 0 ? name : name.slice(0, dot));
  };
}

/** Where a member stands: on the rows of these values of a plain list. */
export interface Place {
  readonly list: PlainList;
  readonly values: ReadonlySet<string>;
}

/** The place of a source; undefined for one on every row, and where no plain list says. */
export function placeOf(
  source: Source,
  lists: (column: string) => PlainList | undefined,
  columns: Columns,
): Place | undefined {
  const on = source.standsOn?.(columns);
  const list = on && lists(on.on);
  return on && list && { list, values: on.values };
}

/** Do two sources of different members meet on a row though they stand on different ones? */
export function meetsApart(
  one: { readonly m: number; readonly source: Source; readonly place?: Place | undefined },
  other: { readonly m: number; readonly source: Source; readonly place?: Place | undefined },
): boolean {
  if (one.m === other.m || one.source.rows === other.source.rows) return false;
  if (!one.place || !other.place) return true;
  if (one.place.list.streamId !== other.place.list.streamId) return true;
  const { values } = other.place;
  return [...one.place.values].some((value) => values.has(value));
}

/** The rows of a place, counted by the deck of the list. */
function standingOf({ list, values }: Place, keyOf: (streamId: string) => number): Standing {
  const deck = deckOf(list.weights, keyOf(list.streamId));
  const rows = deckTally(deck, 1, (card) => (values.has(list.values[card] ?? '') ? 0 : -1));
  return {
    placeOf: (idx) => rows.before(idx),
    rowOf: (place) => rows.rowOf(0, place),
    window: deck.W,
  };
}

/** Set apart the parts of a `rows` text. */
const SOH = String.fromCharCode(1);

/** The deck of one field of a compound sequence. */
export function sourcesOfField(
  sequence: string,
  field: string,
  gen: GenSpec | undefined,
  locale: string,
  build: Build,
): Source[] {
  return ofGen(gen, `${sequence}.${field}`, '', locale, build);
}

/** The decks of a member that makes one value a row, by the streams the engines deal them on. */
export function sourcesOf(spec: SequenceSpec, locale: string, build: Build): Source[] {
  const { name } = spec;
  if (spec.uniq === true) return [];
  const rows = (spec.parent ?? '').trim();
  const standing = (sources: Source[], standsOn: StandsOn): Source[] =>
    // Under a `parent=` as well, two columns say where it stands.
    sources.map((source) => ({ ...source, standsOn: rows === '' ? standsOn : undefined }));
  const underParent = (sources: Source[]): Source[] => {
    const dot = rows.indexOf('.');
    if (dot < 0) return sources;
    const on = { on: rows.slice(0, dot), values: new Set([rows.slice(dot + 1)]) };
    return sources.map((source) => ({
      ...source,
      standsOn: ({ valuesOf }) => valuesOf(on.on) && on,
    }));
  };
  if (spec.gen) return underParent(ofGen(spec.gen, name, rows, locale, build));
  if (spec.mixSpec) return underParent(ofMix(spec.mixSpec, `${name}#switch`, rows, build));
  const [branch, ...more] = spec.conditional ?? [];
  if (branch && more.length === 0) {
    if (branch.cond === undefined) {
      return underParent(ofGen(branch.gen, `${name}#if0`, rows, locale, build));
    }
    const over = [rows, 'if', branch.cond.trim()].join(SOH);
    return standing(
      ofGen(branch.gen, `${name}#if0`, over, locale, build),
      ({ valuesOf, isColumn }) => ifBranchValues([branch], 0, valuesOf, isColumn),
    );
  }
  if (!spec.switchSpec) return [];
  const { on, entries, fallback } = spec.switchSpec;
  const branchFor = branchOf(spec.switchSpec);
  const inBranch =
    (k: number): StandsOn =>
    ({ valuesOf }) => {
      const values = valuesOf(on);
      return values && { on, values: new Set(values.filter((value) => branchFor(value) === k)) };
    };
  const taken = new Set<string>();
  const out: Source[] = [];
  entries.forEach((entry, k) => {
    // The rows an entry takes are those of its keys that no entry above it took.
    const own = [...new Set(entry.keys)].filter((key) => !taken.has(key)).sort();
    for (const key of own) taken.add(key);
    const over = [rows, 'is', on, ...own].join(SOH);
    if (own.length === 0) return;
    const sources = ofCase(entry.value, `${name}#sw${String(k)}`, over, locale, build);
    out.push(...standing(sources, inBranch(k)));
  });
  if (fallback) {
    const over = [rows, 'not', on, ...[...taken].sort()].join(SOH);
    const sources = ofCase(fallback, `${name}#swdef`, over, locale, build);
    out.push(...standing(sources, inBranch(entries.length)));
  }
  return out;
}

/** A case whose whole value is one generator, one mix, or plain text. */
function ofCase(
  spec: CaseSpec,
  streamId: string,
  rows: string,
  locale: string,
  build: Build,
): Source[] {
  const p = spec.parts.findIndex((part) => isSolePart(spec, part));
  const part = spec.parts[p];
  const id = `${streamId}#p${String(p)}`;
  if (part?.kind === 'gen') return ofGen(part.gen, id, rows, locale, build);
  if (part?.kind === 'mix') return ofMix(part.mixSpec, id, rows, build);
  const text = unlessBlank(literalOf(spec, build.inject));
  if (text === undefined) return [];
  const weights = equalWeights(1);
  const textOf = (): string => text;
  return [{ streamId, rows, weights, textOf, crowd: () => 10, asked: false }];
}

function ofGen(
  gen: GenSpec | undefined,
  streamId: string,
  rows: string,
  locale: string,
  build: Build,
): Source[] {
  // A list in a cell is dealt by its elements, not by the row.
  if (!gen || (gen.attrs['repeat'] ?? '').trim() !== '') return [];
  const listed = sharedList(gen, locale, build);
  if (!listed) return [];
  const { values, weights } = listed;
  const fmt = genFormatter(gen.attrs['mask'], gen.attrs['case']);
  const textOf = (card: number): string | undefined => {
    const value = values[card] ?? '';
    return unlessBlank(fmt ? fmt(value) : value);
  };
  const crowd = (): number => crowdOf(deckShape(weights), textOf);
  return [
    {
      streamId,
      rows,
      weights,
      textOf,
      crowd: gen.type === 'text' ? crowd : () => crowdOfPack(weights, gen, crowd),
      asked: gen.attrs['percent'] !== undefined,
    },
  ];
}

/**
 * The crowds of the lists read from packs and files, by the weights that came with each and by what
 * dresses its values: a pool built again on every row must not go through a thousand names there.
 */
const packCrowds = new WeakMap<readonly number[], Map<string, number>>();

function crowdOfPack(weights: readonly number[], gen: GenSpec, crowd: () => number): number {
  // A short plain list has the weights of every other plain list of its length.
  if (weights.length <= 100) return crowd();
  const dress = [gen.attrs['mask'] ?? '', gen.attrs['case'] ?? ''].join(SOH);
  const held = packCrowds.get(weights) ?? new Map<string, number>();
  packCrowds.set(weights, held);
  const known = held.get(dress) ?? crowd();
  held.set(dress, known);
  return known;
}

function ofMix(mix: MixSpec, streamId: string, rows: string, build: Build): Source[] {
  if (mix.cases.length === 0) return [];
  const texts = mix.cases.map((body) => unlessBlank(literalOf(body, build.inject)));
  const weights = percentWeights(mix.attrs['percent'], mix.cases.length);
  const asked = mix.attrs['percent'] !== undefined;
  const textOf = (card: number): string | undefined => texts[card];
  const crowd = (): number => crowdOf(deckShape(weights), textOf);
  return [{ streamId, rows, weights, textOf, crowd, asked }];
}

/** A blank repeats nothing, so it is no text to look out for. */
const unlessBlank = (text: string | undefined): string | undefined =>
  text === '' ? undefined : text;

/** What a case prints on every row; undefined when it draws anything or reads the row. */
function literalOf(spec: CaseSpec, inject: string | undefined): string | undefined {
  let text = '';
  for (const part of spec.parts) {
    if (part.kind !== 'data' || hasInterpolation(part.text, inject ?? DEFAULT_INJECT)) {
      return undefined;
    }
    text += part.text;
  }
  return text;
}

interface Listed {
  readonly values: readonly string[];
  readonly weights: readonly number[];
}

/**
 * The values and weights of a generator dealt from a deck that has shares to keep. A plain list of
 * more than a hundred values has none: it is shuffled, and any of its values is as good as another.
 */
function sharedList(gen: GenSpec, locale: string, build: Build): Listed | undefined {
  if (build.writtenOnly === true && gen.type !== 'text') return undefined;
  const listed = listedValues(gen, { ...build, fileRowLinks: new Map() }, locale);
  return listed && hasShares(listed) ? listed : undefined;
}

const hasShares = ({ weights }: Listed): boolean => deckShape(weights).even !== null;

/**
 * How firmly a cell stands on its row when another member holds its text. The one with the highest
 * number is drawn again first.
 */
export type Firmness = 0 | 1 | 2 | 3;

/** It answers to its row, a fellow member answers to it, or there is nothing in it to draw again. */
export const FIXED: Firmness = 0;
/** It was dealt, and a redraw would move a share. */
export const DEALT: Firmness = 1;
/** It holds one of many plain values, each as frequent as the next: a redraw moves two counts by one. */
export const EVEN: Firmness = 2;
/** It was drawn, and any other draw is as good: the one kind of cell a `<uniq>` draws again. */
export const DRAWN: Firmness = 3;

/** What a row did with a member: the case its mix dealt, and the subject its switch read. */
export interface RowChoice {
  readonly pick: number | undefined;
  readonly subject: (name: string) => string;
}

/**
 * The members of a group that a fellow member reads: by `parent=`, `if=`, `on=`, an expression. The
 * reader took its rows from the values these drew, so they are the last to be drawn again.
 */
export function readByFellows(
  members: readonly SequenceSpec[],
  inject: string | undefined,
): ReadonlySet<string> {
  const names = new Set(members.map((spec) => spec.name));
  const isMember = (name: string): boolean => names.has(name);
  return new Set(
    members.flatMap((spec) => {
      const { columns, tested } = tiesOf(spec, inject, isMember, isMember);
      return [...columns, ...tested].filter((name) => name !== spec.name);
    }),
  );
}

/** How firmly each cell of this member stands, row by row; `read` when a fellow member reads it. */
export function firmnessOf(
  spec: SequenceSpec,
  read: boolean,
  locale: string,
  build: Build,
): (choice: RowChoice) => Firmness {
  if (read) return () => FIXED;
  if (spec.mixSpec) {
    const cases = spec.mixSpec.cases.map((body) => atLeastDealt(ofBody(body, locale, build)));
    return ({ pick }) => (pick === undefined ? DEALT : (cases[pick] ?? DEALT));
  }
  if (spec.switchSpec) {
    const { on, entries, fallback } = spec.switchSpec;
    const bodies = [...entries.map((entry) => entry.value), ...(fallback ? [fallback] : [])];
    const branches = bodies.map((body) => ofBody(body, locale, build));
    const branch = branchOf(spec.switchSpec);
    return ({ subject }) => branches[branch(subject(on))] ?? FIXED;
  }
  const gens = [
    spec.gen,
    ...(spec.conditional ?? []).map((branch) => branch.gen),
    ...(spec.items ?? []).map((item) => (item.kind === 'gen' ? item.gen : undefined)),
  ];
  const firmness = most(gens.map((gen) => (gen ? firmnessOfGen(gen, locale, build) : FIXED)));
  return () => firmness;
}

/** How firmly a cell made by this generator stands. */
export function firmnessOfGen(gen: GenSpec, locale: string, build: Build): Firmness {
  // An http answer is the service's word about its row.
  if (belongsToItsRow(gen) || gen.type === 'http') return FIXED;
  const listed = listedValues(gen, { ...build, fileRowLinks: new Map() }, locale);
  if (listed) return !severalTexts(listed) ? FIXED : hasShares(listed) ? DEALT : EVEN;
  if (packKeepsShare(gen, build.packs, locale)) return firmnessOfPack(gen, build, locale);
  return gen.attrs['sample'] === 'exact' || dealsBranchesOnly(gen) ? DEALT : DRAWN;
}

/** A pattern of weighted choices with nothing to draw beside them. */
function dealsBranchesOnly(gen: GenSpec): boolean {
  const pattern = gen.attrs['value'] ?? '';
  return (
    gen.type === 'advanced_regex' &&
    advancedRegexHasWeightedChoice(pattern) &&
    !advancedRegexDrawsFreely(pattern)
  );
}

/** Can a deck of these cards print more than one text? */
function severalTexts({ values, weights }: Listed): boolean {
  const given = values.findIndex((_, card) => (weights[card] ?? 0) > 0);
  return values.some((value, card) => value !== values[given] && (weights[card] ?? 0) > 0);
}

/** A case with one generator at most: any other tells its parts apart (`dealt-parts.ts`). */
function ofBody(spec: CaseSpec, locale: string, build: Build): Firmness {
  return most(
    spec.parts.map((part) =>
      part.kind === 'gen' ? firmnessOfGen(part.gen, locale, build) : FIXED,
    ),
  );
}

const most = (all: readonly Firmness[]): Firmness =>
  all.reduce<Firmness>((loosest, one) => (one > loosest ? one : loosest), FIXED);

/** Which case a mix deals is a share, whatever stands in the case. */
export const atLeastDealt = (firmness: Firmness): Firmness =>
  firmness === FIXED ? DEALT : firmness;

/** The deck a member's cell was picked by before anything in it was drawn. */
export interface PickDeck {
  readonly streamId: string;
  readonly weights: readonly number[];
  /** Dealt in windows even to a member of a `<uniq>` (see `layoutDeck`). */
  readonly windowed?: boolean;
}

/** The deck that dealt this member its case, or its length; undefined for any other shape. */
export function pickDeckOf(spec: SequenceSpec): PickDeck | undefined {
  if (spec.mixSpec) {
    const { attrs, cases } = spec.mixSpec;
    if (cases.length === 0) return undefined;
    return {
      streamId: `${spec.name}#switch`,
      weights: percentWeights(attrs['percent'], cases.length),
    };
  }
  const own = ownGenOf(spec);
  return own && pickDeckOfGen(own.gen, own.streamId);
}

/** The one generator of a member that is neither a mix nor a switch, and the stream it draws on. */
export function ownGenOf(
  spec: SequenceSpec,
): { readonly gen: GenSpec; readonly streamId: string } | undefined {
  if (spec.gen) return { gen: spec.gen, streamId: spec.name };
  // One generator with text around it: a member has no more than one.
  const part = (spec.items ?? []).find((item) => item.kind === 'gen');
  if (part) return { gen: part.gen, streamId: `${spec.name}#p0` };
  const branch = spec.conditional?.[0];
  return branch && { gen: branch.gen, streamId: `${spec.name}#if0` };
}

/** The deck that dealt a number its length group, or a list its length. */
export function pickDeckOfGen(gen: GenSpec, streamId: string): PickDeck | undefined {
  const repeat = lengthsOfList(gen);
  if (repeat) {
    return { streamId: `${streamId}#replen`, weights: lengthWeights(repeat), windowed: true };
  }
  const lengths = lengthsOf(gen);
  return (
    lengths && {
      streamId: `${streamId}#lenpct`,
      weights: percentWeights(gen.attrs['percent'], lengths.length),
    }
  );
}

/** The picks of a column built in memory over `count` positions, by position. */
export function picksOf(
  pick: PickDeck | undefined,
  count: number,
  ctx: SequenceBuildContext,
): (position: number) => number | undefined {
  const { seed } = ctx;
  // Without a stream of its own, or on one row alone, the column was dealt by a draw.
  if (!pick || seed === undefined || (ctx.perRow === true && count === 1)) return () => undefined;
  const deck =
    pick.windowed === true
      ? deckOf(pick.weights, permuteKey(seed, pick.streamId))
      : layoutDeck(ctx, count, pick.weights, { seed, streamId: pick.streamId });
  return (position) => categoryAt(deck, position);
}

/** What the elements of a column built in memory over `count` positions were dealt, by position. */
export function heldInColumn(
  gen: GenSpec | undefined,
  streamId: string | undefined,
  count: number,
  ctx: SequenceBuildContext,
  { locale, now }: { readonly locale: string; readonly now: number },
): ((position: number) => readonly HeldElement[] | undefined) | undefined {
  const { seed, regexMaxLength, lengths, packs, dataSources } = ctx;
  if (!gen || seed === undefined || streamId === undefined) return undefined;
  if (ctx.perRow === true && count === 1) return undefined;
  const rowAt = (position: number): number => absoluteRow(ctx, position);
  const total = ctx.total ?? count;
  const run = { packs, dataSources, regexMaxLength, locale, now, total };
  const heldOf = heldElements(gen, { ...run, seed, streamId, rowAt, lengths });
  return heldOf && ((position) => heldOf(position, ctx.eligible?.get(streamId)?.[position]));
}

/** The generator held to what its row was dealt: the length, and what each element was. */
export function keepingPick(
  gen: GenSpec,
  pick: number | undefined,
  held?: readonly HeldElement[],
): GenSpec {
  if (held) return { ...keepingPick(gen, pick), held };
  if (pick === undefined) return gen;
  const repeat = lengthsOfList(gen);
  if (repeat) {
    const { lengths: _, ...attrs } = gen.attrs;
    return { ...gen, attrs: { ...attrs, repeat: String(repeat.min + pick) } };
  }
  const group = lengthsOf(gen)?.[pick];
  return group ? withLength(gen, group) : gen;
}

/** The lengths a list may have, when there are several. */
export function lengthsOfList(gen: GenSpec): RepeatSpec | undefined {
  const repeat = parseRepeat(gen.attrs);
  return repeat && repeat.max > repeat.min ? repeat : undefined;
}

function lengthsOf(gen: GenSpec): ReturnType<typeof numberLengthChoicesOf> {
  if ((gen.attrs['repeat'] ?? '').trim() !== '') return undefined;
  const lengths = numberLengthChoicesOf(gen);
  return lengths && lengths.length > 1 ? lengths : undefined;
}
