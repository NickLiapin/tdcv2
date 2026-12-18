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
import { categoryAt, deckForWholeRun, deckOf, percentWeights } from '../distribution/deck.js';
import { interpolate } from '../processor/interpolate.js';
import { evaluateIf } from '../expr/evaluate.js';
import { patternGenDraws, patternGenValue } from '../generators/pattern.js';
import {
  formatTimeseries,
  parseTimeseries,
  correlatedNoise,
  innovationRing,
  standardNormal,
  timeseriesHasNoise,
  timeseriesValueAt,
} from '../generators/timeseries.js';
import { parseAnomaly } from '../generators/anomaly.js';
import { permuteKey } from '../prng/permute.js';
import { seekableUniforms } from '../prng/seekable.js';
import { atRow, exactQuantileSweep, rowLinkedFileValue } from './stream-quantile.js';
import { anomalyFlagSequence, missingAnomalyMod, type RawAt } from './stream-anomaly.js';
import { buildMixSeq } from './stream-mix.js';
import { httpInputWindows, lazy, rememberLastRow, rememberRows } from './stream-lazy.js';
import { lazyFormula } from './formula.js';
import { computeRow } from './compute-sequence.js';
import { registerLazyLivedPool } from './group-pool.js';
import { withListItems } from './list-items.js';
import { withLazyInstants } from './stream-instants.js';
import { isDynamicTemplateGen, lazyDynamicTemplate } from './dynamic-template.js';
import { instantReader, isDateOffset, lazyDateOffset } from './date-offset.js';
import { parentRowFilter } from './assemble.js';
import { isRowLocalDerived, offsetSources } from './branch-derived.js';
import {
  DISTINCT_FUSE,
  distinctFuseError,
  distinctValues,
  envDistinctFuseError,
} from './stream-distinct-errors.js';
import { redrawUntilFresh, redrawUntilFreshAt } from './repeat-distinct.js';
import { poolRefName } from './pool.js';
import { poolGroupPicks } from './pool-member.js';
import { lazyPoolRefColumns } from './pool-ref.js';

import {
  patternGenForGen,
  sequentialIndex,
  walkedValueAt,
  type SequenceBuildOptions,
} from './build.js';
import { caseDataReader } from '../processor/interpolate.js';
import { dateAxis } from '../generators/date.js';
import { resolveGenAnomalyFlagTextAt, resolveGenValueAt } from './gen-resolve.js';
import { weightColumnOf } from '../generators/weighted.js';
import { joinPartsOpt, parseRepeat, repeatDeal, withoutRepeat } from './repeat.js';
import { paramOverrides } from './build.js';
import {
  denseDomain,
  domainOf,
  FULL_DOMAIN,
  wholeRunDomainOf,
  advertiseFields,
  type Domain,
  type ParentCapable,
} from './stream-domain.js';
import { listedColumn, streamListedValues, walkedColumn } from './stream-listed.js';

export type { Domain } from './stream-domain.js';
import {
  numberLengthChoicesOf,
  pinLength,
  weightedTemplatePack,
  wholeColumnPackBody,
} from './stream-weighted.js';
import { StreamUnsupportedError, unsupported } from './stream-errors.js';
import { refuseIfLazyImpossible, refuseIfWholeColumn } from './stream-refusals.js';

