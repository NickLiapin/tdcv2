/**
 * Sequence materialization.
 *
 * `buildSequences` consumes the ordered list of sequence specs declared
 * in the DSL `<env>` and produces a registry mapping each sequence name
 * to its materialized per-cell values. Parent-constrained sequences are
 * computed only over the subset of rows where the parent produced the
 * declared value; remaining rows get `undefined`. Percentages inside
 * child `<gen>` are evaluated over the constrained subset, not the
 * total `count` — this is the core of the "ierarchical probabilistic
 * dependencies" moat (docs/vision/02-sequences.md).
 *
 * The registry is also seeded with the built-in `_count` sequence
 * (1-based iteration index, one entry per row) for interpolation.
 *
 * Ordering: specs are processed in declaration order. A child sequence
 * whose `parent` references a later-declared sequence throws at the
 * dependency-lookup step — cycles and forward references are not
 * supported in this phase.
 */

import type { GeneratorBody } from '../data-pack/generator.js';
import { resolvePackAddress } from '../data-pack/index.js';
import type { PackRegistry } from '../data-pack/index.js';
import { interpolate, soleReference } from '../processor/interpolate.js';
import { equalWeights, percentWeights } from '../distribution/deck.js';
import { type DataSourceOptions } from '../data-source/index.js';
import type { HttpSession } from '../generators/http-column.js';
import { dateAxis, dateGenerator } from '../generators/date.js';
import { keepDate, partsOf } from '../date/kept.js';

import { applyAnomaly, parseAnomaly } from '../generators/anomaly.js';
import { applyMissing, missingEligibility, parseMissing } from '../generators/missing.js';
import { numberGenerator } from '../generators/number.js';
import { patternGenDraws, patternGenValue } from '../generators/pattern.js';
import { regexGenerator } from '../generators/regex.js';
import { symbolGenerator } from '../generators/symbol.js';
import {
  formatTimeseries,
  parseTimeseries,
  noiseAt,
  noiseWalk,
  standardNormal,
  timeseriesValueAt,
} from '../generators/timeseries.js';
import { resolveTemplate } from '../templates/resolver.js';
import { buildDynamicTemplate, isDynamicTemplateGen } from './dynamic-template.js';
import { openUnit, seekableGen, seekableUniforms } from '../prng/seekable.js';
import {
  absoluteRow,
  exactTextLayout,
  keysModifierDraws,
  keyedDraws,
  layoutDraws,
  listedValues,
  perRowBuildable,
  withRows,
} from './per-row.js';
import {
  advancedRegexColumn,
  counterValues,
  numberLengthValues,
  packBodyValues,
} from './deck-columns.js';
import { numberLengthChoicesOf } from './stream-weighted.js';
export { patternGenForGen } from './pattern-source.js';
export { pickSequential, sequentialIndex, sequentialList, walkedValueAt } from './sequential.js';
import { patternGenForGen } from './pattern-source.js';
import { pickSequential, sequentialIndex, sequentialList } from './sequential.js';

import { genFormatter } from '../format/transforms.js';
import type { AttrMap } from '../processor/attrs.js';

import type { CellInstant, GenSpec, Sequence, SequenceRegistry, SequenceSpec } from './types.js';
import { sequenceInstantAt, sequenceValueAt } from './types.js';
import {
  composesOwnValue,
  drawComposed,
  fieldGens,
  uniqDrawPart,
  uniqFields,
  uniqNeedsColumn,
} from './composed.js';
import { materializeMixSequence } from './mix-values.js';
import { materializeCompute } from './compute-sequence.js';
import { materializeSwitch } from './switch-build.js';
import { materializeConditional } from './conditional-build.js';
import { assembleAt, computeParentMask, rowsIn } from './assemble.js';
import { drawnName, drawnSequence, groupsToSettle } from './drawn-values.js';
import type { LinkedFileRowPlan, SequenceBuildContext } from './context.js';
import type { ParentCapable } from './stream-domain.js';
import { buildUniqueValues } from './uniq-simple.js';
import { buildFileValues } from './file-values.js';
import { parseRepeat } from './repeat.js';
import {
  buildKeyedRepeatBody,
  buildKeyedRepeatDraws,
  buildKeyedRepeatLayout,
  buildWalkedRepeat,
} from './repeat-keyed.js';
import { ownStream } from './build-elements.js';
import { DateKeeper, measuredColumns, NO_DATE, withInstants } from './instants.js';
import { registerLivedPool } from './group-pool.js';
import { soleItem, withGenItems } from './list-items.js';
import { enforceRecordUniq } from './enforce-uniq.js';
import { type Drawing, recordField } from './group-members.js';
import { blocksOfRecord } from './uniq-blocks.js';
import { tellsParts } from './dealt-parts.js';
import { type Keep, repeatsOnRow, settleRow } from './distinct-repair.js';
import { jointDecksOf, type JointDecks } from './distinct-shares.js';
import { enforceEnvDistinct, enforceEnvUniq } from './env-groups.js';
import { checkEnvUniqCapacity } from './uniq-capacity.js';
import { poolRefName, type PoolTables } from './pool.js';
import { poolGroupPicks } from './pool-member.js';
import { registerPoolRef } from './pool-ref.js';
import { instantReader } from './date-offset.js';
import { isRowLocalDerived, rowLocalDerivedValues } from './branch-derived.js';
import { registerDerivedColumn } from './derived.js';
import { distributionColumn } from './dist-params.js';
import type { DrawnAgain } from './pack-redraw.js';
import { enforceValid } from './pack-valid.js';
import { refusePackThatRejects } from './stream-refusals.js';

/**
 * How a uniq group was settled, as it travels: by row, as a string so that it survives a
 * structured clone. Only the rows that repeated and those that traded with them are in it, which is
 * a few thousand out of a hundred million.
 */
export interface UniqArrangement {
  /** The attempt whose draws the free cells of a row hold (`uniq-redraw.ts`). */
  readonly drawn: Readonly<Record<string, number>>;
  /** The members' values for a row that traded; they stand over what it drew. */
  readonly moved: Readonly<Record<string, readonly string[]>>;
}

/** Every env-level `<uniq>` group's arrangement, keyed by its members joined by ' × '. */
export type UniqPlan = Readonly<Record<string, UniqArrangement>>;

