/**
 * Building an `if=` sequence in RAM (Engine 1).
 *
 * Split out of build.ts, which sits at the file-size limit, when the branches
 * learned to compute only the rows they win — the one rule this construct has
 * that nothing beside it in build.ts needs.
 */

import { evaluateIf } from '../expr/evaluate.js';

import { parentRowFilter } from './assemble.js';
import { buildGenValues } from './build.js';
import type { SequenceBuildContext } from './context.js';
import { branchesHoldList, listSeparator, withItems } from './list-items.js';
import { withRows } from './per-row.js';
import type { CellInstant, CondBranch, Sequence, SequenceRegistry, SequenceSpec } from './types.js';

/**
 * Conditional sequence (in-memory / Engine 1): per row pick the FIRST branch
 * whose `if` is truthy (or a fallback branch with no `if`), then build each
 * branch over the rows it took. None match → the row is empty. Conditions are
 * evaluated against the registry, which already holds earlier-declared
 * sequences (parent-before-child order).
 */
export function materializeConditional(
  spec: SequenceSpec,
  branches: readonly CondBranch[],
  registry: SequenceRegistry,
  count: number,
  prng: () => number,
  locale: string,
  now: number,
  ctx: SequenceBuildContext,
): { sequence: Sequence; columns: readonly { name: string; sequence: Sequence }[] } {
  // Each branch draws under its OWN stream — `Name#if0`, `Name#if1` — the ids
  // the streaming engine gives them in `buildConditionalSeq`. They used to share
  // the run's PRNG, which made a branch's values depend on how many draws the
  // columns before it had made: the same config and seed then produced different
  // data on the in-memory engine than on the streaming one.
  //
  // Which branch takes each row is decided by the conditions alone, so it is
  // settled BEFORE any branch is built, and a branch is built over its own rows:
  // a share inside it is a share of them, and a counter counts them.
  // `parent=` is one more question about the row, asked before the branches: a row
  // outside the parent's rows takes no branch, so its value, flags and constant
  // fields stay empty, as every child's do.
  const keep = parentRowFilter(spec, registry);
  const winners = new Array<number>(count);
  const won: number[][] = branches.map(() => []);
  for (let i = 0; i < count; i++) {
    const k =
      keep && !keep(i)
        ? -1
        : branches.findIndex((b) => b.cond === undefined || evaluateIf(b.cond, registry, i));
    winners[i] = k;
    if (k >= 0) won[k]?.push(i);
  }
  const instants = ctx.instantColumns?.has(spec.name)
    ? new Array<CellInstant>(count).fill(undefined)
    : undefined;
  const built = branches.map((b, k) => {
    const flagName = (b.gen.attrs['anomaly_flag'] ?? '').trim();
    const rows = won[k] ?? [];
    const values = new Map<number, string>();
    const flags = new Map<number, string>();
    if (rows.length > 0) {
      const flagTexts: string[] | undefined = flagName === '' ? undefined : [];
      const drawn: CellInstant[] | undefined = instants && [];
      const produced = buildGenValues(
        b.gen,
        rows.length,
        prng,
        locale,
        now,
        withRows(ctx, `${spec.name}#if${String(k)}`, rows),
        flagTexts,
        drawn,
      );
      rows.forEach((row, i) => {
        values.set(row, produced[i] ?? '');
        if (instants) instants[row] = drawn?.[i];
        if (flagTexts) flags.set(row, flagTexts[i] ?? 'false');
      });
    }
    return { flagName, flags, values };
  });

  const values = new Array<string | undefined>(count);
  // One column per DISTINCT name: branches sharing `anomaly_flag="IsOutlier"`
  // share the column, which is the point of writing it on each branch.
  const flagCols = new Map<string, (string | undefined)[]>();
  for (const b of built) {
    if (b.flagName !== '' && !flagCols.has(b.flagName)) {
      flagCols.set(b.flagName, new Array<string | undefined>(count));
    }
  }

  for (let i = 0; i < count; i++) {
    const winner = built[winners[i] ?? -1];
    values[i] = winner?.values.get(i);
    // No branch matched: the row is not covered, so neither the value nor any
    // claim about it exists. Every flag column stays `undefined` here, masked
    // exactly like the value.
    if (!winner) continue;
    for (const [name, col] of flagCols) {
      // A covered row always has an answer. `false` — not empty — when the
      // branch that produced it cannot spike at all, because "no outlier" is
      // the truth about that row, and a detector scored against the column
      // needs it stated rather than left blank.
      col[i] = winner.flagName === name ? (winner.flags.get(i) ?? 'false') : 'false';
    }
  }

  const column: Sequence = { name: spec.name, values, ...(instants ? { instants } : {}) };
  const separators = branches.map((b) => listSeparator(b.gen));
  return {
    // The branch a row took says whether the row holds a list, and what joins it.
    sequence: branchesHoldList(branches)
      ? withItems(column, (row) => separators[winners[row] ?? -1])
      : column,
    // Beside the value: the anomaly flags, and the constant fields — the same
    // text on every row whichever branch fired, as a constant is in any body.
    columns: [
      ...[...flagCols].map(([name, vals]) => ({ name, sequence: { name, values: vals } })),
      ...(spec.constants ?? []).map((c) => {
        const name = `${spec.name}.${c.name}`;
        const values = new Array<string | undefined>(count).fill(c.text);
        if (keep) for (let i = 0; i < count; i++) if (!keep(i)) values[i] = undefined;
        return { name, sequence: { name, values } };
      }),
    ],
  };
}
