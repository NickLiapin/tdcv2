/**
 * Over which rows a `row="K"` link counts its lines.
 *
 * Every field of a link reads one line on one output row, so a link that reaches over the whole
 * run is counted over the run. A link whose fields all stand on the same group of rows — under
 * one `parent=`, or in one `<case>` or `if=` branch — is counted over that group, as any other
 * list there is: its lines come up equally often among the rows that read them. Counted over the
 * run it would read whichever cards fell on the group's rows, and the shares would drift.
 */

import type { CaseSpec, GenSpec, MixSpec, SequenceSpec, SwitchSpec } from './types.js';

/**
 * The mark of a link counted over its group. Kept among the attributes, under a name no config
 * can write, because a generator is rebuilt in places with only its attributes carried over.
 */
const BY_GROUP = '#by-group';

/** Is this linked generator's file line asked by the row's number in its group? */
export function countsByGroup(gen: GenSpec): boolean {
  return gen.attrs[BY_GROUP] !== undefined;
}

/** The scope of one branch: rows of its own, so a name no other branch and no `parent=` has. */
function inside(scope: string, branch: number): string {
  return `${scope}/${String(branch)}`;
}

/** Marks every link of one table — the run's columns, or a pool's — that stays in one group. */
export function markGroupLinks(specs: readonly SequenceSpec[]): void {
  const links = new Map<string, { scopes: Set<string>; gens: GenSpec[] }>();
  const see = (gen: GenSpec | undefined, scope: string): void => {
    const key = gen?.type === 'file' ? (gen.attrs['row'] ?? '').trim() : '';
    if (gen === undefined || key === '') return;
    const link = links.get(key) ?? { scopes: new Set(), gens: [] };
    links.set(key, link);
    link.scopes.add(scope);
    link.gens.push(gen);
  };
  const seeCase = (body: CaseSpec | undefined, scope: string): void => {
    body?.parts.forEach((part, p) => {
      if (part.kind === 'gen') see(part.gen, scope);
      else if (part.kind === 'mix') seeMix(part.mixSpec, inside(scope, p));
      else if (part.kind === 'switch') seeSwitch(part.switchSpec, inside(scope, p));
    });
  };
  const seeMix = (mix: MixSpec | undefined, scope: string): void => {
    mix?.cases.forEach((body, c) => {
      seeCase(body, inside(scope, c));
    });
  };
  const seeSwitch = (sw: SwitchSpec | undefined, scope: string): void => {
    sw?.entries.forEach((entry, e) => {
      seeCase(entry.value, inside(scope, e));
    });
    seeCase(sw?.fallback, inside(scope, -1));
  };

  for (const spec of specs) {
    // The columns of one `parent=` stand on the same rows whichever sequence they are in; a
    // branch's rows are its own.
    const shared = (spec.parent ?? '').trim();
    const own = `${spec.name}/`;
    see(spec.gen, shared);
    for (const field of spec.gens ?? []) see(field.gen, shared);
    for (const item of spec.items ?? []) if ('gen' in item) see(item.gen, shared);
    spec.conditional?.forEach((branch, b) => {
      see(branch.gen, inside(own, b));
    });
    seeMix(spec.mixSpec, own);
    seeSwitch(spec.switchSpec, own);
  }
  for (const { scopes, gens } of links.values()) {
    if (scopes.size > 1 || scopes.has('')) continue;
    for (const gen of gens) (gen.attrs as Record<string, string>)[BY_GROUP] = 'true';
  }
}
