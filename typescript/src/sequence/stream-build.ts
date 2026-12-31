/**
 * Lazy sequence registry for Engine 2 (streaming to disk).
 *
 * Each sequence gets a `resolve(i)` computed on demand from the seekable PRNG
 * / Feistel primitives — memory O(#sequences), not O(count). The render loop
 * and disk writer are unchanged (they read via `sequenceValueAt`).
 *
 * Parent-child (nesting, doc 29): a finite-value (text) sequence lays its
 * values into a sorted quota plan and scatters them with `permute` — exact
 * distribution, no array. A child `parent="P.V"` is active exactly on the
 * rows whose parent slot lands in V's range, and its rank WITHIN that subset
 * is `slot − lo_V` — a bijection over `[0, M_V)`. That rank is the child's own
 * population index, so the same construction nests to any depth.
 *
 * uniq, in two halves. `uniq="true"` on one sequence is still refused here by
 * name: it rearranges the gens inside a single compound column, and a lazy
 * per-row resolver cannot see a finished column. An env-level `<uniq>` IS done
 * — see `stream-uniq.ts` — because there each member is its own seekable
 * column, so the tuples can be streamed past a sort to find the repeats and
 * only those few rows rearranged.
 *
 * This paragraph is worth keeping honest. An earlier version of it described a
 * mixed-radix construction that had already been deleted, and it stayed long
 * enough for the documentation to be written from it and promise users a
 * streaming uniqueness the router never delivered.
 *
 * Scope: simple + compound sequences; text/percent (exact), counters, and
 * independent generators (number/date/regex/symbol/template via a per-row
 * seekable draw); parent-child; in-sequence + env-level `<distinct>` (per-row
 * repair); `<mix>` (exact case %, gens + nested mixes per row). Parents must
 * be finite-value (text) sequences; `parent` must name a value (`P.V`).
 */

import { applyEnvUniq } from './stream-uniq.js';
import { categoryAt, percentWeights } from '../distribution/deck.js';
import { interpolate, soleReference } from '../processor/interpolate.js';
import { patternGenDraws, patternGenValue } from '../generators/pattern.js';
import {
  formatTimeseries,
  parseTimeseries,
  noiseAt,
  standardNormal,
  timeseriesValueAt,
} from '../generators/timeseries.js';
import { parseAnomaly } from '../generators/anomaly.js';
import { seekableUniforms } from '../prng/seekable.js';
import { atRow, exactQuantileSweep, rowLinkedFileValue } from './stream-quantile.js';
import { anomalyFlagSequence, missingAnomalyMod, type RawAt } from './stream-anomaly.js';
import { buildMixSeq } from './stream-mix.js';
import { httpInputWindows, lazy, rememberLastRow, rememberRows } from './stream-lazy.js';
import { lazyFormula } from './formula.js';
import { computeCell } from './compute-sequence.js';
import { registerLazyLivedPool } from './group-pool.js';
import {
  branchesHoldList,
  isSolePart,
  itemsOfCell,
  soleItem,
  switchHoldsList,
  withGenItems,
} from './list-items.js';
import { dealtTo, type DrawnCell, redrawnCells } from './settled-cells.js';
import { datedColumn, printsDate } from './stream-instants.js';
import { isDynamicTemplateGen, streamDynamicTemplate } from './dynamic-template.js';
import { instantReader, isDateOffset, lazyDateOffset } from './date-offset.js';
import { parentRowFilter } from './assemble.js';
import {
  type Keep,
  KEEP_NOTHING,
  KEEP_PICK,
  missingTextOf,
  repeatsOnRow,
  settleRow,
} from './distinct-repair.js';
import { DEALT, firmnessOfGen, FIXED, jointDecksOf, keepingPick } from './distinct-shares.js';
import {
  distinctFuseError,
  distinctValues,
  envDistinctFuseError,
} from './stream-distinct-errors.js';
import { redrawUntilFresh, redrawUntilFreshAt } from './repeat-distinct.js';
import { type GroupMember, groupMembers } from './group-members.js';
import {
  type ColumnRun,
  drawnAgain,
  loosenessOf,
  offsetAgain,
  rowDeciders,
} from './pack-redraw.js';
import { poolRefName } from './pool.js';
import { poolGroupPicks } from './pool-member.js';
import { lazyPoolRefColumns } from './pool-ref.js';

import {
  patternGenForGen,
  sequentialIndex,
  streamCtx,
  walkedValueAt,
  type SequenceBuildOptions,
} from './build.js';
import { caseDataReader } from '../processor/interpolate.js';
import { keepDate, partsOf } from '../date/kept.js';
import { dateAxis } from '../generators/date.js';
import {
  resolveGenAnomalyFlagTextAt,
  resolveGenInstantAt,
  resolveGenValueAt,
} from './gen-resolve.js';
import { weightColumnOf } from '../generators/weighted.js';
import { joinPartsOpt, parseRepeat, repeatDeal, withoutRepeat } from './repeat.js';
import { lengthGroupAt } from './repeat-shares.js';
import {
  advertiseFields,
  deckOver,
  domainOf,
  type Domain,
  type ParentCapable,
  type Partition,
} from './stream-domain.js';
import {
  listedColumn,
  repeatedBody,
  streamListedValues,
  walkedChoices,
  walkedColumn,
  withListLengths,
} from './stream-listed.js';

export type { Domain } from './stream-domain.js';
import {
  numberLengthChoicesOf,
  pinLength,
  weightedTemplatePack,
  wholeColumnPackBody,
} from './stream-weighted.js';
import { StreamUnsupportedError, unsupported } from './stream-errors.js';
import {
  refuseIfAnAddressIs,
  hasWeightedChoice,
  refuseIfLazyImpossible,
  refuseIfWholeColumn,
} from './stream-refusals.js';

// Re-exported from its own module: `stream-refusals.ts` throws it too, and
// importing it back out of this file would close a cycle. Every existing
// importer still reads it from here.
export { StreamUnsupportedError } from './stream-errors.js';
import { arrangeExactUniq, type ExactUniqField } from './exact-uniq.js';
import { counterOf, counterTextAt } from '../generators/counter.js';
import {
  buildComposedStream,
  type BuildPart,
  composesOwnValue,
  fieldGens,
  uniqFields,
  uniqNeedsColumn,
} from './composed.js';
import { sequenceValueAt } from './types.js';
import {
  conditionalPartition,
  nestedSwitchPartition,
  switchPartition,
} from './stream-partitions.js';
import { beforeTheGroup, drawnName, drawnSequence, groupsToSettle } from './drawn-values.js';
import type {
  CaseSpec,
  CellInstant,
  DealtPart,
  CondBranch,
  GenSpec,
  Sequence,
  SequenceRegistry,
  SequenceSpec,
  SwitchSpec,
} from './types.js';

