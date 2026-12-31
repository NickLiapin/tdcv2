/**
 * An SVG drawing as the two edges the pattern generator samples.
 *
 * SVG's y axis points DOWN and is flipped here, because for a graph "higher on
 * the screen" must mean "a larger value".
 */

import { collectSvgCurves, type SvgCurve } from './svg-document.js';
import type { Pt } from './svg-path.js';

/** The points of a shape and the lowest and highest of them on each axis. */
interface Shape {
  readonly points: readonly Pt[];
  readonly min: Pt;
  readonly max: Pt;
}

function shapeOf(points: readonly Pt[]): Shape {
  const min: Pt = [Infinity, Infinity];
  const max: Pt = [-Infinity, -Infinity];
  for (const [x, y] of points) {
    if (x < min[0]) min[0] = x;
    if (y < min[1]) min[1] = y;
    if (x > max[0]) max[0] = x;
    if (y > max[1]) max[1] = y;
  }
  return { points, min, max };
}

/** The box a curve is, when it is an upright rectangle and nothing else. */
function boxOf(curve: SvgCurve): Shape | undefined {
  const box = shapeOf(curve.corners ?? curve.points);
  const w = box.max[0] - box.min[0];
  const h = box.max[1] - box.min[1];
  if (!(w > 0 && h > 0)) return undefined;
  const near = 1e-9 * Math.max(w, h);
  const met = new Set<number>();
  for (const [x, y] of box.points) {
    const left = x - box.min[0] <= near;
    const low = y - box.min[1] <= near;
    if (!left && box.max[0] - x > near) return undefined;
    if (!low && box.max[1] - y > near) return undefined;
    met.add((left ? 0 : 1) + (low ? 0 : 2));
  }
  return met.size === 4 ? box : undefined;
}

function holds(box: Shape, inner: Shape): boolean {
  const near = 1e-9 * Math.max(box.max[0] - box.min[0], box.max[1] - box.min[1]);
  return (
    box.min[0] - inner.min[0] <= near &&
    box.min[1] - inner.min[1] <= near &&
    inner.max[0] - box.max[0] <= near &&
    inner.max[1] - box.max[1] <= near
  );
}

/** A shape with what decides whether it is furniture. */
interface Candidate {
  readonly shape: Shape;
  readonly primitive: boolean;
  /** The box it is, when it is one. */
  readonly box: Shape | undefined;
}

/**
 * What is left without the rectangles that have every other shape inside: a frame
 * and a background. Were one read, nothing else in the file could make a difference.
 */
function withoutFrames(shapes: readonly Candidate[]): Candidate[] {
  let left = [...shapes];
  while (left.length > 1) {
    const frame = left.find(
      ({ box }, i) => box && left.every((o, k) => k === i || holds(box, o.shape)),
    );
    if (!frame) break;
    left = left.filter((c) => c !== frame);
  }
  return left;
}

/**
 * The shapes that are the drawing, without its furniture.
 *
 * A single line leaves out the primitives too, which are the dots and the legend
 * around it. In a band every shape that is left counts, because the drawing IS the
 * region.
 */
function drawing(curves: readonly SvgCurve[]): Shape[] {
  const all = withoutFrames(
    curves.map((c) => ({ shape: shapeOf(c.points), primitive: c.primitive, box: boxOf(c) })),
  );
  const lines = withoutFrames(all.filter((c) => !c.primitive)).map((c) => c.shape);
  const isLine = lines.length > 0 && lines.length < all.length && isSingleLine(lines);
  return isLine ? lines : all.map((c) => c.shape);
}

/** One value at every position, and more than one position. */
function isSingleLine(shapes: readonly Shape[]): boolean {
  const [from, to] = extentOf(shapes, 0);
  if (!(to > from)) return false;
  return measure(shapes, from, to).every(
    ({ left, right }) => left.hi - left.lo <= EPS && right.hi - right.lo <= EPS,
  );
}

const EPS = 1e-9;

/** The lowest and the highest point of the drawing at one position. */
interface Span {
  lo: number;
  hi: number;
}

interface Column {
  readonly x: number;
  /** Approaching `x` from the left, and leaving it to the right. */
  readonly left: Span;
  readonly right: Span;
  /** Everything at `x` itself, vertical segments included. */
  readonly at: Span;
}

const nothing = (): Span => ({ lo: Infinity, hi: -Infinity });
const isDrawn = (span: Span): boolean => span.lo !== Infinity;

function widen(span: Span, y: number): void {
  if (y < span.lo) span.lo = y;
  if (y > span.hi) span.hi = y;
}

/** From where to where the shapes reach: across with `axis` 0, up and down with 1. */
function extentOf(shapes: readonly Shape[], axis: 0 | 1): [number, number] {
  let from = Infinity;
  let to = -Infinity;
  for (const s of shapes) {
    if (s.min[axis] < from) from = s.min[axis];
    if (s.max[axis] > to) to = s.max[axis];
  }
  return [from, to];
}

/** How many positions a drawing is measured at, at most. */
const SAMPLES = 600;