export interface SequenceBuildOptions {
  /**
   * The rows of the whole run, for a time axis read inside a subset. Set by the
   * streaming registry for its own run; see `SequenceBuildContext.total`.
   */
  readonly total?: number | undefined;
  /**
   * The run's rows, when this build is a pack body read at a column's population
   * indexes. A body under a subset is built over every index the column reaches,
   * which is neither the run nor the subset; `_total` answers for the run
   * instead, as the streaming engine's body — built over the run — answers.
   */
  readonly runTotal?: number | undefined;
  /**
   * This build is ONE ROW of a bigger one — a pack generator's body, built for
   * a single row of the column that names it. Carried through so the body's own
   * sequences know it too: a one-row build has no column to plan over, and
   * without this they would each start planning one.
   */
  readonly perRow?: boolean | undefined;
  /**
   * Arrangements worked out elsewhere, so this build does not work them out
   * again.
   *
   * Deciding which rows move where is the expensive half of a uniq run — a
   * full pass over every row, twice — and it depends only on the config and the
   * seed. So it is worth doing once and telling everyone else. That is what
   * lets several threads each render a different range of rows of the same uniq
   * config: without it each thread would repeat the whole analysis, which is
   * slower than not splitting at all.
   */
  readonly uniqPlan?: UniqPlan | undefined;
  /** Called with each group's arrangement as it is worked out, so it can be passed on. */
  readonly onUniqPlan?: ((group: string, arrangement: UniqArrangement) => void) | undefined;
  /**
   * Build the members of an env-level `<uniq>` group but do NOT make them
   * unique.
   *
   * For the threads that compute the scan. Their whole job is to report what
   * each row drew BEFORE any rearrangement — that is the input the analysis
   * works on — so applying the analysis to get it would be circular.
   */
  readonly skipEnvUniq?: true;
  /** Throw the uniq-repair refusal instead of the in-memory fallback — see `RenderOptions`. */
  readonly refuseUniqFallback?: true;
  /** Colliding rows already found elsewhere, per uniq group. See `DuplicateScanOptions.knownExcess`. */
  readonly uniqExcess?: Readonly<Record<string, readonly number[]>> | undefined;
  /** Fingerprint piles for the hunt — Engine 5. See `DuplicateScanOptions.fingerprintBuckets`. */
  readonly uniqFingerprintBuckets?: number | undefined;
  /** Sorted fingerprint files computed elsewhere, per uniq group — the parallel coordinator's. */
  readonly uniqFingerprintFiles?: Readonly<Record<string, readonly string[]>> | undefined;
  /**
   * Called as the uniq machinery advances. The phases and shape are
   * `RenderProgress` — declared render-side because that is where the render
   * phase reports from; the uniq phases join through here.
   */
  readonly onProgress?:
    | ((progress: {
        phase: 'uniq-scan' | 'uniq-sort' | 'uniq-repair' | 'render';
        done: number;
        total: number;
      }) => void)
    | undefined;

  /**
   * Called with a sentence the person running the config should see, and nothing
   * else: no data, no diagnostic. The CLI prints it on stderr as a `note:`. Today
   * it says when engine 3 hands a uniq group too tight for its repair to the
   * in-memory engine — a run `check` had called "on disk" whose memory then grows
   * with the row count.
   */
  readonly onNote?: ((message: string) => void) | undefined;

  /**
   * Rows are computed strictly in order, so `prev()` has a previous row to read.
   *
   * Set from `<env mode="sequential">`. Not to be confused with
   * `order="sequential"` on a list-backed generator, which is about the order
   * values are DRAWN in and has nothing to do with this.
   */
  readonly sequential?: true;
  readonly regexMaxLength?: number | undefined;
  /**
   * A column's value at an absolute row, for a `<switch>` written inside a
   * `<case>`. The streaming engines fill it with a read of their own lazy
   * registry; the in-memory engine passes the same shape on its context.
   */
  readonly valueAt?: ((name: string, row: number) => string | undefined) | undefined;
  /**
   * A column dealt from a list, by name, as the streaming engines keep it: which rows hold which
   * value, answered by the deck. See `ParentCapable`.
   */
  readonly dealt?: ((name: string) => ParentCapable | undefined) | undefined;
  /** A list column's elements at an absolute row. See `SequenceBuildContext.itemsOf`. */
  readonly itemsOf?: ((name: string, row: number) => readonly string[] | undefined) | undefined;
  /** A sibling column's instants, read lazily — what an offset inside a `<case>` measures from. */
  readonly instantsOf?: ((name: string) => ((row: number) => CellInstant) | undefined) | undefined;
  /**
   * Columns of this build that somebody outside it measures a date from: a pool's fields, the
   * column a pack prints. They keep their instants, as the ones measured from inside do.
   */
  readonly measured?: ReadonlySet<string> | undefined;
  /** The document's `${{…}}` marker, for a `<data>` written inside a `<case>`. */
  readonly inject?: string | undefined;
  /** Is this name a column? See `SequenceBuildContext.hasColumn`. */
  readonly hasColumn?: ((name: string) => boolean) | undefined;
  /**
   * Pools already computed for this run, by name — see `pool-build.ts`. A
   * `<gen type="pool">` reads a member out of one of these instead of drawing a
   * value of its own.
   */
  readonly pools?: PoolTables | undefined;
  /**
   * The run's seed, needed only to pick a member per row. A reference draws
   * from its own derived stream, so the pick must be reproducible from the seed
   * rather than from wherever the main generator happens to have got to.
   */
  readonly seed?: string | undefined;
  /**
   * Columns of the ROW a per-row pool is built inside — one value each, the row's own. A member
   * reads a name that is not one of its fields from here: the visit after the patient's own
   * admission. The validator has made sure none of them is also a field (TDC320).
   */
  readonly outer?: Readonly<Record<string, Sequence>> | undefined;
  /**
   * Every sequence declared beside these, when this build is only a part of them: what a pack's
   * `<valid>` draws again. A column keeps more than its text when another one reads more — the
   * instant behind a date, the value before a mask — and that reader may not be in this part.
   */
  readonly siblings?: readonly SequenceSpec[] | undefined;
  readonly dataSources?: DataSourceOptions | undefined;
  readonly packs?: PackRegistry | undefined;
  /** The decks a `<distinct>` deals together; the streaming builder works them out for itself. */
  readonly jointDecks?: JointDecks | undefined;
  /** Set when a pack's body is built to draw a cell of it again; see `pack-redraw.ts`. */
  readonly again?: DrawnAgain | undefined;
  /**
   * Set with it, and for the columns it leaves alone too: a weighted choice in a pattern, which the
   * streaming engines refuse, is walked from the first row on.
   */
  readonly walksChoices?: true | undefined;
  /** The most members this build can ever have, for a pool built again on every row. */
  readonly mostRows?: number | undefined;
  /**
   * Config-level `<distinct>` groups: each inner array holds the names of
   * scalar sequences that must produce different values from each other
   * within one row. Enforced after all sequences materialise.
   */
  readonly envDistinctGroups?: readonly (readonly string[])[] | undefined;
  /**
   * Config-level `<uniq>` groups: each inner array holds the names of scalar
   * sequences whose combined TUPLE must be unique across all rows. Enforced
   * after all sequences materialise.
   */
  readonly envUniqGroups?: readonly (readonly string[])[] | undefined;
  /**
   * Parameter overrides for a pack generator body: a local `<sequence>` whose
   * name matches a key is materialized as that constant value for every row,
   * instead of running its own spec. This is how a calling
   * `<gen type="template" value="…" p="v">` passes `p="v"` into the generator —
   * the pack author declares `<sequence name="p">…default…</sequence>` and the
   * caller value wins. Only set by `runGenerator`; top-level configs never pass
   * it, so their sequences are unaffected.
   */
  readonly overrides?: Readonly<Record<string, string>> | undefined;
  /**
   * The run's http columns. Present means a `type="http"` generator may call its
   * service — and the build waits for the answer right where the column is
   * built. See {@link SequenceBuildContext.http}.
   */
  readonly http?: HttpSession | undefined;
}

/**
 * Execute a data-pack generator body and return `count` values.
 *
 * - `single` → run the one primitive `<gen>` spec.
 * - `composed` → materialise the local sequences over `count` (so exact
 *   percentages, shuffle and determinism apply), then interpolate the
 *   `<data>` output template per row.
 *
 * Deterministic on the shared prng. Used from both the inline (render)
 * path and the sequence path.
 */
/**
 * Control attributes on a `<gen type="template">` that steer the call itself
 * rather than parameterize the pack generator. Everything else is a parameter
 * that may override a same-named local sequence (spec §4.1).
 */
