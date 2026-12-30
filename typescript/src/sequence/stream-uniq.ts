/**
 * Env-level `<uniq>` for Engine 2 — uniqueness without holding the run.
 *
 * Split out from `stream-build.ts` because it answers one question and answers
 * it in one place: given members that already resolve per row, make their
 * tuples distinct while every column keeps the multiset it drew.
 */

import { OUTSIDE_BLOCK, repairExactUniq } from './exact-uniq.js';
import { sequenceValueAt } from './index.js';
import { type GroupMember, uniqCells } from './group-members.js';
import { type DrawnCell, movedCells, redrawnCells } from './settled-cells.js';
import { groupKeys, tiesOfGroup } from './uniq-blocks.js';
import { redrawnCellAt } from './uniq-redraw.js';
import type { UniqArrangement } from './build.js';
import type { Sequence, SequenceBuildOptions, SequenceSpec } from './index.js';

/**
 * Enforce an env-level `<uniq>` group without holding the run.
 *
 * The in-memory engine draws the whole table, finds the repeated tuples and
 * swaps values until none is left. That is exact and it does not scale: the
 * repeats grow as the SQUARE of the row count, so a 4,000,000-row run spent
 * three and a half hours without writing a byte.
 *
 * Here the columns stay seekable — each is already a function of the row
 * number — and only the repeats are touched. `repairExactUniq` streams every
 * tuple through an external sort to find them, which is bounded memory and
 * O(N log N) on disk, then rearranges the few offenders in RAM. Its own
 * refusal (`ExactUniqRepairNeeded`) hands a pathologically tight config back to
 * the in-memory engine, so nothing is lost when the space really is too small.
 *
 * A `<switch>` member draws from a different list per subject value, and any
 * member may read a column of its row, so the rearrangement is told
 * which rows may trade with which — otherwise it would put a female first name on
 * a male row and call the tuple unique.
 *
 * **This changes the arrangement.** A repaired dataset is not the one the
 * in-memory engine produced from the same seed. Both are correct — every tuple
 * distinct, every column's multiset untouched, so the percentages hold — but
 * they are different arrangements, and a config that used a uniq group before
 * this change produces different data after it.
 */
