/**
 * A `<gen type="template">` whose `value` interpolates a column —
 * `value="common.vehicle.model.${{Brand}}"`: the row's own Brand says which pack it draws from.
 *
 * One rule on every engine: the rows whose address comes out the same are a column of their own,
 * built as a template with that address written out is built. They are numbered as they stand in
 * the file and drawn on a stream of their own, the way the rows of a `<switch>` case are. So the
 * shares a pack keeps are exact on every hundred of the rows that read it, and whatever a template
 * takes works here because the same code applies it.
 *
 * The stream is named for the first row of the address, not for its text. The text is data: in
 * another language `medical.diagnosisByAncestry.${{Ancestry}}` ends in another word, and one seed
 * has to land on the same condition there.
 *
 * Each row used to draw for itself, and a weighted pack came out near its shares, not on them.
 *
 * `repeat=` belongs to the whole column: `lengths=` is a share of ITS rows, so the lengths are
 * dealt over them and only the elements are counted address by address.
 */

import { packFault, resolvePackAddress } from '../data-pack/index.js';
import { Tally } from '../distribution/tally.js';
import { DEFAULT_INJECT, interpolateWith, interpolationNames } from '../processor/interpolate.js';
import { resolveTemplate } from '../templates/resolver.js';
import { isDynamicTemplateValue } from '../validator/known.js';

import type { SequenceBuildOptions } from './build.js';
import type { SequenceBuildContext } from './context.js';
import type { RawList } from './modifiers.js';
import type { ColumnRun } from './pack-redraw.js';
import { absoluteRow, keyedDraws } from './per-row.js';
import { parseRepeat, repeatDeal, type RepeatDeal, type RepeatSpec } from './repeat.js';
import { countedPartition, type Domain, type Partition } from './stream-domain.js';
import { lazy } from './stream-lazy.js';
import type { RawColumn } from './stream-modifiers.js';
import { type CellInstant, type GenSpec, sequenceValueAt } from './types.js';

/** A `<gen type="template">` whose address a column completes. */
export function isDynamicTemplateGen(gen: GenSpec): boolean {
  return gen.type === 'template' && isDynamicTemplateValue(gen.attrs['value'] ?? '');
}

type Reads = Pick<SequenceBuildContext, 'hasColumn' | 'valueAt' | 'packs'>;

/** The addresses one generator comes to, numbered in the order they are met. */
class Addresses {
  private readonly numbers = new Map<string, number>();
  private readonly known: string[] = [];
  private readonly template: string;

  public constructor(
    private readonly gen: GenSpec,
    private readonly locale: string,
    private readonly reads: Reads,
  ) {
    this.template = gen.attrs['value'] ?? '';
  }

  public get size(): number {
    return this.known.length;
  }

  /** The columns the address reads, each once. */
  public names(): string[] {
    return [...new Set(interpolationNames(this.template, DEFAULT_INJECT))];
  }

  /** The number of the address row `row` comes to. */
  public at(row: number): number {
    const { hasColumn, valueAt } = this.reads;
    return this.with((name) =>
      hasColumn?.(name) === true ? (valueAt?.(name, row) ?? '') : undefined,
    );
  }

  /** The number of the address these values make. */
  public with(read: (name: string) => string | undefined): number {
    const address = interpolateWith(this.template, DEFAULT_INJECT, read);
    let number = this.numbers.get(address);
    if (number === undefined) {
      number = this.known.length;
      this.numbers.set(address, number);
      this.known.push(address);
    }
    return number;
  }

  /** The gen with address `number` written out. An address nothing answers to stops the run. */
  public genOf(number: number): GenSpec {
    const address = this.known[number] ?? '';
    const { attrs } = this.gen;
    const { packs } = this.reads;
    const pack = packs?.get(resolvePackAddress(address, attrs['local'] ?? this.locale, packs));
    // The address is right and the file behind it is not: its own fault, in its own words.
    const fault = packs && pack ? packFault(packs, pack.address, this.locale) : undefined;
    if (fault !== undefined) throw new Error(fault);
    if (!pack && !resolveTemplate(address)) {
      throw new Error(
        `sequence: template value "${this.template}" resolved to unknown address "${address}"`,
      );
    }
    return { ...this.gen, attrs: { ...attrs, value: address } };
  }
}