/**
 * What the ENGINE reads off a `<gen type="template">` before the pack runs.
 *
 * This set is the authority on which names a pack may claim: anything NOT here
 * is handed to the pack as a parameter override by `paramOverrides` below, so a
 * pack is free to declare a `<sequence name="base">` and have the caller pin it.
 * The validator imports it for exactly that reason — it used to keep its own
 * idea of which names belong to which generator type, and refused `base=` on
 * `usa.finance.aba_routing`, `common.payment.card.pan` and 37 other packs that
 * declare it, with `TDC015: <gen> does not read "base"`. The engine had been
 * reading it all along.
 */
export const RESERVED_TEMPLATE_ATTRS = new Set([
  'type',
  'value',
  'local',
  'name',
  'if',
  'comment',
  'anomaly',
  'anomaly_factor',
  'anomaly_flag',
  'missing',
  'missing_as',
  'missing_when',
  'mask',
  'case',
  'order',
  'cycle',
  // Several values in one row, and what is done with the list.
  'repeat',
  'separator',
  'distinct',
  'lengths',
  'accumulate',
  // Refused on every <gen>, with a note saying what was meant instead.
  'parent',
  'count',
  'flag',
  'phase',
]);

/** Extract caller parameters (non-reserved attrs) as sequence overrides. */
export function paramOverrides(attrs: AttrMap): Record<string, string> {
  const out: Record<string, string> = {};
  for (const [key, value] of Object.entries(attrs)) {
    if (!RESERVED_TEMPLATE_ATTRS.has(key)) out[key] = value;
  }
  return out;
}

export function runGenerator(
  body: GeneratorBody,
  count: number,
  prng: () => number,
  locale: string,
  now: number,
  options: SequenceBuildOptions = {},
  instantsOut?: CellInstant[],
): string[] {
  if (body.kind === 'single') {
    const alone: SequenceBuildContext = {
      regexMaxLength: options.regexMaxLength,
      dataSources: options.dataSources ?? {},
      packs: options.packs,
      fileRowLinks: new Map<string, LinkedFileRowPlan>(),
      perRow: options.perRow,
    };
    return buildGenValues(body.gen, count, prng, locale, now, alone, undefined, instantsOut);
  }

  // A body that prints one column and nothing else prints that column's date.
  const dated = instantsOut && soleReference(body.output, body.inject);
  // The pack's own marker, for the texts of its cases as for its output: never the config's.
  const own = {
    ...options,
    inject: body.inject,
    measured: dated === undefined ? undefined : new Set([dated]),
  };
  const registry = buildSequences(body.sequences, count, prng, locale, now, own);
  enforceValid(body, registry, count, prng, locale, now, own);
  const out: string[] = new Array<string>(count);
  for (let i = 0; i < count; i++) {
    out[i] = interpolate(body.output, body.inject, i, registry);
  }
  const printed = dated === undefined ? undefined : registry[dated];
  for (let i = 0; instantsOut && printed && i < count; i++) {
    instantsOut[i] = sequenceInstantAt(printed, i);
  }
  return out;
}

