/**
 * Reject-and-retry for a pack's `<valid>` guard.
 *
 * Some identifiers have combinations that were never issued — a region code that
 * does not exist, a date inside a national ID that never happened. A pack states
 * the rule as a predicate and the engine draws again until it passes.
 *
 * What is drawn again is chosen so that a share the pack declares survives. A guard on a
 * check digit has nothing to say about a 60/40 split written beside it, and drawing the split
 * again for the rejected rows took it off its hundred: 597 rows of 1000 where 600 were asked
 * for. So:
 *
 *   - a sequence the guard does not read is left alone;
 *   - of those it reads, the ones that declare no share go first;
 *   - only when those cannot answer the guard are the shares dealt again, over the rejected
 *     rows as a column of their own. `C` of a 60/30/10 list that the guard never accepts then
 *     leaves its rows to `A` and `B` at two to one, which is their share of what passes.
 *
 * Every shape a body may hold is drawn again the way it was drawn: by the same builder.
 */

import { evaluateComputePredicate } from '../compute/index.js';
import { specDeclaresShare, type GeneratorBody } from '../data-pack/generator.js';
import { packNeedsWholeColumn, resolvePackAddress } from '../data-pack/index.js';
import { gensOf } from '../data-pack/body-walk.js';

import { fieldNamesIn, namesOfSpec, readBy, readersOf } from './body-reads.js';
import { buildSequences, type SequenceBuildOptions } from './build.js';
import { computeRow } from './compute-sequence.js';
import { drawnName } from './drawn-values.js';
import type { Sequence, SequenceSpec } from './types.js';
import { sequenceValueAt } from './types.js';

/** Fuse for reject-and-retry redraws before a generator is declared infeasible. */
const VALID_FUSE = 100;

/** Attempts that leave a declared share where it is, before the shares are dealt again too. */
const KEEP_SHARES_FOR = 50;

type Columns = Record<string, Sequence>;
type Composed = Extract<GeneratorBody, { kind: 'composed' }>;

/** One body being made valid: its columns, and what is needed to build any of them again. */
interface Body {
  readonly specs: readonly SequenceSpec[];
  readonly registry: Columns;
  readonly count: number;
  readonly prng: () => number;
  readonly locale: string;
  readonly now: number;
  readonly options: SequenceBuildOptions;
}

/**
 * Draw again, for every row whose predicate is false, what the predicate reads, up to
 * `VALID_FUSE` attempts. Each attempt has a stream of its own, so the result is a function of
 * the seed and the row. A sequence the caller pinned with a parameter is never drawn again.
 */
export function enforceValid(
  { validate, sequences: specs }: Composed,
  registry: Columns,
  count: number,
  prng: () => number,
  locale: string,
  now: number,
  options: SequenceBuildOptions,
): void {
  if (validate === undefined) return;
  const holds = (i: number): boolean =>
    evaluateComputePredicate(validate, (name) => {
      const seq = registry[name];
      return seq ? sequenceValueAt(seq, i) : undefined;
    });
  let rejected = Array.from({ length: count }, (_, i) => i).filter((i) => !holds(i));
  if (rejected.length === 0) return;

  const body: Body = { specs, registry, count, prng, locale, now, options };
  const pinned = (spec: SequenceSpec): boolean => options.overrides?.[spec.name] !== undefined;
  const read = readBy(fieldNamesIn(validate), specs);
  // What decides the answer: everything the guard reads but a value worked out from the rest,
  // and a parameter the caller pinned.
  const deciding = specs.filter((s) => read.has(s) && !s.compute && !pinned(s));
  if (deciding.length === 0) throw nothingToRedraw(specs.filter(pinned), options);
  const followers = readersOf(new Set(deciding), specs);
  const free = deciding.filter((s) => !followers.has(s) && !keepsShare(s, locale, options));
  const moved = readersOf(new Set(free), specs);

  for (let attempt = 1; attempt <= VALID_FUSE; attempt++) {
    if (attempt <= KEEP_SHARES_FOR && free.length > 0) {
      drawAgain(body, free, rejected, attempt);
      follow(
        body,
        specs.filter((s) => read.has(s) && moved.has(s) && !pinned(s)),
        rejected,
      );
    } else {
      drawAgain(body, deciding, rejected, attempt);
      follow(
        body,
        specs.filter((s) => read.has(s) && s.compute && !pinned(s)),
        rejected,
      );
    }
    rejected = rejected.filter((i) => !holds(i));
    if (rejected.length > 0) continue;
    // And whatever else in the body reads a value that has changed.
    follow(
      body,
      specs.filter((s) => followers.has(s) && !read.has(s) && !pinned(s)),
    );
    return;
  }
  throw new Error(
    `pack generator <valid> constraint could not be satisfied for row ${String(rejected[0])} ` +
      `after ${String(VALID_FUSE)} attempts — the base cannot produce a valid value`,
  );
}

/**
 * A guard whose every input is pinned has had its answer from the start, and a hundred attempts
 * would be a hundred no-ops ending in an error that named neither the parameter nor the value.
 */
