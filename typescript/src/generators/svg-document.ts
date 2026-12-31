/**
 * The shapes an SVG file draws.
 *
 * What a browser would not draw is not read: comments, a shape that only stands
 * in `<defs>`, `<clipPath>`, `<marker>` or `<symbol>`, and what `display` or
 * `visibility` hides. A shape that `<use>` draws is read where it is drawn.
 * Colours, opacity and line widths are not looked at, and neither is a style
 * sheet inside the file.
 */

import { isSpace, SvgNumbers, trimmed } from './svg-numbers.js';
import {
  apply,
  arcPoints,
  flattenPathD,
  IDENTITY,
  type Matrix,
  multiply,
  parseTransform,
  type Pt,
} from './svg-path.js';

/** One curve found in the document, already in user space. */
export interface SvgCurve {
  readonly points: readonly Pt[];
  /**
   * A shape PRIMITIVE — `<rect>`, `<circle>`, `<ellipse>` — rather than a drawn
   * curve. In a chart export these are frames, backgrounds and dots on the line.
   */
  readonly primitive: boolean;
  /** The four corners of a `<rect>`, however round it draws them. */
  readonly corners?: readonly Pt[];
}

interface Element {
  /** The name without its prefix, in lower case. */
  readonly name: string;
  readonly prefix: string;
  readonly attrs: ReadonlyMap<string, string>;
  readonly children: Element[];
}

interface Document {
  readonly root: Element;
  readonly ids: ReadonlyMap<string, Element>;
  /** The prefixes that stand for SVG itself: `<svg:path>`. */
  readonly prefixes: ReadonlySet<string>;
}

/** What a length in `%` is measured against. */
interface Viewport {
  readonly width: number;
  readonly height: number;
}

const SVG_NAMESPACE = 'http://www.w3.org/2000/svg';

/** Elements that hold no shapes, so one left without its closing tag swallows nothing. */
const LEAVES = new Set(['path', 'polyline', 'polygon', 'line', 'rect', 'circle', 'ellipse', 'use']);

/** A–Z only: the same in every implementation, whatever the locale. */
const lower = (s: string): string => s.replace(/[A-Z]+/g, (m) => m.toLowerCase());

const NAMED = new Map([
  ['lt', '<'],
  ['gt', '>'],
  ['amp', '&'],
  ['quot', '"'],
  ['apos', "'"],
]);

/** `&#10;` and its like, which an editor writes for the line breaks in a long path. */
function decode(raw: string): string {
  return raw.replace(/&(#[0-9]+|#x[0-9A-Fa-f]+|[a-z]+);/g, (whole, name: string) => {
    if (!name.startsWith('#')) return NAMED.get(name) ?? whole;
    const code = name[1] === 'x' ? parseInt(name.slice(2), 16) : parseInt(name.slice(1), 10);
    return code < 128 ? String.fromCharCode(code) : whole;
  });
}

