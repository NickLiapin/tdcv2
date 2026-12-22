/**
 * Whole numbers drawn from ranges — exact over the whole signed 64-bit domain.
 *
 * `number.ts` used to draw with doubles: `floor(u * (max + 1 - min) + min)`. Above
 * 2^53 a double skips integers, so `value="1..9007199254740993"` could not hold its
 * own upper bound, and the ports — which kept 64-bit integers — printed another
 * number for the same seed. Below 2^53 the sum was rounded too: a narrow range high
 * up (`10000000000..10000000099`) could round up onto the number after its last.
 *
 * So the offset is drawn on its own and added to an integer. While the range holds no
 * more than 2^53 numbers the offset is `floor(u * size)`, which every implementation
 * computes in one multiplication. Beyond it the draw is taken as the integer it is —
 * `u` is always `k / 2^32` — and `k * size / 2^32` is done in integers.
 */

const TWO_32 = 2 ** 32;
const TWO_53 = 9007199254740992n;

/** The numbers from `min` to `max`, both included, ready to draw from. */
export interface Span {
  readonly min: bigint;
  readonly size: bigint;
  /** The same as doubles while both ends are exact as doubles: no BigInt per row. */
  readonly plain: { readonly min: number; readonly size: number } | undefined;
}

export function spanOf(min: bigint, max: bigint): Span {
  const size = max - min + 1n;
  const plain = { min: Number(min), size: Number(size) };
  const exact =
    Number.isSafeInteger(plain.min) && Number.isSafeInteger(Number(max)) && size <= TWO_53;
  return { min, size, plain: exact ? plain : undefined };
}

/** An offset in `[0, size)` from one draw. */
function drawOffset(size: bigint, u: number): bigint {
  if (size <= TWO_53) return BigInt(Math.floor(u * Number(size)));
  return (BigInt(Math.floor(u * TWO_32)) * size) >> 32n;
}

/** One number of the span, from one draw. */
export function drawFrom(span: Span, prng: () => number): number | bigint {
  const u = prng();
  if (span.plain) return span.plain.min + Math.floor(u * span.plain.size);
  return span.min + drawOffset(span.size, u);
}

/** Several spans drawn from as ONE set: every number in them is as likely as any other. */
export interface SpanSet {
  readonly spans: readonly Span[];
  readonly total: bigint;
  /** The total as a double, when every span is plain and the total is exact as one. */
  readonly plainTotal: number | undefined;
}

export function spanSet(spans: readonly Span[]): SpanSet {
  const total = spans.reduce((sum, s) => sum + s.size, 0n);
  const plain = total <= TWO_53 && spans.every((s) => s.plain !== undefined);
  return { spans, total, plainTotal: plain ? Number(total) : undefined };
}

/** One number of the set, from one draw: an index into all of them, then the span that holds it. */
export function drawFromSet(set: SpanSet, prng: () => number): number | bigint {
  const u = prng();
  if (set.plainTotal !== undefined) {
    let k = Math.floor(u * set.plainTotal);
    for (const { plain } of set.spans) {
      if (!plain) break;
      if (k < plain.size) return plain.min + k;
      k -= plain.size;
    }
  }
  let k = drawOffset(set.total, u);
  for (const span of set.spans) {
    if (k < span.size) return span.min + k;
    k -= span.size;
  }
  return 0; // an empty set is refused before anything is drawn from it
}