export function buildSequences(
  specs: readonly SequenceSpec[],
  count: number,
  prng: () => number,
  locale: string,
  now: number,
  options: SequenceBuildOptions = {},
): SequenceRegistry {
  const total = options.runTotal ?? count;
  const uniqMembers = new Set((options.envUniqGroups ?? []).flat());
  const grouped = new Set([...(options.envDistinctGroups ?? []).flat(), ...uniqMembers]);
  const ctx: SequenceBuildContext = {
    jointDecks: jointDecksOf(
      specs,
      options.envDistinctGroups ?? [],
      (name) => uniqMembers.has(name) || options.overrides?.[name] !== undefined,
      // One row built on its own is dealt by a draw, not from the column's deck.
      options.perRow === true && count === 1 ? undefined : options.seed,
      locale,
      {
        packs: options.packs,
        dataSources: options.dataSources ?? {},
        inject: options.inject,
        mostRows: options.mostRows,
      },
    ),
    total,
    regexMaxLength: options.regexMaxLength,
    dataSources: options.dataSources ?? {},
    packs: options.packs,
    fileRowLinks: new Map<string, LinkedFileRowPlan>(),
    http: options.http,
    seed: options.seed,
    perRow: options.perRow,
    // Read lazily, so a nested <switch> sees the subject column whatever order
    // the registry filled up in — the validator has already made sure the
    // subject is declared before the switch that reads it.
    valueAt: (name, row) => {
      const seq = registry[name];
      return seq ? sequenceValueAt(seq, row) : undefined;
    },
    itemsOf: (name, row) => registry[name]?.items?.(row),
    hasColumn: (name) => registry[name] !== undefined,
    instantsOf: (name) => {
      const seq = registry[name];
      return seq ? instantReader(seq) : undefined;
    },
    inject: options.inject,
    instantColumns: new Set([
      ...measuredColumns(options.siblings ?? specs),
      ...(options.measured ?? []),
    ]),
    dealtColumns: new Set(
      specs.flatMap((spec) =>
        grouped.has(spec.name) && tellsParts(spec, { packs: options.packs, locale })
          ? [spec.name]
          : [],
      ),
    ),
  };

  // Before a single row exists: can the uniq groups cover `count` at all? The
  // post-build check asks the same question over the finished columns, which
  // means reaching it costs the allocation this refusal is meant to save.
  checkEnvUniqCapacity(options.envUniqGroups ?? [], specs, count);

  // Built-in positional sequences. All deterministic by iteration index,
  // so they consume zero prng state and always produce the same values
  // for a given `count`.
  //
  // `_first` and `_last` store literal "true" / "false" strings. The
  // expression evaluator treats the string "false" (and the empty
  // string) as falsy, so `<data if="!_last">` still reads naturally
  // while `${{_last}}` interpolates as the human-readable word "false"
  // — useful when the user wants a literal boolean in the output,
  // e.g. `"isLast": ${{_last}}` in JSON.
  //
  // `_total` is the numeric total card count (as a string), repeated
  // on every row. It exists for callers who prefer explicit numeric
  // comparisons like `<data if="_count == _total">`, as an alternative
  // to the boolean `_last`.
  const registry: Record<string, Sequence> = {
    _count: {
      name: '_count',
      values: Array.from({ length: count }, (_, i) => String(i + 1)),
    },
    _first: {
      name: '_first',
      values: Array.from({ length: count }, (_, i) => (i === 0 ? 'true' : 'false')),
    },
    _last: {
      name: '_last',
      values: Array.from({ length: count }, (_, i) => (i === total - 1 ? 'true' : 'false')),
    },
    _total: {
      name: '_total',
      values: new Array<string>(count).fill(String(total)),
    },
  };
  if (options.outer) Object.assign(registry, options.outer);

  // A config-level `<distinct>` or `<uniq>` over references to a pool is
  // settled at PICK time, not on finished columns: a record has no value to
  // compare, so the group works on WHICH MEMBER the row took. Built before the
  // loop because a reference needs the picks of the ones declared before it,
  // and a pick is not a column anybody could read back.
  const groupPicks = poolGroupPicks(
    { distinct: options.envDistinctGroups, uniq: options.envUniqGroups },
    specs,
    registry,
    options.pools,
    options.seed ?? '',
    count,
  );

  // Env-level groups are settled the moment their last member exists, not after
  // the whole table: a column declared below a group reads its members, and it
  // has to read the values the group leaves behind. Settled after the loop, a
  // `<uniq>` rearranged B under a pool lookup that had already picked by the old
  // B — 4898 of 5000 rows printed a day other than the one looked up — and a
  // formula of a `<distinct>` member kept the colliding value the group then
  // repaired. The streaming engines never had this: their columns read the
  // registry lazily, so they always saw the settled member. Members sit
  // together inside their group's tag and a column reads only what is declared
  // above it, so "after the last member" is early enough for every reader.
  const settle = groupSettler(options, specs, registry, count, prng, locale, now, ctx);

  for (const [index, spec] of specs.entries()) {
    settle(index);
    // A column that takes part in a uniq is dealt over the whole run — see
    // `wholeRun` on the context for why uniq keeps that guarantee.
    const specCtx: SequenceBuildContext =
      uniqMembers.has(spec.name) || uniqFields(spec).length > 0 ? { ...ctx, wholeRun: true } : ctx;
    // A cell can be asked for twice, so what draws it has to have a name: a build without a seed
    // takes one here.
    const drawing = (): Drawing => ({
      seed: ctx.seed ?? String(prng()),
      locale,
      now,
      ctx: specCtx,
    });
    // Parameter override (pack generators): a caller attribute whose name
    // matches this local sequence replaces it with a constant column. Consumes
    // no PRNG, so the rest of the body's deterministic stream is unchanged.
    const override = options.overrides?.[spec.name];
    if (override !== undefined) {
      registry[spec.name] = { name: spec.name, values: new Array<string>(count).fill(override) };
      continue;
    }
    // A reference to a <pool>: this row gets one member, and every field of
    // that member is published under `Ref.field`. Resolved HERE, in declaration
    // order, rather than in a pass afterwards — a later `<switch on="Doc.city">`
    // has to find the field already registered, exactly as it would find a
    // field of a compound declared above it.
    const refPool = poolRefName(spec);
    if (refPool !== undefined) {
      registerPoolRef(
        spec,
        refPool,
        registry,
        count,
        options.pools,
        options.seed ?? '',
        groupPicks.get(spec.name),
      );
      continue;
    }
    if (spec.rowPool) {
      registerLivedPool(spec.rowPool, registry, count, specs, locale, now, options);
      continue;
    }
    // A column derived from other columns — running, stat, formula, a date
    // offset. One rule, one place: see `derived.ts` for why they belong
    // together and what each one costs.
    if (
      registerDerivedColumn(
        spec,
        registry,
        count,
        options.seed ?? '',
        locale,
        specCtx.instantColumns,
        options.sequential,
      )
    ) {
      continue;
    }
    if (spec.items) {
      // Composed sequence: the body in declaration order — unnamed gens and
      // literals build the value, named ones stay fields. The order is owned by
      // `drawComposed`; the draw itself is still this engine's.
      const mask = computeParentMask(spec, registry, count);
      const rows = rowsIn(mask);
      const applicableCount = rows.length;
      const uniqPart = uniqDrawPart(spec.items, uniqNeedsColumn(spec));
      // The stream names must be the ones `buildComposedStream` gives the same
      // body: a named field is `Name.field`, an unnamed part is `Name#pN`
      // counted among the unnamed ones only. Numbering them any other way keys
      // the same cell differently in the two engines.
      let unnamed = 0;
      const dates = new DateKeeper(ctx.instantColumns, spec.name);
      const sole = soleItem(spec.items);
      const { composed, fields: produced } = drawComposed(
        spec.items,
        applicableCount,
        (item, n) => {
          const streamId =
            item.kind === 'field'
              ? `${spec.name}.${item.name}`
              : `${spec.name}#p${String(unnamed++)}`;
          return item === uniqPart
            ? buildUniqueValues(
                spec.name,
                item.gen,
                n,
                ownStream(specCtx, spec.name, prng),
                locale,
                withRows(specCtx, streamId, rows),
              )
            : buildGenValues(
                item.gen,
                n,
                prng,
                locale,
                now,
                withRows(specCtx, streamId, rows),
                undefined,
                item.kind === 'field'
                  ? dates.ofField(item.name)
                  : item.gen === sole
                    ? dates.ofValue()
                    : undefined,
              );
        },
      );

      if (spec.distinctGroups && applicableCount > 0) {
        enforceDistinct(spec, produced, rows, drawing(), dates.fields);
      }

      if (uniqFields(spec).length > 0 && applicableCount > 0) {
        const ties = blocksOfRecord(spec, rows, registry, produced);
        enforceRecordUniq(spec, produced, rows, drawing(), dates.fields, ties);
      }

      if (composesOwnValue(spec.items)) {
        const own = assembleAt(spec.name, rows, composed, count);
        registry[spec.name] = withInstants(withGenItems(sole, own), rows, dates.value);
      }
      const gens = fieldGens(spec);
      for (const [fieldName, values] of produced) {
        const key = `${spec.name}.${fieldName}`;
        const column = withGenItems(gens.get(fieldName), assembleAt(key, rows, values, count));
        registry[key] = withInstants(column, rows, dates.fields.get(fieldName));
      }
      continue;
    }
    if (spec.gens) {
      // Compound sequence: each field registers under the dotted key
      // `${name}.${fieldName}`. All fields share the same parent mask
      // — compute it once, then materialize each field against that
      // mask using the shared PRNG stream (in declaration order).
      const mask = computeParentMask(spec, registry, count);
      const rows = rowsIn(mask);
      const applicableCount = rows.length;
      const produced = new Map<string, string[]>();
      const dates = new DateKeeper(ctx.instantColumns, spec.name);
      for (const field of spec.gens) {
        produced.set(
          field.name,
          applicableCount === 0
            ? []
            : buildGenValues(
                field.gen,
                applicableCount,
                prng,
                locale,
                now,
                withRows(specCtx, `${spec.name}.${field.name}`, rows),
                undefined,
                dates.ofField(field.name),
              ),
        );
      }
      // `<distinct>` groups: repair collisions per row (see enforceDistinct).
      // Runs after all initial draws so the base PRNG stream is unchanged.
      if (spec.distinctGroups && applicableCount > 0) {
        enforceDistinct(spec, produced, rows, drawing(), dates.fields);
      }
      // `uniq="true"`: rearrange the field columns so every row's tuple is
      // unique across the dataset. Errors before output if infeasible.
      if (spec.uniq && applicableCount > 0) {
        const ties = blocksOfRecord(spec, rows, registry, produced);
        enforceRecordUniq(spec, produced, rows, drawing(), dates.fields, ties);
      }
      for (const field of spec.gens) {
        const key = `${spec.name}.${field.name}`;
        const values = produced.get(field.name) ?? [];
        const column = withGenItems(field.gen, assembleAt(key, rows, values, count));
        registry[key] = withInstants(column, rows, dates.fields.get(field.name));
      }
      continue;
    }
    if (spec.conditional) {
      const { sequence, columns } = materializeConditional(
        spec,
        spec.conditional,
        registry,
        count,
        prng,
        locale,
        now,
        specCtx,
      );
      registry[spec.name] = sequence;
      for (const c of columns) registry[c.name] = c.sequence;
      continue;
    }
    if (spec.compute) {
      registry[spec.name] = materializeCompute(spec, spec.compute, registry, count);
      continue;
    }
    if (spec.switchSpec) {
      registry[spec.name] = materializeSwitch(
        spec,
        spec.switchSpec,
        registry,
        count,
        prng,
        locale,
        now,
        specCtx,
      );
      continue;
    }
    if (spec.gen) {
      const flagName = spec.gen.attrs['anomaly_flag']?.trim();
      if (flagName) {
        // A value gen with `anomaly_flag`: build the value column while recording
        // the per-row anomaly selection, then register a companion "true"/"false"
        // sequence masked identically (undefined on parent-filtered rows).
        const mask = computeParentMask(spec, registry, count);
        const rows = rowsIn(mask);
        const applicableCount = rows.length;
        const flags: string[] = [];
        const dates = new DateKeeper(ctx.instantColumns, spec.name);
        const produced =
          applicableCount === 0
            ? []
            : buildGenValues(
                spec.gen,
                applicableCount,
                prng,
                locale,
                now,
                withRows(specCtx, spec.name, rows),
                flags,
                dates.ofValue(),
              );
        const column = assembleAt(spec.name, rows, produced, count);
        registry[spec.name] = withInstants(withGenItems(spec.gen, column), rows, dates.value);
        registry[flagName] = assembleAt(flagName, rows, flags, count);
      } else {
        registry[spec.name] = withGenItems(
          spec.gen,
          materializeSimple(spec, spec.gen, registry, count, prng, locale, now, specCtx),
        );
      }
      // Keyed by the column's own name, a second build draws what the first one drew.
      const drawn =
        ctx.seed === undefined
          ? undefined
          : drawnSequence(spec, options.siblings ?? specs, (gen) =>
              materializeSimple(spec, gen, registry, count, prng, locale, now, specCtx),
            );
      if (drawn) registry[drawnName(spec.name)] = drawn;
      continue;
    }
    if (spec.mixSpec) {
      const { sequence, flag } = materializeMixSequence(
        spec,
        spec.mixSpec,
        registry,
        count,
        prng,
        locale,
        now,
        specCtx,
      );
      registry[spec.name] = sequence;
      if (flag) registry[flag.name] = flag.sequence;
    }
  }

  settle(specs.length);
  return registry;
}