function nothingToRedraw(
  pinned: readonly SequenceSpec[],
  { overrides }: SequenceBuildOptions,
): Error {
  const named = pinned.map((s) => `${s.name}="${overrides?.[s.name] ?? ''}"`).join(', ');
  return new Error(
    `pack generator <valid> rejects the value built from ${named || 'the pinned parameters'}` +
      ', and every sequence the guard reads is pinned, so there is nothing left to redraw. ' +
      'Pass a value the pack accepts, or drop the parameter and let the pack draw its own.',
  );
}

/** Does this sequence keep a share: one it declares, or one of the weighted list it draws from? */
function keepsShare(spec: SequenceSpec, locale: string, { packs }: SequenceBuildOptions): boolean {
  if (specDeclaresShare(spec)) return true;
  return [...gensOf(spec)].some((gen) => {
    if (gen.type !== 'template') return false;
    const address = resolvePackAddress(
      gen.attrs['value'] ?? '',
      gen.attrs['local'] ?? locale,
      packs,
    );
    return (
      packs?.get(address)?.percents !== undefined || packNeedsWholeColumn(packs, address, locale)
    );
  });
}

/** Draw `specs` again for `rows`, as a column that holds nothing but those rows. */
function drawAgain(
  body: Body,
  specs: readonly SequenceSpec[],
  rows: readonly number[],
  attempt: number,
): void {
  const { registry, prng, locale, now, options, count } = body;
  const built = buildSequences(specs, rows.length, prng, locale, now, {
    ...options,
    runTotal: options.runTotal ?? count,
    seed: `${options.seed ?? ''}|valid|${String(attempt)}`,
    outer: keptAt(registry, specs, rows),
    siblings: body.specs,
  });
  copyRows(
    built,
    specs,
    registry,
    rows.map((row, from) => ({ from, row })),
  );
}

/**
 * Bring the sequences that read a redrawn value up to date, on `rows` or on every row.
 *
 * A computed one is worked out again from its row. Any other is built as it was the first time,
 * off the same seed, so a `<mix>` that prints the redrawn number keeps every row on the branch
 * its share gave it.
 */
function follow(body: Body, specs: readonly SequenceSpec[], rows?: readonly number[]): void {
  const { registry, prng, locale, now, options, count } = body;
  const all = Array.from({ length: count }, (_, i) => i);
  for (const spec of specs) {
    if (spec.compute) {
      const values = registry[spec.name]?.values as (string | undefined)[];
      for (const i of rows ?? all) {
        values[i] = computeRow(spec.name, spec.compute.node, i, (name) => {
          const seq = registry[name];
          return seq ? sequenceValueAt(seq, i) : undefined;
        });
      }
      continue;
    }
    const built = buildSequences([spec], count, prng, locale, now, {
      ...options,
      outer: keptAt(registry, [spec], all),
      siblings: body.specs,
    });
    copyRows(
      built,
      [spec],
      registry,
      (rows ?? all).map((row) => ({ from: row, row })),
    );
  }
}

/** Every column but those of `specs`, cut down to `rows`: what the rebuilt ones may read. */
function keptAt(
  registry: Columns,
  specs: readonly SequenceSpec[],
  rows: readonly number[],
): Columns {
  const kept: Columns = {};
  for (const [name, seq] of Object.entries(registry)) {
    if (specs.some((spec) => ownsColumn(spec, name))) continue;
    const { instants, items } = seq;
    kept[name] = {
      name,
      values: rows.map((row) => sequenceValueAt(seq, row)),
      ...(instants && { instants: rows.map((row) => instants[row]) }),
      ...(items && { items: (at) => items(rows[at] ?? at) }),
    };
  }
  return kept;
}

const ownsColumn = (spec: SequenceSpec, column: string): boolean =>
  column === drawnName(spec.name) ||
  namesOfSpec(spec).some((name) => column === name || column.startsWith(`${name}.`));

/** Put the rebuilt rows into the body's own columns. */
function copyRows(
  built: Readonly<Columns>,
  specs: readonly SequenceSpec[],
  registry: Columns,
  moves: readonly { readonly from: number; readonly row: number }[],
): void {
  for (const [name, seq] of Object.entries(built)) {
    const target = registry[name];
    if (target === undefined || !specs.some((spec) => ownsColumn(spec, name))) continue;
    for (const { from, row } of moves) {
      (target.values as (string | undefined)[])[row] = sequenceValueAt(seq, from);
      if (target.instants) {
        (target.instants as (number | undefined)[])[row] = seq.instants?.[from];
      }
    }
    // Another `if=` branch may join its list with another separator.
    const { items: was } = target;
    const { items: is } = seq;
    if (!was || !is) continue;
    const moved = new Map(moves.map(({ from, row }) => [row, from]));
    registry[name] = {
      ...target,
      items: (row) => {
        const from = moved.get(row);
        return from === undefined ? was(row) : is(from);
      },
    };
  }
}
