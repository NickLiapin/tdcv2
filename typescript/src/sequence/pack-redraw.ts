/**
 * A cell of a generator pack drawn again, with the shares of the pack's body where they were dealt.
 *
 * A pack may keep a share and draw a number beside it: a country of 70/20/10 and then five digits.
 * When a `<distinct>` or a `<uniq>` finds the text of such a cell taken, other digits are as good and
 * another country is not. So the body is built a second time off the SAME seed: every list, every
 * case and every length comes off the deck that dealt it the first time, and only the generators that
 * are loose on their rows draw off a stream of their own, named for the redraw. The builder of the
 * streaming engines answers a row at a time, so a redraw costs one row in either engine.
 *
 * Two kinds of the body's sequences stand firm. One that decides which rows another stands on — an
 * `if=`, the subject of a `<switch>`, a `parent=` — for a row that moved to another branch would take
 * a card its deck did not give it. And one whose value decides by itself whether it goes missing, for
 * another value may be answered otherwise.
 */

import { evaluateComputePredicate } from '../compute/index.js';
import { gensOf, switchesOf } from '../data-pack/body-walk.js';
import { parseOffset } from '../date/calendar.js';
import { interpolate, soleReference } from '../processor/interpolate.js';

import { readBy } from './body-reads.js';
import { readsOwnValue } from './bound-columns.js';
import type { SequenceBuildOptions } from './build.js';
import { fieldsOfRow } from './compute-sequence.js';
import { uniqNeedsColumn } from './composed.js';
import type { SequenceBuildContext } from './context.js';
import { missingTextOf } from './distinct-repair.js';
import {
  DEALT,
  DRAWN,
  type Firmness,
  FIXED,
  firmnessOfGen,
  keepingPick,
} from './distinct-shares.js';
import { resolveGenInstantAt, resolveGenListAt, resolveGenValueAt } from './gen-resolve.js';
import { measuredFrom } from './instants.js';
import { parseRepeat } from './repeat.js';
import { buildLazyRegistry } from './stream-build.js';
import { lazy } from './stream-lazy.js';
import { rejectsAndApportions } from './stream-refusals.js';
import type { Domain } from './stream-domain.js';
import { dealOf } from './stream-listed.js';
import type { FinishedColumn, RawColumn } from './stream-modifiers.js';
import { type PackBody, packBodyParts, packKeepsShare, withoutMissing } from './stream-weighted.js';
import {
  type CellInstant,
  type DrawnText,
  type GenSpec,
  type Sequence,
  type SequenceRegistry,
  type SequenceSpec,
  sequenceValueAt,
} from './types.js';

/** Which generators of a body are drawn again, and where. */
export interface DrawnAgain {
  /** The redraw: a generator drawn again takes a stream of its own with this name in it. */
  readonly stream: string;
  /** Only generators this loose, or looser, are drawn again. */
  readonly from: Firmness;
  /** Told how loose each generator is that a cell was made by. */
  readonly met: (firmness: Firmness) => void;
}

/** What a build of a body asks of the run. */
type Run = Pick<SequenceBuildContext, 'packs' | 'dataSources' | 'regexMaxLength'>;

/** The column of a pack whose cells are drawn again. */
export interface BodyColumn extends Run {
  readonly seed: string;
  readonly streamId: string;
  readonly locale: string;
  readonly now: number;
  /** The rows of the whole run. */
  readonly total: number;
}

/** Attempts a body with a `<valid>` is given for one redraw before its shares are dealt again too. */
const VALID_ATTEMPTS = 50;

/** Is this a pack whose body is laid out over the column, a share of it on every cell? */
export function laysOutBody(gen: GenSpec, packs: Run['packs'], locale: string): boolean {
  // Under `distinct="true"` a cell chooses its values and is dealt none.
  return packKeepsShare(gen, packs, locale) && parseRepeat(gen.attrs)?.distinct !== true;
}

/** How firmly a cell of such a pack stands. */
export function firmnessOfPack(
  gen: GenSpec,
  build: Pick<Run, 'packs' | 'dataSources'>,
  locale: string,
): Firmness {
  // Where the pack turns values down, a redraw may have to deal the shares again: the last resort.
  const rejects = packBodyParts(gen, build.packs, locale)?.validate !== undefined;
  return rejects ? DEALT : loosestInBody(gen, build, locale);
}

/**
 * How loose the loosest generator is that such a body draws again; `DEALT` when there is none, or
 * when the body holds what has no form a row at a time.
 */
