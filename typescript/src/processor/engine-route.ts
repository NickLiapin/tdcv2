/**
 * Which engine runs a config, and why.
 *
 * The router behind `mode="disk"` — the default — and the reason it gives for
 * its choice, which `check` prints and a run repeats when an engine asked for by
 * name hands the config to another. Kept apart from the renderer that consults
 * it: the reasons are read by people, and the rules are the part every
 * implementation has to agree on.
 */

import { resolvePackAddress } from '../data-pack/index.js';
import type { PackEntry } from '../data-pack/index.js';
import { advancedRegexHasWeightedChoice } from '../generators/advanced-regex.js';
import { uniqFields, uniqNeedsColumn } from '../sequence/composed.js';
import type { CaseSpec, GenSpec, SequenceSpec, SwitchSpec } from '../sequence/index.js';
import { poolRefName } from '../sequence/pool.js';
import { isDynamicTemplateValue } from '../validator/known.js';

import type { AttrMap } from './attrs.js';
import type { EngineId, EngineSelection } from './render.js';

/**
 * The engine a run uses, and why — for `check`, and for the note a run prints
 * when an engine asked for by name hands the config to another.
 */
export interface EngineChoice {
  readonly engine: EngineId;
  readonly why: string;
  /** Engine 3 was asked for and engine 1 runs the config instead. */
  readonly downgraded?: boolean;
}

/** The packs a run can draw from, and the language an address without one is read in. */
export interface KnownPacks {
  readonly packs?: ReadonlyMap<string, PackEntry> | undefined;
  readonly locale: string;
}

/** How each engine is named next to its number. */
export const ENGINE_LABELS: Readonly<Record<EngineId, string>> = {
  1: 'in memory',
  2: 'streaming',
  3: 'exact, on disk',
};

/** Resolve a selection to a concrete engine, routing `disk` mode by config. */
export function resolveRenderEngine(
  selection: EngineSelection,
  specs: readonly SequenceSpec[],
  envUniqGroups: readonly (readonly string[])[],
  known?: KnownPacks,
): EngineId {
  return explainRenderEngine(selection, specs, envUniqGroups, known).engine;
}

/**
 * The engine a selection resolves to, and the reason in words.
 *
 * Engine 3 asked for by name runs a config the disk route sends to engine 1 on
 * engine 1, and says so. It always did that, silently, at the last moment — the
 * lazy build refused and the in-memory engine took over — which left nothing
 * for `check` to report and, past the row count where a run splits itself into
 * threads, handed each worker a refusal it had no way to take over from: three
 * of the five implementations exited 1 there. Deciding it here, before the run,
 * is the same answer every implementation can give.
 */
export function explainRenderEngine(
  selection: EngineSelection,
  specs: readonly SequenceSpec[],
  envUniqGroups: readonly (readonly string[])[],
  known?: KnownPacks,
): EngineChoice {
  if ('forced' in selection) {
    if (selection.forced === 3) {
      const disk = diskRoute(specs, envUniqGroups, known);
      if (disk.engine === 1) return { ...disk, downgraded: true };
    }
    return {
      engine: selection.forced,
      why: selection.why ?? `engine ${String(selection.forced)} was asked for`,
    };
  }
  if (selection.mode === 'memory') return { engine: 1, why: selection.why ?? 'mode="memory"' };
  return diskRoute(specs, envUniqGroups, known);
}

/** One line for `check`: the engine, its name, and the reason. */
export function describeEngineChoice(choice: EngineChoice): string {
  const engine = `engine ${String(choice.engine)} (${ENGINE_LABELS[choice.engine]})`;
  return choice.downgraded === true
    ? `runs on ${engine}, not engine 3: ${choice.why}`
    : `runs on ${engine}: ${choice.why}`;
}