// Re-exported from its own module: `stream-refusals.ts` throws it too, and
// importing it back out of this file would close a cycle. Every existing
// importer still reads it from here.
export { StreamUnsupportedError } from './stream-errors.js';
import { arrangeExactUniq, type ExactUniqField } from './exact-uniq.js';
import { counterValueAt } from './stream-resolve.js';
import { buildComposedStream, composesOwnValue } from './composed.js';
import { sequenceValueAt } from './types.js';
import { caseCarriesPercent } from './switch-build.js';
import { genCarriesPercent, ifBranchKey } from './if-branch-key.js';
import type {
  CaseSpec,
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
  const options: SequenceBuildOptions = {
    ...baseOptions,
    total: count,
    valueAt: (name, row) => {
      const seq = registry[name];
      return seq ? sequenceValueAt(seq, row) : undefined;
    },
    hasColumn: (name) => registry[name] !== undefined,
    instantsOf: (name) => (registry[name] ? instantReader(registry[name]) : undefined),
  };
  // Columns some date offset measures from, which answer their instants row by row.
  const sources = offsetSources(specs);

  const specByName = new Map(specs.map((s) => [s.name, s]));

  // The same repair the in-memory engine applies, from the same function: a
  // `<distinct>` over pool references is settled by WHICH MEMBER the row took,
  // and a pick is seekable, so a row's group replays with no column anywhere.
  const picks = poolGroupPicks(envGroups, specs, registry, baseOptions.pools, seed, count);

  for (const spec of specs) {
    // A reference to a <pool>. The table was computed before the run, so only
    // the per-row PICK happens here — and it is seekable, so it costs the
    // streaming engines nothing. A reference under a parent needs the parent's
    // materialised column to know which rows exist at all, so that one goes to
    // the in-memory engine rather than being guessed at.
    const refPool = poolRefName(spec);
    if (refPool !== undefined) {
      if (spec.parent) throw unsupported('a pool reference with parent=', spec.name);
      // A `<uniq>` over references keeps its promise by REARRANGING the picks, and
      // an arrangement cannot be found a row at a time — it needs the whole column.
      // Materialising one here would spend the memory this engine exists to save,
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
      registry[spec.name] = lazyFormula(spec, registry);
      continue;
    }
    // A date measured from another one streams for the same reason: see `lazyDateOffset`.
    if (isDateOffset(spec)) {
      registry[spec.name] = lazyDateOffset(spec, registry, seed, locale);
      continue;
    }

    // An http column's `uniq` is a check of its answers, not an arrangement — see http-uniq.ts.
    if (spec.uniq && spec.gen?.type !== 'http') {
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
        registry,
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
        registry,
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
      const computeNode = spec.compute.node;
      const column = spec.name;
      registry[spec.name] = lazy(spec.name, (i) =>
        computeRow(column, computeNode, i, (fieldName) => {
          const seq = registry[fieldName];
          return seq ? sequenceValueAt(seq, i) : undefined;
        }),
      );
      continue;
    }

    const domain = uniqMember ? wholeRunDomainOf(spec, parents, count) : domainOf(spec, parents);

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
      const { sequence, fields: base } = buildComposedStream(spec.name, spec.items, (id, item) => {
        const built = build(id, item.gen, domain, seed, locale, now, options);
        // Only a named field has a name a `<switch on=…>` can give.
        if (item.kind === 'field' && built.parentCapable) fieldParents.set(id, built.parentCapable);
        return built.sequence;
      });
      const fields = spec.distinctGroups
        ? applyDistinct(spec, base, seed, locale, now, options)
        : base;
      for (const [fieldName, seq] of fields) registry[`${spec.name}.${fieldName}`] = seq;
      advertiseFields(spec, fieldParents, parents);
      if (composesOwnValue(spec.items)) registry[spec.name] = sequence;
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
    } else if (spec.gen && isDynamicTemplateGen(spec.gen)) {
      registry[spec.name] = lazyDynamicTemplate(spec, registry, domain, seed, locale, now, options);
    } else if (spec.gen) {
      const {
        sequence,
        parentCapable,
        flag: builtFlag,
      } = build(spec.name, spec.gen, domain, seed, locale, now, options);
      const listed = withListItems(spec, sequence);
      registry[spec.name] = withLazyInstants(
        spec,
        listed,
        sources,
        domain,
        seed,
        locale,
        now,
        options,
      );
      if (parentCapable) parents.set(spec.name, parentCapable);
      // A repeating gen builds its own label alongside the values; everything
      // else derives one separately.
      const flag =
        builtFlag ?? anomalyFlagSequence(spec.gen, seed, spec.name, domain, locale, now, options);
      if (flag) registry[flag.name] = flag.sequence;
    }
  }

  // Env-level `<distinct>`: after all members exist, wrap them with a per-row
  // repair so their values differ within a row (row-local, like in-sequence).
  for (const group of envGroups.distinct) {
    applyEnvDistinct(group, specByName, registry, seed, locale, now, options);
  }

  // Env-level `<uniq>`: the same, and for the same reason — every member has to
  // exist before the tuple can be looked at.
  for (const group of envGroups.uniq) {
    applyEnvUniq(group, specByName, registry, count, options);
  }
  for (const [name, seq] of Object.entries(registry)) registry[name] = rememberLastRow(seq);
  for (const [name, window] of httpInputWindows(specs)) {
    const seq = registry[name];
    if (seq) registry[name] = rememberRows(seq, window);
  }
  return registry;
}

