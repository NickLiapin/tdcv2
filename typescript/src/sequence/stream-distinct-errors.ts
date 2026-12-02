/**
 * The streaming engine's `<distinct>` refusals and one helper, kept out of `stream-build.ts` so
 * that file stays under its line ceiling.
 */

/** Max redraws before a `<distinct>` row is declared unsatisfiable (matches Engine 1). */
export const DISTINCT_FUSE = 1000;

export function distinctFuseError(seqName: string, fieldName: string): Error {
  return new Error(
    `stream mode: <distinct> in sequence "${seqName}": could not find a value for field ` +
      `"${fieldName}" different from the others after ${String(DISTINCT_FUSE)} attempts — ` +
      'its source likely has too few distinct values.',
  );
}

export function envDistinctFuseError(name: string): Error {
  return new Error(
    `stream mode: <distinct> across sequences: could not find a value for sequence ` +
      `"${name}" different from the others after ${String(DISTINCT_FUSE)} attempts — ` +
      'its source likely has too few distinct values.',
  );
}

/** Distinct values in first-seen order (dedup keeps the mixed-radix a bijection). */
export function distinctValues(list: readonly string[]): string[] {
  const seen = new Set<string>();
  const out: string[] = [];
  for (const v of list) {
    if (!seen.has(v)) {
      seen.add(v);
      out.push(v);
    }
  }
  return out;
}
