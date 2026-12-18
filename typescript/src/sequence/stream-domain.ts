/**
 * Which rows a streaming column is built over: all of them, or the subset a `parent=` value
 * selects. Kept apart from `stream-build.ts`, which sits at its line ceiling.
 */

import { unsupported } from './stream-errors.js';
import type { SequenceSpec } from './types.js';

/** What a finite-value sequence exposes so its children can nest under it. */
export interface ParentCapable {
  hasValue(value: string): boolean;
  /**
   * The list's values, in order — what an `if=` condition on this column is
   * asked about to learn which value's rows a branch takes (see if-branch-key.ts).
   */
  readonly values?: readonly string[];
  /**
   * Row `i`'s rank within `value`'s sub-population — its rank in the parent's
   * deck — or undefined if `i` isn't in it.
   */
  childRankAt(i: number, value: string): number | undefined;
  /**
   * The rows dealt `value`, numbered densely: how many there are, and a rank's
   * place among them. A uniq member under this parent is dealt whole-run over
   * exactly those rows, so it needs both. A parent dealt whole-run itself ranks
   * them 0 … size − 1 already; a windowed one skips ranks in its last, partial
   * window, which are counted once. Absent where neither can be answered a row
   * at a time — the in-memory engine then runs the config.
   */
  denseOf?: (value: string) => DenseRanks | undefined;
}

/** A value's rows numbered 0 … size − 1, from the ranks the parent deals them. */
export interface DenseRanks {
  readonly size: number;
  readonly at: (rank: number) => number;
}

/**
 * Where a sequence's population index for row `i` comes from.
 *
 * There is deliberately no size here. A layout dealt over a domain reads the
 * population index and nothing else — a deck has no use for the number of rows
 * it will be asked about, and a layout that read it would move every row the
 * moment the run grew.
 */
export interface Domain {
  readonly popIndexAt: (i: number) => number | undefined;
  /**
   * Set when the column takes part in a uniq: its layouts are dealt whole-run
   * (`deckForWholeRun`) over this many rows, and `popIndexAt` hands out exactly
   * 0 … wholeRun − 1. The one place a size is a layout input — see `wholeRun` on
   * the in-memory engine's context for why uniq keeps it.
   */
  readonly wholeRun?: number | undefined;
}

/** The whole run: every row is its own population index. */
export const FULL_DOMAIN: Domain = { popIndexAt: (i) => i };

/**
 * The domain of a column that takes part in a uniq: the same rows, dealt
 * whole-run. Over the whole run that is every row; under `parent="P.v"` it is
 * the rows dealt `v`, numbered densely by the parent (`denseOf`). A parent that
 * cannot number them a row at a time is refused rather than dealt from a deck
 * of the wrong size, and the in-memory engine runs the config.
 */
export function wholeRunDomainOf(
  spec: SequenceSpec,
  parents: Map<string, ParentCapable>,
  count: number,
): Domain {
  if (!spec.parent) return { popIndexAt: (i) => i, wholeRun: count };
  const domain = domainOf(spec, parents);
  const dot = spec.parent.indexOf('.');
  const dense = parents.get(spec.parent.slice(0, dot))?.denseOf?.(spec.parent.slice(dot + 1));
  if (dense === undefined) {
    throw unsupported(
      `a uniq member under parent="${spec.parent}", whose rows cannot be numbered a row at a time`,
      spec.name,
    );
  }
  return denseDomain(domain.popIndexAt, dense);
}

/** A subset's rows renumbered 0 … size − 1 and dealt whole-run over them. */
export function denseDomain(rankAt: (i: number) => number | undefined, dense: DenseRanks): Domain {
  return {
    popIndexAt: (i) => {
      const r = rankAt(i);
      return r === undefined ? undefined : dense.at(r);
    },
    wholeRun: dense.size,
  };
}

/** Resolve a sequence's population domain: whole set, or a parent-value subset. */
export function domainOf(spec: SequenceSpec, parents: Map<string, ParentCapable>): Domain {
  if (!spec.parent) return FULL_DOMAIN;

  const dot = spec.parent.indexOf('.');
  const parentName = dot < 0 ? spec.parent : spec.parent.slice(0, dot);
  const parentValue = dot < 0 ? undefined : spec.parent.slice(dot + 1);
  if (parentValue === undefined || parentValue.length === 0) {
    throw unsupported(`bare parent="${spec.parent}" (use parent="Name.Value")`, spec.name);
  }
  const parent = parents.get(parentName);
  if (!parent) {
    throw unsupported(
      `parent "${parentName}" (the parent must be a finite-value <sequence> declared earlier)`,
      spec.name,
    );
  }
  if (!parent.hasValue(parentValue)) {
    throw new Error(
      `stream mode: sequence "${spec.name}" filters on parent value ` +
        `"${parentName}.${parentValue}", which the parent never produces.`,
    );
  }
  return { popIndexAt: (i) => parent.childRankAt(i, parentValue) };
}

/**
 * Advertise a compound's fields as parents under their dotted names (`P.g`), so a
 * `<switch on="P.g">` or an `if="P.g == 'M'"` branch is numbered by the field's
 * deck — the same ranks the in-memory engine keeps for the field. A compound with
 * `<distinct>` or `uniq="true"` rearranges its fields after the draw, so the deck
 * no longer says which row holds which value, and none of its fields is advertised.
 * The in-memory engine forgets the same decks (`forgetFieldLayouts`).
 */
export function advertiseFields(
  spec: SequenceSpec,
  fields: ReadonlyMap<string, ParentCapable>,
  parents: Map<string, ParentCapable>,
): void {
  if (spec.distinctGroups || spec.uniq === true) return;
  for (const [name, parent] of fields) parents.set(name, parent);
}
