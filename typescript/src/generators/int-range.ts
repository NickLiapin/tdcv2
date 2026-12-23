/**
 * Whole numbers drawn from ranges — exact over the whole signed 64-bit domain.
 *
 * `number.ts` used to draw with doubles: `floor(u * (max + 1 - min) + min)`. Above
 * 2^53 a double skips integers, so `value="1..9007199254740993"` could not hold its
 * own upper bound, and the ports — which kept 64-bit integers — printed another
 * number for the same seed. Below 2^53 the sum was rounded too: a narrow range high
 * up (`10000000000..10000000099`) could round up onto the number after its last.
 *
 * So the offset is drawn on its own (`drawOffset`) and added to an integer.
 */

import { drawOffset, ONE_DRAW } from '../prng/random.js';

/** The numbers from `min` to `max`, both included, ready to draw from. */
export interface Span {
  readonly min: bigint;
  readonly size: bigint;
  /** The same as doubles, when one draw is enough and both ends are exact: no BigInt per row. */
  readonly plain: { readonly min: number; readonly size: number } | undefined;
}

export function spanOf(min: bigint, max: bigint): Span {
  const size = max - min + 1n;
  const plain = { min: Number(min), size: Number(size) };
  const exact =
    size <= ONE_DRAW && Number.isSafeInteger(plain.min) && Number.isSafeInteger(Number(max));
  return { min, size, plain: exact ? plain : undefined };
}

/** One number of the span. */
export function drawFrom(span: Span, prng: () => number): number | bigint {
  if (span.plain) return span.plain.min + Math.floor(prng() * span.plain.size);
  return span.min + drawOffset(span.size, prng);
}

/** Several spans drawn from as ONE set: every number in them is as likely as any other. */
export interface SpanSet {
  readonly spans: readonly Span[];
  readonly total: bigint;
  /** The total as a double, when every span is plain and one draw is enough for them all. */
  readonly plainTotal: number | undefined;
}

export function spanSet(spans: readonly Span[]): SpanSet {
  const total = spans.reduce((sum, s) => sum + s.size, 0n);
  const plain = total <= ONE_DRAW && spans.every((s) => s.plain !== undefined);
  return { spans, total, plainTotal: plain ? Number(total) : undefined };
}

/** One number of the set: an index into all of them, then the span that holds it. */
export function drawFromSet(set: SpanSet, prng: () => number): number | bigint {
  if (set.plainTotal !== undefined) {
    let k = Math.floor(prng() * set.plainTotal);
    for (const { plain } of set.spans) {
      if (!plain) break;
      if (k < plain.size) return plain.min + k;
      k -= plain.size;
    }
    return 0; // an empty set is refused before anything is drawn from it
  }
  let k = drawOffset(set.total, prng);
  for (const span of set.spans) {
    if (k < span.size) return span.min + k;
    k -= span.size;
  }
  return 0; // an empty set is refused before anything is drawn from it
}
