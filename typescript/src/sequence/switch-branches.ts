/** Which branch of a `<switch>` a row takes — one answer for every engine. */

import type { SwitchSpec } from './types.js';

/** The entry a subject's value falls to: the first whose keys hold it, then `<default>`, else −1. */
export function branchOf(switchSpec: SwitchSpec): (value: string) => number {
  const entryOf = new Map<string, number>();
  switchSpec.entries.forEach((entry, k) => {
    for (const key of entry.keys) if (!entryOf.has(key)) entryOf.set(key, k);
  });
  const none = switchSpec.fallback ? switchSpec.entries.length : -1;
  return (value) => entryOf.get(value) ?? none;
}

/** How many branches a switch has, `<default>` being the last. */
export function branchCount(switchSpec: SwitchSpec): number {
  return switchSpec.entries.length + (switchSpec.fallback ? 1 : 0);
}
