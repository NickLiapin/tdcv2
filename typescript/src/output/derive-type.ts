/**
 * Work out a column's type from the GENERATOR that feeds it, when `type=` was
 * not declared.
 *
 * This is the reliable middle step of the resolution order: we know a column
 * came from `type="number"` without decimals, so it is an int64 — far safer
 * than guessing from the rendered text, which is how `007` silently becomes 7.
 * When we cannot tell, we return undefined and the caller falls back to string,
 * which never corrupts data.
 * Spec: docs/specs/2026-07-19-typed-output-and-parquet-writer.md §4.
 */

import { counterOf } from '../generators/counter.js';
import { parseMissing } from '../generators/missing.js';
import { keepsLeadingZeros } from '../generators/number.js';
import { readAccumulate } from '../sequence/accumulate.js';
import type { GenSpec, SequenceSpec } from '../sequence/types.js';

import type { BlankCells } from './blank-cells.js';
import { flagOwner, resolveColumnSource, writesFlag } from './column-source.js';
import { parseColumnType, type ColumnType, type OutputColumnType } from './column-type.js';

/** The types this file can tell from a config. */
type Kind = 'bool' | 'int64' | 'double' | 'date' | 'uuid';

/**
 * The single sequence a template refers to, if it is exactly one substitution
 * and nothing else (`${{Id}}`). Composite text has no single source type.
 */
export function soleReference(template: string, inject: string): string | undefined {
  const marker = inject.indexOf('%');
  if (marker < 0) return undefined;
  const prefix = inject.slice(0, marker);
  const suffix = inject.slice(marker + 1);
  const text = template.trim();
  if (!text.startsWith(prefix) || !text.endsWith(suffix)) return undefined;
  const inner = text.slice(prefix.length, text.length - suffix.length);
  // A second marker means more than one substitution (or literal text between).
  if (inner.length === 0 || inner.includes(prefix) || inner.includes('|')) return undefined;
  return inner.trim();
}

/**
 * A `<mix>` column's type, when every branch agrees on one.
 *
 * Deliberately strict: each `<case>` must be exactly one `<gen>` (no literal
 * text, no nested mix) and all of them must derive to the same type. A mix of
 * a number and a word is text, and any doubt falls back to string — the rule
 * that keeps `007` from becoming 7.
 */
function mixKind(
  mixSpec: NonNullable<SequenceSpec['mixSpec']>,
  specs: readonly SequenceSpec[],
  keepZeros: boolean,
): Kind | undefined {
  const gens: GenSpec[] = [];
  for (const caseSpec of mixSpec.cases) {
    const only = caseSpec.parts.length === 1 ? caseSpec.parts[0] : undefined;
    if (only?.kind !== 'gen') return undefined;
    gens.push(only.gen);
  }
  return agreedKind(gens, specs, keepZeros);
}

/**
 * The one type every gen derives to, or undefined when any of them cannot be
 * typed or two disagree. A `<mix>`'s cases and an `if=` sequence's branches
 * are both "one of these gens per row", so both are typed by this rule. That one
 * branch can be blank and another cannot is no disagreement: the column is nullable.
 */
function agreedKind(
  gens: readonly GenSpec[],
  specs: readonly SequenceSpec[],
  keepZeros: boolean,
): Kind | undefined {
  // A branch that repeats puts a list in the cell, and `3,1` is no number.
  if (gens.some(repeats)) return undefined;
  // Reuse the single-gen rules by asking about a throwaway spec of that gen.
  const kinds = new Set(
    gens.map((gen) => columnKind('\u0000mix', [{ name: '\u0000mix', gen }, ...specs], keepZeros)),
  );
  return kinds.size === 1 ? [...kinds][0] : undefined;
}

/**
 * Derive a column's type from the sequence specs, or undefined when it cannot be told
 * confidently. Whether the column can be blank is `BlankCells`' question, not this one's.
 *
 * `keepZeros` is off for a sum: `007` is text in a column of its own, and still the number 7
 * when it is added up.
 */
