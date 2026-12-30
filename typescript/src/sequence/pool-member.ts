/**
 * Which MEMBER of a pool a reference hands each row.
 *
 * One place, because three engines and one repair all need the same answer. The
 * in-memory engine asks for every row up front, the streaming engines ask for
 * row 900,000 without the rows before it, and a config-level `<distinct>` asks
 * "who did the sequence before me take" — those are the same question, and
 * before this file they were two copies of it that a change could separate.
 *
 * The pick is a pure function of (seed, reference name, row) plus, when a
 * `filter=` narrows the candidates, the values other columns hold on that row.
 * Purity is what lets the streaming engines seek and what lets the repair below
 * replay a row without materialising a column.
 */

import { matchKey } from '../expr/match-key.js';
import { seekableInt } from '../prng/seekable.js';
import {
  bucketByField,
  eligibleMembers,
  noCandidateMessage,
  rowValuesDetail,
  parseEqualityFilter,
} from './pool-filter.js';
import { parentRowFilter } from './assemble.js';
import { poolRefName, poolRefStream, type PoolTable, type PoolTables } from './pool.js';
import { differentPicks, type Picks } from './pool-uniq.js';
import { uniqGroupMessage } from './uniq.js';
import { sequenceValueAt } from './types.js';
import type { Sequence, SequenceSpec } from './types.js';

/**
 * A reference's pick, opened up.
 *
 * `candidates` is the set the row may draw from — every member, or the ones a
 * `filter=` leaves standing. `pick` is the one it actually takes. They are
 * separate because the repair needs the set: told that its member is taken, it
 * draws again from what remains rather than guessing and retrying.
 */
export interface MemberPicker {
  readonly table: PoolTable;
  readonly filter: string;
  /** The members row `i` may have, in ascending order; none when the filter lets none through. */
  eligible: (i: number, fellows?: FellowCells) => readonly number[];
  /** The same. Throws when none pass. */
  candidates: (i: number, fellows?: FellowCells) => readonly number[];
  /** The member row `i` takes, with no group repair applied. */
  pick: (i: number) => number;
  /**
   * Whether row `i` gets a member at all.
   *
   * `parent=` narrows a reference to the rows its parent selected; the others
   * print nothing. A group must not count those rows, or an invisible column
   * takes a doctor away from the visible one beside it — measured on a pool of
   * two, where it pinned the second reference to the other member on every row
   * the first was absent from.
   */
  active: (i: number) => boolean;
}

/**
 * A field of another reference of the group, on the row being picked; undefined for a name that is
 * no such field.
 *
 * `filter="dept == Lead.dept"` asks for the member `Lead` takes on this row, and while the group is
 * being settled no column says that yet.
 */
export type FellowCells = (name: string) => FellowCell | undefined;

export interface FellowCell {
  readonly text: string;
  readonly items: readonly string[] | undefined;
}

/** The fields of a group's references, read from the members picked so far; -1 for none. */
function fellowCells(
  members: readonly string[],
  pickers: ReadonlyMap<string, MemberPicker>,
): (picks: Picks) => FellowCells {
  const fields = new Map<string, readonly [m: number, field: string, table: PoolTable]>();
  members.forEach((name, m) => {
    const table = pickers.get(name)?.table;
    for (const field of table?.fields ?? []) {
      if (table) fields.set(`${name}.${field}`, [m, field, table]);
    }
  });
  return (picks) => (name) => {
    const at = fields.get(name);
    if (!at) return undefined;
    const [m, field, table] = at;
    const pick = picks[m] ?? -1;
    const list = table.lists?.[field];
    if (pick < 0) return { text: '', items: list && [] };
    return { text: table.columns[field]?.[pick] ?? '', items: list?.(pick) };
  };
}

