/**
 * The shares of a `<distinct>`: which of its members are dealt from decks over the same rows, so
 * that the decks can be dealt together, and which cell of a row gives way when two hold one text.
 *
 * A `<distinct>` compares the finished texts of a row. Left to a redraw alone it broke the shares it
 * met: the cell drawn again was a card no deck held. So the decks of a group are dealt together
 * first (`joint-deal.ts`), and what still collides afterwards — a number beside a list, a list under
 * another `parent=` — is settled a row at a time (`distinct-repair.ts`), the cell that holds no share
 * giving way to the one that does.
 */

import { categoryAt, deckOf, deckShape, percentWeights, type Deck } from '../distribution/deck.js';
import { crowdOf, dealTogether, type CardText } from '../distribution/joint-deal.js';
import { advancedRegexHasWeightedChoice } from '../generators/advanced-regex.js';
import { genFormatter } from '../format/transforms.js';
import { permuteKey } from '../prng/permute.js';
import { DEFAULT_INJECT, hasInterpolation } from '../processor/interpolate.js';

import { belongsToItsRow, tiesOf } from './bound-columns.js';
import { fieldGens } from './composed.js';
import type { SequenceBuildContext } from './context.js';
import { isSolePart } from './list-items.js';
import { layoutDeck, listedValues } from './per-row.js';
import { numberLengthChoicesOf, packKeepsShare, withLength } from './stream-weighted.js';
import { branchOf } from './switch-branches.js';
import type { CaseSpec, GenSpec, MixSpec, SequenceSpec } from './types.js';

/** The decks dealt together, by the stream each belongs to. */
export type JointDecks = ReadonlyMap<string, Deck>;

/** What this file asks of a build. */
interface Build extends Pick<SequenceBuildContext, 'packs' | 'dataSources' | 'inject'> {
  /** Only the lists the config itself writes: `check` opens neither a pack nor a file. */
  readonly writtenOnly?: boolean;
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
  const deal = (members: readonly (readonly Source[])[]): void => {
    const byRows = new Map<string, Source[]>();
    for (const source of members.flat()) {
      if (joint.has(source.streamId)) continue; // dealt with another group already
      const held = byRows.get(source.rows);
      if (held) held.push(source);
      else byRows.set(source.rows, [source]);
    }
    for (const sources of byRows.values()) {
      if (sources.length < 2) continue;
      const decks = dealTogether(
        sources.map((s) => ({
          deck: deckOf(s.weights, permuteKey(seed, s.streamId)),
          textOf: s.textOf,
          crowd: s.crowd(),
        })),
      );
      sources.forEach((s, k) => {
        const deck = decks[k];
        if (deck) joint.set(s.streamId, deck);
      });
    }
  };

  const specByName = new Map(specs.map((spec) => [spec.name, spec]));
  for (const group of envGroups) {
    deal(
      group.map((name) => {
        const spec = specByName.get(name);
        return spec && !alone(name) ? sourcesOf(spec, locale, build) : [];
      }),
    );
  }
  for (const spec of specs) {
    if (!spec.distinctGroups || alone(spec.name)) continue;
    const gens = fieldGens(spec);
    for (const group of spec.distinctGroups) {
      deal(group.map((field) => sourcesOfField(spec.name, field, gens.get(field), locale, build)));
    }
  }
  return joint.size > 0 ? joint : undefined;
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
  if (spec.gen) return ofGen(spec.gen, name, rows, locale, build);
  if (spec.mixSpec) return ofMix(spec.mixSpec, `${name}#switch`, rows, build);
  const [branch, ...more] = spec.conditional ?? [];
  if (branch && more.length === 0) {
    const over = branch.cond === undefined ? rows : [rows, 'if', branch.cond.trim()].join(SOH);
    return ofGen(branch.gen, `${name}#if0`, over, locale, build);
  }
  if (!spec.switchSpec) return [];
  const { on, entries, fallback } = spec.switchSpec;
  const taken = new Set<string>();
  const out: Source[] = [];
  entries.forEach((entry, k) => {
    // The rows an entry takes are those of its keys that no entry above it took.
    const own = [...new Set(entry.keys)].filter((key) => !taken.has(key)).sort();
    for (const key of own) taken.add(key);
    const over = [rows, 'is', on, ...own].join(SOH);
    if (own.length > 0)
      out.push(...ofCase(entry.value, `${name}#sw${String(k)}`, over, locale, build));
  });
  if (fallback) {
    const over = [rows, 'not', on, ...[...taken].sort()].join(SOH);
    out.push(...ofCase(fallback, `${name}#swdef`, over, locale, build));
  }
  return out;
}

