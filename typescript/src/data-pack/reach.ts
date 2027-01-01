/**
 * What a generator pack reaches: every pack its body draws from, and every pack behind those.
 *
 * Two questions need that walk. Can the pack run at all — does each address exist, and does none
 * of them lead back to where the walk started? And does its value belong to a whole column — a
 * share is declared, or a weighted list is drawn, however many packs away?
 *
 * Both depend on the run's LOCALE: a body that draws `person.lastName` draws another file under
 * `ru` than under `en`. That is why they are asked here, with the locale in hand, and not answered
 * once and for all while the files are scanned.
 */

import { templatePathKnown, BUILTIN_TEMPLATE_PATHS } from '../validator/known.js';

import { bodyFault } from './body-check.js';
import type { PackEntry } from './load.js';
import { resolvePackAddress } from './locales.js';

/** One `<gen type="template">` of a pack body: the address as written, and its own `local=`. */
export interface PackDraw {
  readonly address: string;
  readonly local?: string | undefined;
}

type Packs = ReadonlyMap<string, PackEntry>;

/** Answers already worked out for one registry. A registry never changes once it is scanned. */
interface Answers {
  readonly faults: Map<string, string | undefined>;
  readonly columns: Map<string, boolean>;
  readonly bodies: Map<string, string | undefined>;
  known?: readonly string[];
}

const answers = new WeakMap<Packs, Answers>();

function answersFor(packs: Packs): Answers {
  let found = answers.get(packs);
  if (found === undefined) {
    found = { faults: new Map(), columns: new Map(), bodies: new Map() };
    answers.set(packs, found);
  }
  return found;
}

const keyOf = (address: string, locale: string): string => `${address}|${locale}`;

/** The locale one draw is read in: its own `local=`, or the run's. */
const localeOf = (draw: PackDraw, locale: string): string => {
  const own = (draw.local ?? '').trim();
  return own === '' ? locale : own;
};

/**
 * Why the pack at `address` cannot be used, or nothing when it can: its own file is broken, it
 * draws from an address that does not exist or cannot be used, or it draws from itself.
 */
export function packFault(packs: Packs, address: string, locale: string): string | undefined {
  const { faults } = answersFor(packs);
  const key = keyOf(address, locale);
  if (faults.has(key)) return faults.get(key);
  const entry = packs.get(address);
  const fault = entry === undefined ? undefined : faultOf(packs, entry, locale, []);
  faults.set(key, fault);
  return fault;
}

function faultOf(
  packs: Packs,
  entry: PackEntry,
  locale: string,
  path: readonly string[],
): string | undefined {
  const own = entry.unusable ?? faultInBody(packs, entry, locale);
  if (own !== undefined) return own;
  const trail = [...path, entry.address];
  for (const draw of entry.draws ?? []) {
    const inside = localeOf(draw, locale);
    const target = resolvePackAddress(draw.address, inside, packs);
    if (trail.includes(target)) {
      const circle = [...trail.slice(trail.indexOf(target)), target];
      return `generator reference cycle: ${circle.join(' → ')}`;
    }
    const next = packs.get(target);
    if (next === undefined) {
      if (BUILTIN_TEMPLATE_PATHS.includes(draw.address)) continue;
      const cache = answersFor(packs);
      cache.known ??= [...packs.keys()];
      return templatePathKnown(draw.address, cache.known)
        ? `generator "${entry.address}" references "${draw.address}", which has no data for ` +
            `locale "${inside}"`
        : `generator "${entry.address}" references unknown address "${draw.address}"`;
    }
    const fault = faultOf(packs, next, locale, trail);
    if (fault !== undefined) return fault;
  }
  return undefined;
}

function faultInBody(packs: Packs, entry: PackEntry, locale: string): string | undefined {
  const { bodies } = answersFor(packs);
  const key = keyOf(entry.address, locale);
  if (!bodies.has(key)) bodies.set(key, bodyFault(packs, entry, locale));
  return bodies.get(key);
}

/**
 * Whether the pack at `address` is a generator whose value is only right across a whole column.
 *
 * A weighted list is laid out to an exact quota over the run: `Kovács` takes its measured share
 * of the rows, not a uniform one. That is a plan for a COLUMN. Asked for one row, the plan is
 * computed over a column of one and the row goes to the largest share — the same failure a
 * `percent=` in the body has, in a place nothing was looking.
 *
 * It cost five shipped locales their full names. `hu.person.male.fullName` is a pack generator
 * whose body draws `hu.person.lastName` and `hu.person.male.firstName`, both weighted; a config
 * asking for eight Hungarian names got `Nagy László` eight times, on every engine, for every
 * seed. German, Spanish and Polish were fine, the only difference being that their name lists
 * carry no weights.
 *
 * A plain LIST answers no even when it is weighted: whoever draws one lays its quota out already.
 */
export function packNeedsWholeColumn(
  packs: Packs | undefined,
  address: string,
  locale: string,
): boolean {
  const entry = packs?.get(address);
  if (packs === undefined || entry?.generator === undefined) return false;
  return reaches(packs, entry, locale, SHARE, new Set());
}

/**
 * Whether the pack at `address` reaches a weighted choice in an advanced_regex,
 * `(?%{70:RU;30:US})`. Which rows reach the choice is known only as the pattern is walked, so
 * no engine but the in-memory one can keep its shares, inside a pack as outside one.
 */
export function packHasWeightedChoice(
  packs: Packs | undefined,
  address: string,
  locale: string,
): boolean {
  const entry = packs?.get(address);
  if (packs === undefined || entry?.generator === undefined) return false;
  return reaches(packs, entry, locale, CHOICE, new Set());
}

/** What a walk through the packs is looking for, and the name its answers are kept under. */
interface Sought {
  readonly name: string;
  readonly at: (entry: PackEntry) => boolean;
}

const SHARE: Sought = {
  name: 'share',
  at: (entry) => entry.percents !== undefined || entry.declaresShare === true,
};
const CHOICE: Sought = { name: 'choice', at: (entry) => entry.weightedChoice === true };

function reaches(
  packs: Packs,
  entry: PackEntry,
  locale: string,
  sought: Sought,
  visiting: Set<string>,
): boolean {
  if (sought.at(entry)) return true;
  if (entry.generator === undefined) return false;
  const { columns } = answersFor(packs);
  const key = `${sought.name}|${keyOf(entry.address, locale)}`;
  const known = columns.get(key);
  if (known !== undefined) return known;
  // A circle is reported on its own, so here it only has to end.
  if (visiting.has(key)) return false;
  visiting.add(key);
  const answer = (entry.draws ?? []).some((draw) => {
    const next = packs.get(resolvePackAddress(draw.address, localeOf(draw, locale), packs));
    return next !== undefined && reaches(packs, next, locale, sought, visiting);
  });
  visiting.delete(key);
  columns.set(key, answer);
  return answer;
}
