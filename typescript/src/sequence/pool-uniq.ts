/**
 * `<uniq>` around references to one pool: no two rows take the same combination of members.
 *
 * A pick holds no share, so a row that repeats an earlier one may take any other members that the
 * `filter=` of each reference lets through there. The picks used to trade rows, as the values of a
 * list do, and a row was handed a member its own filter had refused.
 *
 *   1. A row that repeats an earlier one draws again, a thousand times at most.
 *   2. By then nearly everything it may have is taken. It gets the first combination that is still
 *      free, or the one of a row that can move on to another (an augmenting path of a bipartite
 *      matching). So a run is refused only when there are too few combinations for its rows.
 */

import { DISTINCT_FUSE } from './distinct-repair.js';

/** The member each reference takes on one row; -1 where it has none. */
export type Picks = readonly number[];

/** The rows of a group, and what each of them may have. */
export interface PickedRows {
  readonly count: number;
  /** What row `k` draws, attempt 0 being its plain draw; undefined when a filter lets none through. */
  readonly draw: (k: number, attempt: number) => Picks | undefined;
  /** Every combination row `k` may have. */
  readonly all: (k: number) => readonly Picks[];
  /** Rows of one kind may have the same combinations. */
  readonly kind: (k: number) => string;
}

export interface DifferentPicks {
  readonly picks: readonly Picks[];
  /** How many rows have a combination of their own: all of them, or as many as there can be. */
  readonly placed: number;
}

export function differentPicks(rows: PickedRows): DifferentPicks {
  const picks: Picks[] = [];
  const holders = new Map<string, number>();
  const take = (k: number, taken: Picks): void => {
    picks[k] = taken;
    holders.set(taken.join(), k);
  };
  const repeated: number[] = [];
  for (let k = 0; k < rows.count; k++) {
    const first = rows.draw(k, 0) ?? [];
    picks[k] = first;
    if (holders.has(first.join())) repeated.push(k);
    else holders.set(first.join(), k);
  }

  const isNew = (drawn: Picks | undefined): drawn is Picks =>
    drawn !== undefined && !holders.has(drawn.join());
  const drawAgain = (k: number): Picks | undefined => {
    for (let attempt = 1; attempt <= DISTINCT_FUSE; attempt++) {
      const drawn = rows.draw(k, attempt);
      if (isNew(drawn)) return drawn;
    }
    return undefined;
  };

  /** What the rows of one kind may have. Nothing taken is ever given back, so `next` only grows. */
  const kinds = new Map<string, { readonly all: readonly Picks[]; next: number }>();
  const ofKind = (kind: string, k: number): { readonly all: readonly Picks[]; next: number } => {
    const known = kinds.get(kind) ?? { all: rows.all(k), next: 0 };
    kinds.set(kind, known);
    while (known.next < known.all.length && !isNew(known.all[known.next])) known.next += 1;
    return known;
  };

  /** The kinds that hold everything they may have, as does every row they could ask to move on. */
  const full = new Set<string>();
  const makeRoom = (k: number): boolean => {
    /** Which row would take a combination, were it given up. */
    const askedBy = new Map<string, number>();
    const seen = new Set<string>();
    const queue = [k];
    for (const asked of queue) {
      const kind = rows.kind(asked);
      if (seen.has(kind) || full.has(kind)) continue;
      seen.add(kind);
      const { all, next } = ofKind(kind, asked);
      let given = all[next];
      if (given === undefined) {
        for (const one of all) {
          const key = one.join();
          if (askedBy.has(key)) continue;
          askedBy.set(key, asked);
          queue.push(holders.get(key) ?? k);
        }
        continue;
      }
      // Each row on the way hands what it held to the one that asked for it.
      for (let row = asked; ;) {
        const held = picks[row] ?? [];
        take(row, given);
        if (row === k) return true;
        given = held;
        row = askedBy.get(held.join()) ?? k;
      }
    }
    for (const kind of seen) full.add(kind);
    return false;
  };

  let placed = rows.count - repeated.length;
  for (const k of repeated) {
    if (full.has(rows.kind(k))) continue;
    const again = drawAgain(k);
    if (again) take(k, again);
    if (again ?? makeRoom(k)) placed += 1;
  }
  return { picks, placed };
}