/** Env-level `<uniq>` / `<distinct>` groups (across separate sequences). */
export interface EnvGroups {
  readonly uniq: readonly (readonly string[])[];
  readonly distinct: readonly (readonly string[])[];
}

export function buildLazyRegistry(
  specs: readonly SequenceSpec[],
  count: number,
  seed: string,
  locale: string,
  now: number,
  baseOptions: SequenceBuildOptions = {},
  envGroups: EnvGroups = { uniq: [], distinct: [] },
  /** Engine 3: allow percent+uniq via exact-% construction + verification. */
  exactUniq = false,
): SequenceRegistry {
  const registry: Record<string, Sequence> = {
    _count: lazy('_count', (i) => String(i + 1)),
    _first: lazy('_first', (i) => (i === 0 ? 'true' : 'false')),
    _last: lazy('_last', (i) => (i === count - 1 ? 'true' : 'false')),
    _total: lazy('_total', () => String(count)),
  };
  const parents = new Map<string, ParentCapable>();

  // A `<switch>` inside a `<case>` is not a column, so it cannot be resolved
  // through the registry the way the env-level form is. It reads the subject
  // through this instead — lazily, so the column it names need only exist by the
  // time a row is asked for.
  const dealt = (name: string): ParentCapable | undefined => parents.get(name);
  const inUniq = new Set(envGroups.uniq.flat());
  const jointDecks = jointDecksOf(
    specs,
    envGroups.distinct,
    (name) => inUniq.has(name),
    seed,
    locale,
    {
      packs: baseOptions.packs,
      dataSources: baseOptions.dataSources ?? {},
      inject: baseOptions.inject,
    },
  );
  const runOptions = readingFrom({ ...baseOptions, total: count, dealt, jointDecks }, registry);

  // A sequence that decides which rows the others stand on is not drawn again with them.
  const firm = baseOptions.again && rowDeciders(specs);
  const firmOptions = { ...runOptions, again: undefined };

  const specByName = new Map(specs.map((s) => [s.name, s]));

  // The same repair the in-memory engine applies, from the same function: a
  // `<distinct>` over pool references is settled by WHICH MEMBER the row took,
  // and a pick is seekable, so a row's group replays with no column anywhere.
  const picks = poolGroupPicks(envGroups, specs, registry, baseOptions.pools, seed, count);

  // A column declared below a `<distinct>` or `<uniq>` group reads the values the group left
  // behind, so the deck a member was dealt from no longer says which row holds which value.
  const settle = groupsToSettle(envGroups, specs, registry, (name) => parents.delete(name));

  for (const [index, spec] of specs.entries()) {
    settle(index);
    // A member of a `<distinct>` or `<uniq>` that reads another one reads it as it was drawn.
    const fellows = [...envGroups.distinct, ...envGroups.uniq].find((g) => g.includes(spec.name));
    const reads = fellows ? beforeTheGroup(registry, fellows) : registry;
    const own = firm?.has(spec) ? firmOptions : runOptions;
    const options = fellows ? readingFrom(own, reads) : own;
    // A reference to a <pool>. The table was computed before the run, so only
    // the per-row PICK happens here — and it is seekable, so it costs the
    // streaming engines nothing.
    const refPool = poolRefName(spec);
    if (refPool !== undefined) {
      // A `<uniq>` over references compares the picks of every row, and gives a row
      // that repeats another combination: it needs all of them at once.
      // Holding them here would spend the memory this engine exists to save,
      // so the config goes to the in-memory engine by name, the way a running
      // total does. `<distinct>` is settled per row and streams fine.
      if (envGroups.uniq.some((g) => g.includes(spec.name))) {
        throw unsupported('a pool reference inside a config-level <uniq>', spec.name);
      }
      const pick = picks.get(spec.name);
      Object.assign(
        registry,
        lazyPoolRefColumns(spec, refPool, registry, options.pools, seed, pick),
      );
      continue;
    }

    // Everything this path cannot answer a row at a time, refused while the
    // column is being CONSTRUCTED — see stream-refusals.ts for which and why.
    // The timing is the point: engine 3 falls back to memory by catching this
    // around the registry build, and a refusal raised later, at the row that
    // reads the value, arrives after that catch has already returned.
    refuseIfWholeColumn(spec);

    // A formula STREAMS. Row i is computed from row i and nothing else, which is
    // exactly the property the lazy registry is built on — so it is the one of
    // the four derived columns that belongs here rather than in memory. The
    // mechanism is not new: `<compute>` above resolves the same way. An earlier
    // version of this file refused a formula saying the streaming builder
    // "cannot read a sibling column yet", which was never true.
    if (spec.gen?.type === 'formula') {
      registry[spec.name] = lazyFormula(spec, reads);
      continue;
    }
    // A date measured from another one streams for the same reason: see `lazyDateOffset`.
    if (isDateOffset(spec)) {
      registry[spec.name] = offsetAgain(spec, options.again, seed, (from) =>
        lazyDateOffset(spec, reads, from, locale),
      );
      continue;
    }

    // An http column's `uniq` is a check of its answers, not an arrangement — see http-uniq.ts.
    // A counter never repeats, so there is nothing to arrange either.
    if (uniqNeedsColumn(spec)) {
      // Same rule as the env-level groups above: only the exact engine can
      // rearrange a finished column.
      if (!exactUniq) throw unsupported('uniq (a whole-column rearrangement)', spec.name);
      Object.assign(registry, buildExactCompoundUniq(spec, count, seed, options));
      continue;
    }

    // A column that takes part in a `<uniq>` group is dealt whole-run over its
    // rows, as the in-memory engine deals it — see `Domain.wholeRun`.
    const uniqMember = envGroups.uniq.some((g) => g.includes(spec.name));

    if (spec.conditional) {
      const { sequence, columns } = buildConditionalSeq(
        spec,
        spec.conditional,
        count,
        seed,
        locale,
        now,
        options,
        reads,
        parents,
        uniqMember,
      );
      registry[spec.name] = sequence;
      for (const c of columns) registry[c.name] = c.sequence;
      continue;
    }

    if (spec.switchSpec) {
      registry[spec.name] = buildSwitchSeq(
        spec.name,
        spec.switchSpec,
        count,
        seed,
        locale,
        now,
        options,
        reads,
        parents,
        uniqMember,
      );
      continue;
    }

    if (spec.rowPool) {
      registerLazyLivedPool(spec.rowPool, registry, specs, locale, now, { ...options, seed });
      continue;
    }

    if (spec.compute) {
      // Pure derived value: resolve(i) evaluates the compute tree against the
      // registry at row `i` (captured by reference, fully populated by render
      // time — the same pattern as conditional/switch). No PRNG, so no domain.
      registry[spec.name] = lazy(spec.name, computeCell(spec, spec.compute, registry));
      continue;
    }

    const domain = domainOf(spec, parents, reads, count, uniqMember);

    if (spec.mixSpec) {
      // NOTE: the `#switch` stream-id suffix is a stable historical PRNG key —
      // keep it verbatim so a `<mix>` produces byte-identical values to the old
      // `<switch>` it replaced. Renaming it would silently change output.
      const mix = buildMixSeq(
        `${spec.name}#switch`,
        spec.mixSpec,
        domain,
        seed,
        locale,
        now,
        options,
      );
      registry[spec.name] = mix.sequence;
      if (mix.flag) registry[mix.flag.name] = mix.flag.sequence;
      continue;
    }

    if (spec.items) {
      // Composed sequence: the body in declaration order, each part on a stream
      // of its own so the row stays a function of its index.
      const fieldParents = new Map<string, ParentCapable>();
      const sole = soleItem(spec.items);
      let instantAt: Sequence['instantAt'];
      let dealt: Pick<Sequence, 'pickAt' | 'heldAt'> = {};
      const part: BuildPart = (id, item) => {
        const built = build(id, item.gen, domain, seed, locale, now, options);
        if (item.gen === sole) instantAt = built.sequence.instantAt;
        // A member of a `<distinct>` or a `<uniq>` has one unnamed generator.
        if (item.kind === 'gen') dealt = dealtTo(built.sequence);
        // Only a named field has a name a `<switch on=…>` can give.
        if (item.kind === 'field' && built.parentCapable) fieldParents.set(id, built.parentCapable);
        return built.sequence;
      };
      const applies = parentRowFilter(spec, registry);
      const composed = buildComposedStream(spec.name, spec.items, part, applies);
      const { sequence, fields: base } = composed;
      const fields = spec.distinctGroups
        ? applyDistinct(spec, base, seed, locale, now, options)
        : base;
      for (const [fieldName, seq] of fields) registry[`${spec.name}.${fieldName}`] = seq;
      advertiseFields(spec, fieldParents, parents);
      if (composesOwnValue(spec.items)) {
        registry[spec.name] = {
          ...withGenItems(sole, sequence),
          ...(instantAt ? { instantAt } : {}),
          ...dealt,
        };
      }
      continue;
    }

    if (spec.gens) {
      const base = new Map<string, Sequence>();
      const fieldParents = new Map<string, ParentCapable>();
      for (const field of spec.gens) {
        const id = `${spec.name}.${field.name}`;
        const built = build(id, field.gen, domain, seed, locale, now, options);
        base.set(field.name, built.sequence);
        if (built.parentCapable) fieldParents.set(id, built.parentCapable);
      }
      const fields = spec.distinctGroups
        ? applyDistinct(spec, base, seed, locale, now, options)
        : base;
      for (const [name, seq] of fields) registry[`${spec.name}.${name}`] = seq;
      advertiseFields(spec, fieldParents, parents);
    } else if (spec.gen) {
      const {
        sequence,
        parentCapable,
        flag: builtFlag,
      } = build(spec.name, spec.gen, domain, seed, locale, now, options);
      registry[spec.name] = sequence;
      if (parentCapable) parents.set(spec.name, parentCapable);
      const drawn = drawnSequence(
        spec,
        specs,
        (gen) => build(spec.name, gen, domain, seed, locale, now, options).sequence,
      );
      if (drawn) registry[drawnName(spec.name)] = drawn;
      // A repeating gen builds its own label alongside the values; everything
      // else derives one separately.
      const flag =
        builtFlag ?? anomalyFlagSequence(spec.gen, seed, spec.name, domain, locale, now, options);
      if (flag) registry[flag.name] = flag.sequence;
    }
  }

  // The members of an env-level group, drawing as the in-memory engine draws them. A redraw may read
  // a fellow member too: `missing_when=`, a template's address, a switch's subject.
  const membersOf = (group: readonly string[]): GroupMember[] => {
    const reads = beforeTheGroup(registry, group);
    const ctx = { ...streamCtx(readingFrom(runOptions, reads)), seed };
    const drawing = { seed, locale, now, ctx };
    return groupMembers(group, specByName, drawing, reads, (_, { pickAt, heldAt }) => ({
      pickAt: (row) => pickAt?.(row),
      heldAt,
    }));
  };

  // Env-level `<distinct>`: after all members exist, wrap them with a per-row
  // repair so their values differ within a row (row-local, like in-sequence).
  for (const group of envGroups.distinct) applyEnvDistinct(membersOf(group), registry);

  // Env-level `<uniq>`: the same, and for the same reason — every member has to
  // exist before the tuple can be looked at.
  for (const group of envGroups.uniq) {
    applyEnvUniq(membersOf(group), specByName, registry, count, runOptions);
  }
  // A body built to draw a cell again tells what the cell was made by, on every read of it.
  if (baseOptions.again) return registry;
  for (const [name, seq] of Object.entries(registry)) registry[name] = rememberLastRow(seq);
  for (const [name, window] of httpInputWindows(specs, count)) {
    const seq = registry[name];
    if (seq) registry[name] = rememberRows(seq, window);
  }
  return registry;
}