/**
 * Settle each env-level `<distinct>` and `<uniq>` group once its last member is
 * built. Call it before building `specs[index]`: it settles every group whose
 * members all lie before `index`, and `specs.length` settles whatever is left.
 *
 * Within one call, `<distinct>` before `<uniq>` — the order they had when both
 * ran after the loop, so a column in both still ends unique AND repaired. Both
 * draw what they draw from streams keyed by column and row, so settling earlier
 * moves no other column's values.
 */
function groupSettler(
  options: SequenceBuildOptions,
  specs: readonly SequenceSpec[],
  registry: SequenceRegistry,
  count: number,
  prng: () => number,
  locale: string,
  now: number,
  ctx: SequenceBuildContext,
): (index: number) => void {
  const position = new Map(specs.map((spec, i) => [spec.name, i]));
  const lastOf = (group: readonly string[]): number =>
    Math.max(-1, ...group.map((name) => position.get(name) ?? -1));
  const pending = {
    distinct: [...(options.envDistinctGroups ?? [])],
    uniq: [...(options.envUniqGroups ?? [])],
  };
  const forgetDrawn = groupsToSettle(pending, specs, registry);
  const uniqMembers = new Set(pending.uniq.flat());
  const inUniq = (name: string): boolean => uniqMembers.has(name);
  return (index) => {
    forgetDrawn(index);
    const ready = (group: readonly string[]): boolean => lastOf(group) < index;
    const distinct = pending.distinct.filter(ready);
    const uniq = pending.uniq.filter(ready);
    if (distinct.length + uniq.length === 0) return;
    const drawing = { seed: ctx.seed ?? String(prng()), locale, now, ctx };
    if (distinct.length > 0) {
      pending.distinct = pending.distinct.filter((group) => !ready(group));
      enforceEnvDistinct(distinct, specs, registry, count, drawing, inUniq);
    }
    if (uniq.length > 0) {
      pending.uniq = pending.uniq.filter((group) => !ready(group));
      enforceEnvUniq(uniq, specs, registry, count, drawing);
    }
  };
}

/** The column a stream belongs to: `Name#if0` → `Name`; `Pay.ref` stays as it is. */
function columnOf(streamId: string | undefined): string {
  return (streamId ?? '').split('#')[0] ?? '';
}

function materializeSimple(
  spec: SequenceSpec,
  gen: GenSpec,
  registry: SequenceRegistry,
  count: number,
  prng: () => number,
  locale: string,
  now: number,
  ctx: SequenceBuildContext,
): Sequence {
  const mask = computeParentMask(spec, registry, count);
  const rows = rowsIn(mask);
  const applicableCount = rows.length;
  const dates = new DateKeeper(ctx.instantColumns, spec.name);

  // `uniq="true"` on a simple sequence: a draw WITHOUT REPLACEMENT. A single
  // column has no room to be both proportional and unique, so — unlike the
  // compound path, which only rearranges — uniq changes the draw here.
  // `increment`/`decrement` are unique by construction and keep their build.
  // An http column's `uniq` is a check of the answers, made once the run is
  // built (http-uniq.ts) — there is nothing here to draw without replacement.
  if (uniqNeedsColumn(spec)) {
    const produced =
      applicableCount === 0
        ? []
        : buildUniqueValues(
            spec.name,
            gen,
            applicableCount,
            ownStream(ctx, spec.name, prng),
            locale,
            withRows(ctx, spec.name, rows),
          );
    return assembleAt(spec.name, rows, produced, count);
  }

  // Built in the compacted order `produced` is in, then spread over the real rows,
  // exactly like the values.
  const instants = dates.ofValue();

  const produced =
    applicableCount === 0
      ? []
      : buildGenValues(
          gen,
          applicableCount,
          prng,
          locale,
          now,
          withRows(ctx, spec.name, rows),
          undefined,
          instants,
        );

  return withInstants(assembleAt(spec.name, rows, produced, count), rows, instants);
}

/**
 * Enforce `<distinct>` groups on a compound sequence's materialized fields. Mutates the arrays in
 * `produced` in place.
 *
 * Fields dealt from decks were dealt together already (`distinct-shares.ts`); a row that still
 * repeats a value is settled by `settleRow`. A redraw has a stream of its own, named for the field
 * and the attempt — the names the streaming engine redraws under, so both engines land on the same
 * replacement. Throws a clear error if a field cannot be made distinct within the fuse.
 */
function enforceDistinct(
  spec: SequenceSpec,
  produced: Map<string, string[]>,
  rows: readonly number[],
  drawing: Drawing,
  /** The dates behind the fields measured from; a field drawn again takes the new draw's. */
  instants: ReadonlyMap<string, CellInstant[]>,
): void {
  const genByField = fieldGens(spec);
  for (const group of spec.distinctGroups ?? []) {
    const fields = group.flatMap((name) => {
      const values = produced.get(name);
      const gen = genByField.get(name);
      if (!values || !gen) return [];
      const field = recordField(spec.name, { name, gen }, rows, drawing);
      return [{ field, values, dates: instants.get(name) }];
    });
    if (fields.length < 2) continue;

    for (let k = 0; k < rows.length; k++) {
      if (!repeatsOnRow(fields.map(({ values }) => values[k]))) continue;
      const drawn = settleRow(
        fields.map(({ field, values }) => ({
          value: values[k] ?? '',
          firmness: field.firmness,
          missed: field.missed,
          keeps: field.keepsAt(k),
          redraw: (attempt: number, keep: Keep) => field.redraw(k, `d${String(attempt)}`, keep),
          refuse: (attempts: number) =>
            new Error(
              `<distinct> in sequence "${spec.name}": could not find a value for field ` +
                `"${field.name}" different from the others after ${String(attempts)} attempts — ` +
                'its source likely has too few distinct values.',
            ),
        })),
      );
      drawn.forEach((again, m) => {
        const field = fields[m];
        if (!again || !field) return;
        field.values[k] = again.value;
        if (field.dates) field.dates[k] = again.instant;
      });
    }
  }
}