/** A hand-rolled reader, not a full XML parser: names, attributes and nesting are all it needs. */
function parseDocument(svg: string): Document {
  const root: Element = { name: 'g', prefix: '', attrs: new Map(), children: [] };
  const ids = new Map<string, Element>();
  const prefixes = new Set(['', 'svg']);
  const open: Element[] = [root];
  /** The position after `mark`, or the end of the text. */
  const past = (mark: string, from: number): number => {
    const at = svg.indexOf(mark, from);
    return at < 0 ? svg.length : at + mark.length;
  };

  let i = 0;
  for (;;) {
    i = svg.indexOf('<', i);
    if (i < 0 || i + 1 >= svg.length) break;
    if (svg.startsWith('<!--', i)) {
      i = past('-->', i + 4);
      continue;
    }
    if (svg.startsWith('<![CDATA[', i)) {
      i = past(']]>', i + 9);
      continue;
    }
    if (svg.startsWith('<!', i)) {
      // A DOCTYPE, which may hold declarations of its own between square brackets.
      const end = past('>', i);
      const inner = svg.indexOf('[', i);
      i = inner >= 0 && inner < end ? past('>', past(']', inner)) : end;
      continue;
    }
    if (svg.startsWith('<?', i)) {
      i = past('?>', i + 2);
      continue;
    }
    const closing = svg[i + 1] === '/';
    const from = closing ? i + 2 : i + 1;
    if (!/^[A-Za-z_]$/.test(svg.charAt(from))) {
      i++;
      continue;
    }
    let at = from;
    const ended = (c: string): boolean => isSpace(c) || c === '/' || c === '>';
    while (at < svg.length && !ended(svg.charAt(at))) at++;
    const full = svg.slice(from, at);
    const colon = full.indexOf(':');
    const name = lower(full.slice(colon + 1));
    const prefix = colon < 0 ? '' : full.slice(0, colon);

    if (closing) {
      let k = open.length - 1;
      while (k > 0 && !(open[k]?.name === name && open[k]?.prefix === prefix)) k--;
      if (k > 0) open.length = k;
      i = past('>', at);
      continue;
    }

    const attrs = new Map<string, string>();
    let selfClosing = false;
    while (at < svg.length && svg[at] !== '>') {
      const c = svg.charAt(at);
      if (isSpace(c) || c === '/' || c === '=') {
        selfClosing = c === '/';
        at++;
        continue;
      }
      selfClosing = false;
      const nameFrom = at;
      while (at < svg.length && !ended(svg.charAt(at)) && svg[at] !== '=') at++;
      const key = svg.slice(nameFrom, at);
      while (at < svg.length && isSpace(svg.charAt(at))) at++;
      if (svg[at] !== '=') continue;
      at++;
      while (at < svg.length && isSpace(svg.charAt(at))) at++;
      const quote = svg[at];
      if (quote !== '"' && quote !== "'") continue;
      const valueFrom = at + 1;
      at = past(quote, valueFrom);
      const value = decode(svg.slice(valueFrom, at - 1));
      if (key.startsWith('xmlns:') && value === SVG_NAMESPACE) prefixes.add(key.slice(6));
      if (!attrs.has(lower(key))) attrs.set(lower(key), value);
    }
    if (at >= svg.length) break;
    i = at + 1;

    const element: Element = { name, prefix, attrs, children: [] };
    open[open.length - 1]?.children.push(element);
    const id = attrs.get('id');
    if (id !== undefined && !ids.has(id)) ids.set(id, element);
    if (!selfClosing && !LEAVES.has(name)) open.push(element);
  }
  return { root, ids, prefixes };
}

/** `display` and its like: the declaration in `style=` wins over the attribute. */
function property(e: Element, name: string): string | undefined {
  let value = e.attrs.get(name);
  for (const declaration of (e.attrs.get('style') ?? '').split(';')) {
    const colon = declaration.indexOf(':');
    if (colon > 0 && lower(trimmed(declaration.slice(0, colon))) === name) {
      value = declaration.slice(colon + 1).split('!')[0];
    }
  }
  return value === undefined ? undefined : lower(trimmed(value));
}

/** One unit in the units of the drawing, at the 96 to an inch that CSS fixes. */
const UNITS = new Map([
  ['', 1],
  ['px', 1],
  ['in', 96],
  ['cm', 96 / 2.54],
  ['mm', 96 / 25.4],
  ['q', 96 / 101.6],
  ['pt', 96 / 72],
  ['pc', 16],
]);

type Side = 'width' | 'height' | 'both';

function percentOf(view: Viewport, side: Side): number {
  if (side === 'width') return view.width;
  if (side === 'height') return view.height;
  return Math.sqrt((view.width * view.width + view.height * view.height) / 2);
}

/** A number and its unit, or nothing when the text is not a length this can read. */
function measure(raw: string): { value: number; percent: boolean } | undefined {
  const r = new SvgNumbers(raw, 'size');
  const n = r.tryNumber();
  if (n === undefined) return undefined;
  const unit = lower(raw.slice(r.at));
  if (unit === '%') return { value: n, percent: true };
  const size = UNITS.get(unit);
  return size === undefined ? undefined : { value: n * size, percent: false };
}