/** The options of a build whose generators read other columns, by name and row, from `reads`. */
function readingFrom(
  options: SequenceBuildOptions,
  reads: Readonly<Record<string, Sequence>>,
): SequenceBuildOptions {
  return {
    ...options,
    valueAt: (name, row) => {
      const seq = reads[name];
      return seq ? sequenceValueAt(seq, row) : undefined;
    },
    itemsOf: (name, row) => reads[name]?.items?.(row),
    hasColumn: (name) => reads[name] !== undefined,
    instantsOf: (name) => (reads[name] ? instantReader(reads[name]) : undefined),
  };
}

/**
 * Conditional sequence: the FIRST branch whose `if` is truthy (or the fallback
 * branch with no `if`) produces the row's value; if none match, the value is
 * empty. Branch conditions are evaluated against the full registry at row `i`,
 * so they can read other sequences (e.g. `Gender.Male`). Each branch draws over
 * the rows it takes. The registry is captured by reference — fully populated by
 * render time.
 */
function buildConditionalSeq(
  spec: SequenceSpec,
  branches: readonly CondBranch[],
  count: number,
  seed: string,
  locale: string,
  now: number,
  options: SequenceBuildOptions,
  registry: SequenceRegistry,
  parents: Map<string, ParentCapable>,
  wholeRun: boolean,
): { sequence: Sequence; columns: readonly { name: string; sequence: Sequence }[] } {
  const name = spec.name;
  // `parent=` is asked first, as `materializeConditional` asks it: outside the
  // parent's rows no branch fires, and the constants are empty too.
  const keep = parentRowFilter(spec, registry);
  const { winnerAt, domainOfBranch } = conditionalPartition(
    branches,
    keep,
    registry,
    parents,
    count,
    wholeRun,
  );
  const built = branches.map((b, k) => {
    const streamId = `${name}#if${String(k)}`;
    const domain = domainOfBranch(k);
    const { sequence, flag } = build(streamId, b.gen, domain, seed, locale, now, options);
    const flagName = (b.gen.attrs['anomaly_flag'] ?? '').trim();
    return {
      seq: sequence,
      flagName,
      // A repeating gen builds its label alongside its values; everything else
      // derives one over the same domain the branch drew on.
      flagSeq:
        flagName === ''
          ? undefined
          : (flag?.sequence ??
            anomalyFlagSequence(b.gen, seed, streamId, domain, locale, now, options)?.sequence),
    };
  });

  const value = lazy(name, (i) => {
    const w = built[winnerAt(i)];
    return w ? sequenceValueAt(w.seq, i) : undefined;
  });
  // The branch a row took says whether the row holds a list, and what joins it, and which date
  // the row was printed from.
  const sequence: Sequence = {
    ...value,
    ...(branchesHoldList(branches)
      ? { items: (i: number) => elementsAt(built[winnerAt(i)]?.seq, i) }
      : {}),
    instantAt: (i) => built[winnerAt(i)]?.seq.instantAt?.(i),
    pickAt: (i) => built[winnerAt(i)]?.seq.pickAt?.(i),
    heldAt: built.some(({ seq }) => seq.heldAt)
      ? (i) => built[winnerAt(i)]?.seq.heldAt?.(i)
      : undefined,
  };

  // One column per distinct `anomaly_flag` name; branches sharing a name share
  // the column. See `materializeConditional` in build.ts for the masking rule —
  // the two engines answer this the same way or the flag is worthless.
  const flagNames = [...new Set(built.map((b) => b.flagName).filter((n) => n !== ''))];
  const flags = flagNames.map((flagName) => ({
    name: flagName,
    sequence: lazy(flagName, (i) => {
      const w = built[winnerAt(i)];
      if (!w) return undefined;
      if (w.flagName !== flagName || !w.flagSeq) return 'false';
      return sequenceValueAt(w.flagSeq, i) ?? 'false';
    }),
  }));

  // A constant field is the same on every row, whichever branch fired or none,
  // exactly as `materializeConditional` fills it.
  const constants = (spec.constants ?? []).map((c) => ({
    name: `${name}.${c.name}`,
    sequence: lazy(`${name}.${c.name}`, (i) => (keep && !keep(i) ? undefined : c.text)),
  }));

  return { sequence, columns: [...flags, ...constants] };
}

