/**
 * SVG geometry: transforms, and the curves of a `<path>` as points.
 *
 * A drawing exported by ANY vector editor (Illustrator, Figma, Inkscape) is
 * mostly Bezier curves inside transformed groups — not the straight `M/L`
 * segments a naive reader assumes. `svg-document.ts` finds the shapes of such a
 * file; this module turns path data into points and transforms into matrices.
 *
 * Flattening is deterministic (a fixed subdivision count derived from the
 * control polygon), so every language implementation produces identical points.
 *
 * Data that breaks the grammar is refused with the place it breaks at. Each
 * implementation used to skip what it did not know in its own way, and one
 * broken file gave three different columns.
 */

import * as TdcMath from '../math/tdc-math.js';

import { SvgNumbers, trimmed } from './svg-numbers.js';

export type Pt = [number, number];

/** An affine matrix `[a b c d e f]` as used by SVG's `transform`. */
export type Matrix = readonly [number, number, number, number, number, number];

export const IDENTITY: Matrix = [1, 0, 0, 1, 0, 0];

export function multiply(m: Matrix, n: Matrix): Matrix {
  return [
    m[0] * n[0] + m[2] * n[1],
    m[1] * n[0] + m[3] * n[1],
    m[0] * n[2] + m[2] * n[3],
    m[1] * n[2] + m[3] * n[3],
    m[0] * n[4] + m[2] * n[5] + m[4],
    m[1] * n[4] + m[3] * n[5] + m[5],
  ];
}

export function apply(m: Matrix, p: Pt): Pt {
  return [m[0] * p[0] + m[2] * p[1] + m[4], m[1] * p[0] + m[3] * p[1] + m[5]];
}

/** How many numbers each transform takes. */
const TRANSFORM_ARGS = new Map<string, readonly number[]>([
  ['matrix', [6]],
  ['translate', [1, 2]],
  ['scale', [1, 2]],
  ['rotate', [1, 3]],
  ['skewX', [1]],
  ['skewY', [1]],
]);

/** Parse an SVG `transform` attribute (a chain of primitives) into one matrix. */
export function parseTransform(raw: string): Matrix {
  let m: Matrix = IDENTITY;
  if (trimmed(raw) === 'none') return m;
  const r = new SvgNumbers(raw, 'transform');
  r.space();
  while (!r.done()) {
    const from = r.at;
    const name = r.word();
    r.space();
    const counts = TRANSFORM_ARGS.get(name);
    if (!counts || !r.take('(')) throw r.broken(from);
    const args: number[] = [];
    r.space();
    while (!r.take(')')) {
      args.push(r.number());
      if (r.comma() && !r.atNumber()) throw r.broken();
    }
    if (!counts.includes(args.length)) throw r.broken(from);
    m = multiply(m, primitive(name, args));
    r.comma();
  }
  return m;
}

function primitive(name: string, a: readonly number[]): Matrix {
  // One rounding, the same in all five: Rust, Java and Python used deg × (π/180) and
  // TypeScript and C# (deg × π) / 180, which round differently.
  const rad = (deg: number): number => TdcMath.radians(deg);
  switch (name) {
    case 'matrix':
      return [a[0] ?? 1, a[1] ?? 0, a[2] ?? 0, a[3] ?? 1, a[4] ?? 0, a[5] ?? 0];
    case 'translate':
      return [1, 0, 0, 1, a[0] ?? 0, a[1] ?? 0];
    case 'scale': {
      const sx = a[0] ?? 1;
      return [sx, 0, 0, a[1] ?? sx, 0, 0];
    }
    case 'rotate': {
      const c = TdcMath.cos(rad(a[0] ?? 0));
      const s = TdcMath.sin(rad(a[0] ?? 0));
      const rot: Matrix = [c, s, -s, c, 0, 0];
      if (a.length < 3) return rot;
      const cx = a[1] ?? 0;
      const cy = a[2] ?? 0;
      return multiply(multiply([1, 0, 0, 1, cx, cy], rot), [1, 0, 0, 1, -cx, -cy]);
    }
    case 'skewX':
      return [1, 0, TdcMath.tan(rad(a[0] ?? 0)), 1, 0, 0];
    case 'skewY':
      return [1, TdcMath.tan(rad(a[0] ?? 0)), 0, 1, 0, 0];
    default:
      return IDENTITY;
  }
}