/** A length attribute, or nothing when it is absent or `auto`. */
function length(e: Element, name: string, side: Side, view?: Viewport): number | undefined {
  const raw = trimmed(e.attrs.get(name) ?? '');
  if (raw === '' || raw === 'auto') return undefined;
  const size = measure(raw);
  if (!size) {
    throw new Error(
      `pattern: the SVG has ${name}="${raw}" on a <${e.name}>, which is not a size that can be ` +
        'read. Write a plain number',
    );
  }
  if (!size.percent) return size.value;
  if (view) return (size.value / 100) * percentOf(view, side);
  throw new Error(
    `pattern: the SVG has ${name}="${raw}" on a <${e.name}>, and its <svg> has neither ` +
      'a viewBox nor a width and height to take it from',
  );
}

function viewBox(e: Element): readonly [number, number, number, number] | undefined {
  const raw = e.attrs.get('viewbox');
  if (raw === undefined || trimmed(raw) === '') return undefined;
  const r = new SvgNumbers(raw, 'viewBox');
  r.space();
  const x = r.number();
  const next = (): number => {
    r.comma();
    return r.number();
  };
  const box = [x, next(), next(), next()] as const;
  r.space();
  if (!r.done()) throw r.broken();
  return box[2] > 0 && box[3] > 0 ? box : undefined;
}

/** What the outermost `<svg>` measures. Its own scale is left out: `y_range` sets the scale. */
function canvasOf(e: Element): Viewport | undefined {
  const box = viewBox(e);
  if (box) return { width: box[2], height: box[3] };
  const width = measure(trimmed(e.attrs.get('width') ?? ''));
  const height = measure(trimmed(e.attrs.get('height') ?? ''));
  if (!width || !height || width.percent || height.percent) return undefined;
  return { width: width.value, height: height.value };
}

/** An `<svg>` inside another, or a `<symbol>` that is drawn: its viewBox fitted into its place. */
function fitted(
  e: Element,
  m: Matrix,
  view: Viewport | undefined,
  width: number | undefined,
  height: number | undefined,
): { matrix: Matrix; view: Viewport | undefined } {
  const w = width ?? view?.width;
  const h = height ?? view?.height;
  const box = viewBox(e);
  if (!box) {
    const own = w === undefined || h === undefined ? undefined : { width: w, height: h };
    return { matrix: m, view: own };
  }
  const [x, y, boxW, boxH] = box;
  const outerW = w ?? boxW;
  const outerH = h ?? boxH;
  const how = lower(e.attrs.get('preserveaspectratio') ?? '');
  let sx = outerW / boxW;
  let sy = outerH / boxH;
  if (!how.includes('none')) {
    sx = how.includes('slice') ? Math.max(sx, sy) : Math.min(sx, sy);
    sy = sx;
  }
  const place = (min: string, max: string): number =>
    how.includes(min) ? 0 : how.includes(max) ? 1 : 0.5;
  const tx = (outerW - sx * boxW) * place('xmin', 'xmax') - sx * x;
  const ty = (outerH - sy * boxH) * place('ymin', 'ymax') - sy * y;
  return { matrix: multiply(m, [sx, 0, 0, sy, tx, ty]), view: { width: boxW, height: boxH } };
}

/**
 * `<rect>` as the closed outline it draws. `rx`/`ry` round the corners the way
 * the SVG spec says (missing one copies the other; both clamp to half a side),
 * and each rounded corner is the same elliptical arc the path reader follows,
 * so a Figma rounded card reads as drawn rather than as a sharp box.
 */