/** `mode="disk"`, the default: the fastest engine the config allows, and why. */
function diskRoute(
  specs: readonly SequenceSpec[],
  envUniqGroups: readonly (readonly string[])[],
  known: KnownPacks | undefined,
): EngineChoice {
  const memory = (why: string): EngineChoice => ({ engine: 1, why });
  // A template `value` that interpolates a field (`common.vehicle.model.${{Brand}}`)
  // resolves its address per row from the sibling registry — neither the lazy
  // (Engine 2) nor the on-disk (Engine 3) path can do that, only the in-memory
  // engine. Route disk mode there. (An explicitly forced engine above is honoured
  // and will error clearly if it can't resolve the address.)
  const dynamic = dynamicTemplateOwner(specs);
  if (dynamic !== undefined) return memory(`"${dynamic}" picks its pack per row`);
  // `weight=` + `row=` draws a linked CSV row to an exact weighted quota — the
  // in-memory engine does it; the streaming engines can't weight a per-card row
  // draw without the global total, so route it to Engine 1 too.
  const weightedRow = genAnywhere(specs, linksWeightedRow);
  if (weightedRow !== undefined) {
    return memory(`"${weightedRow}" draws a weighted row of a file (weight= with row=)`);
  }
  /*
   * A pack generator that declares a share used to be routed to Engine 1, and
   * for a real reason: resolved a row at a time the quota was computed over a
   * single row and every row went to the largest share, silently.
   *
   * The streaming builder plans such a body over the COLUMN now, so the reason
   * is gone — and keeping the routing rule after the refusal went was worse than
   * doing nothing, because the config still landed on the engine that holds the
   * whole table. Measured on a 5,000,000-row `hu.person.male.fullName` column:
   * Engine 1 wanted 2 GB and died under a 512 MB cap, while the streaming path
   * finished the same run inside 512 MB.
   *
   * One shape still belongs here: a body that declares such a share AND carries
   * its own `<valid>`. It used to be left to the streaming builder's refusal,
   * which came at the first row, after every fallback had been passed: the run
   * stopped on a config the in-memory engine renders.
   */
  const rejecting = genAnywhere(specs, (gen) => rejectsAndApportions(gen, known));
  if (rejecting !== undefined) {
    return memory(`"${rejecting}" uses a pack that keeps a share and rejects values (<valid>)`);
  }
  // `uniq="true"` on a simple sequence draws WITHOUT REPLACEMENT — the pool
  // and the taken-set span the whole column, which the streaming engines
  // cannot hold row by row. The in-memory engine does it.
  const uniq = memoryUniq(specs);
  if (uniq !== undefined) return memory(uniq);
  const pooled = pooledUniqGroup(specs, envUniqGroups);
  if (pooled !== undefined) return memory(pooled);
  // A `type="http"` column streams: the session fetches it batch by batch as the
  // rows are written, so it stays out of this list — the column is never held whole.
  // A column derived from another column — running, stat, a date offset, a
  // formula. The streaming builder refuses each by name; deciding it here is
  // what keeps that refusal from reaching a parallel worker, which has no
  // fallback. See `specsUseDerivedColumn` for what this cost before.
  const derived = derivedColumn(specs);
  if (derived !== undefined) return memory(derived);
  // A weighted choice inside an advanced_regex — `(?%{70:RU;30:US})` — is a quota over the
  // rows that REACH it, and which rows those are is known only as the pattern is walked. No
  // engine builds that a row at a time. It used to be routed to engine 3, whose lazy build
  // refused it and handed the run to the in-memory engine every time: `check` named an engine
  // that never ran, and under `--jobs` the refusal reached workers that had nowhere to fall
  // back to — Python, Java and C# exited 1 on a config that ran fine on one thread (#67).
  const weightedChoice = genAnywhere(specs, hasWeightedChoice);
  if (weightedChoice !== undefined) {
    return memory(`"${weightedChoice}" has a weighted choice in advanced_regex`);
  }
  // disk mode: the fastest engine the config allows.
  const exact = exactEngineReason(specs, envUniqGroups);
  if (exact !== undefined) return { engine: 3, why: exact };
  return { engine: 2, why: 'every column can be built one row at a time' };
}

/**
 * True if any sequence is a column DERIVED from another column.
 *
 * `running`, `stat` and a date offset are built in declaration order out of
 * columns that already exist, and the streaming builder refuses each by name.
 *
 * `formula` is NOT in this list, and the difference is the whole point: it reads
 * only its OWN row, so it streams — see the formula case in `stream-build.ts`.
 * `running` needs every row before this one and `stat` needs every row at all,
 * which is not a gap in the streaming builder but what those two constructs
 * mean. A date offset needs only its own row too and could join `formula` once
 * its instant-column bookkeeping is taught to resolve lazily. Before this existed the refusal was left to the build,
 * which worked single-threaded — the auto-routed disk mode caught it and fell
 * back to the in-memory engine — and then died above the row count where the
 * run goes parallel, because each worker gets a FORCED streaming engine with
 * nowhere to fall back to. The message it printed was the worst part: "run
 * without a forced streaming engine", to a user who had forced nothing.
 *
 * Measured on 0.2.1, before this line: a 200,000-row config with `running`,
 * with `stat`, with `<gen type="date" of=…>`, and with `formula` all produced a
 * full file at 5,000 rows and exited 1 at 200,000. Three of those four are
 * SHIPPED features.
 *
 * So the decision moves here, where it is static and both paths see the same
 * answer.
 */