/**
 * Switch sequence (streaming): the FIRST entry whose keys hold the subject's
 * value produces the row; no match → the `<default>` producer, else empty.
 *
 * Each branch draws over THE ROWS THAT CHOSE IT, not over the whole run. Drawn
 * over the run, a `<mix percent="20,80">` inside `<case is="Male">` handed its
 * 20% out over all the rows, and the ones that landed on female rows were lost:
 * on 10 rows split 5/5, every fourth run had no special man at all while the
 * config asked for one in five.
 */
function buildSwitchSeq(
  name: string,
  switchSpec: SwitchSpec,
  count: number,
  seed: string,
  locale: string,
  now: number,
  options: SequenceBuildOptions,
  registry: SequenceRegistry,
  parents: Map<string, ParentCapable>,
  wholeRun: boolean,
): Sequence {
  const rows = switchPartition(switchSpec, registry, parents, count, wholeRun);
  const resolvers = switchResolvers(switchSpec, name, rows, seed, locale, now, options);
  return {
    ...lazy(name, (i) => resolvers[rows.partAt(i)]?.valueAt(i)),
    ...(switchHoldsList(switchSpec)
      ? { items: (i: number) => resolvers[rows.partAt(i)]?.itemsAt(i) ?? [] }
      : {}),
    instantAt: (i) => resolvers[rows.partAt(i)]?.instantAt(i),
    dealtAt: (i) => resolvers[rows.partAt(i)]?.dealtAt(i),
  };
}

/** The elements of row `i` of a branch: its list, or its single value as a list of one. */
function elementsAt(branch: Sequence | undefined, i: number): readonly string[] {
  if (!branch) return [];
  return branch.items?.(i) ?? itemsOfCell(sequenceValueAt(branch, i), undefined);
}

/** One case resolver per entry, and one for `<default>`, each over its own rows. */
function switchResolvers(
  switchSpec: SwitchSpec,
  streamId: string,
  rows: Partition,
  seed: string,
  locale: string,
  now: number,
  options: SequenceBuildOptions,
): CaseResolver[] {
  const over = (body: CaseSpec, id: string, part: number): CaseResolver =>
    buildCaseResolver(body, `${streamId}#${id}`, rows.domain(part), seed, locale, now, options);
  const out = switchSpec.entries.map((e, k) => over(e.value, `sw${String(k)}`, k));
  if (switchSpec.fallback) out.push(over(switchSpec.fallback, 'swdef', out.length));
  return out;
}

interface BuildResult {
  sequence: Sequence;
  parentCapable?: ParentCapable;
  flag?: { name: string; sequence: Sequence };
}