/**
 * Conditional sequence: the FIRST branch whose `if` is truthy (or the fallback
 * branch with no `if`) produces the row's value; if none match, the value is
 * empty. Branch conditions are evaluated against the full registry at row `i`,
 * so they can read other sequences (e.g. `Gender.Male`). A branch keyed on one
 * value of a plain list draws over that value's rows; every other branch draws
 * over all rows, and the condition decides which branch's value is used. The
 * registry is captured by reference — fully populated by render time.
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
  // A branch with no subset of its own draws over the whole run, so inside a uniq
  // it is dealt whole-run over it.
  const fullDomain: Domain = wholeRun ? { popIndexAt: (i) => i, wholeRun: count } : FULL_DOMAIN;
  /*
   * A branch keyed on ONE value of a plain list takes that value's rows — the
   * subset `parent="G.Male"` names — and draws over them, numbered by their rank
   * in the subject's deck, as `materializeConditional` numbers them. A share in
   * any other branch needs the branch's rows counted in row order, which no
   * engine can do a row at a time: refused, and the router sends it to memory.
   */
  const domainOf = (k: number, b: CondBranch): Domain => {
    if (isRowLocalDerived(b.gen)) return fullDomain;
    const key = spec.parent
      ? undefined
      : ifBranchKey(
          branches,
          k,
          (n) => parents.get(n)?.values,
          (n) => registry[n] !== undefined,
        );
    const subject = key ? parents.get(key.on) : undefined;
    if (key && subject) {
      const popIndexAt = (i: number): number | undefined => subject.childRankAt(i, key.key);
      if (!wholeRun) return { popIndexAt };
      const dense = subject.denseOf?.(key.key);
      if (dense === undefined) {
        throw unsupported(
          `a <uniq> member whose if= branch tests "${key.on}", whose rows cannot be numbered a row at a time`,
          name,
        );
      }
      return denseDomain(popIndexAt, dense);
    }
    if (genCarriesPercent(b.gen)) {
      const branch =
        b.cond === undefined ? 'the branch with no if=' : `the if= branch if="${b.cond}"`;
      throw unsupported(`a percentage inside ${branch}`, name);
    }
    return fullDomain;
  };
  const built = branches.map((b, k) => {
    const streamId = `${name}#if${String(k)}`;
    const domain = domainOf(k, b);
    const { sequence, flag } = build(streamId, b.gen, domain, seed, locale, now, options);
    const flagName = (b.gen.attrs['anomaly_flag'] ?? '').trim();
    return {
      cond: b.cond,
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

  // `parent=` is asked first, as `materializeConditional` asks it: outside the
  // parent's rows no branch fires, and the constants are empty too.
  const keep = parentRowFilter(spec, registry);
  /** The branch that produces row `i`, or undefined when none matched. */
  const winnerAt = (i: number): (typeof built)[number] | undefined =>
    keep && !keep(i)
      ? undefined
      : built.find((b) => b.cond === undefined || evaluateIf(b.cond, registry, i));

  const sequence = lazy(name, (i) => {
    const w = winnerAt(i);
    return w ? sequenceValueAt(w.seq, i) : undefined;
  });

  // One column per distinct `anomaly_flag` name; branches sharing a name share
  // the column. See `materializeConditional` in build.ts for the masking rule —
  // the two engines answer this the same way or the flag is worthless.
  const flagNames = [...new Set(built.map((b) => b.flagName).filter((n) => n !== ''))];
  const flags = flagNames.map((flagName) => ({
    name: flagName,
    sequence: lazy(flagName, (i) => {
      const w = winnerAt(i);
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
 * Switch sequence (streaming): look the subject sequence's per-row value up in
 * the entries' keys — the FIRST matching entry's value-producer resolves the
 * row; no match → the `<default>` producer, else empty. Each entry is a
 * seekable case resolver over the full domain, so lookups stay O(1). The
 * subject is read from the registry lazily (populated by resolve time).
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
  const fullDomain: Domain = wholeRun ? { popIndexAt: (i) => i, wholeRun: count } : FULL_DOMAIN;
  const subjectParent = parents.get(switchSpec.on);

  /*
   * A branch draws over THE ROWS THAT CHOSE IT, not over the whole run.
   *
   * Every entry used to get `fullDomain`, which made a `<mix percent="20,80">`
   * inside `<case is="Male">` apportion its 20% over ALL the rows — the ones
   * that landed on female rows were then discarded. Measured on 10 rows split
   * 5/5: the branch produced exactly 2 specials over the wrong denominator, and
   * 0, 1 or 2 survived; every fourth run had none while the config asked for one
   * man in five.
   *
   * The subset was never out of reach here. `ParentCapable` already answers both
   * questions a branch needs, and `domainOf` uses them for `parent="Gender.Male"`
   * today — the branch of a `<switch on="Gender">` keyed `Male` wants the very
   * same domain. `buildMixSeq` promises "exact sub-percentages nest to any
   * depth" through this same bijection; the switch simply was not asking.
   */
  const branchDomain = (keys: readonly string[]): Domain | undefined => {
    // One key only. A multi-key entry (`US|CA|MX`) is the union of subsets, and
    // ranks across a union do not compose from the per-value ranks — the
    // interleaving is what decides them. Refused below rather than approximated.
    if (keys.length !== 1) return undefined;
    const key = keys[0];
    if (key === undefined || !subjectParent?.hasValue(key)) return undefined;
    const popIndexAt = (i: number): number | undefined => subjectParent.childRankAt(i, key);
    if (!wholeRun) return { popIndexAt };
    // Inside a uniq the branch is dealt whole-run over its rows, numbered densely.
    const dense = subjectParent.denseOf?.(key);
    if (dense === undefined) {
      throw unsupported(
        `a <uniq> member switched on "${switchSpec.on}", whose rows cannot be numbered a row at a time`,
        name,
      );
    }
    return denseDomain(popIndexAt, dense);
  };

  /** Does this branch declare a share that the domain has to be right for? */
  const carriesPercent = (c: CaseSpec | undefined): boolean =>
    (c?.parts ?? []).some(
      (part) =>
        (part.kind === 'mix' && (part.mixSpec.attrs['percent'] ?? '').trim() !== '') ||
        (part.kind === 'gen' && (part.gen.attrs['percent'] ?? '').trim() !== ''),
    );

  const built = switchSpec.entries.map((e, k) => {
    const domain = branchDomain(e.keys);
    if (domain === undefined && carriesPercent(e.value)) {
      // Cannot be resolved lazily over the right subset, and resolving it over
      // the wrong one is what this change exists to stop. Refuse, and the run
      // falls back to the in-memory engine, which can.
      throw unsupported(
        `a percentage inside <case is="${e.keys.join('|')}"> of <switch on="${switchSpec.on}">`,
        name,
      );
    }
    return {
      keys: e.keys,
      resolve: buildCaseResolver(
        e.value,
        `${name}#sw${String(k)}`,
        domain ?? fullDomain,
        seed,
        locale,
        now,
        options,
      ),
    };
  });

  if (carriesPercent(switchSpec.fallback)) {
    // <default> holds the rows no entry matched — a complement, which
    // ParentCapable does not enumerate. Same refusal, same fallback.
    throw unsupported(`a percentage inside <default> of <switch on="${switchSpec.on}">`, name);
  }
  const fallback = switchSpec.fallback
    ? buildCaseResolver(
        switchSpec.fallback,
        `${name}#swdef`,
        fullDomain,
        seed,
        locale,
        now,
        options,
      )
    : undefined;
  return lazy(name, (i) => {
    const subject = registry[switchSpec.on];
    const key = subject ? (sequenceValueAt(subject, i) ?? '') : '';
    for (const e of built) {
      if (e.keys.includes(key)) return e.resolve(i);
    }
    return fallback ? fallback(i) : undefined;
  });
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
  const raw: { at?: RawAt } = {};
  const result = buildValueSequence(streamId, gen, domain, seed, locale, now, options, raw);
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
  const { popIndexAt } = domain;

  // What the lazy path cannot answer a row at a time, refused while the column
  // is built so engine 3's catch can turn it into a fallback. See
  // `stream-refusals.ts`, which holds the reasoning and the rest of the group.
  refuseIfLazyImpossible(gen, streamId);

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
   * With `repeat=` the body is not built over the column: each element is drawn off the
   * row's own `#e{k}` stream below, as on any other generator pack. Taking this road with
   * it dropped the attribute without a word — one value a row, where engine 1 printed the list.
   */
  const packBody = genRepeat ? undefined : wholeColumnPackBody(gen, options.packs, locale);
  if (packBody) {
    const total = options.total ?? 0;
    const inner = buildLazyRegistry(packBody.sequences, total, `${seed}|${streamId}`, locale, now, {
      ...options,
      overrides: paramOverrides(gen.attrs),
    });
    return {
      sequence: wrapLazy((i) =>
        atRow(popIndexAt(i), (r) => interpolate(packBody.output, packBody.inject, r, inner)),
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
    return {
      sequence: wrapLazy((i) => {
        const r = popIndexAt(i);
        if (r === undefined) return undefined;
        // An OPEN axis has no size and never wraps.
        return axis.size === undefined ? axis.at(r) : axis.at(sequentialIndex(axis.size, r, cycle));
      }),
    };
  }

  // `read="quantile" sample="exact"`: the row's stratum is dealt from the column's
  // deck, which the generic per-row path has no key for. See `stream-quantile.ts`.
  const sweep = exactQuantileSweep(gen, options.dataSources ?? {}, seed, streamId);
  if (sweep) {
    return { sequence: wrapLazy((i) => atRow(popIndexAt(i), sweep)) };
  }

  // Row-linked file field (`row="K"`): the card's row is re-derived from a
  // seekable stream keyed by the LINK, so every field sharing it lands on the
  // same CSV row. See `stream-quantile.ts` for the resolver.
  const linked =
    weightColumn === undefined
      ? rowLinkedFileValue(gen, options.dataSources ?? {}, seed)
      : undefined;
  if (linked) {
    return { sequence: wrapLazy((i) => atRow(popIndexAt(i), () => linked(i))) };
  }

  if (gen.type === 'increment' || gen.type === 'decrement') {
    const start = gen.attrs['value'] === undefined ? 0 : Number(gen.attrs['value']);
    const step = gen.attrs['step'] === undefined ? 1 : Number(gen.attrs['step']);
    const kind = gen.type;
    return {
      sequence: wrapLazy((i) => {
        const r = popIndexAt(i);
        return r === undefined ? undefined : String(counterValueAt(kind, start, step, r));
      }),
    };
  }

  if (gen.type === 'timeseries') {
    // Index-dependent: the value is read at the ROW, not at the population index
    // a subset hands out — the time axis is the run's, so a `<mix>` case or a
    // `parent=` child continues the same wave. The noise draw is seekable per
    // row on a dedicated stream.
    const spec = parseTimeseries(gen.attrs);
    const noisy = timeseriesHasNoise(spec);
    // The window's draws, kept in a ring: forward is one draw a row, a jump refills
    // it. Same SUM as the in-memory engine either way, term for term.
    const innovations = innovationRing((row) => {
      const [u1 = 0.5, u2 = 0.5] = seekableUniforms(seed, `${streamId}:ts`, row, 2);
      return standardNormal(u1, u2);
    });
    return {
      sequence: wrapLazy((i) => {
        const r = popIndexAt(i);
        if (r === undefined) return undefined;
        const z = noisy ? correlatedNoise(spec, i, (k) => innovations(i, k)) : 0;
        return formatTimeseries(timeseriesValueAt(spec, i, z), spec.decimals);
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
        const r = popIndexAt(i);
        if (r === undefined) return undefined;
        const u = draws ? (seekableUniforms(seed, `${streamId}:pat`, i, 1)[0] ?? 0.5) : 0;
        return patternGenValue(pg, i / denom, u);
      }),
    };
  }

  const listed = streamListedValues(gen, weightColumn, weightedPack, options, locale);
  if (listed) {
    return listedColumn(streamId, listed, genRepeat, popIndexAt, seed, mod ?? undefined, wrapLazy, {
      wholeRun: domain.wholeRun,
      ...(domain === FULL_DOMAIN ? { runCount: options.total } : {}),
      gen,
    });
  }

  // `length="2,10-12" percent="85,15"`: the LENGTH GROUP is dealt from a deck on
  // `#lenpct` at the row's population index; the digits still come from the row's
  // own seekable draw, through the per-row builder handed a spec pinned to that
  // one group. The in-memory engine deals it the same way (`numberLengthValues`).
  // With `repeat=` each element is drawn on its own stream below, as for any number. Taken
  // here, the attribute rode into the one-row build of the digits, and every element of a
  // row came out of the one length group the row was dealt.
  const lengthChoices = genRepeat ? undefined : numberLengthChoicesOf(gen);
  if (lengthChoices && lengthChoices.length > 1) {
    const weights = percentWeights(gen.attrs['percent'], lengthChoices.length);
    const deck =
      domain.wholeRun !== undefined
        ? deckForWholeRun(domain.wholeRun, weights, seed, `${streamId}#lenpct`)
        : deckOf(weights, permuteKey(seed, `${streamId}#lenpct`));
    return {
      sequence: wrapLazy((i) => {
        const r = popIndexAt(i);
        const group = r === undefined ? undefined : lengthChoices[categoryAt(deck, r)];
        if (!group) return undefined;
        return resolveGenValueAt(pinLength(gen, group), i, seed, streamId, locale, now, options);
      }),
    };
  }

  // Independent generator: draw per active row, reusing the existing generator.
  if (genRepeat) {
    // Each element gets its own seekable sub-stream, so the row still resolves
    // alone. `repeat` is stripped from the spec handed down — otherwise the
    // per-row builder would apply it a second time.
    const single = withoutRepeat(gen);
    const deal = repeatDeal(genRepeat, seed, streamId);
    const perElement = <T>(i: number, read: (k: number) => T): T[] | undefined => {
      const r = popIndexAt(i);
      if (r === undefined) return undefined;
      const out: T[] = [];
      for (let k = 0; k < deal.at(r).keep; k++) out.push(read(k));
      return out;
    };
    const flagName = gen.attrs['anomaly_flag'];
    // A drawn generator has no pool to draw down, so `distinct` is rejection
    // sampling on fresh sub-streams — the same ids the memory engine uses, so
    // the two agree value for value.
    const drawAt = (i: number, k: number, suffix: string): string =>
      resolveGenValueAt(
        single,
        i,
        seed,
        `${streamId}#e${String(k)}${suffix}`,
        locale,
        now,
        options,
      );
    const sequence = lazy(streamId, (i) => {
      const seen: string[] = [];
      return joinPartsOpt(
        perElement(i, (k) => {
          const value = genRepeat.distinct
            ? redrawUntilFresh(seen, gen.type, (suffix) => drawAt(i, k, suffix))
            : drawAt(i, k, '');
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
          return perElement(i, (k) => {
            let suffix = '';
            if (genRepeat.distinct) {
              const won = redrawUntilFreshAt(seen, gen.type, (s) => drawAt(i, k, s));
              seen.push(won.value);
              suffix = won.suffix;
            }
            return resolveGenAnomalyFlagTextAt(
              single,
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
  return {
    sequence: lazy(streamId, (i) => {
      const r = popIndexAt(i);
      return r === undefined
        ? undefined
        : resolveGenValueAt(gen, i, seed, streamId, locale, now, options);
    }),
  };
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
): (i: number) => string {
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
      return nestedSwitchResolver(
        part.switchSpec,
        `${streamId}#p${String(p)}`,
        caseDomain,
        seed,
        locale,
        now,
        options,
      );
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
    return (i) => sequenceValueAt(sub, i) ?? '';
  });
  return (i) => partResolvers.map((r) => r(i)).join('');
}

/**
 * A `<switch>` written inside a `<case>` — the nested form.
 *
 * Every branch resolves over the SAME domain as the case it sits in. A branch's
 * own rows are an intersection of two partitions — the enclosing branch's, and
 * the inner subject's — and there is no O(1) rank inside an intersection, which
 * is what an exact share would need. So a nested branch that declares one is
 * refused here and the router sends the config to the in-memory engine, which
 * numbers the rows it has in hand. A branch that declares no share needs no
 * rank: the row decides which branch answers, and both engines read the same
 * row.
 */
function nestedSwitchResolver(
  switchSpec: SwitchSpec,
  streamId: string,
  caseDomain: Domain,
  seed: string,
  locale: string,
  now: number,
  options: SequenceBuildOptions,
): (i: number) => string {
  const refuse = (where: string): never => {
    throw unsupported(
      `a percentage inside ${where} of a nested <switch on="${switchSpec.on}">`,
      streamId,
    );
  };
  const entries = switchSpec.entries.map((e, k) => {
    if (caseCarriesPercent(e.value)) refuse(`<case is="${e.keys.join('|')}">`);
    return {
      keys: e.keys,
      resolve: buildCaseResolver(
        e.value,
        `${streamId}#sw${String(k)}`,
        caseDomain,
        seed,
        locale,
        now,
        options,
      ),
    };
  });
  if (switchSpec.fallback && caseCarriesPercent(switchSpec.fallback)) refuse('<default>');
  const fallback = switchSpec.fallback
    ? buildCaseResolver(
        switchSpec.fallback,
        `${streamId}#swdef`,
        caseDomain,
        seed,
        locale,
        now,
        options,
      )
    : undefined;

  return (i) => {
    const key = options.valueAt?.(switchSpec.on, i) ?? '';
    const hit = entries.find((e) => e.keys.includes(key));
    if (hit) return hit.resolve(i);
    return fallback ? fallback(i) : '';
  };
}

/**
 * In-sequence `<distinct>`: within a row, the fields of a group must all differ.
 * Row-local — no cross-row coordination — so it's a per-row repair over the
 * base resolvers. For each group (declaration order), a field whose value
 * collides with an already-accepted one in the group is redrawn from its own
 * gen (a fresh per-row seekable draw with a bumped key) until it differs.
 * Ungrouped fields keep their base resolver. A shared 1-row memo means the
 * repair runs once per row even though each field reads through it.
 */
function applyDistinct(
  spec: SequenceSpec,
  base: Map<string, Sequence>,
  seed: string,
  locale: string,
  now: number,
  options: SequenceBuildOptions,
): Map<string, Sequence> {
  const groups = (spec.distinctGroups ?? [])
    .map((g) => g.filter((f) => base.has(f)))
    .filter((g) => g.length >= 2);
  if (groups.length === 0) return base;

  const genByField = new Map<string, GenSpec>();
  for (const f of spec.gens ?? []) genByField.set(f.name, f.gen);

  let cachedRow = -1;
  let cached = new Map<string, string | undefined>();
  const repairedRow = (i: number): Map<string, string | undefined> => {
    if (i === cachedRow) return cached;
    const values = new Map<string, string | undefined>();
    for (const [name, seq] of base) values.set(name, sequenceValueAt(seq, i));
    for (const group of groups) {
      const seen = new Set<string>();
      for (const fieldName of group) {
        let value = values.get(fieldName);
        if (value === undefined) continue; // inactive row (parent-filtered)
        let attempt = 0;
        while (seen.has(value)) {
          attempt += 1;
          if (attempt > DISTINCT_FUSE) throw distinctFuseError(spec.name, fieldName);
          const gen = genByField.get(fieldName);
          const key = `${spec.name}.${fieldName}#d${String(attempt)}`;
          value = gen ? resolveGenValueAt(gen, i, seed, key, locale, now, options) : value;
        }
        values.set(fieldName, value);
        seen.add(value);
      }
    }
    cachedRow = i;
    cached = values;
    return values;
  };

  const out = new Map(base);
  for (const fieldName of new Set(groups.flat())) {
    const id = `${spec.name}.${fieldName}`;
    out.set(
      fieldName,
      lazy(id, (i) => repairedRow(i).get(fieldName)),
    );
  }
  return out;
}

/**
 * Env-level `<distinct>`: the wrapped scalar sequences must differ from each
 * other within a row. Same per-row repair as in-sequence `<distinct>`, but the
 * "fields" are separate top-level sequences (already built). Members must be
 * simple sequences (a redraw needs a single gen); `<mix>` members stay on
 * the in-memory engine. Replaces each member's registry entry with a wrapped
 * resolver sharing one per-row memo.
 */
function applyEnvDistinct(
  group: readonly string[],
  specByName: Map<string, SequenceSpec>,
  registry: Record<string, Sequence>,
  seed: string,
  locale: string,
  now: number,
  options: SequenceBuildOptions,
): void {
  const members = group.filter((name) => registry[name] !== undefined && specByName.has(name));
  if (members.length < 2) return;

  const base = new Map<string, Sequence>();
  const genByName = new Map<string, GenSpec>();
  for (const name of members) {
    const spec = specByName.get(name);
    if (spec?.mixSpec) throw unsupported(`<distinct> member "${name}" is a <mix>`, name);
    if (spec?.switchSpec) throw unsupported(`<distinct> member "${name}" is a <switch>`, name);
    if (!spec?.gen)
      throw unsupported(`<distinct> member "${name}" (must be a simple sequence)`, name);
    const seq = registry[name];
    if (seq) base.set(name, seq);
    genByName.set(name, spec.gen);
  }

  let cachedRow = -1;
  let cached = new Map<string, string | undefined>();
  const repairedRow = (i: number): Map<string, string | undefined> => {
    if (i === cachedRow) return cached;
    const values = new Map<string, string | undefined>();
    for (const name of members) {
      const b = base.get(name);
      values.set(name, b ? sequenceValueAt(b, i) : undefined);
    }
    const seen = new Set<string>();
    for (const name of members) {
      let value = values.get(name);
      if (value === undefined) continue; // inactive (parent-filtered) row
      let attempt = 0;
      while (seen.has(value)) {
        attempt += 1;
        if (attempt > DISTINCT_FUSE) throw envDistinctFuseError(name);
        const gen = genByName.get(name);
        const key = `${name}#ed${String(attempt)}`;
        value = gen ? resolveGenValueAt(gen, i, seed, key, locale, now, options) : value;
      }
      values.set(name, value);
      seen.add(value);
    }
    cachedRow = i;
    cached = values;
    return values;
  };

  for (const name of members) {
    registry[name] = lazy(name, (i) => repairedRow(i).get(name));
  }
}

/**
 * Engine 3 compound `uniq="true"`: keep each field's EXACT percentages and
 * verify the tuples are unique (arrangeExactUniq). Parented / non-text uniq
 * still throws `unsupported` → the caller falls back to the in-memory engine.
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
  if (!spec.gens) throw unsupported('uniq on a simple sequence (a whole-column draw)', spec.name);
  if (spec.parent) throw unsupported('uniq combined with a parent', spec.name);

  const fields: ExactUniqField[] = spec.gens.map((f) => {
    if (f.gen.type !== 'text') {
      throw unsupported(
        `uniq field "${f.name}" of type "${f.gen.type}" (only text lists)`,
        spec.name,
      );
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
  return arrangeExactUniq(fields, count, seed, `"${spec.name}"`, {
    ...(options.uniqFingerprintBuckets !== undefined && options.uniqFingerprintBuckets > 1
      ? { fingerprintBuckets: options.uniqFingerprintBuckets }
      : {}),
    ...(options.onProgress !== undefined ? { onProgress: options.onProgress } : {}),
  });
}