export function specsUseDerivedColumn(specs: readonly SequenceSpec[]): boolean {
  return derivedColumn(specs) !== undefined;
}

/** The first column derived from other rows, said in words; undefined when none is. */
function derivedColumn(specs: readonly SequenceSpec[]): string | undefined {
  const running = genOwner(specs, (g) => g.type === 'running');
  if (running !== undefined) return `"${running}" adds up the rows before it`;
  const stat = genOwner(specs, (g) => g.type === 'stat');
  if (stat !== undefined) return `"${stat}" is computed over every row`;
  return undefined;
}

/** The name of the first sequence holding a `<gen>` (simple or compound field) that satisfies `pred`. */
function genOwner(
  specs: readonly SequenceSpec[],
  pred: (gen: { readonly type: string; readonly attrs: AttrMap }) => boolean,
): string | undefined {
  const check = (gen: { readonly type: string; readonly attrs: AttrMap } | undefined): boolean =>
    gen !== undefined && pred(gen);
  return specs.find((s) => check(s.gen) || (s.gens ?? []).some((f) => check(f.gen)))?.name;
}

/**
 * The first sequence holding a `<gen>` that satisfies `pred`, wherever in it the `<gen>` is
 * written: its own gen, a compound's fields and parts, an `if=` branch, and every case of a
 * `<mix>` or a `<switch>` at any depth.
 *
 * Every place, because every place is built the same way — the lazy builder refuses the
 * generator wherever it meets it. Checking only the column's own gen and a compound's fields
 * left a weighted choice inside a `<mix>` case routed to engine 2, where it failed under
 * `--jobs` exactly as the top-level one did.
 */
function genAnywhere(
  specs: readonly SequenceSpec[],
  pred: (gen: GenSpec) => boolean,
): string | undefined {
  const holds = (gen: GenSpec | undefined): boolean => gen !== undefined && pred(gen);
  const inSwitch = (sw: SwitchSpec): boolean =>
    sw.entries.some((entry) => inCase(entry.value)) || inCase(sw.fallback);
  const inCase = (body: CaseSpec | undefined): boolean =>
    (body?.parts ?? []).some((part) => {
      if (part.kind === 'gen') return holds(part.gen);
      if (part.kind === 'mix') return part.mixSpec.cases.some(inCase);
      if (part.kind === 'switch') return inSwitch(part.switchSpec);
      return false;
    });
  return specs.find(
    (spec) =>
      holds(spec.gen) ||
      (spec.gens ?? []).some((field) => holds(field.gen)) ||
      (spec.items ?? []).some((item) => 'gen' in item && holds(item.gen)) ||
      (spec.conditional ?? []).some((branch) => holds(branch.gen)) ||
      (spec.mixSpec?.cases ?? []).some(inCase) ||
      (spec.switchSpec !== undefined && inSwitch(spec.switchSpec)),
  )?.name;
}

/** A weighted choice in an advanced_regex. */
function hasWeightedChoice(gen: GenSpec): boolean {
  return gen.type === 'advanced_regex' && advancedRegexHasWeightedChoice(gen.attrs['value'] ?? '');
}

/**
 * A pack whose body both rejects values with a `<valid>` of its own and has a share to keep. The
 * share is planned over the whole column and a rejected row is drawn again after it, and that
 * order has no form a row at a time.
 */
function rejectsAndApportions(gen: GenSpec, known: KnownPacks | undefined): boolean {
  if (gen.type !== 'template' || known?.packs === undefined) return false;
  const path = gen.attrs['value'] ?? '';
  if (isDynamicTemplateValue(path)) return false;
  const address = resolvePackAddress(path, gen.attrs['local'] ?? known.locale, known.packs);
  const entry = known.packs.get(address);
  return (
    entry?.needsWholeColumn === true &&
    entry.generator?.kind === 'composed' &&
    entry.generator.validate !== undefined
  );
}