/** Draw one of `candidates` for row `i`, on the reference's own stream. */
export function drawFrom(
  seed: string,
  refName: string,
  candidates: readonly number[],
  i: number,
  attempt = 0,
  tag: 'ed' | 'uq' = 'ed',
): number {
  // Attempt 0 is the reference's plain stream, so a config that never collides
  // produces exactly what it produced before this file existed. A repair draw
  // is a NEW stream named for the attempt, the same shape `<distinct>` and
  // `<uniq>` use for scalars — appended, never woven into the run's own sequence.
  const stream =
    attempt === 0 ? poolRefStream(refName) : `${poolRefStream(refName)}#${tag}${String(attempt)}`;
  return candidates[seekableInt(seed, stream, i, candidates.length)] ?? -1;
}

export function memberPicker(
  spec: SequenceSpec,
  poolName: string,
  table: PoolTable,
  registry: Record<string, Sequence>,
  seed: string,
  /** Is this a field of another reference of its group? */
  isFellow: (name: string) => boolean = () => false,
): MemberPicker {
  // Lazily, because the parent's column is registered in declaration order and
  // this picker may be built before the loop reaches it. By the time a row is
  // asked for, the parent is there.
  let keep: ((i: number) => boolean) | undefined;
  const active = (i: number): boolean => {
    if (spec.parent === undefined) return true;
    keep ??= parentRowFilter(spec, registry);
    return keep?.(i) ?? true;
  };

  const filter = (spec.gen?.attrs['filter'] ?? '').trim();
  const all = Array.from({ length: table.count }, (_, m) => m);
  if (filter === '') {
    return {
      table,
      filter,
      eligible: () => all,
      candidates: () => all,
      pick: (i) => drawFrom(seed, spec.name, all, i),
      active,
    };
  }

  // `field == Column` is bucketed once; a row then costs a map lookup instead of
  // a walk over every member. Everything else is a scan per row, which is honest
  // and linear — and the reason a pool has a size ceiling at all.
  const equality = parseEqualityFilter(
    filter,
    table,
    (n) => registry[n] !== undefined || isFellow(n),
  );
  const buckets = equality ? bucketByField(table, equality.field) : undefined;

  const asked = (i: number, fellows?: FellowCells): [readonly number[], detail: string] => {
    const textOf = (name: string): string | undefined => {
      const fellow = fellows?.(name);
      if (fellow) return fellow.text;
      const seq = registry[name];
      return seq ? (sequenceValueAt(seq, i) ?? '') : undefined;
    };
    if (equality && buckets) {
      const wanted = textOf(equality.column) ?? '';
      return [buckets.get(matchKey(wanted)) ?? [], ` (${equality.column}="${wanted}")`];
    }
    const read = new Map<string, string>();
    const eligible = eligibleMembers(filter, table, textOf, read, (name) => {
      const fellow = fellows?.(name);
      return fellow ? fellow.items : registry[name]?.items?.(i);
    });
    return [eligible, rowValuesDetail(read)];
  };
  const candidates = (i: number, fellows?: FellowCells): readonly number[] => {
    const [eligible, detail] = asked(i, fellows);
    if (eligible.length === 0) throw new Error(noCandidateMessage(poolName, filter, i, detail));
    return eligible;
  };

  return {
    table,
    filter,
    eligible: (i, fellows) => asked(i, fellows)[0],
    candidates,
    pick: (i) => drawFrom(seed, spec.name, candidates(i), i),
    active,
  };
}

/**
 * `<distinct>` around two or more references to the same pool.
 *
 * The group asks that no two of them hand ONE row the same member. A record has
 * no value of its own to compare — `${{Doctor}}` is not a string — so the
 * comparison is by identity: which member of the pool this row took.
 *
 * The repair happens at PICK time rather than on finished columns, and that is
 * what makes it work in all three engines from one place: the pick is a pure
 * function of the row, so the streaming engines replay a row's group without
 * materialising a column, exactly as they already replay a filter.
 *
 * A collision is not retried blindly. The candidate set is known, so the member
 * is drawn again from the candidates this row has NOT already given away —
 * uniform over what remains, deterministic, and it either succeeds or proves
 * there was nothing left to take.
 */
