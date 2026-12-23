/**
 * Can workers of a `--jobs` run share a config that calls a web service without asking twice?
 *
 * A group's rows are numbered from the first row of the run (`stream-domain.ts`). Where a plain
 * list decides the group, a worker starting at row 50,000 knows how many came before from the
 * list's deck. Where anything else does — a condition, a subject that is a number or a service's
 * answer — it works the rows above out again. That costs time and nothing else, until one of the
 * columns it reads is a service's: then every worker would ask the service for every batch above
 * its own. Such a run stays on one thread.
 */

import { DEFAULT_INJECT, interpolationNames } from '../processor/interpolate.js';

import { isDynamicTemplateGen } from './dynamic-template.js';
import type { CaseSpec, GenSpec, SequenceSpec, SwitchSpec } from './types.js';

/** Does a sequence count a group's rows from the first one, in a config with an http column? */
export function countsRowsBesideHttp(specs: readonly SequenceSpec[]): boolean {
  const lists = new Set(specs.filter(isPlainList).map((spec) => spec.name));
  const counted = (on: string): boolean => !lists.has(on);
  return (
    specs.some((spec) => gensOf(spec).some((gen) => gen.type === 'http')) &&
    specs.some(
      (spec) =>
        (spec.parent !== undefined && counted(spec.parent.split('.')[0] ?? '')) ||
        spec.conditional?.some((branch) => branch.cond !== undefined) === true ||
        (spec.switchSpec !== undefined && counted(spec.switchSpec.on)) ||
        casesOf(spec).some((body) => body.parts.some((part) => part.kind === 'switch')) ||
        gensOf(spec).some(
          (gen) => isDynamicTemplateGen(gen) && countsAddresses(spec, gen, counted),
        ),
    )
  );
}

/**
 * Are the rows of each address of a `${{…}}` template counted from the first row? A plain list
 * that is all the address reads answers for the whole run; it says nothing about the rows of a
 * group, or about how many elements the rows of a repeating column hold.
 */
function countsAddresses(
  spec: SequenceSpec,
  gen: GenSpec,
  counted: (on: string) => boolean,
): boolean {
  const names = new Set(interpolationNames(gen.attrs['value'] ?? '', DEFAULT_INJECT));
  const wholeRun =
    spec.parent === undefined && !spec.conditional && !spec.mixSpec && !spec.switchSpec;
  return (
    !wholeRun ||
    (gen.attrs['repeat'] ?? '').trim() !== '' ||
    names.size !== 1 ||
    [...names].some(counted)
  );
}

/** One unfiltered list: the column whose deck says how many rows of a value came before. */
function isPlainList(spec: SequenceSpec): boolean {
  return spec.gen?.type === 'text' && spec.parent === undefined;
}

/** Every `<case>` body of a sequence, nested ones included. */
function casesOf(spec: SequenceSpec): CaseSpec[] {
  const out: CaseSpec[] = [];
  const walk = (body: CaseSpec): void => {
    out.push(body);
    for (const part of body.parts) {
      if (part.kind === 'mix') part.mixSpec.cases.forEach(walk);
      if (part.kind === 'switch') bodiesOf(part.switchSpec).forEach(walk);
    }
  };
  spec.mixSpec?.cases.forEach(walk);
  if (spec.switchSpec) bodiesOf(spec.switchSpec).forEach(walk);
  return out;
}

function bodiesOf(sw: SwitchSpec): CaseSpec[] {
  return [...sw.entries.map((entry) => entry.value), ...(sw.fallback ? [sw.fallback] : [])];
}

/** Every generator of a sequence, wherever it is written. */
function gensOf(spec: SequenceSpec): GenSpec[] {
  return [
    ...(spec.gen ? [spec.gen] : []),
    ...(spec.gens ?? []).map((field) => field.gen),
    ...(spec.items ?? []).flatMap((item) => ('gen' in item ? [item.gen] : [])),
    ...(spec.conditional ?? []).map((branch) => branch.gen),
    ...casesOf(spec).flatMap((body) =>
      body.parts.flatMap((part) => (part.kind === 'gen' ? [part.gen] : [])),
    ),
  ];
}