function rectShape(e: Element, view?: Viewport): { points: Pt[]; corners: Pt[] } | undefined {
  // The whole canvas, whatever its size: a background, and nothing to measure.
  const all = (name: string): boolean => trimmed(e.attrs.get(name) ?? '') === '100%';
  if (!view && all('width') && all('height')) return undefined;
  const x = length(e, 'x', 'width', view) ?? 0;
  const y = length(e, 'y', 'height', view) ?? 0;
  const w = length(e, 'width', 'width', view) ?? 0;
  const h = length(e, 'height', 'height', view) ?? 0;
  if (w <= 0 || h <= 0) return undefined;
  let rx = length(e, 'rx', 'width', view);
  let ry = length(e, 'ry', 'height', view);
  rx ??= ry ?? 0;
  ry ??= rx;
  rx = Math.min(Math.max(rx, 0), w / 2);
  ry = Math.min(Math.max(ry, 0), h / 2);
  const corners: Pt[] = [
    [x, y],
    [x + w, y],
    [x + w, y + h],
    [x, y + h],
    [x, y],
  ];
  if (rx === 0 || ry === 0) return { points: corners, corners };
  const points: Pt[] = [[x + rx, y]];
  const [radiusX, radiusY] = [rx, ry];
  const arcTo = (to: Pt): void => {
    const from = points[points.length - 1] ?? to;
    for (const p of arcPoints(from, radiusX, radiusY, 0, false, true, to)) points.push(p);
  };
  points.push([x + w - rx, y]);
  arcTo([x + w, y + ry]);
  points.push([x + w, y + h - ry]);
  arcTo([x + w - rx, y + h]);
  points.push([x + rx, y + h]);
  arcTo([x, y + h - ry]);
  points.push([x, y + ry]);
  arcTo([x + rx, y]);
  return { points, corners };
}

/**
 * `<circle>`/`<ellipse>` as a closed curve: two half-turns of the same
 * endpoint-parametrized arc the path reader uses, so both read as drawn.
 */
function ellipseShape(e: Element, view?: Viewport): Pt[] | undefined {
  const cx = length(e, 'cx', 'width', view) ?? 0;
  const cy = length(e, 'cy', 'height', view) ?? 0;
  let rx: number | undefined;
  let ry: number | undefined;
  if (e.name === 'circle') {
    rx = ry = length(e, 'r', 'both', view);
  } else {
    rx = length(e, 'rx', 'width', view);
    ry = length(e, 'ry', 'height', view);
    rx ??= ry;
    ry ??= rx;
  }
  if (rx === undefined || ry === undefined || rx <= 0 || ry <= 0) return undefined;
  const west: Pt = [cx - rx, cy];
  const east: Pt = [cx + rx, cy];
  return [
    west,
    ...arcPoints(west, rx, ry, 0, false, true, east),
    ...arcPoints(east, rx, ry, 0, false, true, west),
  ];
}

/** Read `points="x,y x,y"` (polyline/polygon) into pairs. */
function readPoints(raw: string): Pt[] {
  const r = new SvgNumbers(raw, 'list of points');
  const out: Pt[] = [];
  r.space();
  while (!r.done()) {
    const x = r.number();
    r.comma();
    out.push([x, r.number()]);
    if (r.comma() && r.done()) throw r.broken();
  }
  return out;
}

/** The curves of one shape, in its own units. */
function shapeCurves(e: Element, view?: Viewport): SvgCurve[] {
  const drawn = (points: Pt[]): SvgCurve => ({ points, primitive: false });
  switch (e.name) {
    case 'path': {
      const d = e.attrs.get('d') ?? '';
      return trimmed(d) === 'none' ? [] : flattenPathD(d).map(drawn);
    }
    case 'polyline':
      return [drawn(readPoints(e.attrs.get('points') ?? ''))];
    case 'polygon': {
      const points = readPoints(e.attrs.get('points') ?? '');
      const first = points[0];
      return [drawn(first ? [...points, first] : points)];
    }
    case 'line': {
      const at = (x: string, y: string): Pt => [
        length(e, x, 'width', view) ?? 0,
        length(e, y, 'height', view) ?? 0,
      ];
      return [drawn([at('x1', 'y1'), at('x2', 'y2')])];
    }
    case 'rect': {
      const rect = rectShape(e, view);
      return rect ? [{ ...rect, primitive: true }] : [];
    }
    default: {
      const points = ellipseShape(e, view);
      return points ? [{ points, primitive: true }] : [];
    }
  }
}