/**
 * The generator context is invariant per render (it depends only on `options`),
 * but the streaming path calls `resolveGenValueAt` once PER ROW per field —
 * allocating a fresh context + `Map` each time was pure GC pressure. Cache it
 * by the `options` object (stable across a render). `fileRowLinks` is shared
 * across the render, matching Engine 1's single shared context.
 */
const streamCtxCache = new WeakMap<SequenceBuildOptions, SequenceBuildContext>();

export function streamCtx(options: SequenceBuildOptions): SequenceBuildContext {
  const cached = streamCtxCache.get(options);
  if (cached) return cached;
  const ctx: SequenceBuildContext = {
    regexMaxLength: options.regexMaxLength,
    dataSources: options.dataSources ?? {},
    packs: options.packs,
    fileRowLinks: new Map<string, LinkedFileRowPlan>(),
    perRow: true,
    // A sibling column, read lazily. The streaming builder already fills this in
    // its options — it is how a `<switch>` inside a `<case>` finds its subject —
    // and a distribution parameter written as an expression needs exactly the
    // same thing, so it is carried through rather than invented again.
    valueAt: options.valueAt,
    itemsOf: options.itemsOf,
    hasColumn: options.hasColumn,
    instantsOf: options.instantsOf,
    inject: options.inject,
    // An http column is read a row at a time here, from batches the session
    // fetched for the whole run — so the session and the run's length travel too.
    http: options.http,
    httpTotal: options.total,
    // A curve is stretched over the run, and a `<distinct>` redraw reads it at its row too.
    total: options.total,
  };
  streamCtxCache.set(options, ctx);
  return ctx;
}

/**
 * Produce `count` values for a gen, then apply `anomaly` and `missing` (MCAR)
 * if set — one extra PRNG draw per row, so it's deterministic. This is the
 * in-memory (Engine 1) path; independent gens in streaming reach it via
 * `resolveGenValueAt`, while the inline-built streaming types (text, counters,
 * timeseries, pattern) apply the same two modifiers seekably in stream-build.ts
 * (`missingAnomalyMod`).
 */
export function buildGenValues(
  gen: GenSpec,
  count: number,
  prng: () => number,
  locale: string,
  now: number,
  ctx: SequenceBuildContext,
  flagTextOut?: string[],
  instantsOut?: CellInstant[],
): string[] {
  // A formula or a date offset in a branch reads the row's own columns; it has
  // nothing to lay out and nothing of the per-row draw below to share.
  if (isRowLocalDerived(gen)) {
    return rowLocalDerivedValues(gen, count, prng, locale, ctx, instantsOut);
  }
  if (isDynamicTemplateGen(gen)) {
    const beside = { flags: flagTextOut, instants: instantsOut };
    return buildDynamicTemplate(gen, count, locale, ctx, beside, (one, n, over, own) =>
      buildGenValues(one, n, prng, locale, now, over, own.flags, own.instants),
    );
  }
  // Row by row, off the very stream the streaming engine uses, so the two
  // engines produce the same bytes from one seed. `gen-resolve.ts` already
  // calls THIS function that way — one row, `seekableGen(seed, streamId, i)` —
  // so there is no second implementation to keep in step, only the same one
  // called the same way. The recursive call has count = 1, which the guard
  // refuses, and that is what stops this from looping.
  if (perRowBuildable(gen, count, ctx, locale)) {
    const seed = ctx.seed ?? '';
    const streamId = ctx.streamId ?? '';
    const out = new Array<string>(count);
    for (let i = 0; i < count; i++) {
      const flags: string[] | undefined = flagTextOut ? [] : undefined;
      // One row's instant lands at index 0 of its own scratch: the recursive
      // call knows nothing of `i`, and reusing `instantsOut` here would have
      // every row overwrite slot 0 before it was copied out.
      const one: CellInstant[] | undefined = instantsOut ? [] : undefined;
      const row = ctx.rows ? (ctx.rows[i] ?? i) : i;
      // The one-row build carries the row it IS. Without this the inner call
      // sees the whole `rows` array and reads position 0 out of it, so anything
      // asking "which row am I" — a distribution parameter written as an
      // expression — answered "the first" on every row. The streaming path
      // already narrowed this way (`resolveGenValueAt`), and the two engines
      // disagreeing about the same question is what made it visible.
      // `perRow` marks this as a ONE-ROW build, the way the streaming engines
      // mark theirs. It stops the call below from re-entering this loop, and it
      // holds anything that is only correct over a whole column to the same
      // refusal it meets on engines 2 and 3.
      const rowCtx = { ...ctx, rows: [row], perRow: true };
      out[i] =
        buildGenValues(
          gen,
          1,
          seekableGen(seed, streamId, row),
          locale,
          now,
          rowCtx,
          flags,
          one,
        )[0] ?? '';
      if (flagTextOut && flags) flagTextOut[i] = flags[0] ?? 'false';
      if (instantsOut && one) instantsOut[i] = one[0];
    }
    return out;
  }

  const repeat = parseRepeat(gen.attrs);
  if (!repeat) {
    const flags: boolean[] | undefined = flagTextOut ? [] : undefined;
    const out = buildGenValuesOnce(gen, count, prng, locale, now, ctx, flags, true, instantsOut);
    if (flagTextOut && flags) {
      for (let i = 0; i < count; i++) flagTextOut[i] = flags[i] === true ? 'true' : 'false';
    }
    return out;
  }

  // order="sequential" with a fixed repeat: the row's values are decided by its
  // position, so none of the layout below applies — nothing to lay out, nothing to draw.
  const walked = buildWalkedRepeat(gen, repeat, count, ctx, prng, flagTextOut);
  if (walked) return walked;

  // A listed column deals every element of every row from one deck and reads the
  // slots the length deck gave the row; anything drawn takes one sub-stream per
  // element. Which of the two is the streaming engine's own split.
  const { seed, streamId } = layoutDraws(ctx, count, prng);
  const listed = listedValues(gen, ctx, locale);
  if (listed) {
    return buildKeyedRepeatLayout(repeat, listed, count, ctx, seed, streamId, gen, flagTextOut);
  }
  const rest = [locale, now, ctx, seed, streamId, flagTextOut] as const;
  return (
    buildKeyedRepeatBody(gen, repeat, count, prng, ...rest) ??
    buildKeyedRepeatDraws(gen, repeat, count, ...rest)
  );
}