export function build(
  streamId: string,
  gen: GenSpec,
  domain: Domain,
  seed: string,
  locale: string,
  now: number,
  options: SequenceBuildOptions,
): BuildResult {
  const run: ColumnRun = { streamId, seed, locale, now, options };
  if (isDynamicTemplateGen(gen)) {
    refuseIfAnAddressIs(gen, streamId, { packs: options.packs, locale });
    const over = (id: string, one: GenSpec, rows: Domain): BuildResult => {
      const part = build(id, one, rows, seed, locale, now, options);
      if (part.flag) return part;
      const flag = anomalyFlagSequence(one, seed, id, rows, locale, now, options);
      return flag ? { ...part, flag } : part;
    };
    const built = streamDynamicTemplate(streamId, gen, domain, seed, locale, options, over);
    const { sequence } = built;
    return { ...built, sequence: withListLengths(gen, domain, run, sequence) };
  }
  const { again } = options;
  const loose = again ? loosenessOf(gen, streamCtx(options), locale) : FIXED;
  if (again && loose > DEALT) {
    const once = { ...options, again: undefined };
    const { sequence } = build(streamId, gen, domain, seed, locale, now, once);
    return { sequence: drawnAgain(gen, sequence, loose, again, { ...run, options: once }) };
  }
  if (options.walksChoices && gen.type === 'advanced_regex' && hasWeightedChoice(gen, undefined)) {
    return walkedChoices(gen, domain, run);
  }
  const raw: { at?: RawAt } = {};
  const built = buildValueSequence(streamId, gen, domain, seed, locale, now, options, raw);
  const { sequence } = built;
  const result = { ...built, sequence: withListLengths(gen, domain, run, sequence) };
  if (result.flag || !raw.at) return result;
  const flag = anomalyFlagSequence(gen, seed, streamId, domain, locale, now, options, raw.at);
  return flag ? { ...result, flag } : result;
}

