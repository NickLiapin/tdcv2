/**
 * Which columns can be empty on some row — asked of the config, before a row exists.
 *
 * A typed column is required or nullable, and that is written in the file's header, so it cannot
 * wait for the first blank to turn up. A blank travels: it starts where a value goes missing, a
 * `parent=` leaves a row out or a list holds an empty item, and passes through every column
 * computed from that one — a formula, a running total, a date measured from it, a branch of a
 * `<mix>`. Each construct's rule below is the one its engine follows.
 *
 * A column that only MAY be blank as far as the config can tell counts as one that can.
 */

import { computeCanBeBlank } from '../compute/can-be-blank.js';
import { parseColumnOffset } from '../date/calendar.js';
import { expressionCanBeBlank, readsBlank, type ExpressionColumns } from '../expr/can-be-blank.js';
import { genFormatter } from '../format/transforms.js';
import { advancedRegexCanBeEmpty } from '../generators/advanced-regex.js';
import { expressionParams } from '../generators/distribution.js';
import { parseMissing } from '../generators/missing.js';
import { computeAllowedIntervals, parseNumberRanges } from '../generators/number.js';
import { regexCanBeEmpty } from '../generators/regex.js';
import { canPrintNothing } from '../processor/interpolate.js';
import { specHoldsList } from '../sequence/list-items.js';
import type { PoolSpec } from '../sequence/pool.js';
import { parseRepeat } from '../sequence/repeat.js';
import type { RowPoolSpec } from '../sequence/row-pool.js';
import type { CaseSpec, GenSpec, SequenceSpec, SwitchSpec } from '../sequence/types.js';

import {
  flagOwner,
  resolveColumnSource,
  type ColumnSource,
  type SourceStep,
  writesFlag,
} from './column-source.js';

type Specs = readonly SequenceSpec[];

export class BlankCells {
  /** What is being asked about now: a column that reads itself (`prev`) adds no blank of its own. */
  private readonly asking = new Set<object>();

  public constructor(
    public readonly pools: readonly PoolSpec[],
    private readonly inject: string,
  ) {}

  /** Can a `<data>` text print nothing at all on some row? */
  public template(text: string, specs: Specs): boolean {
    return canPrintNothing(text, this.inject, (name) => this.column(name, specs));
  }

  /** Can `${{name}}` be empty on some row? */
  public column(name: string, specs: Specs): boolean {
    const source = resolveColumnSource(name, specs, this.pools);
    if (!source) return false;
    return source.via.some((step) => this.withoutRecord(step)) || this.value(source);
  }

  /** The same with the way there taken as open: can ONE element of a per-row pool's list be? */
  public value(source: ColumnSource): boolean {
    if (source.made) return false;
    const spec = source.specs.find((s) => s.name === source.name);
    if (spec) return this.sequence(spec, source.specs);
    const owner = flagOwner(source.name, source.specs);
    return owner !== undefined && this.flag(source.name, owner);
  }

  /** A flag is written for every row its column has, a row whose value went missing included. */
  private flag(name: string, { parent, gen, conditional }: SequenceSpec): boolean {
    const gens = gen ? [gen] : (conditional ?? []).map((branch) => branch.gen);
    return (
      parent !== undefined ||
      conditional?.every((branch) => branch.cond !== undefined) === true ||
      // `repeat="0..2"` may make no element at all, and then there is nothing to label.
      gens.some((one) => writesFlag(one, name) && parseRepeat(one.attrs)?.min === 0)
    );
  }

  /** Can one element of the list a `repeat=` makes be empty? */
  public element({ name, specs }: ColumnSource): boolean {
    const gen = specs.find((s) => s.name === name)?.gen;
    return gen !== undefined && this.drawn(gen, specs);
  }

  /** Can this row have no record at the step: outside `parent=`, or a pool with no members? */
  private withoutRecord({ spec, specs, pool }: SourceStep): boolean {
    return spec.parent !== undefined || (pool !== undefined && this.noMembers(pool, specs));
  }

  private noMembers(pool: RowPoolSpec, specs: Specs): boolean {
    // `per="Day"` on a row whose Day is blank is no group at all.
    if (pool.lifetime?.kind === 'per' && this.column(pool.lifetime.column, specs)) return true;
    const count = pool.countSpec;
    if (count?.kind === 'fixed') return count.n < 1;
    if (count?.kind === 'range') return count.lo < 1;
    return !count || this.column(count.column, specs) || !atLeastOne(count.column, specs);
  }

  private sequence(spec: SequenceSpec, specs: Specs): boolean {
    const key = spec.gen ?? spec;
    if (this.asking.has(key)) return false;
    this.asking.add(key);
    const blank = spec.parent !== undefined || this.body(spec, specs);
    this.asking.delete(key);
    return blank;
  }