export function poolGroupPickers(
  groups: readonly (readonly string[])[],
  pickers: ReadonlyMap<string, MemberPicker>,
  seed: string,
): Map<string, (i: number) => number> {
  const repaired = new Map<string, (i: number) => number>();
  for (const group of groups) {
    const members = group.filter((name) => pickers.has(name));
    if (members.length < 2) continue;

    // One row's answers, computed together and kept until the next row is
    // asked for. Every member of the group needs the picks of the members
    // before it, so computing them one at a time would repeat the walk once
    // per member; the engines ask column by column, so the cache is asked for
    // the same row as many times as the group has members.
    const fellowsOf = fellowCells(members, pickers);
    let cachedRow = -1;
    let cached: number[] = [];
    const rowPicks = (i: number): readonly number[] => {
      if (i === cachedRow) return cached;
      const picks: number[] = [];
      const taken: number[] = [];
      for (const name of members) {
        const picker = pickers.get(name);
        // A row this reference does not cover prints nothing, so it takes
        // nothing: counting it would let an absent column narrow a present one.
        if (picker?.active(i) !== true) {
          picks.push(-1);
          continue;
        }
        const candidates = picker.candidates(i, fellowsOf(picks));
        let pick = drawFrom(seed, name, candidates, i);
        if (taken.includes(pick)) {
          const free = candidates.filter((m) => !taken.includes(m));
          if (free.length === 0) {
            throw new Error(
              `<distinct> across sequences: row ${String(i)} has no member left for "${name}" — ` +
                `the sequences in this group have taken every candidate the pool offers. ` +
                `A group of ${String(members.length)} references needs ${String(members.length)} ` +
                `members to choose from.`,
            );
          }
          pick = drawFrom(seed, name, free, i, 1);
        }
        picks.push(pick);
        taken.push(pick);
      }
      cachedRow = i;
      cached = picks;
      return picks;
    };

    members.forEach((name, m) => {
      repaired.set(name, (i) => rowPicks(i)[m] ?? -1);
    });
  }
  return repaired;
}

/**
 * Every pool reference in `specs`, opened up so a group can have a say.
 *
 * Cheap: a picker is a closure over the pool table, not a column. Nothing is
 * drawn until a group asks, and a config with no group over references never
 * asks, so its run is what it was.
 */
export function poolPickers(
  specs: readonly SequenceSpec[],
  registry: Record<string, Sequence>,
  pools: PoolTables | undefined,
  seed: string,
): Map<string, MemberPicker> {
  const pickers = new Map<string, MemberPicker>();
  const isFellow = (column: string): boolean => {
    const dot = column.indexOf('.');
    const table = pickers.get(column.slice(0, Math.max(dot, 0)))?.table;
    return table?.fields.includes(column.slice(dot + 1)) ?? false;
  };
  for (const spec of specs) {
    const poolName = poolRefName(spec);
    if (poolName === undefined) continue;
    const table = pools?.[poolName];
    if (!table || table.count < 1) continue;
    pickers.set(spec.name, memberPicker(spec, poolName, table, registry, seed, isFellow));
  }
  return pickers;
}

/**
 * `<uniq>` around two or more references to the same pool: no two ROWS take the same combination of
 * members. A row that repeats an earlier one is handed other members, see `pool-uniq.ts`, and the
 * fields follow for free: a field is a pure function of the member.
 *
 * Whole-column work by nature — which rows repeat cannot be found a row at a time — which is the
 * same shape the scalar path already has on every engine.
 */
export function poolUniqPicks(
  groups: readonly (readonly string[])[] | undefined,
  pickers: ReadonlyMap<string, MemberPicker>,
  registry: Readonly<Record<string, Sequence>>,
  seed: string,
  count: number,
): Map<string, (i: number) => number> {
  const out = new Map<string, (i: number) => number>();
  if (!groups) return out;
  for (const group of groups) {
    const members = group.filter((name) => pickers.has(name));
    if (members.length < 2) continue;

    // Settled when the first of the references is built, not here: `parent=` and `filter=` ask the
    // columns above the group, and those are not there yet.
    let settled: ReadonlyMap<number, Picks> | undefined;
    members.forEach((name, m) => {
      out.set(name, (i) => {
        settled ??= settleUniq(members, pickers, registry, seed, count);
        return settled.get(i)?.[m] ?? -1;
      });
    });
  }
  return out;
}