/** The stream the rows of one address are drawn on: the column's own, and the first of the rows. */
function streamOf(column: string, firstRow: number): string {
  return `${column}#at${String(firstRow)}`;
}

/** The rows of one address, as a column of their own. */
interface AddressRows {
  readonly ctx: SequenceBuildContext;
  readonly count: number;
}

/** The column in memory split by address: each with its gen, its rows, and their places in it. */
function byAddress(
  gen: GenSpec,
  count: number,
  locale: string,
  ctx: SequenceBuildContext,
): { readonly one: GenSpec; readonly over: AddressRows; readonly places: readonly number[] }[] {
  const addresses = new Addresses(gen, locale, ctx);
  const positions: number[][] = [];
  for (let i = 0; i < count; i++) {
    (positions[addresses.at(absoluteRow(ctx, i))] ??= []).push(i);
  }
  const lengths = lengthsOf(gen, count, ctx);
  return positions.map((places, part) => {
    const rows = places.map((i) => absoluteRow(ctx, i));
    const own: SequenceBuildContext = {
      ...ctx,
      streamId: ctx.streamId === undefined ? undefined : streamOf(ctx.streamId, rows[0] ?? 0),
      rows,
      lengths: lengths && lengthsAt(places, lengths),
    };
    return { one: addresses.genOf(part), over: { ctx: own, count: places.length }, places };
  });
}

/** The column in memory: the rows are in hand, so each address gets its own. */
export function buildDynamicTemplate(
  gen: GenSpec,
  count: number,
  locale: string,
  ctx: SequenceBuildContext,
  instantsOut: CellInstant[] | undefined,
  buildPart: (gen: GenSpec, over: AddressRows, instantsOut?: CellInstant[]) => string[],
): string[] {
  const out = new Array<string>(count).fill('');
  for (const { one, over, places } of byAddress(gen, count, locale, ctx)) {
    const dates: CellInstant[] | undefined = instantsOut && [];
    const values = buildPart(one, over, dates);
    places.forEach((i, k) => {
      out[i] = values[k] ?? '';
      if (instantsOut) instantsOut[i] = dates?.[k];
    });
  }
  return out;
}

/** The same with `repeat=`: the lists of the column, asked for one after another. */
export function dynamicTemplateLists(
  gen: GenSpec,
  count: number,
  locale: string,
  ctx: SequenceBuildContext,
  listsOfPart: (gen: GenSpec, over: AddressRows) => (position: number) => RawList,
): (position: number) => RawList {
  const lists = new Array<() => RawList>(count);
  for (const { one, over, places } of byAddress(gen, count, locale, ctx)) {
    const listAt = listsOfPart(one, over);
    places.forEach((i, k) => {
      lists[i] = () => listAt(k);
    });
  }
  return (position) => lists[position]?.() ?? { raws: [] };
}

/** The lengths of the whole column; undefined without `repeat=`, and for a row drawn on its own. */
function lengthsOf(gen: GenSpec, count: number, ctx: SequenceBuildContext): RepeatDeal | undefined {
  const repeat = parseRepeat(gen.attrs);
  const keyed = ctx.perRow === true && count === 1 ? undefined : keyedDraws(ctx);
  return repeat && keyed ? repeatDeal(repeat, keyed.seed, keyed.streamId) : undefined;
}

/** The lengths of the rows at `positions`, their elements numbered from the first of them. */
function lengthsAt(positions: readonly number[], lengths: RepeatDeal): RepeatDeal {
  const starts: number[] = [];
  let start = 0;
  for (const i of positions) {
    starts.push(start);
    start += lengths.keepAt(i);
  }
  const keepAt = (k: number): number => lengths.keepAt(positions[k] ?? 0);
  return { keepAt, at: (k) => ({ keep: keepAt(k), start: starts[k] ?? 0 }) };
}

