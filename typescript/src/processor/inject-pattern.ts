/**
 * What is wrong with an `inject` pattern, in words, or nothing when it can be used.
 *
 * The renderer splits it on `(.+)%(.+)`, so it needs one `%` with text on BOTH sides. A pattern
 * that cannot be split stops interpolation altogether, and every `${{Name}}` reaches the output
 * as it is written. Asked of `<env inject=>` and of a pack header's `inject:` alike.
 */
export function injectFault(pattern: string): string | undefined {
  // A `%` is a hole only where it has text on both sides. Count them: none and the pattern can
  // never split, several and only the rightmost is the hole.
  let holes = 0;
  for (let i = 1; i < pattern.length - 1; i++) if (pattern[i] === '%') holes += 1;
  if (holes > 1) {
    return `inject pattern "${pattern}" marks ${String(holes)} holes — one marker has room for one`;
  }
  if (holes === 1) return undefined;
  return pattern.includes('%')
    ? `inject pattern "${pattern}" has nothing on both sides of its "%" — interpolation will never match`
    : `inject pattern "${pattern}" has no "%" placeholder — interpolation will never match`;
}
