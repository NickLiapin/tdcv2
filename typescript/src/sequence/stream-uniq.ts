/**
 * Env-level `<uniq>` for Engine 2 — uniqueness without holding the run.
 *
 * Split out from `stream-build.ts` because it answers one question and answers
 * it in one place: given members that already resolve per row, make their
 * tuples distinct while every column keeps the multiset it drew.
 */

import { repairExactUniq } from './exact-uniq.js';
import { sequenceValueAt } from './index.js';
import { movedCells } from './settled-cells.js';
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
 * A `<switch>` member draws from a different list per subject value, so the
 * rearrangement is told which rows may trade with which — otherwise it would
 * put a female first name on a male row and call the tuple unique.
 *
 * **This changes the arrangement.** A repaired dataset is not the one the
 * in-memory engine produced from the same seed. Both are correct — every tuple
 * distinct, every column's multiset untouched, so the percentages hold — but
 * they are different arrangements, and a config that used a uniq group before
 * this change produces different data after it.
 */
export function applyEnvUniq(
  group: readonly string[],
  specByName: Map<string, SequenceSpec>,
  registry: Record<string, Sequence>,
  count: number,
  options: SequenceBuildOptions = {},
): void {
  const members = group.filter((name) => registry[name] !== undefined);
  if (members.length < 2) return;
  // The scan threads want the values as drawn, before any rearrangement — that
  // is the input the analysis reads, so producing it must not run the analysis.
  if (options.skipEnvUniq) return;
  const label = members.join(' × ');

  /*
   * A row where some member has no value — outside a `parent=` child's rows, or
   * where no branch fired — is not in the group at all, exactly as the in-memory
   * engine leaves it (`enforceEnvUniq` takes only the rows every member fills).
   * Such a row is given a tuple of its own, so it never repeats, and a block of
   * its own, so it is never taken to donate a value: without both, an empty child
   * cell counted as a value and the repair moved a child's value onto a row its
   * parent never chose. Only a group with a member that can be empty pays for it.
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
  const subjectNames = new Set(members.map((name) => specByName.get(name)?.switchSpec?.on));
  const carrier = members.find((name) => canBeEmpty(name) && !subjectNames.has(name));
  // The columns as drawn, captured before the repaired ones replace them.
  const drawn = members.filter(canBeEmpty).map((name) => registry[name]);
  const outside =
    carrier === undefined
      ? undefined
      : (i: number): boolean =>
          drawn.some((seq) => seq === undefined || sequenceValueAt(seq, i) === undefined);
  const PRIVATE = '\u0000';
  const resolvers = members.map((name) => {
    const original = registry[name];
    return {
      id: name,
      resolve: (i: number): string =>
        name === carrier && outside?.(i) === true
          ? `${PRIVATE}${String(i)}`
          : original
            ? (sequenceValueAt(original, i) ?? '')
            : '',
    };
  });

  // The columns a switch member is keyed by. Empty for an ordinary group, and
  // then every row may trade with every other, as it always could.
  const subjects: string[] = [];
  for (const name of members) {
    const on = specByName.get(name)?.switchSpec?.on;
    if (on !== undefined && !subjects.includes(on) && registry[on] !== undefined) subjects.push(on);
  }
  const subjectOf =
    subjects.length === 0
      ? undefined
      : (() => {
          const columns = subjects.map((name) => registry[name]);
          return (row: number): string =>
            JSON.stringify(columns.map((seq) => (seq ? (sequenceValueAt(seq, row) ?? '') : '')));
        })();
  const blockOf =
    outside === undefined
      ? subjectOf
      : (row: number): string => (outside(row) ? PRIVATE : (subjectOf?.(row) ?? ''));

  /*
   * Either work the arrangement out, or be told it.
   *
   * Told is the whole point of `uniqPlan`: the analysis is a pass over every
   * row and it answers the same way every time for a given config and seed, so
   * a thread rendering rows 40,000,000 to 50,000,000 should not repeat it.
   */
  let moved: UniqArrangement = options.uniqPlan?.[label] ?? {};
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
        moved = arrangement;
        options.onUniqPlan?.(label, arrangement);
      },
    },
  );
  for (const name of members) {
    const seq = repaired[name];
    const original = registry[name];
    if (!seq || !original) continue;
    // An outside row is handed its own value back: the carrier holds a private tuple there, and
    // every other member that can be empty holds '' — which is a value, where the row has none.
    // Such a row is never moved, so what the member drew is still what the row holds.
    const settled: Sequence =
      outside !== undefined && canBeEmpty(name)
        ? {
            name: seq.name,
            values: [],
            resolve: (i) => {
              const v = sequenceValueAt(seq, i);
              const own = v === '' ? outside(i) : v?.startsWith(PRIVATE) === true;
              return own ? sequenceValueAt(original, i) : v;
            },
          }
        : seq;
    registry[name] = movedCells(original, settled, () =>
      Object.keys(moved)
        .map(Number)
        .sort((a, b) => a - b),
    );
  }
}