function buildGenValuesOnce(
  gen: GenSpec,
  count: number,
  prng: () => number,
  locale: string,
  now: number,
  ctx: SequenceBuildContext,
  anomalyFlagsOut?: boolean[],
  rowKeyed = false,
  instantsOut?: CellInstant[],
): string[] {
  const values = buildGenValuesRaw(gen, count, prng, locale, now, ctx, instantsOut);
  // A column built whole — an inline type, a pack, a file, a body's share — keys its two
  // modifier draws on the `#anom` and `#miss` streams the streaming engines use. A one-row
  // build got its PRNG from `seekableGen` already and keeps drawing off it in order.
  const keyed = rowKeyed && keysModifierDraws(gen, ctx) ? keyedDraws(ctx) : undefined;
  const drawOn = (purpose: string): ((i: number) => number) =>
    keyed
      ? (i) =>
          seekableUniforms(keyed.seed, `${keyed.streamId}${purpose}`, absoluteRow(ctx, i), 1)[0] ??
          1
      : () => prng();
  const anomaly = parseAnomaly(gen.attrs);
  const spiked = anomaly ? applyAnomaly(values, anomaly, drawOn('#anom'), anomalyFlagsOut) : values;
  const missing = parseMissing(gen.attrs);
  // `applyMissing` blanks IN PLACE and hands back the same array, so the two
  // "did this row get blanked" tests below cannot ask by identity — they would
  // compare an array with itself and never fire. Snapshot first, and only when
  // someone is actually asking.
  const beforeMissing =
    missing && (instantsOut ?? anomalyFlagsOut) ? Array.from(spiked) : undefined;
  /*
   * `missing_when` decides which rows are eligible — the one attribute that
   * separates MCAR from MAR and MNAR.
   *
   * The scope is deliberately the same one `if=` gets, plus a single reserved
   * name. `_value` is the value this generator produced for the row, which is
   * what MNAR means: the chance of a hole depends on what the hole would hide.
   * Everything else resolves through `ctx.valueAt` — the reader a `<switch>`
   * inside a `<case>` already uses, which the streaming engine supplies over its
   * own lazy columns. So this reaches another column exactly as far as the rest
   * of the language does, and no further: a column declared LATER is not there
   * to read, on either engine.
   */
  const test = missingEligibility(
    missing?.when,
    (name) => ctx.hasColumn?.(name) === true,
    (name, row) => ctx.valueAt?.(name, row) ?? '',
    ctx.itemsOf,
  );
  const eligible =
    test && ((i: number, value: string): boolean => test(absoluteRow(ctx, i), value));
  const withMissing = missing ? applyMissing(spiked, missing, drawOn('#miss'), eligible) : spiked;
  // A blanked cell keeps neither of the two things computed beside it. The INSTANT
  // goes because a column measuring from this one would otherwise produce a date on
  // a row whose source says nothing; the anomaly FLAG goes because it is the label a
  // detector is scored against, and `true` beside an empty cell teaches it something
  // untrue. (`mask=`/`case=` below change only the SPELLING, which both outlive.)
  if (beforeMissing) {
    for (let i = 0; i < count; i++) {
      if (withMissing[i] === beforeMissing[i]) continue;
      if (instantsOut?.[i] !== undefined) instantsOut[i] = NO_DATE;
      if (anomalyFlagsOut) anomalyFlagsOut[i] = false;
    }
  }
  // Output formatting: `mask=`/`case=` post-process each value (mask then case).
  const fmt = genFormatter(gen.attrs['mask'], gen.attrs['case']);
  return fmt ? withMissing.map((v) => fmt(v)) : withMissing;
}