/** The column for the streaming engines. An address is built when the first row that reads it is. */
export function streamDynamicTemplate(
  gen: GenSpec,
  domain: Domain,
  { streamId, seed, locale, options }: ColumnRun,
  buildPart: (streamId: string, gen: GenSpec, domain: Domain) => RawColumn,
): RawColumn {
  const addresses = new Addresses(gen, locale, options);
  const repeat = parseRepeat(gen.attrs);
  const addressAt = (i: number): number => (domain.has(i) ? addresses.at(i) : -1);
  const rows = repeat
    ? elementsByAddress(addressAt, domain, repeat, repeatDeal(repeat, seed, streamId))
    : (dealtRows(addresses, domain, options) ??
      countedPartition(addressAt, 1, options.total ?? 0, domain.wholeRun));
  // The first row of each address. A run read from its top meets every row once, in order; a
  // worker that starts further down looks for the first row of an address when it meets one.
  const firsts: number[] = [];
  let next = 0;
  const meetNext = (): void => {
    const part = rows.partAt(next);
    if (part >= 0) firsts[part] ??= next;
    next += 1;
  };
  const firstRowOf = (part: number): number => {
    for (;;) {
      const first = firsts[part];
      if (first !== undefined) return first;
      meetNext();
    }
  };
  const parts: RawColumn[] = [];
  const builtAt = (i: number): RawColumn | undefined => {
    if (i === next) meetNext();
    const part = rows.partAt(i);
    if (part < 0) return undefined;
    return (parts[part] ??= buildPart(
      streamOf(streamId, firstRowOf(part)),
      addresses.genOf(part),
      rows.domain(part),
    ));
  };
  if (repeat) return { listAt: (i) => builtAt(i)?.listAt?.(i) };
  const sequence = lazy(streamId, (i) => {
    const built = builtAt(i)?.sequence;
    return built && sequenceValueAt(built, i);
  });
  return { sequence: { ...sequence, instantAt: (i) => builtAt(i)?.sequence?.instantAt?.(i) } };
}

/**
 * The rows of each address read off the deck of the one column that decides it. The numbers are the
 * ones counting gives; this only spares a run split over threads the count from its first row.
 */
function dealtRows(
  addresses: Addresses,
  domain: Domain,
  options: SequenceBuildOptions,
): Partition | undefined {
  const [name, ...others] = addresses.names();
  const subject = name === undefined ? undefined : options.dealt?.(name);
  if (!domain.full || others.length > 0 || subject?.plain !== true) return undefined;
  const numberOf = (value: string): number => addresses.with(() => value);
  subject.values.forEach(numberOf);
  const rows = subject.split(numberOf, addresses.size);
  return {
    partAt: rows.partAt,
    domain: (part) => ({ ...rows.domain(part), wholeRun: domain.wholeRun }),
  };
}

/**
 * The rows of a repeating column by address, with the elements of each address numbered down the
 * file. A list is read by the place of its elements, never by the row's number, so a row's number
 * here is the row, and `lengths` turns it into that place.
 */
function elementsByAddress(
  addressAt: (i: number) => number,
  domain: Domain,
  repeat: RepeatSpec,
  lengths: RepeatDeal,
): Partition {
  // One row is asked about several times in a row: whose it is, how many elements, from which one.
  let lastRow = -1;
  let lastPart = -1;
  const partAt = (i: number): number => {
    if (i !== lastRow) {
      lastPart = addressAt(i);
      lastRow = i;
    }
    return lastPart;
  };
  const keepAt = (i: number): number => lengths.keepAt(domain.popIndexAt(i) ?? 0);
  // A card is the address and the length together; the length is what it adds to its address.
  const width = repeat.max + 1;
  const elements = new Tally({
    lanes: 1,
    cardAt: (i) => {
      const part = partAt(i);
      return part < 0 ? -1 : part * width + keepAt(i);
    },
    laneOf: (card) => Math.floor(card / width),
    stepOf: (card) => card % width,
  });
  const has = (part: number, i: number): boolean => partAt(i) === part;
  return {
    partAt,
    domain: (part) => ({
      has: (i) => has(part, i),
      popIndexAt: (i) => (has(part, i) ? i : undefined),
      size: domain.size,
      full: false,
      wholeRun: domain.wholeRun,
      lengths: { keepAt, at: (i) => ({ keep: keepAt(i), start: elements.before(i) ?? 0 }) },
    }),
  };
}