function buildValueSequence(
  streamId: string,
  gen: GenSpec,
  domain: Domain,
  seed: string,
  locale: string,
  now: number,
  options: SequenceBuildOptions,
  raw: { at?: RawAt },
): BuildResult {
  const { has, popIndexAt } = domain;

  // What the lazy path cannot answer a row at a time, refused while the column
  // is built so engine 3's catch can turn it into a fallback. See
  // `stream-refusals.ts`, which holds the reasoning and the rest of the group.
  refuseIfLazyImpossible(gen, streamId, { packs: options.packs, locale });

  // `missing`/`anomaly` for the inline-built types below (counters, timeseries,
  // pattern, text). The `else` branch reaches them via resolveGenValueAt →
  // buildGenValues, so it must NOT be wrapped again.
  // A weighted file takes the SAME exact-quota road as `text`: proportions from
  // the data instead of from the config, honoured exactly rather than sampled.
  const weightColumn = gen.type === 'file' ? weightColumnOf(gen.attrs) : undefined;
  // `weight=` + `row=` on a file gen: the shared row must be drawn to a weighted
  // quota, which needs the whole file — the lazy per-card path can't. Defer to the
  // in-memory engine (the default auto-routes there; a forced streaming engine is
  // told, rather than silently producing incoherent columns).
  if (weightColumn !== undefined && (gen.attrs['row'] ?? '').trim() !== '') {
    throw new StreamUnsupportedError(
      `weight= combined with row= needs an exact quota over the whole file; ` +
        `the in-memory engine handles it (run without a forced streaming engine)`,
    );
  }
  // A WEIGHTED template pack takes the same exact-quota road: the streaming
  // engine resolves one row at a time, so — exactly like weighted text and the
  // length-group split — the quota must be planned over the whole column and
  // the row mapped into it by index, never decided from a single-cell draw.
  const weightedPack = weightedTemplatePack(gen, options.packs, locale);
  const genRepeat = parseRepeat(gen.attrs);
  const mod = missingAnomalyMod(gen, seed, streamId, genRepeat?.max ?? 1, options);

  const wrapLazy = (resolve: (i: number) => string | undefined): Sequence => {
    // Publish the untouched value so `anomaly_flag` can ask whether the row was
    // really spiked, rather than only whether it was selected.
    raw.at = resolve;
    return lazy(streamId, mod ? (i) => mod(i, resolve(i)) : resolve);
  };
  /** A column built here with the date of its `r`-th value, blanked where `missing=` blanks. */
  const dated = (seq: Sequence, dateOf: ((r: number) => CellInstant) | undefined): Sequence =>
    dateOf ? datedColumn(seq, gen, seed, streamId, options, popIndexAt, raw.at, dateOf) : seq;

  /*
   * A pack whose BODY apportions a share over the whole column — the shape that
   * used to be refused outright, so every such config went to the in-memory
   * engine even when the caller had named engine 3.
   *
   * It is not a special case; it is this builder called again. The body's own
   * sequences get the same lazy treatment the top-level ones get, read at the
   * cell's POPULATION index — inside a subset its rank, the index the in-memory
   * builder reads the body at too. The seed is the one the in-memory builder
   * gives the body, so the two engines assemble the same rows.
   *
   * With `repeat=` the body is read at the elements' slots instead of the rows' numbers, so
   * its share holds over the elements. Under `distinct="true"` a cell chooses its values, and
   * each is drawn off the row's own `#e{k}` stream below, as on any other generator pack.
   */
  const packBody = genRepeat?.distinct
    ? undefined
    : wholeColumnPackBody(gen, options.packs, locale);
  if (packBody) {
    const total = options.total ?? 0;
    const inner = buildLazyRegistry(packBody.sequences, total, `${seed}|${streamId}`, locale, now, {
      ...options,
      inject: packBody.inject,
    });
    const cellAt = (r: number): string => interpolate(packBody.output, packBody.inject, r, inner);
    if (genRepeat) {
      return repeatedBody(streamId, gen, genRepeat, cellAt, domain, seed, mod ?? undefined);
    }
    return {
      sequence: dated(
        wrapLazy((i) => atRow(popIndexAt(i), cellAt)),
        // A body that prints one column and nothing else prints that column's date.
        inner[soleReference(packBody.output, packBody.inject) ?? '']?.instantAt,
      ),
    };
  }

  // order="sequential": row i → the (population index mod N)-th list/file value, in
  // order (looping); with a fixed `repeat="N"`, N of them, element k taking i*N+k.
  // Index-based either way, so it resolves seekably like the counters.
  if (
    (gen.type === 'text' || gen.type === 'file') &&
    gen.attrs['order'] === 'sequential' &&
    weightColumn === undefined
  ) {
    const walked = walkedColumn(
      streamId,
      gen,
      genRepeat,
      options.dataSources ?? {},
      popIndexAt,
      seed,
      mod ?? undefined,
    );
    if (walked) return walked;
    const at = walkedValueAt(gen, parseRepeat(gen.attrs), options.dataSources ?? {});
    return {
      sequence: wrapLazy((i) => {
        const r = popIndexAt(i);
        return r === undefined ? undefined : at(r);
      }),
    };
  }

  // The same rule over a date range. The axis is arithmetic rather than a list,
  // which is what lets this stay seekable and bounded however long the range is.
  if (gen.type === 'date' && gen.attrs['order'] === 'sequential') {
    const axis = dateAxis(gen.attrs, locale, now);
    const cycle = gen.attrs['cycle'] !== 'false';
    // An OPEN axis has no size and never wraps.
    const stepAt = (r: number): number =>
      axis.size === undefined ? r : sequentialIndex(axis.size, r, cycle);
    return {
      sequence: dated(
        wrapLazy((i) => atRow(popIndexAt(i), (r) => axis.at(stepAt(r)))),
        (r) => keepDate(axis.valueAt(stepAt(r)), partsOf(gen.attrs['format'])),
      ),
    };
  }

  // `read="quantile" sample="exact"`: the row's stratum is dealt from the column's
  // deck, which the generic per-row path has no key for. See `stream-quantile.ts`.
  const sweep = exactQuantileSweep(gen, options.dataSources ?? {}, seed, streamId);
  if (sweep) {
    return { sequence: wrapLazy((i) => atRow(popIndexAt(i), sweep)) };
  }

  // Row-linked file field (`row="K"`): the card's row is read off a deck keyed by
  // the LINK, so every field sharing it lands on the same CSV row. See
  // `stream-quantile.ts` for the resolver.
  const linked =
    weightColumn === undefined
      ? rowLinkedFileValue(gen, options.dataSources ?? {}, seed, has, popIndexAt)
      : undefined;
  if (linked) {
    return { sequence: wrapLazy(linked) };
  }

  if (gen.type === 'increment' || gen.type === 'decrement') {
    const counter = counterOf(gen);
    return {
      sequence: wrapLazy((i) => {
        const r = popIndexAt(i);
        return r === undefined ? undefined : counterTextAt(counter, r);
      }),
    };
  }

  if (gen.type === 'timeseries') {
    // Index-dependent: the value is read at the ROW, not at the population index
    // a subset hands out — the time axis is the run's, so a `<mix>` case or a
    // `parent=` child continues the same wave. The noise draw is seekable per
    // row on a dedicated stream.
    const spec = parseTimeseries(gen.attrs);
    const noise = noiseAt(spec, (row) => {
      const [u1 = 0.5, u2 = 0.5] = seekableUniforms(seed, `${streamId}:ts`, row, 2);
      return standardNormal(u1, u2);
    });
    return {
      sequence: wrapLazy((i) => {
        if (!has(i)) return undefined;
        return formatTimeseries(timeseriesValueAt(spec, i, noise(i)), spec.decimals);
      }),
    };
  }

  if (gen.type === 'pattern') {
    // The drawn curve(s) stretched across the run: row i of `total` reads at
    // t = i/(total−1), inside a subset too. Signal = deterministic; corridor
    // draws one seekable uniform per card for the random value in the band.
    // Index-dependent → special-cased.
    const pg = patternGenForGen(gen, options.dataSources ?? {});
    const draws = patternGenDraws(pg);
    const span = options.total ?? 0;
    const denom = span > 1 ? span - 1 : 1;
    return {
      sequence: wrapLazy((i) => {
        if (!has(i)) return undefined;
        const u = draws ? (seekableUniforms(seed, `${streamId}:pat`, i, 1)[0] ?? 0.5) : 0;
        return patternGenValue(pg, i / denom, u);
      }),
    };
  }

  const listed = streamListedValues(gen, weightColumn, weightedPack, options, locale);
  if (listed) {
    const { jointDecks } = options;
    return listedColumn(
      streamId,
      listed,
      genRepeat,
      domain,
      seed,
      mod ?? undefined,
      wrapLazy,
      gen,
      jointDecks,
    );
  }

  // `length="2,10-12" percent="85,15"`: the LENGTH GROUP is dealt from a deck on
  // `#lenpct` at the row's population index; the digits still come from the row's
  // own seekable draw, through the per-row builder handed a spec pinned to that
  // one group. The in-memory engine deals it the same way (`numberLengthValues`).
  // With `repeat=` the deck is read at the elements' slots, below.
  const lengthChoices = genRepeat ? undefined : numberLengthChoicesOf(gen);
  if (lengthChoices && lengthChoices.length > 1) {
    const weights = percentWeights(gen.attrs['percent'], lengthChoices.length);
    const deckAt = deckOver(domain, weights, seed, `${streamId}#lenpct`);
    const pickAt = (i: number): number | undefined => {
      const r = popIndexAt(i);
      return r === undefined ? undefined : categoryAt(deckAt(), r);
    };
    const sequence = wrapLazy((i) => {
      const group = lengthChoices[pickAt(i) ?? -1];
      if (!group) return undefined;
      return resolveGenValueAt(pinLength(gen, group), i, seed, streamId, locale, now, options);
    });
    return { sequence: { ...sequence, pickAt } };
  }

  // Independent generator: draw per active row, reusing the existing generator.
  if (genRepeat) {
    // Each element gets its own seekable sub-stream, so the row still resolves
    // alone. `repeat` is stripped from the spec handed down — otherwise the
    // per-row builder would apply it a second time.
    const single = withoutRepeat(gen);
    const deal = domain.lengths ?? repeatDeal(genRepeat, seed, streamId);
    const groupAt = lengthGroupAt(single, seed, streamId);
    // `read` is handed the element's place in its row and the generator that draws it.
    const perElement = <T>(i: number, read: (k: number, drawn: GenSpec) => T): T[] | undefined => {
      const r = popIndexAt(i);
      if (r === undefined) return undefined;
      const out: T[] = [];
      const { keep, start } = groupAt ? deal.at(r) : { keep: deal.keepAt(r), start: 0 };
      for (let k = 0; k < keep; k++) out.push(read(k, groupAt ? groupAt(start + k) : single));
      return out;
    };
    const flagName = gen.attrs['anomaly_flag']?.trim();
    // A drawn generator has no pool to draw down, so `distinct` is rejection
    // sampling on fresh sub-streams — the same ids the memory engine uses, so
    // the two agree value for value.
    const drawAt = (drawn: GenSpec, i: number, k: number, suffix: string): string =>
      resolveGenValueAt(drawn, i, seed, `${streamId}#e${String(k)}${suffix}`, locale, now, options);
    const sequence = lazy(streamId, (i) => {
      const seen: string[] = [];
      return joinPartsOpt(
        perElement(i, (k, drawn) => {
          const value = genRepeat.distinct
            ? redrawUntilFresh(seen, gen, (suffix) => drawAt(drawn, i, k, suffix))
            : drawAt(drawn, i, k, '');
          seen.push(value);
          return value;
        }),
        genRepeat,
      );
    });
    if (flagName === undefined || flagName.trim() === '' || !parseAnomaly(gen.attrs)) {
      return { sequence };
    }
    // Same loop, same sub-stream ids as the values above — so element k's label
    // describes element k's value and nothing else.
    return {
      sequence,
      flag: {
        name: flagName,
        // The flag list is a parallel list of true/false, never a running total —
        // accumulating it would be meaningless — so it joins with the separator
        // alone rather than through joinParts.
        // Under `distinct` the surviving value may have come off `#e{k}r3` rather
        // than the first attempt, so the flag has to be resolved on the SAME
        // sub-stream. Replaying the draw is what finds out which one won; asking
        // the first attempt would flag a value that was thrown away.
        sequence: lazy(flagName, (i) => {
          const seen: string[] = [];
          return perElement(i, (k, drawn) => {
            let suffix = '';
            if (genRepeat.distinct) {
              const won = redrawUntilFreshAt(seen, gen, (s) => drawAt(drawn, i, k, s));
              seen.push(won.value);
              suffix = won.suffix;
            }
            return resolveGenAnomalyFlagTextAt(
              drawn,
              i,
              seed,
              `${streamId}#e${String(k)}${suffix}`,
              locale,
              now,
              options,
            );
          })?.join(genRepeat.separator);
        }),
      },
    };
  }
  const sequence = lazy(streamId, (i) =>
    has(i) ? resolveGenValueAt(gen, i, seed, streamId, locale, now, options) : undefined,
  );
  if (!printsDate(gen)) return { sequence };
  return {
    sequence: {
      ...sequence,
      instantAt: (i) => resolveGenInstantAt(gen, i, seed, streamId, locale, now, options),
    },
  };
}