/** Every curve the file draws, in the order it draws them. */
export function collectSvgCurves(svg: string): SvgCurve[] {
  const doc = parseDocument(svg);
  const found: SvgCurve[] = [];
  /** The targets of the `<use>` being drawn: one that draws itself is not followed. */
  const using: Element[] = [];

  const draw = (e: Element, outer: Matrix, view: Viewport | undefined, shown: boolean): void => {
    if (!doc.prefixes.has(e.prefix) || property(e, 'display') === 'none') return;
    const visibility = property(e, 'visibility');
    const seen =
      visibility === 'visible' || (shown && visibility !== 'hidden' && visibility !== 'collapse');
    const m = multiply(outer, parseTransform(e.attrs.get('transform') ?? ''));
    const children = (matrix: Matrix, own: Viewport | undefined): void => {
      for (const child of e.children) draw(child, matrix, own, seen);
    };
    switch (e.name) {
      case 'g':
      case 'a':
        children(m, view);
        return;
      case 'svg':
        drawSvg(e, m, view, seen, undefined);
        return;
      case 'switch': {
        // One of its children is drawn: the first that asks for no extension.
        const child = e.children.find((c) => !c.attrs.has('requiredextensions'));
        if (child) draw(child, m, view, seen);
        return;
      }
      case 'use': {
        const href = trimmed(e.attrs.get('href') ?? e.attrs.get('xlink:href') ?? '');
        const target = href.startsWith('#') ? doc.ids.get(href.slice(1)) : undefined;
        if (!target || using.includes(target)) return;
        const x = length(e, 'x', 'width', view) ?? 0;
        const y = length(e, 'y', 'height', view) ?? 0;
        const at = multiply(m, [1, 0, 0, 1, x, y]);
        using.push(target);
        if (target.name === 'symbol' || target.name === 'svg') {
          if (doc.prefixes.has(target.prefix) && property(target, 'display') !== 'none') {
            const own = parseTransform(target.attrs.get('transform') ?? '');
            drawSvg(target, multiply(at, own), view, seen, e);
          }
        } else {
          draw(target, at, view, seen);
        }
        using.pop();
        return;
      }
      default: {
        if (!seen || !LEAVES.has(e.name)) return;
        for (const curve of shapeCurves(e, view)) {
          if (curve.points.length < 2) continue;
          const placed = curve.points.map((p) => apply(m, p));
          const corners = curve.corners?.map((p) => apply(m, p));
          found.push({
            points: placed,
            primitive: curve.primitive,
            ...(corners ? { corners } : {}),
          });
        }
      }
    }
  };

  /** What an `<svg>` or a drawn `<symbol>` holds; `use` is the element that draws it. */
  const drawSvg = (
    e: Element,
    m: Matrix,
    view: Viewport | undefined,
    shown: boolean,
    use: Element | undefined,
  ): void => {
    let matrix = m;
    let own: Viewport | undefined;
    if (doc.root.children.includes(e) && !use) {
      own = canvasOf(e);
    } else {
      const size = (name: 'width' | 'height'): number | undefined =>
        (use && length(use, name, name, view)) ?? length(e, name, name, view);
      if (e.name === 'svg') {
        const x = length(e, 'x', 'width', view) ?? 0;
        const y = length(e, 'y', 'height', view) ?? 0;
        matrix = multiply(matrix, [1, 0, 0, 1, x, y]);
      }
      const fit = fitted(e, matrix, view, size('width'), size('height'));
      matrix = fit.matrix;
      own = fit.view;
    }
    for (const child of e.children) draw(child, matrix, own, shown);
  };

  for (const e of doc.root.children) draw(e, IDENTITY, undefined, true);
  return found;
}