/** The members one `<uniq>` group takes, by row. */
function settleUniq(
  members: readonly string[],
  pickers: ReadonlyMap<string, MemberPicker>,
  registry: Readonly<Record<string, Sequence>>,
  seed: string,
  count: number,
): ReadonlyMap<number, Picks> {
  const refs = members.flatMap((name) => pickers.get(name) ?? []);
  // As for scalars: only a row where every reference is absent has no combination, and an absent one
  // stays absent on its row.
  const rows: number[] = [];
  for (let i = 0; i < count; i++) if (refs.some((ref) => ref.active(i))) rows.push(i);
  const rowOf = (k: number): number => rows[k] ?? 0;

  const fellowsOf = fellowCells(members, pickers);
  const drawFor = (k: number, attempt: number): Picks | undefined => {
    const row = rowOf(k);
    const picks: number[] = [];
    for (const [m, ref] of refs.entries()) {
      if (!ref.active(row)) {
        picks.push(-1);
        continue;
      }
      const fellows = fellowsOf(picks);
      const from = attempt === 0 ? ref.candidates(row, fellows) : ref.eligible(row, fellows);
      if (from.length === 0) return undefined;
      picks.push(drawFrom(seed, members[m] ?? '', from, row, attempt, 'uq'));
    }
    return picks;
  };
  const all = (k: number): Picks[] => {
    const row = rowOf(k);
    let found: Picks[] = [[]];
    for (const ref of refs) {
      const next = (picks: Picks): readonly number[] =>
        ref.active(row) ? ref.eligible(row, fellowsOf(picks)) : [-1];
      found = found.flatMap((picks) => next(picks).map((one) => [...picks, one]));
    }
    return found;
  };
  // What a filter lets through depends on the columns it names, and on nothing else of the row.
  const named = refs.map((ref) =>
    Object.values(registry).filter((column) => ref.filter.includes(column.name)),
  );
  const kind = (k: number): string => {
    const row = rowOf(k);
    const asked = refs.map((ref, m) =>
      ref.active(row)
        ? named[m]?.map((column) => [sequenceValueAt(column, row), column.items?.(row)])
        : null,
    );
    return JSON.stringify(asked);
  };

  const { picks, placed } = differentPicks({ count: rows.length, draw: drawFor, all, kind });
  if (placed < rows.length) {
    throw new Error(uniqGroupMessage(members.join(' × '), rows.length, placed));
  }
  return new Map(rows.map((row, k) => [row, picks[k] ?? []]));
}

/**
 * Both group kinds at once — the one entry point the engines call.
 *
 * `<distinct>` is settled per row and `<uniq>` across rows, so they cannot both
 * own the same reference; a sequence lives inside one wrapper element, and that
 * element decides which of the two it is.
 */
export function poolGroupPicks(
  groups: {
    readonly distinct?: readonly (readonly string[])[] | undefined;
    readonly uniq?: readonly (readonly string[])[] | undefined;
  },
  specs: readonly SequenceSpec[],
  registry: Record<string, Sequence>,
  pools: PoolTables | undefined,
  seed: string,
  count: number,
): Map<string, (i: number) => number> {
  const hasDistinct = (groups.distinct?.length ?? 0) > 0;
  const hasUniq = (groups.uniq?.length ?? 0) > 0;
  if (!hasDistinct && !hasUniq) return new Map();
  const pickers = poolPickers(specs, registry, pools, seed);
  if (pickers.size === 0) return new Map();
  const picks = poolGroupPickers(groups.distinct ?? [], pickers, seed);
  for (const [name, pick] of poolUniqPicks(groups.uniq, pickers, registry, seed, count)) {
    picks.set(name, pick);
  }
  return picks;
}