/** `count` rounded up, between `least` and 64; `least` for what is not a number. */
const pieces = (count: number, least: number): number =>
  count > least ? Math.min(64, Math.ceil(count)) : least;

/** How finely a curve segment is split — deterministic across implementations. */
function segmentsFor(...pts: Pt[]): number {
  let len = 0;
  for (let i = 1; i < pts.length; i++) {
    const a = pts[i - 1];
    const b = pts[i];
    if (!a || !b) continue;
    len += TdcMath.hypot(b[0] - a[0], b[1] - a[1]);
  }
  return pieces(len / 3, 4);
}

function cubicPoints(p0: Pt, p1: Pt, p2: Pt, p3: Pt): Pt[] {
  const n = segmentsFor(p0, p1, p2, p3);
  const out: Pt[] = [];
  for (let i = 1; i <= n; i++) {
    const t = i / n;
    const s = 1 - t;
    out.push([
      s * s * s * p0[0] + 3 * s * s * t * p1[0] + 3 * s * t * t * p2[0] + t * t * t * p3[0],
      s * s * s * p0[1] + 3 * s * s * t * p1[1] + 3 * s * t * t * p2[1] + t * t * t * p3[1],
    ]);
  }
  return out;
}

function quadPoints(p0: Pt, p1: Pt, p2: Pt): Pt[] {
  // A quadratic is a cubic with lifted control points.
  const c1: Pt = [p0[0] + (2 / 3) * (p1[0] - p0[0]), p0[1] + (2 / 3) * (p1[1] - p0[1])];
  const c2: Pt = [p2[0] + (2 / 3) * (p1[0] - p2[0]), p2[1] + (2 / 3) * (p1[1] - p2[1])];
  return cubicPoints(p0, c1, c2, p2);
}

/** Endpoint-parametrized elliptical arc → points (SVG spec F.6.5). */
export function arcPoints(
  p0: Pt,
  rx0: number,
  ry0: number,
  rotDeg: number,
  largeArc: boolean,
  sweep: boolean,
  p1: Pt,
): Pt[] {
  let rx = Math.abs(rx0);
  let ry = Math.abs(ry0);
  if (rx * rx === 0 || ry * ry === 0) return [p1]; // degenerate → straight line
  const phi = TdcMath.radians(rotDeg);
  const cosP = TdcMath.cos(phi);
  const sinP = TdcMath.sin(phi);
  const dx = (p0[0] - p1[0]) / 2;
  const dy = (p0[1] - p1[1]) / 2;
  const x1 = cosP * dx + sinP * dy;
  const y1 = -sinP * dx + cosP * dy;
  const lam = (x1 * x1) / (rx * rx) + (y1 * y1) / (ry * ry);
  if (lam > 1) {
    const k = Math.sqrt(lam);
    rx *= k;
    ry *= k;
  }
  const denom = rx * rx * y1 * y1 + ry * ry * x1 * x1;
  // Written as comparisons, not as `max` and `min`: a drawing too large to compute has to
  // stay "not a number" to its last point in every implementation, and be refused there.
  let num = rx * rx * ry * ry - denom;
  if (num < 0) num = 0;
  const coef = (largeArc === sweep ? -1 : 1) * Math.sqrt(denom === 0 ? 0 : num / denom);
  const cx1 = (coef * rx * y1) / ry;
  const cy1 = (-coef * ry * x1) / rx;
  const cx = cosP * cx1 - sinP * cy1 + (p0[0] + p1[0]) / 2;
  const cy = sinP * cx1 + cosP * cy1 + (p0[1] + p1[1]) / 2;
  const ang = (ux: number, uy: number, vx: number, vy: number): number => {
    const dot = ux * vx + uy * vy;
    const len = TdcMath.hypot(ux, uy) * TdcMath.hypot(vx, vy);
    const cos = len === 0 ? 1 : dot / len;
    const a = TdcMath.acos(cos < -1 ? -1 : cos > 1 ? 1 : cos);
    return ux * vy - uy * vx < 0 ? -a : a;
  };
  const theta = ang(1, 0, (x1 - cx1) / rx, (y1 - cy1) / ry);
  let delta = ang((x1 - cx1) / rx, (y1 - cy1) / ry, (-x1 - cx1) / rx, (-y1 - cy1) / ry);
  if (!sweep && delta > 0) delta -= 2 * Math.PI;
  if (sweep && delta < 0) delta += 2 * Math.PI;
  const n = pieces((Math.abs(delta) / Math.PI) * 24, 6);
  const out: Pt[] = [];
  for (let i = 1; i <= n; i++) {
    const t = theta + (delta * i) / n;
    const ex = rx * TdcMath.cos(t);
    const ey = ry * TdcMath.sin(t);
    out.push([cosP * ex - sinP * ey + cx, sinP * ex + cosP * ey + cy]);
  }
  return out;
}