/**
 * A compound FIELD whose `<gen type="template">` interpolates a field. A whole column of that
 * shape streams — each row resolves its own address and draws keyed by the row — but a field
 * of a compound is built with its record, on the in-memory engine's path.
 */
function dynamicTemplateOwner(specs: readonly SequenceSpec[]): string | undefined {
  const dynamic = (g: { readonly type: string; readonly attrs: AttrMap }): boolean =>
    g.type === 'template' && isDynamicTemplateValue(g.attrs['value'] ?? '');
  return specs.find((s) => (s.gens ?? []).some((f) => dynamic(f.gen)))?.name;
}

/**
 * Any `uniq="true"` the exact engine cannot lay out, in words.
 *
 * A single drawn value — alone or with literals glued to it — is taken from a pool without
 * replacement, and the pool and the taken-set span the whole column. A compound is laid out on
 * disk from its lists of values, so a field that is not a `text` list and a compound under a
 * `parent=` have nothing to lay out from. Both used to be named for the exact engine, whose build
 * refused them and handed the run to this one in silence — and past the row count where a run
 * splits into parts, three of the five implementations exited 1.
 */
function memoryUniq(specs: readonly SequenceSpec[]): string | undefined {
  for (const spec of specs) {
    if (!uniqNeedsColumn(spec)) continue;
    const fields = uniqFields(spec);
    if (fields.length === 0) return `uniq="true" on "${spec.name}"`;
    if (spec.parent !== undefined) return `uniq="true" on "${spec.name}", which has a parent=`;
    const other = fields.find((f) => f.gen.type !== 'text');
    if (other !== undefined) {
      return `uniq="true" on "${spec.name}", whose field "${other.name}" is not a text list`;
    }
  }
  return undefined;
}

/**
 * A `<uniq>` group over references to a pool. The group rearranges which member each row takes,
 * and every row's pick has to be known for that.
 */
function pooledUniqGroup(
  specs: readonly SequenceSpec[],
  envUniqGroups: readonly (readonly string[])[],
): string | undefined {
  const references = new Set(specs.filter((s) => poolRefName(s) !== undefined).map((s) => s.name));
  const member = envUniqGroups.flat().find((name) => references.has(name));
  return member === undefined
    ? undefined
    : `a <uniq> group over "${member}", which takes members of a pool`;
}

/** A `<gen type="file">` that combines `weight=` and `row=`. */
function linksWeightedRow(gen: GenSpec): boolean {
  return (
    gen.type === 'file' &&
    (gen.attrs['weight'] ?? '').trim() !== '' &&
    (gen.attrs['row'] ?? '').trim() !== ''
  );
}

/**
 * True if the config needs Engine 3 rather than Engine 2 for disk mode — i.e.
 * it uses something Engine 2 can't do lazily, which is any `uniq` but a counter's. Everything else
 * (exact %, switch, distinct, parent-child) streams fine on Engine 2. An `advanced_regex`
 * weighted choice is not here: engine 3 cannot build it lazily either, so the
 * disk route sends it to engine 1 before this is asked.
 *
 * `uniq` is here in full, and that is a deliberate cost. A group REARRANGES the
 * columns it covers — every column keeps its multiset, so every declared share
 * survives — and that cannot be decided a row at a time. Engine 2 could only
 * offer a different answer: a mixed-radix bijection over the whole combination
 * space, which is uniform over combinations and discards the values actually
 * drawn. Two engines, two datasets from one seed. Sending uniq to Engine 3
 * costs a uniq config the lazy path and buys back one answer everywhere.
 */
export function needsExactEngine(
  specs: readonly SequenceSpec[],
  envUniqGroups: readonly (readonly string[])[],
): boolean {
  return exactEngineReason(specs, envUniqGroups) !== undefined;
}

/** Why disk mode needs the exact engine, in words; undefined when it does not. */
function exactEngineReason(
  specs: readonly SequenceSpec[],
  envUniqGroups: readonly (readonly string[])[],
): string | undefined {
  const uniq = specs.find(uniqNeedsColumn);
  if (uniq !== undefined) return `uniq="true" on "${uniq.name}"`;
  const group = envUniqGroups[0];
  if (group !== undefined) return `a <uniq> group over ${group.map((n) => `"${n}"`).join(', ')}`;
  return undefined;
}