/** One `<case>` over its rows: the value it gives row `i`, and what is known of it beside the text. */
export interface CaseResolver {
  readonly valueAt: (i: number) => string;
  readonly itemsAt: (i: number) => readonly string[];
  readonly instantAt: (i: number) => CellInstant;
  readonly dealtAt: (i: number) => readonly DealtPart[];
}

/** Assemble one `<case>`'s parts (data / gen / nested mix) into a value(i). */
export function buildCaseResolver(
  caseSpec: CaseSpec,
  streamId: string,
  caseDomain: Domain,
  seed: string,
  locale: string,
  now: number,
  options: SequenceBuildOptions,
): CaseResolver {
  let soleItems: ((i: number) => readonly string[] | undefined) | undefined;
  let soleInstant: ((i: number) => CellInstant) | undefined;
  const dealtParts: ((i: number) => readonly DealtPart[])[] = [];
  const partResolvers = caseSpec.parts.map((part, p): ((i: number) => string) => {
    if (part.kind === 'data') {
      // `${{Name}}` here reads the row this case is on, through the same reader
      // a nested `<switch>` finds its subject with.
      const text = part.text;
      const read = caseDataReader(text, options.inject, options.hasColumn, options.valueAt);
      return read ?? (() => text);
    }
    // Both a gen and a nested mix resolve over the case's SUBSET domain, so
    // counters count within the case, text is exact-% within it, and nested
    // switches split within it — reusing the same builders as top-level.
    if (part.kind === 'switch') {
      const { switchSpec } = part;
      const rows = nestedSwitchPartition(switchSpec, caseDomain, options);
      const id = `${streamId}#p${String(p)}`;
      const resolvers = switchResolvers(switchSpec, id, rows, seed, locale, now, options);
      if (isSolePart(caseSpec, part)) {
        soleItems = (i) => resolvers[rows.partAt(i)]?.itemsAt(i);
        soleInstant = (i) => resolvers[rows.partAt(i)]?.instantAt(i);
      }
      dealtParts.push((i) => resolvers[rows.partAt(i)]?.dealtAt(i) ?? []);
      return (i) => resolvers[rows.partAt(i)]?.valueAt(i) ?? '';
    }
    const sub =
      part.kind === 'gen'
        ? build(`${streamId}#p${String(p)}`, part.gen, caseDomain, seed, locale, now, options)
            .sequence
        : // A nested mix contributes only its value; `flag=` is a top-level
          // sequence-name concern, so any flag on an inner mix is ignored here
          // (the validator rejects it).
          buildMixSeq(
            `${streamId}#p${String(p)}`,
            part.mixSpec,
            caseDomain,
            seed,
            locale,
            now,
            options,
          ).sequence;
    dealtParts.push(
      part.kind === 'mix'
        ? (i) => sub.dealtAt?.(i) ?? []
        : (i) => [
            {
              pick: sub.pickAt?.(i),
              text: sequenceValueAt(sub, i) ?? '',
              held: () => sub.heldAt?.(i),
            },
          ],
    );
    if (isSolePart(caseSpec, part)) {
      soleItems = (i) => elementsAt(sub, i);
      soleInstant = sub.instantAt;
    }
    return (i) => sequenceValueAt(sub, i) ?? '';
  });
  const valueAt = (i: number): string => partResolvers.map((r) => r(i)).join('');
  return {
    valueAt,
    itemsAt: (i) => soleItems?.(i) ?? itemsOfCell(valueAt(i), undefined),
    instantAt: (i) => soleInstant?.(i),
    dealtAt: (i) => dealtParts.flatMap((partAt) => partAt(i)),
  };
}

/** A field drawn again for one row: its value, the stream it came from and the generator as drawn. */
interface DrawnField {
  readonly value: string;
  readonly key: string;
  readonly gen: GenSpec;
}

/**
 * In-sequence `<distinct>`: within a row, the fields of a group must all differ. Fields dealt from
 * decks were dealt together already (`distinct-shares.ts`); a row that still repeats a value is
 * settled by `settleRow`, each redraw a fresh per-row seekable draw with a bumped key. Row-local, so
 * a shared one-row memo means the row is settled once even though each field reads through it.
 * Ungrouped fields keep their base resolver.
 */