/**
 * Flatten a path `d` into points, one list for each sub-path: between two of
 * them the pen is up, and nothing is drawn. Supports every command: M L H V C S
 * Q T A Z, absolute and relative.
 */
export function flattenPathD(d: string): Pt[][] {
  const r = new SvgNumbers(d, 'path data');
  const out: Pt[][] = [];
  let pts: Pt[] = [];
  let cur: Pt = [0, 0];
  let start: Pt = [0, 0];
  let prevCubic: Pt | undefined;
  let prevQuad: Pt | undefined;
  let cmd = '';
  // The first number of a command follows it directly; a comma may stand before the others.
  let first = true;
  const sep = (): void => {
    if (!first) r.comma();
    first = false;
  };
  const num = (): number => {
    sep();
    return r.number();
  };
  const flag = (): boolean => {
    sep();
    return r.flag();
  };
  const begin = (p: Pt): void => {
    if (pts.length > 0) out.push(pts);
    pts = [p];
    cur = p;
    start = p;
  };

  r.space();
  while (!r.done()) {
    const letter = r.oneOf('MmLlHhVvCcSsQqTtAaZz');
    if (letter !== undefined) {
      if (cmd === '' && letter !== 'M' && letter !== 'm') throw r.broken(r.at - 1);
      // After a Z the next sub-path begins where the closed one did.
      if ((cmd === 'Z' || cmd === 'z') && !'MmZz'.includes(letter)) begin(start);
      cmd = letter;
      r.space();
    } else if (cmd === '' || cmd === 'Z' || cmd === 'z') {
      throw r.broken();
    } else if (cmd === 'M') {
      // Numbers without a command repeat the last one (M→L per the spec).
      cmd = 'L';
    } else if (cmd === 'm') {
      cmd = 'l';
    }
    first = true;
    const rel = cmd === cmd.toLowerCase();
    const bx = rel ? cur[0] : 0;
    const by = rel ? cur[1] : 0;
    let cubic: Pt | undefined;
    let quad: Pt | undefined;
    switch (cmd.toUpperCase()) {
      case 'M':
        begin([bx + num(), by + num()]);
        break;
      case 'L':
        cur = [bx + num(), by + num()];
        pts.push(cur);
        break;
      case 'H':
        cur = [bx + num(), cur[1]];
        pts.push(cur);
        break;
      case 'V':
        cur = [cur[0], by + num()];
        pts.push(cur);
        break;
      case 'C':
      case 'S': {
        let c1: Pt = prevCubic
          ? [2 * cur[0] - prevCubic[0], 2 * cur[1] - prevCubic[1]]
          : [cur[0], cur[1]];
        if (cmd === 'C' || cmd === 'c') c1 = [bx + num(), by + num()];
        cubic = [bx + num(), by + num()];
        const p: Pt = [bx + num(), by + num()];
        pts.push(...cubicPoints(cur, c1, cubic, p));
        cur = p;
        break;
      }
      case 'Q':
      case 'T': {
        quad = prevQuad ? [2 * cur[0] - prevQuad[0], 2 * cur[1] - prevQuad[1]] : [cur[0], cur[1]];
        if (cmd === 'Q' || cmd === 'q') quad = [bx + num(), by + num()];
        const p: Pt = [bx + num(), by + num()];
        pts.push(...quadPoints(cur, quad, p));
        cur = p;
        break;
      }
      case 'A': {
        const rx = num();
        const ry = num();
        const rot = num();
        const large = flag();
        const sweep = flag();
        const p: Pt = [bx + num(), by + num()];
        pts.push(...arcPoints(cur, rx, ry, rot, large, sweep, p));
        cur = p;
        break;
      }
      default: // Z
        cur = start;
        pts.push(cur);
        break;
    }
    prevCubic = cubic;
    prevQuad = quad;
    // A comma here stands between two sets of numbers, so another number follows it.
    if (r.comma() && !r.atNumber()) throw r.broken();
  }
  if (pts.length > 0) out.push(pts);
  return out;
}