export function loosestInBody(
  gen: GenSpec,
  build: Pick<Run, 'packs' | 'dataSources'>,
  locale: string,
): Firmness {
  const body = laysOutBody(gen, build.packs, locale) && packBodyParts(gen, build.packs, locale);
  if (!body || !body.sequences.every((spec) => builtByRow(spec, build, locale))) return DEALT;
  const firm = rowDeciders(body.sequences);
  let loosest: Firmness = DEALT;
  for (const spec of body.sequences) {
    if (firm.has(spec)) continue;
    for (const one of gensOf(spec)) {
      // A value that decides by itself whether it goes missing stands as it was drawn.
      if (readsOwnValue(one.attrs['missing_when'])) continue;
      // A pack in the body that keeps a share of its own is as loose as what is loose in it.
      const own = laysOutBody(one, build.packs, locale) ? loosestInBody : loosenessOf;
      const looseness = own(one, build, locale);
      if (looseness > loosest) loosest = looseness;
    }
  }
  return loosest;
}

/** How loose a generator of a body is; `FIXED` for one that the body's own builder looks into. */
export function loosenessOf(
  gen: GenSpec,
  build: Pick<Run, 'packs' | 'dataSources'>,
  locale: string,
): Firmness {
  if (laysOutBody(gen, build.packs, locale)) return FIXED;
  if (measuredFrom(gen) !== '') {
    const parsed = parseOffset(gen.attrs['plus']);
    return parsed.ok && parsed.offset.lo !== parsed.offset.hi ? DRAWN : FIXED;
  }
  return firmnessOfGen(gen, locale, build);
}

/** Can the builder of the streaming engines make this sequence? */
function builtByRow(spec: SequenceSpec, { packs }: Pick<Run, 'packs'>, locale: string): boolean {
  const refused = (gen: GenSpec): boolean => rejectsAndApportions(gen, { packs, locale });
  return !uniqNeedsColumn(spec) && ![...gensOf(spec)].some(refused);
}

/** The sequences of a body that decide which rows another one stands on, and those they read. */
export function rowDeciders(specs: readonly SequenceSpec[]): ReadonlySet<SequenceSpec> {
  const texts = specs.flatMap((spec) => [
    spec.parent ?? '',
    ...(spec.conditional ?? []).map((branch) => branch.cond ?? ''),
    ...[...switchesOf(spec)].map((body) => body.on),
    ...[...gensOf(spec)].map((gen) => gen.attrs['missing_when'] ?? ''),
  ]);
  return readBy(texts, specs);
}

/**
 * Draws a cell of a pack's column again, by its place among the cells and the stream of the redraw.
 * Undefined for a column with nothing to hold or nothing to draw; the redraw itself is undefined when
 * the `<valid>` of the pack turned down whatever the shares of the cell allow.
 */
export function redrawsOfBody(
  gen: GenSpec,
  column: BodyColumn,
): ((place: number, stream: string) => DrawnText | undefined) | undefined {
  const { packs, locale } = column;
  if (loosestInBody(gen, column, locale) === DEALT) return undefined;
  const body = packBodyParts(gen, packs, locale);
  if (!body) return undefined;
  const { validate } = body;
  const cells = new Map<string, BodyCell>();
  const at = (stream: string): BodyCell => {
    const known = cells.get(stream) ?? bodyCell(body, column, stream);
    cells.set(stream, known);
    return known;
  };
  if (!validate) return (place, stream) => at(stream)(place).cell;
  return (place, stream) => {
    for (let attempt = 1; attempt <= VALID_ATTEMPTS; attempt++) {
      const { cell, registry } = at(`${stream}|valid|${String(attempt)}`)(place);
      if (evaluateComputePredicate(validate, fieldsOfRow(registry, place))) return cell;
    }
    return undefined;
  };
}

/** A cell drawn again, and the columns of the body it was made from. */
type BodyCell = (place: number) => {
  readonly cell: DrawnText;
  readonly registry: SequenceRegistry;
};

/**
 * One redraw of a body. The loosest generators the cell was made by are drawn again, and the rest
 * stand: where a number is beside a list of names, each name as frequent as the next, the names stay.
 * Which generators a cell is made by is known once it was made, so a cell without a number is made
 * twice.
 *
 * What `missing=` left blank goes last of all, as `DEALT`: only a cell with nothing else to draw has
 * its blanks filled.
 */
function bodyCell(body: PackBody, column: BodyColumn, stream: string): BodyCell {
  const { sequences, output, inject } = body;
  const { seed, streamId, locale, now, total, packs, dataSources, regexMaxLength } = column;
  let loosest: Firmness = FIXED;
  const met = (looseness: Firmness): void => {
    if (looseness > loosest) loosest = looseness;
  };
  const builds = new Map<Firmness, SequenceRegistry>();
  const drawnFrom = (from: Firmness): SequenceRegistry => {
    const again = { stream, from, met };
    const run = { packs, dataSources, regexMaxLength, inject, again, walksChoices: true } as const;
    const known =
      builds.get(from) ??
      buildLazyRegistry(sequences, total, `${seed}|${streamId}`, locale, now, run);
    builds.set(from, known);
    return known;
  };
  const dated = soleReference(output, inject) ?? '';
  let last: { readonly place: number; readonly made: ReturnType<BodyCell> } | undefined;
  return (place) => {
    if (last?.place === place) return last.made;
    const made = (registry: SequenceRegistry): ReturnType<BodyCell> => ({
      cell: {
        value: interpolate(output, inject, place, registry),
        instant: registry[dated]?.instantAt?.(place),
      },
      registry,
    });
    loosest = FIXED;
    const first = made(drawnFrom(DRAWN));
    const found: Firmness = loosest;
    last = { place, made: found === DRAWN || found === FIXED ? first : made(drawnFrom(found)) };
    return last.made;
  };
}