/** A case whose whole value is one generator or one mix. */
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
  return [];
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

/**
 * The values and weights of a generator dealt from a deck that has shares to keep. A plain list of
 * more than a hundred values has none: it is shuffled, and any of its values is as good as another.
 */
function sharedList(
  gen: GenSpec,
  locale: string,
  build: Build,
): { values: readonly string[]; weights: readonly number[] } | undefined {
  if (build.writtenOnly === true && gen.type !== 'text') return undefined;
  const listed = listedValues(gen, { ...build, fileRowLinks: new Map() }, locale);
  return listed && deckShape(listed.weights).even !== null ? listed : undefined;
}

/**
 * How firmly a cell stands on its row when another member holds its text. The one with the highest
 * number is drawn again first.
 */
export type Firmness = 0 | 1 | 2;

/** It answers to its row, a fellow member answers to it, or there is nothing in it to draw again. */
const FIXED: Firmness = 0;
/** It was dealt, and a redraw would move a share. */
const DEALT: Firmness = 1;
/** It was drawn, and any other draw is as good. */
const DRAWN: Firmness = 2;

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
  const listed = sharedList(gen, locale, build);
  if (listed) {
    const { values, weights } = listed;
    const given = values.findIndex((_, card) => (weights[card] ?? 0) > 0);
    const other = values.some((value, card) => value !== values[given] && (weights[card] ?? 0) > 0);
    return other ? DEALT : FIXED;
  }
  const keepsShare =
    gen.attrs['sample'] === 'exact' ||
    (gen.type === 'advanced_regex' && advancedRegexHasWeightedChoice(gen.attrs['value'] ?? '')) ||
    packKeepsShare(gen, build.packs, locale);
  return keepsShare ? DEALT : DRAWN;
}

function ofBody(spec: CaseSpec, locale: string, build: Build): Firmness {
  return most(
    spec.parts.map((part) => {
      if (part.kind === 'data') return FIXED;
      if (part.kind === 'gen') return firmnessOfGen(part.gen, locale, build);
      if (part.kind === 'mix') {
        return atLeastDealt(most(part.mixSpec.cases.map((body) => ofBody(body, locale, build))));
      }
      const { entries, fallback } = part.switchSpec;
      const bodies = [...entries.map((entry) => entry.value), ...(fallback ? [fallback] : [])];
      return most(bodies.map((body) => ofBody(body, locale, build)));
    }),
  );
}

const most = (all: readonly Firmness[]): Firmness =>
  all.includes(DRAWN) ? DRAWN : all.includes(DEALT) ? DEALT : FIXED;

const atLeastDealt = (firmness: Firmness): Firmness => (firmness === FIXED ? DEALT : firmness);

/** The deck a member's cell was picked by before anything in it was drawn. */
export interface PickDeck {
  readonly streamId: string;
  readonly weights: readonly number[];
}

/** The deck that dealt this member its case, or its length group; undefined for any other shape. */
export function pickDeckOf(spec: SequenceSpec): PickDeck | undefined {
  if (spec.mixSpec) {
    const { attrs, cases } = spec.mixSpec;
    if (cases.length === 0) return undefined;
    return {
      streamId: `${spec.name}#switch`,
      weights: percentWeights(attrs['percent'], cases.length),
    };
  }
  if (spec.gen) return pickDeckOfGen(spec.gen, spec.name);
  const branch = spec.conditional?.[0];
  return branch && pickDeckOfGen(branch.gen, `${spec.name}#if0`);
}

/** The deck that dealt a number its length group. */
export function pickDeckOfGen(gen: GenSpec, streamId: string): PickDeck | undefined {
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
  const deck = layoutDeck(ctx, count, pick.weights, { seed, streamId: pick.streamId });
  return (position) => categoryAt(deck, position);
}

/** The generator held to the length group its row was dealt. */
export function keepingPick(gen: GenSpec, pick: number | undefined): GenSpec {
  const group = pick === undefined ? undefined : lengthsOf(gen)?.[pick];
  return group ? withLength(gen, group) : gen;
}

function lengthsOf(gen: GenSpec): ReturnType<typeof numberLengthChoicesOf> {
  if ((gen.attrs['repeat'] ?? '').trim() !== '') return undefined;
  const lengths = numberLengthChoicesOf(gen);
  return lengths && lengths.length > 1 ? lengths : undefined;
}