  private body(spec: SequenceSpec, specs: Specs): boolean {
    if (spec.gen) return this.gen(spec.gen, specs);
    if (spec.conditional) {
      const branches = spec.conditional;
      return (
        branches.every((branch) => branch.cond !== undefined) ||
        branches.some((branch) => this.gen(branch.gen, specs))
      );
    }
    if (spec.mixSpec) return spec.mixSpec.cases.some((c) => this.case(c, specs));
    if (spec.switchSpec) return this.switch(spec.switchSpec, specs);
    if (spec.compute) {
      return computeCanBeBlank(spec.compute.node, (name) => this.column(name, specs));
    }
    // Parts written one after another are empty only when every one of them is.
    return (
      spec.items?.every((item) =>
        item.kind === 'text' ? item.text === '' : item.kind !== 'gen' || this.gen(item.gen, specs),
      ) === true
    );
  }

  private case(spec: CaseSpec, specs: Specs): boolean {
    return spec.parts.every((part) => {
      switch (part.kind) {
        case 'data':
          return this.template(part.text, specs);
        case 'gen':
          return this.gen(part.gen, specs);
        case 'mix':
          return part.mixSpec.cases.some((c) => this.case(c, specs));
        case 'switch':
          return this.switch(part.switchSpec, specs);
      }
    });
  }

  private switch(spec: SwitchSpec, specs: Specs): boolean {
    const unmatched = spec.fallback
      ? this.case(spec.fallback, specs)
      : !answersEverything(spec, specs) || this.column(spec.on, specs);
    return unmatched || spec.entries.some((entry) => this.case(entry.value, specs));
  }

  private gen(gen: GenSpec, specs: Specs): boolean {
    return parseRepeat(gen.attrs)?.min === 0 || this.drawn(gen, specs);
  }

  /** One value of a generator, after `missing=`, `mask=` and `case=` had their say. */
  private drawn(gen: GenSpec, specs: Specs): boolean {
    const missing = parseMissing(gen.attrs);
    if (missing !== undefined && missing.p > 0 && missing.token === '') return true;
    // The shortest value there is, one character: does the mask leave anything of it?
    const format = genFormatter(gen.attrs['mask'], gen.attrs['case']);
    return format?.('x') === '' || this.generated(gen, specs);
  }

  private generated({ type, attrs }: GenSpec, specs: Specs): boolean {
    const reads: ExpressionColumns = {
      blank: (name) => this.column(name, specs),
      list: (name) => this.holdsList(name, specs),
    };
    const column = (name: string | undefined): boolean => reads.blank((name ?? '').trim());
    switch (type) {
      case 'text':
        return (attrs['value'] ?? '').split(',').some((item) => item.trim() === '');
      case 'regex':
        return regexCanBeEmpty(attrs['value'] ?? '');
      case 'advanced_regex':
        return advancedRegexCanBeEmpty(attrs['value'] ?? '');
      case 'formula':
        return expressionCanBeBlank(attrs['expr'] ?? '', reads);
      case 'number':
        // A distribution whose parameter reads an empty cell has nothing to draw from.
        return (
          (attrs['distribution'] ?? '').trim() !== '' &&
          expressionParams(attrs).some((name) => readsBlank(attrs[name] ?? '', reads))
        );
      case 'running':
        return column(attrs['of']);
      case 'stat':
        // A statistic of no values at all is no value; a count of them is 0.
        return (attrs['op'] ?? '').trim() !== 'count' && column(attrs['of']);
      case 'date':
        return column(attrs['of']) || column(parseColumnOffset(attrs['plus'])?.column);
      case 'file':
        // `row=` reads whatever the CSV line has there; a plain read refuses a blank cell.
        return (attrs['row'] ?? '').trim() !== '';
      case 'http':
        return true; // the service decides what a line holds
      default:
        return false;
    }
  }

  private holdsList(name: string, specs: Specs): boolean {
    const source = resolveColumnSource(name, specs, this.pools);
    const spec = source?.specs.find((s) => s.name === source.name);
    return source?.list === true || (spec !== undefined && specHoldsList(spec));
  }
}

/** Is the column a count that is never 0 — a `number` whose every value is above it? */
function atLeastOne(name: string, specs: Specs): boolean {
  const gen = specs.find((s) => s.name === name)?.gen;
  const value = (gen?.attrs['value'] ?? '').trim();
  if (gen?.type !== 'number' || value === '' || gen.attrs['distribution'] !== undefined) {
    return false;
  }
  const ranges = parseNumberRanges(value);
  return computeAllowedIntervals(ranges, gen.attrs['include'], gen.attrs['exclude']).every(
    (interval) => interval.min > 0n,
  );
}

/**
 * Has a `<switch>` with no `<default>` an entry for every value its subject takes? Known for a
 * plain list; any other subject may hold a value nobody wrote down.
 */
function answersEverything(spec: SwitchSpec, specs: Specs): boolean {
  const gen = specs.find((s) => s.name === spec.on)?.gen;
  if (gen?.type !== 'text' || genFormatter(gen.attrs['mask'], gen.attrs['case'])) return false;
  const keys = new Set(spec.entries.flatMap((entry) => entry.keys));
  return (gen.attrs['value'] ?? '').split(',').every((item) => keys.has(item.trim()));
}