export function columnKind(
  name: string,
  specs: readonly SequenceSpec[],
  keepZeros = true,
): Kind | undefined {
  const spec = specs.find((s) => s.name === name);
  // A ground-truth flag column is minted by a gen's `anomaly_flag` or a
  // `<mix flag="…">`, not declared as its own <sequence>.
  if (!spec) return flagKind(name, specs);
  if (spec.mixSpec) return mixKind(spec.mixSpec, specs, keepZeros);
  if (spec.conditional) {
    return agreedKind(
      spec.conditional.map((branch) => branch.gen),
      specs,
      keepZeros,
    );
  }
  const gen = spec.gen;
  if (!gen) return undefined;

  // Output formatting rewrites the text, so the value is no longer its raw type.
  if (gen.attrs['mask'] !== undefined || gen.attrs['case'] !== undefined) return undefined;

  // `missing_as="NULL"` prints a WORD where the value went missing, so the column
  // holds text — calling it int64 killed the run on the first missing row.
  const missing = parseMissing(gen.attrs);
  if (missing !== undefined && missing.p > 0 && missing.token !== '') return undefined;

  switch (gen.type) {
    case 'number': {
      // `0000..9999` and `length="6"` ask for a width, and a number has none: `0970` would be
      // written as 970. The zeros are what the config asked for, so the column is text.
      if (keepZeros && keepsLeadingZeros(gen.attrs)) return undefined;
      const decimals = Number(gen.attrs['decimals'] ?? '0');
      return Number.isFinite(decimals) && decimals > 0 ? 'double' : 'int64';
    }
    case 'increment':
    case 'decrement': {
      // A counter is whole until the config says otherwise. `value="9.99"` or
      // `step="0.50"` — the fractional steps the counters page teaches — make
      // every cell fractional, and calling that an int64 does not merely
      // mislabel it: the Parquet writer refuses the first row and the run dies,
      // on a config that prints perfectly well as text.
      return counterOf(gen).decimals > 0 ? 'double' : 'int64';
    }
    case 'timeseries':
    case 'pattern':
      // A pattern draws a NUMBER from a shape — `y_range="1..30"` is a range of
      // numbers whatever the curve looks like — so it types exactly like a
      // timeseries. It used to fall through to text, which is the worst place
      // for it: the drawn-shape generator is the one a data-science reader
      // reaches for, and a string column is precisely the repair in pandas that
      // typed output exists to remove.
      return Number(gen.attrs['decimals'] ?? '0') > 0 ? 'double' : 'int64';
    case 'running': {
      // A running total is the arithmetic of the column it reads, so its type is
      // that column's — recursively, since `of=` may name another derived one.
      // `sum`, `min` and `max` of whole numbers are whole numbers; `decimals=`
      // on the running gen itself makes it fractional whatever the source was.
      if (Number(gen.attrs['decimals'] ?? '0') > 0) return 'double';
      const source = (gen.attrs['of'] ?? '').trim();
      if (source === '' || source === name) return undefined;
      // Only a numeric source gives a numeric total. Anything else — or a source
      // this file cannot type — stays text rather than guessing.
      return numericKind(source, specs, keepZeros && readAccumulate(gen.attrs) !== 'sum');
    }
    case 'stat': {
      // A statistic's type follows the OPERATION, which is declared. Counting is
      // whole by definition; a mean, a median and a standard deviation are not,
      // whatever they are computed from; a sum, a minimum and a maximum keep the
      // source column's type, the way `running` does.
      if (Number(gen.attrs['decimals'] ?? '0') > 0) return 'double';
      const op = (gen.attrs['op'] ?? '').trim();
      if (op === 'count') return 'int64';
      if (op === 'mean' || op === 'median' || op === 'stddev') {
        return 'double';
      }
      if (op !== 'sum' && op !== 'min' && op !== 'max') return undefined;
      const source = (gen.attrs['of'] ?? '').trim();
      if (source === '' || source === name) return undefined;
      return numericKind(source, specs, keepZeros && op !== 'sum');
    }
    case 'formula': {
      // A formula's type is knowable exactly when the config declared how many
      // digits it wants, and not otherwise: `expr="A + 1"` is a whole number,
      // `expr="A / 2"` is not, and `expr="A > 5 ? over : under"` is a WORD. So
      // `decimals=` is the one honest signal, and without it the column stays
      // text — the same "never corrupt data" rule the rest of this file follows.
      const raw = (gen.attrs['decimals'] ?? '').trim();
      if (raw === '') return undefined;
      const decimals = Number(raw);
      if (!Number.isFinite(decimals)) return undefined;
      return decimals > 0 ? 'double' : 'int64';
    }
    case 'file': {
      // A file is a bag of whatever the file holds, so an ordinary read stays
      // text. `read="quantile"` is the exception, and not by inspection of the
      // values: the file MUST be numeric or the run refuses, so the column is a
      // number by construction — the same kind of fact about the generator that
      // types every other case here.
      //
      // Which number is decided by the config alone, because this layer never
      // opens the file. `decimals="0"` is the one declaration that promises
      // whole values; without it the precision comes from the source and may be
      // fractional, so the safe numeric answer is a double. A double holds every
      // value such a column can produce, and 31 written as 31.0 loses nothing —
      // where a string column loses the type outright.
      if ((gen.attrs['read'] ?? '').trim() !== 'quantile') return undefined;
      const raw = (gen.attrs['decimals'] ?? '').trim();
      const decimals = raw === '' ? undefined : Number(raw);
      return decimals === 0 ? 'int64' : 'double';
    }
    case 'date':
      // The default rendering is locale-shaped (e.g. 05/25/1996), NOT ISO, so a
      // date column is only safe to infer when the config asked for ISO output.
      // Otherwise fall through to text; the user can still declare type="date".
      return gen.attrs['format'] === 'YYYY-MM-DD' ? 'date' : undefined;
    case 'template':
      return gen.attrs['value']?.endsWith('.uuid') === true ? 'uuid' : undefined;
    default:
      return undefined;
  }
}