/** A column of a build: the stream it draws on, and what it is built with. */
export interface ColumnRun {
  readonly streamId: string;
  readonly seed: string;
  readonly locale: string;
  readonly now: number;
  readonly options: SequenceBuildOptions;
}

/**
 * A column of a body with its values drawn again; `was` is the column as it was drawn first, and
 * neither has been spiked, blanked or spelled yet.
 */
export function drawnAgain(
  gen: GenSpec,
  was: RawColumn,
  domain: Domain,
  looseness: Firmness,
  again: DrawnAgain,
  run: ColumnRun,
): RawColumn {
  const { streamId, seed, locale, now, options } = run;
  const key = `${streamId}#${again.stream}`;
  const { heldAt, pickAt } = dealOf(gen, domain, run);
  const drawnAt = (i: number): GenSpec | undefined => {
    again.met(looseness);
    if (looseness < again.from) return undefined;
    return keepingPick(gen, pickAt?.(i) ?? was.sequence?.pickAt?.(i), heldAt?.(i));
  };
  const { listAt, sequence } = was;
  if (parseRepeat(gen.attrs)) {
    return {
      listAt: (i) => {
        if (!domain.has(i)) return undefined;
        const drawn = drawnAt(i);
        if (!drawn) return listAt?.(i);
        return resolveGenListAt(drawn, i, seed, key, locale, now, options);
      },
    };
  }
  const values = lazy(streamId, (i) => {
    if (!domain.has(i)) return undefined;
    const drawn = drawnAt(i);
    if (drawn) return resolveGenValueAt(drawn, i, seed, key, locale, now, options);
    return sequence && sequenceValueAt(sequence, i);
  });
  const dateOf = sequence?.instantAt;
  if (!dateOf) return { sequence: values };
  const instantAt = (i: number): CellInstant => {
    const drawn = domain.has(i) ? drawnAt(i) : undefined;
    return drawn ? resolveGenInstantAt(drawn, i, seed, key, locale, now, options) : dateOf(i);
  };
  return { sequence: { ...values, instantAt } };
}

/**
 * The same for a column with `missing=`. No cell becomes blank, and one that is stays so while the
 * cell of the pack has anything else to draw. `was` is the column as it was drawn first, and
 * `redrawn` finishes the values drawn again with the modifiers of the generator it is given.
 */
export function blanksLast(
  gen: GenSpec,
  was: FinishedColumn,
  again: DrawnAgain,
  redrawn: (gen: GenSpec) => FinishedColumn,
): FinishedColumn {
  const drawn = redrawn(gen);
  // The blanks of a list belong to its elements, and stay where they were dealt.
  if (parseRepeat(gen.attrs)) return drawn;
  const missed = missingTextOf([gen]);
  const filled = redrawn(withoutMissing(gen));
  const columnAt = (i: number): FinishedColumn => {
    const text = sequenceValueAt(was.sequence, i);
    if (text === undefined || !missed(text)) return drawn;
    // Left blank by a condition, it is blank whatever is drawn.
    if (gen.attrs['missing_when'] !== undefined) return was;
    again.met(DEALT);
    return again.from > DEALT ? was : filled;
  };
  const { name } = was.sequence;
  const valueAt = (of: (column: FinishedColumn) => Sequence | undefined) => (i: number) => {
    const column = of(columnAt(i));
    return column && sequenceValueAt(column, i);
  };
  const { flag } = drawn;
  return {
    sequence: {
      ...drawn.sequence,
      ...lazy(
        name,
        valueAt((column) => column.sequence),
      ),
      instantAt: (i) => columnAt(i).sequence.instantAt?.(i),
    },
    flag: flag && {
      name: flag.name,
      sequence: lazy(
        flag.name,
        valueAt((column) => column.flag?.sequence),
      ),
    },
  };
}

/** A date measured from another by a range, which draws its distance again; any other is as it was. */
export function offsetAgain(
  { gen }: SequenceSpec,
  again: DrawnAgain | undefined,
  seed: string,
  measured: (seed: string) => Sequence,
): Sequence {
  if (!gen || !again || loosenessOf(gen, { dataSources: {} }, '') !== DRAWN) return measured(seed);
  const sequence = measured(`${seed}|${again.stream}`);
  return {
    ...sequence,
    resolve: (i) => {
      again.met(DRAWN);
      return sequenceValueAt(sequence, i);
    },
  };
}
