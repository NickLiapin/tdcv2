/**
 * Which rows a streaming column is built over: all of them, or the subset a `parent=` value
 * selects. Kept apart from `stream-build.ts`, which sits at its line ceiling.
 */

import { unsupported } from './stream-errors.js';
import type { SequenceSpec } from './types.js';

/** What a finite-value sequence exposes so its children can nest under it. */
export interface ParentCapable {
  hasValue(value: string): boolean;
  /** Subset size (Hamilton quota) for `value` — a child's domain. */
  quotaOf(value: string): number;
  /** Row `i`'s rank within `value`'s subset, or undefined if `i` isn't in it. */
  childRankAt(i: number, value: string): number | undefined;
}

/** Where a sequence's population index for row `i` comes from. */
export interface Domain {
  readonly size: number;
  readonly popIndexAt: (i: number) => number | undefined;
}

/** Resolve a sequence's population domain: whole set, or a parent-value subset. */
export function domainOf(
  spec: SequenceSpec,
  count: number,
  parents: Map<string, ParentCapable>,
): Domain {
  if (!spec.parent) return { size: count, popIndexAt: (i) => i };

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
  return {
    size: parent.quotaOf(parentValue),
    popIndexAt: (i) => parent.childRankAt(i, parentValue),
  };
}