/** A flag is true or false; one a branch writes per element is a list on some rows, so text. */
function flagKind(name: string, specs: readonly SequenceSpec[]): Kind | undefined {
  const owner = flagOwner(name, specs);
  const lists = owner?.conditional?.some(({ gen }) => writesFlag(gen, name) && repeats(gen));
  return owner && lists !== true ? 'bool' : undefined;
}

/** The type of a total or a statistic that keeps its source's own: a number, or not told. */
function numericKind(
  source: string,
  specs: readonly SequenceSpec[],
  keepZeros: boolean,
): Kind | undefined {
  const kind = columnKind(source, specs, keepZeros);
  return kind === 'int64' || kind === 'double' ? kind : undefined;
}

/**
 * The type of a `<data>` column that declared none.
 *
 * Asked of the generator that feeds it, and text when that does not say: we never guess from
 * values, and a string never corrupts data. The column is nullable when the config can leave its
 * cell empty — such a row is a NULL, not a reason to stop, because nobody declared the column
 * required.
 *
 * A generator that repeats, and a field of a per-row pool, put several values in one cell: that is
 * a LIST of whatever a single value would have been, its elements text when they cannot be told.
 * A list has no NULL of its own, an empty cell being an empty list; its ELEMENTS are nullable
 * where one of them can be empty.
 */
export function inferColumnType(
  template: string,
  inject: string,
  specs: readonly SequenceSpec[],
  blanks: BlankCells,
): OutputColumnType {
  const sole = soleReference(template, inject);
  const source = sole === undefined ? undefined : resolveColumnSource(sole, specs, blanks.pools);
  if (!source) return scalarType('string', blanks.template(template, specs));
  const kind = source.made ?? columnKind(source.name, source.specs) ?? 'string';
  const many =
    repeatSeparatorOf(source.name, source.specs) !== undefined ||
    holdsFlagList(source.name, source.specs);
  if (source.list === true) {
    // A member that holds a list of its own is one element here, its values joined.
    return { kind: 'list', element: scalarType(many ? 'string' : kind, blanks.value(source)) };
  }
  if (many) return { kind: 'list', element: scalarType(kind, blanks.element(source)) };
  return scalarType(kind, blanks.template(template, specs));
}

function scalarType(kind: Kind | 'string', nullable: boolean): ColumnType {
  return parseColumnType(nullable ? `${kind}|null` : kind);
}

/**
 * The `separator` of the generator feeding `name`, or undefined when it does
 * not repeat. This is what a list column splits its rendered text on, so the
 * text view and the typed view can never disagree about where a value ends.
 */
export function repeatSeparatorOf(
  name: string,
  specs: readonly SequenceSpec[],
): string | undefined {
  const gen = specs.find((s) => s.name === name)?.gen;
  return gen && repeats(gen) ? (gen.attrs['separator'] ?? ',') : undefined;
}

/**
 * Is `name` the `anomaly_flag` of a generator that repeats? Its cell holds a flag per element of
 * the value beside it.
 */
export function holdsFlagList(name: string, specs: readonly SequenceSpec[]): boolean {
  if (specs.some((s) => s.name === name)) return false;
  const gen = flagOwner(name, specs)?.gen;
  return gen !== undefined && repeats(gen);
}

function repeats(gen: GenSpec): boolean {
  return (gen.attrs['repeat'] ?? '').trim() !== '';
}