function buildGenValuesRaw(
  gen: GenSpec,
  count: number,
  prng: () => number,
  locale: string,
  now: number,
  ctx: SequenceBuildContext,
  instantsOut?: CellInstant[],
): string[] {
  // order="sequential": emit list/file values in order (looping), ignoring the
  // random pick and any `percent`. Row i → element i mod N.
  if ((gen.type === 'text' || gen.type === 'file') && gen.attrs['order'] === 'sequential') {
    const list = sequentialList(gen, ctx.dataSources);
    const cycle = gen.attrs['cycle'] !== 'false';
    return Array.from({ length: count }, (_, i) => pickSequential(list, i, cycle));
  }
  // The same rule over a date range: row i → the i-th step from the start. The
  // axis is arithmetic, not a list, so a long range costs nothing to walk.
  if (gen.type === 'date' && gen.attrs['order'] === 'sequential') {
    const axis = dateAxis(gen.attrs, locale, now);
    const cycle = gen.attrs['cycle'] !== 'false';
    // An OPEN axis has no size and never wraps: row i is simply the i-th step.
    const stepAt = (i: number): number =>
      axis.size === undefined ? i : sequentialIndex(axis.size, i, cycle);
    // A WALKED date keeps its instant too. It is the pairing a real record asks for most —
    // orders march down the calendar, delivery is a few days after its own order — and this
    // branch returns before the drawn-date one, so without this the sink stayed empty and the
    // offset read every row as "this row has no date". A silent empty column, from a config
    // that was right.
    if (instantsOut) {
      const parts = partsOf(gen.attrs['format']);
      for (let i = 0; i < count; i++) instantsOut[i] = keepDate(axis.valueAt(stepAt(i)), parts);
    }
    return Array.from({ length: count }, (_, i) => axis.at(stepAt(i)));
  }
  switch (gen.type) {
    case 'text': {
      // The streaming engine has NO separate uniform path: no `percent=` simply
      // means equal weights, and either way the values are dealt from a deck.
      // Doing the same here is what makes a text column come out the same on
      // every engine — and it is one mechanism, not a random pick plus a quota.
      const values = (gen.attrs['value'] ?? '').split(',').map((s) => s.trim());
      return exactTextLayout(
        values,
        percentWeights(gen.attrs['percent'], values.length),
        count,
        ctx,
        prng,
      );
    }
    case 'file': {
      return buildFileValues(gen, count, prng, ctx);
    }
    case 'template': {
      // A cell drawn again with the shares of the pack's body in place.
      const again = gen.held?.[0]?.body?.(`${ctx.columnSeed ?? ''}|${ctx.columnStreamId ?? ''}`);
      if (again) {
        if (instantsOut) instantsOut[0] = again.instant;
        return [again.value];
      }
      const path = gen.attrs['value'] ?? '';
      // Soft/hard locale resolution: a bare address is relative to the
      // (gen or env) locale; a locale-prefixed address is absolute. Data-pack
      // addresses take precedence over builtin template paths. A pack
      // GENERATOR runs its stored <gen> spec; a pack DATA list is a uniform pick.
      const packEntry = ctx.packs?.get(
        resolvePackAddress(path, gen.attrs['local'] ?? locale, ctx.packs),
      );
      if (packEntry?.generator) {
        // The backstop for a path that reaches a row without having asked when the column was
        // built: planned over one row, a share gives every row to its largest value.
        //
        // The in-memory engine builds one row of such a pack too — a `<distinct>` redraw, an
        // element of a `distinct="true"` list — and there the row is drawn, rejected and drawn
        // again like any other. It is the one that knows the run's seed.
        if (ctx.perRow && ctx.seed === undefined) {
          refusePackThatRejects(gen, { packs: ctx.packs, locale });
        }
        return packBodyValues(gen, packEntry.generator, count, prng, locale, now, ctx, instantsOut);
      }
      if (packEntry?.values) {
        // A WEIGHTED pack is drawn to an exact Hamilton quota — the same path
        // `percent=` and `weight=` use — so `Smith` gets its Census share, not
        // a uniform one. A PLAIN pack now takes the same road with equal
        // shares, exactly as `<gen type="text">` without `percent=` does: laid
        // out over the column (or a branch's own rows) and permuted, not picked
        // row by row. A per-row pick leaves every value's count to chance —
        // ±√N noise per value — and inside a `<uniq>` that chance decided
        // whether the run collects: the same config collected on four seeds of
        // eight, and capped the medical demo at ~6.2M rows when its data holds
        // ~195M combinations. One mechanism for both kinds of pack, one output
        // on every engine, and the seed decides order, never fate.
        //
        // A one-row build is keyed by its own row — see `layoutDraws`.
        const weights = packEntry.weights ?? equalWeights(packEntry.values.length);
        return exactTextLayout(packEntry.values, weights, count, ctx, prng);
      }
      const source = resolveTemplate(path);
      if (!source) {
        throw new Error(`sequence: unknown template path "${path}"`);
      }
      const out: string[] = [];
      for (let i = 0; i < count; i++) {
        const one: CellInstant[] | undefined = instantsOut && [];
        out.push(source(prng, gen.attrs, locale, now, one));
        if (instantsOut) instantsOut[i] = one?.[0];
      }
      return out;
    }
    case 'number': {
      // Length groups are dealt and their digits drawn bare; `buildGenValuesOnce` applies the
      // modifiers to the column once, keyed the way the streaming engines key them.
      const lengths = numberLengthChoicesOf(gen);
      if (lengths && lengths.length > 1) {
        const again = (g: GenSpec, draw: () => number, one: SequenceBuildContext) =>
          buildGenValues(g, 1, draw, locale, now, one)[0] ?? '';
        return numberLengthValues(gen, lengths, count, prng, ctx, again);
      }
      const distAttr = gen.attrs['distribution'];
      if (distAttr !== undefined && distAttr.trim() !== '') {
        // Distribution mode: each row draws a FIXED number of uniforms from the
        // (sequential, in-memory) PRNG, so it stays deterministic; the streaming
        // engine supplies the same shape of draws seekably. A parameter written
        // as an EXPRESSION follows the row — see `dist-params.ts` for why that
        // is safe here and was not for `repeat=`.
        return distributionColumn(gen.attrs, count, prng, ctx);
      }
      const lengthAttr = gen.attrs['length'];
      const firstZeroAttr = gen.attrs['first_zero'];
      const numGen = numberGenerator({
        range: gen.attrs['value'],
        length: lengthAttr,
        percent: gen.attrs['percent'],
        firstZero: firstZeroAttr === undefined ? undefined : firstZeroAttr !== 'false',
        include: gen.attrs['include'],
        exclude: gen.attrs['exclude'],
        decimals: gen.attrs['decimals'],
      });
      return numGen(count, prng).slice();
    }
    case 'regex': {
      const regexGen = regexGenerator({
        pattern: gen.attrs['value'] ?? '',
        regexMaxLength: gen.attrs['regex_max_length'] ?? ctx.regexMaxLength,
      });
      return regexGen(count, prng).slice();
    }
    case 'advanced_regex':
      return advancedRegexColumn(gen, count, prng, ctx);
    case 'symbol': {
      const symGen = symbolGenerator({
        alphabet: gen.attrs['alphabet'],
        value: gen.attrs['value'],
        include: gen.attrs['include'],
        exclude: gen.attrs['exclude'],
        length: gen.attrs['length'],
      });
      return symGen(count, prng).slice();
    }
    case 'date': {
      const dGen = dateGenerator(
        {
          value: gen.attrs['value'],
          from: gen.attrs['from'],
          to: gen.attrs['to'],
          range: gen.attrs['range'],
          format: gen.attrs['format'],
          local: gen.attrs['local'],
          oldest: gen.attrs['oldest'],
          youngest: gen.attrs['youngest'],
          precision: gen.attrs['precision'],
        },
        locale,
        now,
        instantsOut,
      );
      return dGen(count, prng).slice();
    }
    case 'increment':
    case 'decrement':
      // Counted by population index, as the streaming engine counts: inside a subset
      // that is the row's rank, which a longer run never renumbers.
      return counterValues(gen, count);
    case 'timeseries': {
      // Index-dependent: the value is read at the ROW — the time axis is the
      // run's, so inside a `parent=` child or a `<mix>` case row 7 is still row 7,
      // not the 7th slot the subset was dealt. Noise is a per-row standard-normal
      // draw (2 uniforms) when present.
      const spec = parseTimeseries(gen.attrs);
      const keyed = keyedDraws(ctx);
      // The noise follows the ROW as well, on the dedicated `:ts` stream the
      // streaming engine uses. Same two names, same two uniforms, same series. A
      // build with no column of its own has nothing to key by, and walks.
      const noise = keyed
        ? noiseAt(spec, (row) => {
            const [u1 = 0.5, u2 = 0.5] = seekableUniforms(
              keyed.seed,
              `${keyed.streamId}:ts`,
              row,
              2,
            );
            return standardNormal(u1, u2);
          })
        : noiseWalk(spec, () => standardNormal(openUnit(prng()), openUnit(prng())));
      const out = new Array<string>(count);
      for (let i = 0; i < count; i++) {
        const row = absoluteRow(ctx, i);
        out[i] = formatTimeseries(timeseriesValueAt(spec, row, noise(row)), spec.decimals);
      }
      return out;
    }
    case 'pattern': {
      // A drawn curve stretched over the cards: card i reads it at t = i/(count−1).
      // Signal = deterministic; corridor = one uniform per card (random in band).
      // Index-dependent (like counters) — streaming special-cases it too.
      const pg = patternGenForGen(gen, ctx.dataSources);
      const draws = patternGenDraws(pg);
      const keyed = keyedDraws(ctx);
      const out = new Array<string>(count);
      // A subset reads the run's curve at its own rows, so the curve is stretched
      // over the whole run, not over the rows the subset was dealt.
      const span = ctx.rows ? (ctx.total ?? count) : count;
      const denom = span > 1 ? span - 1 : 1;
      for (let i = 0; i < count; i++) {
        // As with timeseries: the curve is read at the row, the one draw inside
        // the band is keyed by the row on the streaming engine's `:pat` stream.
        const u = !draws
          ? 0
          : keyed
            ? (seekableUniforms(keyed.seed, `${keyed.streamId}:pat`, absoluteRow(ctx, i), 1)[0] ??
              0.5)
            : openUnit(prng());
        out[i] = patternGenValue(pg, absoluteRow(ctx, i) / denom, u);
      }
      return out;
    }
    case 'http': {
      // The build waits here for the service, exactly where the column is
      // built, so everything declared below — an if= that reads the answer, a
      // second http with in= on it, a case that prints it — sees the real value.
      // Row i of the column is answer i of the RUN, wherever this generator
      // sits; `ctx.rows` names which rows this build is for.
      if (ctx.http === undefined) {
        throw new Error(
          'gen type "http" makes a network call, and this render was started without ' +
            'an http session — render it through the CLI or the Tdc class.',
        );
      }
      const inName = gen.attrs['in'];
      // Keyed by the COLUMN the reader wrote — `Name`, or `Name.field` — not by the stream a
      // branch draws from (`Name#if0`): `X-TDC-Seed` is derived from it, and an internal stream
      // name would change a service's answers whenever the engine renamed one.
      // A one-row build names its column in `columnStreamId` instead.
      const column = columnOf(ctx.streamId ?? ctx.columnStreamId);
      const answers = ctx.http.column(gen, column, ctx.total ?? ctx.httpTotal ?? count, (row) =>
        inName === undefined ? '' : (ctx.valueAt?.(inName, row) ?? ''),
      );
      // One row is a reader walking forward — the streaming engines, a branch built
      // row by row — so the batches after this one go on the wire while it works.
      // Several rows are a whole column or a subset of one, known in full: only
      // the batches holding them are asked for.
      const rows = ctx.rows ?? Array.from({ length: count }, (_, i) => i);
      return rows.length === 1 ? [answers.valueAt(rows[0] ?? 0)] : answers.valuesAt(rows);
    }
    case 'running':
    case 'stat':
    case 'pool':
      // Whole columns by nature. The validator keeps them out of every place that
      // reaches here — a <case>, an if= branch, a part or a field (TDC295, TDC268).
      throw new Error(
        `<gen type="${gen.type}"> is a whole column, so it has to be a <sequence> of its own`,
      );
    default:
      throw new Error(`sequence: gen type "${gen.type}" not yet supported`);
  }
}