function applyDistinct(
  spec: SequenceSpec,
  base: Map<string, Sequence>,
  seed: string,
  locale: string,
  now: number,
  options: SequenceBuildOptions,
): Map<string, Sequence> {
  const genByField = fieldGens(spec);
  const ctx = streamCtx(options);
  const groups = (spec.distinctGroups ?? [])
    .map((group) =>
      group.flatMap((name) => {
        const column = base.get(name);
        const gen = genByField.get(name);
        if (!column || !gen) return [];
        const firmness = firmnessOfGen(gen, locale, ctx);
        return [{ name, column, gen, missed: missingTextOf([gen]), firmness }];
      }),
    )
    .filter((group) => group.length >= 2);
  if (groups.length === 0) return base;

  let cachedRow = -1;
  // The fields drawn again on the cached row.
  const redrawn = new Map<string, DrawnField>();
  const settledRow = (i: number): ReadonlyMap<string, DrawnField> => {
    if (i === cachedRow) return redrawn;
    redrawn.clear();
    for (const group of groups) {
      const values = group.map(({ column }) => sequenceValueAt(column, i));
      if (!repeatsOnRow(values)) continue;
      const drawn = settleRow(
        group.map(({ name, column, gen, missed, firmness }, m) => ({
          value: values[m] ?? '',
          firmness,
          missed,
          keeps: column.pickAt?.(i) === undefined && !column.heldAt ? KEEP_NOTHING : KEEP_PICK,
          redraw: (attempt: number, keep: Keep): DrawnField => {
            const key = `${spec.name}.${name}#d${String(attempt)}`;
            const kept =
              keep === KEEP_NOTHING
                ? gen
                : keepingPick(gen, column.pickAt?.(i), column.heldAt?.(i));
            const value = resolveGenValueAt(kept, i, seed, key, locale, now, options);
            return { value, key, gen: kept };
          },
          refuse: (attempts: number) => distinctFuseError(spec.name, name, attempts),
        })),
      );
      group.forEach(({ name }, m) => {
        const again = drawn[m];
        if (again) redrawn.set(name, again);
      });
    }
    cachedRow = i;
    return redrawn;
  };

  const out = new Map(base);
  for (const { name, column, gen } of groups.flat()) {
    const settled = lazy(`${spec.name}.${name}`, (i) => {
      const again = settledRow(i).get(name);
      return again ? again.value : sequenceValueAt(column, i);
    });
    const { instantAt: dateOf } = column;
    const instantAt = (i: number): CellInstant => {
      const again = settledRow(i).get(name);
      return again
        ? resolveGenInstantAt(again.gen, i, seed, again.key, locale, now, options)
        : dateOf?.(i);
    };
    out.set(name, withGenItems(gen, dateOf ? { ...settled, instantAt } : settled));
  }
  return out;
}

/**
 * Env-level `<distinct>`: the wrapped scalar sequences must differ from each other within a row.
 * The same as in-sequence `<distinct>`, but the "fields" are separate top-level sequences (already
 * built). A member of any shape is redrawn by the in-memory engine's own function, on the same
 * stream, so the two engines settle a row alike. Replaces each member's registry entry with a
 * wrapped resolver sharing one per-row memo.
 */
function applyEnvDistinct(
  members: readonly GroupMember[],
  registry: Record<string, Sequence>,
): void {
  if (members.length < 2) return;
  let cachedRow = -1;
  // Each member drawn again on the cached row.
  let redrawn: readonly (DrawnCell | undefined)[] = [];
  const settledRow = (i: number): readonly (DrawnCell | undefined)[] => {
    if (i === cachedRow) return redrawn;
    // Undefined on a row the member's parent filtered out: nothing to settle there.
    const values = members.map(({ column }) => sequenceValueAt(column, i));
    redrawn = !repeatsOnRow(values)
      ? []
      : settleRow(
          members.map((member, m) => ({
            value: values[m] ?? '',
            firmness: member.firmnessAt(i),
            missed: member.missed,
            keeps: member.keepsAt(i),
            redraw: (attempt: number, keep: Keep) => member.redraw(i, `ed${String(attempt)}`, keep),
            refuse: (attempts: number) => envDistinctFuseError(member.name, attempts),
          })),
        );
    cachedRow = i;
    return redrawn;
  };

  members.forEach(({ name, column }, m) => {
    const settled = lazy(name, (i) => {
      const again = settledRow(i)[m];
      return again ? again.value : sequenceValueAt(column, i);
    });
    registry[name] = redrawnCells(column, settled, (i) => settledRow(i)[m]);
  });
}

/**
 * Engine 3 compound `uniq="true"`: keep each field's EXACT percentages and
 * verify the tuples are unique (arrangeExactUniq). A field that is not a text list
 * or walks it in order, and a `parent=`, are routed to the in-memory engine before the run
 * (`engine-route.ts`); the refusals here are the backstop for an engine asked for by name.
 */
function buildExactCompoundUniq(
  spec: SequenceSpec,
  count: number,
  seed: string,
  options: SequenceBuildOptions,
): Record<string, Sequence> {
  // A simple uniq draws WITHOUT REPLACEMENT over the whole column — state the
  // streaming engines cannot hold row by row. The router sends auto/disk mode
  // to the in-memory engine; this refusal is the backstop for a forced one.
  const drawn = uniqFields(spec);
  if (drawn.length === 0) {
    throw unsupported('uniq on a simple sequence (a whole-column draw)', spec.name);
  }
  if (spec.parent) throw unsupported('uniq combined with a parent', spec.name);

  const fields: ExactUniqField[] = drawn.map((f) => {
    if (f.gen.type !== 'text') {
      throw unsupported(
        `uniq field "${f.name}" of type "${f.gen.type}" (only text lists)`,
        spec.name,
      );
    }
    if (f.gen.attrs['order'] === 'sequential') {
      throw unsupported(`uniq field "${f.name}" with order="sequential"`, spec.name);
    }
    const values = distinctValues((f.gen.attrs['value'] ?? '').split(',').map((s) => s.trim()));
    if (values.length === 0) {
      throw unsupported(`uniq field "${f.name}" with an empty value list`, spec.name);
    }
    return {
      id: `${spec.name}.${f.name}`,
      values,
      weights: percentWeights(f.gen.attrs['percent'], values.length),
    };
  });
  /*
   * The same options the env-level groups get, and for the same three reasons.
   *
   * This used to be called with none, which meant a compound `uniq` quietly kept
   * the OLD carrier while every other uniq moved on: no fingerprint buckets, so
   * the tuples went through the text external sort rather than 13-byte records;
   * and no `onProgress`, so a run of it reported nothing at all and looked
   * hung. The ports pass both — this was the reference lagging its own ports,
   * not leading them.
   */
  const arranged = arrangeExactUniq(fields, count, seed, `"${spec.name}"`, {
    ...(options.uniqFingerprintBuckets !== undefined && options.uniqFingerprintBuckets > 1
      ? { fingerprintBuckets: options.uniqFingerprintBuckets }
      : {}),
    ...(options.onProgress !== undefined ? { onProgress: options.onProgress } : {}),
  });
  // Constants and literals beside the fields say the same on every row, whatever moved.
  for (const item of spec.items ?? []) {
    if (item.kind !== 'constant') continue;
    const id = `${spec.name}.${item.name}`;
    arranged[id] = lazy(id, () => item.text);
  }
  if (spec.items && composesOwnValue(spec.items)) {
    const text = spec.items.map((item) => (item.kind === 'text' ? item.text : '')).join('');
    arranged[spec.name] = lazy(spec.name, () => text);
  }
  return arranged;
}