export function applyEnvUniq(
  group: readonly GroupMember[],
  specByName: Map<string, SequenceSpec>,
  registry: Record<string, Sequence>,
  count: number,
  options: SequenceBuildOptions = {},
): void {
  const members = group.map((member) => member.name);
  if (members.length < 2) return;
  // The scan threads want the values as drawn, before any rearrangement — that
  // is the input the analysis reads, so producing it must not run the analysis.
  if (options.skipEnvUniq) return;
  const label = members.join(' × ');

  /*
   * A row where one member has no value — outside a `parent=` child's rows, or
   * where no branch fired — is a record like any other, and the blank stays on its
   * row (`FilledCells`). A row where EVERY member is blank holds no record, exactly
   * as the in-memory engine leaves it. Such a row is given a tuple of its own, so it
   * never repeats, and a block of its own, so it is never taken to donate a value.
   * Only a group with a member that can be empty pays for it.
   *
   * The private tuple rides on one member that can be empty — never on a switch
   * subject, because a switch reads its subject back from the registry while the
   * row is being asked about, and the subject would then ask about the row again.
   */
  const canBeEmpty = (name: string): boolean => {
    const spec = specByName.get(name);
    return (
      spec?.parent !== undefined ||
      spec?.conditional !== undefined ||
      spec?.switchSpec !== undefined
    );
  };
  // What the members answer to (`bound-columns.ts`). Nothing for an ordinary group, and then every
  // row may trade with every other.
  const ties = tiesOfGroup(members, specByName, options.inject, (n) => registry[n] !== undefined);
  const carrier = members.find((name) => canBeEmpty(name) && !ties.read.has(name));
  // The columns as drawn, captured before the repaired ones replace them.
  const blanks = members.filter(canBeEmpty).map((name) => registry[name]);
  const blankAt = (seq: Sequence | undefined, i: number): boolean =>
    seq === undefined || sequenceValueAt(seq, i) === undefined;
  const outside =
    carrier === undefined || blanks.length < members.length
      ? undefined
      : (i: number): boolean => blanks.every((seq) => blankAt(seq, i));
  const resolvers = members.map((name) => {
    const original = registry[name];
    return {
      id: name,
      resolve: (i: number): string =>
        name === carrier && outside?.(i) === true
          ? `${OUTSIDE_BLOCK}${String(i)}`
          : original
            ? (sequenceValueAt(original, i) ?? '')
            : '',
    };
  });

  // The columns as they stand now: a member is replaced below, and its block has to be asked of
  // what it drew.
  const before = { ...registry };
  const filled = members.map((name) =>
    canBeEmpty(name) ? (i: number): boolean => !blankAt(before[name], i) : undefined,
  );
  const { all: key, each } = groupKeys(ties, before, filled);
  const blockOf =
    outside === undefined
      ? key && ((row: number): string => key(row, row))
      : (row: number): string => (outside(row) ? OUTSIDE_BLOCK : (key?.(row, row) ?? ''));

  /*
   * Either work the arrangement out, or be told it.
   *
   * Told is the whole point of `uniqPlan`: the analysis is a pass over every
   * row and it answers the same way every time for a given config and seed, so
   * a thread rendering rows 40,000,000 to 50,000,000 should not repeat it.
   */
  let settledAs: UniqArrangement = options.uniqPlan?.[label] ?? { drawn: {}, moved: {} };
  const cells = uniqCells(group);
  const repaired = repairExactUniq(
    resolvers,
    count,
    `"${label}"`,
    {
      ...(options.uniqExcess?.[label] !== undefined
        ? { knownExcess: options.uniqExcess[label] }
        : {}),
      ...(options.uniqFingerprintBuckets !== undefined && options.uniqFingerprintBuckets > 1
        ? { fingerprintBuckets: options.uniqFingerprintBuckets }
        : {}),
      ...(options.uniqFingerprintFiles?.[label] !== undefined
        ? { fingerprintFiles: options.uniqFingerprintFiles[label] }
        : {}),
      ...(options.onProgress !== undefined ? { onProgress: options.onProgress } : {}),
    },
    blockOf,
    {
      preset: options.uniqPlan?.[label],
      onComputed: (arrangement) => {
        settledAs = arrangement;
        options.onUniqPlan?.(label, arrangement);
      },
    },
    key && each,
    cells,
  );
  const drawn = new Map(Object.entries(settledAs.drawn).map(([row, at]) => [Number(row), at]));
  const movedRows = Object.keys(settledAs.moved)
    .map(Number)
    .sort((a, b) => a - b);
  for (const [m, name] of members.entries()) {
    const seq = repaired[name];
    const original = before[name];
    if (!seq || !original) continue;
    // A blank row is handed its blank back: the carrier may hold a private tuple there, and every
    // other member that can be empty holds '' — which is a value, where the row has none. A blank
    // is never moved, so what the member drew is still what the row holds.
    const settled: Sequence = canBeEmpty(name)
      ? {
          name: seq.name,
          values: [],
          resolve: (i) => {
            const v = sequenceValueAt(seq, i);
            const mayBeBlank = v === '' || v?.startsWith(OUTSIDE_BLOCK) === true;
            return mayBeBlank && blankAt(original, i) ? undefined : v;
          },
        }
      : seq;
    // What stands beside a cell follows it twice: from the draw it was given, then to the row it
    // moved to.
    const redrawnAt = (i: number): DrawnCell | undefined => redrawnCellAt(cells, m, drawn, i);
    const between = {
      name,
      values: [],
      resolve: (i: number) => redrawnAt(i)?.value ?? sequenceValueAt(original, i),
    };
    const redrawn = drawn.size === 0 ? original : redrawnCells(original, between, redrawnAt);
    registry[name] = movedCells(redrawn, settled, () => movedRows);
  }
}