/**
 * The drawing at each position along the horizontal axis.
 *
 * Measured AT THE DRAWN VERTICES, not on a uniform grid: a grid would replace
 * the drawing with a dense straight-line resampling, and there would be nothing
 * left for `interp="smooth"` to round off. Between two consecutive vertices
 * every shape is a straight segment anyway, so the vertices carry the whole
 * shape.
 *
 * Two measurements per position, not one: the envelope approaching x from the
 * LEFT and leaving it to the RIGHT. Measured as a single value, a vertical edge
 * poured its whole height into its one x, and the interpolation to the PREVIOUS
 * vertex turned a sharp cliff into a wedge spanning however long the flat
 * stretch before it was — measured, flat ground ahead of a drawn car spread
 * 0..23 from the very first row.
 *
 * A vertical segment belongs to NEITHER limit: it has no extent on either side,
 * and its span is exactly the jump between them.
 */
function measure(shapes: readonly Shape[], from: number, to: number): Column[] {
  const seen = new Set<number>();
  for (const s of shapes) for (const [x] of s.points) seen.add(x);
  let axis = [...seen].sort((a, b) => a - b);
  if (axis.length > SAMPLES) {
    // Absurdly dense input (a huge flattened path): keep an even subset.
    const step = axis.length / SAMPLES;
    const thinned: number[] = [];
    for (let i = 0; i < SAMPLES; i++) thinned.push(axis[Math.floor(i * step)] ?? from);
    thinned.push(to);
    axis = [...new Set(thinned)].sort((a, b) => a - b);
  }

  return axis.map((x) => {
    const [left, right, at] = [nothing(), nothing(), nothing()];
    for (const { points } of shapes) {
      for (let k = 1; k < points.length; k++) {
        const a = points[k - 1];
        const b = points[k];
        if (!a || !b) continue;
        const [ax, ay] = a;
        const [bx, by] = b;
        const min = Math.min(ax, bx);
        const max = Math.max(ax, bx);
        if (x < min || x > max) continue;
        const dx = bx - ax;
        if (dx === 0) {
          // A vertical segment covers a whole span of values at this x.
          widen(at, ay);
          widen(at, by);
          continue;
        }
        const y = ay + ((x - ax) / dx) * (by - ay);
        if (min < x) widen(left, y);
        if (x < max) widen(right, y);
        widen(at, y);
      }
    }
    return { x, left, right, at };
  });
}

/**
 * Measure the drawing the same way the raster reader does: at each position
 * along the horizontal axis, take the HIGHEST and the LOWEST point of every
 * shape in the file.
 *
 * One stroke gives the same point twice — an exact value. Two strokes (or any
 * closed outline: draw a car and it still has a top and a bottom) give two
 * different points — a band. A single file may do both: run as one line and
 * split into a corridor further along.
 *
 * A shape is crossed segment by segment, so a stroke that doubles back over the
 * same x contributes every crossing, not just the first.
 */
export function svgEnvelope(svg: string): { top: Pt[]; bottom: Pt[] } {
  const curves = collectSvgCurves(svg);
  if (curves.length === 0) {
    throw new Error(
      'pattern: the SVG draws no <path>/<polyline>/<polygon>/<line>/<rect>/<circle>/<ellipse> ' +
        'to read a curve from',
    );
  }
  const tooFar = 'pattern: the SVG reaches past the largest number a coordinate can be';
  if (curves.some((c) => !c.points.every((p) => p.every(Number.isFinite)))) throw new Error(tooFar);
  // Flip once: SVG grows downward, a graph grows upward.
  const shapes = drawing(curves).map((s) =>
    shapeOf(s.points.map(([x, y]) => [x, y === 0 ? 0 : -y] as Pt)),
  );
  const [from, to] = extentOf(shapes, 0);
  const [low, high] = extentOf(shapes, 1);
  if (!Number.isFinite(to - from) || !Number.isFinite(high - low)) throw new Error(tooFar);
  if (!(to > from)) {
    throw new Error('pattern: the SVG curve has no horizontal extent to stretch over the cards');
  }

  // Where the two limits differ the curve gets two points at the same x — a
  // step — and the flat stretch stays exact to the final row before the edge.
  const top: Pt[] = [];
  const bottom: Pt[] = [];
  const add = (x: number, span: Span): void => {
    top.push([x, span.hi]);
    bottom.push([x, span.lo]);
  };
  for (const { x, left, right, at } of measure(shapes, from, to)) {
    if (isDrawn(left)) add(x, left);
    const same = Math.abs(left.hi - right.hi) <= EPS && Math.abs(left.lo - right.lo) <= EPS;
    if (isDrawn(right) && !same) add(x, right);
    // Only vertical ink at this x — an isolated edge keeps its full span.
    if (!isDrawn(left) && !isDrawn(right) && isDrawn(at)) add(x, at);
  }
  if (top.length < 2) {
    throw new Error('pattern: the SVG has too little geometry to read a curve from');
  }
  return { top, bottom };
}
